// Port of src/execution/stack-guard.{h,cc}.
//
// V8 compares the machine stack pointer against a limit that interrupts lower
// to force a slow path. V8Sharp has two stacks: the native (.NET) stack, which
// is checked with RuntimeHelpers.TryEnsureSufficientExecutionStack, and the
// isolate's register stack (architecture.md section 7), which the interpreter
// checks itself. Interrupt requests are a flag word, as in V8, set from any
// thread and handled at the next StackCheck (function entry, loop back edge).
using System.Runtime.CompilerServices;

namespace V8Sharp;

/// <summary>V8's StackGuard: stack overflow checks and interrupt requests.</summary>
public sealed class StackGuard(Isolate isolate)
{
    /// <summary>StackGuard::InterruptFlag (INTERRUPT_LIST).</summary>
    [Flags]
    public enum InterruptFlag : uint
    {
        TERMINATE_EXECUTION = 1 << 0,
        GC_REQUEST = 1 << 1,
        INSTALL_CODE = 1 << 2,
        INSTALL_BASELINE_CODE = 1 << 3,
        API_INTERRUPT = 1 << 4,
        DEOPT_MARKED_ALLOCATION_SITES = 1 << 5,
        GROW_SHARED_MEMORY = 1 << 6,
        LOG_WASM_CODE = 1 << 7,
        WASM_CODE_GC = 1 << 8,
        INSTALL_MAGLEV_CODE = 1 << 9,
        GLOBAL_SAFEPOINT = 1 << 10,
        START_INCREMENTAL_MARKING = 1 << 11,
        ALL_INTERRUPTS = (1 << 12) - 1,
    }

    readonly Isolate _isolate = isolate;
    // The flag word lives on the pinned object heap: native Maglev code polls
    // it at loop back edges through its fixed address (MaglevNativeCode).
    readonly int[] _interruptFlagsBox = GC.AllocateArray<int>(1, pinned: true);

    ref int _interruptFlags
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_interruptFlagsBox);
    }

    nint _interruptFlagsAddress;

    /// <summary>The address of the interrupt flag word (pinned).</summary>
    internal nint InterruptFlagsAddress => _interruptFlagsAddress != 0
        ? _interruptFlagsAddress
        : _interruptFlagsAddress = System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(_interruptFlagsBox, 0);
    readonly Queue<(Action<Isolate, object?> Callback, object? Data)> _apiInterrupts = new();

    /// <summary>True if any interrupt is requested (V8: the JS stack limit was lowered).</summary>
    public bool HasPendingInterrupts
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Volatile.Read(ref _interruptFlags) != 0;
    }

    /// <summary>
    /// V8Sharp: a pending interrupt other than code installation (which a
    /// loop without calls cannot observe, and which the next function entry
    /// or interpreted back edge serves).
    /// </summary>
    public bool HasUndeferrableInterrupts
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (Volatile.Read(ref _interruptFlags) &
                ~(int)(InterruptFlag.INSTALL_CODE | InterruptFlag.INSTALL_BASELINE_CODE | InterruptFlag.INSTALL_MAGLEV_CODE)) != 0;
    }

    public bool CheckInterrupt(InterruptFlag flag) => (Volatile.Read(ref _interruptFlags) & (int)flag) != 0;

    public void RequestInterrupt(InterruptFlag flag)
    {
        int current, updated;
        do
        {
            current = Volatile.Read(ref _interruptFlags);
            updated = current | (int)flag;
        } while (Interlocked.CompareExchange(ref _interruptFlags, updated, current) != current);
        // StackGuard::set_interrupt_limits: entries now fail their stack check.
        Volatile.Write(ref _isolate.RegisterStackInterruptLimit, 0);
    }

    public void ClearInterrupt(InterruptFlag flag)
    {
        int current, updated;
        do
        {
            current = Volatile.Read(ref _interruptFlags);
            updated = current & ~(int)flag;
        } while (Interlocked.CompareExchange(ref _interruptFlags, updated, current) != current);
        SyncInterruptLimit();
    }

    /// <summary>
    /// StackGuard::reset_limits: the isolate's interrupt limit back to the
    /// real limit unless an interrupt is (still, or again) pending. A request
    /// from another thread that races with this can leave the limit lowered
    /// with no interrupt pending; the next slow entry then calls this again.
    /// </summary>
    public void SyncInterruptLimit()
    {
        Interlocked.Exchange(ref _isolate.RegisterStackInterruptLimit, _isolate.RegisterStackLimit);
        if (Volatile.Read(ref _interruptFlags) != 0) Volatile.Write(ref _isolate.RegisterStackInterruptLimit, 0);
    }

    /// <summary>Clears the part of the stack that the next calls will use. (The managed engine has no use for it.)</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static void ClearUnusedStack()
    {
#if V8SHARP_NATIVE_HEAP
        Span<byte> below = stackalloc byte[64 << 10];
        below.Clear();
        GC.KeepAlive(below[^1] == 0 ? null : s_dummy);
#endif
    }
#if V8SHARP_NATIVE_HEAP
    static readonly object s_dummy = new();
#endif

    /// <summary>Monitor.Wait, during which another thread can collect garbage (V8: a ParkedScope).</summary>
    public static void WaitFor(object monitor, int milliseconds = Timeout.Infinite)
    {
#if V8SHARP_NATIVE_HEAP
        Ref.Wait(() => Monitor.Wait(monitor, milliseconds));
#else
        Monitor.Wait(monitor, milliseconds);
#endif
    }

    /// <summary>Runs what may block and uses no JavaScript value, likewise. For hosts with several isolates.</summary>
    public static void RunBlocking(Action action)
    {
#if V8SHARP_NATIVE_HEAP
        Ref.Wait(action);
#else
        action();
#endif
    }

    /// <summary>Thread.Join, likewise.</summary>
    public static void WaitFor(Thread thread)
    {
#if V8SHARP_NATIVE_HEAP
        Ref.Wait(thread.Join);
#else
        thread.Join();
#endif
    }

    public bool CheckTerminateExecution() => CheckInterrupt(InterruptFlag.TERMINATE_EXECUTION);
    public void RequestTerminateExecution() => RequestInterrupt(InterruptFlag.TERMINATE_EXECUTION);
    public void ClearTerminateExecution() => ClearInterrupt(InterruptFlag.TERMINATE_EXECUTION);

    /// <summary>Isolate::RequestInterrupt: runs <paramref name="callback"/> at the next interrupt check.</summary>
    public void RequestApiInterrupt(Action<Isolate, object?> callback, object? data)
    {
        lock (_apiInterrupts) _apiInterrupts.Enqueue((callback, data));
        RequestInterrupt(InterruptFlag.API_INTERRUPT);
    }

    /// <summary>
    /// StackGuard::HandleInterrupts: processes (and clears) pending interrupts.
    /// A termination request throws the uncatchable termination exception.
    /// </summary>
    public JSValue HandleInterrupts()
    {
        int flags = Interlocked.Exchange(ref _interruptFlags, 0);
        SyncInterruptLimit();
#if V8SHARP_NATIVE_HEAP
        if ((flags & (int)InterruptFlag.GLOBAL_SAFEPOINT) != 0) Ref.Safepoint();
#endif
        if ((flags & (int)InterruptFlag.TERMINATE_EXECUTION) != 0)
        {
            return _isolate.TerminateExecution();
        }
        if ((flags & (int)InterruptFlag.INSTALL_BASELINE_CODE) != 0)
        {
            _isolate.BaselineBatchCompiler.InstallBatch();
        }
        if ((flags & (int)InterruptFlag.INSTALL_MAGLEV_CODE) != 0)
        {
            Maglev.MaglevCompiler.InstallConcurrentCode(_isolate);
        }
        if ((flags & (int)InterruptFlag.API_INTERRUPT) != 0)
        {
            InvokeApiInterruptCallbacks();
        }
        return JSValue.Undefined;
    }

    void InvokeApiInterruptCallbacks()
    {
        while (true)
        {
            (Action<Isolate, object?> Callback, object? Data) entry;
            lock (_apiInterrupts)
            {
                if (_apiInterrupts.Count == 0) return;
                entry = _apiInterrupts.Dequeue();
            }
            entry.Callback(_isolate, entry.Data);
        }
    }

    /// <summary>
    /// StackLimitCheck::HasOverflowed for the native stack. V8 compares against
    /// the real C limit; .NET tells us whether enough stack remains.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasOverflowed() => !RuntimeHelpers.TryEnsureSufficientExecutionStack();

    /// <summary>
    /// STACK_CHECK: throws V8's RangeError on stack overflow and handles
    /// pending interrupts. Runtime functions that recurse call this.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void StackCheck(Isolate isolate)
    {
        if (IsOverBudget(isolate) || HasOverflowed()) isolate.StackOverflow();
        if (HasPendingInterrupts) HandleInterrupts();
    }

    /// <summary>
    /// How much .NET stack the engine's own recursion may take, as a multiple of --stack-size. JavaScript recursion ends at the
    /// register stack's limit, but recursion that stays in the runtime (a proxy whose handler inherits from it) takes no
    /// registers, and would otherwise use all of the thread's stack: a million frames on the shell's 256 MB, which take
    /// seconds to unwind. The multiple leaves room for the deepest recursion that alternates between JavaScript and builtins.
    /// </summary>
    const int kNativeStackBudgetFactor = 32;

    /// <summary>The highest stack address that a check has seen on this thread, about where the thread entered the engine.</summary>
    [ThreadStatic] static nint t_stackBase;

    static bool IsOverBudget(Isolate isolate)
    {
        // The address of a local, as in ParserBase.GetCurrentStackPosition.
        byte local = 0;
        nint position = Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref local);
        nint used = t_stackBase - position;
        if (used < 0)
        {
            t_stackBase = position;
            return false;
        }
        return used > (long)isolate.Flags.stack_size * 1024 * kNativeStackBudgetFactor;
    }
}
