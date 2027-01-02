// The WebAssembly compiler of the native engine: one pass from wire bytes to machine code, as Liftoff
// (src/wasm/baseline/liftoff-compiler.cc, liftoff-assembler.cc), whose value stack it keeps: an entry is a
// constant, a local, a register or its own stack slot. Two things are more than Liftoff does, since there is no TurboFan
// after it: the locals that the function uses most, weighted by loops, have registers of their own, which
// calls preserve, and a comparison goes to the branch or select after it in the flags.
//
// Not compiled (the interpreter runs the function): references and vectors as values, exception handlers and throws, tail calls,
// shared, 64-bit and second memories. Instructions on numbers without code of their own run through the
// interpreter's code for them (WasmHelper.Execute).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Codegen.X64;
using V8Sharp.Objects;
using V8Sharp.Wasm;
using Wacs.Core.Instructions;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using Reg = V8Sharp.Codegen.X64.Register;
using AsmJsCode = Wacs.Core.OpCodes.AsmJsCode;
using ShiftKind = V8Sharp.Codegen.X64.Assembler.ShiftKind;
using ArmAssembler = V8Sharp.Codegen.Arm64.Assembler;
using Label = V8Sharp.Codegen.X64.Label;

namespace V8Sharp.Machine.Wasm;

sealed class WasmBailout(string reason) : Exception(reason);

sealed unsafe class WasmCompiler
{
    enum At : byte { Constant, Local, Register, Slot, Flags }

    struct Item
    {
        public WasmKind Kind;
        public At At;
        /// <summary>The constant's bits, the local, the register, or the condition.</summary>
        public long V;
    }

    enum ControlKind : byte { Block, Loop, If, Else, Function }

    sealed class Control
    {
        public ControlKind Kind;
        public WasmKind[] Params = [], Results = [];
        /// <summary>The height of the value stack below the parameters.</summary>
        public int Height;
        public Label Label, Else;
        public bool Used;
        /// <summary>What a branch to it takes along.</summary>
        public WasmKind[] Carried => Kind == ControlKind.Loop ? Params : Results;
    }

    /// <summary>Registers for values on the stack; the rest hold locals.</summary>
    static readonly int[] s_ints = [0, 1, 2, 9], s_floats = [16, 17, 18, 19, 20, 21];
    static readonly int[] s_localInts = [3, 12, 15, 6, 7, 8], s_localFloats = [22, 23, 24, 25, 26, 27, 28, 29];
    const int S = Masm.Scratch, S2 = Masm.Scratch2, F = Masm.FloatScratch, F2 = Masm.FloatScratch2;
    const int kPc = -16;
    const WasmKind I = WasmKind.I32, L = WasmKind.I64, Fl = WasmKind.F32, D = WasmKind.F64;

    readonly MachineWasmModule _m;
    readonly MachineWasmFunction _f;
    readonly byte[] _bytes;
    readonly uint[] _offsets;
    readonly InstructionBase[] _instructions;
    readonly Masm _ = new();
    readonly Assembler A;
    readonly List<Control> _control = [];
    readonly List<Action> _cold = [];
    readonly Dictionary<(int, int), Label> _traps = [];
    Item[] _stack = new Item[32];
    int _height, _maxHeight, _maxOut;
    /// <summary>Which stack entry is in a register, or -1; whether the current instruction uses it.</summary>
    readonly int[] _holder = new int[32];
    uint _busy;
    WasmKind[] _locals = [];
    int[] _localRegister = [], _localOffset = [];
    int _firstSlot;
    int _pos, _index;
    bool _reachable = true;
    Label _return;

    WasmCompiler(MachineWasmModule module, MachineWasmFunction function, bool longJumps)
    {
        _m = module;
        _f = function;
        _bytes = module.WireBytes;
        _offsets = function.Function.Definition.InstructionOffsets;
        _instructions = [.. function.Function.Body.Instructions.Flatten()];
        A = _.A;
        A.LongJumps = longJumps;
        Array.Fill(_holder, -1);
    }

    /// <summary>The function's code, or null and why not.</summary>
    public static byte[]? Compile(MachineWasmModule module, MachineWasmFunction function, out string? reason)
    {
        reason = null;
        try
        {
            try { return new WasmCompiler(module, function, false).Run(); }
            catch (JumpTooFarException) { return new WasmCompiler(module, function, true).Run(); }
        }
        catch (Exception e) when (e is WasmBailout or JumpTooFarException) { reason = e.Message; return null; }
    }

    static WasmBailout Unsupported(string what) => new(what);
    static bool IsFloat(WasmKind k) => k is WasmKind.F32 or WasmKind.F64;
    static void Check(WasmKind[] kinds) { foreach (WasmKind k in kinds) if (k > WasmKind.F64) throw Unsupported("a value that is no number"); }

    // ---- Decoding ------------------------------------------------------------------------------------------------

    byte ReadU8() => _bytes[_pos++];
    uint ReadU32() => (uint)ReadUnsigned();
    ulong ReadUnsigned()
    {
        ulong result = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte b = _bytes[_pos++];
            result |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return result;
        }
    }
    long ReadSigned()
    {
        long result = 0;
        int shift = 0;
        byte b;
        do { b = _bytes[_pos++]; result |= (long)(b & 0x7f) << shift; shift += 7; } while ((b & 0x80) != 0);
        if (shift < 64 && (b & 0x40) != 0) result |= -1L << shift;
        return result;
    }

    (WasmKind[] Params, WasmKind[] Results) ReadBlockType()
    {
        byte b = _bytes[_pos];
        if (b == 0x40) { _pos++; return ([], []); }
        if (b is >= 0x7c and <= 0x7f) { _pos++; return ([], [(WasmKind)(0x7f - b)]); }
        if (b is > 0x40 and < 0x80) throw Unsupported("a block with a result that is no number");
        var type = TypeAt((uint)ReadSigned());
        return (type.Params, type.Results);
    }

    (WasmKind[] Params, WasmKind[] Results) TypeAt(uint index)
    {
        var type = (FunctionType)_m.Module.Types[(TypeIdx)index].Expansion;
        (WasmKind[] Params, WasmKind[] Results) t = (WasmKinds.Of(type.ParameterTypes.Types), WasmKinds.Of(type.ResultType.Types));
        Check(t.Params); Check(t.Results);
        return t;
    }

    // ---- The function ----------------------------------------------------------------------------------------------

    byte[] Run()
    {
        Check(_f.Params); Check(_f.Results);
        WasmKind[] declared = WasmKinds.Of(_f.Function.Locals);
        Check(declared);
        _locals = [.. _f.Params, .. declared];
        if (_locals.Length > 4000) throw Unsupported("too many locals");
        if (_m.Memory is { } memory && (memory.Type.Limits.Shared || memory.Type.Limits.AddressType == AddrType.I64)) throw Unsupported("a shared or 64-bit memory");
        foreach (TableInstance t in _m.Tables) if (t.Type.Limits.AddressType == AddrType.I64) throw Unsupported("a 64-bit table");

        AssignLocals();
        _return = _.NewLabel();
        _.Enter();
        int frame = _.ReserveFrame();
        Label overflow = _.NewLabel();
        _.CompareMemory64(Masm.StackPointer, Masm.Roots, WasmBlock.kStackLimit);
        _.Jump(Cond.Below, overflow);
        int address = _m.Addresses[_f.Index].Value;
        _cold.Add(() => { _.Bind(overflow); Helper(WasmHelper.StackOverflow, address); });
        _.StoreImmediate64(Masm.FramePointer, -8, address);
        int save = kPc;
        var saves = new List<(int Register, int Offset)>();
        foreach (int r in _localRegister) if (r >= 0) saves.Add((r, save -= 8));
        foreach (var (r, at) in saves) _.Store64(Masm.FramePointer, at, r);
        int end = save, memoryLocals = 0;
        for (int i = 0; i < _locals.Length; i++)
        {
            if (i < _f.Params.Length) { _localOffset[i] = 16 + 8 * i; continue; }
            if (_localRegister[i] < 0) { _localOffset[i] = save -= 8; memoryLocals++; }
        }
        if (memoryLocals > 0) _.Clear(Masm.FramePointer, save, end);
        for (int i = 0; i < _locals.Length; i++)
        {
            int r = _localRegister[i];
            if (r < 0) continue;
            if (i < _f.Params.Length) LoadSlot(_locals[i], r, _localOffset[i]);
            else if (r >= 16) A.Xorpd(Masm.X(r), Masm.X(r));
            else _.Immediate(r, 0);
        }
        _firstSlot = save - 8;

        _control.Add(new Control { Kind = ControlKind.Function, Results = _f.Results, Label = _return });
        for (_index = 0; _control.Count > 0; _index++)
        {
            if (_index >= _offsets.Length) throw Unsupported("the positions of the instructions");
            _pos = (int)_offsets[_index];
            Instruction();
            _busy = 0;
        }

        _.Bind(_return);
        foreach (var (r, at) in saves) _.Load64(r, Masm.FramePointer, at);
        _.Leave();
        for (int i = 0; i < _cold.Count; i++) _cold[i]();
        long size = -(_firstSlot + 8L) + 8L * (_maxHeight + _maxOut) + 15 & ~15L;
        if (size > 100_000) throw Unsupported("a big frame");
        _.PatchFrame(frame, (int)size);
        return A.Code.ToArray();
    }

    /// <summary>Gives the locals that are used most, in loops above all, registers of their own.</summary>
    void AssignLocals()
    {
        var weight = new double[_locals.Length];
        int loops = 0;
        var blocks = new Stack<bool>();
        for (int i = 0; i < _offsets.Length; i++)
        {
            _pos = (int)_offsets[i];
            byte op = ReadU8();
            switch (op)
            {
                case 0x02 or 0x04 or 0x06 or 0x1f: blocks.Push(false); break;
                case 0x03: blocks.Push(true); loops++; break;
                case 0x0b or 0x18: if (blocks.Count > 0 && blocks.Pop()) loops--; break;
                case 0x20 or 0x21 or 0x22: weight[ReadU32()] += Math.Pow(8, Math.Min(loops, 6)); break;
            }
        }
        _localRegister = new int[_locals.Length];
        _localOffset = new int[_locals.Length];
        Array.Fill(_localRegister, -1);
        int[] order = Enumerable.Range(0, _locals.Length).ToArray();
        Array.Sort(order, (a, b) => weight[b] != weight[a] ? weight[b].CompareTo(weight[a]) : a - b);
        int ints = 0, floats = 0;
        foreach (int i in order)
        {
            // (A register costs a save and a restore.)
            if (weight[i] < (i < _f.Params.Length ? 3 : 2)) break;
            if (IsFloat(_locals[i])) { if (floats < s_localFloats.Length) _localRegister[i] = s_localFloats[floats++]; }
            else if (ints < s_localInts.Length) _localRegister[i] = s_localInts[ints++];
        }
    }

    // ---- Values ------------------------------------------------------------------------------------------------------

    int SlotOf(int index) => _firstSlot - 8 * index;

    void Push(in Item item)
    {
        if (_height == _stack.Length) Array.Resize(ref _stack, _height * 2);
        if (item.At == At.Register) { _holder[item.V] = _height; _busy &= ~(1u << (int)item.V); }
        _stack[_height++] = item;
        if (_height > _maxHeight) _maxHeight = _height;
    }
    void Push(WasmKind kind, int register) => Push(new Item { Kind = kind, At = At.Register, V = register });
    void PushConstant(WasmKind kind, long bits) => Push(new Item { Kind = kind, At = At.Constant, V = bits });
    void PushSlot(WasmKind kind) => Push(new Item { Kind = kind, At = At.Slot });

    Item Pop()
    {
        Item item = _stack[--_height];
        if (item.At == At.Register) { _holder[item.V] = -1; _busy |= 1u << (int)item.V; }
        return item;
    }

    /// <summary>A register for the current instruction.</summary>
    int Allocate(bool isFloat)
    {
        int[] registers = isFloat ? s_floats : s_ints;
        int victim = -1;
        foreach (int r in registers)
        {
            if ((_busy >> r & 1) != 0) continue;
            if (_holder[r] < 0) { _busy |= 1u << r; return r; }
            if (victim < 0 || _holder[r] < _holder[victim]) victim = r;
        }
        if (victim < 0) throw Unsupported("out of registers");
        Spill(_holder[victim]);
        _busy |= 1u << victim;
        return victim;
    }
    int Allocate(WasmKind kind) => Allocate(IsFloat(kind));

    /// <summary>Puts a stack entry into its slot; the flags stay.</summary>
    void Spill(int index)
    {
        ref Item item = ref _stack[index];
        switch (item.At)
        {
            case At.Slot: return;
            case At.Register:
                _.Store64(Masm.FramePointer, SlotOf(index), (int)item.V);
                _holder[item.V] = -1;
                break;
            default:
                int r = item.At == At.Local && _localRegister[item.V] >= 0 ? _localRegister[item.V] : S;
                if (r == S) Load(item with { Kind = IsFloat(item.Kind) ? item.Kind == Fl ? I : L : item.Kind }, S, index);
                _.Store64(Masm.FramePointer, SlotOf(index), r);
                break;
        }
        item.At = At.Slot;
    }

    /// <summary>Puts everything but constants into slots: where control flow splits or comes together, and before calls (those leave locals too).</summary>
    void SpillAll(bool call = false)
    {
        for (int i = 0; i < _height; i++) if (_stack[i].At is At.Register || !call && _stack[i].At == At.Local) Spill(i);
    }

    void LoadSlot(WasmKind kind, int r, int offset)
    {
        if (r >= 16 || kind == L) _.Load64(r, Masm.FramePointer, offset); else _.Load(r, Masm.FramePointer, offset);
    }

    /// <summary>Loads a value into a register; the flags stay. The index is the entry's, for one in its slot.</summary>
    void Load(in Item item, int r, int index)
    {
        switch (item.At)
        {
            case At.Constant:
                if (r >= 16)
                {
                    if (item.V == 0) { A.Xorpd(Masm.X(r), Masm.X(r)); break; }
                    LoadConstant(S2, item.V);
                    A.Movq(Masm.X(r), Reg.r11);
                }
                else LoadConstant(r, item.V);
                break;
            case At.Local:
                int from = _localRegister[item.V];
                if (from >= 0) _.Move(r, from); else LoadSlot(item.Kind, r, _localOffset[item.V]);
                break;
            case At.Register: _.Move(r, (int)item.V); break;
            case At.Slot: LoadSlot(item.Kind, r, SlotOf(index)); break;
            default: throw new InvalidOperationException("flags as a value");
        }
    }
    void LoadConstant(int r, long v) { if (v is >= 0 and <= uint.MaxValue) _.ImmediateKeepFlags(r, (int)v); else A.Movq(Masm.R(r), v); }

    /// <summary>A register with the value just popped, which must not change.</summary>
    int Use(in Item item)
    {
        if (item.At == At.Register) return (int)item.V;
        if (item.At == At.Local && _localRegister[item.V] is >= 0 and var r) return r;
        return Own(item);
    }
    /// <summary>A register with the value just popped, for the result.</summary>
    int Own(in Item item)
    {
        if (item.At == At.Register) return (int)item.V;
        int index = _height;
        int r = Allocate(item.Kind);
        Load(item, r, index);
        return r;
    }
    int PopUse() => Use(Pop());
    int PopOwn() => Own(Pop());

    /// <summary>The two operands of an instruction; the second is on top. (Each is loaded from its own slot.)</summary>
    void Pop2(out Item a, out Item b, out int aIndex, out int bIndex) { b = Pop(); bIndex = _height; a = Pop(); aIndex = _height; }
    int Use(in Item item, int index) => item.At == At.Register ? (int)item.V : item.At == At.Local && _localRegister[item.V] >= 0 ? _localRegister[item.V] : Own(item, index);
    int Own(in Item item, int index)
    {
        if (item.At == At.Register) return (int)item.V;
        int r = Allocate(item.Kind);
        Load(item, r, index);
        return r;
    }

    /// <summary>Frees a certain register: what the stack has in it goes to its slot, an operand to the scratch register.</summary>
    void Evict(int r) { if (_holder[r] >= 0) Spill(_holder[r]); _busy |= 1u << r; }

    byte NextOpcode => _index + 1 < _offsets.Length ? _bytes[_offsets[_index + 1]] : (byte)0;

    /// <summary>The result of a comparison: it stays in the flags if the next instruction can use them there.</summary>
    void PushFlags(Cond c)
    {
        if (NextOpcode is 0x0d or 0x04 or 0x1b or 0x45) { Push(new Item { Kind = I, At = At.Flags, V = (long)c }); return; }
        int d = Allocate(false);
        _.Set(c, d);
        Push(I, d);
    }

    /// <summary>Pops a condition into the flags.</summary>
    Cond PopCondition()
    {
        Item item = Pop();
        if (item.At == At.Flags) return (Cond)item.V;
        int r = Use(item);
        A.Testl(Masm.R(r), Masm.R(r));
        return Cond.NotEqual;
    }

    // ---- Helpers and traps -----------------------------------------------------------------------------------------

    void Helper(WasmHelper helper, long what)
    {
        _.Immediate64(S, (long)helper << 56 | what);
        _.Call(MachineWasmModule.HelperStub);
    }
    void StorePc(int pc) => _.StoreImmediate64(Masm.FramePointer, kPc, pc);

    Label TrapLabel(MessageTemplate template)
    {
        int pc = _index;
        if (_traps.TryGetValue((pc, (int)template), out Label l)) return l;
        l = _.NewLabel();
        _traps[(pc, (int)template)] = l;
        _cold.Add(() => { _.Bind(l); StorePc(pc); Helper(WasmHelper.Trap, (int)template); });
        return l;
    }

    /// <summary>Stores the operands on top of the stack where a callee finds its arguments, and pops them.</summary>
    void PassArguments(int count)
    {
        _maxOut = Math.Max(_maxOut, count);
        for (int i = 0; i < count; i++)
        {
            int index = _height - count + i;
            ref Item item = ref _stack[index];
            int r = item.At == At.Register ? (int)item.V : item.At == At.Local && _localRegister[item.V] >= 0 ? _localRegister[item.V] : S;
            if (r == S) Load(item with { Kind = item.Kind == Fl ? I : item.Kind == D ? L : item.Kind }, S, index);
            _.Store64(Masm.StackPointer, 8 * i, r);
        }
        for (int i = 0; i < count; i++) Pop();
        _busy = 0;
    }

    /// <summary>Pushes results from the instance's buffer.</summary>
    void PushBuffered(WasmKind[] results)
    {
        for (int i = 0; i < results.Length; i++)
        {
            int r = results.Length == 1 ? Allocate(results[0]) : S;
            if (results.Length == 1) { LoadBuffered(results[0], r, 0); Push(results[0], r); return; }
            LoadBuffered(IsFloat(results[i]) ? results[i] == Fl ? I : L : results[i], S, i);
            _.Store64(Masm.FramePointer, SlotOf(_height), S);
            PushSlot(results[i]);
        }
    }
    void LoadBuffered(WasmKind kind, int r, int i)
    {
        int at = WasmBlock.kResults + 8 * i;
        if (r >= 16 || kind == L) _.Load64(r, Masm.Roots, at); else _.Load(r, Masm.Roots, at);
    }

    /// <summary>The instruction in the interpreter's code.</summary>
    void Generic(WasmKind[] operands, WasmKind[] results)
    {
        PassArguments(operands.Length);
        StorePc(_index);
        _m.Sites.Add(new WasmInstructionSite(_instructions[_index], operands, results));
        Helper(WasmHelper.Execute, _m.Sites.Count - 1);
        PushBuffered(results);
    }

    // ---- Control ---------------------------------------------------------------------------------------------------

    void Instruction()
    {
        byte op = ReadU8();
        if (!_reachable)
        {
            // Only the structure counts.
            switch (op)
            {
                case 0x02 or 0x03 or 0x04: _control.Add(new Control { Kind = ControlKind.Block, Height = -1 }); return;
                case 0x05: if (_control[^1].Height >= 0) Else(); return;
                case 0x0b: if (_control[^1].Height < 0) _control.RemoveAt(_control.Count - 1); else End(); return;
                case 0x06 or 0x1f: throw Unsupported("exception handlers");
            }
            return;
        }
        if (op >= 0x45 && op <= 0xc4) { Numeric(op); return; }
        if (op >= 0x28 && op <= 0x3e) { MemoryAccess(op); return; }
        switch (op)
        {
            case 0x00: _.Jump(TrapLabel(MessageTemplate.WasmTrapUnreachable)); SetUnreachable(); return;
            case 0x01: return;
            case 0x02: { var (p, r) = ReadBlockType(); EnterBlock(ControlKind.Block, p, r); return; }
            case 0x03:
            {
                var (p, r) = ReadBlockType();
                Control loop = EnterBlock(ControlKind.Loop, p, r);
                _.Bind(loop.Label);
                Label interrupt = _.NewLabel(), done = _.NewLabel();
                _.Immediate64(S, _m.InterruptFlags);
                _.CompareMemory(S, 0, 0);
                _.Jump(Cond.NotEqual, interrupt);
                _.Bind(done);
                int pc = _index;
                _cold.Add(() => { _.Bind(interrupt); StorePc(pc); Helper(WasmHelper.Interrupt, 0); _.Jump(done); });
                return;
            }
            case 0x04:
            {
                var (p, r) = ReadBlockType();
                Cond c = PopCondition();
                Control branch = EnterBlock(ControlKind.If, p, r);
                branch.Else = _.NewLabel();
                _.Jump(Masm.Negate(c), branch.Else);
                return;
            }
            case 0x05: Else(); return;
            case 0x0b: End(); return;
            case 0x0c: BranchTo(_control[^(1 + (int)ReadU32())]); SetUnreachable(); return;
            case 0x0d:
            {
                Control target = _control[^(1 + (int)ReadU32())];
                Cond c = PopCondition();
                target.Used = true;
                if (!NeedsMoves(target)) { _.Jump(c, target.Label); return; }
                Label skip = _.NewLabel();
                _.Jump(Masm.Negate(c), skip);
                Carry(target);
                _.Jump(target.Label);
                _.Bind(skip);
                return;
            }
            case 0x0e: BranchTable(); return;
            case 0x0f: BranchTo(_control[0]); SetUnreachable(); return;
            case 0x10: Call((int)ReadU32()); return;
            case 0x11: CallIndirect(); return;
            case 0x1a: Pop(); return;
            case 0x1b: Select(); return;
            case 0x1c: if (ReadU32() != 1 || _bytes[_pos] is < 0x7c or > 0x7f) throw Unsupported("a select of values that are no numbers"); Select(); return;
            case 0x20: { int l = (int)ReadU32(); Push(new Item { Kind = _locals[l], At = At.Local, V = l }); return; }
            case 0x21: SetLocal((int)ReadU32(), false); return;
            case 0x22: SetLocal((int)ReadU32(), true); return;
            case 0x23: GetGlobal((int)ReadU32()); return;
            case 0x24: SetGlobal((int)ReadU32()); return;
            case 0x3f:
            {
                if (ReadU32() != 0) throw Unsupported("a second memory");
                int d = Allocate(false);
                _.Load64(d, Masm.Roots, WasmBlock.kMemorySize);
                A.Shrq(Masm.R(d), 16);
                Push(I, d);
                return;
            }
            case 0x40:
                if (ReadU32() != 0) throw Unsupported("a second memory");
                PassArguments(1);
                StorePc(_index);
                Helper(WasmHelper.MemoryGrow, 0);
                PushBuffered([I]);
                return;
            case 0x41: PushConstant(I, (uint)ReadSigned()); return;
            case 0x42: PushConstant(L, ReadSigned()); return;
            case 0x43: PushConstant(Fl, BitConverter.ToUInt32(_bytes, _pos)); return;
            case 0x44: PushConstant(D, BitConverter.ToInt64(_bytes, _pos)); return;
            case 0xfc: Prefixed(ReadU32()); return;
            case 0xfa: AsmJs((AsmJsCode)ReadU32()); return;
        }
        throw Unsupported($"instruction 0x{op:x2}");
    }

    void SetUnreachable()
    {
        _reachable = false;
        while (_height > _control[^1].Height) Pop();
        _busy = 0;
    }

    Control EnterBlock(ControlKind kind, WasmKind[] parameters, WasmKind[] results)
    {
        SpillAll();
        for (int i = _height - parameters.Length; i < _height; i++) Spill(i);
        var control = new Control { Kind = kind, Params = parameters, Results = results, Height = _height - parameters.Length, Label = _.NewLabel() };
        _control.Add(control);
        return control;
    }

    bool NeedsMoves(Control target)
    {
        int n = target.Carried.Length;
        if (n == 0) return false;
        if (target.Kind == ControlKind.Function || n == 1 && target.Kind != ControlKind.Loop) return true;
        for (int i = 0; i < n; i++) if (_stack[_height - n + i].At != At.Slot || _height - n != target.Height) return true;
        return false;
    }

    /// <summary>
    /// Puts the values that a branch takes along where the target has them: one result in rax or xmm0, several of the function in
    /// the instance's buffer, others in the target's slots. Changes only those and the scratch registers.
    /// </summary>
    void Carry(Control target)
    {
        WasmKind[] kinds = target.Carried;
        int n = kinds.Length, first = _height - n;
        if (n == 1 && target.Kind != ControlKind.Loop) { Load(_stack[first], IsFloat(kinds[0]) ? Masm.FloatResult : Masm.Result, first); return; }
        for (int i = 0; i < n; i++)
        {
            ref Item item = ref _stack[first + i];
            bool buffer = target.Kind == ControlKind.Function;
            if (!buffer && item.At == At.Slot && first == target.Height) continue;
            int r = item.At == At.Register ? (int)item.V : item.At == At.Local && _localRegister[item.V] >= 0 ? _localRegister[item.V] : S;
            if (r == S) Load(item with { Kind = item.Kind == Fl ? I : item.Kind == D ? L : item.Kind }, S, first + i);
            if (buffer) _.Store64(Masm.Roots, WasmBlock.kResults + 8 * i, r); else _.Store64(Masm.FramePointer, SlotOf(target.Height + i), r);
        }
    }

    void BranchTo(Control target)
    {
        target.Used = true;
        Carry(target);
        _.Jump(target.Label);
    }

    void Else()
    {
        Control c = _control[^1];
        if (_reachable) { c.Used = true; Carry(c); _.Jump(c.Label); }
        while (_height > c.Height) Pop();
        _.Bind(c.Else);
        c.Kind = ControlKind.Else;
        foreach (WasmKind k in c.Params) PushSlot(k);
        _reachable = true;
        _busy = 0;
    }

    void End()
    {
        Control c = _control[^1];
        _control.RemoveAt(_control.Count - 1);
        WasmKind[] results = c.Results;
        bool fell = _reachable;
        if (c.Kind == ControlKind.Function)
        {
            if (fell) Carry(c);
            return;
        }
        if (c.Kind == ControlKind.Loop)
        {
            // Nothing branches to a loop's end: what is on the stack is the result as it is, if it was there all along.
            if (!fell) { while (_height > c.Height) Pop(); _busy = 0; }
            return;
        }
        if (fell) Carry(c);
        while (_height > c.Height) Pop();
        if (c.Kind == ControlKind.If)
        {
            // Without an else the parameters are the results.
            if (results.Length == 1)
            {
                if (fell) _.Jump(c.Label);
                _.Bind(c.Else);
                LoadSlot(results[0], IsFloat(results[0]) ? Masm.FloatResult : Masm.Result, SlotOf(c.Height));
            }
            else _.Bind(c.Else);
            fell = true;
        }
        _.Bind(c.Label);
        _reachable = fell || c.Used;
        if (!_reachable) { _busy = 0; return; }
        if (results.Length == 1) Push(results[0], IsFloat(results[0]) ? Masm.FloatResult : Masm.Result);
        else foreach (WasmKind k in results) PushSlot(k);
    }

    void BranchTable()
    {
        int n = (int)ReadU32();
        var targets = new Control[n + 1];
        for (int i = 0; i <= n; i++) { targets[i] = _control[^(1 + (int)ReadU32())]; targets[i].Used = true; }
        int index = PopUse();
        var labels = new Dictionary<Control, Label>();
        foreach (Control t in targets) if (!labels.ContainsKey(t)) labels[t] = NeedsMoves(t) ? _.NewLabel() : t.Label;
        // Runs of the same target.
        var starts = new List<(int From, Control Target)>();
        for (int i = 0; i <= n; i++) if (i == 0 || targets[i] != targets[i - 1]) starts.Add((i, targets[i]));
        void Search(int from, int to)
        {
            if (to - from == 1) { _.Jump(labels[starts[from].Target]); return; }
            int middle = (from + to) / 2;
            Label above = _.NewLabel();
            A.Cmpl(Masm.R(index), starts[middle].From);
            if (middle + 1 == to) _.Jump(Cond.AboveEqual, labels[starts[middle].Target]); else _.Jump(Cond.AboveEqual, above);
            Search(from, middle);
            if (middle + 1 == to) return;
            _.Bind(above);
            Search(middle, to);
        }
        Search(0, starts.Count);
        foreach (var (target, label) in labels)
        {
            if (!NeedsMoves(target)) continue;
            _.Bind(label);
            Carry(target);
            _.Jump(target.Label);
        }
        SetUnreachable();
    }

    void Call(int index)
    {
        FunctionType type = _m.Functions[index].Type;
        WasmKind[] parameters = WasmKinds.Of(type.ParameterTypes.Types), results = WasmKinds.Of(type.ResultType.Types);
        Check(parameters); Check(results);
        PassArguments(parameters.Length);
        SpillAll(call: true);
        StorePc(_index);
        _.CallCell((nint)(_m.Cells + index));
        PushReturned(results);
    }

    void PushReturned(WasmKind[] results)
    {
        if (results.Length == 1) Push(results[0], IsFloat(results[0]) ? Masm.FloatResult : Masm.Result);
        else PushBuffered(results);
    }

    void CallIndirect()
    {
        int typeIndex = (int)ReadU32(), table = (int)ReadU32();
        var (parameters, results) = TypeAt((uint)typeIndex);
        Item item = Pop();
        int index = Use(item);
        // The index stays in a register while the arguments are stored.
        _.Move(S2, index);
        _.Store64(Masm.Roots, WasmBlock.kResults, S2);
        PassArguments(parameters.Length);
        SpillAll(call: true);
        StorePc(_index);
        long[] descriptor = _m.Tables[table].Elements.Descriptor;
        _m.Pinned.Add(descriptor);
        Label slow = _.NewLabel(), done = _.NewLabel();
        _m.IndirectCalls.Add((typeIndex, table));
        int site = _m.IndirectCalls.Count - 1;
        if (_m.Own > 0)
        {
            _.Load(0, Masm.Roots, WasmBlock.kResults);
            _.Immediate64(S2, Marshal.UnsafeAddrOfPinnedArrayElement(descriptor, 0));
            _.CompareMemory64(0, S2, 8);
            _.Jump(Cond.AboveEqual, slow);
            _.Load64(S2, S2, 0);
            A.Imulq(Reg.rax, Reg.rax, Unsafe.SizeOf<Value>());
            A.Movq(Reg.r10, new Operand(Reg.r11, MachineWasmModule.DataOffset, Reg.rax));
            A.Movq(Reg.r11, _m.FirstAddress);
            A.Subq(Reg.r10, Reg.r11);
            A.Cmpq(Reg.r10, _m.Own);
            _.Jump(Cond.AboveEqual, slow);
            A.Shlq(Reg.r10, 4);
            A.Movq(Reg.r11, (long)(_m.Cells + _m.FirstOwn));
            A.Addq(Reg.r11, Reg.r10);
            _.CompareMemory(S2, WasmCell.kType, typeIndex + 1);
            _.Jump(Cond.NotEqual, slow);
            A.Call(new Operand(Reg.r11));
            _.Bind(done);
        }
        void Slow()
        {
            Helper(WasmHelper.CallIndirect, site);
            if (results.Length == 1) LoadBuffered(results[0], IsFloat(results[0]) ? Masm.FloatResult : Masm.Result, 0);
        }
        if (_m.Own > 0) _cold.Add(() => { _.Bind(slow); Slow(); _.Jump(done); }); else Slow();
        PushReturned(results);
    }

    void Select()
    {
        Cond c = PopCondition();
        Pop2(out Item a, out Item b, out int ai, out int bi);
        int d = Own(a, ai), other = Use(b, bi);
        if (IsFloat(a.Kind))
        {
            Label skip = _.NewLabel();
            _.Jump(c, skip);
            _.Move(d, other);
            _.Bind(skip);
        }
        else A.Cmovq(Masm.C(Masm.Negate(c)), Masm.R(d), Masm.R(other));
        Push(a.Kind, d);
    }

    // ---- Locals, globals, memory ----------------------------------------------------------------------------------

    void SetLocal(int local, bool tee)
    {
        Item item = Pop();
        int index = _height;
        if (item.At == At.Local && item.V == local) { if (tee) Push(item); return; }
        // Entries that stand for the old value get it.
        for (int i = 0; i < _height; i++)
        {
            if (_stack[i].At != At.Local || _stack[i].V != local) continue;
            int copy = Allocate(_locals[local]);
            Load(_stack[i], copy, i);
            _stack[i].At = At.Register;
            _stack[i].V = copy;
            _holder[copy] = i;
            _busy &= ~(1u << copy);
        }
        int r = _localRegister[local];
        if (r >= 0) Load(item, r, index);
        else
        {
            r = Use(item, index);
            _.Store64(Masm.FramePointer, _localOffset[local], r);
            if (tee && item.At != At.Local && item.At != At.Constant) { Push(item.Kind, r); return; }
        }
        if (tee) Push(new Item { Kind = item.Kind, At = At.Local, V = local });
    }

    long GlobalAddress(GlobalInstance g)
    {
        _m.Pinned.Add(g.Cell);
        return Marshal.UnsafeAddrOfPinnedArrayElement(g.Cell, 0) + MachineWasmModule.DataOffset;
    }

    void GetGlobal(int index)
    {
        GlobalInstance g = _m.Globals[index];
        WasmKind kind = WasmKinds.Of(g.Type.ContentType);
        if (kind > WasmKind.F64 || g.Type.Shared) throw Unsupported("a global that is shared or no number");
        if (g.Type.Mutability == Mutability.Immutable) { PushConstant(kind, (long)MachineWasmModule.ToRaw(g.Cell[0], kind)); return; }
        int d = Allocate(kind);
        _.Immediate64(S2, GlobalAddress(g));
        LoadMemory(kind, d, new Operand(Reg.r11));
        Push(kind, d);
    }

    void SetGlobal(int index)
    {
        GlobalInstance g = _m.Globals[index];
        WasmKind kind = WasmKinds.Of(g.Type.ContentType);
        if (kind > WasmKind.F64 || g.Type.Shared) throw Unsupported("a global that is shared or no number");
        int s = PopUse();
        _.Immediate64(S2, GlobalAddress(g));
        StoreMemory(kind, new Operand(Reg.r11), s);
    }

    void LoadMemory(WasmKind kind, int d, Operand at)
    {
        switch (kind)
        {
            case I: A.Movl(Masm.R(d), at); break;
            case L: A.Movq(Masm.R(d), at); break;
            case Fl: A.Movss(Masm.X(d), at); break;
            default: A.Movsd(Masm.X(d), at); break;
        }
    }
    void StoreMemory(WasmKind kind, Operand at, int s)
    {
        switch (kind)
        {
            case I: A.Movl(at, Masm.R(s)); break;
            case L: A.Movq(at, Masm.R(s)); break;
            case Fl: A.Movss(at, Masm.X(s)); break;
            default: A.Movsd(at, Masm.X(s)); break;
        }
    }

    /// <summary>The place in memory of an access of so many bytes, after the check that it is inside.</summary>
    Operand Checked(in Item address, int index, ulong offset, int size)
    {
        if (_m.Memory is not { } memory) throw Unsupported("an access without memory");
        if (address.At == At.Constant)
        {
            ulong at = (ulong)address.V + offset, end = at + (ulong)size;
            if (end <= int.MaxValue)
            {
                if (end > (ulong)memory.Type.Limits.Minimum << 16)
                {
                    A.Cmpq(new Operand(Reg.r13, WasmBlock.kMemorySize), (int)end);
                    _.Jump(Cond.Below, TrapLabel(MessageTemplate.WasmTrapMemOutOfBounds));
                }
                return new Operand(Reg.r14, (int)at);
            }
        }
        int r = Use(address, index);
        bool near = offset <= int.MaxValue - 16;
        if (near) A.Leaq(Reg.r10, new Operand(Masm.R(r), (int)offset + size));
        else
        {
            if (offset > uint.MaxValue) { _.Jump(TrapLabel(MessageTemplate.WasmTrapMemOutOfBounds)); offset = 0; }
            A.Movq(Reg.r10, (long)offset + size);
            A.Addq(Reg.r10, Masm.R(r));
        }
        _.CompareMemory64(S, Masm.Roots, WasmBlock.kMemorySize);
        _.Jump(Cond.Above, TrapLabel(MessageTemplate.WasmTrapMemOutOfBounds));
        return near ? new Operand(Reg.r14, (int)offset, Masm.R(r)) : new Operand(Reg.r14, -size, Reg.r10);
    }

    void MemoryAccess(byte op)
    {
        if ((ReadU32() & 0x40) != 0) throw Unsupported("a second memory");
        ulong offset = ReadUnsigned();
        if (op <= 0x35)
        {
            WasmKind kind = op switch { 0x28 or >= 0x2c and <= 0x2f => I, 0x2a => Fl, 0x2b => D, _ => L };
            int size = op switch { 0x28 or 0x2a or 0x34 or 0x35 => 4, 0x29 or 0x2b => 8, 0x2c or 0x2d or 0x30 or 0x31 => 1, _ => 2 };
            Item address = Pop();
            Operand at = Checked(address, _height, offset, size);
            int d = address.At == At.Register && !IsFloat(kind) ? (int)address.V : Allocate(kind);
            Reg r = d < 16 ? Masm.R(d) : default;
            switch (op)
            {
                case 0x28 or 0x29 or 0x2a or 0x2b: LoadMemory(kind, d, at); break;
                case 0x2c: A.Movsxbl(r, at); break;
                case 0x2d or 0x31: A.Movzxbl(r, at); break;
                case 0x2e: A.Movsxwl(r, at); break;
                case 0x2f or 0x33: A.Movzxwl(r, at); break;
                case 0x30: A.Movsxbq(r, at); break;
                case 0x32: A.Movsxwq(r, at); break;
                case 0x34: A.Movsxlq(r, at); break;
                default: A.Movl(r, at); break;
            }
            Push(kind, d);
            return;
        }
        int bytes = op switch { 0x36 or 0x38 or 0x3e => 4, 0x37 or 0x39 => 8, 0x3a or 0x3c => 1, _ => 2 };
        Pop2(out Item to, out Item value, out int ti, out int vi);
        int s = Use(value, vi);
        Operand place = Checked(to, ti, offset, bytes);
        switch (op)
        {
            case 0x36 or 0x3e: A.Movl(place, Masm.R(s)); break;
            case 0x37: A.Movq(place, Masm.R(s)); break;
            case 0x38: A.Movss(place, Masm.X(s)); break;
            case 0x39: A.Movsd(place, Masm.X(s)); break;
            case 0x3a or 0x3c: A.Movb(place, Masm.R(s)); break;
            default: A.Movw(place, Masm.R(s)); break;
        }
    }

    void Prefixed(uint op)
    {
        switch (op)
        {
            case <= 7:
            {
                // 0: i32 from f32, signed; 1 unsigned; 2, 3 from f64; 4-7 to i64.
                Truncate((op & 2) == 0, (op & 4) != 0, (op & 1) != 0, true);
                return;
            }
            case 8: ReadU32(); if (ReadU32() != 0) break; Generic([I, I, I], []); return;
            case 9 or 13: Generic([], []); return;
            case 10: if (ReadU32() != 0 || ReadU32() != 0) break; Generic([I, I, I], []); return;
            case 11: if (ReadU32() != 0) break; Generic([I, I, I], []); return;
            case 12 or 14: Generic([I, I, I], []); return;
            case 16: Generic([], [I]); return;
        }
        throw Unsupported($"instruction 0xfc {op}");
    }

    // ---- asm.js --------------------------------------------------------------------------------------------------------

    static readonly long s_nan32 = BitConverter.SingleToInt32Bits((float)JSValue.QuietNaN), s_nan64 = BitConverter.DoubleToInt64Bits(JSValue.QuietNaN);

    /// <summary>V8's instructions for asm.js: what JavaScript does instead of a trap.</summary>
    void AsmJs(AsmJsCode op)
    {
        switch (op)
        {
            case <= AsmJsCode.F64Mod:
            {
                int operands = op >= AsmJsCode.F64Atan2 ? 2 : 1;
                PassArguments(operands);
                Helper(WasmHelper.Math, (long)op);
                PushBuffered([D]);
                return;
            }
            case <= AsmJsCode.I32AsmjsRemU:
            {
                Pop2(out Item a, out Item b, out int ai, out int bi);
                Divide(a, b, ai, bi, op is AsmJsCode.I32AsmjsDivS or AsmJsCode.I32AsmjsRemS, op >= AsmJsCode.I32AsmjsRemS, false, asmJs: true);
                return;
            }
            case <= AsmJsCode.F64AsmjsLoadMem: AsmJsLoad(op); return;
            case <= AsmJsCode.F64AsmjsStoreMem: AsmJsStore(op); return;
            case <= AsmJsCode.I32AsmjsUConvertF64: ToInt32(op <= AsmJsCode.I32AsmjsUConvertF32); return;
        }
        throw Unsupported($"instruction 0xfa {(int)op}");
    }

    /// <summary>
    /// Compares an index with the memory's size. (An index is a multiple of the element's size, and so is the size: an index
    /// below it has the whole element inside.)
    /// </summary>
    Operand AsmJsAddress(in Item address, int index, Label outside)
    {
        int r = Use(address, index);
        _.CompareMemory64(r, Masm.Roots, WasmBlock.kMemorySize);
        _.Jump(Cond.AboveEqual, outside);
        return new Operand(Reg.r14, 0, Masm.R(r));
    }

    void AsmJsLoad(AsmJsCode op)
    {
        WasmKind kind = op switch { AsmJsCode.F32AsmjsLoadMem => Fl, AsmJsCode.F64AsmjsLoadMem => D, _ => I };
        Label outside = _.NewLabel(), done = _.NewLabel();
        Item address = Pop();
        Operand at = AsmJsAddress(address, _height, outside);
        int d = address.At == At.Register && kind == I ? (int)address.V : Allocate(kind);
        switch (op)
        {
            case AsmJsCode.I32AsmjsLoadMem8S: A.Movsxbl(Masm.R(d), at); break;
            case AsmJsCode.I32AsmjsLoadMem8U: A.Movzxbl(Masm.R(d), at); break;
            case AsmJsCode.I32AsmjsLoadMem16S: A.Movsxwl(Masm.R(d), at); break;
            case AsmJsCode.I32AsmjsLoadMem16U: A.Movzxwl(Masm.R(d), at); break;
            default: LoadMemory(kind, d, at); break;
        }
        _.Bind(done);
        // undefined, as the kind of number
        _cold.Add(() =>
        {
            _.Bind(outside);
            if (kind == I) _.Immediate(d, 0);
            else { A.Movq(Reg.r11, kind == Fl ? s_nan32 : s_nan64); A.Movq(Masm.X(d), Reg.r11); }
            _.Jump(done);
        });
        Push(kind, d);
    }

    void AsmJsStore(AsmJsCode op)
    {
        Label outside = _.NewLabel();
        Pop2(out Item to, out Item value, out int ti, out int vi);
        int s = Use(value, vi);
        Operand at = AsmJsAddress(to, ti, outside);
        switch (op)
        {
            case AsmJsCode.I32AsmjsStoreMem8: A.Movb(at, Masm.R(s)); break;
            case AsmJsCode.I32AsmjsStoreMem16: A.Movw(at, Masm.R(s)); break;
            default: StoreMemory(value.Kind, at, s); break;
        }
        _.Bind(outside);
        // (The value is the result, mostly to be dropped.)
        if (value.At is At.Local or At.Constant) Push(value); else Push(value.Kind, s);
    }

    void ToInt32(bool single)
    {
        Item a = Pop();
        int s = Use(a), from = s, d = Allocate(false);
        if (single) { A.Cvtss2sd(Masm.X(F), Masm.X(s)); from = F; }
        A.Cvttsd2siq(Masm.R(d), Masm.X(from));
        Label slow = _.NewLabel(), done = _.NewLabel();
        A.Movq(Reg.r11, long.MinValue);
        A.Cmpq(Masm.R(d), Reg.r11);
        _.Jump(Cond.Equal, slow);
        A.Movl(Masm.R(d), Masm.R(d));
        _.Bind(done);
        _maxOut = Math.Max(_maxOut, 1);
        _cold.Add(() =>
        {
            _.Bind(slow);
            _.Store64(Masm.StackPointer, 0, s);
            Helper(WasmHelper.ToInt32, single ? 1 : 0);
            LoadBuffered(I, d, 0);
            _.Jump(done);
        });
        Push(I, d);
    }

    // ---- Numbers -----------------------------------------------------------------------------------------------------

    void Numeric(byte op)
    {
        switch (op)
        {
            case 0x45:
            {
                if (_stack[_height - 1].At == At.Flags) { PushFlags(Masm.Negate((Cond)Pop().V)); return; }
                int r = PopUse();
                A.Testl(Masm.R(r), Masm.R(r));
                PushFlags(Cond.Equal);
                return;
            }
            case 0x50: { int r = PopUse(); A.Testq(Masm.R(r), Masm.R(r)); PushFlags(Cond.Equal); return; }
            case >= 0x46 and <= 0x4f: Compare(op - 0x46, false); return;
            case >= 0x51 and <= 0x5a: Compare(op - 0x51, true); return;
            case >= 0x5b and <= 0x60: CompareFloats(op - 0x5b, true); return;
            case >= 0x61 and <= 0x66: CompareFloats(op - 0x61, false); return;
            case >= 0x67 and <= 0x69: BitCount(op - 0x67, false); return;
            case >= 0x6a and <= 0x78: Integer(op - 0x6a, false); return;
            case >= 0x79 and <= 0x7b: BitCount(op - 0x79, true); return;
            case >= 0x7c and <= 0x8a: Integer(op - 0x7c, true); return;
            case >= 0x8b and <= 0x98: Float(op - 0x8b, true); return;
            case >= 0x99 and <= 0xa6: Float(op - 0x99, false); return;
            default: Convert(op); return;
        }
    }

    static Cond ComparisonOf(int op) => op switch
    {
        0 => Cond.Equal, 1 => Cond.NotEqual, 2 => Cond.Less, 3 => Cond.Below, 4 => Cond.Greater, 5 => Cond.Above,
        6 => Cond.LessEqual, 7 => Cond.BelowEqual, 8 => Cond.GreaterEqual, _ => Cond.AboveEqual,
    };
    static Cond Swap(Cond c) => c switch
    {
        Cond.Less => Cond.Greater, Cond.Greater => Cond.Less, Cond.LessEqual => Cond.GreaterEqual, Cond.GreaterEqual => Cond.LessEqual,
        Cond.Below => Cond.Above, Cond.Above => Cond.Below, Cond.BelowEqual => Cond.AboveEqual, Cond.AboveEqual => Cond.BelowEqual, _ => c,
    };

    /// <summary>A constant that an instruction can have in it.</summary>
    static bool Immediate(in Item item, bool wide, out int value)
    {
        value = (int)item.V;
        return item.At == At.Constant && (!wide || value == item.V);
    }

    void Compare(int op, bool wide)
    {
        Pop2(out Item a, out Item b, out int ai, out int bi);
        Cond c = ComparisonOf(op);
        if (a.At == At.Constant && b.At != At.Constant) { (a, b) = (b, a); (ai, bi) = (bi, ai); c = Swap(c); }
        int x = Use(a, ai);
        if (Immediate(b, wide, out int value)) { if (wide) A.Cmpq(Masm.R(x), value); else A.Cmpl(Masm.R(x), value); }
        else
        {
            int y = Use(b, bi);
            if (wide) A.Cmpq(Masm.R(x), Masm.R(y)); else A.Cmpl(Masm.R(x), Masm.R(y));
        }
        PushFlags(c);
    }

    void CompareFloats(int op, bool single)
    {
        Pop2(out Item a, out Item b, out int ai, out int bi);
        int x = Use(a, ai), y = Use(b, bi);
        // Of values that are not ordered only "not equal" holds: with the smaller one second, above and above or equal are false for them.
        if (op is 2 or 4) (x, y) = (y, x);
        if (single) A.Ucomiss(Masm.X(x), Masm.X(y)); else A.Ucomisd(Masm.X(x), Masm.X(y));
        if (op >= 2) { PushFlags(op < 4 ? Cond.Above : Cond.AboveEqual); return; }
        int d = Allocate(false);
        LoadConstant(d, op);
        LoadConstant(S, op ^ 1);
        LoadConstant(S2, op);
        A.Cmovl(Condition.equal, Masm.R(d), Reg.r10);
        A.Cmovl(Condition.parity_even, Masm.R(d), Reg.r11);
        Push(I, d);
    }

    void BitCount(int op, bool wide)
    {
        Item a = Pop();
        int s = Use(a), d = a.At == At.Register ? s : Allocate(false);
        if (op == 0) A.Lzcnt(Masm.R(d), Masm.R(s), wide); else if (op == 1) A.Tzcnt(Masm.R(d), Masm.R(s), wide); else A.Popcnt(Masm.R(d), Masm.R(s), wide);
        Push(a.Kind, d);
    }

    void Integer(int op, bool wide)
    {
        WasmKind kind = wide ? L : I;
        Pop2(out Item a, out Item b, out int ai, out int bi);
        switch (op)
        {
            case 3 or 4 or 5 or 6: Divide(a, b, ai, bi, signed: op is 3 or 5, remainder: op >= 5, wide); return;
            case >= 10: ShiftOp(a, b, ai, bi, op switch { 10 => ShiftKind.Left, 11 => ShiftKind.Right, 12 => ShiftKind.RightLogical, 13 => ShiftKind.RotateLeft, _ => ShiftKind.RotateRight }, wide); return;
        }
        // Commutative ones take a constant or a value that is used again second.
        if (op != 1 && (a.At == At.Constant || a.At != At.Register && b.At == At.Register)) { (a, b) = (b, a); (ai, bi) = (bi, ai); }
        if (Immediate(b, wide, out int value))
        {
            int s = Use(a, ai), d = a.At == At.Register ? s : Allocate(false);
            Reg rd = Masm.R(d), rs = Masm.R(s);
            if (op == 2) { if (wide) A.Imulq(rd, rs, value); else A.Imull(rd, rs, value); Push(kind, d); return; }
            if (op is 0 || op == 1 && value != int.MinValue)
            {
                if (op == 1) value = -value;
                if (s != d) { if (wide) A.Leaq(rd, new Operand(rs, value)); else A.Leal(rd, new Operand(rs, value)); }
                else if (wide) A.Addq(rd, value); else A.Addl(rd, value);
                Push(kind, d);
                return;
            }
            if (d != s) _.Move(d, s);
            switch (op)
            {
                case 1: if (wide) A.Subq(rd, value); else A.Subl(rd, value); break;
                case 7: if (wide) A.Andq(rd, value); else A.Andl(rd, value); break;
                case 8: if (wide) A.Orq(rd, value); else A.Orl(rd, value); break;
                default: if (wide) A.Xorq(rd, value); else A.Xorl(rd, value); break;
            }
            Push(kind, d);
            return;
        }
        {
            int d = Own(a, ai), s = Use(b, bi);
            Reg rd = Masm.R(d), rs = Masm.R(s);
            switch (op)
            {
                case 0: if (wide) A.Addq(rd, rs); else A.Addl(rd, rs); break;
                case 1: if (wide) A.Subq(rd, rs); else A.Subl(rd, rs); break;
                case 2: if (wide) A.Imulq(rd, rs); else A.Imull(rd, rs); break;
                case 7: if (wide) A.Andq(rd, rs); else A.Andl(rd, rs); break;
                case 8: if (wide) A.Orq(rd, rs); else A.Orl(rd, rs); break;
                default: if (wide) A.Xorq(rd, rs); else A.Xorl(rd, rs); break;
            }
            Push(kind, d);
        }
    }

    void ShiftOp(in Item a, in Item b, int ai, int bi, ShiftKind kind, bool wide)
    {
        if (b.At == At.Constant)
        {
            int by = (int)b.V & (wide ? 63 : 31), d = Own(a, ai);
            Reg r = Masm.R(d);
            if (by != 0)
            {
                switch (kind)
                {
                    case ShiftKind.Left: if (wide) A.Shlq(r, by); else A.Shll(r, by); break;
                    case ShiftKind.Right: if (wide) A.Sarq(r, by); else A.Sarl(r, by); break;
                    case ShiftKind.RightLogical: if (wide) A.Shrq(r, by); else A.Shrl(r, by); break;
                    default: A.Rotate(r, kind == ShiftKind.RotateLeft ? by : (wide ? 64 : 32) - by, wide); break;
                }
            }
            Push(a.Kind, d);
            return;
        }
        if (A is ArmAssembler arm)
        {
            int x = Use(a, ai), n = Use(b, bi), d = a.At == At.Register ? x : Allocate(false);
            arm.ShiftBy(kind, Masm.R(d), Masm.R(x), Masm.R(n), wide);
            Push(a.Kind, d);
            return;
        }
        if (kind is ShiftKind.RotateLeft or ShiftKind.RotateRight)
        {
            // The count has to be in rcx.
            Load(a, S, ai);
            Load(b, S2, bi);
            Evict(1);
            _.Move(1, S2);
            A.Shift_cl(kind, Reg.r10, wide);
            _busy = 0;
            _.Move(1, S);
            Push(a.Kind, 1);
            return;
        }
        {
            int x = Use(a, ai), n = Use(b, bi), d = a.At == At.Register ? x : Allocate(false);
            A.Shiftx(kind, Masm.R(d), Masm.R(x), Masm.R(n), wide);
            Push(a.Kind, d);
        }
    }

    void Divide(in Item a, in Item b, int ai, int bi, bool signed, bool remainder, bool wide, bool asmJs = false)
    {
        ulong constant = b.At == At.Constant ? (ulong)b.V : 0;
        if (!signed && System.Numerics.BitOperations.IsPow2(constant))
        {
            int log = System.Numerics.BitOperations.TrailingZeroCount(constant), x = Own(a, ai);
            if (!remainder) { if (log != 0) { if (wide) A.Shrq(Masm.R(x), log); else A.Shrl(Masm.R(x), log); } }
            else if (log < 31) { if (wide) A.Andq(Masm.R(x), (int)constant - 1); else A.Andl(Masm.R(x), (int)constant - 1); }
            else { A.Movq(Reg.r10, (long)(constant - 1)); A.Andq(Masm.R(x), Reg.r10); }
            Push(a.Kind, x);
            return;
        }
        Load(a, S, ai);
        Load(b, S2, bi);
        Label zero = asmJs ? _.NewLabel() : default;
        bool minusOne = b.At != At.Constant || (wide ? b.V == -1 : (int)b.V == -1);
        if (constant == 0)
        {
            if (wide) A.Testq(Reg.r11, Reg.r11); else A.Testl(Reg.r11, Reg.r11);
            _.Jump(Cond.Equal, asmJs ? zero : TrapLabel(remainder ? MessageTemplate.WasmTrapRemByZero : MessageTemplate.WasmTrapDivByZero));
        }
        _busy = 0;
        Evict(0);
        if (A is not ArmAssembler) Evict(2);
        Label special = _.NewLabel(), done = _.NewLabel();
        if (signed && minusOne)
        {
            if (wide) A.Cmpq(Reg.r11, -1); else A.Cmpl(Reg.r11, -1);
            _.Jump(Cond.Equal, special);
            Label trap = remainder || asmJs ? default : TrapLabel(MessageTemplate.WasmTrapDivUnrepresentable);
            _cold.Add(() =>
            {
                // x / -1 = -x, but for the smallest; x % -1 = 0.
                _.Bind(special);
                if (remainder) _.Immediate(0, 0);
                else
                {
                    _.Immediate(0, 0);
                    if (wide) A.Subq(Reg.rax, Reg.r10); else A.Subl(Reg.rax, Reg.r10);
                    if (!asmJs) _.Jump(Cond.Overflow, trap);
                }
                _.Jump(done);
            });
        }
        if (A is ArmAssembler arm) arm.Divide(Reg.rax, Reg.r10, Reg.r11, remainder, signed, wide);
        else
        {
            _.Move(0, S);
            if (!signed) _.Immediate(2, 0); else if (wide) A.Cqo(); else A.Cdq();
            A.DivideAccumulator(Reg.r11, signed, wide);
        }
        int result = remainder && A is not ArmAssembler ? 2 : 0;
        if ((signed && minusOne || asmJs && constant == 0) && result == 2) { _.Move(0, 2); result = 0; }
        if (asmJs && constant == 0) _cold.Add(() => { _.Bind(zero); _.Immediate(0, 0); _.Jump(done); });
        _.Bind(done);
        _busy = 0;
        Push(a.Kind, result);
    }

    void Mask(int register, ulong bits) { A.Movq(Reg.r11, (long)bits); A.Movq(Masm.X(register), Reg.r11); }

    void Float(int op, bool single)
    {
        WasmKind kind = single ? Fl : D;
        ulong sign = single ? 0x80000000UL : 1UL << 63;
        if (op < 7)
        {
            Item a = Pop();
            if (op < 2)
            {
                int d = Own(a);
                Mask(F2, op == 0 ? sign - 1 : sign);
                if (op == 0) A.Andpd(Masm.X(d), Masm.X(F2)); else A.Xorpd(Masm.X(d), Masm.X(F2));
                Push(kind, d);
                return;
            }
            int s = Use(a), t = a.At == At.Register ? s : Allocate(true);
            if (op == 6) { if (single) A.Sqrtss(Masm.X(t), Masm.X(s)); else A.Sqrtsd(Masm.X(t), Masm.X(s)); }
            else
            {
                var mode = op switch { 2 => Assembler.RoundingMode.kRoundUp, 3 => Assembler.RoundingMode.kRoundDown, 4 => Assembler.RoundingMode.kRoundToZero, _ => Assembler.RoundingMode.kRoundToNearest };
                if (single) A.Roundss(Masm.X(t), Masm.X(s), mode); else A.Roundsd(Masm.X(t), Masm.X(s), mode);
            }
            Push(kind, t);
            return;
        }
        Pop2(out Item x, out Item y, out int xi, out int yi);
        if (op is 7 or 9 && x.At != At.Register && y.At == At.Register) { (x, y) = (y, x); (xi, yi) = (yi, xi); }
        int a1 = Own(x, xi), b1 = Use(y, yi);
        XMMRegister p = Masm.X(a1), q = Masm.X(b1);
        switch (op)
        {
            case 7: if (single) A.Addss(p, q); else A.Addsd(p, q); break;
            case 8: if (single) A.Subss(p, q); else A.Subsd(p, q); break;
            case 9: if (single) A.Mulss(p, q); else A.Mulsd(p, q); break;
            case 10: if (single) A.Divss(p, q); else A.Divsd(p, q); break;
            case 11 or 12:
            {
                bool max = op == 12;
                if (A is ArmAssembler arm) { arm.FloatMinMax(p, p, q, max, single); break; }
                Label ordered = _.NewLabel(), nan = _.NewLabel(), done = _.NewLabel();
                if (single) A.Ucomiss(p, q); else A.Ucomisd(p, q);
                _.Jump(Cond.NotEqual, ordered);
                _.JumpUnordered(nan);
                // Equal: 0 and -0 differ in the sign.
                if (max) A.Andpd(p, q); else A.Orpd(p, q);
                _.Jump(done);
                _.Bind(nan);
                if (single) A.Addss(p, q); else A.Addsd(p, q);
                _.Jump(done);
                _.Bind(ordered);
                A.MinMax(p, q, max, single);
                _.Bind(done);
                break;
            }
            default:
                Mask(F2, sign - 1);
                A.Andpd(p, Masm.X(F2));
                Mask(F2, sign);
                _.Move(F, b1);
                A.Andpd(Masm.X(F), Masm.X(F2));
                A.Orpd(p, Masm.X(F));
                break;
        }
        Push(kind, a1);
    }

    void Truncate(bool single, bool wide, bool unsigned, bool saturate)
    {
        Item a = Pop();
        int s = Use(a), from = s;
        int d = Allocate(false);
        if (single) { A.Cvtss2sd(Masm.X(F), Masm.X(s)); from = F; }
        A.Cvttsd2siq(Masm.R(d), Masm.X(from));
        Label slow = _.NewLabel(), done = _.NewLabel();
        if (wide && unsigned) { A.Testq(Masm.R(d), Masm.R(d)); _.Jump(Cond.Less, slow); }
        else if (wide) { A.Movq(Reg.r11, long.MinValue); A.Cmpq(Masm.R(d), Reg.r11); _.Jump(Cond.Equal, slow); }
        else
        {
            if (unsigned) A.Movl(Reg.r11, Masm.R(d)); else A.Movsxlq(Reg.r11, Masm.R(d));
            A.Cmpq(Masm.R(d), Reg.r11);
            _.Jump(Cond.NotEqual, slow);
            A.Movl(Masm.R(d), Masm.R(d));
        }
        _.Bind(done);
        int pc = _index, kind = (single ? 1 : 0) | (wide ? 2 : 0) | (unsigned ? 4 : 0) | (saturate ? 8 : 0);
        _maxOut = Math.Max(_maxOut, 1);
        _cold.Add(() =>
        {
            _.Bind(slow);
            StorePc(pc);
            _.Store64(Masm.StackPointer, 0, s);
            Helper(WasmHelper.Truncate, kind);
            LoadBuffered(wide ? L : I, d, 0);
            _.Jump(done);
        });
        Push(wide ? L : I, d);
    }

    void Convert(byte op)
    {
        switch (op)
        {
            case >= 0xa8 and <= 0xab: Truncate(op < 0xaa, false, (op & 1) != 0, false); return;
            case >= 0xae and <= 0xb1: Truncate(op < 0xb0, true, (op & 1) != 0, false); return;
        }
        Item a = Pop();
        int s = Use(a);
        switch (op)
        {
            case 0xa7 or 0xac or 0xad or >= 0xc0 and <= 0xc4:
            {
                int d = a.At == At.Register ? s : Allocate(false);
                Reg t = Masm.R(d), f = Masm.R(s);
                switch (op)
                {
                    case 0xa7: A.Movl(t, f); break;
                    case 0xac or 0xc4: A.Movsxlq(t, f); break;
                    case 0xad: _.Move(d, s); break;
                    case 0xc0: A.Movsxbl(t, f); break;
                    case 0xc1: A.Movsxwl(t, f); break;
                    case 0xc2: A.Movsxbq(t, f); break;
                    default: A.Movsxwq(t, f); break;
                }
                Push(op is 0xa7 or 0xc0 or 0xc1 ? I : L, d);
                return;
            }
            case 0xb6 or 0xbb:
            {
                int d = a.At == At.Register ? s : Allocate(true);
                if (op == 0xb6) A.Cvtsd2ss(Masm.X(d), Masm.X(s)); else A.Cvtss2sd(Masm.X(d), Masm.X(s));
                Push(op == 0xb6 ? Fl : D, d);
                return;
            }
            case 0xbc or 0xbd:
            {
                int d = Allocate(false);
                if (op == 0xbc) A.Movl(Masm.R(d), Masm.X(s)); else A.Movq(Masm.R(d), Masm.X(s));
                Push(op == 0xbc ? I : L, d);
                return;
            }
            case 0xbe or 0xbf:
            {
                int d = Allocate(true);
                if (op == 0xbe) A.Movl(Masm.X(d), Masm.R(s)); else A.Movq(Masm.X(d), Masm.R(s));
                Push(op == 0xbe ? Fl : D, d);
                return;
            }
        }
        // f32.convert_i32_s, _u, i64_s, _u (0xb2-0xb5) and f64's (0xb7-0xba)
        {
            bool single = op < 0xb7;
            int from = single ? op - 0xb2 : op - 0xb7, d = Allocate(true);
            XMMRegister x = Masm.X(d);
            Reg r = Masm.R(s);
            if (from == 0) { A.Movsxlq(Reg.r10, r); r = Reg.r10; }
            A.Xorpd(x, x);
            if (from < 3) { if (single) A.Cvtqsi2ss(x, r); else A.Cvtqsi2sd(x, r); }
            else
            {
                // From 2^63 on: half of it, rounded to odd, twice.
                Label big = _.NewLabel(), done = _.NewLabel();
                A.Testq(r, r);
                _.Jump(Cond.Less, big);
                if (single) A.Cvtqsi2ss(x, r); else A.Cvtqsi2sd(x, r);
                _.Bind(done);
                _cold.Add(() =>
                {
                    _.Bind(big);
                    A.Movq(Reg.r10, r); A.Movq(Reg.r11, r);
                    A.Shrq(Reg.r10, 1); A.Andl(Reg.r11, 1); A.Orq(Reg.r10, Reg.r11);
                    if (single) { A.Cvtqsi2ss(x, Reg.r10); A.Addss(x, x); } else { A.Cvtqsi2sd(x, Reg.r10); A.Addsd(x, x); }
                    _.Jump(done);
                });
            }
            Push(single ? Fl : D, d);
        }
    }
}
