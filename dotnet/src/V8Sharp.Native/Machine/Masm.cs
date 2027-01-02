// The instructions the machine code generator uses, independent of the processor: MacroAssembler's role
// (src/codegen/macro-assembler.h). Registers are numbers: 0-15 general, 16-31 floating point.
using System.Runtime.InteropServices;
using V8Sharp.Codegen.X64;
using Reg = V8Sharp.Codegen.X64.Register;

namespace V8Sharp.Machine;

enum Cond { Equal, NotEqual, Less, GreaterEqual, LessEqual, Greater, Below, AboveEqual, BelowEqual, Above, Overflow, Zero = Equal, NotZero = NotEqual }

enum Alu { Add, Sub, And, Or, Xor, Mul }
enum Shift { Left, Right, RightLogical }
enum FloatOp { Add, Sub, Mul, Div }

/// <summary>
/// Registers have their x64 numbers, on arm64 too (Codegen/Arm64/Assembler.cs). Scratch registers: r10, r11, xmm14,
/// xmm15. r13 is the isolate's block, r14 the base of the heap.
/// </summary>
sealed class Masm
{
    public const int Scratch = 10, Scratch2 = 11, Roots = 13, Cage = 14, FramePointer = 5, StackPointer = 4, FloatScratch = 30, FloatScratch2 = 31;
    public static readonly int[] General = [0, 1, 2, 6, 7, 8, 9, 3, 12, 15];
    public static readonly int[] FloatRegisters = [16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29];
    public const int Result = 0, FloatResult = 16;
    public static readonly bool Arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    /// <summary>Whether C# functions are called as on Windows on x64.</summary>
    public static readonly bool Windows = OperatingSystem.IsWindows() && !Arm64;
    /// <summary>The argument registers of C# functions.</summary>
    public static readonly int[] Arguments = Windows ? [1, 2, 8, 9] : Arm64 ? [0, 6, 2, 1, 8, 9, 7] : [7, 6, 2, 1, 8, 9];
    public static readonly int[] FloatArguments = Windows ? [16, 17, 18, 19] : [16, 17, 18, 19, 20, 21, 22, 23];
    /// <summary>The stack space a caller leaves for its callee (Windows).</summary>
    public static readonly int ShadowSpace = Windows ? 32 : 0;
    /// <summary>Where the arguments for CreateInlinedArguments are on the stack: above its own fifth argument (Windows).</summary>
    public static readonly int InlinedArgumentsOffset = Windows ? ShadowSpace + 8 : 0;
    /// <summary>The registers of a call between machine functions.</summary>
    public const int CallFunction = 7, CallArgc = 6;

    public readonly Assembler A = Assembler.Create();
    public Masm() => A.EntryPoint();

    internal static Reg R(int r) => (Reg)r;
    internal static XMMRegister X(int r) => (XMMRegister)(r - 16);
    internal static Condition C(Cond c) => c switch
    {
        Cond.Equal => Condition.equal, Cond.NotEqual => Condition.not_equal, Cond.Less => Condition.less, Cond.GreaterEqual => Condition.greater_equal,
        Cond.LessEqual => Condition.less_equal, Cond.Greater => Condition.greater, Cond.Below => Condition.below, Cond.AboveEqual => Condition.above_equal,
        Cond.BelowEqual => Condition.below_equal, Cond.Above => Condition.above, _ => Condition.overflow,
    };
    public static Cond Negate(Cond c) => (Cond)((int)c ^ 1);

    public Label NewLabel() => A.NewLabel();
    public void Bind(Label l) => A.Bind(l);
    public void Jump(Label l) => A.Jmp(l);
    public void Jump(Cond c, Label l) => A.J(C(c), l);
    public void JumpTo(nint address) { A.Movq(R(Scratch2), address); A.Jmp(R(Scratch2)); }
    public void JumpUnordered(Label l) => A.J(Condition.parity_even, l);

    public void Move(int d, int s)
    {
        if (d == s) return;
        if (d < 16 && s < 16) A.Movq(R(d), R(s));
        else if (d >= 16 && s >= 16) A.Movapd(X(d), X(s));
        else if (d >= 16) A.Movq(X(d), R(s));
        else A.Movq(R(d), X(s));
    }
    public void Immediate(int d, int value) { if (value == 0) A.Xorl(R(d), R(d)); else A.Movl(R(d), value); }
    /// <summary>A constant without changing the flags.</summary>
    public void ImmediateKeepFlags(int d, int value) => A.Movl(R(d), value);
    public void Immediate64(int d, long value) { if (value is >= 0 and <= uint.MaxValue) A.Movl(R(d), (int)value); else A.Movq(R(d), value); }
    public void FloatImmediate(int d, double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        if (bits == 0) { A.Xorpd(X(d), X(d)); return; }
        A.Movq(R(Scratch2), bits);
        A.Movq(X(d), R(Scratch2));
    }

    // Memory: [base + disp], and [heap + object + disp].
    public void Load(int d, int b, int disp) => A.Movl(R(d), new Operand(R(b), disp));
    public void Load64(int d, int b, int disp) { if (d >= 16) A.Movsd(X(d), new Operand(R(b), disp)); else A.Movq(R(d), new Operand(R(b), disp)); }
    public void Store(int b, int disp, int s) => A.Movl(new Operand(R(b), disp), R(s));
    public void Store64(int b, int disp, int s) { if (s >= 16) A.Movsd(new Operand(R(b), disp), X(s)); else A.Movq(new Operand(R(b), disp), R(s)); }
    public void StoreImmediate(int b, int disp, int value) => A.Movl(new Operand(R(b), disp), value);
    public void StoreImmediate64(int b, int disp, int value) => A.Movq(new Operand(R(b), disp), value);
    /// <summary>A number that is known at the end, for PatchNumber at the result.</summary>
    public int StorePatchable(int b, int disp) => A.StorePatchable(new Operand(R(b), disp));
    public void Address(int d, int b, int disp) => A.Leaq(R(d), new Operand(R(b), disp));

    static Operand Heap(int o, int disp) => new(R(Cage), disp, R(o));
    public void LoadHeap(int d, int o, int disp) => A.Movl(R(d), Heap(o, disp));
    public void LoadHeap64(int d, int o, int disp) => A.Movq(R(d), Heap(o, disp));
    public void LoadHeap16(int d, int o, int disp) => A.Movzxwl(R(d), Heap(o, disp));
    public void LoadHeap8(int d, int o, int disp) => A.Movzxbl(R(d), Heap(o, disp));
    public void LoadHeapFloat(int d, int o, int disp) => A.Movsd(X(d), Heap(o, disp));
    public void StoreHeap(int o, int disp, int s) => A.Movl(Heap(o, disp), R(s));
    public void StoreHeapImmediate(int o, int disp, int value) => A.Movl(Heap(o, disp), value);
    public void StoreHeapFloat(int o, int disp, int s) => A.Movsd(Heap(o, disp), X(s));
    public void CompareHeap(int o, int disp, int value) => A.Cmpl(Heap(o, disp), value);
    /// <summary>A heap object at a constant address.</summary>
    public void LoadHeapAt(int d, uint o, int disp) { A.Movl(R(d), (int)o); A.Movl(R(d), Heap(d, disp)); }

    /// <summary>d = the address of the elements of the array o, for the indexed accesses.</summary>
    public void ArrayAddress(int d, int o, int disp) => A.Leaq(R(d), Heap(o, disp));
    public void LoadIndexed(int d, int b, int index) => A.Movl(R(d), new Operand(R(b), 0, R(index), ScaleFactor.times_4));
    public void StoreIndexed(int b, int index, int s) => A.Movl(new Operand(R(b), 0, R(index), ScaleFactor.times_4), R(s));
    public void LoadIndexedFloat(int d, int b, int index) => A.Movsd(X(d), new Operand(R(b), 0, R(index), ScaleFactor.times_8));
    public void StoreIndexedFloat(int b, int index, int s) => A.Movsd(new Operand(R(b), 0, R(index), ScaleFactor.times_8), X(s));
    public void LoadIndexed16(int d, int b, int index) => A.Movzxwl(R(d), new Operand(R(b), 0, R(index), ScaleFactor.times_2));
    public void LoadIndexedBytes(int d, int b, int index, int size, bool signed)
    {
        Operand at = new(R(b), 0, R(index), size == 1 ? ScaleFactor.times_1 : size == 2 ? ScaleFactor.times_2 : ScaleFactor.times_4);
        if (size == 1) { if (signed) A.Movsxbl(R(d), at); else A.Movzxbl(R(d), at); }
        else if (size == 2) { if (signed) A.Movsxwl(R(d), at); else A.Movzxwl(R(d), at); }
        else A.Movl(R(d), at);
    }

    /// <summary>A 32-bit operation; the flags are its result's.</summary>
    public void Op(Alu op, int d, int a, int b)
    {
        if (d == b && d != a)
        {
            if (op == Alu.Sub) { A.Movl(R(Scratch2), R(a)); A.Subl(R(Scratch2), R(b)); A.Movl(R(d), R(Scratch2)); return; }
            (a, b) = (b, a);
        }
        if (d != a) A.Movl(R(d), R(a));
        switch (op)
        {
            case Alu.Add: A.Addl(R(d), R(b)); break;
            case Alu.Sub: A.Subl(R(d), R(b)); break;
            case Alu.And: A.Andl(R(d), R(b)); break;
            case Alu.Or: A.Orl(R(d), R(b)); break;
            case Alu.Xor: A.Xorl(R(d), R(b)); break;
            default: A.Imull(R(d), R(b)); break;
        }
    }
    public void Op(Alu op, int d, int a, int b, bool immediate)
    {
        if (!immediate) { Op(op, d, a, b); return; }
        if (op == Alu.Mul) { A.Imull(R(d), R(a), b); return; }
        if (d != a) A.Movl(R(d), R(a));
        switch (op)
        {
            case Alu.Add: A.Addl(R(d), b); break;
            case Alu.Sub: A.Subl(R(d), b); break;
            case Alu.And: A.Andl(R(d), b); break;
            case Alu.Or: A.Orl(R(d), b); break;
            default: A.Xorl(R(d), b); break;
        }
    }
    public void Compare64(int a, int b) => A.Cmpq(R(a), R(b));
    /// <summary>d = b + 4 * index.</summary>
    public void ScaledAddress4(int d, int b, int index) => A.Leaq(R(d), new Operand(R(b), 0, R(index), ScaleFactor.times_4));
    /// <summary>Where the graph says control never gets.</summary>
    public void Trap() => A.Int3();
    public void AddImmediate64(int d, int value) => A.Addq(R(d), value);
    public void Negate32(int d, int a) { if (d != a) A.Movl(R(d), R(a)); A.Negl(R(d)); }
    public void Not(int d, int a) { if (d != a) A.Movl(R(d), R(a)); A.Notl(R(d)); }
    public void Shift(Shift op, int d, int a, int amount)
    {
        if (d != a) A.Movl(R(d), R(a));
        if ((amount &= 31) == 0) return;
        if (op == V8Sharp.Machine.Shift.Left) A.Shll(R(d), amount); else if (op == V8Sharp.Machine.Shift.Right) A.Sarl(R(d), amount); else A.Shrl(R(d), amount);
    }
    /// <summary>A shift by a register; changes the scratch registers only.</summary>
    public void ShiftBy(Shift op, int d, int a, int by)
    {
        if (A is V8Sharp.Codegen.Arm64.Assembler arm) { arm.ShiftBy(op == V8Sharp.Machine.Shift.Left ? 0 : op == V8Sharp.Machine.Shift.Right ? 2 : 1, R(d), R(a), R(by)); return; }
        // (the count must be in rcx, which may hold anything)
        A.Movl(R(Scratch), R(a));
        A.Movq(R(Scratch2), Reg.rcx);
        if (by != 1) A.Movl(Reg.rcx, R(by));
        if (op == V8Sharp.Machine.Shift.Left) A.Shll_cl(R(Scratch)); else if (op == V8Sharp.Machine.Shift.Right) A.Sarl_cl(R(Scratch)); else A.Shrl_cl(R(Scratch));
        A.Movq(Reg.rcx, R(Scratch2));
        A.Movl(R(d), R(Scratch));
    }

    public void Compare(int a, int b) => A.Cmpl(R(a), R(b));
    public void CompareImmediate(int a, int value) { if (value == 0) A.Testl(R(a), R(a)); else A.Cmpl(R(a), value); }
    public void CompareMemory(int b, int disp, int value) => A.Cmpl(new Operand(R(b), disp), value);
    public void CompareMemory64(int a, int b, int disp) => A.Cmpq(R(a), new Operand(R(b), disp));
    public void Test64(int a) => A.Testq(R(a), R(a));
    public void Test(int a, int mask) => A.Testl(R(a), mask);
    /// <summary>d = the last comparison's condition (0 or 1).</summary>
    public void Set(Cond c, int d) { A.Setcc(C(c), R(d)); A.Movzxbl(R(d), R(d)); }
    /// <summary>d = c ? a : d, without changing the flags.</summary>
    public void Select(Cond c, int d, int a) => A.Cmovl(C(c), R(d), R(a));

    public void Float(FloatOp op, int d, int a, int b)
    {
        if (d == b && d != a)
        {
            if (op is FloatOp.Add or FloatOp.Mul) (a, b) = (b, a);
            else { A.Movapd(X(FloatScratch2), X(b)); b = FloatScratch2; }
        }
        if (d != a) A.Movapd(X(d), X(a));
        switch (op)
        {
            case FloatOp.Add: A.Addsd(X(d), X(b)); break;
            case FloatOp.Sub: A.Subsd(X(d), X(b)); break;
            case FloatOp.Mul: A.Mulsd(X(d), X(b)); break;
            default: A.Divsd(X(d), X(b)); break;
        }
    }
    public void Sqrt(int d, int a) => A.Sqrtsd(X(d), X(a));
    public void FloatNegate(int d, int a) { A.Movq(R(Scratch2), long.MinValue); A.Movq(X(FloatScratch2), R(Scratch2)); if (d != a) A.Movapd(X(d), X(a)); A.Xorpd(X(d), X(FloatScratch2)); }
    public void FloatAbs(int d, int a) { A.Movq(R(Scratch2), long.MaxValue); A.Movq(X(FloatScratch2), R(Scratch2)); if (d != a) A.Movapd(X(d), X(a)); A.Andpd(X(d), X(FloatScratch2)); }
    public void FloatCompare(int a, int b) => A.Ucomisd(X(a), X(b));
    public void IntToFloat(int d, int a) { A.Xorpd(X(d), X(d)); A.Cvtlsi2sd(X(d), R(a)); }
    public void UintToFloat(int d, int a) { A.Movl(R(Scratch2), R(a)); A.Cvtqsi2sd(X(d), R(Scratch2)); }
    /// <summary>The double truncated, int.MinValue for NaN and out of range.</summary>
    public void FloatToInt(int d, int a) => A.Cvttsd2si(R(d), X(a));

    /// <summary>Goes to fail unless the double a is the int32 d exactly (not -0). Changes the scratch registers.</summary>
    public void FloatToIntExact(int d, int a, Label fail)
    {
        Label nonzero = NewLabel();
        A.Cvttsd2siInRange(R(d), X(a));
        A.Xorpd(X(FloatScratch2), X(FloatScratch2)); A.Cvtlsi2sd(X(FloatScratch2), R(d));
        A.Ucomisd(X(FloatScratch2), X(a));
        A.J(Condition.not_equal, fail); A.J(Condition.parity_even, fail);
        A.Testl(R(d), R(d)); A.J(Condition.not_equal, nonzero);
        A.Movq(R(Scratch2), X(a)); A.Testq(R(Scratch2), R(Scratch2)); A.J(Condition.not_equal, fail);
        Bind(nonzero);
    }

    /// <summary>A signed division of 32-bit values for a known nonzero divisor; remainder or quotient. Changes the scratch registers.</summary>
    public void Divide(int d, int a, int b, bool remainder)
    {
        if (A is V8Sharp.Codegen.Arm64.Assembler arm) { arm.Divide(R(d), R(a), R(b), remainder); return; }
        // rax and rdx may hold values: they are kept on the stack around the division.
        A.Movl(R(Scratch), R(a)); A.Movl(R(Scratch2), R(b));
        A.Pushq(Reg.rax); A.Pushq(Reg.rdx);
        A.Movl(Reg.rax, R(Scratch)); A.Cdq(); A.Idivl(R(Scratch2));
        A.Movl(R(Scratch), remainder ? Reg.rdx : Reg.rax);
        A.Popq(Reg.rdx); A.Popq(Reg.rax);
        A.Movl(R(d), R(Scratch));
    }

    public void LoadEighthArgument(int offset) => ((V8Sharp.Codegen.Arm64.Assembler)A).LoadEighthArgument(offset);

    /// <summary>Calls; changes only the scratch register before.</summary>
    public void Call(nint address) { A.Movq(R(Scratch2), address); A.Call(R(Scratch2)); }
    public void CallCell(nint cell) { A.Movq(R(Scratch2), cell); A.Call(new Operand(R(Scratch2))); }

    public Label Enter()
    {
        A.Pushq(Reg.rbp); A.Movq(Reg.rbp, Reg.rsp);
        return default;
    }
    /// <summary>Reserves the frame; the size is known at the end (<see cref="PatchFrame"/>).</summary>
    public int ReserveFrame() => A.ReservePatchable();
    public void PatchFrame(int at, int size) => A.PatchNumber(at, size);
    public void Leave() { A.Movq(Reg.rsp, Reg.rbp); A.Popq(Reg.rbp); A.Ret(); }
    public void MoveStack(int by) { if (by < 0) A.Subq(Reg.rsp, -by); else A.Addq(Reg.rsp, by); }

    /// <summary>address += 2 * index.</summary>
    public void AddAddress16(int address, int index) => A.Leaq(R(address), new Operand(R(address), 0, R(index), ScaleFactor.times_2));

    /// <summary>d = the address of so many zeroed bytes of the isolate's allocation area.</summary>
    public void Allocate(int d, int size, Label slow)
    {
        Load(d, Roots, MachineIsolate.kAllocationTop);
        A.Leal(R(Scratch2), new Operand(R(d), size));
        A.Cmpl(R(Scratch2), new Operand(R(Roots), MachineIsolate.kAllocationEnd));
        Jump(Cond.Above, slow);
        Store(Roots, MachineIsolate.kAllocationTop, Scratch2);
    }

    /// <summary>Zeroes [b + from, b + to), a multiple of 8 bytes.</summary>
    public void Clear(int b, int from, int to)
    {
        A.Xorpd(X(FloatScratch), X(FloatScratch));
        for (; to - from >= 16; from += 16) A.Movupd(new Operand(R(b), from), X(FloatScratch));
        if (from < to) A.Movsd(new Operand(R(b), from), X(FloatScratch));
    }

    public nint Finish() => V8Sharp.Codegen.ExecutableMemory.Add(A.Code);
}
