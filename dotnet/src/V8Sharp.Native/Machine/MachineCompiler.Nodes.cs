// The code of each node: V8's src/maglev/x64/maglev-ir-x64.cc and the GenerateCode functions of maglev-ir.cc.
using System.Reflection;
using V8Sharp.Interpreter;
using V8Sharp.Maglev;
using V8Sharp.Objects;
using Label = V8Sharp.Codegen.X64.Label;
using Operand = V8Sharp.Codegen.X64.Operand;
using ScaleFactor = V8Sharp.Codegen.X64.ScaleFactor;
using Rep = V8Sharp.Maglev.ValueRepresentation;

namespace V8Sharp.Machine;

sealed unsafe partial class MachineCompiler
{
    const int kArrayLength = 4, kArrayData = 8, kNumber = 8, kInstanceType = 2;

    // ---- Entry and return --------------------------------------------------------------------------------------

    void Prologue()
    {
        _.Store64(Masm.FramePointer, MachineFrame.kFunction, Masm.CallFunction);
        _.Store64(Masm.FramePointer, MachineFrame.kArgc, Masm.CallArgc);
        _.StoreImmediate64(Masm.FramePointer, MachineFrame.kSite, 0);
        _.Load(Masm.Scratch, Masm.Roots, MachineIsolate.kContext);
        _.Store64(Masm.FramePointer, MachineFrame.kSavedContext, Masm.Scratch);
        if (info.IsOsr) _.Load(Masm.Scratch, Masm.FramePointer, Loc.OffsetOf(Loc.kArguments - (_formal + 1 + info.Toplevel.Bytecode.RegisterCount)));
        else _.LoadHeap(Masm.Scratch, Masm.CallFunction, Layout.JSFunction_Context);
        _.Store(Masm.Roots, MachineIsolate.kContext, Masm.Scratch);
        Label overflow = _.NewLabel();
        _machine.HasWindow = _window > 0;
        if (_window > 0)
        {
            // (registers that builtins read and write, on the isolate's register stack)
            _.Load(Masm.Scratch, Masm.Roots, MachineIsolate.kRegisterTop);
            _.Store64(Masm.FramePointer, WindowSlot, Masm.Scratch);
            _.AddImmediate64(Masm.Scratch, _window);
            _.CompareMemory64(Masm.Scratch, Masm.Roots, MachineIsolate.kRegisterLimit);
            _.Jump(Cond.Above, overflow);
            _.Store(Masm.Roots, MachineIsolate.kRegisterTop, Masm.Scratch);
        }
        _.CompareMemory64(Masm.StackPointer, Masm.Roots, MachineIsolate.kStackLimit);
        _.Jump(Cond.Below, overflow);
        Done(s_nop);
        _deferred.Add(() =>
        {
            _.Bind(overflow);
            _.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer);
            _.Move(Masm.Arguments[0], Masm.Roots);
            _.Call(Machine.StackOverflowStub.Address);
            _.Jump(_epilogue);
        });
    }
    static readonly Node s_nop = new(Opcode.EnterInlinedFrame);
    /// <summary>The frame's window: its index on the register stack is below all spill slots.</summary>
    static int WindowSlot => MachineFrame.kWindow;

    void Epilogue()
    {
        _.Bind(_epilogue);
        if (_window > 0)
        {
            // The slots above the register stack's top are undefined.
            _.Load(Masm.Scratch, Masm.FramePointer, WindowSlot);
            _.Store(Masm.Roots, MachineIsolate.kRegisterTop, Masm.Scratch);
            _.Immediate64(Masm.Scratch2, RegisterAddress(0));
            _.ScaledAddress4(Masm.Scratch2, Masm.Scratch2, Masm.Scratch);
            int i = 0;
            for (; i + 1 < _window; i += 2) _.StoreImmediate64(Masm.Scratch2, 4 * i, 0);
            if (i < _window) _.StoreImmediate(Masm.Scratch2, 4 * i, 0);
        }
        _.Load(Masm.Scratch, Masm.FramePointer, MachineFrame.kSavedContext);
        _.Store(Masm.Roots, MachineIsolate.kContext, Masm.Scratch);
        _.Leave();
    }

    long RegisterAddress(int index) => (long)Ref.s_base + _isolate.RegisterStack.Ptr + kArrayData + 4L * index;

    /// <summary>d = the address of an interpreter register in the window.</summary>
    void WindowAddress(int d, Node n, int register)
    {
        _.Load(Masm.Scratch, Masm.FramePointer, WindowSlot);
        _.Immediate64(Masm.Scratch2, RegisterAddress(WindowIndex(n, register)));
        _.ScaledAddress4(d, Masm.Scratch2, Masm.Scratch);
    }

    // ---- Calls of helpers --------------------------------------------------------------------------------------

    enum ArgKind { Value, Register, Int, Word, RegisterIndex, RegisterRef, Address }
    /// <summary>An argument: a node's value in a representation, a register's, a number ...</summary>
    readonly record struct Arg(ArgKind Kind, long X = 0, ValueNode? Node = null, Rep Rep = Rep.kTagged, Node? At = null)
    {
        public static implicit operator Arg(int i) => new(ArgKind.Int, i);
        public static Arg T(ValueNode n) => new(ArgKind.Value, 0, n, Rep.kTagged);
        public static Arg I(ValueNode n) => new(ArgKind.Value, 0, n, Rep.kInt32);
        public static Arg F(ValueNode n) => new(ArgKind.Value, 0, n, Rep.kFloat64);
        public static Arg R(int register) => new(ArgKind.Register, register);
    }
    Arg Word(JSValue v) => (int)Constant(v);
    Arg Word(HeapObject o) => Constant(o);

    static readonly Dictionary<string, HelperStub> s_helpers = [];
    static HelperStub Helper(string name) { lock (s_helpers) return s_helpers.TryGetValue(name, out HelperStub s) ? s : s_helpers[name] = Machine.WithFront(name, Helpers.Maglev(name)); }

    /// <summary>The registers C# functions change (the rest are saved by them).</summary>
    static bool IsVolatile(int r) => r is not (3 or 12 or 15);

    /// <summary>Calls a helper in place of a node: values live in registers that it changes go to their slots.</summary>
    void Call(Node n, string name, params ReadOnlySpan<Arg> args) => Call(n, Helper(name), args);

    void Call(Node n, HelperStub stub, ReadOnlySpan<Arg> args)
    {
        var moves = new List<(Loc, Loc, bool)>();
        var late = new List<(Loc To, Arg Arg)>();
        ReadOnlySpan<char> kinds = stub.Signature.AsSpan(1);
        int general = 1, floating = 0, stack = 0, eighth = -1, k = 0;
        bool engine = false;
        foreach (char c in kinds)
        {
            if (c == 'I') { engine = true; continue; }
            Arg a = args[k++];
            bool isFloat = c == 'd';
            Loc to;
            int register = Masm.Windows ? general + floating < 4 ? general + floating : -1 : isFloat ? floating < Masm.FloatArguments.Length ? floating : -1 : general < Masm.Arguments.Length ? general : -1;
            if (isFloat) floating++; else general++;
            if (register >= 0) to = Loc.R(isFloat ? Masm.FloatArguments[register] : Masm.Arguments[register]);
            // (arm64 has an eighth register for arguments, which has no name here: the value waits above the others.)
            else if (Masm.Arm64 && !isFloat && eighth < 0) to = new Loc(Loc.Kinds.None, eighth = kEighthArgument);
            else
            {
                // (Apple's systems give each argument on the stack only its own size.)
                int size = OperatingSystem.IsMacOS() && Masm.Arm64 && c is 't' or 'i' or 'b' ? 4 : 8;
                stack = (stack + size - 1) & -size;
                to = new Loc(size == 4 ? Loc.Kinds.Half : Loc.Kinds.None, stack);
                stack += size;
            }
            Place(moves, late, to, a, isFloat);
        }
        if (k != args.Length) throw new InvalidOperationException($"{n.Opcode}: {args.Length} arguments for a helper of {stub.Signature}");
        if (eighth >= 0 && stack > eighth) throw Unsupported("too many arguments");
        _outgoing = Math.Max(_outgoing, Masm.ShadowSpace + (eighth >= 0 ? eighth + 8 : stack));
        // (Arguments on the stack first: they need no register.)
        for (int i = 0; i < late.Count; i++)
            if (late[i].To.Kind is Loc.Kinds.None or Loc.Kinds.Half) { LateArgument(late[i].To, late[i].Arg); late.RemoveAt(i--); }
        for (int i = 0; i < moves.Count; i++)
        {
            (Loc to, Loc from, bool isFloat) = moves[i];
            if (to.Kind is not (Loc.Kinds.None or Loc.Kinds.Half)) continue;
            int r = from.Kind == Loc.Kinds.Register ? from.Index : isFloat ? Masm.FloatScratch : Masm.Scratch;
            if (from.Kind == Loc.Kinds.Constant) { if (isFloat) _.FloatImmediate(r, _floatConstants[from.Index]); else _.Immediate(r, from.Index); }
            else if (from.Kind == Loc.Kinds.Slot) LoadLoc(r, from, isFloat);
            Outgoing(to, r);
            moves.RemoveAt(i--);
        }
        for (int r = 0; r < 32; r++) if (_regs[r] is { } v && IsVolatile(r) && v.LastUse > _pos) Need(v);
        Emit(moves);
        foreach ((Loc to, Arg a) in late) LateArgument(to, a);
        if (engine) { Site(n); _.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer); }
        _.Move(Masm.Arguments[0], Masm.Roots);
        if (eighth >= 0) _.LoadEighthArgument(eighth);
        _.Call(stub.Address);
        _temps = _locked = 0;
        for (int r = 0; r < 32; r++) if (IsVolatile(r)) Drop(r);
        if (engine) CheckThrow(n);
    }

    void Place(List<(Loc, Loc, bool)> moves, List<(Loc, Arg)> late, Loc to, Arg a, bool isFloat)
    {
        switch (a.Kind)
        {
            case ArgKind.Int: moves.Add((to, Loc.C((uint)a.X), false)); return;
            case ArgKind.Register: if (to != Loc.R((int)a.X)) moves.Add((to, Loc.R((int)a.X), isFloat)); return;
            case ArgKind.Value:
            {
                ValueNode n = a.Node!;
                Rep r = n.Representation;
                bool direct = n.IsConstant ? a.Rep == Rep.kTagged
                    : r == a.Rep || a.Rep == Rep.kInt32 && r == Rep.kUint32 || a.Rep == Rep.kFloat64 && r == Rep.kHoleyFloat64;
                if (n.IsConstant && a.Rep == Rep.kInt32 && n.TryGetInt32Constant(out int i)) { moves.Add((to, Loc.C((uint)i), false)); return; }
                if (n.IsConstant && a.Rep == Rep.kFloat64 && n.TryGetFloat64Constant(out double d)) { _floatConstants.Add(d); moves.Add((to, new Loc(Loc.Kinds.Constant, _floatConstants.Count - 1), true)); return; }
                Loc from = n.IsConstant && direct ? Loc.C(Constant(n.ConstantValue())) : direct ? LocOf(V(n)) : Loc.R(a.Rep == Rep.kTagged ? Tagged(n) : a.Rep == Rep.kInt32 ? Int(n) : Float(n));
                if (from.Kind == Loc.Kinds.Register) _locked |= 1u << from.Index;
                if (from != to) moves.Add((to, from, isFloat));
                return;
            }
            default: late.Add((to, a)); return;
        }
    }

    void LateArgument(Loc to, Arg a)
    {
        int r = to.Kind == Loc.Kinds.Register ? to.Index : Masm.Scratch;
        switch (a.Kind)
        {
            case ArgKind.Address: _.Immediate64(r, a.X); break;
            case ArgKind.RegisterRef: WindowAddress(r, a.At!, (int)a.X); break;
            default: _.Load(r, Masm.FramePointer, WindowSlot); _.AddImmediate64(r, WindowIndex(a.At!, (int)a.X)); break;
        }
        if (to.Kind != Loc.Kinds.Register) Outgoing(to, r);
    }

    const int kEighthArgument = 64;
    /// <summary>Stores an argument on the stack; the index is the offset.</summary>
    void Outgoing(Loc to, int r)
    {
        if (to.Kind == Loc.Kinds.Half) _.Store(Masm.StackPointer, to.Index, r); else _.Store64(Masm.StackPointer, Masm.ShadowSpace + to.Index, r);
    }

    /// <summary>After a call that may have thrown: to the catch block, or out of the function.</summary>
    void CheckThrow(Node n)
    {
        Label target = ThrowTarget(n);
        _.CompareMemory(Masm.Roots, MachineIsolate.kPending, 0);
        _.Jump(Cond.NotEqual, target);
    }

    /// <summary>Where a pending exception of the node goes: to code that enters its catch block, or out of the function.</summary>
    Label ThrowTarget(Node n)
    {
        if (CatchBlock(n) is not { } b) return _epilogue;
        Label handler = _.NewLabel();
        // The catch block finds its values in their slots.
        var moves = new List<(Loc, Loc, bool)>();
        var untagged = new List<(int, int, Rep)>();
        Loc exception = default;
        foreach (Phi p in b.Phis)
        {
            Val v = V(p);
            if (v.LastUse < 0) continue;
            if (p.Inputs.Length == 0) { exception = Loc.S(SlotOf(v)); continue; }
            ValueNode input = p.Inputs[n.ExceptionHandler!.ThrowIndex];
            if (!input.IsConstant) Need(V(input));
            if (input.IsConstant) moves.Add((Loc.S(SlotOf(v)), Loc.C(Constant(input.ConstantValue())), false));
            else
            {
                int slot = SlotOf(V(input));
                if (input.Representation != Rep.kTagged && p.Representation == Rep.kTagged)
                {
                    int tagged = _slots++;
                    untagged.Add((slot, tagged, input.Representation));
                    slot = tagged;
                }
                moves.Add((Loc.S(SlotOf(v)), Loc.S(slot), false));
            }
        }
        foreach (Val v in _info[b].LiveIn) Need(v);
        moves.RemoveAll(static m => m.Item1 == m.Item2);
        _deferred.Add(() =>
        {
            _.Bind(handler);
            _.CompareMemory(Masm.Roots, MachineIsolate.kPending, 1);
            _.Jump(Cond.NotEqual, _epilogue);
            foreach (var (slot, tagged, representation) in untagged)
            {
                _.Move(Masm.Arguments[0], Masm.Roots);
                _.Address(Masm.Arguments[1], Masm.FramePointer, Loc.OffsetOf(slot));
                _.Immediate(Masm.Arguments[2], (int)representation);
                _.Call(Machine.TagSlotAddress);
                _.Store64(Masm.FramePointer, Loc.OffsetOf(tagged), Masm.Result);
            }
            Emit(moves);
            _.Move(Masm.Arguments[0], Masm.Roots);
            _.Call(Machine.TakeExceptionStub.Address);
            if (exception.Kind == Loc.Kinds.Slot) _.Store(Masm.FramePointer, Loc.OffsetOf(exception.Index), Masm.Result);
            _.Jump(_info[b].Label);
        });
        return handler;
    }

    /// <summary>The result of a call becomes the value of its node.</summary>
    void Result(Node n)
    {
        if (n is not ValueNode v || V(v).LastUse < 0) return;
        Val x = V(v);
        int r = x.IsFloat ? Masm.FloatResult : Masm.Result;
        _regs[r] = x;
        x.Reg = r;
    }

    void Value(Node n, string name, params ReadOnlySpan<Arg> args) { Call(n, Helper(name), args); Result(n); }

    /// <summary>Calls a helper that says with its result whether the node's assumption holds.</summary>
    void Check(Node n, string name, bool expected, params ReadOnlySpan<Arg> args)
    {
        Call(n, Helper(name), args);
        _.CompareImmediate(Masm.Result, 0);
        _.Jump(expected ? Cond.Equal : Cond.NotEqual, Exit(n));
    }

    /// <summary>The registers in use, which a deferred call saves. Not the output: it gets the result.</summary>
    uint InUse(int output)
    {
        uint used = _temps;
        for (int r = 0; r < 32; r++) if (_regs[r] is not null && IsVolatile(r)) used |= 1u << r;
        return output >= 0 ? used & ~(1u << output) : used;
    }

    int SaveSlot(int r) { if (_saveSlots[r] < 0) _saveSlots[r] = _slots++; return Loc.OffsetOf(_saveSlots[r]); }

    /// <summary>
    /// A call out of line that leaves the registers as they are, except for its result. The arguments are
    /// registers and numbers.
    /// </summary>
    void SavedCall(uint save, HelperStub stub, int output, ReadOnlySpan<Arg> args, Node? site = null)
    {
        for (int r = 0; r < 32; r++) if ((save >> r & 1) != 0) _.Store64(Masm.FramePointer, SaveSlot(r), r);
        var moves = new List<(Loc, Loc, bool)>();
        int general = 1, floating = 0, k = 0;
        foreach (char c in stub.Signature.AsSpan(1))
        {
            if (c == 'I') continue;
            Arg a = args[k++];
            int index = Masm.Windows ? general + floating : c == 'd' ? floating : general;
            if (c == 'd') floating++; else general++;
            Place(moves, null!, Loc.R(c == 'd' ? Masm.FloatArguments[index] : Masm.Arguments[index]), a, c == 'd');
        }
        Emit(moves);
        if (site is not null) { Site(site); _.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer); }
        _.Move(Masm.Arguments[0], Masm.Roots);
        // (Windows: the callee may write to the 32 bytes above its return address, where arguments of a call
        // may already be: converting a number for a later argument ends up here.)
        if (Masm.Windows) _.MoveStack(-Masm.ShadowSpace);
        _.Call(stub.Address);
        if (Masm.Windows) _.MoveStack(Masm.ShadowSpace);
        bool floatResult = stub.Signature[0] == 'd';
        int scratch = floatResult ? Masm.FloatScratch : Masm.Scratch;
        if (output >= 0) _.Move(scratch, floatResult ? Masm.FloatResult : Masm.Result);
        for (int r = 0; r < 32; r++) if ((save >> r & 1) != 0) _.Load64(r, Masm.FramePointer, SaveSlot(r));
        if (output >= 0) _.Move(output, scratch);
    }

    void Defer(Label entry, Action body) => _deferred.Add(() => { _.Bind(entry); body(); });

    // ---- Numbers -----------------------------------------------------------------------------------------------

    void TagInt(int d, int r)
    {
        Label slow = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        _.Op(Alu.Add, Masm.Scratch, r, r);
        _.Jump(Cond.Overflow, slow);
        _.Op(Alu.Or, d, Masm.Scratch, 1, true);
        _.Bind(done);
        Defer(slow, () => { SavedCall(save, Machine.NewNumberFromIntStub, d, [Arg.R(r)]); _.Jump(done); });
    }

    void TagUint(int d, int r)
    {
        Label slow = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        _.Test(r, unchecked((int)0xC0000000));
        _.Jump(Cond.NotZero, slow);
        _.Op(Alu.Add, Masm.Scratch, r, r);
        _.Op(Alu.Or, d, Masm.Scratch, 1, true);
        _.Bind(done);
        Defer(slow, () => { _.UintToFloat(Masm.FloatScratch, r); SavedCall(save, Machine.NewNumberStub, d, [Arg.R(Masm.FloatScratch)]); _.Jump(done); });
    }

    void TagFloat(int d, int f, bool holey)
    {
        Label slow = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        _.FloatToIntExact(d, f, slow);
        _.Op(Alu.Add, d, d, d);
        _.Jump(Cond.Overflow, slow);
        _.Op(Alu.Or, d, d, 1, true);
        _.Bind(done);
        HelperStub stub = holey ? Helper(nameof(MaglevBuiltins.HoleyFloat64ToTagged)) : Machine.NewNumberStub;
        Label call = _.NewLabel();
        Defer(slow, () =>
        {
            if (holey) { _.FloatCompare(f, f); _.JumpUnordered(call); }
            _.Allocate(d, 16, call);
            _.StoreHeapImmediate(d, 0, NativeValue.NumberHeader);
            _.StoreHeapFloat(d, 8, f);
            _.Jump(done);
        });
        Defer(call, () => { SavedCall(save, stub, d, [Arg.R(f)]); _.Jump(done); });
    }

    /// <summary>A new object that is a copy of one without properties of its own yet.</summary>
    bool AllocateCopy(Node n, HeapObject template)
    {
        uint p = template.Ptr;
        int type = (ushort)Ref.At<uint>(p, 0), size = Dispatch.Sizes[type] + 7 & ~7;
        if (size > 512) return false;
        // (A negative offset is a value's.)
        foreach (short at in Dispatch.Pointers[type]) if (Ref.At<uint>(p, Math.Abs(at)) is var v && (v & 1) == 0 && v != 0) _constants.Add(v);
        foreach (short at in Dispatch.Traced[type]) if (Ref.At<int>(p, at) != 0) return false;
        int d = Define((ValueNode)n);
        uint save = InUse(d);
        Label slow = _.NewLabel(), allocated = _.NewLabel();
        _.Allocate(d, size, slow);
        _.Bind(allocated);
        for (int i = 0; i < size; i += 4) if (Ref.At<int>(p, i) is not 0 and int word) _.StoreHeapImmediate(d, i, word);
        Defer(slow, () => { SavedCall(save, Machine.AllocateRawStub, d, [size]); _.Jump(allocated); });
        return true;
    }

    /// <summary>An array literal: the array, its elements and their storage in one piece of memory (V8 folds the allocations too).</summary>
    bool TryArrayLiteral(Node n, CallBuiltinInfo c)
    {
        if (c.Method.Name != nameof(MaglevBuiltins.CloneArrayLiteral)) return false;
        var boilerplate = System.Runtime.CompilerServices.Unsafe.BitCast<uint, JSArray>(Address(c.Args[1].Object));
        JSValue literal = MaglevBuiltins.CloneArrayLiteral(System.Runtime.CompilerServices.Unsafe.BitCast<uint, Map>(Address(c.Args[0].Object)), boilerplate,
            System.Runtime.CompilerServices.Unsafe.BitCast<uint, AllocationSite>(Address(c.Args[2].Object)));
        uint array = literal._v, elements = Ref.At<uint>(array, Layout.JSObject_Elements);
        int type = (ushort)Ref.At<uint>(array, 0);
        if (type != Layout.JSArray__Type) return false;
        var parts = new List<(uint At, int Size, int To)> { (array, Dispatch.Sizes[type] + 7 & ~7, 0) };
        int total = parts[0].Size;
        if (elements != boilerplate.Elements.Ptr)
        {
            int kind = (ushort)Ref.At<uint>(elements, 0);
            uint data = Ref.At<uint>(elements, Layout.FixedArray__data);                 // (FixedDoubleArray's is there too)
            int length = Ref.At<int>(data, 4);
            if (kind != Layout.FixedArray__Type && kind != Layout.FixedDoubleArray__Type || length > 16) return false;
            parts.Add((elements, Dispatch.Sizes[kind] + 7 & ~7, total));
            total += parts[1].Size;
            parts.Add((data, 8 + length * (kind == Layout.FixedArray__Type ? 4 : 8) + 7 & ~7, total));
            total += parts[2].Size;
            if (kind == Layout.FixedArray__Type) for (int i = 0; i < length; i++) if (Ref.At<uint>(data, 8 + 4 * i) is var v && (v & 1) == 0 && v != 0) _constants.Add(v);
        }
        foreach (short at in Dispatch.Pointers[type]) if (Ref.At<uint>(array, Math.Abs(at)) is var v && (v & 1) == 0 && v != 0 && !parts.Exists(x => x.At == v)) _constants.Add(v);
        int d = Define((ValueNode)n);
        uint save = InUse(d);
        Label slow = _.NewLabel(), allocated = _.NewLabel();
        _.Allocate(d, total, slow);
        _.Bind(allocated);
        foreach (var (from, size, to) in parts)
            for (int i = 0; i < size; i += 4)
            {
                int word = Ref.At<int>(from, i);
                if (word == 0) continue;
                // (Only these two words refer to another part.)
                int part = from == array && i == Layout.JSObject_Elements ? 1 : from == elements && i == Layout.FixedArray__data ? 2 : 0;
                if (part == 0 || part >= parts.Count) { _.StoreHeapImmediate(d, to + i, word); continue; }
                _.Address(Masm.Scratch, d, parts[part].To);
                _.StoreHeap(d, to + i, Masm.Scratch);
            }
        Defer(slow, () => { SavedCall(save, Machine.AllocateRawStub, d, [total]); _.Jump(allocated); });
        return true;
    }

    /// <summary>A call that knows nothing of its target (CallWithValues of MaglevCalls): through the stub.</summary>
    bool TryCallAny(Node n, CallBuiltinInfo c)
    {
        if (c.Method.DeclaringType != typeof(MaglevCalls)) return false;
        if (c.Method.Name.StartsWith("CallFunctionCall"))
        {
            // (The isolate, the function call, the callee, the receiver and the arguments, all of them inputs.)
            int count = c.Args.Length - 4;
            if (!n.Inputs[0].IsConstant) return false;
            _outgoing = Math.Max(_outgoing, 8 * (count + 1));
            for (int i = 0; i <= count; i++) { Outgoing(i, n.Inputs[2 + i]); _temps = _locked = 0; }
            CallStub(n, Machine.CallFunctionStub, n.Inputs[1], count, call: (int)Constant(n.Inputs[0].ConstantValue()));
            return true;
        }
        if (!c.Method.Name.StartsWith("CallWithValues")) return false;
        int argc = c.Args.Length - 4;
        for (int i = 1; i < 3 + argc; i++) if (c.Args[i].Kind != BuiltinArgKind.Input) return false;
        if (c.Args[0].Kind != BuiltinArgKind.Isolate || c.Args[3 + argc].Kind != BuiltinArgKind.Int) return false;
        _outgoing = Math.Max(_outgoing, 8 * (argc + 1));
        for (int i = 0; i <= argc; i++) { Outgoing(i, n.Inputs[c.Args[2 + i].Index]); _temps = _locked = 0; }
        CallStub(n, Machine.CallAnyStub, n.Inputs[c.Args[1].Index], argc);
        return true;
    }

    /// <summary>A call of a stub with the callee, and the receiver if argc is negative, in registers.</summary>
    void CallStub(Node n, nint stub, ValueNode callee, int argc, ValueNode? receiver = null, int call = 0)
    {
        var moves = new List<(Loc, Loc, bool)>();
        Place(moves, null!, Loc.R(Masm.CallFunction), Arg.T(callee), false);
        Place(moves, null!, Loc.R(Masm.CallArgc), receiver is null ? argc : Arg.T(receiver), false);
        for (int r = 0; r < 32; r++) if (_regs[r] is { } v && v.LastUse > _pos) Need(v);
        Emit(moves);
        if (call != 0) _.Immediate(Machine.Reg64.Rdx, call);
        Site(n);
        _.Call(stub);
        _temps = _locked = 0;
        for (int r = 0; r < 32; r++) Drop(r);
        CheckThrow(n);
        Result(n);
    }

    /// <summary>An object as an allocation makes it, or null if a map's objects are not all the same yet.</summary>
    JSObject Template(Map map, HeapArray<JSValue> fields)
    {
        if (map.IsInobjectSlackTrackingInProgress() || map.IsDictionaryMap) return default;
        return fields.Ptr != 0 ? new JSObject { Ptr = MaglevBuiltins.AllocateObjectLiteral(map, fields)._v } : new JSObject { Ptr = MaglevBuiltins.FastNewObject(_isolate, map)._v };
    }

    /// <summary>Goes to fail unless the object is a heap number. (The register holds no Smi.)</summary>
    void CheckHeapNumber(int r, Label fail)
    {
        _.CompareImmediate(r, 0);
        _.Jump(Cond.Equal, fail);
        _.LoadHeap16(Masm.Scratch, r, 0);
        _.CompareImmediate(Masm.Scratch, Layout.NumberTag__Type);
        _.Jump(Cond.NotEqual, fail);
    }

    /// <summary>d = the int32 that a tagged number is; anything else goes to fail (if it is a label).</summary>
    void UntagInt(int d, int r, Label fail)
    {
        Label heap = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        _.Test(r, 1);
        _.Jump(Cond.Zero, heap);
        _.Shift(Shift.Right, d, r, 1);
        _.Bind(done);
        Defer(heap, () =>
        {
            if (fail.IsValid) CheckHeapNumber(r, fail);
            _.LoadHeapFloat(Masm.FloatScratch, r, kNumber);
            if (fail.IsValid) _.FloatToIntExact(Masm.Scratch, Masm.FloatScratch, fail); else _.FloatToInt(Masm.Scratch, Masm.FloatScratch);
            _.Move(d, Masm.Scratch);
            _.Jump(done);
        });
    }

    /// <summary>f = the double of a tagged number; anything else goes to fail (if it is a label).</summary>
    void TaggedToFloat(int f, int r, Label fail)
    {
        Label heap = _.NewLabel(), done = _.NewLabel();
        _.Test(r, 1);
        _.Jump(Cond.Zero, heap);
        _.Shift(Shift.Right, Masm.Scratch, r, 1);
        _.IntToFloat(f, Masm.Scratch);
        _.Jump(done);
        _.Bind(heap);
        if (fail.IsValid) CheckHeapNumber(r, fail);
        _.LoadHeapFloat(f, r, kNumber);
        _.Bind(done);
    }

    /// <summary>d = the double modulo 2^32.</summary>
    void Truncate(int d, int f)
    {
        Label slow = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        _.FloatToInt(d, f);
        _.CompareImmediate(d, int.MinValue);
        _.Jump(Cond.Equal, slow);
        _.Bind(done);
        HelperStub stub = Helper(nameof(MaglevBuiltins.TruncateFloat64ToInt32));
        Defer(slow, () => { SavedCall(save, stub, d, [Arg.R(f)]); _.Jump(done); });
    }

    void SetBoolean(int d, Cond c)
    {
        _.ImmediateKeepFlags(d, (int)JSValue.False._v);
        _.ImmediateKeepFlags(Masm.Scratch, (int)JSValue.True._v);
        _.Select(c, d, Masm.Scratch);
    }

    static Cond IntCondition(CompareOperation op) => op switch
    {
        CompareOperation.kEqual or CompareOperation.kStrictEqual => Cond.Equal,
        CompareOperation.kLessThan => Cond.Less, CompareOperation.kGreaterThan => Cond.Greater,
        CompareOperation.kLessThanOrEqual => Cond.LessEqual, _ => Cond.GreaterEqual,
    };

    /// <summary>Compares two doubles; the condition is false for a NaN, except equality, which needs a test for unordered.</summary>
    Cond FloatCompare(CompareOperation op, int a, int b)
    {
        switch (op)
        {
            case CompareOperation.kEqual or CompareOperation.kStrictEqual: _.FloatCompare(a, b); return Cond.Equal;
            case CompareOperation.kLessThan: _.FloatCompare(b, a); return Cond.Above;
            case CompareOperation.kLessThanOrEqual: _.FloatCompare(b, a); return Cond.AboveEqual;
            case CompareOperation.kGreaterThan: _.FloatCompare(a, b); return Cond.Above;
            default: _.FloatCompare(a, b); return Cond.AboveEqual;
        }
    }

    bool CompareInts(NodeBase n)
    {
        int a = Int(n.Inputs[0]);
        if (n.Inputs[1].TryGetInt32Constant(out int c)) _.CompareImmediate(a, c); else _.Compare(a, Int(n.Inputs[1]));
        return true;
    }

    /// <summary>An operand: a small constant, or a register.</summary>
    (int Value, bool Immediate) IntOperand(ValueNode n) => n.TryGetInt32Constant(out int c) ? (c, true) : (Int(n), false);

    // ---- Objects -----------------------------------------------------------------------------------------------

    /// <summary>Goes to fail unless the value is a JSReceiver.</summary>
    void CheckReceiver(int r, Label fail)
    {
        _.Test(r, 1);
        _.Jump(Cond.NotZero, fail);
        _.CompareImmediate(r, 0);
        _.Jump(Cond.Equal, fail);
        _.LoadHeap16(Masm.Scratch, r, kInstanceType);
        _.CompareImmediate(Masm.Scratch, (int)InstanceTypeChecks.FirstJSReceiver);
        _.Jump(Cond.Below, fail);
    }

    bool IsKnownReceiver(Node n) => n.CheckType == CheckType.kOmitHeapObjectCheck || NodeTypes.Is(n.Inputs[0].Type, NodeType.kJSReceiver);

    internal static int InObject(int index) => Layout.JSObjectInObject1__slots0 + 4 * index;

    /// <summary>The object and offset of a field; changes the scratch register.</summary>
    (int Base, int Offset) Field(int obj, int storageIndex)
    {
        if (storageIndex < JSObject.kPropertyArrayStorageBase) return (obj, InObject(storageIndex));
        _.LoadHeap(Masm.Scratch, obj, Layout.JSReceiver__fields);
        return (Masm.Scratch, kArrayData + 4 * (storageIndex - JSObject.kPropertyArrayStorageBase));
    }

    /// <summary>The scratch register = the address of the elements of a FixedArray or FixedDoubleArray.</summary>
    void ElementsAddress(int elements)
    {
        _.LoadHeap(Masm.Scratch, elements, Layout.FixedArray__data);
        _.ArrayAddress(Masm.Scratch, Masm.Scratch, kArrayData);
    }

    (int Base, int Offset) ContextSlot(ValueNode context, int depth, int index)
    {
        int c = Tagged(context);
        for (; depth > 0; depth--)
        {
            _.LoadHeap(Masm.Scratch, c, Layout.Context_Slots);
            _.LoadHeap(Masm.Scratch, Masm.Scratch, kArrayData + 4 * (int)Objects.Context.Field.PREVIOUS_INDEX);
            c = Masm.Scratch;
        }
        _.LoadHeap(Masm.Scratch, c, Layout.Context_Slots);
        return (Masm.Scratch, kArrayData + 4 * index);
    }

    /// <summary>
    /// Whether two values are identical: the same word, or numbers with the same bits. Takes its registers now;
    /// the code it returns falls through if not.
    /// </summary>
    Action<Label, Label> Identical(ValueNode x, ValueNode y)
    {
        if (x.IsConstant) (x, y) = (y, x);
        int a = Tagged(x), b = -1, word = 0;
        if (y.IsConstant)
        {
            JSValue c = y.ConstantValue();
            if ((c._v & 1) != 0 || !NativeValue.IsHeapNumber(c._v))
            {
                word = (int)Constant(c);
                return (equal, _) => { this._.CompareImmediate(a, word); this._.Jump(Cond.Equal, equal); };
            }
        }
        b = Tagged(y);
        return (equal, different) =>
        {
        _.Compare(a, b);
        _.Jump(Cond.Equal, equal);
        if (!NodeTypes.CanBe(x.Type, NodeType.kNumber) || !NodeTypes.CanBe(y.Type, NodeType.kNumber)) return;
        Label numbers = _.NewLabel();
        uint save = InUse(-1);
        _.Test(a, 1);
        _.Jump(Cond.NotZero, different);
        CheckHeapNumber(a, different);
        _.Jump(numbers);
        HelperStub stub = Helper(nameof(MaglevBuiltins.IsIdentical));
        Defer(numbers, () =>
        {
            SavedCall(save, stub, Masm.Scratch, [Arg.R(a), Arg.R(b)]);
            _.CompareImmediate(Masm.Scratch, 0);
            _.Jump(Cond.NotEqual, equal);
            _.Jump(different);
        });
        };
    }

    /// <summary>ToBoolean. Takes its register now; the code falls through if false.</summary>
    Action<Label, Label> ToBoolean(ValueNode x)
    {
        int a = Tagged(x);
        return (whenTrue, whenFalse) => ToBoolean(a, x.Type, whenTrue, whenFalse);
    }

    void ToBoolean(int a, NodeType type, Label whenTrue, Label whenFalse)
    {
        if (NodeTypes.CanBe(type, NodeType.kBoolean)) { _.CompareImmediate(a, (int)JSValue.True._v); _.Jump(Cond.Equal, whenTrue); }
        if (NodeTypes.Is(type, NodeType.kBoolean)) return;
        _.CompareImmediate(a, 0); _.Jump(Cond.Equal, whenFalse);
        _.CompareImmediate(a, (int)JSValue.False._v); _.Jump(Cond.Equal, whenFalse);
        _.CompareImmediate(a, (int)JSValue.Null._v); _.Jump(Cond.Equal, whenFalse);
        _.CompareImmediate(a, 1); _.Jump(Cond.Equal, whenFalse);
        _.Test(a, 1); _.Jump(Cond.NotZero, whenTrue);
        Label other = _.NewLabel(), slow = _.NewLabel();
        _.LoadHeap16(Masm.Scratch, a, kInstanceType);
        _.CompareImmediate(Masm.Scratch, (int)InstanceTypeChecks.FirstJSReceiver);
        _.Jump(Cond.Below, other);
        _.LoadHeap(Masm.Scratch, a, Layout.JSReceiver_Map);
        _.LoadHeap8(Masm.Scratch, Masm.Scratch, Layout.Map_BitField);
        _.Test(Masm.Scratch, Map.Bits1.IsUndetectableBit);
        _.Jump(Cond.Zero, whenTrue);
        _.Jump(whenFalse);
        _.Bind(other);
        uint save = InUse(-1);
        _.LoadHeap16(Masm.Scratch, a, 0);
        _.CompareImmediate(Masm.Scratch, Layout.SeqString__Type);
        _.Jump(Cond.NotEqual, slow);
        _.CompareHeap(a, Layout.SeqString__length, 0);
        _.Jump(Cond.NotEqual, whenTrue);
        HelperStub stub = Helper(nameof(MaglevBuiltins.ToBoolean));
        Defer(slow, () =>
        {
            Label call = _.NewLabel();
            _.CompareImmediate(Masm.Scratch, Layout.NumberTag__Type);
            _.Jump(Cond.NotEqual, call);
            _.LoadHeapFloat(Masm.FloatScratch, a, 8);
            _.FloatImmediate(Masm.FloatScratch2, 0);
            _.FloatCompare(Masm.FloatScratch, Masm.FloatScratch2);
            _.JumpUnordered(whenFalse);
            _.Jump(Cond.Equal, whenFalse);
            _.Jump(whenTrue);
            _.Bind(call);
            SavedCall(save, stub, Masm.Scratch, [Arg.R(a)]);
            _.CompareImmediate(Masm.Scratch, 0);
            _.Jump(Cond.NotEqual, whenTrue);
            _.Jump(whenFalse);
        });
    }

    void Materialize(int d, Action<Label, Label> test)
    {
        Label t = _.NewLabel(), f = _.NewLabel(), done = _.NewLabel();
        test(t, f);
        _.Bind(f);
        _.ImmediateKeepFlags(d, (int)JSValue.False._v);
        _.Jump(done);
        _.Bind(t);
        _.ImmediateKeepFlags(d, (int)JSValue.True._v);
        _.Bind(done);
    }

    // ---- Nodes -------------------------------------------------------------------------------------------------

    void Emit(Node n)
    {
        var v = (n as ValueNode)!;
        switch (n.Opcode)
        {
            case Opcode.InitialValue: InitialValue(v); return;
            case Opcode.Identity:
            {
                if (v.Representation == Rep.kTagged) { int a = Tagged(n.Inputs[0]); _.Move(DefineOver(v), a); }
                else if (V(v).IsFloat) { int a = Float(n.Inputs[0]); _.Move(DefineOver(v), a); }
                else { int a = Int(n.Inputs[0]); _.Move(DefineOver(v), a); }
                return;
            }
            case Opcode.StoreRegister when n.Int0 < 0:
                // (function.arguments of an inlined function shows none.)
                if (n.Unit is not { IsInline: true }) _.Store64(Masm.FramePointer, Loc.OffsetOf(ParameterSlot(n.Int0)), Tagged(n.Inputs[0]));
                return;
            case Opcode.StoreRegister:
            {
                int a = Tagged(n.Inputs[0]), at = Temp();
                WindowAddress(at, n, n.Int0);
                _.Store(at, 0, a);
                return;
            }
            case Opcode.LoadRegister:
            {
                int d = Define(v);
                WindowAddress(d, n, n.Int0);
                _.Load(d, d, 0);
                return;
            }

            // ---- Int32
            case Opcode.Int32AddWithOverflow: Overflowing(v, Alu.Add); return;
            case Opcode.Int32SubtractWithOverflow: Overflowing(v, Alu.Sub); return;
            case Opcode.Int32MultiplyWithOverflow:
            {
                int a = Int(n.Inputs[0]);
                (int b, bool constant) = IntOperand(n.Inputs[1]);
                int d = Define(v);
                Label exit = Exit(n), zero = _.NewLabel(), done = _.NewLabel();
                _.Op(Alu.Mul, d, a, b, constant);
                _.Jump(Cond.Overflow, exit);
                if (constant && b > 0) { _.CompareImmediate(d, 0); _.Jump(Cond.Equal, zero); Defer(zero, () => { _.CompareImmediate(a, 0); _.Jump(Cond.Less, exit); _.Jump(done); }); }
                else
                {
                    // A zero product with a negative operand is -0.
                    _.CompareImmediate(d, 0);
                    _.Jump(Cond.Equal, zero);
                    Defer(zero, () => { _.Op(Alu.Or, Masm.Scratch, a, b, constant); _.CompareImmediate(Masm.Scratch, 0); _.Jump(Cond.Less, exit); _.Jump(done); });
                }
                _.Bind(done);
                return;
            }
            case Opcode.Int32Add: Simple(v, Alu.Add); return;
            case Opcode.Int32Subtract: Simple(v, Alu.Sub); return;
            case Opcode.Int32Multiply: Simple(v, Alu.Mul); return;
            case Opcode.Int32BitwiseAnd: Simple(v, Alu.And); return;
            case Opcode.Int32BitwiseOr: Simple(v, Alu.Or); return;
            case Opcode.Int32BitwiseXor: Simple(v, Alu.Xor); return;
            case Opcode.Int32DivideWithOverflow:
            case Opcode.Int32ModulusWithOverflow:
            {
                // (Exits for a zero divisor, a fraction, -0 and overflow, as Int32Divide and Int32Modulus.)
                bool modulus = n.Opcode == Opcode.Int32ModulusWithOverflow;
                int a = Int(n.Inputs[0]), b = Int(n.Inputs[1]), d = Define(v);
                Label exit = Exit(n);
                _.CompareImmediate(b, 0); _.Jump(modulus ? Cond.LessEqual : Cond.Equal, modulus ? default_(a, b, d, exit) : exit);
                if (modulus)
                {
                    _.CompareImmediate(a, 0); _.Jump(Cond.Less, _modulusSlow);
                    _.Divide(d, a, b, true);
                    _.Bind(_modulusDone);
                }
                else
                {
                    Label ok = _.NewLabel();
                    _.CompareImmediate(a, 0); _.Jump(Cond.NotEqual, ok); _.CompareImmediate(b, 0); _.Jump(Cond.Less, exit); _.Bind(ok);
                    _.CompareImmediate(a, int.MinValue); _.Jump(Cond.Equal, exit);
                    _.Divide(d, a, b, false);
                    _.Op(Alu.Mul, Masm.Scratch, d, b);
                    _.Compare(Masm.Scratch, a);
                    _.Jump(Cond.NotEqual, exit);
                }
                return;
            }
            case Opcode.Int32IncrementWithOverflow:
            case Opcode.Int32DecrementWithOverflow:
            {
                int a = Int(n.Inputs[0]), d = Define(v);
                Label exit = Exit(n);
                _.Op(n.Opcode == Opcode.Int32IncrementWithOverflow ? Alu.Add : Alu.Sub, d, a, 1, true);
                _.Jump(Cond.Overflow, exit);
                return;
            }
            case Opcode.Int32NegateWithOverflow:
            {
                int a = Int(n.Inputs[0]), d = Define(v);
                Label exit = Exit(n);
                _.Test(a, int.MaxValue);                // 0 and int.MinValue
                _.Jump(Cond.Zero, exit);
                _.Negate32(d, a);
                return;
            }
            case Opcode.Int32AbsWithOverflow:
            {
                int a = Int(n.Inputs[0]), d = Define(v);
                Label exit = Exit(n), done = _.NewLabel();
                _.Move(d, a);
                _.CompareImmediate(a, 0);
                _.Jump(Cond.GreaterEqual, done);
                _.Negate32(d, a);
                _.Jump(Cond.Overflow, exit);
                _.Bind(done);
                return;
            }
            case Opcode.Int32ShiftLeft: ShiftNode(v, Shift.Left); return;
            case Opcode.Int32ShiftRight: ShiftNode(v, Shift.Right); return;
            case Opcode.Int32ShiftRightLogical: ShiftNode(v, Shift.RightLogical); return;
            case Opcode.Int32BitwiseNot: { int a = Int(n.Inputs[0]); _.Not(DefineOver(v), a); return; }
            case Opcode.Int32Compare: { int d = Define(v); CompareInts(n); SetBoolean(d, IntCondition((CompareOperation)n.Int0)); return; }
            case Opcode.Int32ToBoolean: { int a = Int(n.Inputs[0]), d = Define(v); _.CompareImmediate(a, 0); SetBoolean(d, n.Int0 != 0 ? Cond.Equal : Cond.NotEqual); return; }

            // ---- Float64
            case Opcode.Float64Add: FloatNode(v, FloatOp.Add); return;
            case Opcode.Float64Subtract: FloatNode(v, FloatOp.Sub); return;
            case Opcode.Float64Multiply: FloatNode(v, FloatOp.Mul); return;
            case Opcode.Float64Divide: FloatNode(v, FloatOp.Div); return;
            case Opcode.Float64Modulus: Call(n, Machine.ModulusStub, [Arg.F(n.Inputs[0]), Arg.F(n.Inputs[1])]); Result(n); return;
            case Opcode.Float64Exponentiate: Value(n, nameof(MaglevBuiltins.Float64Exponentiate), Arg.F(n.Inputs[0]), Arg.F(n.Inputs[1])); return;
            case Opcode.Float64Negate: { int a = Float(n.Inputs[0]); _.FloatNegate(DefineOver(v), a); return; }
            case Opcode.Float64Abs: { int a = Float(n.Inputs[0]); _.FloatAbs(DefineOver(v), a); return; }
            case Opcode.Float64Sqrt: { int a = Float(n.Inputs[0]); _.Sqrt(DefineOver(v), a); return; }
            case Opcode.Float64Round: Value(n, nameof(MaglevBuiltins.Float64Round), Arg.F(n.Inputs[0]), n.Int0); return;
            case Opcode.Float64Min: Value(n, nameof(MaglevBuiltins.Float64Min), Arg.F(n.Inputs[0]), Arg.F(n.Inputs[1])); return;
            case Opcode.Float64Max: Value(n, nameof(MaglevBuiltins.Float64Max), Arg.F(n.Inputs[0]), Arg.F(n.Inputs[1])); return;
            case Opcode.Float64Ieee754Unary: Value(n, nameof(MaglevBuiltins.Float64Ieee754Unary), Arg.F(n.Inputs[0]), n.Int0); return;
            case Opcode.Float64Ieee754Binary: Value(n, nameof(MaglevBuiltins.Float64Atan2), Arg.F(n.Inputs[0]), Arg.F(n.Inputs[1])); return;
            case Opcode.Float64Compare:
            {
                int a = Float(n.Inputs[0]), b = Float(n.Inputs[1]), d = Define(v);
                Cond c = FloatCompare((CompareOperation)n.Int0, a, b);
                Label done = _.NewLabel();
                _.ImmediateKeepFlags(d, (int)JSValue.False._v);
                if (c == Cond.Equal) _.JumpUnordered(done);
                _.ImmediateKeepFlags(Masm.Scratch, (int)JSValue.True._v);
                _.Select(c, d, Masm.Scratch);
                _.Bind(done);
                return;
            }
            case Opcode.Float64ToBoolean:
            {
                int a = Float(n.Inputs[0]), d = Define(v);
                _.FloatImmediate(Masm.FloatScratch2, 0);
                _.FloatCompare(a, Masm.FloatScratch2);          // (a NaN compares equal: false, as zero)
                SetBoolean(d, n.Int0 != 0 ? Cond.Equal : Cond.NotEqual);
                return;
            }

            // ---- Conversions
            case Opcode.CheckedSmiUntag:
            case Opcode.CheckedNumberToInt32: { int a = Tagged(n.Inputs[0]), d = Define(v); UntagInt(d, a, Exit(n)); return; }
            case Opcode.UnsafeSmiUntag: { int a = Tagged(n.Inputs[0]), d = Define(v); UntagInt(d, a, default); return; }
            case Opcode.CheckedNumberOrOddballToFloat64:
            {
                int a = Tagged(n.Inputs[0]), d = Define(v);
                Label exit = Exit(n);
                if (!NodeTypes.CanBe((NodeType)n.Int0, NodeType.kOddball)) { TaggedToFloat(d, a, exit); return; }
                OddballToFloat(d, a, (NodeType)n.Int0, exit);
                return;
            }
            case Opcode.UnsafeNumberToFloat64: { int a = Tagged(n.Inputs[0]), d = Define(v); TaggedToFloat(d, a, default); return; }
            case Opcode.Int32ToNumber: { int a = Int(n.Inputs[0]), d = Define(v); TagInt(d, a); return; }
            case Opcode.Uint32ToNumber: { int a = Int(n.Inputs[0]), d = Define(v); TagUint(d, a); return; }
            case Opcode.Float64ToTagged:
            case Opcode.HoleyFloat64ToTagged:
            {
                int a = Float(n.Inputs[0]), d = Define(v);
                TagFloat(d, a, n.Opcode == Opcode.HoleyFloat64ToTagged);
                return;
            }
            case Opcode.ChangeInt32ToFloat64: { int a = Int(n.Inputs[0]), d = Define(v); _.IntToFloat(d, a); return; }
            case Opcode.ChangeUint32ToFloat64: { int a = Int(n.Inputs[0]), d = Define(v); _.UintToFloat(d, a); return; }
            case Opcode.CheckedFloat64ToInt32: { int a = Float(n.Inputs[0]), d = Define(v); _.FloatToIntExact(d, a, Exit(n)); return; }
            case Opcode.TruncateFloat64ToInt32: { int a = Float(n.Inputs[0]), d = Define(v); Truncate(d, a); return; }
            case Opcode.TruncateCheckedNumberOrOddballToInt32:
            {
                int a = Tagged(n.Inputs[0]), d = Define(v);
                Label exit = Exit(n), heap = _.NewLabel(), done = _.NewLabel();
                uint save = InUse(d);
                _.Test(a, 1);
                _.Jump(Cond.Zero, heap);
                _.Shift(Shift.Right, d, a, 1);
                _.Bind(done);
                NodeType allowed = (NodeType)n.Int0;
                Defer(heap, () =>
                {
                    if (NodeTypes.CanBe(allowed, NodeType.kOddball))
                    {
                        SavedCall(save, Helper(allowed == NodeType.kNumberOrBoolean ? nameof(MaglevBuiltins.IsNumberOrBoolean) : nameof(MaglevBuiltins.IsNumberOrOddball)), d, [Arg.R(a)]);
                        _.CompareImmediate(d, 0);
                        _.Jump(Cond.Equal, exit);
                        SavedCall(save, Helper(nameof(MaglevBuiltins.NumberOrOddballToFloat64)), Masm.FloatScratch, [Arg.R(a)]);
                    }
                    else { CheckHeapNumber(a, exit); _.LoadHeapFloat(Masm.FloatScratch, a, kNumber); }
                    SavedCall(save, Helper(nameof(MaglevBuiltins.TruncateFloat64ToInt32)), d, [Arg.R(Masm.FloatScratch)]);
                    _.Jump(done);
                });
                return;
            }
            case Opcode.CheckedUint32ToInt32: { int a = Int(n.Inputs[0]), d = Define(v); _.CompareImmediate(a, 0); _.Jump(Cond.Less, Exit(n)); _.Move(d, a); return; }
            case Opcode.CheckedHoleyFloat64ToFloat64:
            {
                int a = Float(n.Inputs[0]), t = Temp(), d = Define(v);
                _.Move(t, a);
                _.Immediate64(Masm.Scratch, EngineGlobals.kHoleNanInt64);
                _.Compare64(t, Masm.Scratch);
                _.Jump(Cond.Equal, Exit(n));
                _.Move(d, a);
                return;
            }
            case Opcode.ConvertHoleToUndefined:
            {
                int a = Tagged(n.Inputs[0]), d = Define(v);
                _.Move(d, a);
                _.Immediate(Masm.Scratch, 0);
                _.CompareImmediate(a, (int)JSValue.TheHole._v);
                _.Select(Cond.Equal, d, Masm.Scratch);
                return;
            }

            // ---- Checks
            case Opcode.CheckSmi: { int a = Tagged(n.Inputs[0]); CheckIsSmi(a, n); return; }
            case Opcode.CheckNumber:
            {
                int a = Tagged(n.Inputs[0]);
                Label exit = Exit(n), heap = _.NewLabel(), done = _.NewLabel();
                _.Test(a, 1);
                _.Jump(Cond.Zero, heap);
                _.Bind(done);
                Defer(heap, () => { CheckHeapNumber(a, exit); _.Jump(done); });
                return;
            }
            case Opcode.CheckHeapObject:
            {
                int a = Tagged(n.Inputs[0]);
                Label exit = Exit(n), ok = _.NewLabel();
                _.Test(a, 1); _.Jump(Cond.NotZero, exit);
                _.CompareImmediate(a, 0); _.Jump(Cond.Equal, ok);
                _.LoadHeap16(Masm.Scratch, a, 0); _.CompareImmediate(Masm.Scratch, Layout.NumberTag__Type); _.Jump(Cond.Equal, exit);
                _.Bind(ok);
                return;
            }
            case Opcode.CheckString: { int a = Tagged(n.Inputs[0]); CheckString(a, Exit(n)); return; }
            case Opcode.CheckSymbol: Check(n, nameof(MaglevBuiltins.IsSymbol), true, Arg.T(n.Inputs[0])); return;
            case Opcode.CheckInstanceType:
                if (n.Int0 == 2) { int a = Tagged(n.Inputs[0]); CheckReceiver(a, Exit(n)); return; }
                if (n.Int0 == 3) { int a = Tagged(n.Inputs[0]); _.CompareHeap(a, 4, 0); _.Jump(Cond.NotEqual, Exit(n)); return; }     // (FixedArrayBase.IsCowArray)
                Check(n, n.Int0 switch
                {
                    1 => nameof(MaglevBuiltins.IsInternalizedString), 4 => nameof(MaglevBuiltins.IsJSReceiverOrNullOrUndefined),
                    5 => nameof(MaglevBuiltins.IsStringOrStringWrapper), _ => nameof(MaglevBuiltins.IsWritableElements),
                }, true, Arg.T(n.Inputs[0]));
                return;
            case Opcode.LoadTypedArrayLength when n.Int0 != 1: { int a = Tagged(n.Inputs[0]), d = Define(v); TypedArrayLength(d, a); return; }
            case Opcode.LoadTypedArrayLength: Value(n, n.Int0 == 1 ? nameof(MaglevBuiltins.TypedArrayLengthAsFloat64) : nameof(MaglevBuiltins.TypedArrayLength), Arg.T(n.Inputs[0])); return;
            case Opcode.CheckTypedArrayValid: Check(n, nameof(MaglevBuiltins.IsTypedArrayValid), true, Arg.T(n.Inputs[0]), n.Int0 == 1 ? 1 : 0); return;
            case Opcode.LoadTypedArrayElement: LoadTyped(n, v); return;
            case Opcode.StoreTypedArrayElement: StoreTyped(n); return;
            case Opcode.TransitionElementsKind when n.EagerDeoptInfo is null && n.Obj1 is object sources: TransitionKind(n, sources); return;
            case Opcode.TransitionElementsKind: Check(n, nameof(MaglevBuiltins.TransitionElementsKind), true, Arg.T(n.Inputs[0]), Word(Object<Map>(n.Obj0))); return;
            case Opcode.CheckValueEqualsString:
            {
                int a = Tagged(n.Inputs[0]);
                int s = (int)Address(n.Obj0), other = (int)Constant(n.Value0);
                Label exit = Exit(n), slow = _.NewLabel(), done = _.NewLabel();
                uint save = InUse(-1);
                _.CompareImmediate(a, s);
                _.Jump(Cond.NotEqual, slow);
                _.Bind(done);
                HelperStub stub = Helper(nameof(MaglevBuiltins.ValueEqualsString));
                Defer(slow, () => { SavedCall(save, stub, Masm.Scratch, [Arg.R(a), s, other]); _.CompareImmediate(Masm.Scratch, 0); _.Jump(Cond.Equal, exit); _.Jump(done); });
                return;
            }
            case Opcode.CheckJSFunctionFeedbackCell:
            {
                int a = Tagged(n.Inputs[0]);
                Label exit = Exit(n);
                _.Test(a, 1); _.Jump(Cond.NotZero, exit);
                _.CompareImmediate(a, 0); _.Jump(Cond.Equal, exit);
                _.LoadHeap16(Masm.Scratch, a, 0); _.CompareImmediate(Masm.Scratch, Layout.JSFunction__Type); _.Jump(Cond.NotEqual, exit);
                _.CompareHeap(a, Layout.JSFunction_RawFeedbackCell, (int)Address(n.Obj0)); _.Jump(Cond.NotEqual, exit);
                return;
            }
            case Opcode.CheckValue: { int a = Tagged(n.Inputs[0]); _.CompareImmediate(a, (int)Address(n.Obj0)); _.Jump(Cond.NotEqual, Exit(n)); return; }
            case Opcode.CheckMaps: CheckMaps(n); return;
            case Opcode.HasInPrototypeChain:
            {
                var i = (HasInstanceInfo)n.Obj0!;
                Call(n, nameof(MaglevBuiltins.HasInPrototypeChain), Arg.T(n.Inputs[0]), Word(i.Function), Word(i.FunctionMap), Word(i.PrototypeOrInitialMap), Word(i.Prototype));
                _.CompareImmediate(Masm.Result, 2);
                _.Jump(Cond.Equal, Exit(n));
                _.CompareImmediate(Masm.Result, 0);
                _.ImmediateKeepFlags(Masm.Result, (int)JSValue.False._v);
                _.ImmediateKeepFlags(Masm.Scratch, (int)JSValue.True._v);
                _.Select(Cond.NotEqual, Masm.Result, Masm.Scratch);
                Result(n);
                return;
            }
            case Opcode.CheckDynamicValue: { int a = Tagged(n.Inputs[0]), b = Tagged(n.Inputs[1]); _.Compare(a, b); _.Jump(Cond.NotEqual, Exit(n)); return; }
            case Opcode.CheckCacheIndicesNotCleared: Check(n, nameof(MaglevBuiltins.CacheIndicesCover), true, Arg.T(n.Inputs[0]), Arg.I(n.Inputs[1])); return;
            case Opcode.LoadEnumCacheKeys: Value(n, nameof(MaglevBuiltins.EnumCacheKeys), Arg.T(n.Inputs[0])); return;
            case Opcode.LoadEnumCacheIndices: Value(n, nameof(MaglevBuiltins.EnumCacheIndices), Arg.T(n.Inputs[0])); return;
            case Opcode.LoadEnumCacheLength: Value(n, nameof(MaglevBuiltins.EnumCacheLength), Arg.T(n.Inputs[0])); return;
            case Opcode.LoadTaggedFieldByFieldIndex: Value(n, nameof(MaglevBuiltins.LoadFieldByFieldIndex), Arg.T(n.Inputs[0]), Arg.I(n.Inputs[1])); return;
            case Opcode.CheckInt32IsSmi:
            {
                int a = Int(n.Inputs[0]);
                _.Op(Alu.Add, Masm.Scratch, a, a);
                _.Jump(Cond.Overflow, Exit(n));
                return;
            }
            case Opcode.CheckInt32Condition:
            {
                CompareInts(n);
                _.Jump(n.Int1 != 0 ? Cond.AboveEqual : Cond.GreaterEqual, Exit(n));
                return;
            }
            case Opcode.CheckNotHole: { int a = Tagged(n.Inputs[0]); _.CompareImmediate(a, (int)JSValue.TheHole._v); _.Jump(Cond.Equal, Exit(n)); return; }
            case Opcode.CheckValidityCell:
            {
                // (Valid: the Smi 0.)
                Label exit = Exit(n);
                _.LoadHeapAt(Masm.Scratch, Address(n.Obj0), Layout.Cell_Value);
                _.CompareImmediate(Masm.Scratch, 1);
                _.Jump(Cond.NotEqual, exit);
                return;
            }

            // ---- Loads and stores
            case Opcode.LoadMap:
            {
                int a = Tagged(n.Inputs[0]), d = Define(v);
                if (IsKnownReceiver(n)) { _.LoadHeap(d, a, Layout.JSReceiver_Map); return; }
                Label no = _.NewLabel(), done = _.NewLabel();
                CheckReceiver(a, no);
                _.LoadHeap(d, a, Layout.JSReceiver_Map);
                _.Bind(done);
                Defer(no, () => { _.Immediate(d, 0); _.Jump(done); });
                return;
            }
            case Opcode.UnwrapStringWrapper: Value(n, nameof(MaglevBuiltins.UnwrapStringWrapper), Arg.T(n.Inputs[0])); return;
            case Opcode.MigrateMapIfNeeded: Value(n, nameof(MaglevBuiltins.MigrateMapIfNeeded), Arg.T(n.Inputs[0]), Arg.T(n.Inputs[1])); return;
            case Opcode.LoadTaggedField:
            {
                int a = Tagged(n.Inputs[0]), d = DefineOver(v);
                (int o, int offset) = Field(a, n.Int0);
                _.LoadHeap(d, o, offset);
                return;
            }
            case Opcode.StoreTaggedField:
            {
                int a = Tagged(n.Inputs[0]), b = Tagged(n.Inputs[1]);
                (int o, int offset) = Field(a, n.Int0);
                _.StoreHeap(o, offset, b);
                return;
            }
            case Opcode.LoadDoubleField:
            {
                int a = Tagged(n.Inputs[0]), t = Temp(), d = Define(v);
                (int o, int offset) = Field(a, n.Int0);
                _.LoadHeap(t, o, offset);
                TaggedToFloat(d, t, default);
                return;
            }
            case Opcode.StoreDoubleField:
            {
                int a = Tagged(n.Inputs[0]), f = Float(n.Inputs[1]), t = Temp();
                TagFloat(t, f, false);
                // (NaNs are canonicalized: one of them stands for an uninitialized field. The number is this field's own.)
                Label nan = _.NewLabel(), done = _.NewLabel();
                _.FloatCompare(f, f);
                _.JumpUnordered(nan);
                _.Bind(done);
                Defer(nan, () =>
                {
                    long bits = BitConverter.DoubleToInt64Bits(NativeValue.Double(JSValue.NaN._v));
                    _.StoreHeapImmediate(t, kNumber, (int)bits);
                    _.StoreHeapImmediate(t, kNumber + 4, (int)(bits >> 32));
                    _.Jump(done);
                });
                (int o, int offset) = Field(a, n.Int0);
                _.StoreHeap(o, offset, t);
                return;
            }
            case Opcode.StoreMapTransition when n.Int0 < JSObject.kPropertyArrayStorageBase && n.Int1 == 0:            // (not a double: NaNs are canonicalized)
            {
                int a = Tagged(n.Inputs[0]), b = Tagged(n.Inputs[1]);
                _.StoreHeap(a, InObject(n.Int0), b);
                if (n.Int2 == 0) _.StoreHeapImmediate(a, Layout.JSReceiver_Map, (int)Address(n.Obj0));
                return;
            }
            case Opcode.StoreMapTransition: Call(n, nameof(MaglevBuiltins.StoreTransition), Arg.T(n.Inputs[0]), (int)Address(n.Obj0), n.Int0, Arg.T(n.Inputs[1]), n.Int1 != 0 ? 1 : 0); return;
            case Opcode.LoadElements: { int a = Tagged(n.Inputs[0]), d = DefineOver(v); _.LoadHeap(d, a, Layout.JSObject_Elements); return; }
            case Opcode.LoadFixedArrayElement:
            {
                int a = Tagged(n.Inputs[0]);
                if (n.Inputs[1].TryGetInt32Constant(out int c) && c >= 0 && c < 1 << 20)
                {
                    int e = DefineOver(v);
                    _.LoadHeap(Masm.Scratch, a, Layout.FixedArray__data);
                    _.LoadHeap(e, Masm.Scratch, kArrayData + 4 * c);
                    return;
                }
                int i = Int(n.Inputs[1]), d = DefineOver(v);
                ElementsAddress(a);
                _.LoadIndexed(d, Masm.Scratch, i);
                return;
            }
            case Opcode.StoreFixedArrayElement:
            {
                int a = Tagged(n.Inputs[0]), i = Int(n.Inputs[1]), b = Tagged(n.Inputs[2]);
                ElementsAddress(a);
                _.StoreIndexed(Masm.Scratch, i, b);
                return;
            }
            case Opcode.LoadFixedDoubleArrayElement:
            case Opcode.LoadHoleyFixedDoubleArrayElement:
            {
                int a = Tagged(n.Inputs[0]), i = Int(n.Inputs[1]), d = Define(v);
                ElementsAddress(a);
                _.LoadIndexedFloat(d, Masm.Scratch, i);
                return;
            }
            case Opcode.StoreFixedDoubleArrayElement:
            {
                // (Another NaN could be the hole's.)
                int a = Tagged(n.Inputs[0]), i = Int(n.Inputs[1]), f = Float(n.Inputs[2]), t = Temp(true);
                Label number = _.NewLabel();
                _.Move(t, f);
                _.FloatCompare(f, f);
                Label nan = _.NewLabel();
                _.JumpUnordered(nan);
                _.Bind(number);
                Defer(nan, () => { _.FloatImmediate(t, JSValue.QuietNaN); _.Jump(number); });
                ElementsAddress(a);
                _.StoreIndexedFloat(Masm.Scratch, i, t);
                return;
            }
            case Opcode.LoadJSArrayLength: { int a = Tagged(n.Inputs[0]), d = Define(v); _.LoadHeapFloat(Masm.FloatScratch, a, Layout.JSArray__length); TagFloat(d, Masm.FloatScratch, false); return; }
            case Opcode.LoadFixedArrayLength:
            {
                int a = Tagged(n.Inputs[0]), d = Define(v);
                Label slow = _.NewLabel(), done = _.NewLabel();
                uint save = InUse(d);
                _.LoadHeap16(Masm.Scratch, a, 0);
                _.Op(Alu.Sub, Masm.Scratch, Masm.Scratch, Layout.FixedArray__Type, true);
                _.CompareImmediate(Masm.Scratch, Layout.FixedDoubleArray__Type - Layout.FixedArray__Type);
                _.Jump(Cond.Above, slow);
                _.LoadHeap(d, a, Layout.FixedArray__data);
                _.LoadHeap(d, d, kArrayLength);
                _.Bind(done);
                HelperStub stub = Helper(nameof(MaglevBuiltins.LoadFixedArrayLength));
                Defer(slow, () => { SavedCall(save, stub, d, [Arg.R(a)]); _.Jump(done); });
                return;
            }
            case Opcode.LoadContextSlot:
            {
                (int o, int offset) = ContextSlot(n.Inputs[0], n.Int1, n.Int0);
                _.LoadHeap(DefineOver(v), o, offset);
                return;
            }
            case Opcode.StoreContextSlot:
            {
                int b = Tagged(n.Inputs[1]);
                Register(n.Inputs[0], tagged: true);
                (int o, int offset) = ContextSlot(n.Inputs[0], n.Int1, n.Int0);
                _.StoreHeap(o, offset, b);
                return;
            }
            case Opcode.StringLength: { int a = Tagged(n.Inputs[0]), d = Define(v); StringLength(d, a); return; }
            case Opcode.BuiltinStringPrototypeCharCodeAt: { int a = Tagged(n.Inputs[0]), i = Int(n.Inputs[1]), d = Define(v); CharCodeAt(d, a, i); return; }
            case Opcode.BuiltinStringPrototypeCharCodeAtOrNaN:
            {
                int a = Tagged(n.Inputs[0]), i = Int(n.Inputs[1]), t = Temp(), d = Define(v);
                Label outside = _.NewLabel(), done = _.NewLabel();
                StringLength(t, a);
                _.Compare(i, t);
                _.Jump(Cond.AboveEqual, outside);
                CharCodeAt(t, a, i);
                _.IntToFloat(d, t);
                _.Bind(done);
                Defer(outside, () => { _.FloatImmediate(d, JSValue.QuietNaN); _.Jump(done); });
                return;
            }
            case Opcode.CheckedObjectToIndex:
            {
                int a = Tagged(n.Inputs[0]), d = Define(v);
                Label exit = Exit(n), slow = _.NewLabel(), done = _.NewLabel();
                uint save = InUse(d);
                _.Test(a, 1);
                _.Jump(Cond.Zero, slow);
                _.Shift(Shift.Right, d, a, 1);
                _.Bind(done);
                Defer(slow, () =>
                {
                    Label other = _.NewLabel(), isNumber = _.NewLabel();
                    CheckHeapNumber(a, other);
                    _.LoadHeapFloat(Masm.FloatScratch, a, kNumber);
                    _.FloatToInt(d, Masm.FloatScratch);
                    _.IntToFloat(Masm.FloatScratch2, d);
                    _.FloatCompare(Masm.FloatScratch2, Masm.FloatScratch);
                    _.JumpUnordered(exit);
                    _.Jump(Cond.NotEqual, exit);
                    _.Jump(done);
                    _.Bind(other);
                    SavedCall(save, Helper(nameof(MaglevBuiltins.ObjectToIndexOrMin)), d, [Arg.R(a)]);
                    _.Immediate64(Masm.Scratch, long.MinValue);
                    _.Compare64(d, Masm.Scratch);
                    _.Jump(Cond.Equal, exit);
                    _.Jump(done);
                });
                return;
            }
            case Opcode.LoadPropertyCellValue: _.LoadHeapAt(Define(v), Address(n.Obj0), Layout.PropertyCell_Value); return;
            case Opcode.StorePropertyCellValue: { int a = Tagged(n.Inputs[0]); _.ImmediateKeepFlags(Masm.Scratch, (int)Address(n.Obj0)); _.StoreHeap(Masm.Scratch, Layout.PropertyCell_Value, a); return; }
            case Opcode.MaybeGrowFastElements:
                if (n.Int2 > 0) Call(n, nameof(MaglevBuiltins.MaybeGrowFastElementsForPush), Arg.T(n.Inputs[0]), Arg.I(n.Inputs[1]), n.Int2);
                else Call(n, nameof(MaglevBuiltins.MaybeGrowFastElements), Arg.T(n.Inputs[0]), Arg.I(n.Inputs[1]), n.Int0, n.Int1);
                _.CompareImmediate(Masm.Result, 0);
                _.Jump(Cond.Equal, Exit(n));
                Result(n);
                return;

            // ---- Operations
            case Opcode.TaggedEqual: { var test = Identical(n.Inputs[0], n.Inputs[1]); Materialize(Define(v), test); return; }
            case Opcode.ToBoolean: { var test = ToBoolean(n.Inputs[0]); Materialize(Define(v), test); return; }
            case Opcode.ToBooleanLogicalNot: { var test = ToBoolean(n.Inputs[0]); Negated(Define(v), test); return; }
            case Opcode.LogicalNot: { int a = Tagged(n.Inputs[0]), d = Define(v); _.CompareImmediate(a, (int)JSValue.True._v); SetBoolean(d, Cond.NotEqual); return; }
            case Opcode.TestUndetectable: Value(n, n.Int0 != 0 ? nameof(MaglevBuiltins.TestUndefinedOrNull) : nameof(MaglevBuiltins.TestUndetectable), Arg.T(n.Inputs[0])); return;
            case Opcode.TestTypeOf: Value(n, nameof(MaglevBuiltins.TestTypeOf), Arg.T(n.Inputs[0]), n.Int0); return;
            case Opcode.InlinedAllocation:
            {
                var a = (InlinedAllocation)n;
                if (Template(a.AllocatedMap, a.InitialFields) is { Ptr: not 0 } template && AllocateCopy(n, template)) return;
                if (a.InitialFields.Ptr != 0) { HeapArray<JSValue> array = a.InitialFields; _constants.Add(array.Ptr); Call(n, nameof(MaglevBuiltins.AllocateObjectLiteral), Constant(a.AllocatedMap), (int)array.Ptr); }
                else Call(n, Machine.AllocateStub, [Constant(a.AllocatedMap)]);
                Result(n);
                return;
            }
            case Opcode.FastNewObject:
                if (Template(System.Runtime.CompilerServices.Unsafe.BitCast<uint, Map>(Address(n.Obj0)), default) is { Ptr: not 0 } made && AllocateCopy(n, made)) return;
                Value(n, nameof(MaglevBuiltins.FastNewObject), (int)Address(n.Obj0)); return;
            case Opcode.HandleNoHeapWritesInterrupt: Interrupt(n); return;
            case Opcode.SetCurrentContext: { int a = Tagged(n.Inputs[0]); _.Store(Masm.Roots, MachineIsolate.kContext, a); return; }
            case Opcode.EnterInlinedFrame: { int a = Tagged(Context(n)); _.Store(Masm.Roots, MachineIsolate.kContext, a); return; }
            case Opcode.LeaveInlinedFrame: { int a = Tagged(n.Inputs[0]); _.Store(Masm.Roots, MachineIsolate.kContext, a); return; }
            case Opcode.LoadGeneratorField:
            {
                int g = Tagged(n.Inputs[0]), d = Define((ValueNode)n);
                _.LoadHeap(d, g, (GeneratorField)n.Int0 switch { GeneratorField.kContext => Layout.JSGeneratorObject_Context, GeneratorField.kInputOrDebugPos => Layout.JSGeneratorObject_InputOrDebugPos, _ => Layout.JSGeneratorObject_ContinuationValue });
                return;
            }
            case Opcode.StoreGeneratorContinuation:
            {
                int g = Tagged(n.Inputs[0]);
                if (IntOperand(n.Inputs[1]) is var (c, constant) && constant) _.StoreHeapImmediate(g, Layout.JSGeneratorObject_ContinuationValue, c); else _.StoreHeap(g, Layout.JSGeneratorObject_ContinuationValue, c);
                return;
            }
            case Opcode.GeneratorStore:
            {
                int g = Tagged(n.Inputs[0]), file = Temp();
                _.StoreHeap(g, Layout.JSGeneratorObject_Context, Tagged(n.Inputs[1]));
                _.StoreHeapImmediate(g, Layout.JSGeneratorObject_ContinuationValue, n.Int0);
                _.StoreHeapImmediate(g, Layout.JSGeneratorObject_InputOrDebugPos, (int)JSValue.FromInt(n.Int1)._v);
                _.LoadHeap(file, g, Layout.JSGeneratorObject_ParametersAndRegisters);
                _.LoadHeap(file, file, Layout.FixedArray__data);
                // (One value at a time: there can be more than registers.)
                uint locked = 1u << g, temps = 1u << file;
                for (int i = 2; i < n.Inputs.Length; i++)
                {
                    (_locked, _temps) = (locked, temps);
                    int offset = 8 + 4 * (i - 2);
                    if (n.Inputs[i].IsConstant) _.StoreHeapImmediate(file, offset, (int)Constant(n.Inputs[i].ConstantValue())); else _.StoreHeap(file, offset, Tagged(n.Inputs[i]));
                }
                return;
            }
            case Opcode.GeneratorRestoreRegister:
            {
                int g = Tagged(n.Inputs[0]), file = Temp(), d = Define((ValueNode)n);
                _.LoadHeap(file, g, Layout.JSGeneratorObject_ParametersAndRegisters);
                _.LoadHeap(file, file, Layout.FixedArray__data);
                _.LoadHeap(d, file, 8 + 4 * n.Int0);
                _.StoreHeapImmediate(file, 8 + 4 * n.Int0, 0);
                return;
            }
            case Opcode.CallBuiltin: CallBuiltin(n); return;
            case Opcode.CallKnownJSFunction: CallKnown(n); return;
            default: throw Unsupported("the node " + n.Opcode);
        }
    }

    void Register(ValueNode n, bool tagged) { if (!n.IsConstant) Register(n); }

    void Negated(int d, Action<Label, Label> test)
    {
        Label t = _.NewLabel(), f = _.NewLabel(), done = _.NewLabel();
        test(t, f);
        _.Bind(f);
        _.ImmediateKeepFlags(d, (int)JSValue.True._v);
        _.Jump(done);
        _.Bind(t);
        _.ImmediateKeepFlags(d, (int)JSValue.False._v);
        _.Bind(done);
    }

    /// <summary>A heap object that a node holds: a box of the translated engine, or the object.</summary>
    static uint AddressOf(object? o) => o switch { null => 0, JSValue v => v._v, HeapObject h => h.Ptr, _ => Ref.AddressOfBox(o) };
    uint Address(object? o) { uint p = AddressOf(o); if (p != 0) _constants.Add(p); return p; }
    static T Object<T>(object? o) where T : unmanaged { uint p = AddressOf(o); return *(T*)&p; }

    void InitialValue(ValueNode v)
    {
        int register = v.Int0;
        Val x = V(v);
        if (!info.IsOsr && register >= 0 && register == info.Toplevel.Bytecode.IncomingNewTargetOrGeneratorRegister.Index)
        {
            // (Calls that do not pass one leave it undefined.)
            if (x.LastUse >= 0) _.Load(Define(v), Masm.Roots, MachineIsolate.kIncoming);
            _.StoreImmediate(Masm.Roots, MachineIsolate.kIncoming, 0);
            return;
        }
        if (x.LastUse < 0) return;
        int slot = 0;
        if (register == InterpreterRuntime.kClosureOffset) slot = Loc.kFunction;
        else if (register == InterpreterRuntime.kContextOffset) { _.Load(Define(v), Masm.Roots, MachineIsolate.kContext); return; }
        else if (register < 0) slot = ParameterSlot(register);
        if (slot == 0 && info.IsOsr && register >= 0) slot = Loc.kArguments - (_formal + 1 + register);
        if (slot == 0) throw Unsupported("the initial value of register " + register);
        if (_writtenParameters.Contains(register)) { LoadLoc(Define(v), Loc.S(slot), false); return; }
        x.Slot = slot;
    }

    int ParameterSlot(int register)
    {
        for (int i = 0; i <= _formal; i++) if (Interpreter.Register.FromParameterIndex(i).Index == register) return Loc.kArguments - i;
        return 0;
    }

    Label _modulusSlow, _modulusDone;
    /// <summary>The remainder of a negative number, or with a divisor that is not positive: the helper.</summary>
    Label default_(int a, int b, int d, Label exit)
    {
        _modulusSlow = _.NewLabel(); _modulusDone = _.NewLabel();
        Label done = _modulusDone;
        uint save = InUse(d);
        HelperStub stub = Helper(nameof(MaglevBuiltins.Int32Modulus));
        Defer(_modulusSlow, () =>
        {
            SavedCall(save, stub, d, [Arg.R(a), Arg.R(b)]);
            _.Immediate64(Masm.Scratch, long.MinValue);
            _.Compare64(d, Masm.Scratch);
            _.Jump(Cond.Equal, exit);
            _.Jump(done);
        });
        return _modulusSlow;
    }

    void Overflowing(ValueNode v, Alu op)
    {
        int a = Int(v.Inputs[0]);
        (int b, bool constant) = IntOperand(v.Inputs[1]);
        int d = Define(v);
        Label exit = Exit(v);
        _.Op(op, d, a, b, constant);
        _.Jump(Cond.Overflow, exit);
    }

    void Simple(ValueNode v, Alu op)
    {
        int a = Int(v.Inputs[0]);
        (int b, bool constant) = IntOperand(v.Inputs[1]);
        _.Op(op, DefineOver(v), a, b, constant);
    }

    void ShiftNode(ValueNode v, Shift op)
    {
        int a = Int(v.Inputs[0]);
        if (v.Inputs[1].TryGetInt32Constant(out int by)) { _.Shift(op, DefineOver(v), a, by); return; }
        int b = Int(v.Inputs[1]);
        _.ShiftBy(op, Define(v), a, b);
    }

    void FloatNode(ValueNode v, FloatOp op)
    {
        int a = Float(v.Inputs[0]), b = Float(v.Inputs[1]);
        _.Float(op, DefineOver(v), a, b);
    }

    void OddballToFloat(int d, int a, NodeType allowed, Label exit)
    {
        Label heap = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        _.Test(a, 1);
        _.Jump(Cond.Zero, heap);
        _.Shift(Shift.Right, Masm.Scratch, a, 1);
        _.IntToFloat(d, Masm.Scratch);
        _.Bind(done);
        HelperStub check = Helper(allowed == NodeType.kNumberOrBoolean ? nameof(MaglevBuiltins.IsNumberOrBoolean) : nameof(MaglevBuiltins.IsNumberOrOddball)),
            convert = Helper(nameof(MaglevBuiltins.NumberOrOddballToFloat64));
        Defer(heap, () =>
        {
            SavedCall(save, check, Masm.Scratch, [Arg.R(a)]);
            _.CompareImmediate(Masm.Scratch, 0);
            _.Jump(Cond.Equal, exit);
            SavedCall(save, convert, d, [Arg.R(a)]);
            _.Jump(done);
        });
    }

    void CheckIsSmi(int a, Node n) { _.Test(a, 1); _.Jump(Cond.Zero, Exit(n)); }

    void CheckString(int a, Label exit)
    {
        _.Test(a, 1); _.Jump(Cond.NotZero, exit);
        _.CompareImmediate(a, 0); _.Jump(Cond.Equal, exit);
        _.LoadHeap16(Masm.Scratch, a, 0);
        _.Op(Alu.Sub, Masm.Scratch, Masm.Scratch, Layout.JSString__Type, true);
        _.CompareImmediate(Masm.Scratch, Layout.JSString__Last - Layout.JSString__Type);
        _.Jump(Cond.Above, exit);
    }

    void StringLength(int d, int a)
    {
        // (A ConsString's and a SlicedString's length are at the same offset.)
        Label done = _.NewLabel();
        _.LoadHeap16(Masm.Scratch, a, 0);
        _.LoadHeap(d, a, Layout.SeqString__length);
        _.CompareImmediate(Masm.Scratch, Layout.SeqString__Type);
        _.Jump(Cond.Equal, done);
        _.LoadHeap(d, a, Layout.ConsString__length);
        _.Bind(done);
    }

    void CharCodeAt(int d, int a, int i)
    {
        Label slow = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        _.LoadHeap16(Masm.Scratch, a, 0);
        _.CompareImmediate(Masm.Scratch, Layout.SeqString__Type);
        _.Jump(Cond.NotEqual, slow);
        _.LoadHeap(Masm.Scratch, a, Layout.SeqString__chars);
        _.CompareImmediate(Masm.Scratch, 0);            // (very long text is outside the heap)
        _.Jump(Cond.Equal, slow);
        _.ArrayAddress(Masm.Scratch, Masm.Scratch, kArrayData);
        _.LoadIndexed16(d, Masm.Scratch, i);
        _.Bind(done);
        HelperStub stub = Helper(nameof(MaglevBuiltins.StringCharCodeAt));
        Defer(slow, () =>
        {
            // A flattened ConsString, or a SlicedString (whose parent is flat).
            Label sliced = _.NewLabel(), call = _.NewLabel();
            _.CompareImmediate(Masm.Scratch, Layout.ConsString__Type);
            _.Jump(Cond.NotEqual, sliced);
            _.CompareHeap(a, Layout.ConsString__second, 0);
            _.Jump(Cond.NotEqual, call);
            _.LoadHeap(Masm.Scratch2, a, Layout.ConsString__first);
            FlatText(call);
            _.LoadIndexed16(d, Masm.Scratch, i);
            _.Jump(done);
            _.Bind(sliced);
            _.CompareImmediate(Masm.Scratch, Layout.SlicedString__Type);
            _.Jump(Cond.NotEqual, call);
            _.LoadHeap(Masm.Scratch2, a, Layout.SlicedString__parent);
            FlatText(call);
            _.LoadHeap(Masm.Scratch2, a, Layout.SlicedString__offset);
            _.AddAddress16(Masm.Scratch, Masm.Scratch2);
            _.LoadIndexed16(d, Masm.Scratch, i);
            _.Jump(done);
            _.Bind(call);
            SavedCall(save, stub, d, [Arg.R(a), Arg.R(i)]);
            _.Jump(done);
        });
    }

    /// <summary>The address of the characters of a string in the second scratch register, in the first one.</summary>
    void FlatText(Label call)
    {
        _.LoadHeap16(Masm.Scratch, Masm.Scratch2, 0);
        _.CompareImmediate(Masm.Scratch, Layout.SeqString__Type);
        _.Jump(Cond.NotEqual, call);
        _.LoadHeap(Masm.Scratch, Masm.Scratch2, Layout.SeqString__chars);
        _.CompareImmediate(Masm.Scratch, 0);
        _.Jump(Cond.Equal, call);
        _.ArrayAddress(Masm.Scratch, Masm.Scratch, kArrayData);
    }

    void CheckMaps(Node n)
    {
        var maps = (HeapArray<Map>)n.Obj0!;
        int a = Tagged(n.Inputs[0]), m = maps.Length > 1 ? Temp() : Masm.Scratch;
        Label exit = Exit(n), fail = _.NewLabel(), ok = _.NewLabel();
        bool migrate = false;
        foreach (Map map in maps) migrate |= map.IsMigrationTarget;
        bool migrateAndDeopt = !migrate && n.Int1 == 1;
        uint save = InUse(-1);
        if (!IsKnownReceiver(n)) CheckReceiver(a, exit);
        if (maps.Length == 1) _.CompareHeap(a, Layout.JSReceiver_Map, Constant(maps[0]));
        else
        {
            _.LoadHeap(m, a, Layout.JSReceiver_Map);
            for (int i = 0; i < maps.Length; i++)
            {
                _.CompareImmediate(m, Constant(maps[i]));
                if (i < maps.Length - 1) _.Jump(Cond.Equal, ok);
            }
        }
        _.Jump(Cond.NotEqual, migrate || migrateAndDeopt ? fail : exit);
        _.Bind(ok);
        if (migrate)
        {
            _constants.Add(maps.Ptr);
            HelperStub stub = Helper(nameof(MaglevBuiltins.MigrateAndCheckMaps));
            Defer(fail, () => { SavedCall(save, stub, Masm.Scratch, [Arg.R(a), (int)maps.Ptr], n); _.CompareImmediate(Masm.Scratch, 0); _.Jump(Cond.Equal, exit); _.Jump(ok); });
        }
        else if (migrateAndDeopt)
        {
            HelperStub stub = Helper(nameof(MaglevBuiltins.TryMigrateInstanceAndMarkMapAsMigrationTarget));
            Defer(fail, () => { SavedCall(save, stub, -1, [Arg.R(a)], n); _.Jump(exit); });
        }
    }

    void TransitionKind(Node n, object sources)
    {
        int a = Tagged(n.Inputs[0]), m = Temp();
        Label done = _.NewLabel(), transition = _.NewLabel();
        uint save = InUse(-1);
        int target = (int)Address(n.Obj0);
        if (!IsKnownReceiver(n)) CheckReceiver(a, done);
        _.LoadHeap(m, a, Layout.JSReceiver_Map);
        foreach (Map map in (HeapArray<Map>)sources) { _.CompareImmediate(m, Constant(map)); _.Jump(Cond.Equal, transition); }
        _.Bind(done);
        HelperStub stub = Helper(nameof(MaglevBuiltins.TransitionElementsKind));
        Defer(transition, () => { SavedCall(save, stub, -1, [Arg.R(a), target], n); _.Jump(done); });
    }

    /// <summary>The length of a typed array; the slow path makes it ready for the fast one (JSTypedArray.CountCodeAccess).</summary>
    void TypedArrayLength(int d, int a)
    {
        Label slow = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        _.LoadHeap(Masm.Scratch, a, Layout.JSTypedArray_CodeLength);
        _.Op(Alu.Sub, Masm.Scratch, Masm.Scratch, 1, true);
        _.Jump(Cond.Less, slow);
        _.Move(d, Masm.Scratch);
        _.Bind(done);
        HelperStub stub = Helper(nameof(MaglevBuiltins.TypedArrayLengthForCode));
        Defer(slow, () => { SavedCall(save, stub, d, [Arg.R(a)]); _.Jump(done); });
    }

    /// <summary>The place of an element whose index is in bounds. (Without an address, as of a resizable buffer: to the slow path.)</summary>
    Operand TypedElement(int a, int i, int size, Label slow)
    {
        _.LoadHeap64(Masm.Scratch, a, Layout.JSTypedArray_DataAddress);
        _.Test64(Masm.Scratch);
        _.Jump(Cond.Equal, slow);
        return new Operand(Masm.R(Masm.Scratch), 0, Masm.R(i), (ScaleFactor)System.Numerics.BitOperations.Log2((uint)size));
    }

    void LoadTyped(Node n, ValueNode v)
    {
        var kind = (ElementsKind)n.Int0;
        HelperStub stub = Helper(MaglevCodeGenerator.TypedLoadHelper(kind));
        int a = Tagged(n.Inputs[0]), i = Int(n.Inputs[1]), d = Define(v);
        Label slow = _.NewLabel(), done = _.NewLabel();
        uint save = InUse(d);
        Operand at = TypedElement(a, i, ElementsKinds.ElementsKindToByteSize(kind), slow);
        switch (kind)
        {
            case ElementsKind.INT8_ELEMENTS: _.A.Movsxbl(Masm.R(d), at); break;
            case ElementsKind.UINT8_ELEMENTS or ElementsKind.UINT8_CLAMPED_ELEMENTS: _.A.Movzxbl(Masm.R(d), at); break;
            case ElementsKind.INT16_ELEMENTS: _.A.Movsxwl(Masm.R(d), at); break;
            case ElementsKind.UINT16_ELEMENTS: _.A.Movzxwl(Masm.R(d), at); break;
            case ElementsKind.FLOAT32_ELEMENTS: _.A.Movss(Masm.X(d), at); _.A.Cvtss2sd(Masm.X(d), Masm.X(d)); break;
            case ElementsKind.FLOAT64_ELEMENTS: _.A.Movsd(Masm.X(d), at); break;
            default: _.A.Movl(Masm.R(d), at); break;
        }
        _.Bind(done);
        Defer(slow, () => { SavedCall(save, stub, d, [Arg.R(a), Arg.R(i)]); _.Jump(done); });
    }

    void StoreTyped(Node n)
    {
        var kind = (ElementsKind)n.Int0;
        ValueNode stored = n.Inputs[2];
        bool isFloat = stored.Representation is Rep.kFloat64 or Rep.kHoleyFloat64 || stored.IsConstant && !stored.TryGetInt32Constant(out int _);
        bool asFloat = kind is ElementsKind.FLOAT32_ELEMENTS or ElementsKind.FLOAT64_ELEMENTS || kind == ElementsKind.UINT8_CLAMPED_ELEMENTS && isFloat;
        HelperStub stub = Helper(MaglevCodeGenerator.TypedStoreHelper(kind, isFloat));
        int a = Tagged(n.Inputs[0]), i = Int(n.Inputs[1]), s = asFloat ? Float(stored) : Int(stored);
        // (All registers now: what taking one spills has to be on every path.)
        int clamped = kind == ElementsKind.UINT8_CLAMPED_ELEMENTS && !asFloat ? Temp() : -1;
        Label slow = _.NewLabel(), done = _.NewLabel();
        if (n.Int1 != 0)
        {
            // An index outside is ignored.
            int length = Temp();
            TypedArrayLength(length, a);
            _.Compare(i, length);
            _.Jump(Cond.AboveEqual, done);
        }
        if (kind == ElementsKind.UINT8_CLAMPED_ELEMENTS)
        {
            if (asFloat) { uint all = InUse(-1); SavedCall(all, stub, -1, [Arg.R(a), Arg.R(i), Arg.R(s)]); _.Bind(done); return; }
            Label outside = _.NewLabel(), inside = _.NewLabel();
            _.Move(clamped, s);
            _.CompareImmediate(clamped, 255);
            _.Jump(Cond.Above, outside);
            _.Bind(inside);
            Defer(outside, () =>
            {
                Label negative = _.NewLabel();
                _.CompareImmediate(clamped, 0);
                _.ImmediateKeepFlags(clamped, 0);
                _.Jump(Cond.Less, negative);
                _.Immediate(clamped, 255);
                _.Bind(negative);
                _.Jump(inside);
            });
            s = clamped;
        }
        uint save = InUse(-1);
        Operand at = TypedElement(a, i, ElementsKinds.ElementsKindToByteSize(kind), slow);
        switch (kind)
        {
            case ElementsKind.INT8_ELEMENTS or ElementsKind.UINT8_ELEMENTS or ElementsKind.UINT8_CLAMPED_ELEMENTS: _.A.Movb(at, Masm.R(s)); break;
            case ElementsKind.INT16_ELEMENTS or ElementsKind.UINT16_ELEMENTS: _.A.Movw(at, Masm.R(s)); break;
            case ElementsKind.FLOAT32_ELEMENTS: _.A.Cvtsd2ss(Masm.X(Masm.FloatScratch), Masm.X(s)); _.A.Movss(at, Masm.X(Masm.FloatScratch)); break;
            case ElementsKind.FLOAT64_ELEMENTS: _.A.Movsd(at, Masm.X(s)); break;
            default: _.A.Movl(at, Masm.R(s)); break;
        }
        _.Bind(done);
        Defer(slow, () => { SavedCall(save, stub, -1, [Arg.R(a), Arg.R(i), Arg.R(s)]); _.Jump(done); });
    }

    void Interrupt(Node n)
    {
        Label slow = _.NewLabel(), done = _.NewLabel();
        if (n.Int0 == 1)
        {
            // A loop without calls: an interrupt that cannot wait leaves the code.
            Label exit = Exit(n);
            uint save = InUse(-1);
            _.Immediate64(Masm.Scratch, (long)_interrupts);
            _.CompareMemory(Masm.Scratch, 0, 0);
            _.Jump(Cond.NotEqual, slow);
            _.Bind(done);
            HelperStub stub = Helper(nameof(MaglevBuiltins.HasUndeferrableInterrupts));
            Defer(slow, () => { SavedCall(save, stub, Masm.Scratch, [], n); _.CompareImmediate(Masm.Scratch, 0); _.Jump(Cond.NotEqual, exit); _.Jump(done); });
            return;
        }
        uint used = InUse(-1);
        _.Immediate64(Masm.Scratch, (long)_interrupts);
        _.CompareMemory(Masm.Scratch, 0, 0);
        _.Jump(Cond.NotEqual, slow);
        _.Bind(done);
        HelperStub handle = Helper(nameof(MaglevBuiltins.HandleInterruptsSlow));
        Label thrown = ThrowTarget(n);
        Defer(slow, () => { SavedCall(used, handle, -1, [], n); _.CompareMemory(Masm.Roots, MachineIsolate.kPending, 0); _.Jump(Cond.NotEqual, thrown); _.Jump(done); });
    }

    // ---- Calls -------------------------------------------------------------------------------------------------

    void CallBuiltin(Node n)
    {
        var c = (CallBuiltinInfo)n.Obj0!;
        if (c.Method.Name == nameof(MaglevBuiltins.CreateInlinedArguments)) { InlinedArguments(n, c); LazyDeopt(n); return; }
        if (Array.Exists(c.Args, static a => a.Kind == BuiltinArgKind.State)) { FrameBuiltin(n, c); LazyDeopt(n); return; }
        HelperStub stub = Machine.WithLoads(c.Method, Helpers.Find(c.Method));
        if (stub.Address == 0) throw Unsupported("the builtin " + c.Name);
        int stores = n.Inputs.Length - c.RegisterStores.Length;
        if (Array.Exists(c.RegisterStores, static r => r.Register.Index >= 0))
        {
            int at = Temp();
            WindowAddress(at, n, 0);
            for (int i = 0; i < c.RegisterStores.Length; i++)
            {
                uint temps = _temps, locked = _locked;
                int offset = 4 * c.RegisterStores[i].Register.Index;
                if (offset < 0) continue;
                ValueNode x = n.Inputs[stores + i];
                if (x.IsConstant) _.StoreImmediate(at, offset, (int)Constant(x.ConstantValue()));
                else _.Store(at, offset, Tagged(x));
                (_temps, _locked) = (temps, locked);
            }
            _temps = _locked = 0;
        }
        if (ParameterList(n) is < 0 and int list)
            for (int i = 0; i < c.RegisterStores.Length; i++)
            {
                int register = c.RegisterStores[i].Register.Index;
                if (register >= 0 || register < list) continue;
                int at = Temp();
                ValueNode x = n.Inputs[stores + i];
                int value = x.IsConstant ? -1 : Tagged(x);
                WindowAddress(at, n, register);
                if (x.IsConstant) _.StoreImmediate(at, 0, (int)Constant(x.ConstantValue())); else _.Store(at, 0, value);
                _temps = _locked = 0;
            }
        for (int i = 0; i < c.RegisterStores.Length; i++)
        {
            int register = c.RegisterStores[i].Register.Index;
            if (register >= 0 || !_writtenParameters.Contains(register) || n.Unit is { IsInline: true }) continue;
            ValueNode x = n.Inputs[stores + i];
            int offset = Loc.OffsetOf(ParameterSlot(register));
            if (x.IsConstant) _.StoreImmediate64(Masm.FramePointer, offset, (int)Constant(x.ConstantValue())); else _.Store64(Masm.FramePointer, offset, Tagged(x));
            _temps = _locked = 0;
        }
        if (TryArrayLiteral(n, c)) return;
        if (TryCallAny(n, c)) { LazyDeopt(n); return; }
        ParameterInfo[] parameters = c.Method.GetParameters();
        var args = new List<Arg>();
        for (int i = 0; i < c.Args.Length; i++)
        {
            BuiltinArg a = c.Args[i];
            Type type = parameters[i].ParameterType;
            switch (a.Kind)
            {
                case BuiltinArgKind.Isolate: break;
                case BuiltinArgKind.Input:
                {
                    ValueNode x = n.Inputs[a.Index];
                    args.Add(type == typeof(int) || type == typeof(uint) ? Arg.I(x) : type == typeof(double) ? Arg.F(x) : Arg.T(x));
                    break;
                }
                case BuiltinArgKind.Int: args.Add(a.Index); break;
                case BuiltinArgKind.Bool: args.Add(a.Index != 0 ? 1 : 0); break;
                case BuiltinArgKind.Constant:
                    if (type.IsValueType) args.Add((int)Address(a.Object)); else args.Add(Machine.IndexOf(a.Object, State));
                    break;
                case BuiltinArgKind.RegisterIndex: args.Add(new Arg(ArgKind.RegisterIndex, a.Index, At: n)); break;
                case BuiltinArgKind.RegisterRef: args.Add(new Arg(ArgKind.RegisterRef, a.Index, At: n)); break;
                case BuiltinArgKind.FeedbackByteRef: args.Add(new Arg(ArgKind.Address, (long)FeedbackByte(n, a.Index))); break;
                case BuiltinArgKind.Closure:
                    if (n.Unit is { Function: { Ptr: not 0 } f }) args.Add(Constant(f));
                    else if (n.Unit is { IsInline: true }) args.Add(Arg.T(n.Unit.Closure!));
                    else { _.Load(Masm.Scratch, Masm.FramePointer, MachineFrame.kFunction); int t = Temp(); _.Move(t, Masm.Scratch); args.Add(Arg.R(t)); }
                    break;
                default: throw Unsupported($"the builtin {c.Name} with its frame");
            }
        }
        Call(n, stub, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(args));
        if (c.DeoptIfFalse) { _.CompareImmediate(Masm.Result, 0); _.Jump(Cond.Equal, Exit(n)); }
        else Result(n);
        LazyDeopt(n);
    }

    /// <summary>The arguments object of an inlined function: its arguments are passed on the stack.</summary>
    void InlinedArguments(Node n, CallBuiltinInfo c)
    {
        MaglevCompilationUnit unit = n.Unit!;
        // (The entry's inputs: the receiver, the arguments, the context, the closure, maybe new.target.)
        ValueNode[] inputs = unit.EntryNode!.Inputs;
        int argc = unit.Argc, parameters = unit.ParameterCount - 1, at = Masm.InlinedArgumentsOffset;
        // (The parameters' current values: a parameter may have been assigned.)
        for (int i = 0; i < argc; i++)
        {
            ValueNode x = i < parameters ? n.Inputs[n.Inputs.Length - c.RegisterStores.Length + i] : inputs[1 + i];
            if (x.IsConstant) _.StoreImmediate64(Masm.StackPointer, at + 8 * i, (int)Constant(x.ConstantValue()));
            else { int r = Tagged(x); _.Store64(Masm.StackPointer, at + 8 * i, r); }
            _temps = _locked = 0;
        }
        _outgoing = Math.Max(_outgoing, at + 8 * argc);
        Arg closure = unit.Function.Ptr != 0 ? Constant(unit.Function) : Arg.T(unit.Closure!);
        Call(n, Machine.CreateInlinedArgumentsStub, [Arg.R(Masm.StackPointer), argc, closure, c.Args[3].Index]);
        Result(n);
    }

    /// <summary>Builtins that read the arguments in the frame.</summary>
    void FrameBuiltin(Node n, CallBuiltinInfo c)
    {
        if (n.Unit is { IsInline: true }) throw Unsupported($"the builtin {c.Name} of an inlined function");
        Arg frame = Arg.R(Masm.FramePointer);
        switch (c.Method.Name)
        {
            case nameof(Baseline.BaselineBuiltins.CreateMappedArguments): Call(n, Machine.CreateArgumentsStub, [frame, 0, Arg.T(n.Inputs[0])]); break;
            case nameof(Baseline.BaselineBuiltins.CreateUnmappedArguments): Call(n, Machine.CreateArgumentsStub, [frame, 1, 0]); break;
            case nameof(Baseline.BaselineBuiltins.CreateRestParameter): Call(n, Machine.CreateArgumentsStub, [frame, 2, 0]); break;
            case nameof(MaglevBuiltins.CallForwardArguments):
                if (IsElidedArguments(n.Inputs[2])) { CallStub(n, Machine.ForwardStub, n.Inputs[0], 0, n.Inputs[1]); return; }
                Call(n, Machine.ForwardArgumentsStub, [frame, Arg.T(n.Inputs[0]), Arg.T(n.Inputs[1]), IsElidedArguments(n.Inputs[2]) ? 0 : Arg.T(n.Inputs[2])]);
                break;
            case nameof(Baseline.BaselineBuiltins.ConstructForwardAllArgs):
                Call(n, Machine.ConstructForwardAllArgsStub, [frame, (int)Address(c.Args[2].Object), c.Args[3].Index, Arg.T(n.Inputs[0]), Arg.T(n.Inputs[1])]);
                break;
            default: throw Unsupported("the builtin " + c.Name);
        }
        Result(n);
    }

    static nint FeedbackByte(Node n, int index)
    {
        byte[] bytes = n.Unit!.Bytecode.Bytecodes;
        lock (s_pinned)
        {
            if (!s_pinned.TryGetValue(bytes, out nint address))
                s_pinned[bytes] = address = System.Runtime.InteropServices.GCHandle.Alloc(bytes, System.Runtime.InteropServices.GCHandleType.Pinned).AddrOfPinnedObject();
            return address + index;
        }
    }
    static readonly Dictionary<byte[], nint> s_pinned = new(ReferenceEqualityComparer.Instance);

    /// <summary>Leaves the code after a call that invalidated it.</summary>
    void LazyDeopt(Node n)
    {
        if (n.LazyDeoptInfo is not { } lazy) return;
        _.Immediate64(Masm.Scratch, (long)_machine.Invalid);
        _.CompareMemory(Masm.Scratch, 0, 0);
        _.Jump(Cond.NotEqual, Exit(lazy, n as ValueNode));
    }

    void CallKnown(Node n)
    {
        var c = (KnownCallInfo)n.Obj0!;
        int count = 1 + c.FormalCount;
        _outgoing = Math.Max(_outgoing, 8 * (count + 1));
        int receiver;
        if (c.CheckReceiver)
        {
            int a = Tagged(n.Inputs[0]), t = Temp();
            int target = c.Target.Ptr != 0 ? Constant(c.Target) : 0;
            int function = c.Target.Ptr == 0 ? Tagged(n.Inputs[c.TargetInput]) : -1;
            Label convert = _.NewLabel(), done = _.NewLabel();
            uint save = InUse(t);
            _.Move(t, a);
            CheckReceiver(a, convert);
            _.Bind(done);
            HelperStub stub = Helpers.Find(typeof(MaglevCalls).GetMethod(nameof(MaglevCalls.SloppyReceiver))!);
            Defer(convert, () => { SavedCall(save, stub, t, [function >= 0 ? Arg.R(function) : target, Arg.R(a)], n); _.Jump(done); });
            receiver = t;
        }
        else receiver = -1;
        ValueNode passed = c.HasConvertedReceiver ? n.Inputs[c.ConvertedReceiverInput] : n.Inputs[0];
        if (receiver >= 0) _.Store64(Masm.StackPointer, 0, receiver); else Outgoing(0, passed);
        _temps = _locked = 0;
        for (int i = 0; i < c.FormalCount; i++)
        {
            if (i < c.Argc) Outgoing(i + 1, n.Inputs[1 + i]); else _.StoreImmediate64(Masm.StackPointer, 8 * (i + 1), 0);
            _temps = _locked = 0;
        }
        if (c.Target.Ptr != 0) _.Immediate(Masm.CallFunction, Constant(c.Target));
        else
        {
            Loc at = n.Inputs[c.TargetInput].IsConstant ? Loc.C(Constant(n.Inputs[c.TargetInput].ConstantValue())) : LocOf(V(n.Inputs[c.TargetInput]));
            if (at.Kind == Loc.Kinds.Constant) _.Immediate(Masm.CallFunction, at.Index); else LoadLoc(Masm.CallFunction, at, false);
        }
        for (int r = 0; r < 32; r++) if (_regs[r] is { } v && v.LastUse > _pos) Need(v);
        _.Immediate(Masm.CallArgc, c.Argc);
        Site(n);
        Constant(c.Vector);
        _.CallCell((nint)Machine.CellOf(c.Vector));
        _temps = _locked = 0;
        for (int r = 0; r < 32; r++) Drop(r);
        CheckThrow(n);
        Result(n);
        LazyDeopt(n);
    }

    void Outgoing(int i, ValueNode x)
    {
        if (x.IsConstant) _.StoreImmediate64(Masm.StackPointer, 8 * i, (int)Constant(x.ConstantValue()));
        else _.Store64(Masm.StackPointer, 8 * i, Tagged(x));
    }

    // ---- Control -----------------------------------------------------------------------------------------------

    void EmitControl(BasicBlock b, ControlNode c)
    {
        switch (c.Opcode)
        {
            case Opcode.Jump:
            case Opcode.JumpLoop: JumpTo(b, c.Target!); return;
            case Opcode.Return:
            {
                ValueNode x = c.Inputs[0];
                if (x.IsConstant) _.Immediate(Masm.Result, (int)Constant(x.ConstantValue())); else _.Move(Masm.Result, Tagged(x));
                _.Jump(_epilogue);
                return;
            }
            case Opcode.Deopt:
                if (c.EagerDeoptInfo is null) _.Trap(); else _.Jump(Exit(c));
                return;
            case Opcode.Switch:
            {
                // (Few cases: a comparison for each.)
                int x = Int(c.Inputs[0]);
                BasicBlock?[] targets = c.Targets!;
                int cases = c.Int1 == 1 ? targets.Length : targets.Length - 1;
                var edges = new List<(Label, Action, BasicBlock)>();
                for (int i = 0; i < cases; i++)
                {
                    Action? moves = Edge(b, targets[i]!);
                    Label at = moves is not null ? _.NewLabel() : _info[targets[i]!].Label;
                    if (moves is not null) edges.Add((at, moves, targets[i]!));
                    _.CompareImmediate(x, c.Int0 + i);
                    _.Jump(Cond.Equal, at);
                }
                if (c.Int1 == 1) _.Trap(); else { Edge(b, targets[^1]!)?.Invoke(); _.Jump(_info[targets[^1]!].Label); }
                foreach (var (at, moves, target) in edges) { _.Bind(at); moves(); _.Jump(_info[target].Label); }
                return;
            }
            case Opcode.BranchIfInt32Compare:
                CompareInts(c);
                if (c.Unsigned && c.Operation != CompareOperation.kLessThan) throw Unsupported("an unsigned comparison");
                Branch(b, c.Unsigned ? Cond.Below : IntCondition(c.Operation), c.Target!, c.FalseTarget!);
                return;
            case Opcode.BranchIfFloat64Compare:
            {
                int x = Float(c.Inputs[0]), y = Float(c.Inputs[1]);
                // (Moves of other edges come after the comparison, and leave its flags alone.)
                Cond cond = FloatCompare(c.Operation, x, y);
                Branch(b, cond, c.Target!, c.FalseTarget!, falseIfUnordered: cond == Cond.Equal);
                return;
            }
            case Opcode.BranchIfInt32ToBooleanTrue: _.CompareImmediate(Int(c.Inputs[0]), 0); Branch(b, Cond.NotEqual, c.Target!, c.FalseTarget!); return;
            case Opcode.BranchIfBit: _.CompareImmediate(Register(c.Inputs[0]), 0); Branch(b, Cond.NotEqual, c.Target!, c.FalseTarget!); return;
            case Opcode.BranchIfFloat64ToBooleanTrue:
            {
                int x = Float(c.Inputs[0]);
                _.FloatImmediate(Masm.FloatScratch2, 0);
                _.FloatCompare(x, Masm.FloatScratch2);          // (a NaN compares equal: false)
                Branch(b, Cond.NotEqual, c.Target!, c.FalseTarget!);
                return;
            }
            case Opcode.BranchIfRootConstant:
                _.CompareImmediate(Tagged(c.Inputs[0]), (int)ValueNode.RootValue((RootIndex)c.Int1)._v);
                Branch(b, Cond.Equal, c.Target!, c.FalseTarget!);
                return;
            case Opcode.BranchIfUndefinedOrNull:
            {
                int x = Tagged(c.Inputs[0]);
                Branch(b, c.Target!, c.FalseTarget!, (t, f) =>
                {
                    _.CompareImmediate(x, 0); _.Jump(Cond.Equal, t);
                    _.CompareImmediate(x, (int)JSValue.Null._v); _.Jump(Cond.Equal, t);
                    if (!ReferenceEquals(c.FalseTarget, _next)) _.Jump(f);
                });
                return;
            }
            case Opcode.BranchIfJSReceiver:
            {
                int x = Tagged(c.Inputs[0]);
                Branch(b, c.Target!, c.FalseTarget!, (t, f) => { CheckReceiver(x, f); _.Jump(t); });
                return;
            }
            case Opcode.BranchIfReferenceEqual:
                Branch(b, c.Target!, c.FalseTarget!, Identical(c.Inputs[0], c.Inputs[1]));
                return;
            case Opcode.BranchIfToBooleanTrue:
                Branch(b, c.Target!, c.FalseTarget!, ToBoolean(c.Inputs[0]));
                return;
            default: throw Unsupported("the control node " + c.Opcode);
        }
    }
}
