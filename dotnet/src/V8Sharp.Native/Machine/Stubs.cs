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
    static readonly Dictionary<nint, nint> s_withLoads = [];

    /// <summary>The entry for a helper that loads a named property: it looks in the isolate's table of loads first.</summary>
    public static HelperStub WithLoads(System.Reflection.MethodInfo method, HelperStub stub)
    {
        if (stub.Address != 0 && method.Name == nameof(Maglev.MaglevReducedBuiltins.RegExpPrototypeTest))
            lock (s_withLoads)
            {
                if (!s_withLoads.TryGetValue(stub.Address, out nint test)) s_withLoads[stub.Address] = test = RegExpAssembler.GenerateTest(stub.Address);
                return test == 0 ? stub : stub with { Address = test };
            }
        bool keyed = method.Name == nameof(Baseline.BaselineBuiltins.GetKeyedPropertySlow);
        if (stub.Address == 0 || !keyed && method.Name != nameof(Maglev.MaglevBuiltins.LoadICMegamorphic)) return stub;
        lock (s_withLoads)
        {
            if (!s_withLoads.TryGetValue(stub.Address, out nint address)) s_withLoads[stub.Address] = address = GenerateLoad(stub.Address, keyed);
            return address == 0 ? stub : stub with { Address = address };
        }
    }

    /// <summary>(isolate, vector, slot, receiver, key) or (isolate, vector, slot, receiver, cache, name). Changes rax, r10 and r11 only.</summary>
    static nint GenerateLoad(nint helper, bool keyed)
    {
        var m = new Masm();
        Assembler a = m.A;
        int o = Masm.Arguments[3], name = Masm.Windows ? Reg64.Rax : Masm.Arguments[keyed ? 4 : 5], x = Masm.Scratch, y = Masm.Scratch2;
        Label slow = m.NewLabel(), constant = m.NewLabel(), fields = m.NewLabel();
        if (Masm.Windows) m.Load(name, Masm.StackPointer, keyed ? 40 : 48);
        CheckReceiver(m, o, slow);
        m.LoadHeap(y, o, Layout.JSReceiver_Map);
        a.Leal(Reg.r10, new Operand(Reg.r11, 0, (Reg)name, ScaleFactor.times_1));
        a.Shrl(Reg.r10, 3);
        a.Andl(Reg.r10, LoadEntry.kCount - 1);
        a.Shll(Reg.r10, 4);
        a.Addq(Reg.r10, new Operand(Reg.r13, MachineIsolate.kLoads));
        a.Cmpl(Reg.r11, new Operand(Reg.r10, 4));
        m.Jump(Cond.NotEqual, slow);
        a.Cmpl((Reg)name, new Operand(Reg.r10, 0));
        m.Jump(Cond.NotEqual, slow);
        m.Load(y, x, 8);
        m.CompareImmediate(y, 0);
        m.Jump(Cond.Equal, constant);
        m.Jump(Cond.Less, fields);
        a.Addl(Reg.r11, (Reg)o);
        m.LoadHeap(Masm.Result, y, 0);
        a.Ret();
        m.Bind(constant);
        m.Load(Masm.Result, x, 12);
        a.Ret();
        m.Bind(fields);
        m.LoadHeap(x, o, Layout.JSObject__fields);
        a.Subl(Reg.r10, Reg.r11);
        m.LoadHeap(Masm.Result, x, 0);
        a.Ret();
        m.Bind(slow);
        m.Immediate64(x, helper);
        a.Jmp(Reg.r10);
        return m.Finish();
    }

    public static nint CallAnyStub, CallFunctionStub, ForwardStub;
    internal static class Reg64 { public const int Rax = 0, Rcx = 1, Rdx = 2; }

    /// <summary>The cell of the function in the function's register, in the second scratch register; slow if it is no function or has none.</summary>
    static void LoadCell(Masm m, Label slow)
    {
        int f = Masm.CallFunction, t = Masm.Scratch;
        m.Test(f, 1); m.Jump(Cond.NotZero, slow);
        m.CompareImmediate(f, 0); m.Jump(Cond.Equal, slow);
        m.LoadHeap16(t, f, 0);
        m.CompareImmediate(t, Layout.JSFunction__Type); m.Jump(Cond.Below, slow);
        m.CompareImmediate(t, Layout.JSFunction__Last); m.Jump(Cond.Above, slow);
        m.LoadHeap(t, f, Layout.JSFunction_RawFeedbackCell);
        m.CompareImmediate(t, 0); m.Jump(Cond.Equal, slow);
        m.LoadHeap(t, t, Layout.FeedbackCell_Value);
        m.Test(t, 1); m.Jump(Cond.NotZero, slow);
        m.CompareImmediate(t, 0); m.Jump(Cond.Equal, slow);
        m.LoadHeap16(Masm.Scratch2, t, 0);
        m.CompareImmediate(Masm.Scratch2, Layout.FeedbackVector__Type); m.Jump(Cond.NotEqual, slow);
        m.A.Movq(Reg.r11, new Operand(Reg.r14, Layout.FeedbackVector_CallCell, Reg.r10, ScaleFactor.times_1));
        m.A.Testq(Reg.r11, Reg.r11); m.Jump(Cond.Equal, slow);
    }

    static void CheckReceiver(Masm m, int r, Label fail)
    {
        m.Test(r, 1); m.Jump(Cond.NotZero, fail);
        m.CompareImmediate(r, 0); m.Jump(Cond.Equal, fail);
        m.LoadHeap16(Masm.Scratch, r, 2);
        m.CompareImmediate(Masm.Scratch, (int)InstanceTypeChecks.FirstJSReceiver); m.Jump(Cond.Below, fail);
    }

    /// <summary>The receiver in memory, as the function of the cell wants it.</summary>
    static void ConvertReceiver(Masm m, int b, int offset, Label slow)
    {
        Label done = m.NewLabel(), check = m.NewLabel();
        m.CompareMemory(Masm.Scratch2, kCellSloppy, 0); m.Jump(Cond.Equal, done);
        m.Load(Reg64.Rax, b, offset);
        m.CompareImmediate(Reg64.Rax, 0); m.Jump(Cond.NotEqual, check);
        m.Load(Reg64.Rax, Masm.Scratch2, kCellProxy);
        m.Store64(b, offset, Reg64.Rax);
        m.Jump(done);
        m.Bind(check);
        CheckReceiver(m, Reg64.Rax, slow);
        m.Bind(done);
    }

    /// <summary>
    /// Calls the cell's code from a frame of the stub's own (an ArgumentsAdaptorFrame: it has no site, so stack
    /// walks see no function in it) with so many arguments (at least those at source, the receiver first).
    /// </summary>
    static void AdaptedCall(Masm m, int source, int count, int receiver = -1)
    {
        Label copy = m.NewLabel(), fill = m.NewLabel(), filled = m.NewLabel();
        m.Enter();
        m.MoveStack(MachineFrame.kFirstSlot + 8);
        for (int at = MachineFrame.kFunction; at > MachineFrame.kFirstSlot; at -= 8) m.StoreImmediate64(Masm.FramePointer, at, 0);
        // (The receiver too. An odd number of words, with the five above, keeps the stack aligned to 16 bytes.)
        m.Address(Reg64.Rax, count, 1);
        m.A.Orl(Reg.rax, 1);
        m.A.Shll(Reg.rax, 3);
        m.A.Subq(Reg.rsp, Reg.rax);
        // From the last one down: undefined for those that were not passed.
        m.Bind(fill);
        m.Compare(count, Masm.CallArgc); m.Jump(Cond.LessEqual, filled);
        m.A.Movq(new Operand(Reg.rsp, 0, (Reg)count, ScaleFactor.times_8), 0);
        m.AddImmediate64(count, -1);
        m.Jump(fill);
        m.Bind(filled);
        m.Bind(copy);
        m.A.Movq(Reg.rax, new Operand((Reg)source, 0, (Reg)count, ScaleFactor.times_8));
        m.A.Movq(new Operand(Reg.rsp, 0, (Reg)count, ScaleFactor.times_8), Reg.rax);
        m.A.Subl((Reg)count, 1);
        m.Jump(Cond.GreaterEqual, copy);
        if (receiver >= 0) m.Store64(Masm.StackPointer, 0, receiver);
        m.A.Call(new Operand(Reg.r11, 0));
        m.Leave();
    }

    /// <summary>
    /// Calls anything with the arguments on the stack (Builtins::Call): the callee in the function's register. Or
    /// f.call(receiver, ...): then rdx has the function call itself, for an f that is no function.
    /// </summary>
    static nint GenerateCallAny(bool windows, bool viaCall)
    {
        var m = new Masm();
        {
            Label slow = m.NewLabel(), adapt = m.NewLabel();
            LoadCell(m, slow);
            ConvertReceiver(m, Masm.StackPointer, 8, slow);
            m.Load(Masm.Scratch, Masm.Scratch2, kCellFormal);
            m.Compare(Masm.Scratch, Masm.CallArgc);
            m.Jump(Cond.Greater, adapt);
            m.A.Jmp(new Operand(Reg.r11, 0));
            m.Bind(adapt);
            // (Fewer arguments than parameters: they move to a frame of the stub's.)
            m.Address(Reg64.Rcx, Masm.StackPointer, 8);
            AdaptedCall(m, Reg64.Rcx, Masm.Scratch);
            m.Bind(slow);
            m.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer);
            m.Address(Masm.Scratch, Masm.StackPointer, 8);
            int space = Masm.ShadowSpace + 8 + (windows && viaCall ? 16 : 0);
            m.MoveStack(-space);
            if (viaCall) { if (windows) m.Store64(Masm.StackPointer, 32, Reg64.Rdx); else m.Move(Masm.Arguments[4], Reg64.Rdx); }
            m.Move(Masm.Scratch2, Masm.CallArgc);
            m.Move(Masm.Arguments[1], Masm.CallFunction);
            m.Move(Masm.Arguments[2], Masm.Scratch2);
            m.Move(Masm.Arguments[3], Masm.Scratch);
            m.Move(Masm.Arguments[0], Masm.Roots);
            m.Call(viaCall ? (nint)(delegate* unmanaged<MachineIsolate*, uint, int, ulong*, uint, uint>)&CallFunctionSlow
                : (nint)(delegate* unmanaged<MachineIsolate*, uint, int, ulong*, uint>)&CallAnySlow);
            m.MoveStack(space);
            m.A.Ret();
        }
        return m.Finish();
    }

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
        CallAnyStub = GenerateCallAny(windows, viaCall: false);
        CallFunctionStub = GenerateCallAny(windows, viaCall: true);

        // f.apply(receiver, arguments) with the caller's own arguments; the receiver is where the argument count goes (Builtins::CallForwardVarargs).
        m = new Masm();
        {
            Label slow = m.NewLabel(), enough = m.NewLabel();
            m.Move(Reg64.Rdx, Masm.CallArgc);
            m.Load(Masm.CallArgc, Masm.FramePointer, MachineFrame.kArgc);
            m.A.Andl(Reg.rsi, int.MaxValue);
            m.CompareImmediate(Masm.CallArgc, 200);
            m.Jump(Cond.Greater, slow);
            LoadCell(m, slow);
            m.CompareMemory(Masm.Scratch2, kCellSloppy, 0);
            Label converted = m.NewLabel();
            m.Jump(Cond.Equal, converted);
            CheckReceiver(m, Reg64.Rdx, slow);
            m.Bind(converted);
            m.Load(Masm.Scratch, Masm.Scratch2, kCellFormal);
            m.Compare(Masm.Scratch, Masm.CallArgc);
            m.Jump(Cond.Greater, enough);
            m.Move(Masm.Scratch, Masm.CallArgc);
            m.Bind(enough);
            m.Address(Reg64.Rcx, Masm.FramePointer, 16);
            AdaptedCall(m, Reg64.Rcx, Masm.Scratch, Reg64.Rdx);
            m.Bind(slow);
            m.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer);
            space = Masm.ShadowSpace + 8 + (windows ? 16 : 0);
            m.MoveStack(-space);
            if (windows) m.StoreImmediate64(Masm.StackPointer, 32, 0);
            m.Move(Masm.Scratch, Reg64.Rdx);
            m.Move(Masm.Arguments[2], Masm.CallFunction);
            m.Move(Masm.Arguments[3], Masm.Scratch);
            m.Address(Masm.Arguments[1], Masm.FramePointer, 0);
            if (!windows) m.Immediate(Masm.Arguments[4], 0);
            m.Move(Masm.Arguments[0], Masm.Roots);
            m.Call(ForwardArgumentsStub.Address);
            m.MoveStack(space);
            m.A.Ret();
        }
        ForwardStub = m.Finish();
        if (CallAnyStub == 0 || CallFunctionStub == 0 || ForwardStub == 0 || entry == 0 || DeoptStub == 0 || s_genericCall == 0) throw new InvalidOperationException("no executable memory");
        Volatile.Write(ref s_entry, entry);
    }
}
