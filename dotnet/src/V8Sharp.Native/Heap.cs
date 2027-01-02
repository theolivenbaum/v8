// The collector of the native heap: V8's src/heap/mark-compact.cc without
// compaction, and src/heap/conservative-stack-visitor-inl.h. Objects never
// move, so addresses serve as identity hashes and neither C# nor generated
// code needs handles.
//
// Roots: the machine stack and registers, conservatively; the register stacks
// of the isolates; static fields; and the .NET objects that can hold
// references (lists of values, closures, builders), which the translator
// hands to Track where they are made. A .NET object is read as raw words, so
// a word that looks like a reference keeps the object it points into.
//
// Simplified against V8: one generation, stop-the-world. Threads stop where they
// allocate, at interrupt checks and in Wait (V8's safepoints, src/heap/safepoint.cc);
// one that does none of these for a while makes the collector give up for now.
using System.Collections;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Codegen;

namespace V8Sharp.Objects;

/// <summary>Something that holds references weakly and wants to know which died.</summary>
interface IWeakHolder
{
    /// <summary>Marks the values of entries whose keys are marked; true if that marked anything.</summary>
    bool MarkEphemerons() => false;
    /// <summary>The same for the search for cycles (Cycles.cs).</summary>
    void VisitEphemerons() { }
    void CutValues() { }
    void RestoreValue(uint key, object value) { }
    void ClearDead();
}

public static unsafe partial class Ref
{
    const int kPageBits = 18, kPageSize = 1 << kPageBits, kPages = 1 << (32 - kPageBits);
    /// <summary>Stop a runaway script before it takes the machine's memory.</summary>
    const int kMaxPages = kPages - 64;                      // (the end of the last page must not wrap around)
    /// <summary>The type number of a hole between objects: its size follows the header.</summary>
    static uint FreeType => Dispatch.ArrayType + 3;
    const int kMediumObject = 2048, kMaxRegular = kPageSize / 4, kMinSpan = 256;

    static readonly Lock s_lock = new();
    /// <summary>0: free; 1: objects one after the other; 2 + n: page n of the run of one large object.</summary>
    static readonly int[] s_pageKind = new int[kPages];
    static int s_pageCount = 1;                             // page 0 holds the unmapped part and the number tag
    static readonly BitArray s_dirtyPages = new(kPages);    // used before: not zero any more
    static int s_freePages;
    readonly record struct Span32(uint Start, uint End);
    static readonly List<Span32> s_spans = [], s_bigSpans = []; // holes to allocate in
    static readonly Dictionary<uint, Span32> s_open = [];   // the areas threads allocate in now, by a number
    static uint s_openCount;
    static readonly Dictionary<uint, long> s_large = [];
    static uint s_mediumTop, s_mediumEnd;
    static long s_allocated, s_limit = kMinLimit;
    const long kMinLimit = 64 << 20, kMaxRoom = 256 << 20;
    static long s_room = kMinLimit, s_lastCollection;

    /// <summary>A thread's allocation area. (In a class without a static constructor, so that reaching it is a load or two.)</summary>
    struct Area { public uint Top, End; [ThreadStatic] public static Area Current; }
    [ThreadStatic] static uint t_open;                      // the number of this thread's area in s_open, or 0
    [ThreadStatic] static bool t_known;

    /// <summary>How many collections have run.</summary>
    public static int Collections { get; private set; }
    public static double CollectionMs { get; private set; }
    /// <summary>What the last collection found in use.</summary>
    public static long LiveBytes { get; private set; }
    /// <summary>Diagnosis: collect at every n-th allocation.</summary>
    static readonly int s_stress = int.TryParse(Environment.GetEnvironmentVariable("V8SHARP_GC_STRESS"), out int n) ? n : 0;
    static int s_stressCount;
    static readonly bool s_trace = Environment.GetEnvironmentVariable("V8SHARP_TRACE_GC") is not null;

    // ---- Allocation ------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Allocate(uint type, int size)
    {
        ref Area area = ref Area.Current;
        uint top = area.Top, end = top + (((uint)size + 7) & ~7u);
        if (end > area.End) return AllocateSlow(type, size);
        area.Top = end;
        *(uint*)(s_base + top) = type;
        return top;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static uint AllocateSlow(uint type, int size)
    {
        size = (size + 7) & ~7;
        if (!t_known) EnterThread();
        if (s_stopping) Safepoint();
        if (s_stress > 0 ? ++s_stressCount % s_stress == 0 : s_allocated > s_limit) Collect();
        else if (IsFull(1)) Collect();
        if (size > kMaxRegular) return AllocateLarge(type, size);
        lock (s_lock)
        {
            if (size > kMediumObject)
            {
                while (s_mediumTop + (uint)size > s_mediumEnd)
                {
                    Close(s_mediumTop, s_mediumEnd);
                    (s_mediumTop, s_mediumEnd) = Take(big: true);
                }
                uint p = s_mediumTop;
                s_mediumTop += (uint)size;
                // (the rest of the area has to be walkable: other threads' areas are in s_open, this one is not)
                if (s_mediumTop < s_mediumEnd) { *(uint*)(s_base + s_mediumTop) = 0; }
                *(uint*)(s_base + p) = type;
                return p;
            }
            ref uint t_top = ref Area.Current.Top, t_end = ref Area.Current.End;
            uint end = s_stress > 0 && t_open != 0 ? s_open[t_open].End : t_end;
            if (t_top + (uint)size > end)
            {
                if (t_open != 0) { Close(t_top, end); s_open.Remove(t_open); }
                var span = Take(big: false);
                while (span.End - span.Start < (uint)size) { Close(span.Start, span.End); span = Take(big: false); }
                s_open.Add(t_open = ++s_openCount, span);
                (t_top, end) = (span.Start, span.End);
            }
            uint top = t_top;
            t_top += (uint)size;
            t_end = s_stress > 0 ? t_top : end;             // under stress every allocation comes here
            *(uint*)(s_base + top) = type;
            uint next = t_top;
            if (s_watch != 0 && s_watch >= top && s_watch < next) Console.Error.WriteLine($"[{top:x} {Name(top)} at collection {Collections}]\n{new System.Diagnostics.StackTrace()}");
            return top;
        }
    }
    /// <summary>
    /// The slow path of an allocation in machine code, which has an area of its own: [top, end) of the open
    /// area with this number (0: none yet). The object is zeroed; its header is not written.
    /// </summary>
    internal static uint AllocateInArea(int size, ref uint top, ref uint end, ref uint open)
    {
        if (!t_known) EnterThread();
        if (s_stopping) Safepoint();
        if (s_stress > 0 ? ++s_stressCount % s_stress == 0 : s_allocated > s_limit || IsFull(1)) Collect();
        lock (s_lock)
        {
            uint limit = open != 0 ? s_open[open].End : 0;
            if (top + (uint)size > limit)
            {
                if (open != 0) { Close(top, limit); s_open.Remove(open); }
                var span = Take(big: false);
                while (span.End - span.Start < (uint)size) { Close(span.Start, span.End); span = Take(big: false); }
                s_open.Add(open = ++s_openCount, span);
                (top, limit) = (span.Start, span.End);
            }
            uint p = top;
            top += (uint)size;
            end = s_stress > 0 ? top : limit;
            return p;
        }
    }

    /// <summary>Diagnosis, with V8SHARP_GC_STRESS: who allocates at an address (hexadecimal).</summary>
    static readonly uint s_watch = Convert.ToUInt32(Environment.GetEnvironmentVariable("V8SHARP_GC_WATCH") ?? "0", 16);

    /// <summary>A zeroed area. The caller allocates in it from its start.</summary>
    static Span32 Take(bool big)
    {
        List<Span32> from = big || s_spans.Count == 0 ? s_bigSpans : s_spans;
        Span32 span;
        if (from.Count > 0)
        {
            span = from[^1];
            from.RemoveAt(from.Count - 1);
            Unsafe.InitBlock(s_base + span.Start, 0, span.End - span.Start);
        }
        else
        {
            uint page = (uint)TakePages(1);
            s_pageKind[page] = 1;
            span = new(page << kPageBits, (page << kPageBits) + kPageSize);
        }
        s_allocated += span.End - span.Start;
        return span;
    }

    static void Close(uint from, uint to)
    {
        if (from >= to) return;
        *(uint*)(s_base + from) = FreeType;
        *(uint*)(s_base + from + 4) = to - from;
    }

    /// <summary>A run of zeroed pages.</summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void CountExternalMemory() => SeqString.ExternalMemoryAllocated = static bytes =>
    {
        Interlocked.Add(ref s_allocated, bytes);
        if (bytes > 1L << 28 && Volatile.Read(ref s_allocated) > s_limit) Collect();
    };

    /// <summary>The first of n neighbouring free pages among those used before, or -1.</summary>
    static int FindFreePages(int n)
    {
        if (s_freePages >= n)
            for (int i = 1, run = 0; i < s_pageCount; i++)
            {
                run = s_pageKind[i] == 0 ? run + 1 : 0;
                if (run == n) return i - n + 1;
            }
        return -1;
    }

    /// <summary>Whether TakePages(n) would fail: the caller collects first, as V8 does before it reports that the heap is full.</summary>
    static bool IsFull(int n) => s_pageCount + n > kMaxPages && FindFreePages(n) < 0;

    static int TakePages(int n)
    {
        int page = FindFreePages(n);
        if (page >= 0) s_freePages -= n;
        else
        {
            page = s_pageCount;
            if (page + n > kMaxPages) throw new OutOfMemoryException("V8Sharp: the native heap is full");
            s_pageCount += n;
            Platform.Commit(s_base + ((long)page << kPageBits), (ulong)n << kPageBits);
        }
        for (int i = page; i < page + n; i++)
        {
            if (s_dirtyPages[i]) Unsafe.InitBlock(s_base + ((long)i << kPageBits), 0, kPageSize);
            s_dirtyPages[i] = true;
        }
        return page;
    }

    /// <summary>An array: header, length, elements. Zeroed.</summary>
    public static uint AllocateArray(uint type, int length, int elementSize)
    {
        long size = HeapArray<uint>.kData + (long)length * elementSize;
        uint p = size <= kMaxRegular ? Allocate(type, (int)size) : AllocateLarge(type, size);
        *(int*)(s_base + p + HeapArray<uint>.kLength) = length;
        return p;
    }

    static uint AllocateLarge(uint type, long size)
    {
        if (!t_known) EnterThread();
        if (s_stopping) Safepoint();
        int n = (int)((size + kPageSize - 1) >> kPageBits);
        if (s_allocated > s_limit || IsFull(n)) Collect();
        lock (s_lock)
        {
            int page = TakePages(n);
            for (int i = 0; i < n; i++) s_pageKind[page + i] = 2 + i;
            s_allocated += size;
            uint p = (uint)page << kPageBits;
            s_large[p] = size;
            *(uint*)(s_base + p) = type;
            return p;
        }
    }

    static void EnterThread()
    {
        // (A compiler thread holds references only while it compiles, and no collection runs then.)
        if (t_compiling) return;
        t_known = true;
        Platform.GetStackBounds(out _, out byte* high);
        t_thread = new(Thread.CurrentThread) { StackBase = (nint)high };
        lock (s_threads)
        {
            while (s_stopping) Monitor.Wait(s_threads);
            s_threads.Add(t_thread);
            if (s_idleAreas.TryPop(out var idle)) (Area.Current, t_open) = idle;
        }
    }

    /// <summary>Areas of threads that left: the next thread goes on in one.</summary>
    static readonly Stack<(Area, uint Open)> s_idleAreas = [];

    /// <summary>The thread enters an isolate, and was in none.</summary>
    public static void EnterIsolate() { if (!t_known) EnterThread(); if (t_thread is not null) t_thread.InIsolate = true; }

    /// <summary>
    /// The thread left its last isolate. As in V8 it holds no values then, so collections need not wait for
    /// it: threads of a pool do other things between two calls of the engine.
    /// </summary>
    public static void LeaveIsolate()
    {
        if (t_thread is null || t_thread.Top != 0) return;
        if (s_threadStatics is not null) foreach (FieldInfo f in s_threadStatics) f.SetValue(null, null);
        t_locals.AsSpan(0, t_localCount).Clear();
        t_localCount = 0;
        lock (s_threads)
        {
            if (t_open != 0) s_idleAreas.Push((Area.Current, t_open));
            (Area.Current, t_open) = (default, 0);
            s_threads.Remove(t_thread);
            t_thread = null;
            t_known = false;
            Monitor.PulseAll(s_threads);
        }
    }

    // ---- What .NET objects hold ------------------------------------------------------------------------

    static readonly List<object> s_new = [];                // made since the last collection
    static readonly List<object> s_newBoxes = [];
    static readonly List<GCHandle> s_tracked = [], s_boxes = [];
    static int s_handlesAfterFullCollection = 1 << 16;
    static readonly List<GCHandle> s_weakHolders = [];
    static readonly List<(uint Array, Func<int> Used)> s_registerStacks = [];

    /// <summary>A .NET object that holds references: a root for as long as it lives.</summary>
    public static T Track<T>(T x) where T : class?
    {
        if (t_compiling && Transient<T>.Value) return x;
        if (x is not null && x is not Array { Length: 0 }) lock (s_new) s_new.Add(x);
        return x;
    }

    // Objects that die with the frame that made them, with the stack pointer at that time. A later one
    // from a caller's frame (a higher address) shows that they are gone. Several of one frame are kept up to
    // a number that no nesting of inlined methods reaches.
    [ThreadStatic] static object?[]? t_locals;
    [ThreadStatic] static nint[]? t_localFrames;
    [ThreadStatic] static int t_localCount;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static T TrackLocal<T>(T x) where T : class?
    {
        int here;
        nint sp = (nint)(&here);
        object?[] locals = t_locals ??= new object?[64];
        nint[] frames = t_localFrames ??= new nint[64];
        int n = t_localCount;
        while (n > 0 && frames[n - 1] < sp) locals[--n] = null;
        if (n >= 8 && frames[n - 8] == sp)
        {
            for (int i = n - 8; i < n - 1; i++) locals[i] = locals[i + 1];
            n--;
        }
        if (n == locals.Length)
        {
            Array.Resize(ref locals, n * 2); Array.Resize(ref frames, n * 2);
            (t_locals, t_localFrames) = (locals, frames);
        }
        locals[n] = x;
        frames[n] = sp;
        t_localCount = n + 1;
        return x;
    }

    /// <summary>
    /// An array from .NET's pool, which nobody would track: where its elements can be references, a new one.
    /// (The generic helpers of pooled buffers do not know that, hence the test at run time.)
    /// </summary>
    public static T[] Rent<T>(int length) => Holder<T>.Value ? Track(new T[length]) : System.Buffers.ArrayPool<T>.Shared.Rent(length);
    public static void Return<T>(T[] array) { if (!Holder<T>.Value) System.Buffers.ArrayPool<T>.Shared.Return(array); }
    public static void Resize<T>(ref T[]? array, int length) { Array.Resize(ref array, length); Track(array); }
    static class Holder<T> { public static readonly bool Value = HoldsReference(typeof(T), 0); }

    /// <summary>A box of a reference: a root for as long as it lives, whatever holds it (an object?[], a field of type object).</summary>
    public static object BoxValue(JSValue v) => NewBox(v);
    static object NewBox(object box)
    {
        lock (s_new) s_newBoxes.Add(box);
        return box;
    }

    internal static void TrackWeak(IWeakHolder x) { lock (s_new) s_weakHolders.Add(GCHandle.Alloc(x, GCHandleType.Weak)); }

    /// <summary>An isolate's register stack; only its first <paramref name="used"/> slots are looked at.</summary>
    public static void AddRegisterStack<T>(HeapArray<T> a, Func<int> used) where T : unmanaged { lock (s_new) s_registerStacks.Add((a.Ptr, used)); }

    public static void RemoveRegisterStack<T>(HeapArray<T> a) where T : unmanaged { lock (s_new) s_registerStacks.RemoveAll(x => x.Array == a.Ptr); }

    /// <summary>Holds collections off: code that keeps references in objects nobody tracks (the parser's tree).</summary>
    [ThreadStatic] static int t_noCollection;
    static int s_enabled;                                   // (by the first isolate: static initializers depend on each other)
    public static void Enable() { EnterIsolate(); if (Interlocked.Exchange(ref s_enabled, 1) == 0) FindStatics(); }
    public readonly struct NoCollectionScope : IDisposable
    {
        public NoCollectionScope() => t_noCollection++;
        public void Dispose() => t_noCollection--;
    }

    // ---- Collection ------------------------------------------------------------------------------------

    static readonly Stack<uint> s_work = new();
    static ulong* s_starts, s_marks;                        // a bit per 8 bytes: an object starts there, and was reached
    static readonly int[] s_startsEpoch = new int[kPages], s_pageMarked = new int[kPages]; // the collection that last built the bits, or marked something there
    static FieldInfo[]? s_statics, s_threadStatics;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool Collect()
    {
        if (t_compiling) return false;
        if (!t_known)
        {
            // (Called outside every isolate: the thread is not to be waited for afterwards.)
            EnterThread();
            try { return Collect(); } finally { LeaveIsolate(); }
        }
        if (s_statics is null || t_noCollection != 0) return false;
        if (!StopThreads()) return false;
        lock (s_compilers)
        {
            s_collecting = true;
            while (s_compiling > 0) Monitor.Wait(s_compilers);
        }
        try { Collecting(); } finally
        {
            lock (s_compilers) { s_collecting = false; Monitor.PulseAll(s_compilers); }
            ResumeThreads();
        }
        return true;
    }

    // ---- Threads ---------------------------------------------------------------------------------------

    /// <summary>A thread that uses the heap.</summary>
    sealed class HeapThread(Thread thread)
    {
        public readonly WeakReference<Thread> Thread = new(thread);
        public nint StackBase;
        /// <summary>Where its stack ends while it is stopped or waits; else 0.</summary>
        public nint Top;
        /// <summary>It did not stop in time; nobody waits for it until it reaches a safepoint again.</summary>
        public bool Busy;
        /// <summary>Else it only used the heap in passing (a static initializer), and holds nothing.</summary>
        public volatile bool InIsolate;
        public bool IsStill => Top != 0 || this == t_thread || Busy && !InIsolate;
        public object?[]? Locals;
        public int LocalCount;
        /// <summary>The values of its [ThreadStatic] fields, which other threads cannot read.</summary>
        public object?[] Statics = [];
    }
    static readonly List<HeapThread> s_threads = [];
    [ThreadStatic] static HeapThread? t_thread;
    static volatile bool s_stopping;
    static readonly List<WeakReference<StackGuard>> s_guards = [];

    /// <summary>An isolate whose JavaScript is interrupted when its thread has to stop.</summary>
    public static void AddStackGuard(StackGuard g) { lock (s_threads) { s_guards.RemoveAll(static x => !x.TryGetTarget(out _)); s_guards.Add(new(g)); } }

    /// <summary>Waits until the other threads stand still. False if another one collected meanwhile, or if one does not stop.</summary>
    static bool StopThreads()
    {
        if (s_stopping) { Safepoint(); return false; }
        lock (s_threads)
        {
            if (s_stopping) goto other;
            s_threads.RemoveAll(static t => !t.Thread.TryGetTarget(out Thread? x) || !x.IsAlive);
            if (s_threads.Count == 1) { s_stopping = true; return true; }
            if (s_threads.Exists(static t => t.Busy && !t.IsStill)) { GiveUp(); return false; }
            s_stopping = true;
            foreach (WeakReference<StackGuard> w in s_guards) if (w.TryGetTarget(out StackGuard? g)) g.RequestInterrupt(StackGuard.InterruptFlag.GLOBAL_SAFEPOINT);
            long deadline = Environment.TickCount64 + kPatience;
            while (s_threads.Exists(static t => !t.IsStill))
            {
                long left = deadline - Environment.TickCount64;
                if (left > 0) { Monitor.Wait(s_threads, (int)left); continue; }
                foreach (HeapThread t in s_threads) t.Busy = t.Top == 0 && t != t_thread;
                if (!s_threads.Exists(static t => !t.IsStill)) break;
                if (s_trace) Console.Error.WriteLine($"[gc: {s_threads.Count(static t => t.Busy)} of {s_threads.Count} threads do not stop]");
                s_stopping = false;
                Monitor.PulseAll(s_threads);
                GiveUp();
                return false;
            }
            return true;
        }
    other:
        Safepoint();
        return false;
        static void GiveUp() => s_limit = Volatile.Read(ref s_allocated) + kMinLimit;
    }
    const int kPatience = 250;                              // ms

    static void ResumeThreads() { lock (s_threads) { s_stopping = false; Monitor.PulseAll(s_threads); } }

    /// <summary>Stops here while another thread collects.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Safepoint()
    {
        // (A compiler thread is waited for by itself. The parser's tree is not traced: a little later.)
        if (t_compiling || t_noCollection != 0 || t_thread is null) return;
        if (!s_stopping) { t_thread.Busy = false; return; }
        Wait(static () => { });
    }

    [ThreadStatic] static Action? t_wait;
    [ThreadStatic] static System.Runtime.ExceptionServices.ExceptionDispatchInfo? t_failure;

    /// <summary>Runs something that may block and does not use the heap (V8's ParkedScope): collections do not wait for it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Wait(Action blocking)
    {
        if (!t_known) EnterThread();
        if (t_thread is null || t_thread.Top != 0 || t_noCollection != 0) { blocking(); return; }
        t_wait = blocking;
        Platform.IterateStack(&Waiting);
        if (t_failure is { } failure) { t_failure = null; failure.Throw(); }
    }

    [UnmanagedCallersOnly]
    static void Waiting(nint sp)
    {
        HeapThread me = t_thread!;
        Action blocking = t_wait!;
        t_wait = null;
        // (The statics first: reading them makes boxes.)
        object?[] statics = s_threadStatics is { Length: > 0 } fields ? Array.ConvertAll(fields, static f => f.GetValue(null)) : [];
        lock (s_threads)
        {
            (me.Statics, me.Locals, me.LocalCount, me.Busy) = (statics, t_locals, t_localCount, false);
            me.Top = sp;
            Monitor.PulseAll(s_threads);
        }
        try { blocking(); } catch (Exception e) { t_failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e); }
        lock (s_threads)
        {
            while (s_stopping) Monitor.Wait(s_threads);
            me.Top = 0;
            me.Locals = null;
            me.Statics = [];
        }
    }

    // ---- Compiler threads ----

    static readonly object s_compilers = new();
    static int s_compiling;
    static bool s_collecting;
    [ThreadStatic] static bool t_compiling;

    /// <summary>
    /// A compilation: its graph holds references that are not traced, so a collection waits for its end
    /// (V8's safepoint, which the optimizing compiler's threads reach at their LocalHeap's polls).
    /// </summary>
    public readonly struct CompileScope : IDisposable
    {
        public CompileScope()
        {
            lock (s_compilers)
            {
                while (s_collecting) Monitor.Wait(s_compilers);
                s_compiling++;
            }
            t_compiling = true;
            if (!t_known) EnterThread();
        }
        public void Dispose()
        {
            t_compiling = false;
            lock (s_compilers) if (--s_compiling == 0) Monitor.PulseAll(s_compilers);
        }
    }

    /// <summary>Whether a compilation's objects of this type are gone when it ends.</summary>
    static class Transient<T>
    {
        public static readonly bool Value = typeof(T).Namespace is "V8Sharp.Maglev" or "V8Sharp.Interpreter" or "System.Collections.Generic" &&
            // (An array has the namespace of its elements.)
            typeof(T).Name is not ("MaglevCode" or "MaglevCompilationJob" or "LiteralShape" or "CompilationDependency[]");
    }

    /// <summary>Further roots: the contexts that machine code runs in.</summary>
    internal static Action? s_moreRoots;
    internal static void MarkRoot(uint p) => MarkCandidate(p);

    static void Collecting()
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp(), before = s_allocated;
        Collections++;
        if (s_stress > 0 && Collections % 8 == 0) s_wantCycles = true;
        if (s_starts == null)
        {
            s_starts = (ulong*)Platform.Reserve((ulong)kPages * kPageSize / 64, 1 << 16);
            s_marks = (ulong*)Platform.Reserve((ulong)kPages * kPageSize / 64, 1 << 16);
        }
        Platform.Commit((byte*)s_marks, (ulong)s_pageCount * (kPageSize / 64));
        Unsafe.InitBlock(s_marks, 0, (uint)s_pageCount * (kPageSize / 64));

        MarkRoots();
        double marked = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        foreach (GCHandle h in s_weakHolders) if (h.Target is IWeakHolder w) w.ClearDead();
        s_weakHolders.RemoveAll(static h => { if (h.Target is not null) return false; h.Free(); return true; });
        long live = LiveBytes = Sweep();
        if (s_wantCycles) { s_wantCycles = false; s_liveAfterCycles = live; }
        else if (live > 2 * s_liveAfterCycles + (128 << 20)) s_wantCycles = true; // the next one
        s_allocated = 0;
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        // A program that allocates so fast that collections take a good part of its time gets more room, as V8's new
        // space grows with what survives and its old space with the mutator's speed; one that calmed down gives it back.
        double between = System.Diagnostics.Stopwatch.GetElapsedTime(s_lastCollection, start).TotalMilliseconds;
        if (ms * 25 > between) s_room = Math.Min(2 * s_room, kMaxRoom);
        else if (ms * 200 < between) s_room = Math.Max(s_room / 2, kMinLimit);
        s_lastCollection = System.Diagnostics.Stopwatch.GetTimestamp();
        s_limit = Math.Max(s_room, Math.Min(2 * live, Math.Max(live, 512L << 20))); // (V8 lets its heap grow 1.3 to 4 times)
        CollectionMs += ms;
        if (s_trace) Console.Error.WriteLine($"[gc {Collections}: {before >> 10} KB allocated, {live >> 10} KB live, {ms:F1} ms (mark {marked:F1}), tracked {s_tracked.Count}, boxes {s_boxes.Count}, slots {s_slotCount - s_freeSlotCount}]");
        if (s_trace && live > 20 << 20) Console.Error.WriteLine(Histogram());
        if (s_traceRoots) Console.Error.WriteLine(string.Join("\n", s_tracked.Select(static h => h.Target?.GetType().ToString() ?? "").GroupBy(static x => x).OrderByDescending(static g => g.Count()).Take(15).Select(static g => $"  tracked {g.Count()} {g.Key}")));
        if (s_traceRoots) Console.Error.WriteLine(string.Join("\n", s_boxes.Select(static h => h.Target is IHeapRef { Address: not 0 } r ? "of " + Name(r.Address) : h.Target?.GetType().ToString() ?? "").GroupBy(static x => x).OrderByDescending(static g => g.Count()).Take(10).Select(static g => $"  box {g.Count()} {g.Key}")));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void Mark(uint p)
    {
        if (p < kPageSize) return;
        ref ulong marks = ref s_marks[p >> 9];
        ulong bit = 1UL << (int)(p >> 3 & 63);
        if ((marks & bit) != 0) return;
        if (s_checking) CheckObject(p);
        if (s_componentOf is not null) { Visit(p); return; }
        marks |= bit;
        s_pageMarked[p >> kPageBits] = Collections;
        s_work.Push(p);
    }

    static readonly bool s_checking = Environment.GetEnvironmentVariable("V8SHARP_GC_STRESS") is { Length: > 0 } || Environment.GetEnvironmentVariable("V8SHARP_TRACE_GC") is { Length: > 0 };
    static uint s_holder;                                   // for the message
    static Type? s_holderType;
    static void CheckObject(uint p)
    {
        uint type = *(ushort*)(s_base + p);
        if (type != 0 && type < FreeType && s_pageKind[p >> kPageBits] != 0) return;
        string holder = s_holder == 0 ? $"a root ({s_holderType})" : Name(s_holder);
        if (s_holder != 0) { uint* w = (uint*)(s_base + s_holder); for (int i = 0; i < 12; i++) holder += $" {w[i]:x}{(w[i] == p ? "<--" : "")}"; }
        throw new InvalidOperationException($"V8Sharp: {holder} refers to freed memory at {p:x} ({type:x})");
    }
    static string Name(uint p) { uint type = *(ushort*)(s_base + p); return type == Dispatch.ArrayType ? "array" : type < FreeType ? Dispatch.Types[type].ToString() : "free"; }

    /// <summary>The word of a value or a reference.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void MarkWord(uint v) { if ((v & 1) == 0 && v != 0) Mark(v); }

    /// <summary>A word that may be anything: marks the object it points into, if there is one.</summary>
    static void MarkCandidate(uint v)
    {
        if (v < kPageSize) return;
        uint page = v >> kPageBits;
        int kind = s_pageKind[page];
        if (kind == 0) return;
        if (kind > 1) { Mark((page - (uint)(kind - 2)) << kPageBits); return; }
        ulong* starts = s_starts + page * (kPageSize / 512);
        if (s_startsEpoch[page] != Collections) FindStarts(page, starts);
        int bit = (int)(v & (kPageSize - 1)) >> 3, word = bit >> 6;
        ulong w = starts[word] & (ulong.MaxValue >> (63 - (bit & 63)));
        while (w == 0) { if (--word < 0) return; w = starts[word]; }
        uint p = (page << kPageBits) + (uint)((word << 6) + 63 - BitOperations.LeadingZeroCount(w)) * 8;
        uint type = *(ushort*)(s_base + p);
        if (type != 0 && type != FreeType) Mark(p);
    }

    static void FindStarts(uint page, ulong* starts)
    {
        s_startsEpoch[page] = Collections;
        Platform.Commit((byte*)starts, kPageSize / 64);
        Unsafe.InitBlock(starts, 0, kPageSize / 64);
        for (uint p = page << kPageBits, end = p + kPageSize; p < end;)
        {
            int bit = (int)(p & (kPageSize - 1)) >> 3;
            starts[bit >> 6] |= 1UL << (bit & 63);          // (also of a hole, so that nothing before it is found)
            p += SizeAt(p);
        }
    }

    /// <summary>The bytes to the next object of a page.</summary>
    static uint SizeAt(uint p)
    {
        uint type = *(ushort*)(s_base + p);
        if (type == FreeType) return *(uint*)(s_base + p + 4);
        if (type == Dispatch.ArrayType || type == Dispatch.ArrayType + 2) return (HeapArray<uint>.kData + *(uint*)(s_base + p + 4) * 4 + 7) & ~7u;
        if (type == Dispatch.ArrayType + 1) return HeapArray<uint>.kData + *(uint*)(s_base + p + 4) * 8;
        if (type != 0) return ((uint)Dispatch.Sizes[type] + 7) & ~7u;
        // Not allocated yet: the rest of somebody's area.
        if (p >= s_mediumTop && p < s_mediumEnd) return s_mediumEnd - p;
        // (Areas can lie in holes of older ones.)
        uint end = uint.MaxValue;
        foreach (Span32 x in s_open.Values) if (p >= x.Start && p < x.End) end = Math.Min(end, x.End);
        return end != uint.MaxValue ? end - p : throw new InvalidOperationException($"V8Sharp: no object at {p:x}, after {Before(p)}");
    }

    /// <summary>What is alive, by type: for the trace.</summary>
    static string Histogram()
    {
        var counts = new int[FreeType];
        for (uint p = kPageSize; p < (uint)s_pageCount << kPageBits; p += 512)
            for (ulong w = s_marks[p >> 9]; w != 0; w &= w - 1) counts[*(ushort*)(s_base + p + (uint)BitOperations.TrailingZeroCount(w) * 8)]++;
        return string.Join("\n", counts.Select(static (n, t) => (n, t)).OrderByDescending(static x => x.n).Take(14).Select(static x => $"  {x.n} {(x.t == Dispatch.ArrayType ? "array" : Dispatch.Types[x.t]?.Name)}"));
    }

    static string Before(uint p)
    {
        string last = "";
        for (uint q = p & ~(uint)(kPageSize - 1); q < p; q += SizeAt(q)) { uint t = *(ushort*)(s_base + q); last = $"{last[^Math.Min(last.Length, 150)..]} {q:x}:{(t == Dispatch.ArrayType ? "array" : t == FreeType ? "free" : Dispatch.Types[t].Name)}"; }
        return last;
    }

    /// <summary>Diagnosis, with V8SHARP_TRACE_GC=roots: what each kind of root keeps alive that the ones before it did not.</summary>
    static readonly bool s_traceRoots = Environment.GetEnvironmentVariable("V8SHARP_TRACE_GC") == "roots";
    static long s_reached;
    static void Reached(string by)
    {
        if (!s_traceRoots) return;
        long before = s_reached;
        Trace();
        if (s_reached - before > 20000) Console.Error.WriteLine($"  [{s_reached - before} objects from {by}]");
    }

    static void MarkRoots()
    {
        s_reached = 0;
        s_holder = 0;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var (array, used) in s_registerStacks)
        {
            s_marks[array >> 9] |= 1UL << (int)(array >> 3 & 63); // (not through the work list: most of it is unused)
            uint* p = (uint*)(s_base + array + HeapArray<uint>.kData), end = p + Math.Min(used(), *(int*)(s_base + array + 4));
            for (; p < end; p++) if ((*p & 1) == 0) MarkCandidate(*p);
        }
        Reached("the register stack");
        foreach (uint p in s_permanent) { Mark(p); if (s_traceRoots) Reached($"permanent {p:x} {Name(p)}"); }
        s_moreRoots?.Invoke();
        Reached("machine state");
        foreach (FieldInfo f in s_statics!) TraceObject(f.GetValue(null));
        Reached("statics");
        double statics = s_trace ? System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds : 0;
        for (int i = 0; i < t_localCount; i++) TraceObject(t_locals![i]);
        foreach (HeapThread t in s_threads)
        {
            if (t == t_thread || t.Top == 0) continue;
            for (int i = 0; i < t.LocalCount; i++) TraceObject(t.Locals![i]);
            foreach (object? x in t.Statics) TraceObject(x);
            ScanStack(t.Top, t.StackBase);
        }
        // Most of what is new was a helper on the stack: let .NET say which are gone.
        bool many = s_new.Count + s_newBoxes.Count > 1000;
        if (s_traceRoots) Console.Error.WriteLine($"new {s_new.Count}, boxes {s_newBoxes.Count}\n" + string.Join("\n", s_new.GroupBy(static x => x.GetType()).OrderByDescending(static g => g.Count()).Take(12).Select(static g => $"  new {g.Count()} {g.Key}")));
        foreach (object x in s_new) { s_tracked.Add(GCHandle.Alloc(x, GCHandleType.Weak)); if (!many && !s_wantCycles) TraceObject(x); }
        s_new.Clear();
        foreach (object x in s_newBoxes) s_boxes.Add(GCHandle.Alloc(x, GCHandleType.Weak));
        s_newBoxes.Clear();
        // (What a young collection kept and is dead by now only a full one finds. .NET has little reason to make one:
        // JavaScript's objects are not in its heap.)
        if (s_wantCycles)
        {
            Platform.IterateStack(&ScanStack);
            do Trace(); while (MarkEphemerons());
            CutCycles();
            many = false;
        }
        bool full = s_tracked.Count + s_boxes.Count > 2 * s_handlesAfterFullCollection;
        if (many || full && !s_wantCycles) GC.Collect(full ? 2 : 1, GCCollectionMode.Forced, blocking: true);
        int kept = 0;
        var times = new Dictionary<Type, long>();
        for (int i = 0; i < s_tracked.Count; i++)
        {
            GCHandle h = s_tracked[i];
            if (h.Target is not { } x) { h.Free(); continue; }
            s_tracked[kept++] = h;
            long t0 = s_traceRoots ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            TraceObject(x);
            if (s_traceRoots) { times[x.GetType()] = times.GetValueOrDefault(x.GetType()) + System.Diagnostics.Stopwatch.GetTimestamp() - t0; Reached("tracked " + x.GetType()); }
        }
        s_tracked.RemoveRange(kept, s_tracked.Count - kept);
        foreach (var (type, t) in times.OrderByDescending(static x => x.Value).Take(8)) Console.Error.WriteLine($"  time {t / 1e6:F2} ms {type}");
        kept = 0;
        for (int i = 0; i < s_boxes.Count; i++)
        {
            GCHandle h = s_boxes[i];
            if (h.Target is not { } x) { h.Free(); continue; }
            s_boxes[kept++] = h;
            if (x is IHeapRef r) MarkWord(r.Address); else if (x is JSValue v) MarkWord(v._v);
        }
        s_boxes.RemoveRange(kept, s_boxes.Count - kept);
        if (full) s_handlesAfterFullCollection = Math.Max(1 << 16, s_tracked.Count + s_boxes.Count);
        Reached("boxes");
        double tracked = s_trace ? System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds : 0;
        Platform.IterateStack(&ScanStack);
        Reached("the stack");
        if (s_trace) Console.Error.WriteLine($"statics {statics:F2} tracked {tracked:F2} stack {System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2}");
        do Trace(); while (MarkEphemerons());
    }

    static readonly HashSet<uint> s_permanent = [];
    /// <summary>An object that lives as long as the process.</summary>
    internal static uint Permanent(uint p) { lock (s_new) s_permanent.Add(p); return p; }

    static bool MarkEphemerons()
    {
        bool any = false;
        foreach (GCHandle h in s_weakHolders) if (h.Target is IWeakHolder w) any |= w.MarkEphemerons();
        return any;
    }

    /// <summary>Whether the object was reached; valid between marking and sweeping.</summary>
    internal static bool IsMarked(uint p) => p < kPageSize || (s_marks[p >> 9] >> (int)(p >> 3 & 63) & 1) != 0;
    /// <summary>Marks what an ephemeron's value holds.</summary>
    internal static bool TraceValue(object? x) { int n = s_work.Count; TraceObject(x); return s_work.Count > n; }

    [UnmanagedCallersOnly]
    static void ScanStack(nint sp) => ScanStack(sp, t_thread!.StackBase);

    static void ScanStack(nint sp, nint stackBase)
    {
        uint cage = (uint)((ulong)s_base >> 32);
        for (ulong* p = (ulong*)sp, end = (ulong*)stackBase; p < end; p++)
        {
            ulong w = *p;
            uint low = (uint)w, high = (uint)(w >> 32);
            MarkCandidate(low & ~1u);                       // a full address or a reference
            if (high == cage) { MarkCandidate(low - 1); continue; } // (an address can be the end of an array in a loop over it)
            MarkCandidate(high & ~1u);
        }
    }

    static void Trace()
    {
        if (!s_checking) { Marker.Trace(); return; }
        uint arrayType = Dispatch.ArrayType;
        while (s_work.TryPop(out uint p))
        {
            byte* o = s_base + p;
            s_holder = p;
            s_reached++;
            uint type = *(ushort*)o;
            if (type == arrayType)
            {
                uint* x = (uint*)(o + HeapArray<uint>.kData);
                for (uint* end = x + *(uint*)(o + 4); x < end; x++) MarkWord(*x);
                continue;
            }
            foreach (short at in Dispatch.Pointers[type])
                if (at >= 0) MarkWord(*(uint*)(o + at)); else MarkCandidate(*(uint*)(o - at));
            foreach (short at in Dispatch.Traced[type])
                if (*(int*)(o + at) is not 0 and int slot) TraceObject(Slot(slot));
        }
    }

    // ---- .NET objects as raw words ----

    sealed class Raw { public byte Data; }
    static readonly Dictionary<Type, FieldInfo[]> s_inner = [];

    /// <summary>Marks what the fields of a .NET object, or the elements of an array, refer to.</summary>
    static void TraceObject(object? x)
    {
        switch (x)
        {
            case null or string or IWeakHolder: return;
            case object?[] a:
                foreach (object? y in a) if (y is IHeapRef r) MarkWord(r.Address); else if (y is JSValue v) MarkWord(v._v);
                return;
            case Delegate d:
                if (d.Target is { } target && target != (object)d) TraceObject(target);
                return;
        }
        Type type = x.GetType();
        s_holderType = type;
        s_holder = 0;
        ref byte data = ref Unsafe.As<Raw>(x).Data;
        // The method table: component size in the first word, then the size of an object without components.
        uint* table = (uint*)Unsafe.As<byte, nint>(ref Unsafe.Subtract(ref data, sizeof(nint)));
        long size = table[1] - 2 * sizeof(nint);
        if (x is Array array) size += (long)array.LongLength * (*table & 0xFFFF);
        ref uint words = ref Unsafe.As<byte, uint>(ref data);
        if (!s_layouts.TryGetValue(type, out int[]? layout)) s_layouts[type] = layout = LayoutOf(type);
        if (layout is null)
        {
            for (int i = 0; i < (int)(size >> 2); i++) if (Unsafe.Add(ref words, i) is var v && (v & 7) == 0) MarkCandidate(v);
        }
        else if (x is Array)
        {
            int stride = (int)(*table & 0xFFFF) >> 2, first = sizeof(nint) >> 2;             // (the length is before the elements)
            if (layout.Length != 0)
                for (int i = first, end = (int)(size >> 2); i + stride <= end; i += stride) foreach (int at in layout) MarkWord(Unsafe.Add(ref words, i + at));
        }
        else foreach (int at in layout) MarkWord(Unsafe.Add(ref words, at));
        if (array_(type)) return;
        if (!s_inner.TryGetValue(type, out FieldInfo[]? inner)) s_inner[type] = inner = InnerFields(type);
        foreach (FieldInfo f in inner) if (f.GetValue(x) is { } y) TraceObject(y);
        static bool array_(Type t) => t.IsArray;
    }

    // ---- Where .NET objects have references: found by writing one to each field of an object, and looking for it ----

    static readonly Dictionary<Type, int[]?> s_layouts = [];
    const uint kProbe = 0x5A5A5A58;

    /// <summary>The indices of the words of an object, or of an array's element, that are references; null if that is not known.</summary>
    static int[]? LayoutOf(Type type)
    {
        try
        {
            var found = new SortedSet<int>();
            // (A boxed value, such as what a static field holds, can be a reference itself.)
            if (type.IsArray || type.IsValueType)
            {
                Type element = type.IsArray ? type.GetElementType()! : type;
                if (!HoldsReference(element, 0)) return [];
                if (!Marks(element, out List<object> probes)) return null;
                foreach (object probe in probes) Find(probe, found);
                return [.. found];
            }
            for (Type? t = type; t is not null && t != typeof(object); t = t.BaseType)
                foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (!HoldsReference(f.FieldType, 0)) continue;
                    if (!Marks(f.FieldType, out List<object> probes)) return null;
                    foreach (object probe in probes)
                    {
                        object x = RuntimeHelpers.GetUninitializedObject(type);
                        GC.SuppressFinalize(x);
                        f.SetValue(x, probe);
                        if (!Find(x, found)) return null;
                    }
                }
            return [.. found];
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or FieldAccessException or MemberAccessException) { return null; }
    }

    /// <summary>Values of a struct type with a reference in one place each.</summary>
    static bool Marks(Type type, out List<object> made)
    {
        made = [];
        if (type.IsDefined(typeof(InlineArrayAttribute), false)) return false;
        bool leaf = typeof(IHeapRef).IsAssignableFrom(type) || type == typeof(JSValue);
        foreach (FieldInfo f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (leaf ? f.FieldType != typeof(uint) : !HoldsReference(f.FieldType, 0)) continue;
            List<object> inner = [kProbe];
            if (!leaf && !Marks(f.FieldType, out inner)) return false;
            foreach (object v in inner)
            {
                object x = RuntimeHelpers.GetUninitializedObject(type);
                f.SetValue(x, v);
                made.Add(x);
            }
        }
        return made.Count != 0;
    }

    static bool Find(object x, SortedSet<int> found)
    {
        ref byte data = ref Unsafe.As<Raw>(x).Data;
        uint* table = (uint*)Unsafe.As<byte, nint>(ref Unsafe.Subtract(ref data, sizeof(nint)));
        bool any = false;
        for (int i = 0; i < (int)(table[1] - 2 * sizeof(nint)) >> 2; i++)
            if (Unsafe.Add(ref Unsafe.As<byte, uint>(ref data), i) == kProbe) { found.Add(i); any = true; }
        return any;
    }

    /// <summary>The arrays and nodes a collection of .NET keeps its elements in, and the outer closures of a closure.</summary>
    static FieldInfo[] InnerFields(Type type)
    {
        bool collection = type.Namespace?.StartsWith("System") == true && type.IsGenericType;
        bool closure = type.IsDefined(typeof(CompilerGeneratedAttribute), false);
        if (!collection && !closure) return [];
        var found = new List<FieldInfo>();
        for (Type? t = type; t is not null && t != typeof(object); t = t.BaseType)
            foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (collection ? f.FieldType.IsArray && !f.FieldType.GetElementType()!.IsPrimitive || f.FieldType.IsNested && f.FieldType.IsClass && f.FieldType.Name.Contains("Node")
                    : f.FieldType.IsDefined(typeof(CompilerGeneratedAttribute), false)) found.Add(f);
        return [.. found];
    }

    static void FindStatics()
    {
        var found = new List<FieldInfo>();
        foreach (Assembly a in new[] { typeof(Ref).Assembly }.Concat(s_rootAssemblies))
            foreach (Type t in a.GetTypes())
            {
                if (t.ContainsGenericParameters) continue;
                bool any = false;
                foreach (FieldInfo f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (!f.IsLiteral && f.FieldType.IsValueType && HoldsReference(f.FieldType, 0)) { found.Add(f); any = true; }
                if (any) RuntimeHelpers.RunClassConstructor(t.TypeHandle);
            }
        s_threadStatics = [.. found.Where(static f => f.IsDefined(typeof(ThreadStaticAttribute)))];
        s_statics = [.. found];
    }
    static readonly List<Assembly> s_rootAssemblies = [];

    /// <summary>The static fields of this assembly can hold references too. The caller has not used the heap yet.</summary>
    public static void AddRoots(Assembly assembly)
    {
        s_rootAssemblies.Add(assembly);
        if (s_statics is not null) FindStatics();
    }

    static bool HoldsReference(Type t, int depth)
    {
        if (!t.IsValueType || t.IsPrimitive || t.IsEnum || t.IsByRefLike || depth > 4) return false;
        if (typeof(IHeapRef).IsAssignableFrom(t) || t == typeof(JSValue)) return true;
        foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) if (HoldsReference(f.FieldType, depth + 1)) return true;
        return false;
    }

    // ---- Sweeping ----

    static long Sweep()
    {
        long live = 0;
        s_spans.Clear(); s_bigSpans.Clear();
        SweepSlots();
        // The unused ends of the open areas are not holes; those pages are walked object by object.
        var open = new HashSet<uint>();
        foreach (Span32 x in s_open.Values) open.Add(x.Start >> kPageBits);
        if (s_mediumTop < s_mediumEnd) open.Add(s_mediumTop >> kPageBits);
        // Each worker takes the next few pages; the holes are kept in the order of the pages.
        int chunks = (s_pageCount + kSweepPages - 1) / kSweepPages, taken = 0;
        var results = new SweptPages[chunks];
        Marker.Parallel(s_pageCount > 4 * kSweepPages ? int.MaxValue : 1, _ =>
        {
            for (int i; (i = Interlocked.Increment(ref taken) - 1) < chunks;)
            {
                var swept = results[i] = new SweptPages();
                uint last = (uint)(s_pageCount - i * kSweepPages);
                for (uint page = last; page-- > Math.Max(1, (int)last - kSweepPages);) SweepPage(page, open, swept);
            }
        });
        foreach (SweptPages swept in results)
        {
            live += swept.Live;
            s_freePages += swept.Free;
            s_spans.AddRange(swept.Spans);
            s_bigSpans.AddRange(swept.BigSpans);
        }
        foreach (var (p, size) in s_large)
        {
            if (IsMarked(p)) { live += size; continue; }
            int page = (int)(p >> kPageBits), n = (int)((size + kPageSize - 1) >> kPageBits);
            s_pageKind.AsSpan(page, n).Clear();
            s_freePages += n;
            s_large.Remove(p);
            if (size > 1 << 20)
            {
                // Give a big one back to the system instead of clearing it later.
                Platform.Decommit(s_base + p, (ulong)n << kPageBits);
                Platform.Commit(s_base + p, (ulong)n << kPageBits);
                if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) for (int i = 0; i < n; i++) s_dirtyPages[page + i] = false;
            }
        }
        return live;
    }

    const int kSweepPages = 16;
    sealed class SweptPages { public long Live; public int Free; public readonly List<Span32> Spans = [], BigSpans = []; }

    static void SweepPage(uint page, HashSet<uint> open, SweptPages swept)
    {
        if (s_pageKind[page] != 1) return;
        uint start = page << kPageBits, end = start + kPageSize, hole = start;
        if (open.Contains(page))
        {
            for (uint p = start; p < end;)
            {
                uint size = SizeAt(p);
                bool unused = *(ushort*)(s_base + p) == 0;
                if (unused || IsMarked(p))
                {
                    if (!unused) swept.Live += size;
                    Hole(swept, hole, p);
                    hole = p + size;
                }
                p += size;
            }
        }
        else
        {
            if (s_pageMarked[page] != Collections) { s_pageKind[page] = 0; swept.Free++; return; }
            ulong* marks = s_marks + (start >> 9);
            for (uint word = 0; word < kPageSize / 512; word++)
                for (ulong w = marks[word]; w != 0; w &= w - 1)
                {
                    uint p = start + (word << 9) + (uint)BitOperations.TrailingZeroCount(w) * 8, size = SizeAt(p);
                    swept.Live += size;
                    if (p > hole) Hole(swept, hole, p);
                    hole = p + size;
                }
        }
        Hole(swept, hole, end);
    }

    static void Hole(SweptPages swept, uint from, uint to)
    {
        if (from >= to) return;
        Close(from, to);
        uint size = to - from;
        if (size >= kMinSpan) (size > 4 * kMediumObject ? swept.BigSpans : swept.Spans).Add(new(from, to));
    }

    /// <summary>Frees the slots of dead objects; before anything else, while their headers still tell.</summary>
    static void SweepSlots()
    {
        for (int slot = s_slotCount; slot > 0; slot--)
        {
            ref uint owner = ref s_slotOwners[slot >> kSlotBits][slot & ((1 << kSlotBits) - 1)];
            if (owner == 0 || IsMarked(owner)) continue;
            owner = 0;
            Slot(slot) = null;
            if (s_freeSlotCount == s_freeSlots.Length) Array.Resize(ref s_freeSlots, s_freeSlots.Length * 2);
            s_freeSlots[s_freeSlotCount++] = slot;
        }
    }
    static readonly uint[][] s_slotOwners = new uint[1 << 17][];
    static int[] s_freeSlots = new int[1024];
    static int s_freeSlotCount;

    static int TakeSlot(uint p)
    {
        int slot = TakeSlot();
        s_slotOwners[slot >> kSlotBits][slot & ((1 << kSlotBits) - 1)] = p;
        return slot;
    }

    static int TakeSlot()
    {
        // Slots are only freed while nothing else runs.
        if (Volatile.Read(ref s_freeSlotCount) > 0)
        {
            int i = Interlocked.Decrement(ref s_freeSlotCount);
            if (i >= 0) return s_freeSlots[i];
            Interlocked.Increment(ref s_freeSlotCount);
        }
        int slot = Interlocked.Increment(ref s_slotCount);
        if (Volatile.Read(ref s_slotOwners[slot >> kSlotBits]) is null) Interlocked.CompareExchange(ref s_slotOwners[slot >> kSlotBits], new uint[1 << kSlotBits], null);
        if (Volatile.Read(ref s_slots[slot >> kSlotBits]) is null) Interlocked.CompareExchange(ref s_slots[slot >> kSlotBits], new object?[1 << kSlotBits], null);
        return slot;
    }
}

/// <summary>WeakReference to a heap object.</summary>
public sealed class HeapWeakReference<T> : IWeakHolder where T : struct, IHeapRef<T>
{
    T _target;
    public HeapWeakReference(T target) { _target = target; Ref.TrackWeak(this); }
    public bool TryGetTarget(out T t) { t = _target; return t.Ptr != 0; }
    public void SetTarget(T t) => _target = t;
    void IWeakHolder.ClearDead() { if (!Ref.IsMarked(_target.Ptr)) _target = default; }
}

/// <summary>ConditionalWeakTable with heap references as keys or values.</summary>
public sealed class EphemeronTable<K, V> : IWeakHolder, IEnumerable<KeyValuePair<K, V>> where K : notnull
{
    readonly Dictionary<K, V> _entries = new(typeof(K).IsValueType ? null : (IEqualityComparer<K>)(object)ReferenceEqualityComparer.Instance);
    public EphemeronTable() => Ref.TrackWeak(this);

    static uint KeyOf(K k) => k is IHeapRef r ? r.Address : 0;
    bool IWeakHolder.MarkEphemerons()
    {
        bool any = false;
        foreach (var (k, v) in _entries) if (Ref.IsMarked(KeyOf(k))) any |= Ref.TraceValue(v);
        return any;
    }
    void IWeakHolder.VisitEphemerons() { foreach (var (k, v) in _entries) if (KeyOf(k) is not 0 and var key) Ref.VisitValue(key, v); }
    void IWeakHolder.CutValues()
    {
        if (typeof(V).IsValueType) return;
        foreach (var (k, v) in _entries) if (v is not null && KeyOf(k) is not 0 and var key && Ref.CutValue(this, key, v)) _entries[k] = default!; // (allowed while enumerating)
    }
    void IWeakHolder.RestoreValue(uint key, object value) => _entries[Unsafe.As<uint, K>(ref key)] = (V)value;
    void IWeakHolder.ClearDead() { foreach (K k in _entries.Keys) if (!Ref.IsMarked(KeyOf(k))) _entries.Remove(k); }

    public bool TryGetValue(K k, out V v) { lock (_entries) return _entries.TryGetValue(k, out v!); }
    public void Add(K k, V v) { lock (_entries) _entries.Add(k, v); }
    public bool TryAdd(K k, V v) { lock (_entries) return _entries.TryAdd(k, v); }
    public void AddOrUpdate(K k, V v) { lock (_entries) _entries[k] = v; }
    public bool Remove(K k) { lock (_entries) return _entries.Remove(k); }
    public bool Remove(K k, out V v) { lock (_entries) return _entries.Remove(k, out v!); }
    public void Clear() { lock (_entries) _entries.Clear(); }
    public V GetValue(K k, Func<K, V> f) => GetOrAdd(k, f);
    public V GetOrAdd(K k, Func<K, V> f) { lock (_entries) return _entries.TryGetValue(k, out V? v) ? v : _entries[k] = f(k); }
    public V GetOrAdd(K k, V v) { lock (_entries) return _entries.TryGetValue(k, out V? old) ? old : _entries[k] = v; }
    public V GetOrCreateValue(K k) => GetOrAdd(k, static _ => Activator.CreateInstance<V>());
    public IEnumerator<KeyValuePair<K, V>> GetEnumerator() { lock (_entries) return ((IEnumerable<KeyValuePair<K, V>>)_entries.ToArray()).GetEnumerator(); }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
