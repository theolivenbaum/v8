// The arm64 forms of the shared instructions, against LLVM's disassembler (V8: test/unittests/assembler/disasm-arm64-unittest.cc).
using System.Diagnostics;
using V8Sharp.Codegen.X64;
using static V8Sharp.Codegen.X64.Register;
using static V8Sharp.Codegen.X64.XMMRegister;
using static V8Sharp.Codegen.X64.Condition;

namespace V8Sharp.Tests.Codegen;

public class AssemblerArm64Test
{
    static readonly (Action<V8Sharp.Codegen.Arm64.Assembler> Emit, string Expected)[] s_forms =
    [
        (a => a.Movl(rax, rcx), "mov w0, w3"),
        (a => a.Movq(rbx, r12), "mov x19, x20"),
        (a => a.Movq(rsp, rbp), "mov x28, x29; and sp, x28, #0xfffffffffffffff0"),
        (a => a.Movl(rax, 0), "mov w0, #0"),
        (a => a.Movl(rax, -2), "mov w0, #-2"),
        (a => a.Movl(rax, 0x12345678), "mov w0, #22136; movk w0, #4660, lsl #16"),
        (a => a.Movq(r11, 0x7F0012345678L), "mov x11, #22136; movk x11, #4660, lsl #16; movk x11, #32512, lsl #32"),
        (a => a.Movq(r11, long.MinValue), "mov x11, #-9223372036854775808"),
        (a => a.Movl(rax, new Operand(r14, 12, rsi)), "add x16, x23, w1, uxtw; ldr w0, [x16, #12]"),
        (a => a.Movl(rax, new Operand(r10, -8, rcx, ScaleFactor.times_4)), "add x16, x10, x3, lsl #2; ldur w0, [x16, #-8]"),
        (a => a.Movq(rax, new Operand(rbp, -24)), "ldur x0, [x29, #-24]"),
        (a => a.Movl(new Operand(r13, 16000), rdx), "str w2, [x22, #16000]"),
        (a => a.Movl(new Operand(r13, 20001), rdx), "mov x15, #20001; add x16, x22, x15; str w2, [x16]"),
        (a => a.Movl(new Operand(r14, 0, r10), 300), "mov w17, #300; add x16, x23, w10, uxtw; str w17, [x16]"),
        (a => a.Movq(new Operand(rbp, -16), 0), "stur xzr, [x29, #-16]"),
        (a => a.Movzxwl(rdx, new Operand(r14, 2, rdi)), "add x16, x23, w6, uxtw; ldrh w2, [x16, #2]"),
        (a => a.Movzxbl(rdx, new Operand(r10, 3)), "ldrb w2, [x10, #3]"),
        (a => a.Movsxbl(rdx, new Operand(r10, 3)), "ldrsb w2, [x10, #3]"),
        (a => a.Movsxwl(rdx, new Operand(r10, 4)), "ldrsh w2, [x10, #4]"),
        (a => a.Movw(new Operand(r10, 4), rdx), "strh w2, [x10, #4]"),
        (a => a.Movzxbl(rdx, rdx), "uxtb w2, w2"),
        (a => a.Leaq(r10, new Operand(r10, 8, r11, ScaleFactor.times_4)), "add x16, x10, x11, lsl #2; add x10, x16, #8"),
        (a => a.Leal(r10, new Operand(r11, 0, r8)), "add w10, w11, w4"),
        (a => a.Leal(rax, new Operand(rdx, -32)), "sub w0, w2, #32"),
        (a => a.Addl(rax, rdx), "adds w0, w0, w2"),
        (a => a.Addq(rsp, 56), "adds x28, x28, #56; and sp, x28, #0xfffffffffffffff0"),
        (a => a.Subl(rax, 1), "subs w0, w0, #1"),
        (a => a.Subl(rax, -4096), "adds w0, w0, #1, lsl #12"),
        (a => a.Addl(rax, 0x12345), "mov w14, #9029; movk w14, #1, lsl #16; adds w0, w0, w14"),
        (a => a.Andl(rax, ~7), "ands w0, w0, #0xfffffff8"),
        (a => a.Andl(rax, int.MaxValue), "ands w0, w0, #0x7fffffff"),
        (a => a.Andl(rax, unchecked((int)0x80000001)), "ands w0, w0, #0x80000001"),
        (a => a.Andl(rax, 5), "mov w14, #5; ands w0, w0, w14"),
        (a => a.Orl(rax, 1), "orr w0, w0, #0x1"),
        (a => a.Xorl(rax, rax), "mov w0, #0"),
        (a => a.Xorl(rax, rdx), "eor w0, w0, w2"),
        (a => a.Cmpl(rax, 255), "cmp w0, #255"),
        (a => a.Cmpl(rax, -1), "cmn w0, #1"),
        (a => a.Cmpl(new Operand(r10, 4), 70000), "ldr w17, [x10, #4]; mov w14, #4464; movk w14, #1, lsl #16; cmp w17, w14"),
        (a => a.Cmpq(rsp, new Operand(r13, 8)), "ldr x17, [x22, #8]; cmp x28, x17"),
        (a => a.Testl(rax, 1), "tst w0, #0x1"),
        (a => a.Testq(r11, r11), "tst x11, x11"),
        (a => { a.Cmpl(rax, rdx); a.Setcc(below, rcx); }, "cmp w0, w2; cset w3, lo"),
        (a => { a.Cmpl(rax, rdx); a.Cmovl(greater, rcx, rdx); }, "cmp w0, w2; csel w3, w2, w3, gt"),
        (a => { a.Ucomisd(xmm0, xmm9); a.Setcc(above, rcx); }, "fcmp d0, d17; cset w3, gt"),
        (a => a.Imull(rax, rdx), "smull x16, w0, w2; cmp x16, w16, sxtw; mov w0, w16"),
        (a => a.Divide(rax, rcx, rdx, true), "sdiv w17, w3, w2; msub w0, w17, w2, w3"),
        (a => a.Negl(rax), "negs w0, w0"),
        (a => a.Notl(rax), "mvn w0, w0"),
        (a => a.Shll(rax, 4), "lsl w0, w0, #4"),
        (a => a.Shrl(rax, 4), "lsr w0, w0, #4"),
        (a => a.Sarl(rax, 31), "asr w0, w0, #31"),
        (a => a.Shlq(rax, 4), "lsl x0, x0, #4"),
        (a => a.ShiftBy(0, rax, rcx, rdx), "lsl w0, w3, w2"),
        (a => a.ShiftBy(1, rax, rcx, rdx), "lsr w0, w3, w2"),
        (a => a.ShiftBy(2, rax, rcx, rdx), "asr w0, w3, w2"),
        (a => a.Pushq(rbx), "sub x28, x28, #8; and sp, x28, #0xfffffffffffffff0; str x19, [x28]"),
        (a => a.Popq(rbx), "ldr x19, [x28], #8"),
        (a => a.Ret(), "ldr x30, [x28], #8; ret"),
        (a => a.Jmp(r10), "ldr x30, [x28], #8; br x10"),
        (a => a.JmpInside(rax), "br x0"),
        (a => a.Call(r11), "blr x11"),
        (a => a.Call(new Operand(r11, 0)), "ldr x16, [x11]; blr x16"),
        (a => a.Int3(), "brk #0"),
        (a => a.PatchNumber(a.StorePatchable(new Operand(rbp, -32)), 0x70002), "mov w17, #2; movk w17, #7, lsl #16; stur x17, [x29, #-32]"),
        (a => a.Movsd(xmm8, new Operand(r10, 16)), "ldr d16, [x10, #16]"),
        (a => a.Movsd(new Operand(r10, -8), xmm7), "stur d7, [x10, #-8]"),
        (a => a.Movupd(new Operand(r10, 32), xmm14), "str q22, [x10, #32]"),
        (a => a.Movupd(new Operand(r10, 24), xmm14), "stur q22, [x10, #24]"),
        (a => a.Movapd(xmm1, xmm2), "fmov d1, d2"),
        (a => a.Movq(xmm1, rdx), "fmov d1, x2"),
        (a => a.Movq(rdx, xmm1), "fmov x2, d1"),
        (a => a.Packuswb(xmm0, xmm0), "sqxtun v0.8b, v0.8h"),
        (a => a.Addsd(xmm0, xmm1), "fadd d0, d0, d1"),
        (a => a.Subsd(xmm0, xmm1), "fsub d0, d0, d1"),
        (a => a.Mulsd(xmm0, xmm1), "fmul d0, d0, d1"),
        (a => a.Divsd(xmm0, xmm1), "fdiv d0, d0, d1"),
        (a => a.Sqrtsd(xmm0, xmm1), "fsqrt d0, d1"),
        (a => a.Xorpd(xmm0, xmm0), "movi v0.2d, #0000000000000000"),
        (a => a.Xorpd(xmm0, xmm1), "eor v0.16b, v0.16b, v1.16b"),
        (a => a.Andpd(xmm0, xmm1), "and v0.16b, v0.16b, v1.16b"),
        (a => a.Cvtlsi2sd(xmm0, rdx), "scvtf d0, w2"),
        (a => a.Cvtqsi2sd(xmm0, rdx), "scvtf d0, x2"),
        (a => a.Cvttsd2siInRange(rdx, xmm0), "fcvtzs w2, d0"),
        (a => a.Cvttsd2si(rdx, xmm0), "fcmp d0, d0; fcvtzs x17, d0; sxtw x14, w17; ccmp x17, x14, #0, vc; mov w14, #-2147483648; csel w2, w17, w14, eq"),
        (a => a.Cvtss2sd(xmm0, xmm1), "fcvt d0, s1"),
        (a => a.Cvtsd2ss(xmm0, xmm1), "fcvt s0, d1"),
        (a => a.Addss(xmm0, xmm1), "fadd s0, s0, s1"),
        (a => a.Subss(xmm0, xmm1), "fsub s0, s0, s1"),
        (a => a.Mulss(xmm0, xmm1), "fmul s0, s0, s1"),
        (a => a.Divss(xmm0, xmm1), "fdiv s0, s0, s1"),
        (a => a.Sqrtss(xmm0, xmm1), "fsqrt s0, s1"),
        (a => a.FloatMinMax(xmm0, xmm1, xmm2, false, true), "fmin s0, s1, s2"),
        (a => a.FloatMinMax(xmm0, xmm1, xmm2, true, false), "fmax d0, d1, d2"),
        (a => a.Ucomiss(xmm0, xmm1), "fcmp s0, s1"),
        (a => a.Orpd(xmm0, xmm1), "orr v0.16b, v0.16b, v1.16b"),
        (a => a.Roundsd(xmm0, xmm1, Assembler.RoundingMode.kRoundToNearest), "frintn d0, d1"),
        (a => a.Roundsd(xmm0, xmm1, Assembler.RoundingMode.kRoundUp), "frintp d0, d1"),
        (a => a.Roundss(xmm0, xmm1, Assembler.RoundingMode.kRoundDown), "frintm s0, s1"),
        (a => a.Roundss(xmm0, xmm1, Assembler.RoundingMode.kRoundToZero), "frintz s0, s1"),
        (a => a.Cvtqsi2ss(xmm0, rdx), "scvtf s0, x2"),
        (a => a.Movl(xmm1, rdx), "fmov s1, w2"),
        (a => a.Movl(rdx, xmm1), "fmov w2, s1"),
        (a => a.Cvttsd2siq(rdx, xmm0), "fcmp d0, d0; fcvtzs x17, d0; mov x14, #-9223372036854775808; csel x17, x14, x17, vs; add x15, x17, #1; cmp x15, x14; csel x2, x14, x17, eq"),
        (a => a.Imulq(rax, rdx), "mul x0, x0, x2"),
        (a => a.Imulq(rax, rdx, -24), "mov x14, #-24; mul x0, x2, x14"),
        (a => a.Movsxbl(rax, rdx), "sxtb w0, w2"),
        (a => a.Movsxwl(rax, rdx), "sxth w0, w2"),
        (a => a.Movsxbq(rax, rdx), "sxtb x0, w2"),
        (a => a.Movsxwq(rax, rdx), "sxth x0, w2"),
        (a => a.Movsxbq(rdx, new Operand(r10, 3)), "ldrsb x2, [x10, #3]"),
        (a => a.Movsxwq(rdx, new Operand(r10, 4)), "ldrsh x2, [x10, #4]"),
        (a => a.Movsxlq(rdx, new Operand(r10, 4)), "ldrsw x2, [x10, #4]"),
        (a => a.Rotate(rax, 8, false), "ror w0, w0, #24"),
        (a => a.Rotate(rax, 8, true), "ror x0, x0, #56"),
        (a => a.ShiftBy(Assembler.ShiftKind.RotateLeft, rax, rcx, rdx, true), "neg x17, x2; ror x0, x3, x17"),
        (a => a.ShiftBy(Assembler.ShiftKind.RightLogical, rax, rcx, rdx, true), "lsr x0, x3, x2"),
        (a => a.Lzcnt(rax, rdx, false), "clz w0, w2"),
        (a => a.Tzcnt(rax, rdx, true), "rbit x0, x2; clz x0, x0"),
        (a => a.Divide(rax, rcx, rdx, false, false, true), "udiv x0, x3, x2"),
        (a => a.Divide(rax, rcx, rdx, true, true, true), "sdiv x17, x3, x2; msub x0, x17, x2, x3"),
        (a => a.EnterFromCSharp(), "stp x29, x30, [sp, #-96]!; mov x29, sp; stp x19, x20, [sp, #16]; stp x21, x22, [sp, #32]; stp x23, x24, [sp, #48]; stp x27, x28, [sp, #64]; mov x28, sp"),
        (a => a.LeaveToCSharp(), "mov sp, x29; ldp x19, x20, [sp, #16]; ldp x21, x22, [sp, #32]; ldp x23, x24, [sp, #48]; ldp x27, x28, [sp, #64]; ldp x29, x30, [sp], #96; ret"),
        (a => { Label l = a.NewLabel(); a.Cmpl(rax, rdx); a.J(equal, l); a.Jmp(l); a.Bind(l); }, "cmp w0, w2; b.eq #8; b #4"),
        (a => { Label l = a.NewLabel(); a.Bind(l); a.Ucomisd(xmm0, xmm1); a.J(not_equal, l); }, "fcmp d0, d1; b.vs #8; b.ne #-8"),
        (a => { Label l = a.NewLabel(); a.Bind(l); a.Ucomisd(xmm0, xmm1); a.J(equal, l); }, "fcmp d0, d1; b.vs #-4; b.eq #-8"),
        (a => { Label l = a.NewLabel(); a.Bind(l); a.Shrl(rax, 1); a.J(equal, l); }, "lsr w0, w0, #1; tst w0, w0; b.eq #-8"),
    ];

    [Fact]
    public void EncodingMatchesLlvm()
    {
        var wrong = new List<string>();
        foreach ((Action<V8Sharp.Codegen.Arm64.Assembler> emit, string expected) in s_forms)
        {
            var a = new V8Sharp.Codegen.Arm64.Assembler();
            emit(a);
            string? text = Disassemble(a.Code.ToArray());
            Assert.SkipWhen(text is null, "llvm-mc is not installed");
            if (text != expected) wrong.Add($"{expected}   is   {text}");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    /// <summary>Flags that arm64 does not leave as x64 does must not be used silently.</summary>
    [Fact]
    public void FlagsWithoutAnEquivalentThrow()
    {
        var a = new V8Sharp.Codegen.Arm64.Assembler();
        Label l = a.NewLabel();
        a.Testl(rax, rax);
        Assert.Throws<NotSupportedException>(() => a.J(below, l));
        a.Imull(rax, rdx);
        Assert.Throws<NotSupportedException>(() => a.J(equal, l));
        a.Xorl(rax, rdx); a.Movl(rcx, rax);
        Assert.Throws<NotSupportedException>(() => a.J(equal, l));
    }

    static string? Disassemble(byte[] code)
    {
        var info = new ProcessStartInfo("llvm-mc", "--disassemble -triple=aarch64 -mattr=+v8.1a") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        try
        {
            using Process p = Process.Start(info)!;
            p.StandardInput.Write(string.Join(" ", code.Select(static b => $"0x{b:x2}")));
            p.StandardInput.Close();
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return string.Join("; ", output.Split('\n').Select(static l => string.Join(" ", l.Split("//")[0].Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries))).Where(static l => l.Length > 0 && l[0] != '.'));
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
