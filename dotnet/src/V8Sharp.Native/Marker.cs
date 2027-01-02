// Marking what the roots reach, on several threads: the role of MarkCompactCollector's MarkingVisitor and
// ConcurrentMarking's work lists (src/heap/marking-worklist.h). The mutator is stopped meanwhile.
//
// A worker has a stack of its own and gives half of it away when another has nothing to do. What needs .NET objects
// or the map of object starts is left to the collecting thread. Objects are fetched a few steps before they are
// looked at, since nearly each of them is a cache miss.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics.Arm;

namespace V8Sharp.Objects;

public static unsafe partial class Ref
{
    static class Marker
    {
        /// <summary>Marking starts on one thread; most collections of small heaps end there.</summary>
        const int kSerialObjects = 20000, kMaxWorkers = 4, kAhead = 8;

        static readonly int s_workers = int.TryParse(Environment.GetEnvironmentVariable("V8SHARP_GC_WORKERS"), out int n) ? n : Math.Min(Environment.ProcessorCount, kMaxWorkers);
        static Worker[]? s_all;
        static readonly Stack<uint[]> s_shared = new();
        static readonly SemaphoreSlim s_start = new(0);
        static int s_idle, s_sharedCount, s_running;
        static volatile bool s_done;

        interface IMode { static abstract bool Parallel { get; } }
        readonly struct Serial : IMode { public static bool Parallel => false; }
        readonly struct Shared : IMode { public static bool Parallel => true; }

        public static void Trace()
        {
            s_all ??= [new Worker()];
            Worker first = s_all[0];
            while (true)
            {
                while (s_work.TryPop(out uint p)) first.Push(p);
                if (first.Count == 0) return;
                if (!first.Run<Serial>(s_workers > 1 ? kSerialObjects : int.MaxValue)) InParallel();
                foreach (Worker w in s_all) w.Finish();
            }
        }

        static Action<int> s_job = null!;

        static void InParallel()
        {
            s_idle = 0; s_done = false;
            Parallel(int.MaxValue, static i => s_all![i].Run<Shared>(int.MaxValue));
        }

        /// <summary>Runs the job on this thread and, unless it may only have one, on the others.</summary>
        public static void Parallel(int most, Action<int> job)
        {
            if (most == 1 || s_workers == 1) { job(0); return; }
            s_all ??= [new Worker()];
            if (s_all.Length == 1)
            {
                Worker first = s_all[0];
                s_all = new Worker[s_workers];
                s_all[0] = first;
                for (int i = 1; i < s_workers; i++)
                {
                    int index = i;
                    s_all[i] = new Worker();
                    new Thread(() => { while (true) { s_start.Wait(); s_job(index); Interlocked.Decrement(ref s_running); } }) { IsBackground = true, Name = "V8Sharp marking" }.Start();
                }
            }
            s_job = job;
            s_running = s_workers - 1;
            s_start.Release(s_workers - 1);
            job(0);
            var spin = new SpinWait();
            while (Volatile.Read(ref s_running) != 0) spin.SpinOnce(-1);
        }

        sealed class Worker
        {
            /// <summary>Keeps workers out of each other's cache lines: they write their counts for every object.</summary>
            [InlineArray(128)] struct Padding { byte _; }
            Padding _before;
            uint* _stack = (uint*)NativeMemory.Alloc(4 << 12);
            int _capacity = 1 << 12, _count;
            readonly List<int> _slots = [];
            readonly List<uint> _candidates = [];
            Padding _after;

            public int Count => _count;
            public void Push(uint p)
            {
                if (_count == _capacity) _stack = (uint*)NativeMemory.Realloc(_stack, (nuint)(4L * (_capacity *= 2)));
                _stack[_count++] = p;
            }

            /// <summary>What only the collecting thread can trace.</summary>
            public void Finish()
            {
                foreach (uint v in _candidates) MarkCandidate(v);
                _candidates.Clear();
                foreach (int slot in _slots) TraceObject(Slot(slot));
                _slots.Clear();
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            void Mark<T>(uint v) where T : IMode
            {
                if ((v & 1) != 0 || v < kPageSize) return;
                ulong* marks = s_marks + (v >> 9);
                ulong bit = 1UL << (int)(v >> 3 & 63);
                if ((*marks & bit) != 0) return;
                if (T.Parallel) { if ((Interlocked.Or(ref *marks, bit) & bit) != 0) return; }
                else *marks |= bit;
                ref int page = ref s_pageMarked[v >> kPageBits];
                if (page != Collections) page = Collections;
                Push(v);
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            static void Prefetch(byte* p)
            {
                if (Sse.IsSupported) Sse.Prefetch0(p);
            }

            /// <summary>Marks until nothing is left, or so many objects were looked at: then it returns false.</summary>
            [MethodImpl(MethodImplOptions.AggressiveOptimization)] // (it is most of a collection, the first one too)
            public bool Run<T>(int limit) where T : IMode
            {
                uint* ahead = stackalloc uint[kAhead];
                new Span<uint>(ahead, kAhead).Clear();
                int waiting = 0, at = 0, steps = 0;
                uint arrayType = Dispatch.ArrayType;
                byte* heap = s_base;
                while (true)
                {
                    uint next = 0;
                    if (_count > 0)
                    {
                        next = _stack[--_count];
                        Prefetch(heap + next);
                        waiting++;
                    }
                    else if (waiting == 0)
                    {
                        if (!T.Parallel || !Take()) return true;
                        continue;
                    }
                    uint p = ahead[at];
                    ahead[at] = next;
                    at = (at + 1) & (kAhead - 1);
                    if (p == 0) continue;
                    waiting--;
                    if (T.Parallel) { if ((++steps & 63) == 0 && Volatile.Read(ref s_idle) > 0 && _count > 3) Give(); }
                    else if (++steps > limit)
                    {
                        Push(p);
                        for (int i = 0; i < kAhead; i++) if (ahead[i] != 0) Push(ahead[i]);
                        return false;
                    }

                    byte* o = heap + p;
                    uint type = *(ushort*)o;
                    if (type == arrayType)
                    {
                        uint* x = (uint*)(o + HeapArray<uint>.kData);
                        for (uint* end = x + *(uint*)(o + 4); x < end; x++) Mark<T>(*x);
                        continue;
                    }
                    foreach (short field in Dispatch.Pointers[type])
                    {
                        if (field >= 0) Mark<T>(*(uint*)(o + field));
                        else if (*(uint*)(o - field) is not 0 and uint v) _candidates.Add(v);
                    }
                    foreach (short field in Dispatch.Traced[type]) if (*(int*)(o + field) is not 0 and int slot) _slots.Add(slot);
                }
            }

            /// <summary>Gives the older half of the stack, which usually reaches more, to those that wait.</summary>
            void Give()
            {
                int n = _count / 2;
                uint[] part = new Span<uint>(_stack, n).ToArray();
                _count -= n;
                new Span<uint>(_stack + n, _count).CopyTo(new Span<uint>(_stack, _count));
                lock (s_shared) { s_shared.Push(part); s_sharedCount = s_shared.Count; }
            }

            bool Take()
            {
                bool idle = false;
                var spin = new SpinWait();
                while (true)
                {
                    if (Volatile.Read(ref s_sharedCount) > 0)
                        lock (s_shared)
                            if (s_shared.TryPop(out uint[]? part))
                            {
                                s_sharedCount = s_shared.Count;
                                if (idle) s_idle--;
                                foreach (uint p in part) Push(p);
                                return true;
                            }
                    if (!idle)
                    {
                        idle = true;
                        lock (s_shared) if (++s_idle == s_workers && s_shared.Count == 0) s_done = true;
                    }
                    if (s_done) return false;
                    spin.SpinOnce(-1);
                }
            }
        }
    }
}
