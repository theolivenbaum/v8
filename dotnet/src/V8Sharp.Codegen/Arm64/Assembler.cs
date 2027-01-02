// Code for arm64 from the instructions of the x64 assembler (V8 has src/codegen/arm64/assembler-arm64.cc and
// macro-assembler-arm64.cc for it, and a second copy of each code generator; here the code generators are shared).
//
// Registers keep their x64 names. They are chosen so that the arguments of C functions have the places that the
// stubs expect (rsi, rdx, rcx, r8, r9 are the second to sixth, rax is the first and the result), and so that
// rbx, r12 and r15, which C functions preserve on x64, are preserved registers here as well.
//
// The stack of x64 code is kept in x28, as V8 did with its jssp register: the processor wants sp aligned to 16 bytes
// at every access, x64 code pushes 8. sp is always at or below x28, so nothing below it is in use when a signal
// arrives. A call puts the return address in lr; EntryPoint pushes it, Ret and the jumps out of the code pop it.
//
// Flags: a comparison of integers leaves the same information as on x64 in other bits, and one of doubles needs other
// conditions, so the assembler remembers what set the flags. Where a condition has no equivalent it throws.
using System.Numerics;
using V8Sharp.Codegen.X64;
using Reg = V8Sharp.Codegen.X64.Register;

namespace V8Sharp.Codegen.Arm64;

public sealed class Assembler : X64.Assembler
{
    public Assembler() => _x64 = false;

    /// <summary>rax, rcx, rdx, rbx, rsp, rbp, rsi, rdi, r8 ... r15.</summary>
    static ReadOnlySpan<byte> Registers => [0, 3, 2, 19, kStack, 29, 1, 6, 4, 5, 10, 11, 20, 22, kCage, 21];
    const int kStack = 28, kCage = 23, zr = 31, lr = 30;
    /// <summary>The assembler's own: addresses; loaded values and constants; large displacements; second constants.</summary>
    const int kAddress = 16, kValue = 17, kDisplacement = 15, kConstant = 14;

    static int R(Reg r) => Registers[(int)r];
    /// <summary>d8-d15 belong to the caller.</summary>
    static int D(XMMRegister r) => (int)r < 8 ? (int)r : (int)r + 8;

    const int EQ = 0, NE = 1, HS = 2, LO = 3, MI = 4, PL = 5, VS = 6, VC = 7, HI = 8, LS = 9, GE = 10, LT = 11, GT = 12, LE = 13;

    enum FlagsOf { Nothing, Compare, Logic, Float, Multiply, Result }
    /// <summary>x64's conditions after a comparison of doubles, where NaN is equal to anything: two conditions here.</summary>
    const int kEqualOrUnordered = 16, kNotEqualAndOrdered = 17;
    FlagsOf _flags;
    int _flagsAt, _resultRegister;
    bool _resultWide;

    /// <summary>The flags will be those of a result, if the next instruction asks for them.</summary>
    void ResultFlags(int r, bool wide) { _flags = FlagsOf.Result; _flagsAt = PcOffset; _resultRegister = r; _resultWide = wide; }

    int Cond(Condition c)
    {
        if (_flags == FlagsOf.Result)
        {
            if (_flagsAt != PcOffset) throw new NotSupportedException("the flags of an earlier instruction");
            Rrr(0x6A000000, _resultWide, zr, _resultRegister, _resultRegister);
            _flags = FlagsOf.Logic;
        }
        if (_flags == FlagsOf.Nothing) throw new NotSupportedException("flags that nothing set");
        if (_flags == FlagsOf.Multiply)
            return c switch { Condition.overflow => NE, Condition.no_overflow => EQ, _ => throw new NotSupportedException("the flags of a multiplication") };
        if (_flags == FlagsOf.Float && c == Condition.equal) return kEqualOrUnordered;
        if (_flags == FlagsOf.Float && c == Condition.not_equal) return kNotEqualAndOrdered;
        bool logic = _flags == FlagsOf.Logic, real = _flags == FlagsOf.Float;
        switch (c)
        {
            case Condition.equal: return EQ;
            case Condition.not_equal: return NE;
            case Condition.overflow when !real: return VS;
            case Condition.no_overflow when !real: return VC;
            case Condition.negative when !real: return MI;
            case Condition.positive when !real: return PL;
            case Condition.parity_even when real: return VS;
            case Condition.parity_odd when real: return VC;
            case Condition.less when !real: return LT;
            case Condition.greater_equal when !real: return GE;
            case Condition.less_equal when !real: return LE;
            case Condition.greater when !real: return GT;
            case Condition.above: return logic ? NE : real ? GT : HI;
            case Condition.below_equal: return logic ? EQ : real ? LE : LS;
            case Condition.below when !logic: return real ? LT : LO;
            case Condition.above_equal when !logic: return real ? GE : HS;
            default: throw new NotSupportedException($"condition {c} after {_flags}");
        }
    }

    // ---- Encodings -------------------------------------------------------------------------------------------

    const uint kWide = 1u << 31;
    static uint W(bool wide) => wide ? kWide : 0;
    void Rrr(uint op, bool wide, int d, int n, int m, int shift = 0) => EmitWord(op | W(wide) | (uint)m << 16 | (uint)shift << 10 | (uint)n << 5 | (uint)d);

    void Constant(int d, long value, bool wide)
    {
        if (!wide) value = (uint)value;
        int halves = wide ? 4 : 2, zeros = 0, ones = 0;
        for (int i = 0; i < halves; i++) { uint h = (ushort)(value >> 16 * i); if (h == 0) zeros++; else if (h == 0xFFFF) ones++; }
        bool inverted = ones > zeros;
        uint skip = inverted ? 0xFFFFu : 0;
        bool first = true;
        for (int i = 0; i < halves; i++)
        {
            uint h = (ushort)(value >> 16 * i);
            if (h == skip) continue;
            if (first) EmitWord((inverted ? 0x12800000u : 0x52800000u) | W(wide) | (uint)i << 21 | (inverted ? h ^ 0xFFFF : h) << 5 | (uint)d);
            else EmitWord(0x72800000u | W(wide) | (uint)i << 21 | h << 5 | (uint)d);
            first = false;
        }
        if (first) EmitWord((inverted ? 0x12800000u : 0x52800000u) | W(wide) | (uint)d);
    }

    /// <summary>add, adds, sub, subs of an immediate (0x11, 0x31, 0x51, 0x71 in the top byte); false if it does not fit.</summary>
    bool TryImmediate(uint op, bool wide, int d, int n, long value)
    {
        if (value < 0) { value = -value; op ^= 0x40000000; }
        if (value < 4096) EmitWord(op | W(wide) | (uint)value << 10 | (uint)n << 5 | (uint)d);
        else if ((value & 0xFFF) == 0 && value >> 12 < 4096) EmitWord(op | W(wide) | 1u << 22 | (uint)(value >> 12) << 10 | (uint)n << 5 | (uint)d);
        else return false;
        return true;
    }

    /// <summary>d = n + value, without the flags.</summary>
    void Add(bool wide, int d, int n, long value)
    {
        if (value == 0) { if (d != n || !wide) Rrr(0x2A000000, wide, d, zr, n); return; }
        if (TryImmediate(0x11000000, wide, d, n, value)) return;
        Constant(kDisplacement, value, wide);
        Rrr(0x0B000000, wide, d, n, kDisplacement);
    }

    /// <summary>Assembler::IsImmLogical: N, immr and imms of a bitmask immediate.</summary>
    static bool TryBitmask(ulong value, bool wide, out uint encoding)
    {
        encoding = 0;
        if (!wide) value = (uint)value | value << 32;
        if (value is 0 or ulong.MaxValue) return false;
        int size = 64;
        while (size > 2)
        {
            int half = size / 2;
            ulong mask = (1ul << half) - 1;
            if ((value & mask) != (value >> half & mask)) break;
            size = half;
        }
        ulong all = size == 64 ? ulong.MaxValue : (1ul << size) - 1, element = value & all;
        int ones = BitOperations.PopCount(element);
        for (int rotate = 0; rotate < size; rotate++)
        {
            ulong run = (1ul << ones) - 1;
            ulong rotated = rotate == 0 ? run : (run >> rotate | run << size - rotate) & all;
            if (rotated != element) continue;
            uint imms = (uint)(~(size * 2 - 1) & 0x3F | ones - 1);
            encoding = (size == 64 ? 1u << 22 : 0) | (uint)rotate << 16 | imms << 10;
            return true;
        }
        return false;
    }

    /// <summary>The place of an operand as a register and a displacement that an access of this size can have.</summary>
    (int Base, int Disp) Place(Operand m, int size)
    {
        int b = R(m.Base), disp = m.Disp;
        if (m.Index != Reg.no_reg) { AddIndex(kAddress, m, true); b = kAddress; }
        if (disp is >= -256 and < 256 || disp >= 0 && disp % size == 0 && disp / size < 4096) return (b, disp);
        Add(true, kAddress, b, disp);
        return (kAddress, 0);
    }

    /// <summary>d = base + index * scale. An offset in the heap has 32 bits: the upper half of its register may hold anything.</summary>
    void AddIndex(int d, Operand m, bool wide)
    {
        if (wide && R(m.Base) == kCage) EmitWord(0x8B204000u | (uint)R(m.Index) << 16 | (uint)m.Scale << 10 | (uint)kCage << 5 | (uint)d);
        else Rrr(0x0B000000, wide, d, R(m.Base), R(m.Index), (int)m.Scale);
    }

    /// <summary>A load or store: the size's logarithm, the operation (0 store, 1 load, 3 load with sign; 2, 3 for 16-byte ones), and whether it is a floating-point register.</summary>
    void Access(int log, int operation, bool real, int t, Operand m)
    {
        int size = 1 << log;
        (int b, int disp) = Place(m, size);
        uint op = (uint)(log & 3) << 30 | 7u << 27 | (real ? 1u << 26 : 0) | (uint)operation << 22 | (uint)b << 5 | (uint)t;
        EmitWord(disp >= 0 && disp % size == 0 ? op | 1u << 24 | (uint)(disp / size) << 10 : op | ((uint)disp & 0x1FF) << 12);
    }

    int Loaded(Operand m, bool wide) { Access(wide ? 3 : 2, 1, false, kValue, m); return kValue; }

    void Align() => EmitWord(0x927CEC00u | (uint)kStack << 5 | 31);        // and sp, x28, #-16

    /// <summary>After a change of a register that may be the stack pointer.</summary>
    void Written(Reg r) { if (r == Reg.rsp) Align(); }

    // ---- Arithmetic ------------------------------------------------------------------------------------------

    enum Alu { Add, Sub, And, Or, Xor }

    void Op(Alu op, bool wide, Reg dst, int m)
    {
        int d = R(dst);
        switch (op)
        {
            case Alu.Add: Rrr(0x2B000000, wide, d, d, m); _flags = FlagsOf.Compare; break;
            case Alu.Sub: Rrr(0x6B000000, wide, d, d, m); _flags = FlagsOf.Compare; break;
            case Alu.And: Rrr(0x6A000000, wide, d, d, m); _flags = FlagsOf.Logic; break;
            case Alu.Or: Rrr(0x2A000000, wide, d, d, m); ResultFlags(d, wide); break;
            default:
                if (d == m) Constant(d, 0, false); else Rrr(0x4A000000, wide, d, d, m);
                ResultFlags(d, wide);
                break;
        }
        if (dst == Reg.rsp) { Align(); _flags = FlagsOf.Nothing; }
    }

    void Op(Alu op, bool wide, Reg dst, int value, bool _)
    {
        int d = R(dst);
        if (op is Alu.Add or Alu.Sub)
        {
            // (subs of 0 leaves the carry as x64's: no borrow.)
            if (!TryImmediate(op == Alu.Add ? 0x31000000u : 0x71000000u, wide, d, d, value)) { Constant(kConstant, value, wide); Op(op, wide, dst, kConstant); return; }
            _flags = FlagsOf.Compare;
            if (dst == Reg.rsp) { Align(); _flags = FlagsOf.Nothing; }
            return;
        }
        ulong bits = wide ? (ulong)(long)value : (uint)value;
        if (!TryBitmask(bits, wide, out uint mask)) { Constant(kConstant, value, wide); Op(op, wide, dst, kConstant); return; }
        EmitWord((op == Alu.And ? 0x72000000u : op == Alu.Or ? 0x32000000u : 0x52000000u) | W(wide) | mask | (uint)d << 5 | (uint)d);
        if (op == Alu.And) _flags = FlagsOf.Logic; else ResultFlags(d, wide);
    }

    public override void Addl(Reg dst, Reg src) => Op(Alu.Add, false, dst, R(src));
    public override void Addq(Reg dst, Reg src) => Op(Alu.Add, true, dst, R(src));
    public override void Addl(Reg dst, int imm) => Op(Alu.Add, false, dst, imm, true);
    public override void Addq(Reg dst, int imm) => Op(Alu.Add, true, dst, imm, true);
    public override void Addl(Reg dst, Operand src) => Op(Alu.Add, false, dst, Loaded(src, false));
    public override void Addq(Reg dst, Operand src) => Op(Alu.Add, true, dst, Loaded(src, true));
    public override void Subl(Reg dst, Reg src) => Op(Alu.Sub, false, dst, R(src));
    public override void Subq(Reg dst, Reg src) => Op(Alu.Sub, true, dst, R(src));
    public override void Subl(Reg dst, int imm) => Op(Alu.Sub, false, dst, imm, true);
    public override void Subq(Reg dst, int imm) => Op(Alu.Sub, true, dst, imm, true);
    public override void Subl(Reg dst, Operand src) => Op(Alu.Sub, false, dst, Loaded(src, false));
    public override void Andl(Reg dst, Reg src) => Op(Alu.And, false, dst, R(src));
    public override void Andq(Reg dst, Reg src) => Op(Alu.And, true, dst, R(src));
    public override void Andl(Reg dst, int imm) => Op(Alu.And, false, dst, imm, true);
    public override void Andl(Reg dst, Operand src) => Op(Alu.And, false, dst, Loaded(src, false));
    public override void Orl(Reg dst, Reg src) => Op(Alu.Or, false, dst, R(src));
    public override void Orq(Reg dst, Reg src) => Op(Alu.Or, true, dst, R(src));
    public override void Orl(Reg dst, int imm) => Op(Alu.Or, false, dst, imm, true);
    public override void Orl(Reg dst, Operand src) => Op(Alu.Or, false, dst, Loaded(src, false));
    public override void Xorl(Reg dst, Reg src) => Op(Alu.Xor, false, dst, R(src));
    public override void Xorq(Reg dst, Reg src) => Op(Alu.Xor, true, dst, R(src));
    public override void Xorl(Reg dst, int imm) => Op(Alu.Xor, false, dst, imm, true);
    public override void Xorl(Reg dst, Operand src) => Op(Alu.Xor, false, dst, Loaded(src, false));
    public override void Addq(Operand dst, int imm) => InMemory(dst, imm, 0x31000000);
    public override void Subq(Operand dst, int imm) => InMemory(dst, imm, 0x71000000);
    void InMemory(Operand m, int imm, uint op)
    {
        Loaded(m, true);
        if (!TryImmediate(op, true, kValue, kValue, imm)) throw new NotSupportedException("a large immediate");
        _flags = FlagsOf.Compare;
        Access(3, 0, false, kValue, m);
    }

    void Compare(bool wide, int a, int b) { Rrr(0x6B000000, wide, zr, a, b); _flags = FlagsOf.Compare; }
    void CompareImmediate(bool wide, int a, int imm)
    {
        if (!TryImmediate(0x71000000, wide, zr, a, imm)) { Constant(kConstant, imm, wide); Rrr(0x6B000000, wide, zr, a, kConstant); }
        _flags = FlagsOf.Compare;
    }
    public override void Cmpl(Reg a, Reg b) => Compare(false, R(a), R(b));
    public override void Cmpq(Reg a, Reg b) => Compare(true, R(a), R(b));
    public override void Cmpl(Reg a, int imm) => CompareImmediate(false, R(a), imm);
    public override void Cmpq(Reg a, int imm) => CompareImmediate(true, R(a), imm);
    public override void Cmpl(Reg a, Operand b) => Compare(false, R(a), Loaded(b, false));
    public override void Cmpq(Reg a, Operand b) => Compare(true, R(a), Loaded(b, true));
    public override void Cmpl(Operand a, Reg b) => Compare(false, Loaded(a, false), R(b));
    public override void Cmpq(Operand a, Reg b) => Compare(true, Loaded(a, true), R(b));
    public override void Cmpl(Operand a, int imm) => CompareImmediate(false, Loaded(a, false), imm);
    public override void Cmpq(Operand a, int imm) => CompareImmediate(true, Loaded(a, true), imm);

    void Test(bool wide, int a, int b) { Rrr(0x6A000000, wide, zr, a, b); _flags = FlagsOf.Logic; }
    void TestImmediate(int a, int imm)
    {
        if (TryBitmask((uint)imm, false, out uint mask)) EmitWord(0x72000000u | mask | (uint)a << 5 | zr);
        else { Constant(kConstant, imm, false); Rrr(0x6A000000, false, zr, a, kConstant); }
        _flags = FlagsOf.Logic;
    }
    public override void Testl(Reg a, Reg b) => Test(false, R(a), R(b));
    public override void Testq(Reg a, Reg b) => Test(true, R(a), R(b));
    public override void Testl(Operand a, int imm) => TestImmediate(Loaded(a, false), imm);
    public override void Testl(Reg a, int imm) => TestImmediate(R(a), imm);

    // ---- Moves -----------------------------------------------------------------------------------------------

    public override void Movl(Reg dst, Reg src) => Rrr(0x2A000000, false, R(dst), zr, R(src));
    public override void Movq(Reg dst, Reg src) { Rrr(0x2A000000, true, R(dst), zr, R(src)); Written(dst); }
    public override void Movl(Reg dst, Operand src) => Access(2, 1, false, R(dst), src);
    public override void Movq(Reg dst, Operand src) => Access(3, 1, false, R(dst), src);
    public override void Movl(Operand dst, Reg src) => Access(2, 0, false, R(src), dst);
    public override void Movq(Operand dst, Reg src) => Access(3, 0, false, R(src), dst);
    public override void Movl(Operand dst, int imm) => StoreConstant(2, dst, imm);
    public override void Movq(Operand dst, int imm) => StoreConstant(3, dst, imm);
    void StoreConstant(int log, Operand m, int imm)
    {
        if (imm != 0) Constant(kValue, imm, log == 3);
        Access(log, 0, false, imm == 0 ? zr : kValue, m);
    }
    public override void Movl(Reg dst, int imm) => Constant(R(dst), imm, false);
    public override void Movq(Reg dst, long imm) { if (imm is >= 0 and <= uint.MaxValue) Constant(R(dst), imm, false); else Constant(R(dst), imm, true); }

    void Lea(bool wide, Reg dst, Operand m)
    {
        int b = R(m.Base), d = R(dst);
        if (m.Index != Reg.no_reg) { int to = m.Disp == 0 ? d : kAddress; AddIndex(to, m, wide); b = to; }
        if (m.Disp != 0 || b != d) Add(wide, d, b, m.Disp);
        Written(dst);
    }
    public override void Leaq(Reg dst, Operand src) => Lea(true, dst, src);
    public override void Leal(Reg dst, Operand src) => Lea(false, dst, src);
    public override void Movsxlq(Reg dst, Reg src) => EmitWord(0x93407C00u | (uint)R(src) << 5 | (uint)R(dst));
    public override void Movzxbl(Reg dst, Reg src) => EmitWord(0x53001C00u | (uint)R(src) << 5 | (uint)R(dst));
    public override void Movzxbl(Reg dst, Operand src) => Access(0, 1, false, R(dst), src);
    public override void Movzxwl(Reg dst, Operand src) => Access(1, 1, false, R(dst), src);
    public override void Movsxbl(Reg dst, Operand src) => Access(0, 3, false, R(dst), src);
    public override void Movsxwl(Reg dst, Operand src) => Access(1, 3, false, R(dst), src);
    public override void Movb(Operand dst, Reg src) => Access(0, 0, false, R(src), dst);
    public override void Movw(Operand dst, Reg src) => Access(1, 0, false, R(src), dst);

    void Select(bool wide, int d, int n, int m, int cond) => EmitWord(0x1A800000u | W(wide) | (uint)m << 16 | (uint)cond << 12 | (uint)n << 5 | (uint)d);
    /// <summary>d = the condition ? n : m.</summary>
    void Choose(bool wide, int d, int n, int m, int cond)
    {
        if (cond == kEqualOrUnordered) { Select(wide, kAddress, n, m, EQ); Select(wide, d, n, kAddress, VS); }
        else if (cond == kNotEqualAndOrdered) { Select(wide, kAddress, n, m, NE); Select(wide, d, kAddress, m, VC); }
        else Select(wide, d, n, m, cond);
    }
    public override void Setcc(Condition cc, Reg dst)
    {
        int c = Cond(cc);
        if (c < 16) { EmitWord(0x1A9F07E0u | (uint)(c ^ 1) << 12 | (uint)R(dst)); return; }
        Constant(kValue, 1, false);
        Choose(false, R(dst), kValue, zr, c);
    }
    public override void Cmovl(Condition cc, Reg dst, Reg src) { int c = Cond(cc); Choose(false, R(dst), R(src), R(dst), c); }
    public override void Cmovq(Condition cc, Reg dst, Reg src) { int c = Cond(cc); Choose(true, R(dst), R(src), R(dst), c); }

    // ---- Multiply, divide, unary, shifts ---------------------------------------------------------------------

    void Multiply(int d, int a, int b)
    {
        EmitWord(0x9B207C00u | (uint)b << 16 | (uint)a << 5 | kAddress);                        // smull x16, a, b
        EmitWord(0xEB20C000u | (uint)kAddress << 16 | (uint)kAddress << 5 | zr);                // cmp x16, w16, sxtw
        Rrr(0x2A000000, false, d, zr, kAddress);
        _flags = FlagsOf.Multiply;
    }
    public override void Imull(Reg dst, Reg src) => Multiply(R(dst), R(dst), R(src));
    public override void Imull(Reg dst, Reg src, int imm) { Constant(kConstant, imm, false); Multiply(R(dst), R(src), kConstant); }
    /// <summary>d = a / b or the remainder, of 32 bits.</summary>
    public void Divide(Reg dst, Reg a, Reg b, bool remainder)
    {
        EmitWord(0x1AC00C00u | (uint)R(b) << 16 | (uint)R(a) << 5 | (uint)(remainder ? kValue : R(dst)));
        if (remainder) EmitWord(0x1B008000u | (uint)R(b) << 16 | (uint)R(a) << 10 | (uint)kValue << 5 | (uint)R(dst));
    }
    void Negate(bool wide, Reg r) { Rrr(0x6B000000, wide, R(r), zr, R(r)); _flags = FlagsOf.Compare; }
    public override void Negl(Reg r) => Negate(false, r);
    public override void Negq(Reg r) => Negate(true, r);
    public override void Notl(Reg r) => Rrr(0x2A200000, false, R(r), zr, R(r));

    void Bitfield(uint op, bool wide, int d, int n, int immr, int imms) =>
        EmitWord(op | W(wide) | (wide ? 1u << 22 : 0) | (uint)immr << 16 | (uint)imms << 10 | (uint)n << 5 | (uint)d);
    void Shift(Reg r, int amount, bool wide, bool left, bool signed)
    {
        int bits = wide ? 64 : 32, d = R(r);
        if ((amount &= bits - 1) != 0)
        {
            if (left) Bitfield(0x53000000, wide, d, d, bits - amount, bits - 1 - amount);
            else Bitfield(signed ? 0x13000000u : 0x53000000u, wide, d, d, amount, bits - 1);
        }
        ResultFlags(d, wide);
    }
    public override void Shll(Reg r, int amount) => Shift(r, amount, false, true, false);
    public override void Shrl(Reg r, int amount) => Shift(r, amount, false, false, false);
    public override void Sarl(Reg r, int amount) => Shift(r, amount, false, false, true);
    public override void Shlq(Reg r, int amount) => Shift(r, amount, true, true, false);
    public override void Shrq(Reg r, int amount) => Shift(r, amount, true, false, false);
    public override void Sarq(Reg r, int amount) => Shift(r, amount, true, false, true);
    /// <summary>dst = a shifted by a register (modulo 32); which: 0 left, 1 right unsigned, 2 right signed.</summary>
    public void ShiftBy(int which, Reg dst, Reg a, Reg by) => EmitWord(0x1AC02000u | (uint)which << 10 | (uint)R(by) << 16 | (uint)R(a) << 5 | (uint)R(dst));

    // ---- Stack and control -----------------------------------------------------------------------------------

    void Push(int r)
    {
        EmitWord(0xD1002000u | (uint)kStack << 5 | kStack);                                      // sub x28, x28, #8
        Align();
        EmitWord(0xF9000000u | (uint)kStack << 5 | (uint)r);
    }
    void Pop(int r) => EmitWord(0xF8408400u | (uint)kStack << 5 | (uint)r);                      // ldr r, [x28], #8
    void Branch(uint op, int r) => EmitWord(op | (uint)r << 5);
    const uint br = 0xD61F0000, blr = 0xD63F0000;

    public override void Pushq(Reg r) => Push(R(r));
    public override void Popq(Reg r) => Pop(R(r));
    public override void EntryPoint() => Push(lr);
    public override void Ret() { Pop(lr); EmitWord(0xD65F03C0); }
    public override void Int3() => EmitWord(0xD4200000);
    public override void Jmp(Reg target) { Pop(lr); Branch(br, R(target)); }
    public override void Jmp(Operand target) { Access(3, 1, false, kAddress, target); Pop(lr); Branch(br, kAddress); }
    public override void JmpInside(Reg target) => Branch(br, R(target));
    public override void Call(Reg target) => Branch(blr, R(target));
    public override void Call(Operand target) { Access(3, 1, false, kAddress, target); Branch(blr, kAddress); }

    /// <summary>x7 = [stack + offset].</summary>
    public void LoadEighthArgument(int offset) => Access(3, 1, false, 7, new Operand(Reg.rsp, offset));

    void Jump(uint op, Label l)
    {
        int target = IsBound(l) ? PositionOf(l) : -1, at = PcOffset;
        if (target < 0) AddFixup(l);
        EmitWord(op);
        if (target >= 0) PatchBranch(at, target);
    }
    public override void Jmp(Label l) => Jump(0x14000000, l);
    public override void J(Condition cc, Label l)
    {
        int c = Cond(cc);
        if (c == kEqualOrUnordered) { JumpIf(VS, l); c = EQ; }
        else if (c == kNotEqualAndOrdered) { EmitWord(0x54000000u | (LongJumps ? 3u : 2) << 5 | VS); c = NE; }      // b.vs over the jump
        JumpIf(c, l);
    }
    void JumpIf(int c, Label l)
    {
        if (!LongJumps) { Jump(0x54000000u | (uint)c, l); return; }
        EmitWord(0x54000000u | 2 << 5 | (uint)c ^ 1);                                            // the opposite, over a b
        Jump(0x14000000, l);
    }

    private protected override void PatchBranch(int at, int target)
    {
        uint word = WordAt(at);
        int distance = (target - at) / 4;
        if (word >> 24 == 0x54)
        {
            if (distance is < -(1 << 18) or >= 1 << 18) throw new JumpTooFarException();
            word = word & 0xFF00001Fu | ((uint)distance & 0x7FFFF) << 5;
        }
        else word = 0x14000000u | (uint)distance & 0x3FFFFFF;
        PatchInt32(at, (int)word);
    }

    int Patchable() { int at = PcOffset; EmitWord(0x52800000u | kValue); EmitWord(0x72A00000u | kValue); return at; }
    public override int StorePatchable(Operand m) { int at = Patchable(); Access(3, 0, false, kValue, m); return at; }
    public override int ReservePatchable() { int at = Patchable(); Rrr(0x4B000000, true, kStack, kStack, kValue); Align(); return at; }
    public override void PatchNumber(int at, int value)
    {
        PatchInt32(at, (int)(0x52800000u | (uint)(ushort)value << 5 | kValue));
        PatchInt32(at + 4, (int)(0x72A00000u | (uint)(value >> 16 & 0xFFFF) << 5 | kValue));
    }

    /// <summary>The start of a function that C# calls: saves the registers that are the caller's and sets up the stack.</summary>
    public void EnterFromCSharp()
    {
        EmitWord(0xA9BA7BFD);                                                                    // stp x29, x30, [sp, #-96]!
        EmitWord(0x910003FD);                                                                    // mov x29, sp
        EmitWord(0xA90153F3); EmitWord(0xA9025BF5); EmitWord(0xA90363F7); EmitWord(0xA90473FB);  // stp x19, x20, [sp, #16] ... x27, x28, [sp, #64]
        EmitWord(0x910003E0u | kStack);                                                          // mov x28, sp
    }
    public void LeaveToCSharp()
    {
        EmitWord(0x910003BF);                                                                    // mov sp, x29
        EmitWord(0xA94153F3); EmitWord(0xA9425BF5); EmitWord(0xA94363F7); EmitWord(0xA94473FB);
        EmitWord(0xA8C67BFD);                                                                    // ldp x29, x30, [sp], #96
        EmitWord(0xD65F03C0);
    }

    // ---- Floating point --------------------------------------------------------------------------------------

    void Real(uint op, XMMRegister d, XMMRegister n) => EmitWord(op | (uint)D(n) << 5 | (uint)D(d));
    void Real(uint op, XMMRegister d, XMMRegister n, XMMRegister m) => EmitWord(op | (uint)D(m) << 16 | (uint)D(n) << 5 | (uint)D(d));
    public override void Movsd(XMMRegister dst, Operand src) => Access(3, 1, true, D(dst), src);
    public override void Movsd(Operand dst, XMMRegister src) => Access(3, 0, true, D(src), dst);
    public override void Movss(XMMRegister dst, Operand src) => Access(2, 1, true, D(dst), src);
    public override void Movss(Operand dst, XMMRegister src) => Access(2, 0, true, D(src), dst);
    public override void Movupd(Operand dst, XMMRegister src) => Access(4, 2, true, D(src), dst);
    public override void Cvtss2sd(XMMRegister dst, XMMRegister src) => Real(0x1E22C000, dst, src);
    public override void Cvtsd2ss(XMMRegister dst, XMMRegister src) => Real(0x1E624000, dst, src);
    public override void Movapd(XMMRegister dst, XMMRegister src) => Real(0x1E604000, dst, src);
    public override void Movq(XMMRegister dst, Reg src) => EmitWord(0x9E670000u | (uint)R(src) << 5 | (uint)D(dst));
    public override void Movq(Reg dst, XMMRegister src) => EmitWord(0x9E660000u | (uint)D(src) << 5 | (uint)R(dst));
    public override void Packuswb(XMMRegister dst, XMMRegister src) => Real(0x2E212800, dst, src);              // sqxtun (the low half)
    public override void Addsd(XMMRegister dst, XMMRegister src) => Real(0x1E602800, dst, dst, src);
    public override void Subsd(XMMRegister dst, XMMRegister src) => Real(0x1E603800, dst, dst, src);
    public override void Mulsd(XMMRegister dst, XMMRegister src) => Real(0x1E600800, dst, dst, src);
    public override void Divsd(XMMRegister dst, XMMRegister src) => Real(0x1E601800, dst, dst, src);
    public override void Sqrtsd(XMMRegister dst, XMMRegister src) => Real(0x1E61C000, dst, src);
    public override void Ucomisd(XMMRegister a, XMMRegister b) { EmitWord(0x1E602000u | (uint)D(b) << 16 | (uint)D(a) << 5); _flags = FlagsOf.Float; }
    public override void Xorpd(XMMRegister dst, XMMRegister src) { if (dst == src) EmitWord(0x6F00E400u | (uint)D(dst)); else Real(0x6E201C00, dst, dst, src); }
    public override void Andpd(XMMRegister dst, XMMRegister src) => Real(0x4E201C00, dst, dst, src);
    public override void Cvtlsi2sd(XMMRegister dst, Reg src) => EmitWord(0x1E620000u | (uint)R(src) << 5 | (uint)D(dst));
    public override void Cvtqsi2sd(XMMRegister dst, Reg src) => EmitWord(0x9E620000u | (uint)R(src) << 5 | (uint)D(dst));
    public override void Cvttsd2siInRange(Reg dst, XMMRegister src) => EmitWord(0x1E780000u | (uint)D(src) << 5 | (uint)R(dst));
    public override void Cvttsd2si(Reg dst, XMMRegister src)
    {
        // fcvtzs gives 0 for NaN and the nearest number for values out of range.
        EmitWord(0x1E602000u | (uint)D(src) << 16 | (uint)D(src) << 5);                          // fcmp d, d
        EmitWord(0x9E780000u | (uint)D(src) << 5 | kValue);                                      // fcvtzs x17, d
        EmitWord(0x93407C00u | (uint)kValue << 5 | kConstant);                                   // sxtw x14, w17
        EmitWord(0xFA400000u | (uint)kConstant << 16 | (uint)VC << 12 | (uint)kValue << 5);      // ccmp x17, x14, #0, vc
        Constant(kConstant, int.MinValue, false);
        Select(false, R(dst), kValue, kConstant, EQ);
        _flags = FlagsOf.Nothing;
    }

    // ---- What WebAssembly needs besides ----------------------------------------------------------------------

    public override void Addss(XMMRegister dst, XMMRegister src) => Real(0x1E202800, dst, dst, src);
    public override void Subss(XMMRegister dst, XMMRegister src) => Real(0x1E203800, dst, dst, src);
    public override void Mulss(XMMRegister dst, XMMRegister src) => Real(0x1E200800, dst, dst, src);
    public override void Divss(XMMRegister dst, XMMRegister src) => Real(0x1E201800, dst, dst, src);
    public override void Sqrtss(XMMRegister dst, XMMRegister src) => Real(0x1E21C000, dst, src);
    /// <summary>fmin and fmax, which are WebAssembly's.</summary>
    public void FloatMinMax(XMMRegister dst, XMMRegister a, XMMRegister b, bool max, bool single) => Real((single ? 0x1E204800u : 0x1E604800) | (max ? 0u : 0x1000), dst, a, b);
    public override void Ucomiss(XMMRegister a, XMMRegister b) { EmitWord(0x1E202000u | (uint)D(b) << 16 | (uint)D(a) << 5); _flags = FlagsOf.Float; }
    public override void Orpd(XMMRegister dst, XMMRegister src) => Real(0x4EA01C00, dst, dst, src);
    static uint Rounding(RoundingMode mode) => mode switch { RoundingMode.kRoundToNearest => 0x4000, RoundingMode.kRoundUp => 0xC000, RoundingMode.kRoundDown => 0x14000, _ => 0x1C000 };
    public override void Roundss(XMMRegister dst, XMMRegister src, RoundingMode mode) => Real(0x1E240000 + Rounding(mode), dst, src);
    public override void Roundsd(XMMRegister dst, XMMRegister src, RoundingMode mode) => Real(0x1E640000 + Rounding(mode), dst, src);
    public override void Cvtqsi2ss(XMMRegister dst, Reg src) => EmitWord(0x9E220000u | (uint)R(src) << 5 | (uint)D(dst));
    public override void Movl(XMMRegister dst, Reg src) => EmitWord(0x1E270000u | (uint)R(src) << 5 | (uint)D(dst));
    public override void Movl(Reg dst, XMMRegister src) => EmitWord(0x1E260000u | (uint)D(src) << 5 | (uint)R(dst));
    /// <summary>The double truncated, long.MinValue for NaN and out of range.</summary>
    public override void Cvttsd2siq(Reg dst, XMMRegister src)
    {
        EmitWord(0x1E602000u | (uint)D(src) << 16 | (uint)D(src) << 5);                          // fcmp d, d
        EmitWord(0x9E780000u | (uint)D(src) << 5 | kValue);                                      // fcvtzs x17, d: the nearest number, or 0
        Constant(kConstant, long.MinValue, true);
        Select(true, kValue, kConstant, kValue, VS);
        TryImmediate(0x11000000, true, kDisplacement, kValue, 1);
        Rrr(0x6B000000, true, zr, kDisplacement, kConstant);                                     // long.MaxValue + 1
        Select(true, R(dst), kConstant, kValue, EQ);
        _flags = FlagsOf.Nothing;
    }

    public override void Andq(Reg dst, int imm) => Op(Alu.And, true, dst, imm, true);
    public override void Orq(Reg dst, int imm) => Op(Alu.Or, true, dst, imm, true);
    public override void Xorq(Reg dst, int imm) => Op(Alu.Xor, true, dst, imm, true);
    public override void Imulq(Reg dst, Reg src) => EmitWord(0x9B007C00u | (uint)R(src) << 16 | (uint)R(dst) << 5 | (uint)R(dst));
    public override void Imulq(Reg dst, Reg src, int imm) { Constant(kConstant, imm, true); EmitWord(0x9B007C00u | (uint)kConstant << 16 | (uint)R(src) << 5 | (uint)R(dst)); }
    void Extend(uint op, Reg dst, Reg src) => EmitWord(op | (uint)R(src) << 5 | (uint)R(dst));
    public override void Movsxbl(Reg dst, Reg src) => Extend(0x13001C00, dst, src);
    public override void Movsxwl(Reg dst, Reg src) => Extend(0x13003C00, dst, src);
    public override void Movsxbq(Reg dst, Reg src) => Extend(0x93401C00, dst, src);
    public override void Movsxwq(Reg dst, Reg src) => Extend(0x93403C00, dst, src);
    public override void Movsxbq(Reg dst, Operand src) => Access(0, 2, false, R(dst), src);
    public override void Movsxwq(Reg dst, Operand src) => Access(1, 2, false, R(dst), src);
    public override void Movsxlq(Reg dst, Operand src) => Access(2, 2, false, R(dst), src);

    public override void Rotate(Reg r, int amount, bool wide)
    {
        int bits = wide ? 64 : 32;
        amount = bits - (amount & bits - 1) & bits - 1;
        if (amount != 0) EmitWord((wide ? 0x93C00000u : 0x13800000u) | (uint)R(r) << 16 | (uint)amount << 10 | (uint)R(r) << 5 | (uint)R(r));      // extr
    }
    /// <summary>dst = a shifted or rotated by a register, modulo the size.</summary>
    public void ShiftBy(ShiftKind kind, Reg dst, Reg a, Reg by, bool wide)
    {
        int n = R(by);
        if (kind == ShiftKind.RotateLeft) { Rrr(0x4B000000, wide, kValue, zr, n); n = kValue; }
        int which = kind switch { ShiftKind.Left => 0, ShiftKind.RightLogical => 1, ShiftKind.Right => 2, _ => 3 };
        EmitWord(0x1AC02000u | W(wide) | (uint)which << 10 | (uint)n << 16 | (uint)R(a) << 5 | (uint)R(dst));
    }
    public override void Lzcnt(Reg dst, Reg src, bool wide) => Extend((wide ? 0xDAC00000u : 0x5AC00000) | 0x1000, dst, src);
    public override void Tzcnt(Reg dst, Reg src, bool wide) { Extend(wide ? 0xDAC00000u : 0x5AC00000, dst, src); Lzcnt(dst, dst, wide); }
    public override void Popcnt(Reg dst, Reg src, bool wide)
    {
        if (wide) Movq(XMMRegister.xmm15, src); else Movl(XMMRegister.xmm15, src);
        Real(0x0E205800, XMMRegister.xmm15, XMMRegister.xmm15);                                  // cnt v.8b
        Real(0x0E31B800, XMMRegister.xmm15, XMMRegister.xmm15);                                  // addv b
        Movl(dst, XMMRegister.xmm15);
    }
    /// <summary>dst = a / b, or the remainder; dst may be a or b.</summary>
    public void Divide(Reg dst, Reg a, Reg b, bool remainder, bool signed, bool wide)
    {
        EmitWord(0x1AC00800u | W(wide) | (signed ? 0x400u : 0) | (uint)R(b) << 16 | (uint)R(a) << 5 | (uint)(remainder ? kValue : R(dst)));
        if (remainder) EmitWord(0x1B008000u | W(wide) | (uint)R(b) << 16 | (uint)R(a) << 10 | (uint)kValue << 5 | (uint)R(dst));
    }
}
