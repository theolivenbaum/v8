// Port of src/codegen/x64/assembler-x64.{h,cc} (the subset the native Maglev
// backend uses) and src/codegen/x64/register-x64.h. Names follow V8's x64
// Assembler (movq, addl, j(cc, label), bind ...), in PascalCase. The encoder
// core (REX/ModRM/SIB, rel32 labels) comes from Ryu's X64Assembler (MIT,
// see THIRD_PARTY_NOTICES.md), extended with V8's SSE2/SSE4.1 scalar
// double instructions. Every form is checked against objdump by
// tests/V8Sharp.Tests/Codegen/AssemblerX64Test.cs.
namespace V8Sharp.Codegen.X64;

/// <summary>register-x64.h: the general registers (V8's names).</summary>
public enum Register : byte
{
    rax, rcx, rdx, rbx, rsp, rbp, rsi, rdi, r8, r9, r10, r11, r12, r13, r14, r15,
    no_reg = 0xFF,
}

/// <summary>register-x64.h: XMMRegister.</summary>
public enum XMMRegister : byte
{
    xmm0, xmm1, xmm2, xmm3, xmm4, xmm5, xmm6, xmm7, xmm8, xmm9, xmm10, xmm11, xmm12, xmm13, xmm14, xmm15,
}

/// <summary>assembler-x64.h: Condition (the low nibble of Jcc/SETcc/CMOVcc).</summary>
public enum Condition : byte
{
    overflow = 0,
    no_overflow = 1,
    below = 2,
    above_equal = 3,
    equal = 4,
    not_equal = 5,
    below_equal = 6,
    above = 7,
    negative = 8,
    positive = 9,
    parity_even = 10,
    parity_odd = 11,
    less = 12,
    greater_equal = 13,
    less_equal = 14,
    greater = 15,
}

public enum ScaleFactor : byte { times_1 = 0, times_2 = 1, times_4 = 2, times_8 = 3 }

/// <summary>assembler-x64.h: Operand, [base + index * scale + disp32].</summary>
public readonly struct Operand(Register baseReg, int disp = 0, Register index = Register.no_reg, ScaleFactor scale = ScaleFactor.times_1)
{
    public readonly Register Base = baseReg;
    public readonly Register Index = index;
    public readonly ScaleFactor Scale = scale;
    public readonly int Disp = disp;

    public Operand WithOffset(int offset) => new(Base, Disp + offset, Index, Scale);
}

/// <summary>A jump target (an index into its assembler's label table); default(Label) is invalid.</summary>
public readonly struct Label
{
    internal readonly int Id;
    internal Label(int id) { Id = id; }
    public bool IsValid => Id != 0;
}

/// <summary>The code needs <see cref="Assembler.LongJumps"/>.</summary>
public sealed class JumpTooFarException() : NotSupportedException("a jump over more than a megabyte");

/// <summary>
/// Assembler (x64): an encoder into a growable byte buffer with rel32 labels. Its methods are virtual because
/// <see cref="Arm64.Assembler"/> has the same instructions for arm64.
/// </summary>
public class Assembler
{
    /// <summary>The assembler for this process's processor.</summary>
    public static Assembler Create() =>
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? new Arm64.Assembler() : new Assembler();

    /// <summary>Conditional jumps reach any distance. On arm64 they only reach one megabyte without it (<see cref="JumpTooFarException"/>).</summary>
    public bool LongJumps;

    byte[] _buffer = new byte[4096];
    int _pc;
    int[] _labelPos = new int[64];
    int _labels;
    int[] _fixAt = new int[64], _fixLabel = new int[64];
    int _fixups;

    /// <summary>pc_offset().</summary>
    public int PcOffset => _pc;
    public int PendingFixups => _fixups;
    public ReadOnlySpan<byte> Code => _fixups == 0 ? new(_buffer, 0, _pc) : throw new InvalidOperationException("a jump to an unbound label");

    /// <summary>The 32-bit instruction of a fixed-length encoding.</summary>
    private protected void EmitWord(uint v)
    {
        if (_pc + 4 > _buffer.Length) Array.Resize(ref _buffer, _buffer.Length * 2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(_pc), v);
        _pc += 4;
    }
    private protected uint WordAt(int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_buffer.AsSpan(at));
    private protected bool _x64 = true;

    void Emit(int b)
    {
        if (!_x64) throw new NotSupportedException("an x64 instruction without an arm64 form");
        if (_pc == _buffer.Length) Array.Resize(ref _buffer, _buffer.Length * 2);
        _buffer[_pc++] = (byte)b;
    }

    void Emitl(int v) { Emit(v); Emit(v >> 8); Emit(v >> 16); Emit(v >> 24); }
    void Emitq(long v) { Emitl((int)v); Emitl((int)(v >> 32)); }

    /// <summary>Patches a 32-bit value at a position (an immediate or a displacement emitted before).</summary>
    public void PatchInt32(int position, int value)
    {
        _buffer[position] = (byte)value;
        _buffer[position + 1] = (byte)(value >> 8);
        _buffer[position + 2] = (byte)(value >> 16);
        _buffer[position + 3] = (byte)(value >> 24);
    }

    // ---- Encoding core -------------------------------------------------------------------------------------

    void EmitRex(bool w, int reg, int index, int rm, bool byteRegs = false)
    {
        int rex = 0x40 | (w ? 8 : 0) | ((reg >> 3) & 1) << 2 | ((index >> 3) & 1) << 1 | ((rm >> 3) & 1);
        // SPL/BPL/SIL/DIL need a REX prefix to be addressed as byte registers.
        if (rex != 0x40 || (byteRegs && ((reg is >= 4 and <= 7) || (rm is >= 4 and <= 7)))) Emit(rex);
    }

    /// <summary>
    /// Whether the floating-point instructions are encoded for AVX (V8's AvxMacro). .NET's code uses AVX where the
    /// processor has it, and on many processors an SSE instruction after it, or AVX after SSE, waits dozens of
    /// cycles while the upper halves of the registers are saved or restored.
    /// </summary>
    public bool Avx { get; init; } = System.Runtime.Intrinsics.X86.Avx.IsSupported;

    /// <summary>The VEX prefix, in the place of the mandatory prefix, REX, and the first opcode bytes.</summary>
    void EmitVex(int prefix, bool w, int reg, int index, int rm, ReadOnlySpan<byte> op, int source)
    {
        int map = op[1] == 0x3A ? 3 : 1, pp = prefix switch { 0x66 => 1, 0xF3 => 2, _ => 3 };
        // The instructions with a third operand take the upper half of the result from it, and arithmetic its first value.
        int vvvv = (map == 3 ? 0x51 : op[1]) switch
        {
            0x58 or 0x5C or 0x59 or 0x5E or 0x5D or 0x5F or 0x57 or 0x56 or 0x54 or 0x2A or 0x67 => reg,
            0x51 or 0x5A => source >= 0 ? source : reg,
            _ => 0,
        };
        int last = (~vvvv & 15) << 3 | pp;
        if (map == 1 && !w && index < 8 && rm < 8)
        {
            Emit(0xC5);
            Emit((reg < 8 ? 0x80 : 0) | last);
        }
        else
        {
            Emit(0xC4);
            Emit((reg < 8 ? 0x80 : 0) | (index < 8 ? 0x40 : 0) | (rm < 8 ? 0x20 : 0) | map);
            Emit((w ? 0x80 : 0) | last);
        }
        Emit(op[^1]);
    }

    void EmitRR(int prefix, bool w, int reg, int rm, bool byteRegs, ReadOnlySpan<byte> op)
    {
        if (Avx && prefix != 0 && op[0] == 0x0F)
        {
            EmitVex(prefix, w, reg, 0, rm, op, rm);
            Emit(0xC0 | (reg & 7) << 3 | (rm & 7));
            return;
        }
        if (prefix != 0) Emit(prefix);
        EmitRex(w, reg, 0, rm, byteRegs);
        foreach (byte b in op) Emit(b);
        Emit(0xC0 | (reg & 7) << 3 | (rm & 7));
    }

    void EmitRM(int prefix, bool w, int reg, Operand m, ReadOnlySpan<byte> op, bool byteRegs = false)
    {
        int idx = m.Index == Register.no_reg ? 0 : (int)m.Index;
        if (Avx && prefix != 0 && op[0] == 0x0F) EmitVex(prefix, w, reg, idx, (int)m.Base, op, -1);
        else
        {
            if (prefix != 0) Emit(prefix);
            EmitRex(w, reg, idx, (int)m.Base, byteRegs);
            foreach (byte b in op) Emit(b);
        }
        int bas = (int)m.Base & 7;
        int mod = m.Disp == 0 && bas != 5 ? 0 : m.Disp is >= -128 and <= 127 ? 1 : 2;
        if (m.Index == Register.no_reg && bas != 4)
        {
            Emit(mod << 6 | (reg & 7) << 3 | bas);
        }
        else
        {
            if (m.Index == Register.rsp) throw new ArgumentException("rsp cannot be an index");
            int ix = m.Index == Register.no_reg ? 4 : (int)m.Index & 7;
            Emit(mod << 6 | (reg & 7) << 3 | 4);
            Emit((int)m.Scale << 6 | ix << 3 | bas);
        }
        if (mod == 1) Emit(m.Disp);
        else if (mod == 2) Emitl(m.Disp);
    }

    // ---- Arithmetic: add/or/adc/sbb/and/sub/xor/cmp (arithmetic_op, immediate_arithmetic_op) -----------------

    enum Alu { Add = 0, Or = 1, Adc = 2, Sbb = 3, And = 4, Sub = 5, Xor = 6, Cmp = 7 }

    void AluRR(Alu op, Register dst, Register src, bool w) => EmitRR(0, w, (int)src, (int)dst, false, [(byte)((int)op << 3 | 1)]);
    void AluRM(Alu op, Register dst, Operand src, bool w) => EmitRM(0, w, (int)dst, src, [(byte)((int)op << 3 | 3)]);
    void AluMR(Alu op, Operand dst, Register src, bool w) => EmitRM(0, w, (int)src, dst, [(byte)((int)op << 3 | 1)]);

    void AluRI(Alu op, Register dst, int imm, bool w)
    {
        if (imm is >= -128 and <= 127)
        {
            EmitRR(0, w, (int)op, (int)dst, false, [0x83]);
            Emit(imm);
        }
        else
        {
            EmitRR(0, w, (int)op, (int)dst, false, [0x81]);
            Emitl(imm);
        }
    }

    void AluMI(Alu op, Operand dst, int imm, bool w)
    {
        if (imm is >= -128 and <= 127)
        {
            EmitRM(0, w, (int)op, dst, [0x83]);
            Emit(imm);
        }
        else
        {
            EmitRM(0, w, (int)op, dst, [0x81]);
            Emitl(imm);
        }
    }

    public virtual void Addl(Register dst, Register src) => AluRR(Alu.Add, dst, src, false);
    public virtual void Addq(Register dst, Register src) => AluRR(Alu.Add, dst, src, true);
    public virtual void Addl(Register dst, int imm) => AluRI(Alu.Add, dst, imm, false);
    public virtual void Addq(Register dst, int imm) => AluRI(Alu.Add, dst, imm, true);
    public virtual void Addl(Register dst, Operand src) => AluRM(Alu.Add, dst, src, false);
    public virtual void Addq(Register dst, Operand src) => AluRM(Alu.Add, dst, src, true);
    public virtual void Addq(Operand dst, int imm) => AluMI(Alu.Add, dst, imm, true);
    public virtual void Subl(Register dst, Register src) => AluRR(Alu.Sub, dst, src, false);
    public virtual void Subq(Register dst, Register src) => AluRR(Alu.Sub, dst, src, true);
    public virtual void Subl(Register dst, int imm) => AluRI(Alu.Sub, dst, imm, false);
    public virtual void Subq(Register dst, int imm) => AluRI(Alu.Sub, dst, imm, true);
    public virtual void Subl(Register dst, Operand src) => AluRM(Alu.Sub, dst, src, false);
    public virtual void Subq(Operand dst, int imm) => AluMI(Alu.Sub, dst, imm, true);
    public virtual void Andl(Register dst, Register src) => AluRR(Alu.And, dst, src, false);
    public virtual void Andq(Register dst, Register src) => AluRR(Alu.And, dst, src, true);
    public virtual void Andl(Register dst, int imm) => AluRI(Alu.And, dst, imm, false);
    public virtual void Andl(Register dst, Operand src) => AluRM(Alu.And, dst, src, false);
    public virtual void Orl(Register dst, Register src) => AluRR(Alu.Or, dst, src, false);
    public virtual void Orq(Register dst, Register src) => AluRR(Alu.Or, dst, src, true);
    public virtual void Orl(Register dst, int imm) => AluRI(Alu.Or, dst, imm, false);
    public virtual void Orl(Register dst, Operand src) => AluRM(Alu.Or, dst, src, false);
    public virtual void Xorl(Register dst, Register src) => AluRR(Alu.Xor, dst, src, false);
    public virtual void Xorq(Register dst, Register src) => AluRR(Alu.Xor, dst, src, true);
    public virtual void Xorl(Register dst, int imm) => AluRI(Alu.Xor, dst, imm, false);
    public virtual void Xorl(Register dst, Operand src) => AluRM(Alu.Xor, dst, src, false);
    public virtual void Cmpl(Register a, Register b) => AluRR(Alu.Cmp, a, b, false);
    public virtual void Cmpq(Register a, Register b) => AluRR(Alu.Cmp, a, b, true);
    public virtual void Cmpl(Register a, int imm) => AluRI(Alu.Cmp, a, imm, false);
    public virtual void Cmpq(Register a, int imm) => AluRI(Alu.Cmp, a, imm, true);
    public virtual void Cmpl(Register a, Operand b) => AluRM(Alu.Cmp, a, b, false);
    public virtual void Cmpq(Register a, Operand b) => AluRM(Alu.Cmp, a, b, true);
    public virtual void Cmpl(Operand a, Register b) => AluMR(Alu.Cmp, a, b, false);
    public virtual void Cmpq(Operand a, Register b) => AluMR(Alu.Cmp, a, b, true);
    public virtual void Cmpl(Operand a, int imm) => AluMI(Alu.Cmp, a, imm, false);
    public virtual void Cmpq(Operand a, int imm) => AluMI(Alu.Cmp, a, imm, true);

    public virtual void Testl(Register a, Register b) => EmitRR(0, false, (int)b, (int)a, false, [0x85]);
    public virtual void Testq(Register a, Register b) => EmitRR(0, true, (int)b, (int)a, false, [0x85]);
    public virtual void Testl(Operand a, int imm) { EmitRM(0, false, 0, a, [0xF7]); Emitl(imm); }
    public virtual void Testl(Register a, int imm) { EmitRR(0, false, 0, (int)a, false, [0xF7]); Emitl(imm); }

    // ---- Moves --------------------------------------------------------------------------------------------

    public virtual void Movl(Register dst, Register src) => EmitRR(0, false, (int)src, (int)dst, false, [0x89]);
    public virtual void Movq(Register dst, Register src) => EmitRR(0, true, (int)src, (int)dst, false, [0x89]);
    public virtual void Movl(Register dst, Operand src) => EmitRM(0, false, (int)dst, src, [0x8B]);
    public virtual void Movq(Register dst, Operand src) => EmitRM(0, true, (int)dst, src, [0x8B]);
    public virtual void Movl(Operand dst, Register src) => EmitRM(0, false, (int)src, dst, [0x89]);
    public virtual void Movq(Operand dst, Register src) => EmitRM(0, true, (int)src, dst, [0x89]);
    /// <summary>movl [m], imm32.</summary>
    public virtual void Movl(Operand dst, int imm) { EmitRM(0, false, 0, dst, [0xC7]); Emitl(imm); }
    /// <summary>movq [m], imm32 (sign-extended).</summary>
    public virtual void Movq(Operand dst, int imm) { EmitRM(0, true, 0, dst, [0xC7]); Emitl(imm); }
    /// <summary>movb [m], imm8.</summary>
    public virtual void Movb(Operand dst, int imm) { EmitRM(0, false, 0, dst, [0xC6]); Emit(imm); }

    /// <summary>movl reg, imm32 (zero-extends); xorl for 0.</summary>
    public virtual void Movl(Register dst, int imm)
    {
        if ((int)dst >= 8) Emit(0x41);
        Emit(0xB8 | ((int)dst & 7));
        Emitl(imm);
    }

    /// <summary>Move(reg, imm64): the shortest form.</summary>
    public virtual void Movq(Register dst, long imm)
    {
        if (imm is >= 0 and <= uint.MaxValue)
        {
            Movl(dst, (int)(uint)imm);
            return;
        }
        if (imm is >= int.MinValue and <= int.MaxValue)
        {
            EmitRR(0, true, 0, (int)dst, false, [0xC7]);
            Emitl((int)imm);
            return;
        }
        Emit(0x48 | ((int)dst >> 3 & 1));
        Emit(0xB8 | ((int)dst & 7));
        Emitq(imm);
    }

    public virtual void Leaq(Register dst, Operand src) => EmitRM(0, true, (int)dst, src, [0x8D]);
    public virtual void Leal(Register dst, Operand src) => EmitRM(0, false, (int)dst, src, [0x8D]);
    /// <summary>movsxlq: sign-extends a 32-bit register.</summary>
    public virtual void Movsxlq(Register dst, Register src) => EmitRR(0, true, (int)dst, (int)src, false, [0x63]);
    /// <summary>movzxbl reg, reg8.</summary>
    public virtual void Movzxbl(Register dst, Register src) => EmitRR(0, false, (int)dst, (int)src, true, [0x0F, 0xB6]);
    public virtual void Movzxbl(Register dst, Operand src) => EmitRM(0, false, (int)dst, src, [0x0F, 0xB6]);
    public virtual void Movzxwl(Register dst, Operand src) => EmitRM(0, false, (int)dst, src, [0x0F, 0xB7]);
    /// <summary>movsxbl reg, byte [m].</summary>
    public virtual void Movsxbl(Register dst, Operand src) => EmitRM(0, false, (int)dst, src, [0x0F, 0xBE]);
    /// <summary>movsxwl reg, word [m].</summary>
    public virtual void Movsxwl(Register dst, Operand src) => EmitRM(0, false, (int)dst, src, [0x0F, 0xBF]);
    /// <summary>movb [m], reg8.</summary>
    public virtual void Movb(Operand dst, Register src) => EmitRM(0, false, (int)src, dst, [0x88], byteRegs: true);
    /// <summary>movw [m], reg16.</summary>
    public virtual void Movw(Operand dst, Register src) => EmitRM(0x66, false, (int)src, dst, [0x89]);

    public virtual void Setcc(Condition cc, Register dst) => EmitRR(0, false, 0, (int)dst, true, [0x0F, (byte)(0x90 | (int)cc)]);
    public virtual void Cmovl(Condition cc, Register dst, Register src) => EmitRR(0, false, (int)dst, (int)src, false, [0x0F, (byte)(0x40 | (int)cc)]);
    public virtual void Cmovq(Condition cc, Register dst, Register src) => EmitRR(0, true, (int)dst, (int)src, false, [0x0F, (byte)(0x40 | (int)cc)]);

    // ---- Multiply, divide, unary, shifts ------------------------------------------------------------------

    public virtual void Imull(Register dst, Register src) => EmitRR(0, false, (int)dst, (int)src, false, [0x0F, 0xAF]);
    public virtual void Imulq(Register dst, Register src) => EmitRR(0, true, (int)dst, (int)src, false, [0x0F, 0xAF]);
    /// <summary>imulq dst, src, imm8/imm32.</summary>
    public virtual void Imulq(Register dst, Register src, int imm)
    {
        if (imm is >= -128 and <= 127)
        {
            EmitRR(0, true, (int)dst, (int)src, false, [0x6B]);
            Emit(imm);
        }
        else
        {
            EmitRR(0, true, (int)dst, (int)src, false, [0x69]);
            Emitl(imm);
        }
    }

    /// <summary>imull dst, src, imm: the three-operand form.</summary>
    public virtual void Imull(Register dst, Register src, int imm)
    {
        if (imm is >= -128 and <= 127)
        {
            EmitRR(0, false, (int)dst, (int)src, false, [0x6B]);
            Emit(imm);
        }
        else
        {
            EmitRR(0, false, (int)dst, (int)src, false, [0x69]);
            Emitl(imm);
        }
    }
    /// <summary>cdq: sign-extends eax into edx.</summary>
    public virtual void Cdq() => Emit(0x99);
    public virtual void Idivl(Register src) => EmitRR(0, false, 7, (int)src, false, [0xF7]);
    public virtual void Negl(Register r) => EmitRR(0, false, 3, (int)r, false, [0xF7]);
    public virtual void Negq(Register r) => EmitRR(0, true, 3, (int)r, false, [0xF7]);
    public virtual void Notl(Register r) => EmitRR(0, false, 2, (int)r, false, [0xF7]);
    public virtual void Decl(Register r) => EmitRR(0, false, 1, (int)r, false, [0xFF]);
    public virtual void Incl(Register r) => EmitRR(0, false, 0, (int)r, false, [0xFF]);
    public virtual void Decq(Operand m) => EmitRM(0, true, 1, m, [0xFF]);
    public virtual void Decq(Register r) => EmitRR(0, true, 1, (int)r, false, [0xFF]);

    enum Shift { Rol = 0, Ror = 1, Shl = 4, Shr = 5, Sar = 7 }

    void ShiftImm(Shift op, Register r, int amount, bool w)
    {
        if (amount == 1)
        {
            EmitRR(0, w, (int)op, (int)r, false, [0xD1]);
            return;
        }
        EmitRR(0, w, (int)op, (int)r, false, [0xC1]);
        Emit(amount);
    }

    public virtual void Shll(Register r, int amount) => ShiftImm(Shift.Shl, r, amount, false);
    public virtual void Shrl(Register r, int amount) => ShiftImm(Shift.Shr, r, amount, false);
    public virtual void Sarl(Register r, int amount) => ShiftImm(Shift.Sar, r, amount, false);
    public virtual void Shlq(Register r, int amount) => ShiftImm(Shift.Shl, r, amount, true);
    public virtual void Shrq(Register r, int amount) => ShiftImm(Shift.Shr, r, amount, true);
    public virtual void Sarq(Register r, int amount) => ShiftImm(Shift.Sar, r, amount, true);
    /// <summary>shll_cl: shifts by cl (masked to 5 bits by the CPU, as JS's shifts).</summary>
    public virtual void Shll_cl(Register r) => EmitRR(0, false, (int)Shift.Shl, (int)r, false, [0xD3]);
    public virtual void Shrl_cl(Register r) => EmitRR(0, false, (int)Shift.Shr, (int)r, false, [0xD3]);
    public virtual void Sarl_cl(Register r) => EmitRR(0, false, (int)Shift.Sar, (int)r, false, [0xD3]);
    public virtual void Shlq_cl(Register r) => EmitRR(0, true, (int)Shift.Shl, (int)r, false, [0xD3]);
    public virtual void Shrq_cl(Register r) => EmitRR(0, true, (int)Shift.Shr, (int)r, false, [0xD3]);

    // ---- Stack and control -----------------------------------------------------------------------------------

    public virtual void Pushq(Register r) { if ((int)r >= 8) Emit(0x41); Emit(0x50 | ((int)r & 7)); }
    public virtual void Popq(Register r) { if ((int)r >= 8) Emit(0x41); Emit(0x58 | ((int)r & 7)); }
    public virtual void Ret() => Emit(0xC3);
    public virtual void Int3() => Emit(0xCC);
    public virtual void Ud2() { Emit(0x0F); Emit(0x0B); }
    /// <summary>jmp reg.</summary>
    public virtual void Jmp(Register target) => EmitRR(0, false, 4, (int)target, false, [0xFF]);
    /// <summary>A jump to an address within the same code; <see cref="Jmp(Register)"/> leaves it.</summary>
    public virtual void JmpInside(Register target) => Jmp(target);
    /// <summary>Where a call arrives (on arm64 the return address goes to the stack here).</summary>
    public virtual void EntryPoint() { }
    /// <summary>movq [m], a number that <see cref="PatchNumber"/> writes later; the result is where.</summary>
    public virtual int StorePatchable(Operand m) { Movq(m, 1 << 16); return _pc - 4; }
    /// <summary>subq rsp, a number that <see cref="PatchNumber"/> writes later; the result is where.</summary>
    public virtual int ReservePatchable() { Subq(Register.rsp, 1 << 20); return _pc - 4; }
    public virtual void PatchNumber(int at, int value) => PatchInt32(at, value);
    /// <summary><see cref="Cvttsd2si"/> where the result for values out of range does not matter.</summary>
    public virtual void Cvttsd2siInRange(Register dst, XMMRegister src) => Cvttsd2si(dst, src);
    /// <summary>call target (FF /2).</summary>
    public virtual void Call(Register target) => EmitRR(0, false, 2, (int)target, false, [0xFF]);
    /// <summary>call [target] (FF /2).</summary>
    public virtual void Call(Operand target) => EmitRM(0, false, 2, target, [0xFF]);

    public Label NewLabel()
    {
        if (_labels == _labelPos.Length) Array.Resize(ref _labelPos, _labels * 2);
        _labelPos[_labels] = -1;
        return new Label(++_labels);
    }

    public bool IsBound(Label l) => _labelPos[l.Id - 1] >= 0;
    /// <summary>The offset a bound label has in the code, for jump tables.</summary>
    internal int PositionOf(Label l) => _labelPos[l.Id - 1];

    /// <summary>bind(label): resolves the label's pending jumps.</summary>
    public void Bind(Label l)
    {
        if (_labelPos[l.Id - 1] >= 0) throw new InvalidOperationException("label bound twice");
        _labelPos[l.Id - 1] = _pc;
        for (int i = 0; i < _fixups;)
        {
            if (_fixLabel[i] == l.Id)
            {
                int at = _fixAt[i];
                PatchBranch(at, _pc);
                _fixups--;
                _fixAt[i] = _fixAt[_fixups];
                _fixLabel[i] = _fixLabel[_fixups];
            }
            else
            {
                i++;
            }
        }
    }

    void EmitRel32(Label l)
    {
        int pos = _labelPos[l.Id - 1];
        if (pos >= 0)
        {
            Emitl(pos - (_pc + 4));
            return;
        }
        AddFixup(l);
        Emitl(0);
    }

    /// <summary>A jump at the current position to a label that is not bound yet.</summary>
    private protected void AddFixup(Label l)
    {
        if (_fixups == _fixAt.Length)
        {
            Array.Resize(ref _fixAt, _fixups * 2);
            Array.Resize(ref _fixLabel, _fixups * 2);
        }
        _fixAt[_fixups] = _pc;
        _fixLabel[_fixups++] = l.Id;
    }

    private protected virtual void PatchBranch(int at, int target) => PatchInt32(at, target - (at + 4));

    /// <summary>j(cc, label): always the rel32 form (a pass that shortens jumps is not worth it here).</summary>
    public virtual void J(Condition cc, Label l) { Emit(0x0F); Emit(0x80 | (int)cc); EmitRel32(l); }
    public virtual void Jmp(Operand target) => EmitRM(0, false, 4, target, [0xFF]);
    public virtual void Jmp(Label l) { Emit(0xE9); EmitRel32(l); }

    // ---- SSE2 / SSE4.1 scalar double (sse2_instr, sse4_instr) ------------------------------------------------

    void Sse(int prefix, int reg, int rm, byte op, bool w = false) => EmitRR(prefix, w, reg, rm, false, [0x0F, op]);
    void SseM(int prefix, int reg, Operand m, byte op, bool w = false) => EmitRM(prefix, w, reg, m, [0x0F, op]);

    public virtual void Movsd(XMMRegister dst, Operand src) => SseM(0xF2, (int)dst, src, 0x10);
    public virtual void Movsd(Operand dst, XMMRegister src) => SseM(0xF2, (int)src, dst, 0x11);
    public virtual void Movupd(Operand dst, XMMRegister src) => SseM(0x66, (int)src, dst, 0x11);
    public void Movupd(XMMRegister dst, Operand src) => SseM(0x66, (int)dst, src, 0x10);
    public virtual void Movss(XMMRegister dst, Operand src) => SseM(0xF3, (int)dst, src, 0x10);
    public virtual void Movss(Operand dst, XMMRegister src) => SseM(0xF3, (int)src, dst, 0x11);
    /// <summary>cvtss2sd: float -> double.</summary>
    public virtual void Cvtss2sd(XMMRegister dst, XMMRegister src) => Sse(0xF3, (int)dst, (int)src, 0x5A);
    /// <summary>cvtsd2ss: double -> float (round to nearest, as a C# (float) cast).</summary>
    public virtual void Cvtsd2ss(XMMRegister dst, XMMRegister src) => Sse(0xF2, (int)dst, (int)src, 0x5A);
    /// <summary>movapd dst, src: the register move V8's Move(XMMRegister, XMMRegister) uses.</summary>
    public virtual void Movapd(XMMRegister dst, XMMRegister src) => Sse(0x66, (int)dst, (int)src, 0x28);
    /// <summary>movq xmm, r64.</summary>
    public virtual void Movq(XMMRegister dst, Register src) => EmitRR(0x66, true, (int)dst, (int)src, false, [0x0F, 0x6E]);
    /// <summary>movq r64, xmm.</summary>
    public virtual void Packuswb(XMMRegister dst, XMMRegister src) => EmitRR(0x66, false, (int)dst, (int)src, false, [0x0F, 0x67]);
    public virtual void Movq(Register dst, XMMRegister src) => EmitRR(0x66, true, (int)src, (int)dst, false, [0x0F, 0x7E]);
    public virtual void Addsd(XMMRegister dst, XMMRegister src) => Sse(0xF2, (int)dst, (int)src, 0x58);
    public virtual void Subsd(XMMRegister dst, XMMRegister src) => Sse(0xF2, (int)dst, (int)src, 0x5C);
    public virtual void Mulsd(XMMRegister dst, XMMRegister src) => Sse(0xF2, (int)dst, (int)src, 0x59);
    public virtual void Divsd(XMMRegister dst, XMMRegister src) => Sse(0xF2, (int)dst, (int)src, 0x5E);
    public virtual void Sqrtsd(XMMRegister dst, XMMRegister src) => Sse(0xF2, (int)dst, (int)src, 0x51);
    public virtual void Addsd(XMMRegister dst, Operand src) => SseM(0xF2, (int)dst, src, 0x58);
    public virtual void Mulsd(XMMRegister dst, Operand src) => SseM(0xF2, (int)dst, src, 0x59);
    public virtual void Ucomisd(XMMRegister a, XMMRegister b) => Sse(0x66, (int)a, (int)b, 0x2E);
    public virtual void Xorpd(XMMRegister dst, XMMRegister src) => Sse(0x66, (int)dst, (int)src, 0x57);
    public virtual void Andpd(XMMRegister dst, XMMRegister src) => Sse(0x66, (int)dst, (int)src, 0x54);
    /// <summary>cvtlsi2sd: int32 -> double.</summary>
    public virtual void Cvtlsi2sd(XMMRegister dst, Register src) => Sse(0xF2, (int)dst, (int)src, 0x2A);
    /// <summary>cvtqsi2sd: int64 -> double.</summary>
    public virtual void Cvtqsi2sd(XMMRegister dst, Register src) => Sse(0xF2, (int)dst, (int)src, 0x2A, w: true);
    /// <summary>cvttsd2si: double -> int32, truncating (0x80000000 for NaN and out of range).</summary>
    public virtual void Cvttsd2si(Register dst, XMMRegister src) => Sse(0xF2, (int)dst, (int)src, 0x2C);
    /// <summary>cvttsd2siq: double -> int64, truncating (long.MinValue for NaN and out of range).</summary>
    public virtual void Cvttsd2siq(Register dst, XMMRegister src) => Sse(0xF2, (int)dst, (int)src, 0x2C, w: true);

    // ---- What WebAssembly needs besides (src/V8Sharp.Native/Machine/Wasm) ------------------------------------

    public virtual void Addss(XMMRegister dst, XMMRegister src) => Sse(0xF3, (int)dst, (int)src, 0x58);
    public virtual void Subss(XMMRegister dst, XMMRegister src) => Sse(0xF3, (int)dst, (int)src, 0x5C);
    public virtual void Mulss(XMMRegister dst, XMMRegister src) => Sse(0xF3, (int)dst, (int)src, 0x59);
    public virtual void Divss(XMMRegister dst, XMMRegister src) => Sse(0xF3, (int)dst, (int)src, 0x5E);
    public virtual void Sqrtss(XMMRegister dst, XMMRegister src) => Sse(0xF3, (int)dst, (int)src, 0x51);
    /// <summary>The smaller (or larger) value, the second operand if they are equal or not ordered (x64 only).</summary>
    public void MinMax(XMMRegister dst, XMMRegister src, bool max, bool single) => Sse(single ? 0xF3 : 0xF2, (int)dst, (int)src, (byte)(max ? 0x5F : 0x5D));
    public virtual void Ucomiss(XMMRegister a, XMMRegister b) => Sse(0, (int)a, (int)b, 0x2E);
    public virtual void Orpd(XMMRegister dst, XMMRegister src) => Sse(0x66, (int)dst, (int)src, 0x56);
    public virtual void Roundss(XMMRegister dst, XMMRegister src, RoundingMode mode)
    {
        EmitRR(0x66, false, (int)dst, (int)src, false, [0x0F, 0x3A, 0x0A]);
        Emit((int)mode | 8);
    }
    public virtual void Cvtqsi2ss(XMMRegister dst, Register src) => Sse(0xF3, (int)dst, (int)src, 0x2A, w: true);
    /// <summary>movd.</summary>
    public virtual void Movl(XMMRegister dst, Register src) => EmitRR(0x66, false, (int)dst, (int)src, false, [0x0F, 0x6E]);
    public virtual void Movl(Register dst, XMMRegister src) => EmitRR(0x66, false, (int)src, (int)dst, false, [0x0F, 0x7E]);

    public virtual void Andq(Register dst, int imm) => AluRI(Alu.And, dst, imm, true);
    public virtual void Orq(Register dst, int imm) => AluRI(Alu.Or, dst, imm, true);
    public virtual void Xorq(Register dst, int imm) => AluRI(Alu.Xor, dst, imm, true);
    public virtual void Movsxbl(Register dst, Register src) => EmitRR(0, false, (int)dst, (int)src, true, [0x0F, 0xBE]);
    public virtual void Movsxwl(Register dst, Register src) => EmitRR(0, false, (int)dst, (int)src, false, [0x0F, 0xBF]);
    public virtual void Movsxbq(Register dst, Register src) => EmitRR(0, true, (int)dst, (int)src, false, [0x0F, 0xBE]);
    public virtual void Movsxwq(Register dst, Register src) => EmitRR(0, true, (int)dst, (int)src, false, [0x0F, 0xBF]);
    public virtual void Movsxbq(Register dst, Operand src) => EmitRM(0, true, (int)dst, src, [0x0F, 0xBE]);
    public virtual void Movsxwq(Register dst, Operand src) => EmitRM(0, true, (int)dst, src, [0x0F, 0xBF]);
    public virtual void Movsxlq(Register dst, Operand src) => EmitRM(0, true, (int)dst, src, [0x63]);

    /// <summary>A rotation to the left by a constant.</summary>
    public virtual void Rotate(Register r, int amount, bool wide) => ShiftImm(Shift.Rol, r, amount, wide);
    public enum ShiftKind { Left, RightLogical, Right, RotateLeft, RotateRight }
    /// <summary>A shift or rotation by cl (x64 only).</summary>
    public void Shift_cl(ShiftKind kind, Register r, bool wide) =>
        EmitRR(0, wide, (int)(kind switch { ShiftKind.Left => Shift.Shl, ShiftKind.RightLogical => Shift.Shr, ShiftKind.Right => Shift.Sar, ShiftKind.RotateLeft => Shift.Rol, _ => Shift.Ror }), (int)r, false, [0xD3]);
    /// <summary>shlx, shrx, sarx (BMI2; x64 only).</summary>
    public void Shiftx(ShiftKind kind, Register dst, Register src, Register by, bool wide)
    {
        int pp = kind switch { ShiftKind.Left => 1, ShiftKind.RightLogical => 3, _ => 2 };
        Emit(0xC4);
        Emit(((int)dst < 8 ? 0x80 : 0) | 0x40 | ((int)src < 8 ? 0x20 : 0) | 2);
        Emit((wide ? 0x80 : 0) | (~(int)by & 15) << 3 | pp);
        Emit(0xF7);
        Emit(0xC0 | ((int)dst & 7) << 3 | ((int)src & 7));
    }

    void BitCount(Register dst, Register src, bool wide, byte op)
    {
        Emit(0xF3);
        EmitRex(wide, (int)dst, 0, (int)src);
        Emit(0x0F); Emit(op);
        Emit(0xC0 | ((int)dst & 7) << 3 | ((int)src & 7));
    }
    public virtual void Lzcnt(Register dst, Register src, bool wide) => BitCount(dst, src, wide, 0xBD);
    public virtual void Tzcnt(Register dst, Register src, bool wide) => BitCount(dst, src, wide, 0xBC);
    public virtual void Popcnt(Register dst, Register src, bool wide) => BitCount(dst, src, wide, 0xB8);

    /// <summary>rax, rdx = rdx:rax / src (x64 only).</summary>
    public void DivideAccumulator(Register src, bool signed, bool wide) => EmitRR(0, wide, signed ? 7 : 6, (int)src, false, [0xF7]);
    public void Cqo() { Emit(0x48); Emit(0x99); }

    // ---- x87 (fmod: fprem is exact, as V8's Float64Mod on ia32 and x64) ------------------------------------

    /// <summary>fld qword [m].</summary>
    public virtual void Fld_d(Operand m) => EmitRM(0, false, 0, m, [0xDD]);
    /// <summary>fstp qword [m].</summary>
    public virtual void Fstp_d(Operand m) => EmitRM(0, false, 3, m, [0xDD]);
    /// <summary>fstp st(0): pops the x87 stack.</summary>
    public virtual void Fstp_st0() { Emit(0xDD); Emit(0xD8); }
    public virtual void Fprem() { Emit(0xD9); Emit(0xF8); }
    /// <summary>fnstsw ax.</summary>
    public virtual void Fnstsw_ax() { Emit(0xDF); Emit(0xE0); }

    /// <summary>RoundingMode (roundsd's immediate).</summary>
    public enum RoundingMode : byte { kRoundToNearest = 0, kRoundDown = 1, kRoundUp = 2, kRoundToZero = 3 }

    /// <summary>roundsd (SSE4.1): rounds without raising the precision exception (imm bit 3).</summary>
    public virtual void Roundsd(XMMRegister dst, XMMRegister src, RoundingMode mode)
    {
        EmitRR(0x66, false, (int)dst, (int)src, false, [0x0F, 0x3A, 0x0B]);
        Emit((int)mode | 8);
    }
}
