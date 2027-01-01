// Entry to and exit from generated code: the stubs (V8's JSEntry, the
// interpreter entry trampoline, the deoptimization entry, the C entry stubs),
// the dispatch table, and the deoptimizer (src/deoptimizer/deoptimizer.cc),
// which here finishes the function in the interpreter and returns its result to
// the caller of the code.
//
// Not implemented: lazy deoptimization. Folded prototypes and globals that
// change while code runs on the stack end the program.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;
using Reg = V8Sharp.Codegen.X64.Register;

namespace V8Sharp.NativeHeap;

sealed class CompiledCode { public nint Address; }

static unsafe class Jit
{
    public static bool Enabled, Trace;
    public const int kStackOverflow = 1000;
    public const int kStubTable = Roots.kFormalCounts + 4 * Roots.kMaxFunctions;
    public static readonly List<DeoptExit> Exits = [];
    public static uint NaN;
    public static nint GetKeyedAddress, SliceAddress, HelperAddress, CallGenericAddress, DeoptStub, ThrowStub;
    public static int Compiles, Deopts;
#if COUNT
    public static readonly int[] Counts = new int[2000];
    public static readonly Dictionary<string, int> Entries = [];
#endif
    static nint s_trampoline;
    static delegate* unmanaged<nint, uint, ulong*, int, uint> s_entry;
    static Exception? s_pending;
    static int s_depth;

    public static void Init()
    {
        HelperAddress = (nint)(delegate* unmanaged<uint, uint, uint, int, uint>)&Helper;
        GetKeyedAddress = (nint)(delegate* unmanaged<uint, uint, uint>)&GetKeyed;
        SliceAddress = (nint)(delegate* unmanaged<uint, uint, uint, uint>)&Slice;
        CallGenericAddress = (nint)(delegate* unmanaged<uint, ulong*, int, uint>)&CallGeneric;
        NaN = Heap.AllocPermanent(Num.kSize);
        Heap.At(NaN, 0) = Map.HeapNumber; Unsafe.WriteUnaligned(Heap.Address(NaN) + Num.kValue, double.NaN);
        Reg[] saved = [Reg.rbp, Reg.rbx, Reg.r12, Reg.r13, Reg.r14, Reg.r15];

        // JSEntry(code, function, arguments, count)
        var a = new Assembler();
        Label exit = a.NewLabel(), loop = a.NewLabel(), call = a.NewLabel();
        foreach (Reg r in saved) a.Pushq(r);
        a.Movq(Reg.r13, (long)Heap.R); a.Movq(Reg.r14, (long)Heap.Base);
        a.Movq(Reg.rax, new Operand(Reg.r13, Roots.kHandler)); a.Pushq(Reg.rax);
        a.Movq(new Operand(Reg.r13, Roots.kHandler), Reg.rsp);
        a.Movq(Reg.r10, Reg.rdi);
        a.Leal(Reg.rax, new Operand(Reg.rcx, 1)); a.Andl(Reg.rax, ~1); a.Shlq(Reg.rax, 3); a.Subq(Reg.rsp, Reg.rax);
        a.Bind(loop);
        a.Subl(Reg.rcx, 1); a.J(Condition.negative, call);
        a.Movq(Reg.rax, new Operand(Reg.rdx, 0, Reg.rcx, ScaleFactor.times_8)); a.Movq(new Operand(Reg.rsp, 0, Reg.rcx, ScaleFactor.times_8), Reg.rax);
        a.Jmp(loop);
        a.Bind(call);
        a.Movl(Reg.rdi, Reg.rsi); a.Call(Reg.r10);
        a.Bind(exit);
        a.Movq(Reg.rsp, new Operand(Reg.r13, Roots.kHandler));
        a.Popq(Reg.rcx); a.Movq(new Operand(Reg.r13, Roots.kHandler), Reg.rcx);
        for (int i = saved.Length - 1; i >= 0; i--) a.Popq(saved[i]);
        a.Ret();
        int exitAt = a.PositionOf(exit);
        nint entry = ExecutableMemory.Add(a.Code);
        s_entry = (delegate* unmanaged<nint, uint, ulong*, int, uint>)entry;

        a = new Assembler();
        a.Movl(Reg.rax, -1); a.Movq(Reg.r11, entry + exitAt); a.Jmp(Reg.r11);
        ThrowStub = ExecutableMemory.Add(a.Code);

        void Throw() { Label ok = a.NewLabel(); a.Cmpl(Reg.rax, -1); a.J(Condition.not_equal, ok); a.Movq(Reg.r11, ThrowStub); a.Jmp(Reg.r11); a.Bind(ok); }

        // InterpreterEntryTrampoline: the function in rdi, its arguments above the return address
        a = new Assembler();
        a.Leaq(Reg.rsi, new Operand(Reg.rsp, 8)); a.Subq(Reg.rsp, 8);
        a.Movq(Reg.rax, (nint)(delegate* unmanaged<uint, ulong*, uint>)&Interpret); a.Call(Reg.rax);
        a.Addq(Reg.rsp, 8);
        Throw();
        a.Ret();
        s_trampoline = ExecutableMemory.Add(a.Code);

        a = new Assembler();
        a.Subq(Reg.rsp, 128);
        for (int i = 0; i < 16; i++) a.Movq(new Operand(Reg.rsp, 8 * i), (Reg)i);
        a.Movq(Reg.rdi, Reg.rsp); a.Movl(Reg.rsi, Reg.r10); a.Movq(Reg.rdx, Reg.rbp);
        a.Movq(Reg.rax, (nint)(delegate* unmanaged<ulong*, int, ulong*, uint>)&Deoptimize); a.Call(Reg.rax);
        Throw();
        a.Movq(Reg.rsp, Reg.rbp); a.Popq(Reg.rbp); a.Ret();
        DeoptStub = ExecutableMemory.Add(a.Code);

        Reg[] volatiles = [Reg.rax, Reg.rcx, Reg.rdx, Reg.rsi, Reg.rdi, Reg.r8, Reg.r9];
        for (Helpers h = 0; h <= Helpers.Push; h++)
        {
            a = new Assembler();
            foreach (Reg r in volatiles) a.Pushq(r);
            a.Movl(Reg.rdi, Reg.r10); a.Movl(Reg.rsi, Reg.r11); a.Movl(Reg.rcx, (int)h);
            a.Movq(Reg.rax, HelperAddress); a.Call(Reg.rax);
            Throw();
            a.Movl(Reg.r10, Reg.rax);
            for (int i = volatiles.Length - 1; i >= 0; i--) a.Popq(volatiles[i]);
            a.Ret();
            *(nint*)((byte*)Heap.R + kStubTable + 8 * (int)h) = ExecutableMemory.Add(a.Code);
        }
        foreach (Helpers h in new[] { Helpers.Add, Helpers.Sub, Helpers.Mul, Helpers.And, Helpers.Or, Helpers.Less, Helpers.LessEqual, Helpers.Greater, Helpers.GreaterEqual }) NumberStub(h);
        foreach (FunctionInfo f in FunctionInfo.All) Register(f);
    }

    /// <summary>Arithmetic on two numbers, at least one of them boxed: arguments in r10 and r11, result in r10. Anything else goes on to the C# stub.</summary>
    static void NumberStub(Helpers h)
    {
        ref nint entry = ref *(nint*)((byte*)Heap.R + kStubTable + 8 * (int)h);
        var a = new Assembler();
        Label other = a.NewLabel(), box = a.NewLabel(), smi = a.NewLabel(), done = a.NewLabel();
        a.Pushq(Reg.rax); a.Pushq(Reg.r10); a.Pushq(Reg.r11);
        void Load(Reg v, XMMRegister to)
        {
            Label isSmi = a.NewLabel(), next = a.NewLabel();
            a.Testl(v, 1); a.J(Condition.equal, isSmi);
            a.Cmpl(new Operand(Reg.r14, -1, v), (int)Map.HeapNumber); a.J(Condition.not_equal, other);
            a.Movsd(to, new Operand(Reg.r14, Num.kValue - 1, v)); a.Jmp(next);
            a.Bind(isSmi); a.Sarl(v, 1); a.Cvtlsi2sd(to, v);
            a.Bind(next);
        }
        Load(Reg.r10, XMMRegister.xmm0); Load(Reg.r11, XMMRegister.xmm1);
        if (h is Helpers.Less or Helpers.LessEqual or Helpers.Greater or Helpers.GreaterEqual)
        {
            // (with these operand orders an unordered comparison is false)
            if (h is Helpers.Less or Helpers.LessEqual) a.Ucomisd(XMMRegister.xmm1, XMMRegister.xmm0); else a.Ucomisd(XMMRegister.xmm0, XMMRegister.xmm1);
            a.Movl(Reg.r10, (int)Odd.True); a.J(h is Helpers.Less or Helpers.Greater ? Condition.above : Condition.above_equal, done);
            a.Movl(Reg.r10, (int)Odd.False); a.Jmp(done);
        }
        else if (h is Helpers.And or Helpers.Or)
        {
            a.Cvttsd2siq(Reg.r10, XMMRegister.xmm0); a.Cvttsd2siq(Reg.r11, XMMRegister.xmm1);
            a.Cmpq(Reg.r10, 1); a.J(Condition.overflow, other); a.Cmpq(Reg.r11, 1); a.J(Condition.overflow, other);
            if (h == Helpers.And) a.Andl(Reg.r10, Reg.r11); else a.Orl(Reg.r10, Reg.r11);
            a.Cvtlsi2sd(XMMRegister.xmm0, Reg.r10);
            a.Addl(Reg.r10, Reg.r10); a.J(Condition.overflow, box); a.Jmp(done);
        }
        else
        {
            if (h == Helpers.Add) a.Addsd(XMMRegister.xmm0, XMMRegister.xmm1); else if (h == Helpers.Sub) a.Subsd(XMMRegister.xmm0, XMMRegister.xmm1); else a.Mulsd(XMMRegister.xmm0, XMMRegister.xmm1);
            a.Cvttsd2si(Reg.r10, XMMRegister.xmm0); a.Cvtlsi2sd(XMMRegister.xmm1, Reg.r10);
            a.Ucomisd(XMMRegister.xmm0, XMMRegister.xmm1); a.J(Condition.not_equal, box); a.J(Condition.parity_even, box);
            a.Testl(Reg.r10, Reg.r10); a.J(Condition.not_equal, smi);
            a.Movq(Reg.r11, XMMRegister.xmm0); a.Testq(Reg.r11, Reg.r11); a.J(Condition.not_equal, box);   // -0
            a.Bind(smi);
            a.Addl(Reg.r10, Reg.r10); a.J(Condition.no_overflow, done);
        }
        a.Bind(box);
        a.Movl(Reg.r10, new Operand(Reg.r13, Roots.kTop)); a.Leal(Reg.rax, new Operand(Reg.r10, Num.kSize));
        a.Cmpl(Reg.rax, new Operand(Reg.r13, Roots.kLimit)); a.J(Condition.above, other);
        a.Movl(new Operand(Reg.r13, Roots.kTop), Reg.rax);
        a.Movl(new Operand(Reg.r14, 0, Reg.r10), (int)Map.HeapNumber); a.Movsd(new Operand(Reg.r14, Num.kValue, Reg.r10), XMMRegister.xmm0);
        a.Addl(Reg.r10, 1);
        a.Bind(done);
        a.Addq(Reg.rsp, 16); a.Popq(Reg.rax); a.Ret();
        a.Bind(other);
        a.Popq(Reg.r11); a.Popq(Reg.r10);
        a.Movq(Reg.rax, entry); a.Movq(XMMRegister.xmm0, Reg.rax); a.Popq(Reg.rax);
        // (rax is live in the caller: the C# stub's address goes through the stack)
        a.Subq(Reg.rsp, 8); a.Movsd(new Operand(Reg.rsp), XMMRegister.xmm0); a.Ret();
        entry = ExecutableMemory.Add(a.Code);
    }

    static ref nint Dispatch(FunctionInfo f) => ref *(nint*)((byte*)Heap.R + Roots.kDispatchTable + 8 * f.Id);
    public static void Register(FunctionInfo f) { Dispatch(f) = s_trampoline; *(int*)((byte*)Heap.R + Roots.kFormalCounts + 4 * f.Id) = f.Params; }

    public static void KeepAlive(uint v)
    {
        if (Num.IsSmi(v) || !s_kept.Add(v)) return;
        uint* cell = (uint*)NativeMemory.Alloc(4);
        *cell = v;
        Heap.ExactRoots.Add((nint)cell);
    }
    static readonly HashSet<uint> s_kept = [];

    // ---- Tiering -------------------------------------------------------------------------------------------------

    public static bool ShouldRun(FunctionInfo f, uint function)
    {
        if (f.Compiled is not null) return true;
        if (f.Budget < 200 || f.DontOptimize || f.NewTarget >= 0) return false;
        f.Budget = 0;
        Heap.Collect(promotePinned: true);                                     // everything the code names is in the old space then, and stays where it is
        try
        {
            var graph = new GraphBuilder(f, Runtime.Function(function).Closures == 1 ? Heap.At(f.ClosureCell, 4) : function);
            var allocator = new RegisterAllocator(graph);
            allocator.Run();
            f.Compiled = new CompiledCode { Address = new CodeGenerator(f, graph, allocator).Generate() };
            Dispatch(f) = f.Compiled.Address;
            Compiles++;
            if (Trace) File.AppendAllText("nh.map", $"{f.Compiled.Address:x} {CodeGenerator.LastSize:x} js:{f.Id}:{f.Name}\n");
            if (Trace) Console.WriteLine($"[compiled {f.Name}: {graph.Blocks.Sum(static b => b.Nodes.Count)} nodes, {allocator.Slots} slots]");
            return true;
        }
        catch (TryLater) { return false; }
        catch (NotCompilable e)
        {
            if (Trace) Console.WriteLine($"[not compiled {f.Name}: {e.Message}]");
            f.DontOptimize = true;
            return false;
        }
    }

    public static void Invalidate(List<CompiledCode> list, string why) => InvalidateAll(why);
    public static void InvalidateAll(string why)
    {
        bool any = false;
        foreach (FunctionInfo f in FunctionInfo.All) if (f.Compiled is not null) { any = true; f.Compiled = null; Dispatch(f) = s_trampoline; }
        if (any && Trace) Console.WriteLine($"[all code invalid: {why}]");
        if (any && s_depth > 0) throw new NotSupportedException("lazy deoptimization: " + why);
    }

    // ---- Transitions ---------------------------------------------------------------------------------------------

    public static uint Enter(FunctionInfo f, uint function, uint* args, int argc)
    {
        int n = f.Params;
        ulong* copy = stackalloc ulong[n];
        for (int i = 0; i < n; i++) copy[i] = i < argc ? args[i] : Odd.Undefined;
        s_depth++;
        uint r = s_entry(f.Compiled!.Address, function, copy, n);
        s_depth--;
        if (r != uint.MaxValue) return r;
        Exception e = s_pending!;
        s_pending = null;
        throw e is JsError ? new JsError(e.Message) : e;
    }

    static uint Fail(Exception e) { s_pending = e; return uint.MaxValue; }

    [UnmanagedCallersOnly]
    static uint Interpret(uint function, ulong* args)
    {
        try { return CallFromCode(function, args, Runtime.Function(function).Params); }
        catch (Exception e) { return Fail(e); }
    }

    [UnmanagedCallersOnly]
    static uint CallGeneric(uint function, ulong* args, int argc)
    {
        try { return CallFromCode(function, args, argc); }
        catch (Exception e) { return Fail(e); }
    }

    static uint CallFromCode(uint function, ulong* args, int argc)
    {
#if COUNT
        FunctionInfo called = Runtime.Function(function);
        CollectionsMarshal.GetValueRefOrAddDefault(Entries, called.Id + " " + called.Name + " " + called.Builtin + (called.DontOptimize ? " not compiled" : ""), out _)++;
#endif
        uint* on = Heap.JsStackTop;
        Heap.JsStackTop += argc;
        for (int i = 0; i < argc; i++) on[i] = (uint)args[i];
        uint r = Runtime.Call(function, on, argc);
        Heap.JsStackTop = on;
        return r;
    }

    /// <summary>KeyedLoadIC_Megamorphic for a string key: TryInternalizeString and the stub cache.</summary>
    [UnmanagedCallersOnly]
    static uint GetKeyed(uint o, uint key)
    {
        if (!Num.IsSmi(key) && !Num.IsSmi(o) && Map.Type(key) is >= InstanceType.OneByteString and <= InstanceType.TwoByteInternalized)
        {
            uint name = Str.Internalize(key, add: false);
            if (name == 0) return Odd.Undefined;
            if (StubCache.TryGet(Heap.At(o, 0), name, out int offset)) return offset == 0 ? Odd.Undefined : Heap.At(offset > 0 ? o : Heap.At(o, JSObj.kProperties), Math.Abs(offset));
        }
        try { return Runtime.GetKeyed(o, key); }
        catch (Exception e) { return Fail(e); }
    }

    [UnmanagedCallersOnly]
    static uint Slice(uint s, uint from, uint to)
    {
        if (((from | to) & 1) == 0 && from <= to && to <= Heap.At(s, Str.kLength)) return Str.Slice(s, (int)(from >> 1), (int)(to >> 1));
        try { return Runtime.Slice(s, from, to); }
        catch (Exception e) { return Fail(e); }
    }

    [UnmanagedCallersOnly]
    static uint Helper(uint a, uint b, uint c, int id)
    {
        try
        {
#if COUNT
            Counts[id]++;
#endif
            switch ((Helpers)id)
            {
                case Helpers.NewContext: return Runtime.NewContext(Num.ToInt(a), b);
                case Helpers.NewClosure: return JSObj.NewFunction(FunctionInfo.All[Num.ToInt(a)], b, Map.Function);
                case Helpers.ObjectLiteral: { FunctionInfo f = FunctionInfo.All[Num.ToInt(a)]; return Runtime.ObjectLiteral(f, Num.ToInt(b), f.Code[Num.ToInt(b)].A); }
                case Helpers.ArrayLiteral: { FunctionInfo f = FunctionInfo.All[Num.ToInt(a)]; return Runtime.ArrayLiteral(f, f.Code[Num.ToInt(b)].A); }
                case Helpers.GetKeyed: return Runtime.GetKeyed(a, b);
                case Helpers.SetKeyed: Runtime.SetKeyed(a, b, c); return 0;
                case Helpers.GetNamed: return Runtime.GetNamed(a, b);
                case Helpers.SetNamed: Runtime.SetNamed(a, b, c); return 0;
                case Helpers.Add: return Runtime.Add(a, b);
                case Helpers.Sub: return Num.From(Runtime.ToNumber(a) - Runtime.ToNumber(b));
                case Helpers.Mul: return Num.From(Runtime.ToNumber(a) * Runtime.ToNumber(b));
                case Helpers.And: return Num.From(Runtime.ToInt32(a) & Runtime.ToInt32(b));
                case Helpers.Or: return Num.From(Runtime.ToInt32(a) | Runtime.ToInt32(b));
                case Helpers.Shl: return Num.From(Runtime.ToInt32(a) << Runtime.ToInt32(b));
                case Helpers.Sar: return Num.From(Runtime.ToInt32(a) >> Runtime.ToInt32(b));
                case Helpers.StrictEquals: return Odd.Bool(Runtime.StrictEquals(a, b));
                case Helpers.LooseEquals: return Odd.Bool(Runtime.LooseEquals(a, b));
                case Helpers.Less: return Odd.Bool(Runtime.ToNumber(a) < Runtime.ToNumber(b));
                case Helpers.LessEqual: return Odd.Bool(Runtime.ToNumber(a) <= Runtime.ToNumber(b));
                case Helpers.Greater: return Odd.Bool(Runtime.ToNumber(a) > Runtime.ToNumber(b));
                case Helpers.GreaterEqual: return Odd.Bool(Runtime.ToNumber(a) >= Runtime.ToNumber(b));
                case Helpers.ToBoolean: return Odd.Bool(Runtime.ToBoolean(a));
                case Helpers.Slice: return Runtime.Slice(a, b, c);
                case Helpers.TypeOf: return Odd.Bool(Runtime.TypeOfIs(a, (V8Sharp.Interpreter.TestTypeOfFlags.LiteralFlag)Num.ToInt(b)));
                case Helpers.AllocSlow: return Heap.AllocSlow((int)a);
                case Helpers.Record: Heap.Record(a, (int)b); return 0;
                case Helpers.Push: return Runtime.Push(a, b);
                default: throw new JsError(id == kStackOverflow ? "RangeError: Maximum call stack size exceeded" : "helper " + id);
            }
        }
        catch (Exception e) { return Fail(e); }
    }

    // ---- Deoptimizer ---------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    static uint Deoptimize(ulong* registers, int id, ulong* rbp)
    {
        try
        {
            DeoptExit exit = Exits[id];
            Deopts++;
            FunctionInfo owner = exit.Owner;
            if (Trace) Console.WriteLine($"[deopt {owner.Name} at {exit.State.Function.Name}:{exit.State.Pc} {exit.State.Function.Code[exit.State.Pc].Op} ({exit.Reason})]");
            if (owner.Compiled is not null) { owner.Compiled = null; Dispatch(owner) = s_trampoline; }
            owner.Budget = 0;
            if (++owner.Deopts > 20) owner.DontOptimize = true;
            uint Value(Loc l) => l.Reg >= 0 ? (uint)registers[l.Reg] : l.Reg == Loc.kConst ? l.Value :
                l.Slot <= RegisterAllocator.kArgs ? (uint)rbp[2 + (RegisterAllocator.kArgs - l.Slot)] : (uint)rbp[-(l.Slot + 1)];
            // All frames go to the interpreter's stack first, where the collector updates them.
            uint* bottom = Heap.JsStackTop;
            var frames = new List<(FrameState State, nint Registers)>();
            int at = 0;
            for (FrameState? s = exit.State; s is not null; s = s.Parent)
            {
                uint* r = Heap.JsStackTop;
                Heap.JsStackTop += s.Values.Length + 1;
                for (int i = 0; i <= s.Values.Length; i++) r[i] = Value(exit.Locations[at++]);
                frames.Add((s, (nint)r));
            }
            uint result = 0;
            for (int i = 0; i < frames.Count; i++)
            {
                var (s, p) = frames[i];
                uint* r = (uint*)p;
                if (i > 0) r[s.Function.Acc] = result;
                result = Interpreter.Resume(s.Function, r, s.Pc);
                if (s.Receiver is not null && (Num.IsSmi(result) || Map.Type(result) < InstanceType.JSObject)) result = r[s.Values.Length];
            }
            Heap.JsStackTop = bottom;
            return result;
        }
        catch (Exception e) { return Fail(e); }
    }
}
