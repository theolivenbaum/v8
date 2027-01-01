// Port of src/regexp/x64/regexp-macro-assembler-x64.cc for irregexp code that
// runs on the characters of this heap's strings.
//
// As in V8, rdi is the position relative to the end of the subject (here in
// characters, not bytes), rsi the end of the subject, rdx the current
// character and rcx the backtrack stack pointer. r8 is the capture array, r9
// the backtrack stack's limit, r11 "string start minus one"; rax and r10 are
// scratch. Registers are 8-byte slots below rbp.
//
// Against V8: one match at a time (the caller loops for /g); the backtrack
// stack has a fixed 64 MB reservation instead of growing to it; backtracking
// goes through a table of addresses instead of pushing code offsets; there are
// no SIMD scans and range arrays are compared one range at a time; and a match
// cannot be interrupted.
using System.Runtime.InteropServices;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;
using V8Sharp.RegExp;
using Reg = V8Sharp.Codegen.X64.Register;
using Target = V8Sharp.RegExp.Label;
using Label = V8Sharp.Codegen.X64.Label;

namespace V8Sharp.NativeHeap;

sealed unsafe class RegExpAssembler : RegExpMacroAssembler
{
    public sealed class Code { public nint Address; }

    const Reg rax = Reg.rax, pos = Reg.rdi, end = Reg.rsi, cc = Reg.rdx, stack = Reg.rcx, output = Reg.r8, limit = Reg.r9, tmp = Reg.r10, start1 = Reg.r11, rbp = Reg.rbp, rsp = Reg.rsp;
    const int kStackSize = 64 << 20;
    static readonly byte* s_stack = (byte*)NativeMemory.Alloc(kStackSize);

    public static byte* BacktrackStack => s_stack;

    readonly Assembler _a = new();
    readonly Dictionary<Target, Label> _labels = new(ReferenceEqualityComparer.Instance);
    readonly List<Target> _backtracks = [];
    readonly Label _entry, _start, _success, _fail, _backtrack, _overflow, _return;
    readonly int _saved;
    int _registers, _position;

    public RegExpAssembler(Mode mode, int registersToSave) : base(mode)
    {
        _saved = _registers = registersToSave;
        _entry = _a.NewLabel(); _start = _a.NewLabel(); _success = _a.NewLabel(); _fail = _a.NewLabel();
        _backtrack = _a.NewLabel(); _overflow = _a.NewLabel(); _return = _a.NewLabel();
        _a.Jmp(_entry);
        _a.Bind(_start);
    }

    /// <summary>1 for a match (its captures are then in the array), 0 for none, -1 if the backtrack stack overflowed.</summary>
    public static int Execute(Code code, byte* chars, int length, int from, int* captures) =>
        ((delegate* unmanaged<byte*, long, long, int*, byte*, int>)code.Address)(chars, length, from, captures, s_stack);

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
    Operand Slot(int register) { _registers = Math.Max(_registers, register + 1); return new(rbp, -8 * (register + 1)); }
    Operand Char(int offset) => new(end, offset * CharSize, pos, CharSize == 1 ? ScaleFactor.times_1 : ScaleFactor.times_2);

    void Load(int offset, int characters)
    {
        switch (characters * CharSize)
        {
            case 1: _a.Movzxbl(cc, Char(offset)); break;
            case 2: _a.Movzxwl(cc, Char(offset)); break;
            case 4: _a.Movl(cc, Char(offset)); break;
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
        Reg[] live = [pos, end, stack, output, limit, start1];
        foreach (Reg r in live) _a.Pushq(r);
        _a.Movq(rax, pos);
        _a.Movq(Reg.rcx, rax); _a.Movq(Reg.rdi, end); _a.Movq(Reg.r8, start1);
        _a.Movq(Reg.rsi, Slot(startReg)); _a.Movq(Reg.rdx, Slot(startReg + 1));
        _a.Movl(Reg.r9, (backward ? 1 : 0) | ignoreCase << 1 | CharSize << 3);
        _a.Movq(rax, (nint)(delegate* unmanaged<byte*, long, long, long, long, int, long>)&Compare); _a.Call(rax);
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
        // (characters, length, start index, captures, backtrack stack)
        bool stackUsed = BacktrackStackUsed;
        _a.Bind(_entry);
        _a.Pushq(rbp); _a.Movq(rbp, rsp);
        // The registers, in reach of the guard page a page at a time.
        int frame = (8 * _registers + 15) & ~15;
        for (int left = frame; left > 0; left -= 4096) { _a.Subq(rsp, Math.Min(left, 4096)); if (left > 4096) _a.Movq(new Operand(rsp), 0); }
        _a.Movq(output, Reg.rcx); _a.Movq(stack, (long)s_stack); _a.Movq(limit, (long)s_stack + kStackSize - 4096);
        _a.Movq(rax, Reg.rdi); _a.Movq(tmp, Reg.rsi);                                // characters, length
        _a.Movq(start1, tmp); _a.Negq(start1);                                      // -length
        _a.Leaq(end, new Operand(rax, 0, tmp, CharSize == 1 ? ScaleFactor.times_1 : ScaleFactor.times_2));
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
        if (stackUsed) { Pop(rax); _a.Movq(tmp, (long)table); _a.Movq(rax, new Operand(tmp, 0, rax, ScaleFactor.times_8)); _a.Jmp(rax); }
        else _a.Jmp(_fail);

        nint address = ExecutableMemory.Add(_a.Code);
        for (int i = 0; i < _backtracks.Count; i++) table[i] = address + _a.PositionOf(For(_backtracks[i]));
        return new Code { Address = address + _a.PositionOf(_entry) };
    }
}
