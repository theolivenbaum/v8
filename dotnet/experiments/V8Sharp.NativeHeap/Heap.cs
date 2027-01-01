// The heap of the experiment: V8's pointer-compression cage (a 4 GB aligned
// reservation, values are 32-bit tagged words: a Smi with bit 0 clear or a
// pointer with bit 0 set), a copying young generation (src/heap/scavenger.cc),
// a mark-sweep old space (src/heap/mark-compact.cc without compaction) and
// conservative stack scanning (src/heap/conservative-stack-visitor-inl.h):
// objects the machine stack points to are pinned, so neither C# nor generated
// code needs handles or stack maps.
//
// Simplified against V8: one thread, every survivor of a scavenge is promoted
// (V8 copies within the young generation once first), stop-the-world marking.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;

namespace V8Sharp.NativeHeap;

/// <summary>What generated code reaches through r13 (V8's IsolateData). The dispatch table follows it.</summary>
[StructLayout(LayoutKind.Sequential)]
unsafe struct Roots
{
    public uint Top, Limit;             // the young allocation area (offsets in the cage)
    public ulong Handler;               // the stack pointer of the innermost JSEntry
    public ulong StackLimit;
    public const int kTop = 0, kLimit = 4, kHandler = 8, kStackLimit = 16, kDispatchTable = 64, kFormalCounts = kDispatchTable + 8 * kMaxFunctions;
    public const int kMaxFunctions = 4096;
}

static unsafe class Heap
{
    public const int kPageBits = 18, kPageSize = 1 << kPageBits;
    // Page header: flags, end of the allocated part, dirty; then a remembered-slot and a mark bitmap, one bit per word.
    public const int kFlags = 0, kEnd = 4, kDirty = 8, kSlots = 64, kMarks = kSlots + kPageSize / 32, kHeader = kMarks + kPageSize / 32;
    public const uint kYoung = 1, kLarge = 2, kOld = 4, kPermanent = 8;
    public const int kMaxRegular = 128 << 10;
    const int kPages = 1 << (32 - kPageBits);

    public static readonly byte* Base = Reserve();
    public static readonly Roots* R = (Roots*)NativeMemory.AllocZeroed(Jit.kStubTable + 1024);

    static readonly int[] s_owner = new int[kPages];        // page -> first page of its object run, 0 = free
    static int s_nextPage = 1;
    static readonly Stack<int> s_freePages = new();
    static readonly List<int> s_old = [], s_permanent = [], s_large = [];
    static int[] s_nursery = [];
    static int s_nurseryIndex;
    static List<int> s_quarantine = [];                     // young pages kept for their pinned objects
    static uint s_permTop, s_permEnd, s_oldTop, s_oldEnd;
    static readonly Stack<(uint, uint)> s_spans = new();
    static long s_oldBytes, s_oldLimit = 64 << 20;

    /// <summary>The interpreter's registers: a precise root range.</summary>
    public static readonly uint* JsStack = (uint*)NativeMemory.AllocZeroed(16 << 20);
    public static uint* JsStackTop = JsStack;
    public static readonly List<nint> ExactRoots = [];      // addresses of value cells in native memory
    static byte* s_stackBase;
    public static byte* StackBase => s_stackBase;
    public static ulong RealStackLimit => (ulong)s_stackBase - (4 << 20);
    static delegate* unmanaged<nint, void> s_scanTrampoline;

    public static int Scavenges, Majors, PinnedObjects;
    public static double GcMs;
    /// <summary>The stress test: every n-th allocation from a slow path collects, and every allocation takes the slow path.</summary>
    public static int Stress;
    public static bool StressMajor;
    static int s_stressCount;

    [DllImport("libc", SetLastError = true)] static extern nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);

    static byte* Reserve()
    {
        nint p = mmap(0, unchecked((nuint)(8L << 30)), 3, 0x4022 /* PRIVATE | ANONYMOUS | NORESERVE */, -1, 0);
        if (p == -1) throw new OutOfMemoryException("cage");
        return (byte*)((p + 0xFFFFFFFF) & ~0xFFFFFFFFL);
    }

    public static void Init(int nurseryMb, byte* stackBase)
    {
        s_stackBase = stackBase;
        R->StackLimit = RealStackLimit;
        s_nursery = new int[nurseryMb * 1024 * 1024 / kPageSize];
        for (int i = 0; i < s_nursery.Length; i++) s_nursery[i] = NewPage(kYoung);
        SetYoungPage(0);
        // PushAllRegistersAndIterateStack (src/heap/base/asm/x64): callee-saved
        // registers go to the stack, where the scan sees them.
        var a = new Assembler();
        foreach (var r in new[] { Register.rbp, Register.rbx, Register.r12, Register.r13, Register.r14, Register.r15 }) a.Pushq(r);
        a.Movq(Register.rsi, Register.rsp); a.Movq(Register.rax, Register.rdi); a.Movq(Register.rdi, Register.rsi);
        a.Subq(Register.rsp, 8); a.Call(Register.rax); a.Addq(Register.rsp, 8);
        foreach (var r in new[] { Register.r15, Register.r14, Register.r13, Register.r12, Register.rbx, Register.rbp }) a.Popq(r);
        a.Ret();
        s_scanTrampoline = (delegate* unmanaged<nint, void>)ExecutableMemory.Add(a.Code);
    }

    // ---- Words ---------------------------------------------------------------------------------------------------

    /// <summary>A word of the object <paramref name="t"/> points to; offsets are V8's, from the untagged address.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ref uint At(uint t, int offset) => ref *(uint*)(Base + t - 1 + offset);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static byte* Address(uint t) => Base + t - 1;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] static byte* PageOf(uint t) => Base + (t & ~(uint)(kPageSize - 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] static uint Flags(uint t) => *(uint*)PageOf(t);
    public static bool IsYoung(uint t) => (t & 1) != 0 && (Flags(t) & kYoung) != 0;

    /// <summary>A store with the generational barrier (Heap::CombinedWriteBarrier).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(uint obj, int offset, uint value)
    {
        At(obj, offset) = value;
        if ((value & 1) != 0 && (Flags(obj) & kYoung) == 0 && (Flags(value) & kYoung) != 0) Record(obj, offset);
    }

    public static void Record(uint obj, int offset)
    {
        byte* page = PageOf(obj);
        *(uint*)(page + kDirty) = 1;
        if ((*(uint*)page & kLarge) != 0) return;           // rescanned as a whole
        uint word = ((obj - 1 + (uint)offset) & (kPageSize - 1)) >> 2;
        ((uint*)(page + kSlots))[word >> 5] |= 1u << (int)(word & 31);
    }

    // ---- Allocation ----------------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Alloc(int bytes)
    {
        uint t = R->Top, e = t + (uint)bytes;
        if (e > R->Limit) return AllocSlow(bytes);
        R->Top = e;
        return t | 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint AllocSlow(int bytes)
    {
        if (bytes > kMaxRegular) return AllocLarge(bytes);
        if (Stress > 0 && ++s_stressCount % Stress == 0) Collect(major: StressMajor && s_stressCount / Stress % 8 == 0);
        else if (*(uint*)(PageOf(R->Top - 1) + kEnd) is var end && R->Top + (uint)bytes > end)
        {
            if (s_nurseryIndex + 1 < s_nursery.Length) { ClosePage(); SetYoungPage(s_nurseryIndex + 1); }
            else Collect();
        }
        uint t = R->Top;
        R->Top = t + (uint)bytes;
        if (Stress > 0) R->Limit = R->Top;
        return t | 1;
    }

    static uint AllocLarge(int bytes)
    {
        int n = (bytes + kHeader + kPageSize - 1) >> kPageBits;
        if ((s_oldBytes += bytes) > s_oldLimit) Collect(major: true);
        int first = s_nextPage; s_nextPage += n;
        if (s_nextPage > kPages) throw new OutOfMemoryException("heap");
        for (int i = 0; i < n; i++) s_owner[first + i] = first;
        byte* p = Base + ((long)first << kPageBits);
        uint at = ((uint)first << kPageBits) + kHeader;
        *(uint*)p = kLarge | kOld; *(uint*)(p + kEnd) = at + (uint)bytes; *(uint*)(p + kDirty) = 1;
        s_large.Add(first);
        return at | 1;
    }

    /// <summary>Memory that is never freed or moved: maps, oddballs, internalized strings, constants.</summary>
    public static uint AllocPermanent(int bytes)
    {
        if (bytes > kMaxRegular) return AllocLarge(bytes);
        if (s_permTop + bytes > s_permEnd)
        {
            int page = NewPage(kPermanent | kOld);
            s_permanent.Add(page);
            s_permTop = ((uint)page << kPageBits) + kHeader; s_permEnd = (uint)(page + 1) << kPageBits;
        }
        uint t = s_permTop;
        s_permTop += (uint)bytes;
        *(uint*)(PageOf(t) + kEnd) = s_permTop;
        return t | 1;
    }

    static int NewPage(uint flags)
    {
        if (!s_freePages.TryPop(out int page)) page = s_nextPage++;
        if (page >= kPages) throw new OutOfMemoryException("heap");
        s_owner[page] = page;
        byte* p = Base + ((long)page << kPageBits);
        Unsafe.InitBlock(p, 0, kHeader);
        *(uint*)p = flags;
        *(uint*)(p + kEnd) = ((uint)page << kPageBits) + kHeader;
        return page;
    }

    static void SetYoungPage(int index)
    {
        s_nurseryIndex = index;
        uint start = (uint)s_nursery[index] << kPageBits;
        *(uint*)(Base + start + kEnd) = start + kPageSize;
        R->Top = start + kHeader;
        R->Limit = Stress > 0 ? R->Top : start + kPageSize;
    }

    /// <summary>Makes the current page iterable: its end is the allocation top.</summary>
    static void ClosePage() => *(uint*)(PageOf(R->Top - 1) + kEnd) = R->Top;

    static uint AllocOld(int bytes)
    {
        while (s_oldTop + bytes > s_oldEnd)
        {
            Filler(s_oldTop, s_oldEnd);
            if (s_spans.TryPop(out var span)) { (s_oldTop, s_oldEnd) = span; continue; }
            int page = NewPage(kOld);
            s_old.Add(page);
            s_oldTop = ((uint)page << kPageBits) + kHeader; s_oldEnd = (uint)(page + 1) << kPageBits;
            *(uint*)(PageOf(s_oldTop) + kEnd) = s_oldEnd;
        }
        uint t = s_oldTop;
        s_oldTop += (uint)bytes;
        s_oldBytes += bytes;
        return t;
    }

    static void Filler(uint from, uint to)
    {
        if (from == to) return;
        *(uint*)(Base + from) = to - from == 4 ? Map.OneWordFiller : Map.FreeSpace;
        if (to - from > 4) *(uint*)(Base + from + 4) = to - from;
    }

    // ---- Collection ----------------------------------------------------------------------------------------------

    static readonly List<uint> s_candidates = [];
    static readonly List<uint> s_work = [];
    static bool s_scanAll;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Collect(bool major = false, bool promotePinned = false)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        ClosePage();
        Scavenge(promotePinned);
        if (major || s_oldBytes > s_oldLimit) MarkSweep();
        // The pages are empty now: a stale word on the stack must not find the forwarding addresses in them.
        for (int i = 0; i <= s_nurseryIndex; i++) *(uint*)(Base + ((long)s_nursery[i] << kPageBits) + kEnd) = ((uint)s_nursery[i] << kPageBits) + kHeader;
        SetYoungPage(0);
        GcMs += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    [UnmanagedCallersOnly]
    static void ScanStack(nint sp)
    {
        uint cage = (uint)((ulong)Base >> 32);
        for (ulong* p = (ulong*)sp; p < (ulong*)s_stackBase; p++)
        {
            ulong w = *p;
            uint low = (uint)w, high = (uint)(w >> 32);
            Candidate(low);                                 // a full address or a compressed value
            if (high != cage && high != 0) Candidate(high); // two compressed values in one word
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void Candidate(uint address)
    {
        int owner = s_owner[address >> kPageBits];
        if (owner == 0 || (address & 3) > 1) return;
        uint flags = *(uint*)(Base + ((long)owner << kPageBits));
        if (s_scanAll ? (flags & kPermanent) == 0 : (flags & kYoung) != 0) s_candidates.Add(address);
    }

    static void CollectCandidates(bool all)
    {
        s_candidates.Clear();
        s_scanAll = all;
        s_scanTrampoline((nint)(delegate* unmanaged<nint, void>)&ScanStack);
        s_candidates.Sort();
    }

    /// <summary>ConservativeStackVisitor::FindBasePtr for all candidates: calls back with each object pointed into, once.</summary>
    static void ForEachCandidateObject(delegate*<uint, void> found)
    {
        uint page = 0, obj = 0, next = 0, end = 0;
        foreach (uint c in s_candidates)
        {
            uint p = (uint)s_owner[c >> kPageBits];
            if (p != page)
            {
                page = p; next = (p << kPageBits) + kHeader; obj = 0;
                end = *(uint*)(Base + (p << kPageBits) + kEnd);
            }
            if (c < next && obj != 0) continue;             // in the object already found
            if (c < (p << kPageBits) + kHeader || c >= end) continue;
            while (next <= c) { obj = next; next += (uint)Map.SizeOf(Base + next); }
            uint map = *(uint*)(Base + obj);
            if (map != Map.FreeSpace && map != Map.OneWordFiller) found(obj); 
        }
    }

    static bool Marked(uint address)
    {
        uint w = (address & (kPageSize - 1)) >> 2;
        return (((uint*)(PageOf(address) + kMarks))[w >> 5] >> (int)(w & 31) & 1) != 0;
    }

    static bool TryMark(uint address)
    {
        uint w = (address & (kPageSize - 1)) >> 2;
        ref uint bits = ref ((uint*)(PageOf(address) + kMarks))[w >> 5];
        uint bit = 1u << (int)(w & 31);
        if ((bits & bit) != 0) return false;
        bits |= bit;
        return true;
    }

    static void Pin(uint address) { if (TryMark(address)) { s_work.Add(address); PinnedObjects++; } }

    /// <summary>Scavenger::ScavengeObject: the new value of a slot.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool Scavenge(uint* slot)
    {
        uint t = *slot;
        if ((t & 1) == 0 || (Flags(t) & kYoung) == 0) return false;
        uint to = *slot = Evacuate(t);
        return to == t;                                     // pinned: it stays young, so the slot stays in the remembered set
    }

    static uint Evacuate(uint t)
    {
        uint address = t - 1;
        byte* from = Base + address;
        uint map = *(uint*)from;
        if ((map & 1) == 0) return map | 1;                 // the forwarding address
        if (Marked(address)) return t;                      // pinned
        int size = Map.SizeOf(from);
        uint to = AllocOld(size);
        Unsafe.CopyBlockUnaligned(Base + to, from, (uint)size);
        *(uint*)from = to;
        s_work.Add(to);
        return to | 1;
    }

    static void Scavenge(bool promotePinned)
    {
        Scavenges++;
        CollectCandidates(all: false);
        ForEachCandidateObject(&Pin);
        for (uint* p = JsStack; p < JsStackTop; p++) Scavenge(p);
        foreach (nint root in ExactRoots) Scavenge((uint*)root);
        ScavengeSlots(s_old); ScavengeSlots(s_permanent);
        foreach (int page in s_large)
        {
            byte* p = Base + ((long)page << kPageBits);
            if (*(uint*)(p + kDirty) == 0) continue;
            *(uint*)(p + kDirty) = 0;
            if (VisitSlots(((uint)page << kPageBits) + kHeader, mark: false)) *(uint*)(p + kDirty) = 1;
        }
        while (s_work.Count > 0)
        {
            uint o = s_work[^1];
            s_work.RemoveAt(s_work.Count - 1);
            VisitSlots(o, mark: false);
        }
        // Pages with pinned objects are set aside, still young: at the next scavenge what is not pinned any more moves out
        // (V8's quarantined pages). For code that embeds addresses they become old pages in place instead.
        List<int> before = s_quarantine;
        s_quarantine = [];
        foreach (int page in before)
            if (HasMarks(page)) KeepPinned(page, promotePinned); else { s_owner[page] = 0; s_freePages.Push(page); }
        for (int i = 0; i <= s_nurseryIndex; i++)
        {
            if (!HasMarks(s_nursery[i])) continue;
            KeepPinned(s_nursery[i], promotePinned);
            s_nursery[i] = NewPage(kYoung);
        }
    }

    static bool HasMarks(int page) => new ReadOnlySpan<byte>(Base + ((long)page << kPageBits) + kMarks, kPageSize / 32).ContainsAnyExcept((byte)0);

    static void KeepPinned(int page, bool promote)
    {
        if (promote) { *(uint*)(Base + ((long)page << kPageBits)) = kOld; s_old.Add(page); } else s_quarantine.Add(page);
        Sweep(page, old: promote);
    }

    static void ScavengeSlots(List<int> pages)
    {
        for (int i = 0, n = pages.Count; i < n; i++)        // (pages added meanwhile have no recorded slots)
        {
            byte* p = Base + ((long)pages[i] << kPageBits);
            if (*(uint*)(p + kDirty) == 0) continue;
            *(uint*)(p + kDirty) = 0;
            ulong* bits = (ulong*)(p + kSlots);
            for (int w = 0; w < kPageSize / 256; w++)
            {
                ulong keep = 0;
                for (ulong b = bits[w]; b != 0; b &= b - 1)
                    if (Scavenge((uint*)p + w * 64 + System.Numerics.BitOperations.TrailingZeroCount(b))) keep |= b & (0 - b);
                if ((bits[w] = keep) != 0) *(uint*)(p + kDirty) = 1;
            }
        }
    }

    /// <summary>Visits an object's slots; true if one of a scavenge still points to a young (pinned) object.</summary>
    static bool VisitSlots(uint address, bool mark)
    {
        byte* o = Base + address;
        uint type = Map.TypeOf(*(uint*)o);
        if (type == (uint)InstanceType.Map)
        {
            if (mark) MarkValue(((uint*)o)[Map.kPrototype / 4]);
            return false;
        }
        if (type < (uint)InstanceType.FirstWithPointers) return false;
        uint* p = (uint*)o + 1, end = (uint*)(o + Map.SizeOf(o));
        if (mark) { for (; p < end; p++) MarkValue(*p); return false; }
        bool young = false, record = (Flags(address) & (kYoung | kLarge)) == 0;
        for (; p < end; p++) if (Scavenge(p)) { young = true; if (record) Record(address | 1, (int)((byte*)p - o)); }
        return young;
    }

    static void MarkValue(uint t) { if ((t & 1) != 0 && (Flags(t) & kPermanent) == 0) MarkObject(t - 1); }
    static void MarkObject(uint address) { if ((Flags(address) & kPermanent) == 0 && TryMark(address)) s_work.Add(address); }

    /// <summary>A full collection, right after a scavenge: of the young generation only quarantined pages are left.</summary>
    static void MarkSweep()
    {
        Majors++;
        Filler(s_oldTop, s_oldEnd);
        s_oldTop = s_oldEnd = 0;
        s_spans.Clear();
        foreach (int page in s_old.Concat(s_large).Concat(s_quarantine)) Unsafe.InitBlock(Base + ((long)page << kPageBits) + kMarks, 0, kPageSize / 32);
        CollectCandidates(all: true);
        ForEachCandidateObject(&MarkObject);
        for (uint* p = JsStack; p < JsStackTop; p++) MarkValue(*p);
        foreach (nint root in ExactRoots) MarkValue(*(uint*)root);
        foreach (int page in s_permanent)
        {
            uint at = ((uint)page << kPageBits) + kHeader, end = *(uint*)(Base + ((long)page << kPageBits) + kEnd);
            for (; at < end; at += (uint)Map.SizeOf(Base + at)) VisitSlots(at, mark: true);
        }
        while (s_work.Count > 0)
        {
            uint o = s_work[^1];
            s_work.RemoveAt(s_work.Count - 1);
            VisitSlots(o, mark: true);
        }
        foreach (int page in s_quarantine) Unsafe.InitBlock(Base + ((long)page << kPageBits) + kMarks, 0, kPageSize / 32);   // (the next scavenge frees what is dead there)
        s_oldBytes = 0;
        s_old.RemoveAll(static page =>
        {
            if (Sweep(page, old: true)) return false;
            s_owner[page] = 0; s_freePages.Push(page);
            return true;
        });
        s_large.RemoveAll(static page =>
        {
            uint at = ((uint)page << kPageBits) + kHeader;
            int n = s_owner.AsSpan(page).IndexOfAnyExcept(page);
            if (Marked(at)) { s_oldBytes += Map.SizeOf(Base + at); return false; }
            for (int i = 0; i < n; i++) { s_owner[page + i] = 0; s_freePages.Push(page + i); }
            return true;
        });
        s_oldLimit = Math.Max(64 << 20, s_oldBytes * 2);
    }

    /// <summary>Turns unmarked objects into free spans; false if nothing on the page is marked.</summary>
    static bool Sweep(int page, bool old)
    {
        byte* p = Base + ((long)page << kPageBits);
        uint at = ((uint)page << kPageBits) + kHeader, used = *(uint*)(p + kEnd), end = (uint)(page + 1) << kPageBits, free = at;
        bool any = false;
        int spans = s_spans.Count;
        void Free(uint from, uint to) { Filler(from, to); if (old && to - from >= 64) s_spans.Push((from, to)); }
        while (at < used)
        {
            uint map = *(uint*)(Base + at);
            uint size = (uint)((map & 1) == 0 ? Map.SizeOf(Base + map) : Map.SizeOf(Base + at));
            if (Marked(at)) { any = true; if (old) s_oldBytes += size; if (at > free) Free(free, at); free = at + size; }
            at += size;
        }
        if (!any) { while (s_spans.Count > spans) s_spans.Pop(); return false; }
        if (end > free) Free(free, end);
        *(uint*)(p + kEnd) = end;
        Unsafe.InitBlock(p + kMarks, 0, kPageSize / 32);
        return true;
    }

    /// <summary>The stress test's check: every pointer of every reachable page leads to an object with a map.</summary>
    public static void Verify()
    {
        foreach (int page in s_old.Concat(s_permanent).Concat(s_quarantine))
        {
            uint at = ((uint)page << kPageBits) + kHeader, end = *(uint*)(Base + ((long)page << kPageBits) + kEnd);
            while (at < end)
            {
                if (at >= s_oldTop && at < s_oldEnd) { at = s_oldEnd; continue; }
                byte* o = Base + at;
                if (!Map.IsMap(*(uint*)o)) throw new InvalidOperationException($"no map at {at:x}: {*(uint*)o:x}");
                int size = Map.SizeOf(o);
                if (Map.TypeOf(*(uint*)o) >= (uint)InstanceType.FirstWithPointers)
                    for (int i = 4; i < size; i += 4)
                    {
                        uint v = *(uint*)(o + i);
                        if ((v & 1) != 0 && (s_owner[v >> kPageBits] == 0 || !Map.IsMap(*(uint*)(Base + v - 1)))) throw new InvalidOperationException($"bad slot {at:x}+{i}: {v:x}");
                    }
                at += (uint)size;
            }
        }
    }
}
