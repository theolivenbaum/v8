// What the native heap and generated code need from the operating system and
// the processor: V8's src/base/platform/platform-{posix,darwin,win32}.cc,
// src/heap/base/asm/{x64,arm64}/push_registers_asm.cc and
// src/codegen/arm64/cpu-arm64.cc, for Linux, Windows and macOS on x64 and arm64.
//
// Unsafe: this is the boundary to the OS. The few machine code sequences are
// written as bytes because they have to exist before any assembler for the
// architecture does.
using System.Runtime.InteropServices;

namespace V8Sharp.Codegen;

public static unsafe class Platform
{
    static readonly bool s_windows = OperatingSystem.IsWindows(), s_mac = OperatingSystem.IsMacOS();
    static readonly bool s_arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;

    /// <summary>Whether this process can run a native heap.</summary>
    public static bool Supported { get; } = (s_windows || s_mac || OperatingSystem.IsLinux()) &&
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    // ---- Memory ------------------------------------------------------------

    const int PROT_READ = 1, PROT_WRITE = 2, PROT_EXEC = 4, MAP_PRIVATE = 2;
    static int MapAnonymous => s_mac ? 0x1000 : 0x20;
    static int MapNoReserve => s_mac ? 0x40 : 0x4000;
    const int MAP_JIT = 0x800;                              // macOS
    const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_DECOMMIT = 0x4000;
    const uint PAGE_READWRITE = 4, PAGE_EXECUTE_READWRITE = 0x40;

    [DllImport("libc", SetLastError = true)] static extern nint mmap(nint addr, nuint length, int prot, int flags, int fd, nint offset);
    [DllImport("libc", SetLastError = true)] static extern int mprotect(nint addr, nuint length, int prot);
    [DllImport("libc", SetLastError = true)] static extern int madvise(nint addr, nuint length, int advice);
    [DllImport("kernel32", SetLastError = true)] static extern nint VirtualAlloc(nint addr, nuint size, uint type, uint protect);
    [DllImport("kernel32", SetLastError = true)] static extern int VirtualFree(nint addr, nuint size, uint type);

    /// <summary>
    /// While collections are stressed, a use of memory that is not committed faults everywhere, as it always does on
    /// Windows. POSIX systems would read zeros and hide the bug.
    /// </summary>
    static readonly bool s_guard = !s_windows && Environment.GetEnvironmentVariable("V8SHARP_GC_STRESS") is { Length: > 0 } and not "0";

    /// <summary>Reserves address space aligned to <paramref name="alignment"/>; ranges need <see cref="Commit"/> before use.</summary>
    public static byte* Reserve(ulong size, ulong alignment)
    {
        nuint length = (nuint)(size + alignment);
        nint p = s_windows ? VirtualAlloc(0, length, MEM_RESERVE, PAGE_READWRITE)
            : mmap(0, length, s_guard ? 0 : PROT_READ | PROT_WRITE, MAP_PRIVATE | MapAnonymous | MapNoReserve, -1, 0);
        if (p is 0 or -1) throw new OutOfMemoryException("cannot reserve address space");
        return (byte*)(((ulong)p + alignment - 1) & ~(alignment - 1));
    }

    /// <summary>Makes every use of a reserved range that was never committed fault.</summary>
    public static void Protect(byte* p, ulong size)
    {
        if (!s_windows && mprotect((nint)p, (nuint)size, 0) != 0) throw new OutOfMemoryException("cannot protect memory");
    }

    /// <summary>Makes a reserved range usable. POSIX systems do it on first touch.</summary>
    public static void Commit(byte* p, ulong size)
    {
        if (s_windows && VirtualAlloc((nint)p, (nuint)size, MEM_COMMIT, PAGE_READWRITE) == 0) throw new OutOfMemoryException("cannot commit memory");
        if (!s_guard) return;
        nint mask = Environment.SystemPageSize - 1, start = (nint)p & ~mask;
        if (mprotect(start, (nuint)(((nint)p + (nint)size + mask & ~mask) - start), PROT_READ | PROT_WRITE) != 0) throw new OutOfMemoryException("cannot commit memory");
    }

    /// <summary>Gives a range's memory back. It needs <see cref="Commit"/> again; its contents are then unspecified.</summary>
    public static void Decommit(byte* p, ulong size)
    {
        if (s_windows) VirtualFree((nint)p, (nuint)size, MEM_DECOMMIT);
        else madvise((nint)p, (nuint)size, s_mac ? 5 /* MADV_FREE */ : 4 /* MADV_DONTNEED */);
    }

    // ---- Executable memory -------------------------------------------------

    [DllImport("libc")] static extern void pthread_jit_write_protect_np(int enabled);
    [DllImport("libc")] static extern void sys_icache_invalidate(nint start, nuint length);
    [DllImport("kernel32")] static extern nint GetCurrentProcess();
    [DllImport("kernel32")] static extern int FlushInstructionCache(nint process, nint address, nuint size);

    /// <summary>A range that can be executed, and written through <see cref="WriteCode"/>; 0 when the system refuses.</summary>
    internal static nint AllocateExecutable(ulong size)
    {
        if (s_windows) return VirtualAlloc(0, (nuint)size, MEM_RESERVE | MEM_COMMIT, PAGE_EXECUTE_READWRITE);
        nint p = mmap(0, (nuint)size, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MapAnonymous | (s_mac ? MAP_JIT : 0), -1, 0);
        return p == -1 ? 0 : p;
    }

    internal static void WriteCode(nint destination, ReadOnlySpan<byte> code)
    {
        bool protect = s_mac && s_arm64;                    // the kernel of Apple silicon never maps a page writable and executable for one thread
        if (protect) pthread_jit_write_protect_np(0);
        code.CopyTo(new Span<byte>((void*)destination, code.Length));
        if (protect) pthread_jit_write_protect_np(1);
        if (!s_arm64) return;                               // x64 keeps the instruction cache coherent
        if (s_mac) sys_icache_invalidate(destination, (nuint)code.Length);
        else if (s_windows) FlushInstructionCache(GetCurrentProcess(), destination, (nuint)code.Length);
        else FlushArm64Linux.Run(destination, destination + code.Length);
    }

    /// <summary>
    /// CpuFeatures::FlushICache. libc exports no such function on Linux, so the
    /// routine is machine code. Its own page is written before it is made
    /// executable, which makes the kernel synchronize the caches for it.
    /// </summary>
    static class FlushArm64Linux
    {
        static readonly delegate* unmanaged<nint, nint, void> s_flush = Create();
        public static void Run(nint start, nint end) => s_flush(start, end);

        static delegate* unmanaged<nint, nint, void> Create()
        {
            ReadOnlySpan<uint> code =
            [
                0x927CEC02,                                 // and  x2, x0, #~15
                0xD50B7B22, 0x91004042, 0xEB01005F, 0x54FFFFA3, // dc cvau, x2; add x2, x2, #16; cmp x2, x1; b.lo -12
                0xD5033B9F,                                 // dsb  ish
                0x927CEC02,
                0xD50B7522, 0x91004042, 0xEB01005F, 0x54FFFFA3, // ic ivau, x2; ...
                0xD5033B9F, 0xD5033FDF, 0xD65F03C0,         // dsb ish; isb; ret
            ];
            nuint page = (nuint)Environment.SystemPageSize;
            nint p = mmap(0, page, PROT_READ | PROT_WRITE, MAP_PRIVATE | MapAnonymous, -1, 0);
            if (p == -1) throw new OutOfMemoryException("code");
            code.CopyTo(new Span<uint>((void*)p, code.Length));
            if (mprotect(p, page, PROT_READ | PROT_EXEC) != 0) throw new PlatformNotSupportedException("mprotect");
            return (delegate* unmanaged<nint, nint, void>)p;
        }
    }

    // ---- The machine stack -------------------------------------------------

    [DllImport("libc")] static extern nint pthread_self();
    [DllImport("libc")] static extern int pthread_getattr_np(nint thread, byte* attributes);
    [DllImport("libc")] static extern int pthread_attr_getstack(byte* attributes, nint* address, nuint* size);
    [DllImport("libc")] static extern int pthread_attr_destroy(byte* attributes);
    [DllImport("libc")] static extern nint pthread_get_stackaddr_np(nint thread);
    [DllImport("libc")] static extern nuint pthread_get_stacksize_np(nint thread);
    [DllImport("kernel32")] static extern void GetCurrentThreadStackLimits(nint* low, nint* high);

    /// <summary>Stack::GetStackStart and the lowest address the current thread's stack can grow to.</summary>
    public static void GetStackBounds(out byte* low, out byte* high)
    {
        nint address; nuint size;
        if (s_windows)
        {
            nint top;
            GetCurrentThreadStackLimits(&address, &top);
            low = (byte*)address; high = (byte*)top;
            return;
        }
        if (s_mac)
        {
            nint self = pthread_self();
            high = (byte*)pthread_get_stackaddr_np(self);
            low = high - pthread_get_stacksize_np(self);
            return;
        }
        byte* attributes = stackalloc byte[256];            // pthread_attr_t is at most 64 bytes
        if (pthread_getattr_np(pthread_self(), attributes) != 0) throw new PlatformNotSupportedException("pthread_getattr_np");
        pthread_attr_getstack(attributes, &address, &size);
        pthread_attr_destroy(attributes);
        low = (byte*)address; high = low + size;
    }

    /// <summary>
    /// Windows gives a thread its stack page by page, and only to code that touches the pages in order
    /// (MacroAssembler::AllocateStackSpace probes each page). Generated code does not: it gets the pages before it runs.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void CommitStack(byte* low)
    {
        if (!s_windows) return;
        byte here = 0;
        byte* top = &here, end = top - low > kMostStack ? top - kMostStack : low + (64 << 10);
        for (byte* p = top; p > end; p -= 4096) Volatile.Read(ref *p);
    }
    const long kMostStack = 16 << 20;

    static readonly delegate* unmanaged<nint, void> s_pushRegisters = CreatePushRegisters();

    /// <summary>
    /// PushAllRegistersAndIterateStack: stores the callee-saved registers on the
    /// stack and calls <paramref name="callback"/> with the stack pointer, so that
    /// a scan from there sees values that callers hold only in registers.
    /// </summary>
    public static void IterateStack(delegate* unmanaged<nint, void> callback) => s_pushRegisters((nint)callback);

    static delegate* unmanaged<nint, void> CreatePushRegisters()
    {
        var code = new List<byte>();
        if (s_arm64)
        {
            void Emit(uint instruction) => code.AddRange(BitConverter.GetBytes(instruction));
            static uint Pair(uint op, uint r1, uint r2, int offset) => op | ((uint)(offset / 8) & 0x7F) << 15 | r2 << 10 | 31u << 5 | r1;
            const uint stp = 0xA9000000, ldp = 0xA9400000, stpD = 0x6D000000, ldpD = 0x6D400000;
            Emit(Pair(0xA9800000, 29, 30, -160));           // stp x29, x30, [sp, #-160]!
            Emit(0x910003FD);                               // mov x29, sp
            for (uint i = 0; i < 10; i += 2) Emit(Pair(stp, 19 + i, 20 + i, 16 + (int)i * 8));
            for (uint i = 0; i < 8; i += 2) Emit(Pair(stpD, 8 + i, 9 + i, 96 + (int)i * 8));
            Emit(0xAA0003E1); Emit(0x910003E0); Emit(0xD63F0020); // mov x1, x0; mov x0, sp; blr x1
            for (uint i = 0; i < 10; i += 2) Emit(Pair(ldp, 19 + i, 20 + i, 16 + (int)i * 8));
            for (uint i = 0; i < 8; i += 2) Emit(Pair(ldpD, 8 + i, 9 + i, 96 + (int)i * 8));
            Emit(Pair(0xA8C00000, 29, 30, 160));            // ldp x29, x30, [sp], #160
            Emit(0xD65F03C0);                               // ret
        }
        else if (s_windows)
        {
            // rbx, rbp, rsi, rdi, r12-r15 and xmm6-xmm15 are callee-saved.
            code.AddRange([0x53, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57]);
            code.AddRange([0x48, 0x81, 0xEC, 200, 0, 0, 0]); // sub rsp, 200: 160 for the xmm registers, 32 home space, 8 to align
            void Xmm(byte op)
            {
                for (int i = 6; i < 16; i++)
                {
                    if (i >= 8) code.Add(0x44);
                    code.AddRange([0x0F, op, (byte)(0x84 | (i & 7) << 3), 0x24, (byte)(32 + (i - 6) * 16), 0, 0, 0]); // movaps [rsp+disp32], xmm
                }
            }
            Xmm(0x29);
            code.AddRange([0x48, 0x89, 0xC8, 0x48, 0x8D, 0x4C, 0x24, 0x20, 0xFF, 0xD0]); // mov rax, rcx; lea rcx, [rsp+32]; call rax
            Xmm(0x28);
            code.AddRange([0x48, 0x81, 0xC4, 200, 0, 0, 0]);
            code.AddRange([0x41, 0x5F, 0x41, 0x5E, 0x41, 0x5D, 0x41, 0x5C, 0x5F, 0x5E, 0x5D, 0x5B, 0xC3]);
        }
        else
        {
            code.AddRange([0x55, 0x53, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57]); // push rbp, rbx, r12-r15
            code.AddRange([0x48, 0x89, 0xF8, 0x48, 0x89, 0xE7]);                         // mov rax, rdi; mov rdi, rsp
            code.AddRange([0x48, 0x83, 0xEC, 0x08, 0xFF, 0xD0, 0x48, 0x83, 0xC4, 0x08]); // sub rsp, 8; call rax; add rsp, 8
            code.AddRange([0x41, 0x5F, 0x41, 0x5E, 0x41, 0x5D, 0x41, 0x5C, 0x5B, 0x5D, 0xC3]);
        }
        nint p = ExecutableMemory.Add(CollectionsMarshal.AsSpan(code));
        if (p == 0) throw new PlatformNotSupportedException("no executable memory");
        return (delegate* unmanaged<nint, void>)p;
    }
}
