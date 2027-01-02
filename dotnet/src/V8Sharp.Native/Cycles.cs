// Garbage that goes through both heaps: a JavaScript object holds a .NET object in a slot, and that one holds
// JavaScript objects. Most collections take every .NET object that is known to hold references for a root, which
// keeps such a cycle forever. The full ones look for them, as V8's unified heap collection does for cycles through
// Blink's objects (src/heap/cppgc-js); here .NET's collector has to be asked.
//
// What the other roots do not reach is divided into components: .NET objects and heap objects that refer to each
// other in either direction. The components' slots are emptied, and handles make the .NET objects of each live
// and die together. Then .NET collects. A component that is still there is held by something else, a local
// variable or a field of an object nobody tracks: it gets its slots back and counts as a root.
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace V8Sharp.Objects;

public static unsafe partial class Ref
{
    /// <summary>The heap objects that the search below has seen, with their components; else null.</summary>
    static Dictionary<uint, int>? s_componentOf;
    static int s_component;
    static readonly List<int> s_parents = [];
    static bool s_wantCycles;
    /// <summary>V8SHARP_TRACE_GC=holders:n reports, at the n-th collection, what keeps garbage cycles, and ends.</summary>
    static readonly int s_holdersAt = Environment.GetEnvironmentVariable("V8SHARP_TRACE_GC") is { } t && t.StartsWith("holders:") ? int.Parse(t[8..]) : 0;
    static bool s_traceHolders => s_holdersAt > 0;
    static long s_liveAfterCycles;

    /// <summary>A full collection: also of garbage that only both heaps together can see.</summary>
    public static bool CollectAll() { s_wantCycles = true; return Collect(); }

    static int Root(int c)
    {
        while (s_parents[c] != c) c = s_parents[c] = s_parents[s_parents[c]];
        return c;
    }
    static void Unite(int a, int b) => s_parents[Root(a)] = Root(b);

    /// <summary>Mark, while components are looked for.</summary>
    static void Visit(uint p)
    {
        ref int c = ref CollectionsMarshal.GetValueRefOrAddDefault(s_componentOf!, p, out bool seen);
        if (seen) Unite(c, s_component);
        else { c = s_component; s_work.Push(p); }
    }

    /// <summary>Goes on from an ephemeron's value, if its key is in a component.</summary>
    internal static void VisitValue(uint key, object? value)
    {
        if (!s_componentOf!.TryGetValue(key, out int c)) return;
        s_component = c;
        if (value is not null && s_candidates.TryGetValue(value, out int other)) Unite(other, c); else TraceObject(value);
    }

    /// <summary>An ephemeron table would keep its .NET values, which often refer to their keys: takes this one out of it.</summary>
    internal static bool CutValue(IWeakHolder table, uint key, object value)
    {
        if (IsMarked(key) || !s_componentOf!.TryGetValue(key, out int c)) return false;
        s_cutValues.Add((table, key, value, c));
        return true;
    }
    static readonly List<(IWeakHolder Table, uint Key, object Value, int Component)> s_cutValues = [];
    static Dictionary<object, int> s_candidates = [];

    /// <summary>A component: which slots it has, and a weak handle to the array of its .NET objects.</summary>
    sealed class Component
    {
        public GCHandle Members;
        public readonly List<DependentHandle> Ties = [];
        public readonly List<(int Slot, int Member)> Slots = [];
        public readonly List<(GCHandle Table, uint Key, int Member)> Values = [];
    }

    /// <summary>Empties the slots of components that only they themselves refer to. Marking went as far as the other roots reach.</summary>
    static void CutCycles()
    {
        List<Component> components = Separate();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        if (s_traceHolders && Collections >= s_holdersAt) ReportHolders(components);
        foreach (Component c in components)
        {
            var members = (object[]?)c.Members.Target;
            if (members is not null) foreach (var (slot, member) in c.Slots) Slot(slot) = members[member];
            foreach (var (table, key, member) in c.Values)
            {
                if (members is not null) ((IWeakHolder?)table.Target)?.RestoreValue(key, members[member]);
                table.Free();
            }
            c.Members.Free();
            foreach (DependentHandle h in c.Ties) h.Dispose();
        }
    }

    /// <summary>For V8SHARP_TRACE_GC=roots: what in the components that stay is held from outside of them.</summary>
    static void ReportHolders(List<Component> components)
    {
        var alive = new List<(int Component, GCHandle Object)>();
        [MethodImpl(MethodImplOptions.NoInlining)] void Collect()
        {
            for (int i = 0; i < components.Count; i++)
                if (components[i].Members.Target is object[] m)
                {
                    foreach (object x in m) alive.Add((i, GCHandle.Alloc(x, GCHandleType.Weak)));
                    foreach (DependentHandle h in components[i].Ties) h.Dispose();
                    // (The array goes on holding them for the real work, but must not count here.)
                    s_held.Add((i, m.Select(static x => GCHandle.Alloc(x, GCHandleType.Normal)).ToArray()));
                }
        }
        Collect();
        // Release the strong handles, let .NET look, and see who is still there.
        foreach (var (_, hs) in s_held) foreach (GCHandle h in hs) h.Free();
        s_held.Clear();
        Console.Error.WriteLine($"components {components.Count}, of them alive {alive.Select(static x => x.Component).Distinct().Count()}");
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        foreach (var g in alive.Where(static x => x.Object.Target is not null).GroupBy(static x => x.Component).OrderByDescending(static g => g.Count()).Take(3))
            Console.Error.WriteLine($"  held {g.Count()} of {alive.Count(x => x.Component == g.Key)}: " + string.Join(", ", g.GroupBy(static x => x.Object.Target?.GetType().ToString() ?? "").OrderByDescending(static t => t.Count()).Take(25).Select(static t => $"{t.Count()} {t.Key}")));
        foreach (var (_, h) in alive) h.Free();
        Environment.FailFast("V8SHARP_TRACE_GC=holders ends here: the report has let go of the components");
    }
    static readonly List<(int, GCHandle[])> s_held = [];

    [MethodImpl(MethodImplOptions.NoInlining)]
    static List<Component> Separate()
    {
        // .NET objects that reached objects refer to are reached.
        var reached = new HashSet<object>(ReferenceEqualityComparer.Instance);
        for (int slot = s_slotCount; slot > 0; slot--)
            if (OwnerOf(slot) is not 0 and var owner && IsMarked(owner) && Slot(slot) is { } x) reached.Add(x);
        Dictionary<object, int> candidates = s_candidates = new(ReferenceEqualityComparer.Instance);
        s_parents.Clear();
        foreach (List<GCHandle> handles in (List<GCHandle>[])[s_tracked, s_boxes])
            foreach (GCHandle h in handles)
                if (h.Target is { } x && !reached.Contains(x) && candidates.TryAdd(x, s_parents.Count)) s_parents.Add(s_parents.Count);
        var slots = new List<(int Slot, int Component)>();
        s_componentOf = [];
        try
        {
            foreach (var (x, c) in candidates)
            {
                s_component = c;
                if (x is IHeapRef r) MarkWord(r.Address); else if (x is JSValue v) MarkWord(v._v); else TraceObject(x);
                VisitAll(candidates, slots);
            }
            for (int seen = -1; seen != s_componentOf.Count;)
            {
                seen = s_componentOf.Count;
                foreach (GCHandle h in s_weakHolders) if (h.Target is IWeakHolder w) { w.VisitEphemerons(); VisitAll(candidates, slots); }
            }
            foreach (GCHandle h in s_weakHolders) if (h.Target is IWeakHolder w) w.CutValues();
        }
        finally { s_componentOf = null; }

        var components = new Dictionary<int, (Component C, Dictionary<object, int> Numbers)>();
        int Add(int component, object x)
        {
            ref var c = ref CollectionsMarshal.GetValueRefOrAddDefault(components, Root(component), out bool known);
            if (!known) c = (new(), new(ReferenceEqualityComparer.Instance));
            c.Numbers.TryAdd(x, c.Numbers.Count);
            return c.Numbers[x];
        }
        foreach (var (x, c) in candidates) Add(c, x);
        foreach (var (slot, c) in slots)
            if (Slot(slot) is { } x) { int member = Add(c, x); components[Root(c)].C.Slots.Add((slot, member)); Slot(slot) = null; }
        foreach (var (table, key, value, c) in s_cutValues)
        {
            int member = Add(c, value);
            components[Root(c)].C.Values.Add((GCHandle.Alloc(table, GCHandleType.Weak), key, member));
        }
        foreach (var (c, numbers) in components.Values)
        {
            // Each of them keeps the array, and so the others. (A string or a table that others share lives as long as
            // the component, but does not keep it. No chains of handles: .NET needs a pass over all for each link.)
            var members = new object[numbers.Count];
            foreach (var (x, i) in numbers)
            {
                members[i] = x;
                if (candidates.ContainsKey(x)) c.Ties.Add(new DependentHandle(x, members));
            }
            c.Members = GCHandle.Alloc(members, GCHandleType.Weak);
        }
        s_cutValues.Clear();
        s_candidates = [];
        return [.. components.Values.Select(static c => c.C)];
    }

    /// <summary>Visits what the work list's objects refer to, and notes their slots.</summary>
    static void VisitAll(Dictionary<object, int> candidates, List<(int, int)> slots)
    {
        while (s_work.TryPop(out uint p))
        {
            byte* o = s_base + p;
            s_component = s_componentOf![p];
            uint type = *(ushort*)o;
            if (type == Dispatch.ArrayType)
            {
                uint* x = (uint*)(o + HeapArray<uint>.kData);
                for (uint* end = x + *(uint*)(o + 4); x < end; x++) MarkWord(*x);
                continue;
            }
            foreach (short at in Dispatch.Pointers[type]) if (at >= 0) MarkWord(*(uint*)(o + at)); else MarkCandidate(*(uint*)(o - at));
            foreach (short at in Dispatch.Traced[type])
                if (*(int*)(o + at) is not 0 and int slot && Slot(slot) is { } y)
                {
                    if (candidates.TryGetValue(y, out int c)) Unite(c, s_component); else TraceObject(y);
                }
            // (Objects of .NET that hold no references are not traced, but die with their owners all the same.)
            foreach (int at in Dispatch.Managed[type]) if (*(int*)(o + Math.Abs(at)) is not 0 and int slot) slots.Add((slot, s_component));
        }
    }

    static uint OwnerOf(int slot) => s_slotOwners[slot >> kSlotBits] is { } page ? page[slot & ((1 << kSlotBits) - 1)] : 0;
}
