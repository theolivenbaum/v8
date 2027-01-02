// From the optimizing compiler's graph to machine code over the native heap: V8's src/maglev/maglev-regalloc.cc
// and maglev-code-generator.cc in one forward pass.
//
// Values are loaded into registers where they are used. A value that loses its register, or lives across a
// call, is stored once, where it is defined. That is only known later, so a pass that finds such a value
// notes it, and the code is generated again. The first edge into a block decides the registers at its start;
// the other edges get moves. Exits to the interpreter are a number and a table (MachineExit).
using System.Reflection;
using V8Sharp.Deoptimizer;
using V8Sharp.Interpreter;
using V8Sharp.Maglev;
using V8Sharp.Objects;
using Label = V8Sharp.Codegen.X64.Label;
using Rep = V8Sharp.Maglev.ValueRepresentation;

namespace V8Sharp.Machine;

sealed class UnsupportedException(string reason) : Exception(reason);

sealed unsafe partial class MachineCompiler(MaglevCompilationInfo info, MaglevCode code)
{
    public static string? TryCompile(MaglevCompilationInfo info, MaglevCode code)
    {
        Machine.EnsureStubs();
        try { new MachineCompiler(info, code).Run(); return null; }
        catch (UnsupportedException e) { return e.Message; }
    }

    static UnsupportedException Unsupported(string what) => new(what);

    /// <summary>What the allocator knows of a value.</summary>
    sealed class Val(ValueNode node)
    {
        public readonly ValueNode Node = node;
        public int At = -1, LastUse = -1, Slot = -1, Reg = -1;
        /// <summary>The value has to be in its slot from its definition on.</summary>
        public bool Spill;
        public readonly List<int> Uses = [];
        public bool IsFloat => Node.Representation is Rep.kFloat64 or Rep.kHoleyFloat64;
        public int NextUse(int from)
        {
            int lo = 0, hi = Uses.Count;
            while (lo < hi) { int m = (lo + hi) / 2; if (Uses[m] < from) lo = m + 1; else hi = m; }
            return lo < Uses.Count ? Uses[lo] : int.MaxValue;
        }
    }

    sealed class BlockInfo
    {
        public int Start, End, LoopEnd = -1, Index;
        public Label Label;
        public HashSet<Val> LiveIn = [];
        public Val?[]? Registers;
    }

    readonly Graph _graph = info.Graph;
    readonly Isolate _isolate = info.Isolate;
    MachineState State { get { Machine.BlockOf(_isolate); return (MachineState)_isolate.MachineState!; } }
    readonly List<BasicBlock> _blocks = [];
    readonly Dictionary<BasicBlock, BlockInfo> _info = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<ValueNode, Val> _vals = new(ReferenceEqualityComparer.Instance);
    readonly int _formal = info.Toplevel.Bytecode.ParameterCount - 1;
    MachineCode _machine = null!;

    // Reset for each pass.
    Masm _ = null!;
    bool _longJumps;
    Val?[] _regs = new Val?[32];
    uint _locked, _temps;
    int _pos, _slots, _outgoing;
    bool _again;
    readonly int[] _saveSlots = new int[32];            // where deferred calls save the registers, or -1
    Label _epilogue;
    BasicBlock? _next;
    List<Action> _deferred = [];
    List<(Label Label, MachineExit Exit)> _exits = [];
    List<(int Patch, SiteFrame[] Site)> _sites = [];
    readonly HashSet<uint> _constants = [];
    List<DeoptPoint> _points = [];
    Dictionary<(DeoptInfo, bool), (int Index, List<(int, ValueNode)> Values, int Result)> _pointOf = [];
    List<(FeedbackVector, int)> _speculation = [];
    int _maxScratch;
    Dictionary<MaglevCompilationUnit, int> _windows = new(ReferenceEqualityComparer.Instance);
    int _window;                                        // interpreter registers that builtins read and write
    readonly nint* _interrupts = (nint*)info.Isolate.StackGuard.InterruptFlagsAddress;


    Val V(ValueNode n) => _vals.TryGetValue(n, out Val? v) ? v : _vals[n] = new Val(n);

    static bool IsElided(ValueNode n) => n is InlinedAllocation { IsElided: true } || IsElidedArguments(n);
    /// <summary>An arguments object that is not made: exits make it from the frame.</summary>
    static bool IsElidedArguments(ValueNode n) => n.Obj0 is CallBuiltinInfo { Elided: true };

    void Run()
    {
        foreach (BasicBlock b in _graph.Blocks) if (!b.IsDead) _blocks.Add(b);
        FindWindows();
        Number();
        _machine = new MachineCode(code)
        {
            Formal = _formal, IsGenerator = _graph.HasResumableGenerator, TakesNewTarget = !info.IsOsr && info.Toplevel.Bytecode.IncomingNewTargetOrGeneratorRegister.IsValid, OsrValues = info.IsOsr ? info.Toplevel.Bytecode.RegisterCount + 1 : 0,
            SeesExtraArguments = !MaglevFastCalls.IgnoresExtraArguments(info.Toplevel.SharedFunctionInfo, info.Toplevel.Bytecode),
        };
        for (int pass = 0; ; pass++)
        {
            try { Generate(); }
            catch (V8Sharp.Codegen.X64.JumpTooFarException) when (!_longJumps) { _longJumps = _again = true; }
            if (!_again) break;
            if (pass == 20) throw Unsupported("no allocation after 20 passes");
        }
        Finish();
    }

    void Finish()
    {
        // (What the exits' data refers to lives as long as the code too: the collector does not look into thousands of them.)
        foreach (DeoptPoint point in _points)
        {
            foreach (DeoptFrameData f in point.Frames)
            {
                _constants.Add(f.Function.Ptr); _constants.Add(f.Shared.Ptr); _constants.Add(f.Bytecode.Ptr); _constants.Add(f.FeedbackVector.Ptr); _constants.Add(f.Constants.Ptr);
            }
            if (point.CapturedObjects is { } captured)
                foreach (CapturedObjectData o in captured) { _constants.Add(o.AllocatedMap.Ptr); _constants.Add(o.Map.Ptr); _constants.Add(o.FieldConstants.Ptr); }
        }
        _constants.Remove(0);
        foreach ((int patch, SiteFrame[] site) in _sites) _.A.PatchNumber(patch, Machine.Add(site, State));
        _machine.Size = _.A.PcOffset;
        code.DeoptPoints = _points.ToArray();
        code.SpeculationFeedback = _speculation.ToArray();
        code.MaxScratchSize = _maxScratch;
        nint address = _.Finish();
        if (address == 0) throw Unsupported("no executable memory left");
        Machine.Keep(State, address, _machine.Size, _constants);
        _machine.Address = address;
        if (s_dump is not null) Dump(address);
        if (info.IsOsr) { code.Machine = _machine; Machine.InstallOsr(_machine, info.Toplevel.Bytecode.RegisterCount); }
        else Machine.Install(_machine);
        if (_isolate.Flags.trace_maglev_native) Console.WriteLine($"[maglev machine {MaglevCompiler.DebugName(info.Toplevel.SharedFunctionInfo)}{(info.IsOsr ? " OSR" : "")}: {_machine.Size} bytes at {address:x}]");
    }

    /// <summary>V8SHARP_MACHINE_DUMP: a directory for the code of each function and what node each part is of (--print-maglev-code).</summary>
    static readonly string? s_dump = Environment.GetEnvironmentVariable("V8SHARP_MACHINE_DUMP");
    readonly List<(int, string)> _notes = [];

    void Note(string text) { if (s_dump is not null) _notes.Add((_.A.PcOffset, text)); }

    string Describe(NodeBase n, BlockInfo _)
    {
        string Name(ValueNode v) => v.IsConstant ? "constant" : V(v) is var x ? $"n{x.At}{(x.Reg >= 0 ? ":r" + x.Reg : "")}{(x.Slot != -1 ? ":s" + x.Slot : "")}" : "";
        return $"{(n is ValueNode v ? "n" + V(v).At + " = " : "")}{n.Opcode}({string.Join(", ", n.Inputs.Select(Name))}) {n.Int0} {(n.Obj0 as CallBuiltinInfo)?.Name}";
    }

    void Dump(nint address)
    {
        string name = Path.Combine(s_dump!, $"{address:x}-{MaglevCompiler.DebugName(info.Toplevel.SharedFunctionInfo)}");
        File.WriteAllBytes(name + ".bin", new ReadOnlySpan<byte>((void*)address, _machine.Size).ToArray());
        File.WriteAllLines(name + ".txt", _notes.Select(static n => $"{n.Item1:x} {n.Item2}"));
    }

    // ---- Interpreter registers in memory -----------------------------------------------------------------------

    /// <summary>Parameters that are assigned: their new values go to the frame too, where function.arguments reads them.</summary>
    readonly HashSet<int> _writtenParameters = [];

    void FindWindows()
    {
        void Need(Node n, int register, int count)
        {
            MaglevCompilationUnit unit = n.Unit ?? info.Toplevel;
            if (register < 0) throw Unsupported($"a parameter's register for {(n.Obj0 as CallBuiltinInfo)?.Name ?? n.Opcode.ToString()}");
            _windows[unit] = Math.Max(_windows.GetValueOrDefault(unit), register + count);
        }
        foreach (BasicBlock b in _blocks)
            foreach (Node n in b.Nodes)
            {
                if (n.Opcode == Opcode.StoreRegister && n.Int0 < 0) { if (n.Unit is not { IsInline: true }) _writtenParameters.Add(n.Int0); continue; }
                if (n.Opcode is Opcode.StoreRegister or Opcode.LoadRegister) Need(n, n.Int0, 1);
                if (n.Obj0 is not CallBuiltinInfo c) continue;
                if (c.Method.Name != nameof(MaglevBuiltins.CreateInlinedArguments)) foreach ((Register r, ValueNode x) in c.RegisterStores)
                {
                    // (Parameters go where they already are.)
                    if (r.Index >= 0) Need(n, r.Index, 1);
                    else if (x.Opcode != Opcode.InitialValue || x.Int0 != r.Index)
                    {
                        if (n.Unit is { IsInline: true }) throw Unsupported("another value for a parameter of an inlined function");
                        _writtenParameters.Add(r.Index);
                    }
                }
                foreach (Register r in c.RegisterOutputs) Need(n, r.Index, 1);
                if (c.Method.Name != nameof(MaglevBuiltins.CreateInlinedArguments)) foreach (BuiltinArg a in c.Args)
                    if (a.Kind is BuiltinArgKind.RegisterIndex or BuiltinArgKind.RegisterRef)
                    {
                        if (a.Index < 0) _copies = Math.Max(_copies, c.RegisterStores.Length + 3); else Need(n, a.Index, 3);
                    }
            }
        foreach (MaglevCompilationUnit u in _windows.Keys.ToArray()) { int size = _windows[u]; _windows[u] = _window; _window += size; }
        _copyWindow = _window;
        _window += _copies;
    }

    int WindowIndex(Node n, int register) => register < 0 ? _copyWindow + register - ParameterList(n) : _windows[n.Unit ?? info.Toplevel] + register;

    /// <summary>A list of registers that are parameters is copied for the builtin that reads it.</summary>
    int _copyWindow, _copies;
    static int ParameterList(Node n)
    {
        foreach (BuiltinArg a in ((CallBuiltinInfo)n.Obj0!).Args) if (a.Kind is BuiltinArgKind.RegisterIndex or BuiltinArgKind.RegisterRef && a.Index < 0) return a.Index;
        return 0;
    }

    // ---- Liveness ----------------------------------------------------------------------------------------------

    /// <summary>The values an exit's frames read.</summary>
    static void DeoptValues(DeoptInfo d, Action<ValueNode> use)
    {
        void One(ValueNode v)
        {
            if (v.IsConstant) return;
            if (!IsElided(v)) { use(v); return; }
            if (IsElidedArguments(v)) return;
            VirtualObject o = d.TopFrame.VirtualObjects.Find((InlinedAllocation)v) ?? throw Unsupported("no virtual object of an elided allocation");
            foreach (ValueNode f in o.Slots) One(f);
        }
        for (DeoptFrame? f = d.TopFrame; f is not null; f = f.Parent)
        {
            var frame = (InterpretedDeoptFrame)f;
            foreach ((Register _, ValueNode v) in frame.Values) One(v);
            if (frame.Unit.IsInline && frame.Unit.Function.Ptr == 0) One(frame.Closure);
        }
    }

    static BasicBlock? CatchBlock(NodeBase n) => n.ExceptionHandler is { CatchState.Block: { IsDead: false } b } ? b : null;

    bool IsDead(Node n) => n is ValueNode v && V(v).LastUse < 0 &&
        (n.Properties & (OpProperties.kEagerDeopt | OpProperties.kCanWrite | OpProperties.kCall | OpProperties.kNotIdempotent | OpProperties.kCanThrow | OpProperties.kLazyDeopt)) == 0;

    static IEnumerable<ValueNode> Inputs(NodeBase n)
    {
        if (n is InlinedAllocation) yield break;
        if (n.Opcode == Opcode.EnterInlinedFrame)
        {
            if (Context(n) is { IsConstant: false } c) yield return c;
            yield break;
        }
        // (A stack walk reads the receiver and the closure of an inlined function.)
        if (n.IsCall || n.CanThrow)
            for (MaglevCompilationUnit? u = n.Unit; u is { IsInline: true }; u = u.Caller)
            {
                if (u.EntryNode is { } entry && entry.Inputs[0] is { IsConstant: false, Representation: Rep.kTagged } receiver && !IsElided(receiver)) yield return receiver;
                if (u.Function.Ptr == 0 && u.Closure is { IsConstant: false } closure) yield return closure;
                if (u.EntryNode is not null) foreach (ValueNode a in InlinedArguments(n, u)) if (!a.IsConstant && !IsElided(a)) yield return a;
            }
        if (n.Obj0 is CallBuiltinInfo { Method.Name: nameof(MaglevBuiltins.CreateInlinedArguments) })
        {
            MaglevCompilationUnit u = n.Unit!;
            for (int i = 0; i < u.Argc; i++) if (u.EntryNode!.Inputs[1 + i] is { IsConstant: false } a) yield return a;
            if (u.Function.Ptr == 0 && u.Closure is { IsConstant: false } closure) yield return closure;
        }
        foreach (ValueNode i in n.Inputs) if (!i.IsConstant) { if (IsElidedArguments(i) && n.Obj0 is CallBuiltinInfo { ForwardsArguments: true }) continue; if (IsElided(i)) throw Unsupported("a use of an elided allocation by " + n.Opcode); yield return i; }
    }

    /// <summary>What function.arguments of an inlined function shows at a call: the parameters' current values, then the other arguments.</summary>
    static ValueNode[] InlinedArguments(NodeBase n, MaglevCompilationUnit u)
    {
        if (u.Argc == 0 || u.SharedFunctionInfo.LanguageMode == Common.LanguageMode.Strict) return [];
        InterpretedDeoptFrame? frame = null;
        for (DeoptFrame? f = (n.LazyDeoptInfo ?? (DeoptInfo?)n.EagerDeoptInfo)?.TopFrame; f is not null; f = f.Parent)
            if (((InterpretedDeoptFrame)f).Unit == u) { frame = (InterpretedDeoptFrame)f; break; }
        var values = new ValueNode[u.Argc];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = u.EntryNode!.Inputs[1 + i];
            if (frame is null || i >= u.ParameterCount - 1) continue;
            int r = Interpreter.Register.FromParameterIndex(1 + i).Index;
            foreach ((Register register, ValueNode v) in frame.Values) if (register.Index == r) values[i] = v;
        }
        return values;
    }

    /// <summary>The context an inlined function starts with.</summary>
    static ValueNode Context(NodeBase enter) => enter.Inputs[enter.Inputs.Length - 2 - enter.Int2];

    void Number()
    {
        int pos = 0;
        foreach (BasicBlock b in _blocks)
        {
            var i = _info[b] = new BlockInfo { Start = pos++, Index = _info.Count };
            foreach (Phi p in b.Phis) V(p).At = i.Start;
            foreach (Node n in b.Nodes) { if (n is ValueNode v) V(v).At = pos; pos++; }
            i.End = pos++;
        }
        foreach (BasicBlock b in _blocks)
            foreach (BasicBlock s in b.Successors())
            {
                if (!_info.TryGetValue(s, out BlockInfo? to)) throw Unsupported("an edge to a dead block");
                if (to.Index <= _info[b].Index) to.LoopEnd = Math.Max(to.LoopEnd, _info[b].End);
            }
        // Which values are live at each block's start.
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int k = _blocks.Count - 1; k >= 0; k--)
            {
                BasicBlock b = _blocks[k];
                var live = new HashSet<Val>();
                foreach (BasicBlock s in b.Successors())
                {
                    live.UnionWith(_info[s].LiveIn);
                    int edge = s.Phis.Count > 0 ? s.PredecessorIndexOf(b) : 0;
                    foreach (Phi p in s.Phis) Use(p.Inputs[edge]);
                }
                void Use(ValueNode v) { if (!v.IsConstant) { if (IsElided(v)) throw Unsupported("an elided allocation in a phi"); live.Add(V(v)); } }
                if (b.Control!.EagerDeoptInfo is { } cd) DeoptValues(cd, Use);
                foreach (ValueNode i in Inputs(b.Control)) Use(i);
                for (int n = b.Nodes.Count - 1; n >= 0; n--)
                {
                    Node node = b.Nodes[n];
                    if (IsElided(node as ValueNode ?? s_none)) continue;
                    if (node.LazyDeoptInfo is { } lazy) DeoptValues(lazy, Use);
                    if (node is ValueNode v) live.Remove(V(v));
                    foreach (ValueNode i in Inputs(node)) Use(i);
                    if (node.EagerDeoptInfo is { } eager) DeoptValues(eager, Use);
                    if (CatchBlock(node) is { } c)
                    {
                        live.UnionWith(_info[c].LiveIn);
                        foreach (Phi p in c.Phis) if (p.Inputs.Length > 0) Use(p.Inputs[node.ExceptionHandler!.ThrowIndex]);
                    }
                }
                foreach (Phi p in b.Phis) live.Remove(V(p));
                if (live.Count != _info[b].LiveIn.Count) { _info[b].LiveIn = live; changed = true; }
            }
        }
        // Where each is used: a use far ahead gives up its register first.
        foreach (BasicBlock b in _blocks)
        {
            BlockInfo bi = _info[b];
            foreach (Val v in bi.LiveIn) v.LastUse = Math.Max(v.LastUse, bi.Start);
            void Use(ValueNode v, int at) { if (v.IsConstant) return; Val x = V(v); x.Uses.Add(at); x.LastUse = Math.Max(x.LastUse, at); }
            int at = bi.Start + 1;
            foreach (Node node in b.Nodes)
            {
                int p = at++;
                if (IsElided(node as ValueNode ?? s_none)) continue;
                foreach (ValueNode i in Inputs(node)) Use(i, p);
                if (node.EagerDeoptInfo is { } eager) DeoptValues(eager, v => Use(v, p));
                if (node.LazyDeoptInfo is { } lazy) DeoptValues(lazy, v => { if (!ReferenceEquals(v, node)) Use(v, p); });
                if (CatchBlock(node) is { } c) foreach (Phi f in c.Phis) if (f.Inputs.Length > 0) Use(f.Inputs[node.ExceptionHandler!.ThrowIndex], p);
            }
            foreach (ValueNode i in Inputs(b.Control!)) Use(i, bi.End);
            if (b.Control!.EagerDeoptInfo is { } cd) DeoptValues(cd, v => Use(v, bi.End));
            foreach (BasicBlock s in b.Successors())
            {
                foreach (Val v in _info[s].LiveIn) v.LastUse = Math.Max(v.LastUse, bi.End);
                if (s.Phis.Count > 0) { int edge = s.PredecessorIndexOf(b); foreach (Phi p in s.Phis) Use(p.Inputs[edge], bi.End); }
            }
        }
        foreach (BlockInfo l in _info.Values) if (l.LoopEnd >= 0) foreach (Val v in l.LiveIn) v.LastUse = Math.Max(v.LastUse, l.LoopEnd);
        foreach (Val v in _vals.Values) v.Uses.Sort();
    }
    static readonly ValueNode s_none = new(Opcode.Identity, Rep.kTagged);

    // ---- Registers ---------------------------------------------------------------------------------------------

    /// <summary>The value has to be in its slot here: if its definition did not store it, this pass is for nothing.</summary>
    void Need(Val v)
    {
        if (v.Spill || v.Slot < -1) return;
        v.Spill = true;
        _again = true;
    }

    int SlotOf(Val v) { if (v.Slot == -1) v.Slot = _slots++; return v.Slot; }

    Loc LocOf(Val v)
    {
        if (v.Reg >= 0) return Loc.R(v.Reg);
        Need(v);
        return Loc.S(SlotOf(v));
    }

    void Drop(int r) { if (_regs[r] is { } v) { v.Reg = -1; _regs[r] = null; } }

    void Hold(Val v, int r)
    {
        if (v.Reg >= 0) _regs[v.Reg] = null;
        Drop(r);
        _regs[r] = v;
        v.Reg = r;
    }

    /// <summary>A register for a new value, from a value that is used last if none is free.</summary>
    int Take(bool isFloat)
    {
        int best = -1, far = -1;
        foreach (int r in isFloat ? Masm.FloatRegisters : Masm.General)
        {
            if (((_locked | _temps) >> r & 1) != 0) continue;
            if (_regs[r] is not { } v) { best = r; break; }
            int next = v.NextUse(_pos);
            if (next == int.MaxValue) next--;
            if (next > far) { far = next; best = r; }
        }
        if (best < 0) throw Unsupported("a node with too many registers");
        if (_regs[best] is { } old) { if (old.LastUse >= _pos) Need(old); Drop(best); }
        return best;
    }

    int Temp(bool isFloat = false) { int r = Take(isFloat); _temps |= 1u << r; return r; }

    void LoadLoc(int r, Loc from, bool isFloat)
    {
        if (from.Kind == Loc.Kinds.Register) _.Move(r, from.Index);
        else if (isFloat) _.Load64(r, Masm.FramePointer, Loc.OffsetOf(from.Index));
        else _.Load(r, Masm.FramePointer, Loc.OffsetOf(from.Index));
    }

    /// <summary>The value in a register of its own representation, which stays until the node is done.</summary>
    int Register(ValueNode n)
    {
        Val v = V(n);
        if (v.Reg < 0)
        {
            Loc from = LocOf(v);
            int r = Take(v.IsFloat);
            LoadLoc(r, from, v.IsFloat);
            Hold(v, r);
        }
        _locked |= 1u << v.Reg;
        return v.Reg;
    }

    uint Constant(JSValue v)
    {
        uint w = v._v;
        if (w != 0 && (w & 1) == 0) _constants.Add(w);
        return w;
    }
    int Constant(HeapObject o) { if (o.Ptr != 0) _constants.Add(o.Ptr); return (int)o.Ptr; }

    int Int(ValueNode n)
    {
        if (n.TryGetInt32Constant(out int c)) { int t = Temp(); _.ImmediateKeepFlags(t, c); return t; }
        if (n.IsConstant)
        {
            if (!n.TryGetFloat64Constant(out double d)) throw Unsupported("a constant that is no number as an int32");
            int t = Temp(); _.ImmediateKeepFlags(t, JSValue.TruncateToInt32(d)); return t;
        }
        int r = Register(n);
        if (n.Representation is Rep.kInt32 or Rep.kUint32) return r;
        if (n.Representation == Rep.kTagged)
        {
            // (A number that is known to be an int32.)
            int t = Temp();
            UntagInt(t, r, default);
            return t;
        }
        throw Unsupported("a double as an int32");
    }

    int Float(ValueNode n)
    {
        if (n.TryGetFloat64Constant(out double d)) { int t = Temp(true); _.FloatImmediate(t, d); return t; }
        if (n.IsConstant) throw Unsupported("a constant that is no number as a double");
        int r = Register(n);
        if (V(n).IsFloat) return r;
        int f = Temp(true);
        switch (n.Representation)
        {
            case Rep.kInt32: _.IntToFloat(f, r); break;
            case Rep.kUint32: _.UintToFloat(f, r); break;
            case Rep.kTagged: TaggedToFloat(f, r, default); break;
            default: throw Unsupported("a bit as a double");
        }
        return f;
    }

    int Tagged(ValueNode n)
    {
        if (n.IsConstant) { int t = Temp(); _.ImmediateKeepFlags(t, (int)Constant(n.ConstantValue())); return t; }
        int r = Register(n);
        if (n.Representation == Rep.kTagged) return r;
        int d = Temp();
        Tag(d, r, n.Representation);
        return d;
    }

    void Tag(int d, int r, Rep from)
    {
        switch (from)
        {
            case Rep.kInt32: TagInt(d, r); break;
            case Rep.kUint32: TagUint(d, r); break;
            case Rep.kBit: _.ImmediateKeepFlags(Masm.Scratch, (int)JSValue.True._v); _.ImmediateKeepFlags(d, (int)JSValue.False._v); _.CompareImmediate(r, 0); _.Select(Cond.NotZero, d, Masm.Scratch); break;
            default: TagFloat(d, r, from == Rep.kHoleyFloat64); break;
        }
    }

    /// <summary>The register of a node's value. Its inputs keep theirs until the node is done.</summary>
    int Define(ValueNode n)
    {
        Val v = V(n);
        int r = Take(v.IsFloat);
        _regs[r] = v;
        v.Reg = r;
        _locked |= 1u << r;
        return r;
    }

    /// <summary>Like <see cref="Define"/>, but the output may take the register of an input that is not used again.</summary>
    int DefineOver(ValueNode n)
    {
        for (int r = 0; r < 32; r++) if (_regs[r] is { } v && v.LastUse <= _pos) { Drop(r); _locked &= ~(1u << r); }
        _temps = 0;
        return Define(n);
    }

    /// <summary>After a node: its value into its slot if it needs to be there, and the registers of dead values free.</summary>
    void Done(Node n)
    {
        if (n is ValueNode v && _vals.TryGetValue(v, out Val? x) && x.Reg >= 0) StoreIfNeeded(x);
        _locked = _temps = 0;
        for (int r = 0; r < 32; r++) if (_regs[r] is { } u && u.LastUse <= _pos) Drop(r);
    }

    void StoreIfNeeded(Val v)
    {
        if (!v.Spill || v.Slot < -1) return;
        int offset = Loc.OffsetOf(SlotOf(v));
        if (v.IsFloat) _.Store64(Masm.FramePointer, offset, v.Reg); else _.Store(Masm.FramePointer, offset, v.Reg);
    }

    // ---- Blocks and edges --------------------------------------------------------------------------------------

    void Generate()
    {
        _ = new Masm();
        _.A.LongJumps = _longJumps;
        _notes.Clear();
        _again = false;
        _slots = 0; _outgoing = Masm.ShadowSpace; Array.Fill(_saveSlots, -1);
        _deferred = []; _exits = []; _sites = []; _points = []; _pointOf = []; _speculation = [];
        _maxScratch = 0;
        foreach (Val v in _vals.Values) { v.Reg = -1; v.Slot = -1; }
        Array.Clear(_regs);
        _converted.Clear();
        _locked = _temps = 0;
        foreach (BlockInfo b in _info.Values) { b.Label = _.NewLabel(); b.Registers = null; }
        _epilogue = _.NewLabel();

        _.Enter();
        int frame = _.ReserveFrame();
        Prologue();
        Label clear = _.NewLabel(), cleared = _.NewLabel();
        _.Jump(clear);
        _.Bind(cleared);
        for (int i = 0; i < _blocks.Count; i++)
        {
            BasicBlock b = _blocks[i];
            _next = i + 1 < _blocks.Count ? _blocks[i + 1] : null;
            BlockInfo bi = _info[b];
            _pos = bi.Start;
            if (i > 0) Enter(b, bi);
            _.Bind(bi.Label);
            Note($"---- b{bi.Index}");
            foreach (Phi p in b.Phis)
            {
                Val v = V(p);
                if (v.Reg >= 0) StoreIfNeeded(v);
            }
            foreach (Node n in b.Nodes)
            {
                _pos++;
                if (IsElided(n as ValueNode ?? s_none) || n.TrackedStore && IsElided(n.Inputs[0]) || IsDead(n)) continue;
                Note(Describe(n, bi));
                Emit(n);
                Done(n);
            }
            _pos = bi.End;
            Note($"{Describe(b.Control!, bi)} -> {string.Join(", ", b.Successors().Select(x => "b" + _info[x].Index))}");
            EmitControl(b, b.Control!);
            _locked = _temps = 0;
        }
        Note("---- epilogue");
        Epilogue();
        Note("---- deferred");
        for (int i = 0; i < _deferred.Count; i++) _deferred[i]();
        Note("---- exits");
        foreach ((Label label, MachineExit exit) in _exits)
        {
            _.Bind(label);
            _.ImmediateKeepFlags(Masm.Scratch, _again ? 0 : Machine.Add(exit, State));
            _.Call(Machine.DeoptStub);
            _.Jump(_epilogue);
        }
        int size = 40 + 8 * _slots + _outgoing + 15 & ~15;
        _.PatchFrame(frame, size);
        // The collector looks at every slot, and one that is not written yet would keep alive whatever an
        // earlier call left there (Maglev's prologue clears the tagged slots too).
        _.Bind(clear);
        _.Clear(Masm.FramePointer, -size, MachineFrame.kFirstSlot + 8);
        _.Jump(cleared);
    }

    /// <summary>The registers at a block's start, as its first edge decided.</summary>
    void Enter(BasicBlock b, BlockInfo bi)
    {
        for (int r = 0; r < 32; r++) Drop(r);
        if (bi.Registers is null)
        {
            // A catch block (or one nothing reaches): everything is in its slot.
            foreach (Val v in bi.LiveIn) Need(v);
            foreach (Phi p in b.Phis) { Val v = V(p); if (v.LastUse >= 0) { Need(v); SlotOf(v); } }
            return;
        }
        for (int r = 0; r < 32; r++) if (bi.Registers[r] is { } v) { _regs[r] = v; v.Reg = r; }
    }

    /// <summary>The moves that take the current registers to what a block starts with.</summary>
    List<(Loc To, Loc From, bool IsFloat)> Arrive(BasicBlock from, BasicBlock to)
    {
        BlockInfo ti = _info[to];
        int index = to.Phis.Count > 0 ? to.PredecessorIndexOf(from) : 0;
        bool back = ti.Index <= _info[from].Index;
        if (ti.Registers is null)
        {
            if (back) throw Unsupported("a loop entered at its end");
            Val?[] at = ti.Registers = new Val?[32];
            for (int r = 0; r < 32; r++)
            {
                if (_regs[r] is not { } v || !ti.LiveIn.Contains(v)) continue;
                if (ti.LoopEnd >= 0 && v.NextUse(ti.Start) > ti.LoopEnd) { Need(v); continue; }
                at[r] = v;
            }
            foreach (Phi p in to.Phis)
            {
                Val v = V(p);
                if (v.LastUse < 0) continue;
                ValueNode input = p.Inputs[index];
                int r = !input.IsConstant && V(input) is { Reg: >= 0 } x && x.IsFloat == v.IsFloat ? x.Reg : -1;
                if (r < 0 || at[r] is not null) { r = -1; foreach (int c in v.IsFloat ? Masm.FloatRegisters : Masm.General) if (at[c] is null) { r = c; break; } }
                if (r < 0) { Need(v); continue; }
                at[r] = v;
            }
        }
        var moves = new List<(Loc, Loc, bool)>();
        for (int r = 0; r < 32; r++)
        {
            if (ti.Registers[r] is not { } v || v.Node is Phi p && to.Phis.Contains(p)) continue;
            Loc at = LocOf(v);
            if (at != Loc.R(r)) moves.Add((Loc.R(r), at, v.IsFloat));
        }
        foreach (Phi p in to.Phis)
        {
            Val v = V(p);
            if (v.LastUse < 0) continue;
            int r = Array.IndexOf(ti.Registers, v);
            Loc at = r >= 0 ? Loc.R(r) : Loc.S(SlotOf(v));
            if (_converted.TryGetValue(p, out int c)) { if (at != Loc.R(c)) moves.Add((at, Loc.R(c), v.IsFloat)); }
            else Move(moves, at, p.Inputs[index], p.Representation);
        }
        return moves;
    }

    /// <summary>A move of a phi's input. Representations differ only between an int32 and a uint32, and the two doubles.</summary>
    void Move(List<(Loc, Loc, bool)> moves, Loc to, ValueNode input, Rep representation)
    {
        bool isFloat = representation is Rep.kFloat64 or Rep.kHoleyFloat64;
        if (input.IsConstant)
        {
            if (isFloat)
            {
                if (!input.TryGetFloat64Constant(out double d)) throw Unsupported("a phi of doubles with another constant");
                _floatConstants.Add(d);
                moves.Add((to, new Loc(Loc.Kinds.Constant, _floatConstants.Count - 1), true));
            }
            else if (representation == Rep.kTagged) moves.Add((to, Loc.C(Constant(input.ConstantValue())), false));
            else if (input.TryGetInt32Constant(out int i)) moves.Add((to, Loc.C((uint)i), false));
            else throw Unsupported("a phi of integers with another constant");
            return;
        }
        Val v = V(input);
        if (!SameWords(input.Representation, representation)) throw Unsupported($"a phi of {representation} with a {input.Representation}");
        Loc from = LocOf(v);
        if (from != to) moves.Add((to, from, isFloat));
    }
    readonly List<double> _floatConstants = [];
    readonly Dictionary<Phi, int> _converted = new(ReferenceEqualityComparer.Instance);

    static bool SameWords(Rep a, Rep b) => a == b || (a is Rep.kFloat64 or Rep.kHoleyFloat64) && (b is Rep.kFloat64 or Rep.kHoleyFloat64)
        || (a is Rep.kInt32 or Rep.kUint32) && (b is Rep.kInt32 or Rep.kUint32);

    /// <summary>Moves that happen at once. Uses the scratch registers.</summary>
    void Emit(List<(Loc To, Loc From, bool IsFloat)> moves)
    {
        var left = new List<(Loc To, Loc From, bool IsFloat)>();
        var constants = new List<(Loc To, Loc From, bool IsFloat)>();
        foreach (var m in moves) (m.From.Kind == Loc.Kinds.Constant ? constants : left).Add(m);
        while (left.Count > 0)
        {
            bool any = false;
            for (int i = 0; i < left.Count; i++)
            {
                var m = left[i];
                if (left.Exists(o => o.From == m.To && o != m)) continue;
                One(m.To, m.From, m.IsFloat);
                left.RemoveAt(i--);
                any = true;
            }
            if (any) continue;
            // A cycle: one value waits in a scratch register.
            var c = left[0];
            int scratch = c.IsFloat ? Masm.FloatScratch : Masm.Scratch;
            One(Loc.R(scratch), c.From, c.IsFloat);
            for (int i = 0; i < left.Count; i++) if (left[i].From == c.From) left[i] = (left[i].To, Loc.R(scratch), left[i].IsFloat);
            // (one cycle at a time: finish it before another needs the register)
            while (left.Exists(o => o.From == Loc.R(scratch)))
            {
                int i = left.FindIndex(o => !left.Exists(p => p.From == o.To && p != o));
                One(left[i].To, left[i].From, left[i].IsFloat);
                left.RemoveAt(i);
            }
        }
        foreach (var m in constants)
        {
            if (m.IsFloat)
            {
                int r = m.To.Kind == Loc.Kinds.Register ? m.To.Index : Masm.FloatScratch2;
                _.FloatImmediate(r, _floatConstants[m.From.Index]);
                if (m.To.Kind == Loc.Kinds.Slot) _.Store64(Masm.FramePointer, Loc.OffsetOf(m.To.Index), r);
            }
            else if (m.To.Kind == Loc.Kinds.Register) _.Immediate(m.To.Index, m.From.Index);
            else _.StoreImmediate(Masm.FramePointer, Loc.OffsetOf(m.To.Index), m.From.Index);
        }

        void One(Loc to, Loc from, bool isFloat)
        {
            if (to.Kind == Loc.Kinds.Register) { LoadLoc(to.Index, from, isFloat); return; }
            int r = from.Kind == Loc.Kinds.Register ? from.Index : isFloat ? Masm.FloatScratch2 : Masm.Scratch2;
            if (from.Kind != Loc.Kinds.Register) LoadLoc(r, from, isFloat);
            if (isFloat) _.Store64(Masm.FramePointer, Loc.OffsetOf(to.Index), r); else _.Store(Masm.FramePointer, Loc.OffsetOf(to.Index), r);
        }
    }

    void JumpTo(BasicBlock from, BasicBlock to)
    {
        EmitEdge(from, to);
        if (!ReferenceEquals(to, _next)) _.Jump(_info[to].Label);
    }

    bool NeedsConversion(BasicBlock from, BasicBlock to)
    {
        if (to.Phis.Count == 0) return false;
        int edge = to.PredecessorIndexOf(from);
        foreach (Phi p in to.Phis)
            if (V(p).LastUse >= 0 && p.Inputs[edge] is { IsConstant: false } x && !SameWords(x.Representation, p.Representation)) return true;
        return false;
    }

    /// <summary>The code of an edge: phi inputs of another representation are converted first.</summary>
    void EmitEdge(BasicBlock from, BasicBlock to)
    {
        _locked = _temps = 0;
        if (NeedsConversion(from, to))
        {
            int edge = to.PredecessorIndexOf(from);
            foreach (Phi p in to.Phis)
            {
                ValueNode x = p.Inputs[edge];
                if (V(p).LastUse < 0 || x.IsConstant || SameWords(x.Representation, p.Representation)) continue;
                _converted[p] = p.Representation switch { Rep.kTagged => Tagged(x), Rep.kFloat64 or Rep.kHoleyFloat64 => Float(x), Rep.kInt32 or Rep.kUint32 => Int(x), _ => throw Unsupported($"a phi of {p.Representation} with a {x.Representation}") };
            }
        }
        Emit(Arrive(from, to));
        _converted.Clear();
        _locked = _temps = 0;
    }

    /// <summary>The code of an edge out of a branch, or null if it is only the jump.</summary>
    Action? Edge(BasicBlock from, BasicBlock to)
    {
        if (!NeedsConversion(from, to)) return Arrive(from, to) is { Count: > 0 } moves ? () => Emit(moves) : null;
        return () =>
        {
            var regs = (Val?[])_regs.Clone();
            EmitEdge(from, to);
            // (the other edge starts with the registers as they were)
            for (int r = 0; r < 32; r++) Drop(r);
            for (int r = 0; r < 32; r++) if (regs[r] is { } v) { _regs[r] = v; v.Reg = r; }
        };
    }

    /// <summary>A conditional branch after a comparison.</summary>
    void Branch(BasicBlock from, Cond c, BasicBlock t, BasicBlock f, bool falseIfUnordered = false)
    {
        Action? toTrue = Edge(from, t), toFalse = Edge(from, f);
        Label trueLabel = toTrue is not null ? _.NewLabel() : _info[t].Label, falseLabel = toFalse is not null ? _.NewLabel() : _info[f].Label;
        if (falseIfUnordered) _.JumpUnordered(falseLabel);
        if (toTrue is null && ReferenceEquals(t, _next) && toFalse is null) { _.Jump(Masm.Negate(c), falseLabel); return; }
        _.Jump(c, trueLabel);
        FinishBranch(t, f, trueLabel, falseLabel, toTrue, toFalse);
    }

    /// <summary>A branch whose code jumps to one of two labels, or falls through to the false one.</summary>
    void Branch(BasicBlock from, BasicBlock t, BasicBlock f, Action<Label, Label> test)
    {
        Action? toTrue = Edge(from, t), toFalse = Edge(from, f);
        Label trueLabel = toTrue is not null ? _.NewLabel() : _info[t].Label, falseLabel = toFalse is not null ? _.NewLabel() : _info[f].Label;
        test(trueLabel, falseLabel);
        FinishBranch(t, f, trueLabel, falseLabel, toTrue, toFalse);
    }

    void FinishBranch(BasicBlock t, BasicBlock f, Label trueLabel, Label falseLabel, Action? toTrue, Action? toFalse)
    {
        if (toFalse is not null) { _.Bind(falseLabel); toFalse(); }
        if (toTrue is not null || !ReferenceEquals(f, _next)) _.Jump(_info[f].Label);
        if (toTrue is not null) { _.Bind(trueLabel); toTrue(); if (!ReferenceEquals(t, _next)) _.Jump(_info[t].Label); }
    }

    // ---- Exits -------------------------------------------------------------------------------------------------

    /// <summary>The label of an exit to the interpreter, with the values where they are now.</summary>
    Label Exit(NodeBase n) => Exit(n.EagerDeoptInfo!, null);

    Label Exit(DeoptInfo d, ValueNode? result)
    {
        var (index, values, resultSlot) = PointFor(d, result);
        int reason = d is EagerDeoptInfo e ? ReasonCode(e) : 0;
        var at = new List<(int, Loc, Rep)>();
        foreach ((int slot, ValueNode v) in values) at.Add((slot, LocOf(V(v)), v.Representation));
        if (resultSlot >= 0) at.Add((resultSlot, Loc.R(result!.Representation is Rep.kFloat64 or Rep.kHoleyFloat64 ? Masm.FloatResult : Masm.Result), result.Representation));
        Label label = _.NewLabel();
        _exits.Add((label, new MachineExit { Code = _machine, DeoptIndex = index, Reason = reason, Values = at.ToArray() }));
        return label;
    }

    int ReasonCode(EagerDeoptInfo d)
    {
        int feedback = 0;
        if (d.HoistedUntagging) feedback = Deoptimizer.Deoptimizer.kHoistedUntaggingFeedback;
        else if (d.FeedbackToUpdate is { Ptr: not 0 } vector)
        {
            int i = _speculation.IndexOf((vector, d.FeedbackSlotToUpdate));
            Constant(vector);
            if (i < 0) { i = _speculation.Count; _speculation.Add((vector, d.FeedbackSlotToUpdate)); }
            feedback = i + 1;
        }
        return (int)d.Reason | feedback << 16;
    }

    /// <summary>The frames of an exit, with the scratch slots its values go to (MaglevNativeCodeGenerator.DeoptPointFor).</summary>
    (int Index, List<(int, ValueNode)> Values, int Result) PointFor(DeoptInfo d, ValueNode? result)
    {
        if (_pointOf.TryGetValue((d, result is not null), out var known)) return known;
        var frames = new List<InterpretedDeoptFrame>();
        for (DeoptFrame? f = d.TopFrame; f is not null; f = f.Parent) frames.Add((InterpretedDeoptFrame)f);
        frames.Reverse();
        var values = new List<(int, ValueNode)>();
        int next = 0;
        int Slot(ValueNode v)
        {
            foreach ((int s, ValueNode o) in values) if (ReferenceEquals(o, v)) return s;
            values.Add((next, v));
            return next++;
        }
        var captured = new List<(InlinedAllocation, CapturedObjectData)>();
        var data = new DeoptFrameData[frames.Count];
        for (int i = 0; i < data.Length; i++)
        {
            InterpretedDeoptFrame f = frames[i];
            MaglevCompilationUnit unit = f.Unit;
            int n = f.Values.Length;
            var registers = new Register[n];
            var slots = new int[n];
            HeapArray<JSValue> constants = default;
            bool[]? isConstant = null;
            int[]? capturedRefs = null;
            ArgumentsObjectKind[]? materialize = null;
            for (int k = 0; k < n; k++)
            {
                registers[k] = f.Values[k].Register;
                slots[k] = -1;
                ValueNode v = f.Values[k].Value;
                if (v.IsConstant)
                {
                    if (isConstant is null) { isConstant = new bool[n]; constants = new HeapArray<JSValue>(n); _constants.Add(constants.Ptr); }
                    constants[k] = v.ConstantValue();
                    isConstant[k] = true;
                }
                else if (IsElidedArguments(v)) (materialize ??= new ArgumentsObjectKind[n])[k] = ((CallBuiltinInfo)v.Obj0!).ArgumentsKind;
                else if (IsElided(v)) (capturedRefs ??= NoRefs(n))[k] = Captured((InlinedAllocation)v, d, captured, Slot);
                else slots[k] = Slot(v);
            }
            data[i] = Ref.Track(new DeoptFrameData
            {
                InliningDepth = unit.InliningDepth, Argc = unit.Argc, IsConstruct = unit.IsConstruct, Function = unit.IsInline ? unit.Function : default,
                ClosureScratchSlot = unit.IsInline && unit.Function.Ptr == 0 ? Slot(f.Closure) : -1,
                Shared = unit.SharedFunctionInfo, Bytecode = unit.Bytecode, FeedbackVector = unit.Feedback,
                BytecodeOffset = f.BytecodeOffset, NextOffset = f.NextOffset,
                Registers = registers, Constants = constants, IsConstant = isConstant, Captured = capturedRefs, Materialize = materialize, ScratchSlots = slots,
            });
        }
        var point = new DeoptPoint
        {
            Kind = d is LazyDeoptInfo ? DeoptimizeKind.kLazy : DeoptimizeKind.kEager,
            Reason = d is EagerDeoptInfo eager ? eager.Reason : DeoptimizeReason.kUnknown,
            Frames = data,
            CapturedObjects = captured.Count > 0 ? captured.ConvertAll(static c => c.Item2).ToArray() : null,
        };
        int resultSlot = -1;
        if (d is LazyDeoptInfo lazy)
        {
            point.ResultLocation = lazy.ResultLocation;
            if (result is not null && lazy.ResultSize == 1) point.ResultScratchIndex = resultSlot = next++;
        }
        _maxScratch = Math.Max(_maxScratch, next);
        _points.Add(Ref.Track(point));
        return _pointOf[(d, result is not null)] = (_points.Count - 1, values, resultSlot);
    }

    static int[] NoRefs(int n) { var a = new int[n]; Array.Fill(a, -1); return a; }

    int Captured(InlinedAllocation allocation, DeoptInfo d, List<(InlinedAllocation, CapturedObjectData)> objects, Func<ValueNode, int> slot)
    {
        for (int i = 0; i < objects.Count; i++) if (ReferenceEquals(objects[i].Item1, allocation)) return i;
        int index = objects.Count;
        VirtualObject o = d.TopFrame.VirtualObjects.Find(allocation) ?? throw Unsupported("no virtual object of an elided allocation");
        int n = o.Slots.Length;
        var data = Ref.Track(new CapturedObjectData { AllocatedMap = allocation.AllocatedMap, Map = o.Map, FieldSlots = new int[n], FieldConstants = new HeapArray<JSValue>(n) });
        _constants.Add(data.FieldConstants.Ptr);
        Constant(allocation.AllocatedMap); Constant(o.Map);
        objects.Add((allocation, data));
        for (int f = 0; f < n; f++)
        {
            ValueNode v = o.Slots[f];
            data.FieldSlots[f] = -1;
            if (v.IsConstant) data.FieldConstants[f] = v.ConstantValue();
            else if (IsElided(v)) (data.FieldCaptured ??= NoRefs(n))[f] = Captured((InlinedAllocation)v, d, objects, slot);
            else data.FieldSlots[f] = slot(v);
        }
        return index;
    }

    /// <summary>Notes the functions that are active at a call, for stack walks.</summary>
    void Site(NodeBase n)
    {
        _sites.Add((_.StorePatchable(Masm.FramePointer, MachineFrame.kSite), SiteOf(n)));
    }

    SiteFrame[] SiteOf(NodeBase n)
    {
        var site = new List<SiteFrame>();
        int pc = n.BytecodeOffset;
        for (MaglevCompilationUnit? u = n.Unit ?? info.Toplevel; u is not null; u = u.Caller)
        {
            Loc closure = Loc.S(Loc.kFunction), receiver = default;
            (Loc, Rep)[] arguments = [];
            if (u.IsInline)
            {
                Node entry = u.EntryNode ?? throw Unsupported("an inlined function without an entry");
                receiver = InSlot(entry.Inputs[0]);
                if (u.Function.Ptr != 0) Constant(u.Function);
                closure = u.Function.Ptr == 0 ? InSlot(u.Closure!) : default;
                arguments = Array.ConvertAll(InlinedArguments(n, u), v => (InSlot(v, true), v.Representation));
            }
            site.Add(new SiteFrame(u.IsInline ? u.Function : default, closure, receiver, pc, u.IsConstruct) { Arguments = arguments });
            pc = u.EntryNode?.BytecodeOffset ?? -1;
        }
        site.Reverse();
        return site.ToArray();
        Loc InSlot(ValueNode v, bool any = false)
        {
            if (v.IsConstant) return Loc.C(Constant(v.ConstantValue()));
            if (v.Representation != Rep.kTagged && !any || IsElided(v)) return Loc.C(0);
            Val x = V(v);
            Need(x);
            return Loc.S(SlotOf(x));
        }
    }
}
