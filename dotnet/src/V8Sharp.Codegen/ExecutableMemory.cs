// The executable memory the native Maglev backend's code lives in: V8's
// CodeRange (src/heap/code-range.cc) reduced to what V8Sharp needs, reserved
// through the platform layer's OS::Allocate (src/base/platform/platform-posix.cc,
// mmap with PROT_EXEC). From Ryu's ExecutableMemory (MIT, THIRD_PARTY_NOTICES.md).
//
// Code is bump-allocated in chunks of read/write/execute memory. V8 collects
// unreachable Code objects with the heap; V8Sharp's engine over .NET objects
// keeps native code for the life of the process, the one over the native heap
// until its isolate is disposed of (Free). Both stop generating native code
// when the budget (kMaxBytes) is spent (deviations.md, "Native Maglev
// backend"). Platform has the parts that depend on the system. The native
// Maglev backend generates code for Linux on x64 only; elsewhere Supported is
// false and the IL backend is used.
using System.Runtime.InteropServices;

namespace V8Sharp.Codegen;

public static unsafe class ExecutableMemory
{
    const long kChunkBytes = 16L << 20;
    /// <summary>The most native code a process generates.</summary>
    public const long kMaxBytes = 512L << 20;

    /// <summary>True if this host can run the native Maglev backend's code (Linux on x64).</summary>
    public static bool Supported { get; } = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    static readonly object s_lock = new();
    static byte* s_chunk;
    static long s_chunkUsed = kChunkBytes;
    static long s_total;

    static readonly List<(nint Start, int Size)> s_free = [];

    public static long BytesUsed => Volatile.Read(ref s_total);

    /// <summary>
    /// Copies <paramref name="code"/> into executable memory (16-byte aligned)
    /// and returns its address, or 0 when the budget is spent or the system refuses.
    /// Safe to call from several threads.
    /// </summary>
    public static nint Add(ReadOnlySpan<byte> code)
    {
        if (!Platform.Supported || code.Length > kChunkBytes) return 0;
        lock (s_lock)
        {
            int size = (code.Length + 15) & ~15;
            for (int i = s_free.Count - 1; i >= 0; i--)
            {
                var (start, room) = s_free[i];
                if (room < size) continue;
                if (room == size) s_free.RemoveAt(i); else s_free[i] = (start + size, room - size);
                Platform.WriteCode(start, code);
                return start;
            }
            long at = (s_chunkUsed + 15) & ~15L;
            if (at + code.Length > kChunkBytes)
            {
                if (s_total + kChunkBytes > kMaxBytes) return 0;
                nint p = Platform.AllocateExecutable((ulong)kChunkBytes);
                if (p == 0) return 0;
                s_chunk = (byte*)p;
                s_total += kChunkBytes;
                at = 0;
            }
            byte* dst = s_chunk + at;
            Platform.WriteCode((nint)dst, code);
            s_chunkUsed = at + code.Length;
            return (nint)dst;
        }
    }

    /// <summary>Gives the memory of pieces of code back, which nothing will run again.</summary>
    public static void Free(IEnumerable<(nint Address, int Size)> code)
    {
        lock (s_lock)
        {
            s_free.AddRange(code.Select(static c => (c.Address, (c.Size + 15) & ~15)));
            s_free.Sort();
            int n = 0;
            foreach (var x in s_free.ToArray())
            {
                if (n > 0 && s_free[n - 1] is var last && last.Start + last.Size == x.Start) s_free[n - 1] = (last.Start, last.Size + x.Size);
                else s_free[n++] = x;
            }
            s_free.RemoveRange(n, s_free.Count - n);
        }
    }
}
