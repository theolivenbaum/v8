// Register allocation after src/maglev/maglev-regalloc.cc: one forward pass
// that loads values into registers where they are used, drops all registers at
// calls, and stores a value that does not stay in a register once, at its
// definition. The first edge into a block decides the registers at its start;
// the others get moves.
namespace V8Sharp.NativeHeap;

sealed class RegisterAllocator(GraphBuilder graph)
{
    public const int rax = 0, rcx = 1, rdx = 2, rbx = 3, rsp = 4, rbp = 5, rsi = 6, rdi = 7, r8 = 8, r9 = 9, r10 = 10, r11 = 11, r12 = 12, r13 = 13, r14 = 14, r15 = 15;
    static readonly int[] s_allocatable = [rax, rcx, rdx, rsi, rdi, r8, r9, rbx, r12, r15];
    /// <summary>Slots below this are the arguments: kArgs - i.</summary>
    public const int kArgs = -100;

    public int Slots, Outgoing;
    Node?[] _regs = new Node?[16];
    readonly List<Block> _blocks = graph.Blocks;

    public static bool IsCall(Op op) => op is Op.Call or Op.CallDynamic or Op.CallHelper;
    static bool AnyInput(Op op) => IsCall(op) || op == Op.Alloc;
    static bool IsPure(Op op) => op is Op.Param or Op.Phi or Op.Select or Op.LoadField or Op.LoadPolymorphic or Op.LoadElement or Op.CharCodeAt or Op.ConstructResult or Op.CompareNumbers or Op.StringEqual or Op.Arithmetic or Op.TypeOfIs or Op.Concat or (>= Op.SmiAdd and <= Op.SmiSar) or Op.Alloc;
    static bool HasOutput(Op op) => IsPure(op) || IsCall(op) || op is Op.ArrayPush or Op.ArrayPop;
    /// <summary>The output may be written before the inputs are last read.</summary>
    static bool LateOutput(Op op) => op is Op.Alloc or Op.LoadPolymorphic or Op.Select or Op.CompareNumbers or Op.StringEqual or Op.Arithmetic or Op.TypeOfIs or Op.Concat or Op.ConstructResult or Op.ArrayPush or Op.ArrayPop;

    public static IEnumerable<Node?> StateValues(FrameState? s) { for (; s is not null; s = s.Parent) { foreach (Node? v in s.Values) yield return v; yield return s.Receiver; yield return s.ResultReceiver; } }

    public void Run()
    {
        foreach (Block b in _blocks) foreach (Node n in b.Nodes) if (n.Op == Op.Alloc) n.In = [.. n.Inits!.Select(static i => i.Value)];
        EliminateDead();
        Number();
        foreach (Block b in _blocks) Allocate(b);
    }

    void EliminateDead()
    {
        var work = new Stack<Node>();
        void Mark(Node? n) { if (n is null) return; if (n.Uses++ == 0) work.Push(n); }
        foreach (Block b in _blocks) foreach (Node n in b.Nodes) if (!IsPure(n.Op)) { n.Uses++; work.Push(n); }
        while (work.TryPop(out Node? n)) { foreach (Node i in n.In) Mark(i); foreach (Node? v in StateValues(n.State)) Mark(v); foreach (Node? v in StateValues(n.After)) Mark(v); }
        foreach (Block b in _blocks) { b.Nodes.RemoveAll(static n => n.Uses == 0); b.Phis.RemoveAll(static n => n.Uses == 0); }
    }

    void Number()
    {
        int pos = 0;
        foreach (Block b in _blocks)
        {
            b.Start = pos++;
            foreach (Node p in b.Phis) p.Id = b.Start;
            foreach (Node n in b.Nodes) n.Id = pos++;
            b.End = pos - 1;
        }
        foreach (Block b in _blocks) if (b.IsLoop) b.LoopEnd = b.Preds.Count > 1 ? b.Preds[1].From.End : b.Start;
        var loops = _blocks.Where(static b => b.IsLoop).ToList();
        void Use(Node n, int at)
        {
            if (n.IsConst) return;
            n.UsePositions.Add(at);
            foreach (Block l in loops) if (n.Id < l.Start && at >= l.Start && at <= l.LoopEnd) n.UsePositions.Add(l.LoopEnd);
        }
        foreach (Block b in _blocks)
        {
            foreach (Node p in b.Phis) for (int i = 0; i < p.In.Length; i++) Use(p.In[i], b.Preds[i].From.End);
            foreach (Node n in b.Nodes) { foreach (Node i in n.In) Use(i, n.Id); foreach (Node? v in StateValues(n.State)) if (v is not null) Use(v, n.Id); foreach (Node? v in StateValues(n.After)) if (v is not null) Use(v, n.Id); }
        }
        foreach (Block b in _blocks)
            foreach (Node n in b.Phis.Concat(b.Nodes)) { n.UsePositions.Sort(); n.LastUse = n.UsePositions.Count > 0 ? n.UsePositions[^1] : -1; }
    }

    static int NextUse(Node n, int after) { foreach (int u in n.UsePositions) if (u > after) return u; return int.MaxValue; }

    Loc LocOf(Node n)
    {
        if (n.IsConst) return Loc.C(n.Value);
        int r = Array.IndexOf(_regs, n);
        return r >= 0 ? Loc.R(r) : n.Slot != -1 ? Loc.S(n.Slot) : throw new InvalidOperationException($"{n.Op} {n.Id} is nowhere");
    }

    void Spill(Node n) { if (n.Slot == -1) n.Slot = Slots++; }

    int Free(uint locked, int pos)
    {
        foreach (int r in s_allocatable) if (_regs[r] is null && (locked >> r & 1) == 0) return r;
        int best = -1, far = -1;
        foreach (int r in s_allocatable)
            if ((locked >> r & 1) == 0 && NextUse(_regs[r]!, pos - 1) is var use && use > far) { far = use; best = r; }
        if (best < 0) throw new InvalidOperationException("out of registers");
        Spill(_regs[best]!);
        _regs[best] = null;
        return best;
    }

    void Allocate(Block b)
    {
        _regs = b.Registers is { } at ? (Node?[])at.Clone() : new Node?[16];
        foreach (Node n in b.Nodes)
        {
            int pos = n.Id;
            if (n.Op == Op.Param)
            {
                if (n.Imm >= 0) n.Slot = kArgs - n.Imm; else { n.Out = rdi; _regs[rdi] = n; }
                continue;
            }
            uint locked = 0;
            if (IsCall(n.Op)) Outgoing = Math.Max(Outgoing, n.Op switch { Op.Call => n.In.Length - 1, Op.CallDynamic => Math.Max(6, n.In.Length - 1), _ => 0 });
            if (!AnyInput(n.Op))
            {
                n.InRegs = new int[n.In.Length];
                foreach (Node i in n.In) if (Array.IndexOf(_regs, i) is >= 0 and var r) locked |= 1u << r;
                for (int k = 0; k < n.In.Length; k++)
                {
                    Node i = n.In[k];
                    if (i.IsConst) { n.InRegs[k] = -1; continue; }
                    int r = Array.IndexOf(_regs, i);
                    if (r < 0) { r = Free(locked, pos); _regs[r] = i; (n.Reloads ??= []).Add((r, i)); locked |= 1u << r; }
                    n.InRegs[k] = r;
                }
            }
            else n.StateLocs = [.. n.In.Select(LocOf)];
            if (n.State is not null) n.StateLocs = [.. StateValues(n.State).Select(v => v is null ? Loc.C(Odd.Undefined) : LocOf(v))];
            if (IsCall(n.Op))
            {
                for (int r = 0; r < 16; r++) if (_regs[r] is { } v) { if (v.LastUse > pos) Spill(v); _regs[r] = null; }
                if (n.After is not null)
                    n.AfterLocs = [.. StateValues(n.After).Select(v => { if (v is null) return Loc.C(Odd.Undefined); if (v.IsConst) return Loc.C(v.Value); Spill(v); return Loc.S(v.Slot); })];
                n.Out = rax;
                if (n.LastUse > pos) _regs[rax] = n;
                continue;
            }
            if (n.Edges is not null)
            {
                foreach (Edge e in n.Edges.Distinct()) Arrive(e);
                continue;
            }
            void Release() { for (int r = 0; r < 16; r++) if (_regs[r] is { } v && v.LastUse <= pos) _regs[r] = null; }
            bool late = LateOutput(n.Op);
            if (!late) Release();
            if (HasOutput(n.Op))
            {
                if (late) foreach (Loc l in n.StateLocs ?? []) if (l.Reg >= 0) locked |= 1u << l.Reg;
                if (late && s_allocatable.All(r => (locked >> r & 1) != 0))
                {
                    // Every register is read by this node: one of those read only from a location is read from its slot instead.
                    int r = s_allocatable.First(r => !n.InRegs.Contains(r));
                    Node v = _regs[r]!;
                    Spill(v);
                    for (int i = 0; i < n.StateLocs!.Length; i++) if (n.StateLocs[i] == Loc.R(r)) n.StateLocs[i] = Loc.S(v.Slot);
                    _regs[r] = null;
                    locked &= ~(1u << r);
                }
                // (a value evicted for the output is still read by this node if it is one of its inputs: those are locked)
                n.Out = Free(late ? locked : 0, pos);
                _regs[n.Out] = n;
            }
            if (late) Release();
        }
    }

    void Arrive(Edge e)
    {
        Block to = e.To;
        int index = to.Preds.IndexOf(e);
        if (to.Registers is null)
        {
            var at = to.Registers = new Node?[16];
            for (int r = 0; r < 16; r++)
            {
                if (_regs[r] is not { } v || v.LastUse < to.Start || v.Id >= to.Start) continue;
                if (to.IsLoop && !v.UsePositions.Exists(u => u >= to.Start && u < to.LoopEnd)) { Spill(v); continue; }
                at[r] = v;
            }
            foreach (Node p in to.Phis)
            {
                int r = Array.IndexOf(_regs, p.In[index]);
                if (r < 0 || at[r] is not null) { r = -1; foreach (int c in s_allocatable) if (at[c] is null) { r = c; break; } }
                if (r < 0) { Spill(p); continue; }
                p.Out = r;
                at[r] = p;
            }
        }
        for (int r = 0; r < 16; r++)
        {
            if (to.Registers[r] is not { } v) continue;
            Node source = v.Op == Op.Phi && to.Phis.Contains(v) ? v.In[index] : v;
            if (source == v && Array.IndexOf(_regs, v) < 0 && v.Slot == -1)
            {
                if (to.IsLoop && index > 0) throw new InvalidOperationException("a loop value is lost");
                to.Registers[r] = null;                     // not live there: another branch's value
                continue;
            }
            Loc from = LocOf(source);
            if (from != Loc.R(r)) e.Moves.Add((Loc.R(r), from));
        }
        foreach (Node p in to.Phis) if (p.Out < 0) { Loc from = LocOf(p.In[index]); if (from != Loc.S(p.Slot)) e.Moves.Add((Loc.S(p.Slot), from)); }
    }
}
