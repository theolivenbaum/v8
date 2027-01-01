// x64 code for an allocated graph, after src/maglev/maglev-code-generator.cc
// and src/maglev/x64/maglev-ir-x64.cc. r14 is the cage base, r13 the Roots,
// r10 and r11 are scratch; a frame is rbp, the spill slots and, at the bottom,
// room for outgoing arguments, which a callee finds above its return address.
using System.Runtime.InteropServices;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;
using RA = V8Sharp.NativeHeap.RegisterAllocator;

namespace V8Sharp.NativeHeap;

/// <summary>A place where code goes back to the interpreter.</summary>
sealed record DeoptExit(CompiledCode Owner, FrameState State, Loc[] Locations, string Reason);

sealed unsafe class CodeGenerator(CompiledCode code, GraphBuilder graph, RegisterAllocator allocator)
{
    readonly Assembler _a = new();
    readonly List<Label> _labels = [];
    readonly List<(Label, Action)> _deferred = [];
    readonly List<(Label, int)> _exits = [];
    readonly List<(nint Table, Label[] Targets)> _tables = [];
    readonly List<(Label, Node?)> _sites = [];
    Label _throw;
    int _frame;

    const Register rax = Register.rax, rsp = Register.rsp, rbp = Register.rbp, s1 = Register.r10, s2 = Register.r11, roots = Register.r13, cage = Register.r14;

    static Register R(int r) => (Register)r;
    static Operand Field(Register o, int offset) => new(cage, offset - 1, o);
    Operand Slot(int s) => s <= RA.kArgs ? new(rbp, 16 + 8 * (RA.kArgs - s)) : new(rbp, -8 * (s + 1));

    public static int LastSize;

    public nint Generate()
    {
        foreach (Block _ in graph.Blocks) _labels.Add(_a.NewLabel());
        _throw = _a.NewLabel();
        _frame = (8 * (allocator.Slots + allocator.Outgoing) + 15) & ~15;
        _a.Pushq(rbp); _a.Movq(rbp, rsp);
        if (_frame != 0) _a.Subq(rsp, _frame);
        _a.Cmpq(rsp, new Operand(roots, Roots.kStackLimit));
        Label start = _a.NewLabel();
        _a.J(Condition.below, Defer(() => { CallStub(Helpers.StackGuard); Site(null); _a.Jmp(start); }));
        _a.Bind(start);
        for (int i = 0; i < graph.Blocks.Count; i++)
        {
            Block b = graph.Blocks[i];
            _a.Bind(_labels[i]);
            foreach (Node p in b.Phis) if (p.Out >= 0 && p.Slot != -1) _a.Movl(Slot(p.Slot), R(p.Out));
            foreach (Node n in b.Nodes)
            {
                if (n.Reloads is { } reloads) foreach (var (r, v) in reloads) _a.Movl(R(r), Slot(v.Slot));
                Generate(n, i);
                if (n.Out >= 0 && n.Slot != -1 && n.LastUse >= 0) _a.Movl(Slot(n.Slot), R(n.Out));
            }
        }
        for (int i = 0; i < _deferred.Count; i++) { _a.Bind(_deferred[i].Item1); _deferred[i].Item2(); }
        Label common = _a.NewLabel();
        foreach (var (label, exit) in _exits) { _a.Bind(label); _a.Movl(s1, exit); _a.Jmp(common); }
        _a.Bind(common); _a.Movq(s2, Jit.DeoptStub); _a.Jmp(s2);
        _a.Bind(_throw); _a.Subq(rsp, 8); _a.Movq(s2, Jit.ThrowStub); _a.Jmp(s2);   // (to the return address of the call that failed)
        LastSize = _a.Code.Length;
        nint address = ExecutableMemory.Add(_a.Code);
        foreach (var (at, n) in _sites) Jit.AddSite(new CallSite { Code = code, State = n?.After, Locations = n?.AfterLocs }, address + _a.PositionOf(at));
        foreach (var (table, targets) in _tables) for (int i = 0; i < targets.Length; i++) ((nint*)table)[i] = address + _a.PositionOf(targets[i]);
        return address;
    }

    /// <summary>After a call: where an exception or the return to invalid code continues (V8: the safepoint table's deoptimization entries and the handler table).</summary>
    void Site(Node? n) { Label l = _a.NewLabel(); _a.Bind(l); _sites.Add((l, n)); }

    Label Defer(Action code) { Label l = _a.NewLabel(); _deferred.Add((l, code)); return l; }

    Label Exit(Node n)
    {
        if (n.ExitId < 0)
        {
            n.ExitId = _exits.Count;
            Jit.Exits.Add(new DeoptExit(code, n.State!, n.StateLocs!, n.Op.ToString()));
            _exits.Add((_a.NewLabel(), Jit.Exits.Count - 1));
        }
        return _exits[n.ExitId].Item1;
    }

    /// <summary>An input in a register; a constant goes to the scratch register given.</summary>
    Register In(Node n, int k, Register scratch)
    {
        if (n.InRegs[k] >= 0) return R(n.InRegs[k]);
        _a.Movl(scratch, (int)n.In[k].Value);
        return scratch;
    }

    void Move(Register to, Loc from)
    {
        if (from.Reg >= 0) { if (R(from.Reg) != to) _a.Movl(to, R(from.Reg)); }
        else if (from.Reg == Loc.kConst) { if (from.Value == 0) _a.Xorl(to, to); else _a.Movl(to, (int)from.Value); }
        else _a.Movl(to, Slot(from.Slot));
    }

    void Moves(List<(Loc To, Loc From)> moves)
    {
        // Parallel moves: first those whose target nothing still reads; a cycle is broken with a scratch register.
        var left = new List<(Loc To, Loc From)>(moves);
        while (left.Count > 0)
        {
            int i = left.FindIndex(m => !left.Exists(o => o != m && o.From == m.To));
            if (i < 0)
            {
                Loc blocked = left[0].To;
                if (blocked.Reg >= 0) _a.Movl(s2, R(blocked.Reg)); else _a.Movl(s2, Slot(blocked.Slot));
                for (int k = 0; k < left.Count; k++) if (left[k].From == blocked) left[k] = (left[k].To, Loc.R(RA.r11));
                continue;
            }
            var (to, from) = left[i];
            left.RemoveAt(i);
            if (to.Reg >= 0) Move(R(to.Reg), from);
            else if (from.Reg >= 0) _a.Movl(Slot(to.Slot), R(from.Reg));
            else if (from.Reg == Loc.kConst) _a.Movl(Slot(to.Slot), (int)from.Value);
            else { _a.Movl(s1, Slot(from.Slot)); _a.Movl(Slot(to.Slot), s1); }
        }
    }

    Label EdgeLabel(Edge e)
    {
        if (e.Moves.Count == 0) return _labels[e.To.Index];
        return Defer(() => { Moves(e.Moves); _a.Jmp(_labels[e.To.Index]); });
    }

    void Goto(Edge e, int block) { Moves(e.Moves); if (e.To.Index != block + 1) _a.Jmp(_labels[e.To.Index]); }

    void Compare(Node n, int a, int b)
    {
        if (n.Cond is CondKind.Nullish or CondKind.NotNullish)
        {
            // undefined and null are neighbours
            _a.Leal(s1, new Operand(In(n, a, s1), -(int)Odd.Undefined)); _a.Cmpl(s1, (int)(Odd.Null - Odd.Undefined));
            return;
        }
        if (n.InRegs[b] < 0) _a.Cmpl(In(n, a, s1), (int)n.In[b].Value);
        else _a.Cmpl(In(n, a, s1), R(n.InRegs[b]));
    }

    static Condition Cc(CondKind k) => k switch
    {
        CondKind.Equal => Condition.equal, CondKind.Nullish => Condition.below_equal, CondKind.NotNullish => Condition.above, CondKind.NotEqual => Condition.not_equal, CondKind.Less => Condition.less,
        CondKind.LessEqual => Condition.less_equal, CondKind.Greater => Condition.greater, _ => Condition.greater_equal,
    };

    /// <summary>JumpIfToBoolean: to one of the labels. A heap number exits: the feedback had none.</summary>
    void Truthy(Node n, Label yes, Label no)
    {
        Register v = In(n, 0, s2);
        _a.Cmpl(v, (int)Odd.True); _a.J(Condition.equal, yes);
        _a.Leal(s1, new Operand(v, -(int)Odd.Undefined)); _a.Cmpl(s1, (int)(Roots2.EmptyString - Odd.Undefined)); _a.J(Condition.below_equal, no);
        _a.Testl(v, v); _a.J(Condition.equal, no);
        _a.Testl(v, 1); _a.J(Condition.equal, yes);
        _a.Cmpl(Field(v, 0), (int)Map.HeapNumber); _a.J(Condition.not_equal, yes);
        _a.Jmp(Exit(n));
    }

    void CheckHeap(Node n, Register v) { if (!n.In[0].IsConst) { _a.Testl(v, 1); _a.J(Condition.equal, Exit(n)); } }


    /// <summary>The generational barrier after a store to an object; the slow part is out of line and needs its offset in r11.</summary>
    void Barrier(Register? obj, Node value, Register v, Action loadSlot)
    {
        Label done = _a.NewLabel();
        if ((value.Type & T.Heap) == 0) { _a.Testl(v, 1); _a.J(Condition.equal, done); }
        Label slow = Defer(() =>
        {
            _a.Movl(s2, v); _a.Andl(s2, ~(Heap.kPageSize - 1));
            _a.Testl(new Operand(cage, 0, s2), (int)Heap.kYoung); _a.J(Condition.equal, done);
            loadSlot();
            CallStub(Helpers.Record);
            _a.Jmp(done);
        });
        if (obj is { } o) { _a.Movl(s1, o); _a.Andl(s1, ~(Heap.kPageSize - 1)); _a.Testl(new Operand(cage, 0, s1), (int)Heap.kYoung); _a.J(Condition.equal, slow); }
        else _a.Jmp(slow);
        _a.Bind(done);
    }

    /// <summary>A call that keeps every register but the scratch ones: arguments in r10 and r11, result in r10.</summary>
    void CallStub(Helpers h) => _a.Call(new Operand(roots, Jit.kStubTable + 8 * (int)h));

    void Generate(Node n, int block)
    {
        Register o = n.Out >= 0 ? R(n.Out) : s1;
        switch (n.Op)
        {
            case Op.Param: break;
            case Op.Select:
            {
                Label done = _a.NewLabel();
                if (n.Cond is CondKind.Truthy or CondKind.Falsy)
                {
                    Label yes = _a.NewLabel(), no = _a.NewLabel();
                    Truthy(n, yes, no);
                    _a.Bind(yes); _a.Movl(o, (int)Odd.Bool(n.Cond == CondKind.Truthy)); _a.Jmp(done);
                    _a.Bind(no); _a.Movl(o, (int)Odd.Bool(n.Cond == CondKind.Falsy));
                }
                else
                {
                    Compare(n, 0, 1);
                    _a.Movl(o, (int)Odd.True); _a.J(Cc(n.Cond), done); _a.Movl(o, (int)Odd.False);
                }
                _a.Bind(done);
                break;
            }
            case Op.CompareNumbers:
            {
                Label done = _a.NewLabel();
                Label slow = Defer(() =>
                {
                    if (n.InRegs[0] < 0) _a.Movl(s1, (int)n.In[0].Value); else _a.Movl(s1, R(n.InRegs[0]));
                    if (n.InRegs[1] < 0) _a.Movl(s2, (int)n.In[1].Value); else _a.Movl(s2, R(n.InRegs[1]));
                    CallStub((Helpers)n.Imm); _a.Movl(o, s1); _a.Jmp(done);
                });
                for (int i = 0; i < 2; i++) if (n.InRegs[i] >= 0) { _a.Testl(R(n.InRegs[i]), 1); _a.J(Condition.not_equal, slow); } else if (!Num.IsSmi(n.In[i].Value)) _a.Jmp(slow);
                Compare(n, 0, 1);
                _a.Movl(o, (int)Odd.True); _a.J(Cc(n.Cond), done); _a.Movl(o, (int)Odd.False);
                _a.Bind(done);
                break;
            }
            case Op.Arithmetic:
            {
                Label done = _a.NewLabel();
                Label slow = Defer(() => { _a.Movl(s1, In(n, 0, s1)); _a.Movl(s2, In(n, 1, s2)); CallStub((Helpers)n.Imm); _a.Movl(o, s1); _a.Jmp(done); });
                if (n.In.Any(static i => i.IsConst && !Num.IsSmi(i.Value))) { _a.Jmp(slow); _a.Bind(done); break; }
                for (int i = 0; i < 2; i++) if (n.InRegs[i] >= 0) { _a.Testl(R(n.InRegs[i]), 1); _a.J(Condition.not_equal, slow); }
                if ((Op)n.Imm2 is Op.SmiAdd or Op.SmiSub or Op.SmiAnd or Op.SmiOr)
                {
                    _a.Movl(s1, In(n, 0, s1)); Register b = In(n, 1, s2);
                    switch ((Op)n.Imm2) { case Op.SmiAdd: _a.Addl(s1, b); break; case Op.SmiSub: _a.Subl(s1, b); break; case Op.SmiAnd: _a.Andl(s1, b); break; default: _a.Orl(s1, b); break; }
                    if ((Op)n.Imm2 is Op.SmiAdd or Op.SmiSub) _a.J(Condition.overflow, slow);
                    _a.Movl(o, s1);
                }
                else if ((Op)n.Imm2 == Op.SmiMul)
                {
                    _a.Movl(s1, In(n, 0, s1)); _a.Sarl(s1, 1); _a.Imull(s1, In(n, 1, s2)); _a.J(Condition.overflow, slow);
                    _a.Testl(s1, s1); _a.J(Condition.equal, slow);      // (perhaps -0)
                    _a.Movl(o, s1);
                }
                else _a.Jmp(slow);
                _a.Bind(done);
                break;
            }
            case Op.TypeOfIs:
            {
                Label done = _a.NewLabel();
                Register v = In(n, 0, s1);
                _a.Movl(o, (int)Odd.Bool(n.Imm == 1)); _a.Testl(v, 1); _a.J(Condition.equal, done);
                if (n.Imm == 1) _a.Cmpl(Field(v, 0), (int)Map.HeapNumber);
                else { _a.Movl(s1, Field(v, 0)); _a.Movzxwl(s1, Field(s1, Map.kTypeAndSize)); _a.Cmpl(s1, (int)(n.Imm == 2 ? InstanceType.JSObject : InstanceType.JSFunction)); }
                if (n.Imm == 2) { _a.Movl(o, (int)Odd.True); _a.J(Condition.above_equal, done); _a.Movl(o, (int)Odd.False); _a.Bind(done); break; }
                _a.Movl(o, (int)Odd.True); _a.J(Condition.equal, done); _a.Movl(o, (int)Odd.False);
                _a.Bind(done);
                break;
            }
            case Op.StringEqual:
            {
                // StringEqual: the same string, two internalized ones or different lengths decide it; else the characters
                Label done = _a.NewLabel(), no = _a.NewLabel();
                Register x = In(n, 0, s1), y = In(n, 1, s2);
                Label slow = Defer(() => { _a.Movl(s1, In(n, 0, s1)); _a.Movl(s2, In(n, 1, s2)); CallStub(Helpers.StrictEquals); _a.Movl(o, s1); _a.Jmp(done); });
                if (n.Imm == 1) { _a.Jmp(slow); _a.Bind(done); break; }          // (not known to be strings)
                _a.Movl(o, (int)Odd.True);
                _a.Cmpl(x, y); _a.J(Condition.equal, done);
                _a.Movl(o, Field(x, Str.kLength)); _a.Cmpl(o, Field(y, Str.kLength)); _a.J(Condition.not_equal, no);
                _a.Movl(o, Field(x, 0)); _a.Movl(o, Field(o, Map.kTypeAndSize)); _a.Testl(o, 2); _a.J(Condition.equal, slow);
                _a.Movl(o, Field(y, 0)); _a.Movl(o, Field(o, Map.kTypeAndSize)); _a.Testl(o, 2); _a.J(Condition.equal, slow);
                _a.Bind(no); _a.Movl(o, (int)Odd.False);
                _a.Bind(done);
                break;
            }
            case Op.Concat:
            {
                // "" + b, which is how scanners start; otherwise a copy
                Label done = _a.NewLabel();
                Label slow = Defer(() => { _a.Movl(s1, In(n, 0, s1)); _a.Movl(s2, In(n, 1, s2)); CallStub(Helpers.Add); _a.Movl(o, s1); _a.Jmp(done); });
                _a.Cmpl(In(n, 0, s1), (int)Roots2.EmptyString); _a.J(Condition.not_equal, slow);
                _a.Movl(o, In(n, 1, o));
                _a.Bind(done);
                break;
            }
            case Op.CheckSmi: if (n.In[0].IsConst) { _a.Jmp(Exit(n)); break; } _a.Testl(R(n.InRegs[0]), 1); _a.J(Condition.not_equal, Exit(n)); break;
            case Op.CheckValue: _a.Cmpl(In(n, 0, s1), (int)n.Value); _a.J(Condition.not_equal, Exit(n)); break;
            case Op.CheckMaps:
            {
                Register v = In(n, 0, s1);
                if (n.Imm == 0) CheckHeap(n, v);
                if (n.Maps!.Length == 1) { _a.Cmpl(Field(v, 0), (int)n.Maps[0].Map); _a.J(Condition.not_equal, Exit(n)); break; }
                Label ok = _a.NewLabel();
                _a.Movl(s1, Field(v, 0));
                for (int i = 0; i < n.Maps.Length; i++) { _a.Cmpl(s1, (int)n.Maps[i].Map); if (i < n.Maps.Length - 1) _a.J(Condition.equal, ok); else _a.J(Condition.not_equal, Exit(n)); }
                _a.Bind(ok);
                break;
            }
            case Op.CheckString:
            {
                Register v = In(n, 0, s1);
                if (n.Imm == 0) CheckHeap(n, v);
                _a.Movl(s1, Field(v, 0)); _a.Movzxwl(s1, Field(s1, Map.kTypeAndSize));
                _a.Subl(s1, (int)InstanceType.OneByteString); _a.Cmpl(s1, (int)InstanceType.TwoByteSliced - (int)InstanceType.OneByteString); _a.J(Condition.above, Exit(n));
                break;
            }
            case Op.CheckNotHole:
            {
                Register v = In(n, 0, s1);
                if (n.Imm2 == 0) CheckHeap(n, v);
                _a.Movl(s1, Field(v, 0)); _a.Movzxwl(s1, Field(s1, Map.kTypeAndSize));
                _a.Cmpl(s1, (int)InstanceType.JSObject);
                if (n.Imm == 1) { _a.J(Condition.below, Exit(n)); break; }
                Label ok = _a.NewLabel();
                _a.J(Condition.above_equal, ok);
                if (n.Imm == 0) { _a.Cmpl(s1, (int)InstanceType.Oddball); _a.J(Condition.not_equal, Exit(n)); }
                else { _a.Leal(s1, new Operand(v == s1 ? throw new InvalidOperationException() : v, -(int)Odd.Undefined)); _a.Cmpl(s1, (int)(Odd.Null - Odd.Undefined)); _a.J(Condition.above, Exit(n)); }
                _a.Bind(ok);
                break;
            }
            case Op.LoadField: _a.Movl(o, Field(In(n, 0, s1), n.Imm)); break;
            case Op.LoadPolymorphic:
            {
                Register v = In(n, 0, s2);
                if (n.Imm == 0) CheckHeap(n, v);
                _a.Movl(s1, Field(v, 0));
                Label done = _a.NewLabel();
                for (int i = 0; i < n.Maps!.Length; i++)
                {
                    Label next = _a.NewLabel();
                    _a.Cmpl(s1, (int)n.Maps[i].Map); _a.J(Condition.not_equal, i == n.Maps.Length - 1 ? Exit(n) : next);
                    Access x = n.Accesses![i];
                    if (x.Kind == AccessKind.Constant) _a.Movl(o, (int)x.Value);
                    else if (x.Kind == AccessKind.Field) _a.Movl(o, Field(v, x.Offset));
                    else { _a.Movl(o, Field(v, JSObj.kProperties)); _a.Movl(o, Field(o, x.Offset)); }
                    if (i < n.Maps.Length - 1) _a.Jmp(done);
                    _a.Bind(next);
                }
                _a.Bind(done);
                break;
            }
            case Op.StoreField:
            {
                Register obj = In(n, 0, s1);
                if (n.In[1].IsConst) _a.Movl(Field(obj, n.Imm), (int)n.In[1].Value); else _a.Movl(Field(obj, n.Imm), R(n.InRegs[1]));
                if (n.NoBarrier) break;
                Node on = n.In[0];
                Barrier(on.IsConst ? null : obj, n.In[1], R(n.InRegs[1]), () => { if (on.IsConst) _a.Movl(s1, (int)on.Value); else _a.Movl(s1, obj); _a.Movl(s2, n.Imm); });
                break;
            }
            case Op.StoreMap: _a.Movl(Field(In(n, 0, s1), 0), (int)n.Value); break;
            case Op.LoadElement:
            {
                Register a = In(n, 0, s2);
                Index(n, a);
                _a.Movl(s1, Field(a, JSObj.kElements)); _a.Addq(s1, cage);
                _a.Movl(s1, n.InRegs[1] < 0 ? new Operand(s1, FixedArrays.kHeader - 1 + 2 * (int)n.In[1].Value) : new Operand(s1, FixedArrays.kHeader - 1, R(n.InRegs[1]), ScaleFactor.times_2));
                _a.Cmpl(s1, (int)Odd.Hole); _a.J(Condition.equal, Exit(n));
                _a.Movl(o, s1);
                break;
            }
            case Op.StoreElement:
            {
                Register a = In(n, 0, s2);
                Index(n, a);
                _a.Movl(s1, Field(a, JSObj.kElements)); _a.Addq(s1, cage);
                Operand at = n.InRegs[1] < 0 ? new Operand(s1, FixedArrays.kHeader - 1 + 2 * (int)n.In[1].Value) : new Operand(s1, FixedArrays.kHeader - 1, R(n.InRegs[1]), ScaleFactor.times_2);
                if (n.In[2].IsConst) { _a.Movl(at, (int)n.In[2].Value); break; }
                _a.Movl(at, R(n.InRegs[2]));
                if (n.NoBarrier) break;
                Barrier(s1, n.In[2], R(n.InRegs[2]), () =>
                {
                    a = In(n, 0, s2);
                    _a.Movl(s1, Field(a, JSObj.kElements));
                    if (n.InRegs[1] < 0) _a.Movl(s2, FixedArrays.kHeader + 2 * (int)n.In[1].Value); else _a.Leal(s2, new Operand(R(n.InRegs[1]), FixedArrays.kHeader, R(n.InRegs[1])));
                });
                break;
            }
            case Op.SmiAdd or Op.SmiSub:
                _a.Movl(s1, In(n, 0, s1));
                if (n.InRegs[1] < 0) { if (n.Op == Op.SmiAdd) _a.Addl(s1, (int)n.In[1].Value); else _a.Subl(s1, (int)n.In[1].Value); }
                else if (n.Op == Op.SmiAdd) _a.Addl(s1, R(n.InRegs[1])); else _a.Subl(s1, R(n.InRegs[1]));
                _a.J(Condition.overflow, Exit(n));
                _a.Movl(o, s1);
                break;
            case Op.SmiMul:
            {
                _a.Movl(s1, In(n, 0, s1)); _a.Sarl(s1, 1);
                Register b = In(n, 1, s2);
                _a.Imull(s1, b); _a.J(Condition.overflow, Exit(n));
                // 0 from a negative number is -0
                Label ok = _a.NewLabel();
                _a.Testl(s1, s1); _a.J(Condition.not_equal, ok);
                _a.Movl(s2, b); _a.Orl(s2, In(n, 0, s1)); _a.J(Condition.negative, Exit(n));
                _a.Xorl(s1, s1);
                _a.Bind(ok);
                _a.Movl(o, s1);
                break;
            }
            case Op.SmiAnd or Op.SmiOr:
                _a.Movl(s1, In(n, 0, s1));
                if (n.InRegs[1] < 0) { if (n.Op == Op.SmiAnd) _a.Andl(s1, (int)n.In[1].Value); else _a.Orl(s1, (int)n.In[1].Value); }
                else if (n.Op == Op.SmiAnd) _a.Andl(s1, R(n.InRegs[1])); else _a.Orl(s1, R(n.InRegs[1]));
                _a.Movl(o, s1);
                break;
            case Op.SmiSar:
                _a.Movl(s1, In(n, 0, s1)); _a.Sarl(s1, (int)n.In[1].Value >> 1 & 31); _a.Andl(s1, ~1); _a.Movl(o, s1);
                break;
            case Op.SmiShl:
            {
                int by = (int)n.In[1].Value >> 1 & 31;
                _a.Movl(s1, In(n, 0, s1)); _a.Shll(s1, by); _a.Movl(s2, s1); _a.Sarl(s2, by);
                _a.Cmpl(s2, In(n, 0, rax)); _a.J(Condition.not_equal, Exit(n));
                _a.Movl(o, s1);
                break;
            }
            case Op.Alloc:
            {
                Label ok = _a.NewLabel();
                _a.Movl(o, new Operand(roots, Roots.kTop)); _a.Leal(s1, new Operand(o, n.Imm));
                _a.Cmpl(s1, new Operand(roots, Roots.kLimit));
                _a.J(Condition.above, Defer(() => { _a.Movl(s1, n.Imm); CallStub(Helpers.AllocSlow); _a.Movl(o, s1); _a.Jmp(ok); }));
                _a.Movl(new Operand(roots, Roots.kTop), s1); _a.Addl(o, 1);
                _a.Bind(ok);
                _a.Movl(Field(o, 0), (int)n.Value);
                for (int i = 0; i < n.Inits!.Count; i++)
                {
                    Loc v = n.StateLocs![i];
                    if (v.Reg == Loc.kConst) _a.Movl(Field(o, n.Inits[i].Offset), (int)v.Value);
                    else if (v.Reg >= 0) _a.Movl(Field(o, n.Inits[i].Offset), R(v.Reg));
                    else { _a.Movl(s1, Slot(v.Slot)); _a.Movl(Field(o, n.Inits[i].Offset), s1); }
                }
                break;
            }
            case Op.CharCodeAt:
            {
                Register s = In(n, 0, s2);
                Label outside = n.Imm == 0 ? Exit(n) : default, done = _a.NewLabel();
                if (n.Imm != 0) outside = Defer(() => { _a.Movl(o, (int)Jit.NaN); _a.Jmp(done); });
                if (n.InRegs[1] < 0) { _a.Movl(s1, (int)n.In[1].Value); _a.Cmpl(s1, Field(s, Str.kLength)); } else _a.Cmpl(R(n.InRegs[1]), Field(s, Str.kLength));
                _a.J(Condition.above_equal, outside);
                _a.Movl(s1, Field(s, 0)); _a.Testl(Field(s1, Map.kTypeAndSize), (int)InstanceType.TwoByteSliced);
                Label shift = _a.NewLabel();
                _a.J(Condition.not_equal, Defer(() =>
                {
                    Label sliced = _a.NewLabel();
                    _a.Movl(s1, Field(In(n, 0, s2), 0)); _a.Testl(Field(s1, Map.kTypeAndSize), (int)InstanceType.OneByteSliced); _a.J(Condition.not_equal, sliced);
                    Register s0 = In(n, 0, s2);
                    _a.Leaq(s1, new Operand(cage, 0, s0));
                    Register i = In(n, 1, s2);
                    _a.Movzxwl(o, new Operand(s1, Str.kChars - 1, i));
                    _a.Jmp(shift);
                    _a.Bind(sliced);
                    _a.Movl(s1, In(n, 0, s1)); _a.Movl(s2, In(n, 1, s2)); CallStub(Helpers.CharCodeAt); _a.Movl(o, s1); _a.Jmp(done);
                }));
                _a.Leaq(s1, new Operand(cage, 0, s));
                _a.Movl(s2, In(n, 1, s2)); _a.Shrl(s2, 1);
                _a.Movzxbl(o, new Operand(s1, Str.kChars - 1, s2));
                _a.Bind(shift);
                _a.Addl(o, o);
                _a.Bind(done);
                break;
            }
            case Op.ArrayPush:
            {
                Register a = In(n, 0, o);
                Label done = _a.NewLabel();
                Node value = n.In[1];
                Label slow = Defer(() => { _a.Movl(s1, a); if (value.IsConst) _a.Movl(s2, (int)value.Value); else _a.Movl(s2, R(n.InRegs[1])); CallStub(Helpers.Push); _a.Movl(o, s1); _a.Jmp(done); });
                _a.Movl(s1, Field(a, JSObj.kElements)); _a.Movl(s2, Field(a, JSObj.kArrayLength));
                _a.Cmpl(s2, Field(s1, FixedArrays.kLength)); _a.J(Condition.above_equal, slow);
                _a.Addq(s1, cage);
                var at = new Operand(s1, FixedArrays.kHeader - 1, s2, ScaleFactor.times_2);
                if (value.IsConst) _a.Movl(at, (int)value.Value); else _a.Movl(at, R(n.InRegs[1]));
                _a.Addl(s2, 2); _a.Movl(Field(a, JSObj.kArrayLength), s2); _a.Movl(o, s2);
                if (!value.IsConst && !n.NoBarrier)
                    Barrier(s1, value, R(n.InRegs[1]), () => { _a.Movl(s1, Field(a, JSObj.kElements)); _a.Leal(s2, new Operand(o, FixedArrays.kHeader - 4, o)); });
                _a.Bind(done);
                break;
            }
            case Op.ArrayPop:
            {
                Register a = In(n, 0, o);
                Label done = _a.NewLabel();
                _a.Movl(s2, Field(a, JSObj.kArrayLength)); _a.Testl(s2, s2);
                _a.J(Condition.equal, Defer(() => { _a.Movl(o, (int)Odd.Undefined); _a.Jmp(done); }));
                _a.Subl(s2, 2); _a.Movl(Field(a, JSObj.kArrayLength), s2);
                _a.Movl(s1, Field(a, JSObj.kElements)); _a.Addq(s1, cage);
                var at = new Operand(s1, FixedArrays.kHeader - 1, s2, ScaleFactor.times_2);
                _a.Movl(o, at); _a.Movl(at, (int)Odd.Hole);
                _a.Bind(done);
                break;
            }
            case Op.ConstructResult:
            {
                Label receiver = _a.NewLabel(), done = _a.NewLabel();
                Register v = In(n, 0, s2);
                _a.Cmpl(v, (int)Odd.Undefined); _a.J(Condition.equal, receiver);
                _a.Testl(v, 1); _a.J(Condition.equal, receiver);
                _a.Movl(s1, Field(v, 0)); _a.Movzxwl(s1, Field(s1, Map.kTypeAndSize)); _a.Cmpl(s1, (int)InstanceType.JSObject); _a.J(Condition.below, receiver);
                _a.Movl(o, v); _a.Jmp(done);
                _a.Bind(receiver); _a.Movl(o, In(n, 1, o));
                _a.Bind(done);
                break;
            }
            case Op.Call: Arguments(n, 1); Move(Register.rdi, n.StateLocs![0]); _a.Call(new Operand(roots, Roots.kDispatchTable + 8 * n.Target!.Id)); Site(n); break;
            case Op.CallDynamic:
            {
                Arguments(n, 1);
                for (int i = n.In.Length - 1; i < 6; i++) _a.Movl(new Operand(rsp, 8 * i), (int)Odd.Undefined);
                Move(Register.rdi, n.StateLocs![0]);
                Label done = _a.NewLabel();
                Label slow = Defer(() =>
                {
                    _a.Movq(Register.rsi, rsp); _a.Movl(Register.rdx, n.In.Length - 1);
                    _a.Movq(rax, n.Imm == 2 ? Jit.NewGenericAddress : Jit.CallGenericAddress); _a.Call(rax); Site(n);
                    _a.Cmpl(rax, -1); _a.J(Condition.equal, _throw); _a.Jmp(done);
                });
                if (n.Imm != 0) { _a.Jmp(slow); _a.Bind(done); break; }
                _a.Testl(Register.rdi, 1); _a.J(Condition.equal, slow);
                _a.Movl(rax, Field(Register.rdi, 0)); _a.Movzxwl(rax, Field(rax, Map.kTypeAndSize)); _a.Cmpl(rax, (int)InstanceType.JSFunction); _a.J(Condition.not_equal, slow);
                _a.Movl(rax, Field(Register.rdi, JSObj.kFunctionId));
                _a.Cmpl(new Operand(roots, Roots.kFormalCounts, rax, ScaleFactor.times_2), 6); _a.J(Condition.above, slow);
                _a.Call(new Operand(roots, Roots.kDispatchTable, rax, ScaleFactor.times_4)); Site(n);
                _a.Bind(done);
                break;
            }
            case Op.CallHelper:
            {
                var moves = new List<(Loc, Loc)>();
                int[] to = [RA.rdi, RA.rsi, RA.rdx];
                for (int i = 0; i < n.In.Length; i++) if (n.StateLocs![i] != Loc.R(to[i])) moves.Add((Loc.R(to[i]), n.StateLocs[i]));
                Moves(moves);
                if ((Helpers)n.Imm == Helpers.GetKeyed) _a.Movq(rax, Jit.GetKeyedAddress);
                else if ((Helpers)n.Imm is Helpers.Slice or Helpers.GetNamed or Helpers.SetNamed or Helpers.RegExpTest) _a.Movq(rax, (Helpers)n.Imm switch { Helpers.Slice => Stubs.Slice, Helpers.GetNamed => Stubs.Load, Helpers.SetNamed => Stubs.Store, _ => Stubs.Test });
                else { _a.Movl(Register.rcx, n.Imm); _a.Movq(rax, Jit.HelperAddress); }
                _a.Call(rax); Site(n);
                _a.Cmpl(rax, -1); _a.J(Condition.equal, _throw);
                break;
            }
            case Op.Jump: Goto(n.Edges![0], block); break;
            case Op.Branch:
                if (n.Cond is CondKind.Truthy or CondKind.Falsy)
                {
                    Label a = EdgeLabel(n.Edges![0]), b = _a.NewLabel();
                    if (n.Cond == CondKind.Truthy) Truthy(n, a, b); else Truthy(n, b, a);
                    _a.Bind(b);
                }
                else { Compare(n, 0, 1); _a.J(Cc(n.Cond), EdgeLabel(n.Edges![0])); }
                Goto(n.Edges![1], block);
                break;
            case Op.Switch:
            {
                Edge other = n.Edges![^1];
                var labels = new Dictionary<Edge, Label>();
                foreach (Edge e in n.Edges) if (!labels.ContainsKey(e)) labels[e] = EdgeLabel(e);
                _a.Movl(s1, In(n, 0, s1)); _a.Subl(s1, n.Imm * 2); _a.Cmpl(s1, (n.Imm2 - n.Imm) * 2); _a.J(Condition.above, labels[other]);
                nint table = (nint)NativeMemory.Alloc((nuint)(8 * (n.Edges.Length - 1)));
                _tables.Add((table, [.. n.Edges[..^1].Select(e => labels[e])]));
                _a.Movq(s2, (long)table); _a.Movq(s1, new Operand(s2, 0, s1, ScaleFactor.times_4)); _a.Jmp(s1);
                break;
            }
            case Op.Return:
                if (n.InRegs[0] >= 0) { if (n.InRegs[0] != 0) _a.Movl(rax, R(n.InRegs[0])); } else _a.Movl(rax, (int)n.In[0].Value);
                _a.Movq(rsp, rbp); _a.Popq(rbp); _a.Ret();
                break;
            case Op.Deopt: _a.Jmp(Exit(n)); break;
            case Op.Unreachable: _a.Int3(); break;
            case Op.InterruptCheck:
            {
                Label on = _a.NewLabel();
                _a.Cmpq(rsp, new Operand(roots, Roots.kStackLimit)); _a.J(Condition.below, Defer(() => { CallStub(Helpers.StackGuard); Site(null); _a.Jmp(on); }));
                _a.Bind(on);
                break;
            }
            default: throw new NotCompilable(n.Op.ToString());
        }
    }

    void Index(Node n, Register a)
    {
        if (n.InRegs[1] < 0) { _a.Movl(s1, (int)n.In[1].Value); _a.Cmpl(s1, Field(a, JSObj.kArrayLength)); }
        else _a.Cmpl(R(n.InRegs[1]), Field(a, JSObj.kArrayLength));
        _a.J(Condition.above_equal, Exit(n));
    }

    void Arguments(Node n, int first)
    {
        for (int i = first; i < n.In.Length; i++)
        {
            var at = new Operand(rsp, 8 * (i - first));
            Loc v = n.StateLocs![i];
            if (v.Reg == Loc.kConst) _a.Movl(at, (int)v.Value);
            else if (v.Reg >= 0) _a.Movl(at, R(v.Reg));
            else { _a.Movl(s1, Slot(v.Slot)); _a.Movl(at, s1); }
        }
    }
}
