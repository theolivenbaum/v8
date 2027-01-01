// Code that is the same for every function: the entry from C#, the deoptimization entry, and the call of a
// function without machine code (V8's JSEntry, DeoptimizationEntry and InterpreterEntryTrampoline,
// src/builtins/x64/builtins-x64.cc).
using System.Runtime.InteropServices;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;
using Reg = V8Sharp.Codegen.X64.Register;

namespace V8Sharp.Machine;

public static unsafe partial class Machine
{
    static void GenerateStubs()
    {
        bool windows = Masm.Windows;

        // uint entry(code, function, argc, args, count, m)
        var a = new Assembler();
        a.Pushq(Reg.rbp); a.Movq(Reg.rbp, Reg.rsp);
        a.Pushq(Reg.rbx); a.Pushq(Reg.r12); a.Pushq(Reg.r13); a.Pushq(Reg.r14); a.Pushq(Reg.r15);
        if (windows) { a.Pushq(Reg.rdi); a.Pushq(Reg.rsi); }
        int saved = windows ? 56 : 40, floats = windows ? 160 : 0;
        a.Subq(Reg.rsp, floats + 8);
        for (int i = 0; i < floats / 16; i++) a.Movsd(new Operand(Reg.rsp, 8 * i), (XMMRegister)(6 + i));
        Reg code = Reg.r10, function = Reg.r11, count = Reg.r12, args = Reg.rbx;
        if (windows)
        {
            a.Movq(code, Reg.rcx); a.Movl(function, Reg.rdx); a.Movl(Reg.rsi, Reg.r8); a.Movq(args, Reg.r9);
            a.Movl(count, new Operand(Reg.rbp, 48)); a.Movq(Reg.r13, new Operand(Reg.rbp, 56));
        }
        else
        {
            a.Movq(code, Reg.rdi); a.Movl(function, Reg.rsi); a.Movl(Reg.rsi, Reg.rdx); a.Movq(args, Reg.rcx);
            a.Movl(count, Reg.r8); a.Movq(Reg.r13, Reg.r9);
        }
        a.Movq(Reg.r14, (long)Ref.s_base);
        a.Movq(Reg.rax, new Operand(Reg.r13, MachineIsolate.kSegment));
        a.Movq(new Operand(Reg.rax, 0), Reg.rbp);
        a.Leaq(Reg.rax, new Operand(count, 1));
        a.Andl(Reg.rax, -2);
        a.Shll(Reg.rax, 3);
        a.Subq(Reg.rsp, Reg.rax);
        Label copy = a.NewLabel();
        a.Bind(copy);
        a.Movq(Reg.rax, new Operand(args, -8, count, ScaleFactor.times_8));
        a.Movq(new Operand(Reg.rsp, -8, count, ScaleFactor.times_8), Reg.rax);
        a.Subl(count, 1);
        a.J(Condition.not_equal, copy);
        a.Movl(Reg.rdi, function);
        a.Call(code);
        a.Leaq(Reg.rsp, new Operand(Reg.rbp, -saved - floats - 8));
        for (int i = 0; i < floats / 16; i++) a.Movsd((XMMRegister)(6 + i), new Operand(Reg.rsp, 8 * i));
        a.Addq(Reg.rsp, floats + 8);
        if (windows) { a.Popq(Reg.rsi); a.Popq(Reg.rdi); }
        a.Popq(Reg.r15); a.Popq(Reg.r14); a.Popq(Reg.r13); a.Popq(Reg.r12); a.Popq(Reg.rbx); a.Popq(Reg.rbp);
        a.Ret();
        nint entry = ExecutableMemory.Add(a.Code);

        // The exit's number is in the scratch register.
        var m = new Masm();
        int space = Masm.ShadowSpace + 8 * 32 + 8;
        m.MoveStack(-space);
        for (int r = 0; r < 32; r++) m.Store64(Masm.StackPointer, Masm.ShadowSpace + 8 * r, r);
        m.Move(Masm.Arguments[1], Masm.Scratch);
        m.Address(Masm.Arguments[2], Masm.StackPointer, Masm.ShadowSpace);
        m.Move(Masm.Arguments[3], Masm.FramePointer);
        m.Move(Masm.Arguments[0], Masm.Roots);
        m.Call((nint)(delegate* unmanaged<MachineIsolate*, int, ulong*, ulong*, uint>)&Deoptimize);
        m.MoveStack(space);
        m.A.Ret();
        DeoptStub = m.Finish();

        // The callee's frame is this stub's, without a function of its own.
        m = new Masm();
        m.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer);
        m.Address(Masm.Scratch, Masm.StackPointer, 8);
        space = Masm.ShadowSpace + 8;
        m.MoveStack(-space);
        m.Move(Masm.Scratch2, Masm.CallArgc);
        m.Move(Masm.Arguments[1], Masm.CallFunction);
        m.Move(Masm.Arguments[2], Masm.Scratch2);
        m.Move(Masm.Arguments[3], Masm.Scratch);
        m.Move(Masm.Arguments[0], Masm.Roots);
        m.Call((nint)(delegate* unmanaged<MachineIsolate*, uint, int, ulong*, uint>)&CallGeneric);
        m.MoveStack(space);
        m.A.Ret();
        s_genericCall = m.Finish();
        if (entry == 0 || DeoptStub == 0 || s_genericCall == 0) throw new InvalidOperationException("no executable memory");
        Volatile.Write(ref s_entry, entry);
    }
}
