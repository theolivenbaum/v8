// The compiler's graph and its construction from bytecode and feedback, after
// src/maglev/maglev-graph-builder.cc: one forward pass of abstract
// interpretation that emits SSA nodes, keeps known maps and field values,
// inlines small functions and records, for every check, the interpreter frames
// to rebuild if it fails.
//
// Simplified against Maglev: every value is tagged (Smis are added, compared
// and used as indices without untagging), there is no float64
// representation, and functions with `arguments`, for-in, generators and the
// like are not compiled. A catch block is not compiled either: an exception
// continues in the interpreter at the handler.
using V8Sharp.Interpreter;

namespace V8Sharp.NativeHeap;

enum Op
{
    Const, Param, Phi,
    Cond,                                                   // a comparison, evaluated where it is used; not in a block
    Select,                                                 // a condition as true/false
    CheckSmi, CheckMaps, CheckString, CheckValue, CheckNotHole,
    LoadField, LoadPolymorphic, StoreField, StoreMap, LoadElement, StoreElement,
    SmiAdd, SmiSub, SmiMul, SmiAnd, SmiOr, SmiShl, SmiSar,
    Alloc, CharCodeAt, ArrayPush, ArrayPop, ConstructResult,
    CompareNumbers, Arithmetic, TypeOfIs, Concat, StringEqual, InterruptCheck,       // inline for the common case, else a helper that saves the registers
    Call, CallDynamic, CallHelper,
    Jump, Branch, Switch, Return, Deopt, Unreachable,
}

enum CondKind { Equal, NotEqual, Less, LessEqual, Greater, GreaterEqual, Truthy, Falsy, Nullish, NotNullish }

[Flags] enum T { None = 0, Smi = 1, Heap = 2, String = 4, Bool = 8 }

sealed class Node(Op op, params Node[] inputs)
{
    public readonly Op Op = op;
    public Node[] In = inputs;
    public int Id, Uses, LastUse = -1;
    public T Type;
    public uint Value;                                      // Const: the value; Alloc, StoreMap: the map
    public int Imm, Imm2;                                   // offsets, sizes, indices
    public CondKind Cond;
    public MapInfo[]? Maps;
    public Access[]? Accesses;                              // LoadPolymorphic: by map
    public FunctionInfo? Target;
    public FrameState? State;
    public FrameState? After;                               // a call: the frame to continue in if this code is invalid by the time it returns, or throws
    public Loc[]? AfterLocs;
    public List<(int Offset, Node Value)>? Inits;           // Alloc
    public Edge[]? Edges;                                   // terminators
    public bool NoBarrier;
    public List<int> UsePositions = [];
    // Register allocation
    public int Out = -1, Slot = -1;
    public int[] InRegs = [];
    public List<(int Reg, Node Value)>? Reloads;
    public Loc[]? StateLocs;
    public int ExitId = -1;
    public bool IsConst => Op == Op.Const;
    public bool IsSmi => (Type & T.Smi) != 0;
}

/// <summary>How a property is read from objects of a map (src/maglev: PolymorphicAccessInfo).</summary>
enum AccessKind { Field, OutOfObject, Constant, Slow }
readonly record struct Access(AccessKind Kind, int Offset, uint Value, T Type = T.None);

/// <summary>Where a value is: a register (>= 0), a frame slot or a constant.</summary>
readonly record struct Loc(int Reg, int Slot, uint Value)
{
    public const int kNone = -1, kSlot = -2, kConst = -3;
    public static Loc R(int r) => new(r, 0, 0);
    public static Loc S(int s) => new(kSlot, s, 0);
    public static Loc C(uint v) => new(kConst, 0, v);
}

/// <summary>The interpreter frames a failed check returns to, innermost first.</summary>
sealed class FrameState
{
    public required FunctionInfo Function;
    public required int Pc;
    public required Node?[] Values;
    public FrameState? Parent;                              // continues after its call with the inner result
    public Node? Receiver;                                  // the inner function was called by `new`
    public Node? ResultReceiver;                            // the call this state follows was a `new`
    public bool After;                                      // Pc follows the call; its handler is that of the instruction before
    public bool ResultInAcc = true;
    public int Handler => Function.HandlerFor(After ? Pc - 1 : Pc);
}

sealed class Edge(Block from) { public readonly Block From = from; public Block To = null!; public List<(Loc To, Loc From)> Moves = []; }

sealed class Block
{
    public int Index;
    public readonly List<Node> Phis = [], Nodes = [];
    public readonly List<Edge> Preds = [];
    public bool IsLoop;
    public int LoopEnd = -1;                                // the position of the jump back
    public int Start, End;
    public Node Last => Nodes[^1];
    public Node?[]? Registers;                              // the allocator's state at entry
}

sealed class Env(int size)
{
    public Node?[] Regs = new Node?[size];
    public Dictionary<Node, MapInfo[]> Maps = [];
    public Dictionary<(Node, int), Node> Fields = [];
    public Dictionary<Node, T> Types = [];
    public Env Copy()
    {
        var e = new Env(0) { Regs = (Node?[])Regs.Clone(), Maps = new(Maps), Fields = new(Fields), Types = new(Types) };
        return e;
    }
}

sealed class NotCompilable(string why) : Exception(why);

/// <summary>A value that cannot pass a check: what follows is never reached.</summary>
sealed class DeadCode : Exception;

/// <summary>Not now: a constructor's instance size is not settled.</summary>
sealed class TryLater : Exception;

sealed unsafe class GraphBuilder
{
    public readonly List<Block> Blocks = [];
    public int ParamCount;
    readonly Dictionary<uint, Node> _constants = [];
    Block? _block;
    Env _env = null!;
    int _budget = 900;                                      // instructions inlined in all
    /// <summary>What the code relies on, and whether it still held when the graph was done.</summary>
    public readonly List<(Dependents On, Func<bool> Holds)> Dependencies = [];
    void DependOnProperties(MapInfo m) { m.Fold(); Dependencies.Add((m.Properties, () => m.Folded)); }
    void DependOnClosure(FunctionInfo f) => Dependencies.Add((f.OnlyClosure, () => f.Closures == 1));

    sealed class Frame
    {
        public required FunctionInfo F;
        public FrameState? Parent;
        public Frame? Outer;
        public Node? Receiver;
        public int Depth, Pc;
        public Dictionary<int, List<(Edge, Env)>> Merges = [];
        public Dictionary<int, (Block Block, Node?[] Phis)> Loops = [];
        public List<(Edge, Env)> Returns = [];
        public FrameState? State;
        public uint Function;                               // the closure, when known
    }
    Frame _f = null!;

    readonly bool _final;                                   // no more waiting for constructors' instance sizes

    public GraphBuilder(FunctionInfo f, uint function, bool final)
    {
        _final = final;
        ParamCount = f.Params;
        _env = new Env(f.FrameSize);
        NewBlock();
        for (int i = 0; i < f.Params; i++) _env.Regs[i] = Emit(new Node(Op.Param) { Imm = i });
        if (f.Closures == 1) DependOnClosure(f);
        Node closure = f.Closures == 1 ? Const(function) : Emit(new Node(Op.Param) { Imm = -1, Type = T.Heap });
        Build(f, closure, null, null, 0);
    }

    // ---- Nodes ---------------------------------------------------------------------------------------------------

    Block NewBlock() { var b = new Block { Index = Blocks.Count }; Blocks.Add(b); return _block = b; }

    Node Emit(Node n) { _block!.Nodes.Add(n); return n; }

    /// <summary>A node that may leave to the interpreter, at the current bytecode.</summary>
    Node EmitCheck(Node n) { n.State = State(); return Emit(n); }

    public Node Const(uint v)
    {
        if (_constants.TryGetValue(v, out Node? n)) return n;
        if (Heap.IsYoung(v)) throw new InvalidOperationException("young constant");
        T type = Num.IsSmi(v) ? T.Smi : T.Heap;
        if (Str.Is(v)) type |= T.String;
        if (v == Odd.True || v == Odd.False) type |= T.Bool;
        Jit.KeepAlive(v);
        return _constants[v] = new Node(Op.Const) { Value = v, Type = type };
    }

    static bool IsConstant(Node n, uint v) => n.IsConst && n.Value == v;

    Node Tagged(Node n) => n.Op == Op.Cond ? Emit(new Node(Op.Select, n.In) { Cond = n.Cond, State = n.State, Type = T.Heap | T.Bool }) : n;

    Node Get(int r)
    {
        Node n = _env.Regs[r] ?? throw new InvalidOperationException($"{_f.F.Name}@{_f.Pc}: register {r} is dead");
        if (n.Op == Op.Cond) { Node t = Tagged(n); for (int i = 0; i < _env.Regs.Length; i++) if (_env.Regs[i] == n) _env.Regs[i] = t; n = t; }
        return n;
    }
    Node Acc { get => Get(_f.F.Acc); set => _env.Regs[_f.F.Acc] = value; }

    T TypeOf(Node n) => n.Type | _env.Types.GetValueOrDefault(n);
    void SetType(Node n, T t) { if ((n.Type & t) != t) _env.Types[n] = TypeOf(n) | t; }

    FrameState State()
    {
        if (_f.State is { } s && s.Pc == _f.Pc) return s;
        FunctionInfo f = _f.F;
        var live = f.Analysis.GetInLivenessFor(f.Code[_f.Pc].Offset);
        var values = new Node?[f.FrameSize];
        for (int i = 0; i < f.FrameSize; i++)
            if (i < f.Params || i == f.Context || i == f.Closure || (i == f.Acc ? live.AccumulatorIsLive() : live.RegisterIsLive(i - f.Params)))
                values[i] = _env.Regs[i] is null ? null : Get(i);
        return _f.State = new FrameState { Function = f, Pc = _f.Pc, Values = values, Parent = _f.Parent, Receiver = _f.Receiver };
    }

    /// <summary>The frame after this bytecode, which ends with a call; stores leave the accumulator as it is.</summary>
    FrameState StateAfter(bool resultInAcc = true, Node? resultReceiver = null)
    {
        FunctionInfo f = _f.F;
        var live = f.Analysis.GetOutLivenessFor(f.Code[_f.Pc].Offset);
        var values = new Node?[f.FrameSize];
        for (int i = 0; i < f.Acc; i++)
            if (i < f.Params || i == f.Context || i == f.Closure || live.RegisterIsLive(i - f.Params)) values[i] = _env.Regs[i] is null ? null : Get(i);
        if (!resultInAcc && live.AccumulatorIsLive()) values[f.Acc] = Acc;
        return new FrameState { Function = f, Pc = _f.Pc + 1, Values = values, Parent = _f.Parent, Receiver = _f.Receiver, ResultReceiver = resultReceiver, After = true, ResultInAcc = resultInAcc };
    }

    void Effect() { _env.Maps.Clear(); _env.Fields.Clear(); }

    // ---- Checks and memory ---------------------------------------------------------------------------------------

    void CheckSmi(Node n)
    {
        if ((TypeOf(n) & T.Smi) != 0) return;
        if ((TypeOf(n) & T.Heap) != 0) throw new DeadCode();
        EmitCheck(new Node(Op.CheckSmi, n));
        SetType(n, T.Smi);
    }

    void CheckString(Node n)
    {
        if ((TypeOf(n) & T.String) != 0) return;
        if ((TypeOf(n) & T.Smi) != 0) throw new DeadCode();
        EmitCheck(new Node(Op.CheckString, n) { Imm = (TypeOf(n) & T.Heap) != 0 ? 1 : 0 });
        SetType(n, T.String | T.Heap);
    }

    void CheckMaps(Node n, MapInfo[] maps)
    {
        if (_env.Maps.TryGetValue(n, out var known) && known.All(maps.Contains)) return;
        if (n.IsConst && StableMap(n.Value) is { } own && maps.Contains(own)) { Dependencies.Add((own.Stable, () => own.IsStable)); return; }
        if ((TypeOf(n) & T.Smi) != 0) throw new DeadCode();
        EmitCheck(new Node(Op.CheckMaps, n) { Maps = maps, Imm = (TypeOf(n) & T.Heap) != 0 ? 1 : 0 });
        SetType(n, T.Heap);
        _env.Maps[n] = maps;
    }

    static MapInfo? StableMap(uint v) => !Num.IsSmi(v) && Map.Type(v) >= InstanceType.JSObject && Map.InfoOf(Heap.At(v, 0)) is { IsStable: true } m ? m : null;

    Node LoadField(Node o, int offset, T type = T.None)
    {
        if (_env.Fields.TryGetValue((o, offset), out Node? v)) return v;
        return _env.Fields[(o, offset)] = Emit(new Node(Op.LoadField, o) { Imm = offset, Type = type });
    }

    void StoreField(Node o, int offset, Node v)
    {
        v = Tagged(v);
        foreach (var key in _env.Fields.Keys.Where(k => k.Item2 == offset).ToList()) _env.Fields.Remove(key);
        _env.Fields[(o, offset)] = v;
        // A store into an object allocated just now is part of its initialization.
        if (o.Op == Op.Alloc && _block!.Nodes.LastOrDefault() == o && v != o)   // (so the value was there before it)
        {
            int i = o.Inits!.FindIndex(e => e.Offset == offset);
            if (i >= 0) o.Inits[i] = (offset, v); else o.Inits.Add((offset, v));
            return;
        }
        Emit(new Node(Op.StoreField, o, v) { Imm = offset, NoBarrier = (TypeOf(v) & T.Smi) != 0 || v.IsConst });
    }

    Node Alloc(uint map, int size, params (int, Node)[] inits)
    {
        Node n = Emit(new Node(Op.Alloc) { Value = map, Imm = size, Inits = [.. inits], Type = T.Heap });
        foreach (var (offset, v) in inits) _env.Fields[(n, offset)] = v;
        return n;
    }

    Node AllocArray(Node[] elements)
    {
        Node e = elements.Length == 0 ? Const(Roots2.EmptyArray) : Alloc(Map.FixedArray, FixedArrays.kHeader + 4 * elements.Length, [(FixedArrays.kLength, Const((uint)elements.Length << 1)), .. elements.Select(static (v, i) => (FixedArrays.kHeader + 4 * i, v))]);
        Node a = Alloc(Map.Array, JSObj.kArraySize, (JSObj.kProperties, Const(0)), (JSObj.kElements, e), (JSObj.kArrayLength, Const((uint)elements.Length << 1)));
        _env.Maps[a] = [Map.InfoOf(Map.Array)];
        return a;
    }

    Node AllocContext(int slots, Node previous)
    {
        if (slots > 32) return Helper(Helpers.NewContext, false, Const((uint)slots << 1), previous);
        return Alloc(Map.FixedArray, FixedArrays.kHeader + 4 * slots, [(FixedArrays.kLength, Const((uint)slots << 1)), (FixedArrays.kHeader, Const(0)), (FixedArrays.kHeader + 4, previous), .. Enumerable.Range(2, slots - 2).Select(i => (FixedArrays.kHeader + 4 * i, Const(Odd.Undefined)))]);
    }

    /// <summary>A literal without large or nested arrays, or null (MaglevGraphBuilder::TryBuildFastCreateObjectOrArrayLiteral).</summary>
    Node? Literal(object description)
    {
        if (description is V8Sharp.Objects.ArrayBoilerplateDescription { ConstantElements: var elements })
        {
            if (elements.Length == 0) return AllocArray([]);
            if (elements.Length > 16 || elements is not V8Sharp.Objects.FixedArray list) return null;
            var values = new Node[elements.Length];
            for (int i = 0; i < values.Length; i++) { if (LiteralValue(list.Get(i)) is not { } v) return null; values[i] = v; }
            return AllocArray(values);
        }
        var d = (V8Sharp.Objects.ObjectBoilerplateDescription)description;
        if (Runtime.LiteralShape(d) is not { } map) return null;
        if (map.Count > map.InObject) return null;
        var fields = new Node[map.Count];
        for (int i = 0; i < map.Count; i++) { if (LiteralValue(d.Value(i)) is not { } v) return null; fields[i] = v; }
        Node o = AllocObject(map, fields);
        return o;
    }

    Node? LiteralValue(V8Sharp.Objects.JSValue v) => v._obj is V8Sharp.Objects.ObjectBoilerplateDescription or V8Sharp.Objects.ArrayBoilerplateDescription ? Literal(v._obj) : v.IsNumber && Num.From(v.Number) is var n && Heap.IsYoung(n) ? null : Const(Runtime.Value(v));

    Node AllocObject(MapInfo m, Node[]? fields = null)
    {
        var inits = new List<(int, Node)> { (JSObj.kProperties, Const(0)), (JSObj.kElements, Const(Roots2.EmptyArray)) };
        for (int i = 0; i < m.InObject; i++) inits.Add((m.Header + 4 * i, fields is not null && i < fields.Length ? fields[i] : Const(Map.OneWordFiller)));
        Node n = Alloc(m.Map, m.Size, [.. inits]);
        _env.Maps[n] = [m];
        return n;
    }

    // ---- Control flow --------------------------------------------------------------------------------------------

    /// <summary>An edge to a bytecode; values dead there are dropped, conditions become values.</summary>
    Edge EdgeTo(Frame f, int pc, int clear = -1, uint known = 0)
    {
        var live = f.F.Analysis.GetInLivenessFor(f.F.Code[pc].Offset);
        for (int i = f.F.Params; i < f.F.FrameSize; i++)
        {
            if (i == f.F.Context || i == f.F.Closure || i == clear) continue;
            if (i == f.F.Acc ? live.AccumulatorIsLive() : live.RegisterIsLive(i - f.F.Params)) { if (_env.Regs[i] is not null) Get(i); }
        }
        Env e = _env.Copy();
        for (int i = f.F.Params; i < f.F.FrameSize; i++)
            if (i != f.F.Context && i != f.F.Closure && !(i == f.F.Acc ? live.AccumulatorIsLive() : live.RegisterIsLive(i - f.F.Params))) e.Regs[i] = null;
        if (clear >= 0 && e.Regs[clear] is not null) e.Regs[clear] = Const(known);
        var edge = new Edge(_block!);
        if (!f.Merges.TryGetValue(pc, out var list)) f.Merges[pc] = list = [];
        list.Add((edge, e));
        return edge;
    }

    void End(Op op, Edge[] edges, CondKind cond = 0, FrameState? state = null, params Node[] inputs)
    {
        Emit(new Node(op, inputs) { Edges = edges, Cond = cond, State = state });
        _block = null;
    }

    /// <summary>A block where several edges meet (MergePointInterpreterFrameState).</summary>
    Node?[] Merge(List<(Edge Edge, Env Env)> from, int size)
    {
        Block b = NewBlock();
        foreach (var (edge, _) in from) { edge.To = b; b.Preds.Add(edge); }
        Env first = from[0].Env;
        _env = first;
        var phis = new Node?[size];
        if (from.Count == 1) return phis;
        for (int i = 0; i < size; i++)
        {
            Node? v = first.Regs[i];
            if (from.Any(e => e.Env.Regs[i] is null)) { first.Regs[i] = null; continue; }
            if (from.All(e => e.Env.Regs[i] == v)) continue;
            Node[] inputs = [.. from.Select(e => e.Env.Regs[i]!)];
            Node? same = b.Phis.Find(p => p.In.AsSpan().SequenceEqual(inputs));
            if (same is null)
            {
                T type = from.Select(e => e.Env.Regs[i]!.Type | e.Env.Types.GetValueOrDefault(e.Env.Regs[i]!)).Aggregate((x, y) => x & y);
                same = new Node(Op.Phi, inputs) { Type = type };
                b.Phis.Add(same);
            }
            phis[i] = first.Regs[i] = same;
        }
        foreach (var (_, env) in from.Skip(1))
        {
            foreach (var (k, v) in first.Maps.ToList())
                if (!env.Maps.TryGetValue(k, out var m)) first.Maps.Remove(k); else if (m != v) first.Maps[k] = [.. v.Union(m)];
            foreach (var (k, v) in first.Fields.ToList()) if (env.Fields.GetValueOrDefault(k) != v) first.Fields.Remove(k);
            foreach (var (k, v) in first.Types.ToList()) if ((v & env.Types.GetValueOrDefault(k)) is var t && t != v) { if (t == 0) first.Types.Remove(k); else first.Types[k] = t; }
        }
        return phis;
    }

    void StartLoop(FunctionInfo f, int pc)
    {
        // The phis take the place of what the loop assigns; everything known about memory goes.
        Edge entry = EdgeTo(_f, pc);
        End(Op.Jump, [entry]);
        Env env = _f.Merges[pc][^1].Item2;
        _f.Merges.Remove(pc);
        Block b = NewBlock();
        b.IsLoop = true;
        entry.To = b; b.Preds.Add(entry);
        _env = env;
        var phis = new Node?[f.FrameSize];
        var assigned = f.Analysis.GetLoopInfoFor(f.Code[pc].Offset).Assignments;
        for (int i = 0; i < f.Acc; i++)
        {
            if (env.Regs[i] is not { } v || i == f.Closure) continue;
            bool changes = i < f.Params ? assigned.ContainsParameter(i) : i == f.Context ? !v.IsConst : assigned.ContainsLocal(i - f.Params);
            if (!changes) continue;
            var phi = new Node(Op.Phi, v);
            b.Phis.Add(phi);
            phis[i] = env.Regs[i] = phi;
        }
        env.Regs[f.Acc] = null;
        Effect();
        _f.Loops[pc] = (b, phis);
    }

    void JumpBack(int pc)
    {
        var (b, phis) = _f.Loops[pc];
        for (int i = 0; i < phis.Length; i++) if (phis[i] is { } phi) { Node v = Get(i); phi.In = [.. phi.In, v]; }
        if (_f.Loops[pc].Block.Preds.Count > 1) throw new NotCompilable("two back edges");
        for (int i = 0; i < _f.F.Acc; i++)
            if (phis[i] is null && i != _f.F.Closure && _entryRegs[(_f, pc)][i] is { } before && _env.Regs[i] is { } now && before != now) throw new NotCompilable("unexpected assignment in a loop");
        Emit(new Node(Op.InterruptCheck));
        var edge = new Edge(_block!) { To = b };
        b.Preds.Add(edge);
        End(Op.Jump, [edge]);
    }
    readonly Dictionary<(Frame, int), Node?[]> _entryRegs = [];

    // ---- A function ----------------------------------------------------------------------------------------------

    void Build(FunctionInfo f, Node closure, FrameState? parent, Node? receiver, int depth)
    {
        f.Prepare();
        Frame outer = _f;
        _f = new Frame { F = f, Outer = depth == 0 ? null : outer, Parent = parent, Receiver = receiver, Depth = depth, Function = closure.IsConst ? closure.Value : 0 };
        Node undefined = Const(Odd.Undefined);
        for (int i = f.Params; i < f.Context; i++) _env.Regs[i] = undefined;
        _env.Regs[f.Closure] = closure;
        _env.Regs[f.Context] = closure.IsConst ? Const(Heap.At(closure.Value, JSObj.kContext)) : LoadField(closure, JSObj.kContext, T.Heap);
        _env.Regs[f.Acc] = undefined;
        for (int pc = 0; pc < f.Code.Length; pc++)
        {
            if (_f.Merges.Remove(pc, out var merges))
            {
                if (_block is not null)
                {
                    Edge e = EdgeTo(_f, pc);
                    _f.Merges.Remove(pc, out var self);
                    merges.Add(self![0]);
                    End(Op.Jump, [e]);
                }
                Merge(merges, f.FrameSize);
            }
            if (_block is null) continue;
            _f.Pc = pc;
            if (f.Analysis.IsLoopHeader(f.Code[pc].Offset)) { StartLoop(f, pc); _entryRegs[(_f, pc)] = (Node?[])_env.Regs.Clone(); }
            try { Visit(f, pc, in f.Code[pc]); } catch (DeadCode) { Unreached(); }
        }
        List<(Edge, Env)> returns = _f.Returns;
        _f = outer;
        if (depth == 0) return;
        if (returns.Count > 0) Merge(returns, 1); else _block = null;
    }

    void Return(Node v)
    {
        if (_f.Depth == 0) { End(Op.Return, [], 0, null, v); return; }
        if (_f.Receiver is { } receiver)
        {
            if (v.IsConst) v = Num.IsSmi(v.Value) || Map.Type(v.Value) < InstanceType.JSObject ? receiver : v;
            else v = Emit(new Node(Op.ConstructResult, v, receiver) { Type = T.Heap });
        }
        // The caller's frame comes back in Inline; only the result and the facts travel.
        Env e = _env.Copy();
        e.Regs = [v];
        var edge = new Edge(_block!);
        _f.Returns.Add((edge, e));
        End(Op.Jump, [edge]);
    }

    void Unreached() { End(Op.Deopt, [], 0, State()); }

    void JumpIf(Node cond, bool when, int target, int next, int clear = -1, uint onTaken = 0, uint onNext = 0)
    {
        CondKind kind = CondKind.Equal;
        Node[] inputs;
        if (cond.Op == Op.Cond) { kind = when ? cond.Cond : Negate(cond.Cond); inputs = cond.In; }
        else
        {
            if (cond.IsConst) { int to = cond.Value == Odd.True == when ? target : next; End(Op.Jump, [EdgeTo(_f, to, clear, cond.Value)]); return; }
            inputs = [cond, Const(when ? Odd.True : Odd.False)];
        }
        FrameState? state = cond.State is { } s && cond.Op == Op.Cond ? s : null;
        Edge a = EdgeTo(_f, target, clear, onTaken), b = EdgeTo(_f, next, clear, onNext);
        End(Op.Branch, [a, b], kind, state, inputs);
    }

    static CondKind Negate(CondKind k) => k switch
    {
        CondKind.Equal => CondKind.NotEqual, CondKind.NotEqual => CondKind.Equal,
        CondKind.Less => CondKind.GreaterEqual, CondKind.GreaterEqual => CondKind.Less,
        CondKind.Greater => CondKind.LessEqual, CondKind.LessEqual => CondKind.Greater,
        CondKind.Nullish => CondKind.NotNullish, CondKind.NotNullish => CondKind.Nullish,
        CondKind.Truthy => CondKind.Falsy, CondKind.Falsy => CondKind.Truthy,
        _ => throw new NotCompilable("negated typeof"),
    };

    static Node Condition(CondKind k, params Node[] inputs) => new(Op.Cond, inputs) { Cond = k, Type = T.Heap | T.Bool };
    static Node Not(Node c) => new(Op.Cond, c.In) { Cond = Negate(c.Cond), State = c.State, Type = c.Type };
    Node Truthiness(Node v, bool when) => new(Op.Cond, v) { Cond = when ? CondKind.Truthy : CondKind.Falsy, State = State(), Type = T.Heap | T.Bool };

    /// <summary>The result of ToBoolean. One that may leave to the interpreter is evaluated now, unless a jump on it follows.</summary>
    void SetBoolean(FunctionInfo f, int pc, Node c)
    {
        bool jump = f.Code[pc + 1].Op is Bytecode.JumpIfTrue or Bytecode.JumpIfFalse or Bytecode.JumpIfTrueConstant or Bytecode.JumpIfFalseConstant && !_f.Merges.ContainsKey(pc + 1);
        Acc = c.State is not null && !jump ? Tagged(c) : c;
    }

    void Visit(FunctionInfo f, int pc, in Insn n)
    {
        Feedback? fb = f.Feedback[pc];
        switch (n.Op)
        {
            case Bytecode.LdaUndefined: Acc = Const(Odd.Undefined); break;
            case Bytecode.LdaNull: Acc = Const(Odd.Null); break;
            case Bytecode.LdaTrue: Acc = Const(Odd.True); break;
            case Bytecode.LdaFalse: Acc = Const(Odd.False); break;
            case Bytecode.LdaZero: Acc = Const(0); break;
            case Bytecode.LdaSmi: Acc = Const((uint)n.A << 1); break;
            case Bytecode.LdaConstant: Acc = Const(f.Values[n.A]); break;
            case Bytecode.Ldar: Acc = _env.Regs[n.A]!; break;
            case Bytecode.Star: _env.Regs[n.A] = _env.Regs[f.Acc]; break;
            case Bytecode.Mov: _env.Regs[n.B] = _env.Regs[n.A]; break;
            case Bytecode.LdaGlobal or Bytecode.LdaGlobalInsideTypeof:
            {
                if (!Runtime.Globals.TryGetValue(f.Values[n.A], out GlobalCell? cell)) { if (n.Op == Bytecode.LdaGlobal) { Unreached(); return; } Acc = Helper(Helpers.TypeofGlobal, false, Const(f.Values[n.A])); break; }
                uint v = Heap.At(cell.Cell, 4);
                if (cell.Writes <= 1 && !Heap.IsYoung(v)) { cell.Folded = true; Dependencies.Add((cell.Code, () => cell.Folded)); Acc = Const(v); }
                else { cell.Writes = 2; Acc = LoadField(Const(cell.Cell), 4); }
                break;
            }
            case Bytecode.StaGlobal:
            {
                if (!Runtime.Globals.TryGetValue(f.Values[n.A], out GlobalCell? cell)) { Unreached(); return; }
                cell.Writes = 2;
                if (cell.Folded) { cell.Folded = false; cell.Code.Invalidate("a global stored to"); }
                StoreField(Const(cell.Cell), 4, Acc);
                break;
            }
            case Bytecode.PushContext: _env.Regs[n.A] = Get(f.Context); _env.Regs[f.Context] = Acc; break;
            case Bytecode.PopContext: _env.Regs[f.Context] = Get(n.A); break;
            case Bytecode.LdaTheHole or Bytecode.LdaTdzHole: Acc = Const(Odd.Hole); break;
            case Bytecode.LdaCurrentContextSlotNoCell or Bytecode.LdaImmutableCurrentContextSlot or Bytecode.LdaCurrentContextSlot: Acc = ContextSlot(Get(f.Context), 0, n.A, n.Op == Bytecode.LdaImmutableCurrentContextSlot); break;
            case Bytecode.LdaContextSlotNoCell or Bytecode.LdaImmutableContextSlot or Bytecode.LdaContextSlot: Acc = ContextSlot(Get(n.A), n.C, n.B, n.Op == Bytecode.LdaImmutableContextSlot); break;
            case Bytecode.StaContextSlotNoCell or Bytecode.StaContextSlot: StoreField(ContextAt(Get(n.A), n.C), FixedArrays.kHeader + 4 * n.B, Acc); break;
            case Bytecode.StaCurrentContextSlotNoCell or Bytecode.StaCurrentContextSlot: StoreField(Get(f.Context), FixedArrays.kHeader + 4 * n.A, Acc); break;
            case Bytecode.CreateFunctionContext or Bytecode.CreateFunctionContextWithCells: Acc = AllocContext(n.B + 2, Get(f.Context)); break;
            case Bytecode.CreateBlockContext: Acc = AllocContext(((V8Sharp.Objects.ScopeInfo)f.Constants[n.A]!).ContextLength(), Get(f.Context)); break;
            case Bytecode.CreateClosure: Acc = Helper(Helpers.NewClosure, false, Const((uint)FunctionInfo.For((V8Sharp.Objects.SharedFunctionInfo)f.Constants[n.A]!).Id << 1), Get(f.Context)); break;
            case Bytecode.CreateObjectLiteral: Acc = Literal(f.Constants[n.A]!) ?? Helper(Helpers.ObjectLiteral, false, Const((uint)f.Id << 1), Const((uint)pc << 1)); break;
            case Bytecode.CreateArrayLiteral: Acc = Literal(f.Constants[n.A]!) ?? Helper(Helpers.ArrayLiteral, false, Const((uint)f.Id << 1), Const((uint)pc << 1)); break;
            case Bytecode.CreateEmptyObjectLiteral:
                if (fb?.Shape is null) { Unreached(); return; }
                Acc = AllocObject(fb.Shape); break;
            case Bytecode.CreateEmptyArrayLiteral: Acc = AllocArray([]); break;

            case Bytecode.GetNamedProperty: GetNamed(fb, Get(n.A), f.Values[n.B]); break;
            case Bytecode.SetNamedProperty or Bytecode.DefineNamedOwnProperty: SetNamed(fb, Get(n.A), f.Values[n.B], Acc); break;
            case Bytecode.GetKeyedProperty:
            {
                if (fb is null) { Unreached(); return; }
                Node o = Get(n.A), key = Acc;
                if (fb.Kind == Kind.Smi && IsArrays(fb))
                {
                    CheckMaps(o, [.. fb.Maps.Select(Map.InfoOf)]); CheckSmi(key);
                    Acc = EmitCheck(new Node(Op.LoadElement, o, key));
                }
                else Acc = Helper(Helpers.GetKeyed, true, o, key);
                break;
            }
            case Bytecode.SetKeyedProperty or Bytecode.StaInArrayLiteral:
            {
                if (fb is null) { Unreached(); return; }
                Node o = Get(n.A), key = Get(n.B), v = Acc;
                if (n.Op == Bytecode.StaInArrayLiteral && key.IsConst && _env.Fields.GetValueOrDefault((o, JSObj.kElements)) is { Op: Op.Alloc } e && key.Value >> 1 < (uint)(e.Imm - FixedArrays.kHeader) / 4)
                    StoreField(e, FixedArrays.kHeader + 2 * (int)key.Value, v);
                else if (fb.Kind == Kind.Smi && IsArrays(fb))
                {
                    CheckMaps(o, [.. fb.Maps.Select(Map.InfoOf)]); CheckSmi(key);
                    EmitCheck(new Node(Op.StoreElement, o, key, v) { NoBarrier = (TypeOf(v) & T.Smi) != 0 });
                }
                else Store(Helpers.SetKeyed, o, key, v);
                break;
            }

            case Bytecode.DefineKeyedOwnProperty: Store(Helpers.SetKeyed, Get(n.A), Get(n.B), Acc); break;
            case Bytecode.DeletePropertyStrict or Bytecode.DeletePropertySloppy: Acc = Helper(Helpers.Delete, true, Get(n.A), Acc); break;
            case Bytecode.TestInstanceOf: Acc = Helper(Helpers.InstanceOf, false, Get(n.A), Acc); Acc.Type = T.Heap | T.Bool; break;
            case Bytecode.Throw or Bytecode.ReThrow: Helper(Helpers.Throw, true, Acc); End(Op.Unreachable, []); break;
            case Bytecode.GetIterator:
            {
                // obj[Symbol.iterator], then the call; the load has no effects, so its frame is the one before this bytecode
                Node o = Get(n.A);
                FrameState before = State();
                Node load = Emit(new Node(Op.CallHelper, o, Const(Runtime.IteratorSymbol)) { Imm = (int)Helpers.GetNamed, After = before });
                CallDynamic(load, [o]);
                break;
            }
            case Bytecode.Negate: Binary(fb, Op.SmiMul, Acc, Const(unchecked((uint)-2))); break;
            case Bytecode.ModSmi: case Bytecode.Mod: case Bytecode.Div: case Bytecode.DivSmi:
                if (fb is null) { Unreached(); return; }
                if ((fb.Kind & ~(Kind.Smi | Kind.Number | Kind.NotSmiResult)) != 0) throw new NotCompilable("a division of a non-number");
                Acc = Emit(new Node(Op.Arithmetic, n.Op is Bytecode.ModSmi or Bytecode.DivSmi ? Acc : Get(n.A), n.Op is Bytecode.ModSmi or Bytecode.DivSmi ? Const((uint)n.A << 1) : Acc) { Imm = (int)(n.Op is Bytecode.Div or Bytecode.DivSmi ? Helpers.Div : Helpers.Mod), Imm2 = (int)Op.Phi });
                break;
            case Bytecode.Add: Binary(fb, Op.SmiAdd, Get(n.A), Acc); break;
            case Bytecode.Sub: Binary(fb, Op.SmiSub, Get(n.A), Acc); break;
            case Bytecode.Mul: Binary(fb, Op.SmiMul, Get(n.A), Acc); break;
            case Bytecode.AddSmi: Binary(fb, Op.SmiAdd, Acc, Const((uint)n.A << 1)); break;
            case Bytecode.SubSmi: Binary(fb, Op.SmiSub, Acc, Const((uint)n.A << 1)); break;
            case Bytecode.MulSmi: Binary(fb, Op.SmiMul, Acc, Const((uint)n.A << 1)); break;
            case Bytecode.Inc: Binary(fb, Op.SmiAdd, Acc, Const(2)); break;
            case Bytecode.Dec: Binary(fb, Op.SmiSub, Acc, Const(2)); break;
            case Bytecode.BitwiseAnd: Binary(fb, Op.SmiAnd, Get(n.A), Acc); break;
            case Bytecode.BitwiseOr: Binary(fb, Op.SmiOr, Get(n.A), Acc); break;
            case Bytecode.BitwiseAndSmi: Binary(fb, Op.SmiAnd, Acc, Const((uint)n.A << 1)); break;
            case Bytecode.BitwiseOrSmi: Binary(fb, Op.SmiOr, Acc, Const((uint)n.A << 1)); break;
            case Bytecode.ShiftLeftSmi: Binary(fb, Op.SmiShl, Acc, Const((uint)n.A << 1)); break;
            case Bytecode.ShiftRightSmi: Binary(fb, Op.SmiSar, Acc, Const((uint)n.A << 1)); break;
            case Bytecode.ToNumeric or Bytecode.ToNumber:
                if (fb is null) { Unreached(); return; }
                if (fb.Kind == Kind.Smi) CheckSmi(Acc); else Acc = Helper(Helpers.ToNumber, false, Acc);
                break;

            case Bytecode.TestEqual: Compare(fb, CondKind.Equal, Get(n.A), Acc, loose: true); break;
            case Bytecode.TestEqualStrict: Compare(fb, CondKind.Equal, Get(n.A), Acc); break;
            case Bytecode.TestReferenceEqual: Acc = Condition(CondKind.Equal, Get(n.A), Acc); break;
            case Bytecode.TestLessThan: Compare(fb, CondKind.Less, Get(n.A), Acc); break;
            case Bytecode.TestGreaterThan: Compare(fb, CondKind.Greater, Get(n.A), Acc); break;
            case Bytecode.TestLessThanOrEqual: Compare(fb, CondKind.LessEqual, Get(n.A), Acc); break;
            case Bytecode.TestGreaterThanOrEqual: Compare(fb, CondKind.GreaterEqual, Get(n.A), Acc); break;
            case Bytecode.TestUndefined: Acc = Condition(CondKind.Equal, Acc, Const(Odd.Undefined)); break;
            case Bytecode.TestNull: Acc = Condition(CondKind.Equal, Acc, Const(Odd.Null)); break;
            case Bytecode.TestUndetectable: Acc = Nullish(Acc); break;
            case Bytecode.TestTypeOf: Acc = TypeOfIs(Acc, (TestTypeOfFlags.LiteralFlag)n.A); break;
            case Bytecode.LogicalNot:
            {
                Node v = _env.Regs[f.Acc]!;
                Acc = v.Op == Op.Cond ? Not(v) : Condition(CondKind.Equal, v, Const(Odd.False)); break;
            }
            case Bytecode.ToBoolean: SetBoolean(f, pc, Truthy(fb, _env.Regs[f.Acc]!, true)); break;
            case Bytecode.ToBooleanLogicalNot: SetBoolean(f, pc, Truthy(fb, _env.Regs[f.Acc]!, false)); break;

            case Bytecode.Jump or Bytecode.JumpConstant: End(Op.Jump, [EdgeTo(_f, n.Target)]); break;
            case Bytecode.JumpLoop: JumpBack(n.Target); break;
            case Bytecode.JumpIfTrue or Bytecode.JumpIfTrueConstant: JumpIf(_env.Regs[f.Acc]!, true, n.Target, pc + 1, f.Acc, Odd.True, Odd.False); break;
            case Bytecode.JumpIfFalse or Bytecode.JumpIfFalseConstant: JumpIf(_env.Regs[f.Acc]!, false, n.Target, pc + 1, f.Acc, Odd.False, Odd.True); break;
            case Bytecode.JumpIfToBooleanTrue or Bytecode.JumpIfToBooleanTrueConstant: Get(f.Acc); JumpIf(Truthy(fb, Acc, true), true, n.Target, pc + 1); break;
            case Bytecode.JumpIfToBooleanFalse or Bytecode.JumpIfToBooleanFalseConstant: Get(f.Acc); JumpIf(Truthy(fb, Acc, true), false, n.Target, pc + 1); break;
            case Bytecode.JumpIfUndefinedOrNull or Bytecode.JumpIfUndefinedOrNullConstant: JumpIf(Nullish(Acc), true, n.Target, pc + 1); break;
            case Bytecode.JumpIfJSReceiver or Bytecode.JumpIfJSReceiverConstant:
                JumpIf(Object(Acc) ? Const(Odd.True) : Condition(CondKind.Equal, Emit(new Node(Op.TypeOfIs, Acc) { Imm = 2, Type = T.Heap | T.Bool }), Const(Odd.True)), true, n.Target, pc + 1); break;
            case Bytecode.JumpIfNull: JumpIf(Same(Acc, Odd.Null), true, n.Target, pc + 1); break;
            case Bytecode.JumpIfNotNull: JumpIf(Same(Acc, Odd.Null), false, n.Target, pc + 1); break;
            case Bytecode.JumpIfUndefined: JumpIf(Same(Acc, Odd.Undefined), true, n.Target, pc + 1); break;
            case Bytecode.JumpIfNotUndefined: JumpIf(Same(Acc, Odd.Undefined), false, n.Target, pc + 1); break;
            case Bytecode.SwitchOnSmiNoFeedback:
            {
                int lo = n.Table!.Min(static e => e.Case), hi = n.Table!.Max(static e => e.Case);
                var targets = new Dictionary<int, Edge>();
                var edges = new List<Edge>();
                Node v = Acc;
                for (int c = lo; c <= hi; c++)
                {
                    int to = pc + 1;
                    foreach (var (k, t) in n.Table!) if (k == c) to = t;
                    if (!targets.TryGetValue(to, out Edge? e)) targets[to] = e = EdgeTo(_f, to);
                    edges.Add(e);
                }
                if (!targets.TryGetValue(pc + 1, out Edge? other)) other = EdgeTo(_f, pc + 1);
                Emit(new Node(Op.Switch, v) { Edges = [.. edges, other], Imm = lo, Imm2 = hi });
                _block = null;
                break;
            }
            case Bytecode.Return: Return(Acc); break;

            case Bytecode.CallProperty: Call(fb, Get(n.A), Get(n.B), Enumerable.Range(n.B + 1, n.C - 1)); break;
            case Bytecode.CallProperty0: Call(fb, Get(n.A), Get(n.B), []); break;
            case Bytecode.CallProperty1: Call(fb, Get(n.A), Get(n.B), [n.C]); break;
            case Bytecode.CallProperty2: Call(fb, Get(n.A), Get(n.B), [n.C, n.D]); break;
            case Bytecode.CallUndefinedReceiver: Call(fb, Get(n.A), Const(Odd.Undefined), Enumerable.Range(n.B, n.C)); break;
            case Bytecode.CallUndefinedReceiver0: Call(fb, Get(n.A), Const(Odd.Undefined), []); break;
            case Bytecode.CallUndefinedReceiver1: Call(fb, Get(n.A), Const(Odd.Undefined), [n.B]); break;
            case Bytecode.CallUndefinedReceiver2: Call(fb, Get(n.A), Const(Odd.Undefined), [n.B, n.C]); break;
            case Bytecode.Construct: Construct(fb, Get(n.A), [.. Enumerable.Range(n.B, n.C).Select(Get)]); break;
            case Bytecode.CreateRegExpLiteral: Acc = Helper(Helpers.RegExpLiteral, false, Const((uint)f.Id << 1), Const((uint)pc << 1)); break;
            case Bytecode.CallRuntime when ((V8Sharp.Runtime.FunctionId)n.A).ToString().Contains("Throw"): Unreached(); break;
            case Bytecode.SetPendingMessage: Acc = Const(Odd.Hole); break;
            case Bytecode.ForInEnumerate: Acc = Helper(Helpers.ForInEnumerate, false, Get(n.A)); Acc.Type = T.Heap; break;
            case Bytecode.ForInPrepare: { Node keys = Acc; _env.Regs[n.A] = _env.Regs[n.A + 1] = keys; _env.Regs[n.A + 2] = LoadField(keys, FixedArrays.kLength, T.Smi); break; }
            case Bytecode.ForInNext: Acc = Helper(Helpers.ForInNext, false, Get(n.A), Get(n.C + 1), Get(n.B)); break;
            case Bytecode.ForInStep: CheckSmi(Get(n.A)); _env.Regs[n.A] = EmitCheck(new Node(Op.SmiAdd, Get(n.A), Const(2)) { Type = T.Smi }); break;
            case Bytecode.JumpIfForInDone or Bytecode.JumpIfForInDoneConstant: JumpIf(Condition(CondKind.Equal, Get(n.B), Get(n.C)), true, n.Target, pc + 1); break;
            case Bytecode.GetEnumeratedKeyedProperty: Acc = Helper(Helpers.GetKeyed, true, Get(n.A), Acc); break;
            case Bytecode.ToObject: _env.Regs[n.A] = Object(Acc) ? Acc : Helper(Helpers.ToObject, false, Acc); break;
            default: throw new NotCompilable(n.Op.ToString());
        }
    }

    Node TypeOfIs(Node v, TestTypeOfFlags.LiteralFlag type)
    {
        bool number = type == TestTypeOfFlags.LiteralFlag.Number;
        if (number && (TypeOf(v) & T.Smi) != 0) return Const(Odd.True);
        if (!number && type != TestTypeOfFlags.LiteralFlag.Function) return Helper(Helpers.TypeOf, false, v, Const((uint)type << 1));
        return Emit(new Node(Op.TypeOfIs, v) { Imm = number ? 1 : 0, Type = T.Heap | T.Bool });
    }

    static bool IsArrays(Feedback fb) => fb.Maps.Count > 0 && !fb.Megamorphic && fb.Maps.All(static m => m != 0 && Map.TypeOf(m) == (uint)InstanceType.JSArray);

    Node Nullish(Node v) => (TypeOf(v) & (T.Smi | T.String | T.Bool)) != 0 || _env.Maps.ContainsKey(v) ? Const(Odd.False) : v.IsConst ? Const(Odd.Bool(v.Value == Odd.Undefined || v.Value == Odd.Null)) : Condition(CondKind.Nullish, v, Const(Odd.Undefined));

    Node Same(Node v, uint constant) =>
        v.IsConst ? Const(Odd.Bool(v.Value == constant)) : (TypeOf(v) & (T.Smi | T.String | T.Bool)) != 0 || _env.Maps.ContainsKey(v) ? Const(Odd.False) : Condition(CondKind.Equal, v, Const(constant));

    Node ContextAt(Node context, int depth)
    {
        for (; depth > 0; depth--) context = context.IsConst ? Const(Heap.At(context.Value, FixedArrays.kHeader + 4)) : LoadField(context, FixedArrays.kHeader + 4, T.Heap);
        return context;
    }

    Node ContextSlot(Node context, int depth, int slot, bool immutable)
    {
        context = ContextAt(context, depth);
        int offset = FixedArrays.kHeader + 4 * slot;
        if (immutable && context.IsConst && Heap.At(context.Value, offset) is var v && v != Odd.Undefined && v != Odd.Hole && !Heap.IsYoung(v)) return Const(v);
        return LoadField(context, offset);
    }

    Node Helper(Helpers h, bool effect, params Node[] args)
    {
        for (int i = 0; i < args.Length; i++) args[i] = Tagged(args[i]);
        // Those that neither throw nor change a map need no frame.
        FrameState? after = h is Helpers.NewContext or Helpers.ToBoolean or Helpers.TypeOf or Helpers.Slice or Helpers.ToNumber or Helpers.ArrayLiteral or Helpers.RegExpLiteral or Helpers.TypeofGlobal or (>= Helpers.Add and <= Helpers.GreaterEqual) ? null : StateAfter();
        if (effect) Effect();
        return Emit(new Node(Op.CallHelper, args) { Imm = (int)h, After = after });
    }

    void Store(Helpers h, Node o, Node key, Node v)
    {
        if (Jit.Trace && h == Helpers.SetNamed) Console.WriteLine($"[slow store {_f.F.Name}:{_f.Pc} {Str.ToString(key.Value)} maps {string.Join(",", (_env.Maps.GetValueOrDefault(o) ?? []).Select(static m => m.Count + "/" + m.InObject + (m.Folded ? "f" : "")))} feedback {string.Join(",", _f.F.Feedback[_f.Pc]!.Maps.Select(static m => Map.InfoOf(m)).Select(static m => m.Count + "/" + m.InObject + (m.Folded ? "f" : "")))} {(_f.F.Feedback[_f.Pc]!.Megamorphic ? "mega" : "")}]");
        v = Tagged(v);
        FrameState after = StateAfter(resultInAcc: false);
        Effect();
        Emit(new Node(Op.CallHelper, o, key, v) { Imm = (int)h, After = after });
    }

    Node Truthy(Feedback? fb, Node v, bool when)
    {
        if (v.Op == Op.Cond) return when ? v : Not(v);
        if (v.IsConst) return Const(Odd.Bool(Runtime.ToBoolean(v.Value) == when));
        if (v.Op == Op.Alloc || _env.Maps.ContainsKey(v)) return Const(Odd.Bool(when));
        if ((TypeOf(v) & T.Bool) != 0) return Condition(CondKind.Equal, v, Const(Odd.Bool(when)));
        if (fb is not null && (fb.Kind & Kind.Number) != 0) return Condition(CondKind.Equal, Helper(Helpers.ToBoolean, false, v), Const(Odd.Bool(when)));
        return Truthiness(v, when);
    }

    void Binary(Feedback? fb, Op op, Node a, Node b)
    {
        if (fb is null) { Unreached(); return; }
        if (fb.Kind != Kind.Smi)
        {
            if (op != Op.SmiAdd || (fb.Kind & ~(Kind.Smi | Kind.Number | Kind.NotSmiResult)) == 0)
            {
                // Smis inline while the result is one; otherwise doubles, boxed again (there is no untagged representation here)
                Helpers h = op switch { Op.SmiAdd => Helpers.Add, Op.SmiSub => Helpers.Sub, Op.SmiMul => Helpers.Mul, Op.SmiAnd => Helpers.And, Op.SmiOr => Helpers.Or, Op.SmiShl => Helpers.Shl, _ => Helpers.Sar };
                Acc = Emit(new Node(Op.Arithmetic, a, b) { Imm = (int)h, Imm2 = (int)op });
                return;
            }
            if ((fb.Kind & ~(Kind.String | Kind.Internalized | Kind.NotSmiResult)) == 0)
            {
                CheckString(a); CheckString(b);
                Acc = Emit(new Node(Op.Concat, a, b) { Imm = (int)Helpers.Add, Type = T.Heap | T.String });
            }
            else Acc = Helper(Helpers.Add, false, a, b);
            return;
        }
        CheckSmi(a); CheckSmi(b);
        if (a.IsConst && b.IsConst && op is Op.SmiAdd or Op.SmiSub)
        {
            long r = op == Op.SmiAdd ? (long)(int)a.Value + (int)b.Value : (long)(int)a.Value - (int)b.Value;
            if (r == (int)r) { Acc = Const((uint)(int)r); return; }
        }
        Node n = new(op, a, b) { Type = T.Smi };
        Acc = op is Op.SmiAnd or Op.SmiOr or Op.SmiSar ? Emit(n) : EmitCheck(n);
    }

    void Compare(Feedback? fb, CondKind k, Node a, Node b, bool loose = false)
    {
        if (fb is null) { Unreached(); return; }
        if (k == CondKind.Equal)
        {
            if (fb.Kind == Kind.Smi) { CheckSmi(a); CheckSmi(b); Acc = Condition(k, a, b); return; }
            // One side a constant that equals only itself: Smis are canonical except for -0, strings are not, numbers are not.
            foreach (Node c in new[] { a, b })
            {
                if (!c.IsConst) continue;
                if (!loose && (Num.IsSmi(c.Value) ? c.Value != 0 : Map.Type(c.Value) is >= InstanceType.JSObject or InstanceType.Oddball))
                { Acc = Condition(k, a, b); return; }
            }
            if ((fb.Kind & ~(Kind.Receiver | (loose ? 0 : Kind.Oddball))) == 0)
            {
                // Two objects, or oddballs: identity, when one side is known to be neither a number nor a string.
                Node known = _env.Maps.ContainsKey(a) || a.IsConst ? a : b;
                CheckReceiver(known, loose ? 1 : 0);
                if (loose) CheckReceiver(known == a ? b : a, 1);
                Acc = Condition(k, a, b); return;
            }
            // An object against objects, null and undefined.
            Node? receiver = Object(a) ? a : Object(b) ? b : null;
            if (loose && receiver is not null && (fb.Kind & ~(Kind.Receiver | Kind.Oddball)) == 0)
            {
                CheckReceiver(receiver == a ? b : a, 2);
                Acc = Condition(k, a, b); return;
            }
            if ((fb.Kind & ~(Kind.String | Kind.Internalized)) == 0)
            {
                CheckString(a); CheckString(b);
                Acc = Condition(CondKind.Equal, Emit(new Node(Op.StringEqual, a, b) { Type = T.Heap | T.Bool }), Const(Odd.True));
                return;
            }
            if (!loose) { Acc = Condition(CondKind.Equal, Emit(new Node(Op.StringEqual, a, b) { Type = T.Heap | T.Bool, Imm = 1 }), Const(Odd.True)); return; }
            if (Jit.Trace) Console.WriteLine($"[{_f.F.Id}:{_f.Pc} compares {fb.Kind} in C#, loose: {loose}]");
            Acc = Condition(CondKind.Equal, Helper(loose ? Helpers.LooseEquals : Helpers.StrictEquals, false, a, b), Const(Odd.True));
            return;
        }
        if (fb.Kind == Kind.Smi) { CheckSmi(a); CheckSmi(b); Acc = Condition(k, a, b); return; }
        Helpers h = k switch { CondKind.Less => Helpers.Less, CondKind.LessEqual => Helpers.LessEqual, CondKind.Greater => Helpers.Greater, _ => Helpers.GreaterEqual };
        Acc = Condition(CondKind.Equal, Emit(new Node(Op.CompareNumbers, a, b) { Cond = k, Imm = (int)h, Type = T.Heap | T.Bool }), Const(Odd.True));
    }

    bool Object(Node n) => n.IsConst ? !Num.IsSmi(n.Value) && Map.Type(n.Value) >= InstanceType.JSObject : _env.Maps.TryGetValue(n, out var m) && m.All(static x => x.Type >= InstanceType.JSObject);

    /// <summary>A value that is an object, or (mode 0) an oddball, or (mode 2) null or undefined.</summary>
    void CheckReceiver(Node n, int mode)
    {
        if (Object(n) || (mode == 0 && (TypeOf(n) & T.Bool) != 0)) return;
        EmitCheck(new Node(Op.CheckNotHole, n) { Imm = mode, Imm2 = (TypeOf(n) & T.Heap) != 0 ? 1 : 0 });
        SetType(n, T.Heap);
    }

    // ---- Properties ----------------------------------------------------------------------------------------------

    void GetNamed(Feedback? fb, Node o, uint name)
    {
        if (fb is null || fb.Maps.Count == 0) { Unreached(); return; }
        string key = Str.ToString(name);
        bool known = _env.Maps.TryGetValue(o, out var maps) && maps.All(m => m.Type >= InstanceType.JSObject);
        if (!known && (fb.Megamorphic || fb.Maps.Contains(0))) { Acc = Helper(Helpers.GetNamed, false, o, Const(name)); return; }
        if (!known) maps = [.. fb.Maps.Select(static m => Map.InfoOf(m))];
        if (o.IsConst && StableMap(o.Value) is { } own) maps = [own];
        var accesses = new Access[maps!.Length];
        for (int i = 0; i < accesses.Length; i++)
            if ((accesses[i] = AccessOf(maps[i], name, key)).Kind == AccessKind.Slow) { Acc = Helper(Helpers.GetNamed, false, o, Const(name)); return; }
        if (accesses.All(a => a == accesses[0]))
        {
            if (maps.All(static m => m.Type <= InstanceType.TwoByteSliced)) CheckString(o); else CheckMaps(o, maps);
            Acc = accesses[0] switch
            {
                { Kind: AccessKind.Constant, Value: var v } => Const(v),
                { Kind: AccessKind.Field } a => LoadField(o, a.Offset, a.Type),
                var a => LoadField(LoadField(o, JSObj.kProperties, T.Heap), a.Offset),
            };
            return;
        }
        if ((TypeOf(o) & T.Smi) != 0) throw new DeadCode();
        Acc = EmitCheck(new Node(Op.LoadPolymorphic, o) { Maps = maps, Accesses = accesses, Imm = (TypeOf(o) & T.Heap) != 0 ? 1 : 0 });
    }

    Access AccessOf(MapInfo m, uint name, string key)
    {
        uint holder;
        if (m.Type is >= InstanceType.OneByteString and <= InstanceType.TwoByteSliced)
        {
            if (key == "length") return new(AccessKind.Field, Str.kLength, 0, T.Smi);
            holder = Roots2.StringPrototype;
        }
        else if (m.Type < InstanceType.JSObject || (m.Type == InstanceType.JSFunction && key == "prototype") || (m.Type == InstanceType.JSRegExp && Runtime.IsRegExpProperty(name))) return new(AccessKind.Slow, 0, 0);
        else if (m.Type == InstanceType.JSArray && key == "length") return new(AccessKind.Field, JSObj.kArrayLength, 0, T.Smi);
        else
        {
            int i = m.Find(name);
            if (i >= 0) return i < m.InObject ? new(AccessKind.Field, m.Header + 4 * i, 0) : new(AccessKind.OutOfObject, FixedArrays.kHeader + 4 * (i - m.InObject), 0);
            holder = m.Prototype;
        }
        // On the prototype chain, or nowhere: constant while the prototypes stay as they are.
        for (; holder != 0; holder = m.Prototype)
        {
            m = Map.InfoOf(Heap.At(holder, 0));
            DependOnProperties(m);
            if (m.Find(name) is >= 0 and var i) return Runtime.ReadField(holder, m, i) is var v && Heap.IsYoung(v) ? new(AccessKind.Slow, 0, 0) : new(AccessKind.Constant, 0, Const(v).Value);
        }
        return new(AccessKind.Constant, 0, Odd.Undefined);
    }

    void SetNamed(Feedback? fb, Node o, uint name, Node v)
    {
        if (fb is null || fb.Maps.Count == 0) { Unreached(); return; }
        MapInfo[] maps = _env.Maps.GetValueOrDefault(o) ?? [.. fb.Maps.Select(static m => Map.InfoOf(m))];
        if (o.IsConst && StableMap(o.Value) is { } own) maps = [own];
        if ((fb.Megamorphic && !_env.Maps.ContainsKey(o)) || maps.Any(m => m.Folded || m.Type < InstanceType.JSObject || (m.Type != InstanceType.JSObject && Str.ToString(name) is "length" or "prototype" or "lastIndex"))) { Store(Helpers.SetNamed, o, Const(name), v); return; }
        foreach (MapInfo m in maps) Dependencies.Add((m.Stores, () => !m.Folded));
        MapInfo map = maps[0];
        int index = map.Find(name);
        if (maps.Any(m => m.Find(name) != index || m.InObject != map.InObject || m.Header != map.Header) || (index < 0 && maps.Length > 1)) { Store(Helpers.SetNamed, o, Const(name), v); return; }
        if (index >= 0)
        {
            CheckMaps(o, maps);
            if (index < map.InObject) StoreField(o, map.Header + 4 * index, v);
            else StoreField(LoadField(o, JSObj.kProperties, T.Heap), FixedArrays.kHeader + 4 * (index - map.InObject), v);
            return;
        }
        index = map.Count;
        int extra = index - map.InObject;
        if (extra >= 3) { Store(Helpers.SetNamed, o, Const(name), v); return; }                 // (Runtime.GrowProperties: three at a time)
        map.Leave();
        CheckMaps(o, maps!);
        MapInfo to = map!.With(name);
        if (extra < 0) StoreField(o, map.Header + 4 * index, v);
        else if (extra > 0) StoreField(LoadField(o, JSObj.kProperties, T.Heap), FixedArrays.kHeader + 4 * extra, v);
        else
        {
            Node p = Alloc(Map.FixedArray, FixedArrays.kHeader + 12, [(FixedArrays.kLength, Const(6)), (FixedArrays.kHeader, v), (FixedArrays.kHeader + 4, Const(Odd.Undefined)), (FixedArrays.kHeader + 8, Const(Odd.Undefined))]);
            StoreField(o, JSObj.kProperties, p);
        }
        // Another reference to the same object would have the old map.
        foreach (Node other in _env.Maps.Keys.Where(k => k != o && k.Op != Op.Alloc && _env.Maps[k].Contains(map)).ToList()) _env.Maps.Remove(other);
        if (o.Op == Op.Alloc && _block!.Nodes.LastOrDefault() == o) o.Value = to.Map;
        else Emit(new Node(Op.StoreMap, o) { Value = to.Map });
        _env.Maps[o] = [to];
    }

    // ---- Calls ---------------------------------------------------------------------------------------------------

    void Call(Feedback? fb, Node callee, Node receiver, IEnumerable<int> registers)
    {
        Node[] args = [receiver, .. registers.Select(Get)];
        if (fb?.Target is null) { Unreached(); return; }
        if (callee.IsConst && Runtime.Function(callee.Value).Builtin == Builtin.FunctionCall)
        {
            // f.call(receiver, ...): a call of f
            callee = receiver;
            args = args.Length > 1 ? args[1..] : [Const(Odd.Undefined)];
            CallDynamic(callee, args);
            return;
        }
        if (!callee.IsConst)
        {
            if (fb.TargetsDiffer || fb.Target.Closures != 1 || fb.Target.Builtin != Builtin.None && fb.Target.UsesArguments) { CallDynamic(callee, args); return; }
            DependOnClosure(fb.Target);
            uint function = Heap.At(fb.Target.ClosureCell, 4);
            EmitCheck(new Node(Op.CheckValue, callee) { Value = Const(function).Value });
            callee = Const(function);
        }
        CallKnown(fb, callee, args);
    }

    enum Via { Table, Generic, New }
    void CallDynamic(Node callee, Node[] args, Via via = Via.Table)
    {
        FrameState after = StateAfter();
        Effect();
        Acc = Emit(new Node(Op.CallDynamic, [callee, .. args]) { Imm = (int)via, After = after });
    }

    void CallKnown(Feedback fb, Node callee, Node[] args)
    {
        FunctionInfo f = Runtime.Function(callee.Value);
        switch (f.Builtin)
        {
            case Builtin.CharCodeAt when args.Length > 1:
                CheckString(args[0]); CheckSmi(args[1]);
                bool outside = (fb.Kind & Kind.OutOfBounds) != 0;
                Node n = new(Op.CharCodeAt, args[0], args[1]) { Imm = outside ? 1 : 0, Type = outside ? T.None : T.Smi };
                Acc = outside ? Emit(n) : EmitCheck(n);
                return;
            case Builtin.Slice when args.Length == 3 && (TypeOf(args[0]) & T.String) != 0: Acc = Helper(Helpers.Slice, false, args); Acc.Type = T.Heap | T.String; return;
            case Builtin.Test when args.Length == 2 && _env.Maps.TryGetValue(args[0], out var m) && m is [{ Type: InstanceType.JSRegExp }]: Acc = Helper(Helpers.RegExpTest, false, args); Acc.Type = T.Heap | T.Bool; return;
            case Builtin.Push when args.Length == 2 && _env.Maps.TryGetValue(args[0], out var m) && m is [var a] && a.Map == Map.Array:
                foreach (var key in _env.Fields.Keys.Where(static k => k.Item2 is JSObj.kArrayLength or JSObj.kElements).ToList()) _env.Fields.Remove(key);
                Acc = Emit(new Node(Op.ArrayPush, args) { Type = T.Smi, NoBarrier = (TypeOf(args[1]) & T.Smi) != 0 }); return;
            case Builtin.Pop when _env.Maps.TryGetValue(args[0], out var m) && m is [var a] && a.Map == Map.Array:
                foreach (var key in _env.Fields.Keys.Where(static k => k.Item2 is JSObj.kArrayLength or JSObj.kElements).ToList()) _env.Fields.Remove(key);
                Acc = Emit(new Node(Op.ArrayPop, args[0])); return;
            case Builtin.None: break;
            default:
                if (f.UsesArguments) CallDynamic(callee, args, Via.Generic); else Invoke(f, callee, args);
                return;
        }
        if (f.UsesArguments) { CallDynamic(callee, args, Via.Generic); return; }
        if (ShouldInline(f)) { Inline(f, callee, args, null); return; }
        Invoke(f, callee, args);
    }

    void Invoke(FunctionInfo f, Node callee, Node[] args, Node? newReceiver = null)
    {
        if (args.Length > f.Params) args = args[..f.Params];
        while (args.Length < f.Params) args = [.. args, Const(Odd.Undefined)];
        FrameState after = StateAfter(resultReceiver: newReceiver);
        Effect();
        Acc = Emit(new Node(Op.Call, [callee, .. args]) { Target = f, After = after });
    }

    bool ShouldInline(FunctionInfo f)
    {
        f.Prepare();
        if (f.Code.Length > 120 || _f.Depth >= 5 || f.Code.Length > _budget || f.Budget == 0 || f.NewTarget >= 0) return false;
        if (f.Code.Any(static n => n.Op is Bytecode.CreateFunctionContext or Bytecode.CreateFunctionContextWithCells or Bytecode.CreateClosure)) return false;
        for (Frame? p = _f; p is not null; p = p.Outer) if (p.F == f) return false;
        return true;
    }

    void Inline(FunctionInfo f, Node callee, Node[] args, Node? receiver)
    {
        _budget -= f.Code.Length;
        // The caller continues after this bytecode with the result: its frame as of then.
        Frame caller = _f;
        FrameState state = StateAfter();
        Node?[] saved = _env.Regs;
        _env.Regs = new Node?[f.FrameSize];
        for (int i = 0; i < f.Params; i++) _env.Regs[i] = i < args.Length ? args[i] : Const(Odd.Undefined);
        Build(f, callee, state, receiver, caller.Depth + 1);
        if (_block is null) return;
        Node result = _env.Regs[0]!;
        _env.Regs = (Node?[])saved.Clone();
        Acc = result;
    }

    void Construct(Feedback? fb, Node callee, Node[] args)
    {
        if (fb?.Target is null) { Unreached(); return; }
        FunctionInfo f = fb.Target;
        if (fb.TargetsDiffer || f.Closures != 1 || f.Builtin != Builtin.None || f.UsesArguments || f.NewTarget >= 0) { CallDynamic(callee, [Const(Odd.Undefined), .. args], Via.New); return; }
        f.Prepare();
        uint function = Heap.At(f.ClosureCell, 4);
        MapInfo map = Runtime.InitialMap(function);
        if (map.Constructions < 7) { if (_final) { CallDynamic(callee, [Const(Odd.Undefined), .. args], Via.New); return; } throw new TryLater(); }
        DependOnClosure(f);
        if (!callee.IsConst) EmitCheck(new Node(Op.CheckValue, callee) { Value = Const(function).Value });
        callee = Const(function);
        bool inline = ShouldInline(f);
        // The call's frame state must not see the object: nothing after the allocation returns to this bytecode.
        Node receiver = AllocObject(map);
        args = [receiver, .. args];
        if (inline) { Inline(f, callee, args, receiver); return; }
        Invoke(f, callee, args, receiver);
        Acc = Emit(new Node(Op.ConstructResult, Acc, receiver) { Type = T.Heap });
    }
}

enum Helpers
{
    NewContext, NewClosure, ObjectLiteral, ArrayLiteral, RegExpLiteral, RegExpTest, GetKeyed, SetKeyed, GetNamed, SetNamed, Delete, InstanceOf, Throw, TypeofGlobal, ToNumber, ToObject, ForInEnumerate, ForInNext, StackGuard, Add, StrictEquals, LooseEquals, Less, LessEqual, Greater, GreaterEqual,
    ToBoolean, Slice, TypeOf,
    // called with every register saved
    Sub, Mul, And, Or, Shl, Sar, Mod, Div,
    AllocSlow, Record, Push, CharCodeAt, Interrupt,
}
