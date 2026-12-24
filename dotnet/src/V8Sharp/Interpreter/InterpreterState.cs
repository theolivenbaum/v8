// The register state of an executing interpreter frame and the operand
// decoding of src/interpreter/interpreter-assembler.cc (BytecodeOperand*,
// LoadRegisterAtOperandIndex ...).
//
// V8 generates one handler per bytecode and operand scale. V8Sharp has one
// dispatch loop written once over an operand-scale type parameter: the JIT
// specializes it for Single (the loop proper, constant operand offsets) and for
// Double/Quadruple, which the Single loop calls for one bytecode when it meets
// a Wide/ExtraWide prefix.
using System.Runtime.CompilerServices;

namespace V8Sharp.Interpreter;

/// <summary>An operand scale as a type, so the dispatch loop can be specialized per scale.</summary>
public interface IOperandScale
{
    /// <summary>The operand scale (1, 2 or 4).</summary>
    static abstract int Scale { get; }

    /// <summary>True for the prefixed scales: the loop executes one bytecode and returns.</summary>
    static abstract bool SingleStep { get; }
}

public struct SingleScale : IOperandScale
{
    public static int Scale => 1;
    public static bool SingleStep => false;
}

public struct DoubleScale : IOperandScale
{
    public static int Scale => 2;
    public static bool SingleStep => true;
}

public struct QuadrupleScale : IOperandScale
{
    public static int Scale => 4;
    public static bool SingleStep => true;
}

/// <summary>
/// The live state of an executing interpreter frame, spilled while a
/// prefixed bytecode runs and after an exception: the accumulator, the
/// current offset and which frame runs. Everything else about the frame
/// (function, bytecode, feedback vector, context, argument count) is in its
/// fixed slots (InterpreterFrames.cs), held once; the properties below read
/// and write them.
/// </summary>
public ref struct InterpreterState
{
    /// <summary>The isolate (kept here so the dispatch loop need not hold it in a register).</summary>
    public Isolate Isolate;
    public JSValue Accumulator;
    /// <summary>The offset of the current bytecode (after any prefix).</summary>
    public int Pc;
    /// <summary>The frame pointer (index into the register stack).</summary>
    public int Fp;
    /// <summary>
    /// Set with <see cref="Fp"/> and <see cref="Pc"/> by the paths that switch
    /// frames inside the dispatch loop (InterpreterInlineCalls: a call's
    /// entry, a return): the slot at Fp and the bytecode at Pc, which those
    /// paths have at hand, so the loop resumes with two loads instead of a
    /// chain of seven (isolate, register stack, the frame's bytecode slot,
    /// its bytes) ahead of the next dispatch.
    /// </summary>
    public ref JSValue ResumeFp;
    /// <summary>See <see cref="ResumeFp"/>.</summary>
    public ref byte ResumeIp;
    /// <summary>The index of this frame's record in Isolate.InterpreterFrames.</summary>
    public int FrameIndex;
    /// <summary>Set when the frame returned (Return / SuspendGenerator) during a single step.</summary>
    public bool Done;
    /// <summary>
    /// Set by JumpLoop when the function has baseline code: the frame leaves the
    /// dispatch loop and continues in baseline code at Pc (OSR to Sparkplug).
    /// </summary>
    public bool OsrToBaseline;
    /// <summary>
    /// Set by JumpLoop when OSR code is available for the loop: the frame
    /// leaves the dispatch loop and continues in the Maglev code (OsrCode) at Pc.
    /// </summary>
    public bool OsrToMaglev;
    /// <summary>Set by StartupLoop: the frame leaves it and continues in Loop at Pc.</summary>
    public bool SwitchLoop;
    public Maglev.MaglevCode? OsrCode;
    /// <summary>
    /// The frame record index of the frame this loop was entered for; frames
    /// above it up to <see cref="FrameIndex"/> are inline calls (the fields
    /// above describe the innermost one).
    /// </summary>
    public int BaseFrameIndex;

    /// <summary>The frame's fixed slots (the slot at <see cref="Fp"/>).</summary>
    public readonly ref JSValue FpRef
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref InterpreterRuntime.FrameRef(Isolate, Fp);
    }

    /// <summary>The frame's closure (fp - 5).</summary>
    public readonly JSFunction Function
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => InterpreterRuntime.FrameFunction(ref FpRef);
    }

    /// <summary>The frame's bytecode array (fp - 3).</summary>
    public readonly BytecodeArray Bytecode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => InterpreterRuntime.FrameBytecode(ref FpRef);
    }

    /// <summary>The frame's feedback vector (fp - 1), or null.</summary>
    public readonly FeedbackVector? FeedbackVector
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => InterpreterRuntime.FrameFeedbackVector(ref FpRef);
        set => Unsafe.Add(ref FpRef, InterpreterRuntime.kFeedbackVectorOffset) = value is null ? default(JSValue) : value;
    }

    /// <summary>The frame's current context (fp - 6, Register::current_context).</summary>
    public readonly Context Context
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => InterpreterRuntime.FrameContext(ref FpRef);
        set => Unsafe.Add(ref FpRef, InterpreterRuntime.kContextOffset) = value;
    }

    /// <summary>The actual argument count (fp - 4).</summary>
    public readonly int Argc
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => InterpreterRuntime.FrameArgc(ref FpRef);
    }
}

/// <summary>Operand decoding (little-endian, unaligned, as V8's BytecodeOperandReadUnaligned).</summary>
internal static class Operands
{
    /// <summary>A signed scalable operand (Reg, Imm) at <paramref name="offset"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Signed<TS>(ref byte code, int offset) where TS : struct, IOperandScale
    {
        // typeof tests fold at JIT time without an inlined call, which matters in
        // the dispatch loop: it exhausts the JIT's inlining budget.
        if (typeof(TS) == typeof(SingleScale)) return (sbyte)Unsafe.Add(ref code, offset);
        if (typeof(TS) == typeof(DoubleScale)) return Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref code, offset));
        return Unsafe.ReadUnaligned<int>(ref Unsafe.Add(ref code, offset));
    }

    /// <summary>An unsigned scalable operand (ConstantPoolIndex, FeedbackSlot, UImm, RegCount ...).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Unsigned<TS>(ref byte code, int offset) where TS : struct, IOperandScale
    {
        if (typeof(TS) == typeof(SingleScale)) return Unsafe.Add(ref code, offset);
        if (typeof(TS) == typeof(DoubleScale)) return Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref code, offset));
        return (int)Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref code, offset));
    }

    /// <summary>A fixed one-byte operand (Flag8, IntrinsicId, NativeContextIndex, AbortReason, EmbeddedFeedback).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Byte(ref byte code, int offset) => Unsafe.Add(ref code, offset);

    /// <summary>A fixed two-byte operand (Flag16, RuntimeId).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Short(ref byte code, int offset) => Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref code, offset));

    /// <summary>
    /// The register slot for a register operand. <paramref name="regBase"/> is
    /// the slot of operand 0 (fp - 7): a register operand o addresses fp - 7 - o
    /// (Register::FromOperand and the frame layout of InterpreterFrames.cs).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref JSValue Reg(ref JSValue regBase, int operand) => ref Unsafe.Subtract(ref regBase, operand);
}
