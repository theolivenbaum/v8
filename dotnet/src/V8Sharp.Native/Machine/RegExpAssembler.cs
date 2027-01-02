// Port of src/regexp/x64/regexp-macro-assembler-x64.cc for irregexp code that
// runs on the characters of this heap's strings.
//
// As in V8, rdi is the position relative to the end of the subject (here in
// characters, not bytes), rsi the end of the subject, rdx the current
// character and rcx the backtrack stack pointer. r8 is the capture array, r9
// the backtrack stack's limit, r11 "string start minus one"; rax and r10 are
// scratch. Registers are 8-byte slots below rbp.
//
// Against V8: one match at a time (the caller does not use it for /g and /y);
// the backtrack stack has a fixed size, and a match that overflows it or
// backtracks very often is left to the C# engine, which can be interrupted;
// backtracking goes through a table of addresses instead of pushing code
// offsets; there are no SIMD scans and range arrays are compared one range at a
// time; on Windows there are no back references.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Builtins;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;
using V8Sharp.Objects;
using V8Sharp.RegExp;
using Reg = V8Sharp.Codegen.X64.Register;
using Target = V8Sharp.RegExp.Label;
using Label = V8Sharp.Codegen.X64.Label;

namespace V8Sharp.Machine;

sealed unsafe class RegExpAssembler : RegExpMacroAssembler
{
    public sealed class Code { public nint Address; }

    const Reg rax = Reg.rax, pos = Reg.rdi, end = Reg.rsi, cc = Reg.rdx, stack = Reg.rcx, output = Reg.r8, limit = Reg.r9, tmp = Reg.r10, start1 = Reg.r11, rbp = Reg.rbp, rsp = Reg.rsp;
    public const int kStackSize = 1 << 20;
    const int kMaxBacktracks = 1 << 22;

    readonly Assembler _a = Assembler.Create();
    readonly Dictionary<Target, Label> _labels = new(ReferenceEqualityComparer.Instance);
    readonly List<Target> _backtracks = [];
    readonly Label _entry, _start, _success, _fail, _backtrack, _overflow, _return;
    readonly int _saved;
    int _registers, _position;

    readonly bool _forExec;

    public RegExpAssembler(Mode mode, int registersToSave, bool forExec = false) : base(mode)
    {
        _forExec = forExec;
        _saved = _registers = registersToSave;
        _entry = _a.NewLabel(); _start = _a.NewLabel(); _success = _a.NewLabel(); _fail = _a.NewLabel();
        _backtrack = _a.NewLabel(); _overflow = _a.NewLabel(); _return = _a.NewLabel();
        _a.Jmp(_entry);
        _a.Bind(_start);
    }

    public override IrregexpImplementation Implementation() => IrregexpImplementation.kILImplementation;
    public override bool ProloguePushesFailLabel => true;

    Label For(Target t) { if (!_labels.TryGetValue(t, out Label l)) _labels[t] = l = _a.NewLabel(); return l; }
    Label To(Target? t)
    {
        if (t is null) return _backtrack;
        if (!t.IsBound) t.LinkTo(_position++);
        return For(t);
    }
    void Branch(Condition c, Target? to) => _a.J(c, To(to));
    Operand Slot(int register) { _registers = Math.Max(_registers, register + 1); return new(rbp, -8 * (register + 2)); }
    static Operand Backtracks => new(rbp, -8);
    Operand Char(int offset) => new(end, offset * 2, pos, ScaleFactor.times_2);

    void Load(int offset, int characters)
    {
        // (Strings have two bytes a character whatever is in them. Code for Latin1 subjects wants one byte each.)
        switch (characters)
        {
            case 1: _a.Movzxwl(cc, Char(offset)); break;
            case 2:
                _a.Movl(cc, Char(offset));
                if (CharSize == 2) break;
                _a.Movl(rax, cc); _a.Shrl(rax, 8); _a.Orl(cc, rax); _a.Andl(cc, 0xFFFF);
                break;
            case 4 when CharSize == 1:
                _a.Movsd(XMMRegister.xmm0, Char(offset)); _a.Packuswb(XMMRegister.xmm0, XMMRegister.xmm0); _a.Movq(rax, XMMRegister.xmm0); _a.Movl(cc, rax);
                break;
            default: throw new InvalidOperationException("characters");
        }
    }

    void Pushed(bool check = true)
    {
        SetBacktrackStackUsed();
        _a.Addq(stack, 8);
        if (check) { _a.Cmpq(stack, limit); _a.J(Condition.above, _overflow); }
    }
    void Pop(Reg to) { SetBacktrackStackUsed(); _a.Subq(stack, 8); _a.Movq(to, new Operand(stack)); }

    public override void AdvanceCurrentPosition(int by) { if (by != 0) _a.Addq(pos, by); }
    public override void AdvanceRegister(int reg, int by) { if (by != 0) _a.Addq(Slot(reg), by); }
    public override void Backtrack() => _a.Jmp(_backtrack);
    public override void Bind(Target label) { _a.Bind(For(label)); label.BindTo(_position++); }
    public override void CheckCharacter(uint c, Target? onEqual) { _a.Cmpl(cc, (int)c); Branch(Condition.equal, onEqual); }
    public override void CheckNotCharacter(uint c, Target? onNotEqual) { _a.Cmpl(cc, (int)c); Branch(Condition.not_equal, onNotEqual); }
    public override void CheckCharacterGT(char c, Target? onGreater) { _a.Cmpl(cc, c); Branch(Condition.above, onGreater); }
    public override void CheckCharacterLT(char c, Target? onLess) { _a.Cmpl(cc, c); Branch(Condition.below, onLess); }
    void AfterAnd(uint c, uint mask) { _a.Movl(rax, cc); _a.Andl(rax, (int)mask); _a.Cmpl(rax, (int)c); }
    public override void CheckCharacterAfterAnd(uint c, uint mask, Target? onEqual) { AfterAnd(c, mask); Branch(Condition.equal, onEqual); }
    public override void CheckNotCharacterAfterAnd(uint c, uint mask, Target? onNotEqual) { AfterAnd(c, mask); Branch(Condition.not_equal, onNotEqual); }
    public override void CheckNotCharacterAfterMinusAnd(char c, char minus, char mask, Target? onNotEqual)
    {
        _a.Leal(rax, new Operand(cc, -minus)); _a.Andl(rax, mask); _a.Cmpl(rax, c); Branch(Condition.not_equal, onNotEqual);
    }
    void Range(int from, int to) { if (from == 0) _a.Cmpl(cc, to); else { _a.Leal(rax, new Operand(cc, -from)); _a.Cmpl(rax, to - from); } }
    public override void CheckCharacterInRange(char from, char to, Target? onInRange) { Range(from, to); Branch(Condition.below_equal, onInRange); }
    public override void CheckCharacterNotInRange(char from, char to, Target? onNotInRange) { Range(from, to); Branch(Condition.above, onNotInRange); }

    /// <summary>A branch on membership in sorted ranges: a binary search, compiled.</summary>
    void Ranges(List<CharacterRange> ranges, Label inside, Label outside)
    {
        void Search(int lo, int hi)
        {
            if (hi - lo == 1)
            {
                int to = Math.Min(ranges[lo].To, 0xFFFF);
                Range(ranges[lo].From, to);
                _a.J(Condition.below_equal, inside); _a.Jmp(outside);
                return;
            }
            int mid = (lo + hi) / 2;
            Label low = _a.NewLabel();
            _a.Cmpl(cc, ranges[mid].From); _a.J(Condition.below, low);
            Search(mid, hi);
            _a.Bind(low);
            Search(lo, mid);
        }
        Search(0, ranges.Count);
    }
    public override bool CheckCharacterInRangeArray(List<CharacterRange> ranges, Target? onInRange) { Label next = _a.NewLabel(); Ranges(ranges, To(onInRange), next); _a.Bind(next); return true; }
    public override bool CheckCharacterNotInRangeArray(List<CharacterRange> ranges, Target? onNotInRange) { Label next = _a.NewLabel(); Ranges(ranges, next, To(onNotInRange)); _a.Bind(next); return true; }

    public override void CheckBitInTable(byte[] table, Target? onBitSet)
    {
        byte* copy = (byte*)NativeMemory.Alloc((nuint)table.Length);
        table.CopyTo(new Span<byte>(copy, table.Length));
        _a.Movq(tmp, (long)copy); _a.Movl(rax, cc); _a.Andl(rax, kTableMask);
        _a.Movzxbl(rax, new Operand(tmp, 0, rax)); _a.Testl(rax, rax); Branch(Condition.not_equal, onBitSet);
    }

    public override void SkipUntilBitInTable(int cpOffset, byte[] table, byte[]? nibbleTable, int advanceBy, int boundsCheckOffset, Target? onMatch, Target? onNoMatch)
    {
        var again = new Target();
        Bind(again);
        CheckPosition(boundsCheckOffset, onNoMatch);
        Load(cpOffset, 1);
        CheckBitInTable(table, onMatch);
        AdvanceCurrentPosition(advanceBy);
        GoTo(again);
    }

    public override void CheckAtStart(int cpOffset, Target? onAtStart) { _a.Leaq(rax, new Operand(pos, cpOffset - 1)); _a.Cmpq(rax, start1); Branch(Condition.equal, onAtStart); }
    public override void CheckNotAtStart(int cpOffset, Target? onNotAtStart) { _a.Leaq(rax, new Operand(pos, cpOffset - 1)); _a.Cmpq(rax, start1); Branch(Condition.not_equal, onNotAtStart); }
    public override void CheckPosition(int cpOffset, Target? onOutside)
    {
        if (cpOffset >= 0) { _a.Cmpq(pos, -cpOffset); Branch(Condition.greater_equal, onOutside); }
        else { _a.Leaq(rax, new Operand(pos, cpOffset)); _a.Cmpq(rax, start1); Branch(Condition.less_equal, onOutside); }
    }
    public override void CheckFixedLengthLoop(Target? onEqual)
    {
        SetBacktrackStackUsed();
        Label next = _a.NewLabel();
        _a.Cmpq(pos, new Operand(stack, -8)); _a.J(Condition.not_equal, next);
        _a.Subq(stack, 8); GoTo(onEqual);
        _a.Bind(next);
    }

    public override void CheckNotBackReference(int startReg, bool readBackward, Target? onNoMatch) => BackReference(startReg, readBackward, 0, onNoMatch);
    public override void CheckNotBackReferenceIgnoreCase(int startReg, bool readBackward, bool unicode, Target? onNoMatch) => BackReference(startReg, readBackward, unicode ? 2 : 1, onNoMatch);

    void BackReference(int startReg, bool backward, int ignoreCase, Target? onNoMatch)
    {
        if (Masm.Windows) throw new NotSupportedException("back references");
        Reg[] live = [pos, end, stack, output, limit, start1];
        foreach (Reg r in live) _a.Pushq(r);
        _a.Movq(Reg.rcx, pos); _a.Movq((Reg)Masm.Arguments[0], end); _a.Movq(Reg.r8, start1);
        _a.Movq(Reg.rsi, Slot(startReg)); _a.Movq(Reg.rdx, Slot(startReg + 1));
        _a.Movl(Reg.r9, (backward ? 1 : 0) | ignoreCase << 1 | 2 << 3);
        _a.Movq(tmp, (nint)(delegate* unmanaged<byte*, long, long, long, long, int, long>)&Compare); _a.Call(tmp);
        for (int i = live.Length - 1; i >= 0; i--) _a.Popq(live[i]);
        _a.Cmpq(rax, int.MinValue); Branch(Condition.equal, onNoMatch);
        _a.Movq(pos, rax);
    }

    /// <summary>The position after the text equal to the capture, or int.MinValue.</summary>
    [UnmanagedCallersOnly]
    static long Compare(byte* end, long from, long to, long pos, long start1, int flags)
    {
        long n = to - from;
        if (from <= start1 || n <= 0) return pos;
        bool backward = (flags & 1) != 0;
        long at = backward ? pos - n : pos;
        if (backward ? at <= start1 : pos + n > 0) return int.MinValue;
        int size = flags >> 3, ignoreCase = flags >> 1 & 3;
        var x = new char[n];
        var y = new char[n];
        for (long i = 0; i < n; i++)
        {
            x[i] = size == 1 ? (char)end[from + i] : ((char*)end)[from + i];
            y[i] = size == 1 ? (char)end[at + i] : ((char*)end)[at + i];
        }
        bool equal = ignoreCase switch { 0 => x.AsSpan().SequenceEqual(y), 1 => CaseInsensitiveCompareNonUnicode(x, y), _ => CaseInsensitiveCompareUnicode(x, y) };
        return !equal ? int.MinValue : backward ? at : pos + n;
    }

    public override void CheckSpecialClassRanges(StandardCharacterSet type, Target? onNoMatch)
    {
        Label done = _a.NewLabel();
        switch (type)
        {
            case StandardCharacterSet.kWhitespace:
                _a.Cmpl(cc, ' '); _a.J(Condition.equal, done);
                Range('\t', '\r'); _a.J(Condition.below_equal, done);
                _a.Cmpl(cc, 0xA0); Branch(Condition.not_equal, onNoMatch);
                break;
            case StandardCharacterSet.kDigit: Range('0', '9'); Branch(Condition.above, onNoMatch); break;
            case StandardCharacterSet.kNotDigit: Range('0', '9'); Branch(Condition.below_equal, onNoMatch); break;
            case StandardCharacterSet.kNotLineTerminator:
                LineTerminatorKey();
                _a.Cmpl(rax, 1); Branch(Condition.below_equal, onNoMatch);
                if (CurrentMode == Mode.UC16) { _a.Subl(rax, 0x2028 - 0x0B); _a.Cmpl(rax, 1); Branch(Condition.below_equal, onNoMatch); }
                break;
            case StandardCharacterSet.kLineTerminator:
                LineTerminatorKey();
                _a.Cmpl(rax, 1);
                if (CurrentMode == Mode.LATIN1) { Branch(Condition.above, onNoMatch); break; }
                _a.J(Condition.below_equal, done);
                _a.Subl(rax, 0x2028 - 0x0B); _a.Cmpl(rax, 1); Branch(Condition.above, onNoMatch);
                break;
            case StandardCharacterSet.kWord:
                if (CurrentMode != Mode.LATIN1) { _a.Cmpl(cc, 'z'); Branch(Condition.above, onNoMatch); }
                WordLookup(); Branch(Condition.equal, onNoMatch);
                break;
            case StandardCharacterSet.kNotWord:
                if (CurrentMode != Mode.LATIN1) { _a.Cmpl(cc, 'z'); _a.J(Condition.above, done); }
                WordLookup(); Branch(Condition.not_equal, onNoMatch);
                break;
            case StandardCharacterSet.kEverything: break;
            default: throw new InvalidOperationException("UNREACHABLE");
        }
        _a.Bind(done);
    }
    void LineTerminatorKey() { _a.Movl(rax, cc); _a.Xorl(rax, 1); _a.Subl(rax, 0x0B); }
    static readonly byte* s_word = Word();
    static byte* Word() { byte* p = (byte*)NativeMemory.Alloc(256); WordCharacterMap.CopyTo(new Span<byte>(p, 256)); return p; }
    void WordLookup() { _a.Movq(tmp, (long)s_word); _a.Movzxbl(rax, new Operand(tmp, 0, cc)); _a.Testl(rax, rax); }

    public override void Fail() => _a.Jmp(_fail);
    public override void GoTo(Target? label) => _a.Jmp(To(label));
    public override void IfRegisterGE(int reg, int comparand, Target? ifGe) { _a.Cmpq(Slot(reg), comparand); Branch(Condition.greater_equal, ifGe); }
    public override void IfRegisterLT(int reg, int comparand, Target? ifLt) { _a.Cmpq(Slot(reg), comparand); Branch(Condition.less, ifLt); }
    public override void IfRegisterEqPos(int reg, Target? ifEq) { _a.Cmpq(pos, Slot(reg)); Branch(Condition.equal, ifEq); }

    public override void LoadCurrentCharacterImpl(int cpOffset, Target? onEndOfInput, bool checkBounds, int characters, int boundsCheckOffset)
    {
        if (checkBounds) CheckPosition(boundsCheckOffset, onEndOfInput);
        Load(cpOffset, characters);
    }

    public override void PopCurrentPosition() => Pop(pos);
    public override void PopRegister(int register) { Pop(rax); _a.Movq(Slot(register), rax); }
    public override void PushBacktrack(Target label)
    {
        To(label);
        int id = _backtracks.IndexOf(label);
        if (id < 0) { id = _backtracks.Count; _backtracks.Add(label); }
        _a.Movq(new Operand(stack), id); Pushed();
    }
    public override void PushCurrentPosition() { _a.Movq(new Operand(stack), pos); Pushed(); }
    public override void PushRegister(int register, StackCheckFlag check) { _a.Movq(rax, Slot(register)); _a.Movq(new Operand(stack), rax); Pushed(check == StackCheckFlag.kCheckStackLimit); }
    public override void ReadCurrentPositionFromRegister(int reg) => _a.Movq(pos, Slot(reg));
    public override void ReadStackPointerFromRegister(int reg) { SetBacktrackStackUsed(); _a.Movq(stack, Slot(reg)); }
    public override void WriteStackPointerToRegister(int reg) { SetBacktrackStackUsed(); _a.Movq(Slot(reg), stack); }
    public override void SetCurrentPositionFromEnd(int by)
    {
        Label after = _a.NewLabel();
        _a.Cmpq(pos, -by); _a.J(Condition.greater_equal, after);
        _a.Movq(pos, (long)-by); Load(-1, 1);
        _a.Bind(after);
    }
    public override void SetRegister(int register, int to) => _a.Movq(Slot(register), to);
    public override bool Succeed() { _a.Jmp(_success); return false; }
    public override void WriteCurrentPositionToRegister(int reg, int cpOffset)
    {
        if (cpOffset == 0) { _a.Movq(Slot(reg), pos); return; }
        _a.Leaq(rax, new Operand(pos, cpOffset)); _a.Movq(Slot(reg), rax);
    }
    public override void ClearRegisters(int from, int to) { for (int r = from; r <= to; r++) _a.Movq(Slot(r), start1); }
    public override void RecordComment(string comment) { }

    public override object GetCode(string source, RegExpFlags flags)
    {
        // (rdi: characters, rsi: length, rdx: start index, rcx: captures; r13: the isolate's block; on every platform.)
        bool stackUsed = BacktrackStackUsed;
        _a.Bind(_entry);
        _a.EntryPoint();
        _a.Pushq(rbp); _a.Movq(rbp, rsp);
        // The registers, in reach of the guard page a page at a time.
        int frame = (8 * (_registers + 1) + 15) & ~15;
        for (int left = frame; left > 0; left -= 4096) { _a.Subq(rsp, Math.Min(left, 4096)); if (left > 4096) _a.Movq(new Operand(rsp), 0); }
        _a.Movq(output, Reg.rcx); _a.Movq(stack, new Operand(Reg.r13, MachineIsolate.kRegExpStack)); _a.Leaq(limit, new Operand(stack, kStackSize - 4096));
        if (!_forExec) _a.Movq(Backtracks, -kMaxBacktracks);
        _a.Movq(rax, Reg.rdi); _a.Movq(tmp, Reg.rsi);                                // characters, length
        _a.Movq(start1, tmp); _a.Negq(start1);                                      // -length
        _a.Leaq(end, new Operand(rax, 0, tmp, ScaleFactor.times_2));
        _a.Leaq(pos, new Operand(start1, 0, Reg.rdx)); _a.Subq(start1, 1);
        Label first = _a.NewLabel(), ready = _a.NewLabel();
        _a.Testl(Reg.rdx, Reg.rdx); _a.J(Condition.equal, first);
        Load(-1, 1); _a.Jmp(ready);
        _a.Bind(first); _a.Movl(cc, '\n');
        _a.Bind(ready);
        for (int i = 0; i < _saved; i++) _a.Movq(Slot(i), start1);
        if (stackUsed && FailLabel is { } f) PushBacktrack(f);
        _a.Jmp(_start);

        _a.Bind(_success);
        for (int i = 0; i < _saved; i++) { _a.Movq(rax, Slot(i)); _a.Subq(rax, start1); _a.Subl(rax, 1); _a.Movl(new Operand(output, 4 * i), rax); }
        _a.Movl(rax, 1);
        _a.Bind(_return);
        _a.Movq(rsp, rbp); _a.Popq(rbp); _a.Ret();
        _a.Bind(_fail); _a.Xorl(rax, rax); _a.Jmp(_return);
        _a.Bind(_overflow); _a.Movl(rax, -1); _a.Jmp(_return);
        nint* table = (nint*)NativeMemory.Alloc((nuint)(8 * Math.Max(1, _backtracks.Count)));
        _a.Bind(_backtrack);
        if (stackUsed) { if (!_forExec) { _a.Addq(Backtracks, 1); _a.J(Condition.equal, _overflow); } Pop(rax); _a.Movq(tmp, (long)table); _a.Movq(rax, new Operand(tmp, 0, rax, ScaleFactor.times_8)); _a.JmpInside(rax); }
        else _a.Jmp(_fail);

        nint address = ExecutableMemory.Add(_a.Code);
        if (address != 0 && Isolate.Current is { } isolate) { Machine.BlockOf(isolate); Machine.Keep((MachineState)isolate.MachineState!, address, _a.Code.Length, []); }
        for (int i = 0; i < _backtracks.Count; i++) table[i] = address + _a.PositionOf(For(_backtracks[i]));
        if (_forExec) return RegExpILCode.ForMachine(address + _a.PositionOf(_entry), _saved);
        return new Code { Address = address + _a.PositionOf(_entry) };
    }

    // ---- RegExpImpl::IrregexpExec --------------------------------------------------------------------------------

    [ThreadStatic] static MachineIsolate* t_block;
    static readonly delegate* unmanaged<char*, nint, nint, int*, MachineIsolate*, nint, int> s_enter = Enter();

    /// <summary>Loads the registers that the code takes its arguments in.</summary>
    static delegate* unmanaged<char*, nint, nint, int*, MachineIsolate*, nint, int> Enter()
    {
        Assembler a = Assembler.Create();
        bool windows = Masm.Windows;
        if (a is V8Sharp.Codegen.Arm64.Assembler arm)
        {
            arm.EnterFromCSharp();
            a.Movq(Reg.rdi, rax); a.Movq(Reg.r13, Reg.r8); a.Call(Reg.r9);
            arm.LeaveToCSharp();
            return (delegate* unmanaged<char*, nint, nint, int*, MachineIsolate*, nint, int>)ExecutableMemory.Add(a.Code);
        }
        a.Pushq(Reg.r13);
        if (windows)
        {
            a.Pushq(Reg.rdi); a.Pushq(Reg.rsi);
            a.Movq(Reg.rdi, Reg.rcx); a.Movq(Reg.rsi, Reg.rdx); a.Movq(Reg.rdx, Reg.r8); a.Movq(Reg.rcx, Reg.r9);
            a.Movq(Reg.r13, new Operand(rsp, 64)); a.Movq(rax, new Operand(rsp, 72));
            a.Call(rax);
            a.Popq(Reg.rsi); a.Popq(Reg.rdi);
        }
        else { a.Movq(Reg.r13, Reg.r8); a.Call(Reg.r9); }
        a.Popq(Reg.r13);
        a.Ret();
        return (delegate* unmanaged<char*, nint, nint, int*, MachineIsolate*, nint, int>)ExecutableMemory.Add(a.Code);
    }

    static int Execute(nint address, ReadOnlySpan<char> subject, int index, Span<int> output)
    {
        if (t_block == null)
        {
            t_block = (MachineIsolate*)NativeMemory.AllocZeroed((nuint)sizeof(MachineIsolate));
            t_block->RegExpStack = (byte*)NativeMemory.Alloc(kStackSize);
        }
        fixed (char* p = subject) fixed (int* o = output)
        {
            Machine.CleanVectors();
            return Call(p, subject.Length, index, o, t_block, address);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Call(char* subject, nint length, nint index, int* output, MachineIsolate* block, nint address) => s_enter(subject, length, index, output, block, address);

    public static void Install()
    {
        RegExpEngine.s_machineExecute = Execute;
        RegExpEngine.s_machineAssembler = static (mode, registers) => new RegExpAssembler(mode, registers, forExec: true);
    }

    // ---- RegExp.prototype.test -----------------------------------------------------------------------------------

    const int kUsesBeforeCompile = 50;

    /// <summary>A fast RegExp.prototype.test ran in C#: afterwards the stub can do it.</summary>
    public static void Tested(Isolate isolate, MachineIsolate* m, JSRegExp regexp)
    {
        RegExpData data = regexp.Data;
        NativeContext context = isolate.NativeContext;
        if (data.MachineUses < 0) return;
        if (data.Machine == 0)
        {
            if (++data.MachineUses < kUsesBeforeCompile) return;
            data.MachineUses = -1;                                                 // (unless it works)
            CompiledRegExp re = data.Compiled;
            if ((data.Flags & (RegExpFlags.Global | RegExpFlags.Sticky)) != 0 || re.Kind is not (RegExpKind.Irregexp or RegExpKind.Atom) || data.CaptureCount > 30 || !re.TierPolicy.TierUp) return;
            try
            {
                var parsed = new RegExpCompileData();
                uint limit = 0;
                if (!RegExpParser.ParseRegExp(re.Source, re.Flags, parsed)) return;
                if (!RegExpEngine.CompileIrregexp(parsed, re.Flags, "", re.Source.Length, ref limit, false, false, true, static (mode, registers) => new RegExpAssembler(mode, registers))) return;
                data.MachineRegisters = JSRegExp.RegistersForCaptureCount(data.CaptureCount);
                data.Machine = ((Code)parsed.OtherCode!).Address;
            }
            catch (NotSupportedException) { return; }
            data.MachineUses = 0;
        }
        if (m->RegExpMap == regexp.Map.Ptr && m->RegExpMatchInfo == RegExpMatchInfo.Get(isolate).Ptr) return;
        var prototype = new JSObject { Ptr = regexp.Map.Prototype.Ptr };
        uint exec = context.Slots[(int)Context.Field.REGEXP_EXEC_FUNCTION_INDEX]._v, fields = Ref.At<uint>(prototype.Ptr, Layout.JSObject__fields);
        // (In the object itself or in its array of fields.)
        int inObject = prototype.Map.HasInObjectSlots ? prototype.Map.GetInObjectProperties() : 0;
        for (int i = -inObject, n = fields == 0 ? 0 : Ref.At<int>(fields, 4); i < n; i++)
        {
            uint at = i < 0 ? prototype.Ptr + Layout.JSObject__Size + 4 * (uint)(i + inObject) : fields + 8 + 4 * (uint)i;
            if (Ref.At<uint>(at, 0) != exec) continue;
            m->RegExpPrototype = prototype.Ptr;
            m->RegExpPrototypeMap = prototype.Map.Ptr;
            m->RegExpExecAt = at;
            m->RegExpExec = exec;
            m->RegExpMatchInfo = RegExpMatchInfo.Get(isolate).Ptr;
            m->RegExpMap = regexp.Map.Ptr;
            return;
        }
    }

    /// <summary>
    /// RegExpPrototypeTest of (isolate, test, receiver, string): for an unmodified regexp with machine code and a flat
    /// string it is done here (RegExpPrototypeTestFast and RegExpExecInternal), for others it goes on to the helper.
    /// </summary>
    public static nint GenerateTest(nint helper)
    {
        Assembler a = Assembler.Create();
        a.EntryPoint();
        bool windows = Masm.Windows;
        Reg m = Reg.r13, cage = Reg.r14, x = Reg.r10, y = Reg.r11, target = windows ? Reg.rdx : Reg.rsi, o = windows ? Reg.r8 : Reg.rdx, s = windows ? Reg.r9 : Reg.rcx;
        Operand Heap(Reg p, int at) => new(cage, at, p, ScaleFactor.times_1);
        Operand Block(int at) => new(m, at);
        Label slow = a.NewLabel(), again = a.NewLabel(), matched = a.NewLabel(), done = a.NewLabel(), copy = a.NewLabel();
        // An unmodified regexp: its map, its prototype's, and the exec there.
        a.Testl(o, 1); a.J(Condition.not_equal, slow);
        a.Testl(o, o); a.J(Condition.equal, slow);
        a.Movzxwl(x, Heap(o, 0)); a.Cmpl(x, Layout.JSRegExp__Type); a.J(Condition.not_equal, slow);
        a.Movl(x, Heap(o, Layout.JSRegExp_Map)); a.Cmpl(x, Block(MachineIsolate.kRegExpMap)); a.J(Condition.not_equal, slow);
        a.Movl(x, Block(MachineIsolate.kRegExpPrototype)); a.Movl(x, Heap(x, Layout.JSReceiver_Map));
        a.Cmpl(x, Block(MachineIsolate.kRegExpPrototypeMap)); a.J(Condition.not_equal, slow);
        a.Movl(x, Block(MachineIsolate.kRegExpExecAt)); a.Movl(x, Heap(x, 0));
        a.Cmpl(x, Block(MachineIsolate.kRegExpExec)); a.J(Condition.not_equal, slow);
        // A lastIndex that is not a Smi, or negative, can call into script.
        a.Movl(x, Heap(o, Layout.JSRegExp__fields)); a.Movl(x, Heap(x, 8));
        a.Andl(x, unchecked((int)0x80000001)); a.Cmpl(x, 1); a.J(Condition.not_equal, slow);
        a.Movl(x, Heap(o, Layout.JSRegExp_Data));
        a.Movq(x, Heap(x, Layout.RegExpData_Machine)); a.Testq(x, x); a.J(Condition.equal, slow);
        // A flat string, or a part of one: rax is the address of its characters.
        Label sliced = a.NewLabel(), flat = a.NewLabel();
        a.Testl(s, 1); a.J(Condition.not_equal, slow);
        a.Testl(s, s); a.J(Condition.equal, slow);
        a.Movzxwl(y, Heap(s, 0)); a.Cmpl(y, Layout.SeqString__Type); a.J(Condition.not_equal, sliced);
        a.Movl(y, Heap(s, Layout.SeqString__chars)); a.Testl(y, y); a.J(Condition.equal, slow);
        a.Leaq(rax, Heap(y, 8)); a.Movl(y, Heap(s, Layout.SeqString__length));
        a.Bind(flat);
        // (The stack is aligned to 16 bytes with the return address and these seven.)
        a.Subq(Reg.rsp, 56);
        a.Movq(new Operand(Reg.rsp, 0), target); a.Movq(new Operand(Reg.rsp, 8), o); a.Movq(new Operand(Reg.rsp, 16), s);
        if (windows) { a.Movq(new Operand(Reg.rsp, 24), Reg.rdi); a.Movq(new Operand(Reg.rsp, 32), Reg.rsi); }
        a.Movl(Reg.rsi, y);
        a.Movq(Reg.rdi, rax);
        a.Xorl(Reg.rdx, Reg.rdx);
        a.Movq(Reg.rcx, Block(MachineIsolate.kRegExpCaptures));
        a.Call(x);
        if (windows) { a.Movq(Reg.rdi, new Operand(Reg.rsp, 24)); a.Movq(Reg.rsi, new Operand(Reg.rsp, 32)); }
        a.Cmpl(rax, 1); a.J(Condition.equal, matched); a.J(Condition.above, again);
        a.Movl(rax, (int)JSValue.False._v);
        a.Bind(done);
        a.Addq(Reg.rsp, 56);
        a.Ret();
        // SetLastMatchInfo.
        a.Bind(matched);
        a.Movl(Reg.r8, new Operand(Reg.rsp, 8)); a.Movl(Reg.r8, Heap(Reg.r8, Layout.JSRegExp_Data)); a.Movl(Reg.r8, Heap(Reg.r8, Layout.RegExpData_MachineRegisters));
        a.Movl(x, Block(MachineIsolate.kRegExpMatchInfo)); a.Movl(y, Heap(x, Layout.RegExpMatchInfo__captures));
        a.Cmpl(Reg.r8, Heap(y, 4)); a.J(Condition.above, again);
        a.Movl(Heap(x, Layout.RegExpMatchInfo_NumberOfCaptureRegisters), Reg.r8);
        a.Movl(Reg.rdx, new Operand(Reg.rsp, 16));
        a.Movl(Heap(x, Layout.RegExpMatchInfo_LastSubject), Reg.rdx); a.Movl(Heap(x, Layout.RegExpMatchInfo_LastInput), Reg.rdx);
        a.Movq(Reg.rcx, Block(MachineIsolate.kRegExpCaptures));
        a.Leaq(y, Heap(y, 8));
        a.Bind(copy);
        a.Movl(rax, new Operand(Reg.rcx, -4, Reg.r8, ScaleFactor.times_4)); a.Movl(new Operand(y, -4, Reg.r8, ScaleFactor.times_4), rax);
        a.Subl(Reg.r8, 1); a.J(Condition.not_equal, copy);
        a.Movl(rax, (int)JSValue.True._v);
        a.Jmp(done);
        a.Bind(again);
        a.Movq(target, new Operand(Reg.rsp, 0)); a.Movq(o, new Operand(Reg.rsp, 8)); a.Movq(s, new Operand(Reg.rsp, 16));
        a.Addq(Reg.rsp, 56);
        a.Bind(slow);
        a.Movq((Reg)Masm.Arguments[0], m);
        a.Movq(x, (long)helper);
        a.Jmp(x);
        a.Bind(sliced);
        a.Cmpl(y, Layout.SlicedString__Type); a.J(Condition.not_equal, slow);
        a.Movl(y, Heap(s, Layout.SlicedString__parent));
        a.Movzxwl(rax, Heap(y, 0)); a.Cmpl(rax, Layout.SeqString__Type); a.J(Condition.not_equal, slow);
        a.Movl(y, Heap(y, Layout.SeqString__chars)); a.Testl(y, y); a.J(Condition.equal, slow);
        a.Movl(rax, Heap(s, Layout.SlicedString__offset));
        a.Addq(rax, rax); a.Addq(rax, y);
        a.Leaq(rax, new Operand(cage, 8, rax, ScaleFactor.times_1));
        a.Movl(y, Heap(s, Layout.SlicedString__length));
        a.Jmp(flat);
        return ExecutableMemory.Add(a.Code);
    }
}
