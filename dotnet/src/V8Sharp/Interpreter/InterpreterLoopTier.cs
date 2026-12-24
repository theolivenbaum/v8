// V8Sharp only: the interpreter's two copies of the dispatch loop. V8's
// bytecode handlers are compiled into its embedded builtins.
using System.Runtime.CompilerServices;

namespace V8Sharp.Interpreter;

/// <summary>
/// Whether InterpreterExecution.Loop is compiled, per operand scale. Loop is
/// AggressiveOptimization, which keeps it out of precompiled images: RyuJIT
/// takes about 30 ms for it, a quarter of the run time of a one-line script.
/// So a background thread compiles it, and StartupLoop, which is precompiled,
/// runs until then; its frames move to Loop at a JumpLoop or a return.
/// </summary>
static class InterpreterLoopTier
{
    static class State<TS>
    {
        public static volatile bool Ready;
        public static int Started;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsReady<TS>() where TS : struct, IOperandScale => State<TS>.Ready;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsReadyOrStart<TS>() where TS : struct, IOperandScale => State<TS>.Ready || Start<TS>();

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool Start<TS>() where TS : struct, IOperandScale
    {
        if (State<TS>.Started != 0 || Interlocked.Exchange(ref State<TS>.Started, 1) != 0) return State<TS>.Ready;
        new Thread(static () =>
        {
            RuntimeHelpers.PrepareMethod(((LoopEntry)InterpreterExecution.Loop<TS>).Method.MethodHandle, [typeof(TS).TypeHandle]);
            State<TS>.Ready = true;
        })
        { IsBackground = true, Name = "V8Sharp interpreter loop" }.Start();
        return false;
    }

    /// <summary>For tests: makes frames start in (false) or leave (true) StartupLoop. Loop itself always works.</summary>
    internal static void SetReadyForTesting(bool ready)
    {
        State<SingleScale>.Started = State<DoubleScale>.Started = State<QuadrupleScale>.Started = 1;
        State<SingleScale>.Ready = State<DoubleScale>.Ready = State<QuadrupleScale>.Ready = ready;
    }

    delegate JSValue LoopEntry(Isolate isolate, ref InterpreterState st);
}
