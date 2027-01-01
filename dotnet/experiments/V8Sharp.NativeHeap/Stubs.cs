// The fast paths of helpers, as machine code: V8's megamorphic load and store
// handlers (AccessorAssembler::TryProbeStubCache), StringPrototypeSlice,
// RegExpPrototypeTestFast and StringCharCodeAt. They take the arguments of the
// C# helper (rdi, rsi, rdx; the result in rax) and go on to it when the fast
// path does not apply, so a call to C# costs its transition only then.
using System.Runtime.InteropServices;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;
using Reg = V8Sharp.Codegen.X64.Register;

namespace V8Sharp.NativeHeap;

/// <summary>src/ic/stub-cache.h: (map, name) to a field offset; negative in the properties array, 0 for an absent property. For stores also the map after it.</summary>
static unsafe class StubCache
{
    public struct Entry { public uint Map, Name; public int Offset; public uint NewMap; }
    public const int kSize = 4096;
    public static readonly Entry* Loads = (Entry*)NativeMemory.AllocZeroed(kSize, (nuint)sizeof(Entry)), Stores = (Entry*)NativeMemory.AllocZeroed(kSize, (nuint)sizeof(Entry));
    static uint Index(uint map, uint name) => (map >> 4 ^ name >> 2) & kSize - 1;
    public static bool TryGet(uint map, uint name, out int offset) { Entry* e = Loads + Index(map, name); offset = e->Offset; return e->Map == map && e->Name == name; }
    public static void Set(uint map, uint name, int offset) => Loads[Index(map, name)] = new() { Map = map, Name = name, Offset = offset };
    public static void SetStore(uint map, uint name, int offset, uint newMap) => Stores[Index(map, name)] = new() { Map = map, Name = name, Offset = offset, NewMap = newMap };
    public static void Clear() { NativeMemory.Clear(Loads, (nuint)(kSize * sizeof(Entry))); ClearStores(); }
    public static void ClearStores() => NativeMemory.Clear(Stores, (nuint)(kSize * sizeof(Entry)));
}

static unsafe class Stubs
{
    /// <summary>What the test stub reads of a regular expression: its code for both string widths, and whether it can use it.</summary>
    public struct RegExpEntry { public nint OneByte, TwoByte; public long Slow; }
    public const int kMaxRegExps = 1 << 14;
    public static readonly RegExpEntry* RegExps = (RegExpEntry*)NativeMemory.AllocZeroed(kMaxRegExps, (nuint)sizeof(RegExpEntry));
    public static readonly uint* SingleCharacters = (uint*)NativeMemory.AllocZeroed(4 * 256);

    public static nint Load, Store, Slice, Test;

    static Operand Field(Reg o, int offset) => new(Reg.r14, offset - 1, o);
    static Operand PageFlags(Reg page) => new(Reg.r14, 0, page);

    static void Miss(Assembler a, Label miss, Helpers h) { a.Bind(miss); a.Movl(Reg.rcx, (int)h); a.Movq(Reg.rax, Jit.HelperAddress); a.Jmp(Reg.rax); }

    /// <summary>The entry for the object in rdi and the name in rsi: r10 points to it, eax is the map.</summary>
    static void Probe(Assembler a, StubCache.Entry* table, Label miss)
    {
        a.Testl(Reg.rdi, 1); a.J(Condition.equal, miss);
        a.Movl(Reg.rax, Field(Reg.rdi, 0));
        a.Movl(Reg.rcx, Reg.rax); a.Shrl(Reg.rcx, 4); a.Movl(Reg.r8, Reg.rsi); a.Shrl(Reg.r8, 2); a.Xorl(Reg.rcx, Reg.r8); a.Andl(Reg.rcx, StubCache.kSize - 1); a.Shll(Reg.rcx, 4);
        a.Movq(Reg.r10, (long)table); a.Addq(Reg.r10, Reg.rcx);
        a.Cmpl(Reg.rax, new Operand(Reg.r10, 0)); a.J(Condition.not_equal, miss);
        a.Cmpl(Reg.rsi, new Operand(Reg.r10, 4)); a.J(Condition.not_equal, miss);
        a.Movl(Reg.rcx, new Operand(Reg.r10, 8)); a.Movsxlq(Reg.rcx, Reg.rcx);
    }

    public static void Init()
    {
        var a = new Assembler();
        Label miss = a.NewLabel(), other = a.NewLabel(), absent = a.NewLabel();
        Probe(a, StubCache.Loads, miss);
        a.Testl(Reg.rcx, Reg.rcx); a.J(Condition.less_equal, other);
        a.Addl(Reg.rcx, Reg.rdi); a.Movl(Reg.rax, Field(Reg.rcx, 0)); a.Ret();
        a.Bind(other); a.J(Condition.equal, absent);
        a.Movl(Reg.rax, Field(Reg.rdi, JSObj.kProperties)); a.Subl(Reg.rax, Reg.rcx); a.Movl(Reg.rax, Field(Reg.rax, 0)); a.Ret();
        a.Bind(absent); a.Movl(Reg.rax, (int)Odd.Undefined); a.Ret();
        Miss(a, miss, Helpers.GetNamed);
        Load = ExecutableMemory.Add(a.Code);

        a = new Assembler();
        miss = a.NewLabel();
        Label inObject = a.NewLabel(), store = a.NewLabel(), done = a.NewLabel();
        Probe(a, StubCache.Stores, miss);
        a.Movl(Reg.r8, Reg.rdi);                                                // the object stored into
        a.Testl(Reg.rcx, Reg.rcx); a.J(Condition.greater, inObject);
        a.Negl(Reg.rcx); a.Movl(Reg.r8, Field(Reg.rdi, JSObj.kProperties));
        a.Bind(inObject);
        a.Testl(Reg.rdx, 1); a.J(Condition.equal, store);
        a.Movl(Reg.r9, Reg.r8); a.Andl(Reg.r9, ~(Heap.kPageSize - 1)); a.Testl(PageFlags(Reg.r9), (int)Heap.kYoung); a.J(Condition.not_equal, store);
        a.Movl(Reg.r9, Reg.rdx); a.Andl(Reg.r9, ~(Heap.kPageSize - 1)); a.Testl(PageFlags(Reg.r9), (int)Heap.kYoung); a.J(Condition.not_equal, miss);
        a.Bind(store);
        a.Addl(Reg.r8, Reg.rcx); a.Movl(Field(Reg.r8, 0), Reg.rdx);
        a.Movl(Reg.rcx, new Operand(Reg.r10, 12)); a.Testl(Reg.rcx, Reg.rcx); a.J(Condition.equal, done);
        a.Movl(Field(Reg.rdi, 0), Reg.rcx);
        a.Bind(done); a.Xorl(Reg.rax, Reg.rax); a.Ret();
        Miss(a, miss, Helpers.SetNamed);
        Store = ExecutableMemory.Add(a.Code);

        InitSlice();
        InitTest();
        InitCharCodeAt();
        InitStrictEquals();
    }

    /// <summary>rdi: a string, or anything; rsi, rdx: from and to. Factory::NewProperSubString.</summary>
    static void InitSlice()
    {
        var a = new Assembler();
        Label miss = a.NewLabel(), empty = a.NewLabel(), sub = a.NewLabel(), sequential = a.NewLabel(), copy = a.NewLabel(), sliced = a.NewLabel(), flat = a.NewLabel();
        a.Movl(Reg.rax, Reg.rsi); a.Orl(Reg.rax, Reg.rdx); a.Testl(Reg.rax, 1); a.J(Condition.not_equal, miss);
        a.Cmpl(Reg.rdx, Field(Reg.rdi, Str.kLength)); a.J(Condition.above, miss);
        a.Movl(Reg.rcx, Reg.rdx); a.Subl(Reg.rcx, Reg.rsi); a.J(Condition.below, miss); a.J(Condition.equal, empty);
        a.Cmpl(Reg.rcx, Field(Reg.rdi, Str.kLength)); a.J(Condition.not_equal, sub);
        a.Movl(Reg.rax, Reg.rdi); a.Ret();
        a.Bind(empty); a.Movl(Reg.rax, (int)Roots2.EmptyString); a.Ret();
        a.Bind(sub);                                                            // ecx: the length, a Smi
        a.Movl(Reg.r8, Field(Reg.rdi, 0)); a.Movl(Reg.r8, Field(Reg.r8, Map.kTypeAndSize));
        a.Cmpl(Reg.rcx, 2 * Str.kMinSliced); a.J(Condition.greater_equal, sliced);
        a.Testl(Reg.r8, 1); a.J(Condition.not_equal, miss);
        a.Movl(Reg.rax, new Operand(Reg.r13, Roots.kTop)); a.Addl(Reg.rax, Str.kChars + 12); a.Cmpl(Reg.rax, new Operand(Reg.r13, Roots.kLimit)); a.J(Condition.above, miss);
        a.Testl(Reg.r8, (int)InstanceType.OneByteSliced); a.J(Condition.equal, sequential);
        a.Addl(Reg.rsi, Field(Reg.rdi, Str.kOffset)); a.Movl(Reg.rdx, Field(Reg.rdi, Str.kParent)); a.Jmp(flat);
        a.Bind(sequential); a.Movl(Reg.rdx, Reg.rdi);
        a.Bind(flat); a.Shrl(Reg.rsi, 1); a.Addl(Reg.rsi, Reg.rdx);             // the characters at Field(rsi, kChars)
        a.Cmpl(Reg.rcx, 2); a.J(Condition.not_equal, copy);
        a.Movzxbl(Reg.rax, Field(Reg.rsi, Str.kChars));
        a.Movq(Reg.rcx, (long)SingleCharacters); a.Movl(Reg.rax, new Operand(Reg.rcx, 0, Reg.rax, ScaleFactor.times_4)); a.Ret();
        a.Bind(copy);
        // 12 characters are always copied; what follows the allocation top is free
        a.Movl(Reg.rax, new Operand(Reg.r13, Roots.kTop));
        a.Movq(Reg.r9, Field(Reg.rsi, Str.kChars)); a.Movl(Reg.r10, Field(Reg.rsi, Str.kChars + 8));
        a.Movl(Reg.rdx, Reg.rcx); a.Shrl(Reg.rdx, 1); a.Addl(Reg.rdx, Str.kChars + 3); a.Andl(Reg.rdx, ~3); a.Addl(Reg.rdx, Reg.rax);
        a.Movl(new Operand(Reg.r13, Roots.kTop), Reg.rdx); a.Addl(Reg.rax, 1);
        a.Movl(Field(Reg.rax, 0), (int)Map.OneByte); a.Movl(Field(Reg.rax, Str.kHash), 0); a.Movl(Field(Reg.rax, Str.kLength), Reg.rcx);
        a.Movq(Field(Reg.rax, Str.kChars), Reg.r9); a.Movl(Field(Reg.rax, Str.kChars + 8), Reg.r10);
        a.Ret();
        a.Bind(sliced);
        a.Movl(Reg.rax, new Operand(Reg.r13, Roots.kTop)); a.Leal(Reg.r9, new Operand(Reg.rax, Str.kSlicedSize));
        a.Cmpl(Reg.r9, new Operand(Reg.r13, Roots.kLimit)); a.J(Condition.above, miss);
        a.Movl(new Operand(Reg.r13, Roots.kTop), Reg.r9); a.Addl(Reg.rax, 1);
        Label isFlat = a.NewLabel(), one = a.NewLabel(), rest = a.NewLabel();
        a.Testl(Reg.r8, (int)InstanceType.OneByteSliced); a.J(Condition.equal, isFlat);
        a.Addl(Reg.rsi, Field(Reg.rdi, Str.kOffset)); a.Movl(Reg.rdi, Field(Reg.rdi, Str.kParent));
        a.Bind(isFlat);
        a.Testl(Reg.r8, 1); a.J(Condition.equal, one);
        a.Movl(Field(Reg.rax, 0), (int)Map.TwoByteSliced); a.Jmp(rest);
        a.Bind(one); a.Movl(Field(Reg.rax, 0), (int)Map.OneByteSliced);
        a.Bind(rest);
        a.Movl(Field(Reg.rax, Str.kHash), 0); a.Movl(Field(Reg.rax, Str.kLength), Reg.rcx); a.Movl(Field(Reg.rax, Str.kParent), Reg.rdi); a.Movl(Field(Reg.rax, Str.kOffset), Reg.rsi);
        a.Ret();
        a.Bind(miss); a.Movq(Reg.rax, Jit.SliceAddress); a.Jmp(Reg.rax);
        Slice = ExecutableMemory.Add(a.Code);
    }

    /// <summary>rdi: the regular expression (checked), rsi: the subject. RegExpPrototypeTestFast.</summary>
    static void InitTest()
    {
        var a = new Assembler();
        Label miss = a.NewLabel(), one = a.NewLabel(), sequential = a.NewLabel(), flat = a.NewLabel(), no = a.NewLabel();
        a.Testl(Reg.rsi, 1); a.J(Condition.equal, miss);
        a.Movl(Reg.r8, Field(Reg.rsi, 0)); a.Movzxwl(Reg.r8, Field(Reg.r8, Map.kTypeAndSize));
        a.Leal(Reg.rax, new Operand(Reg.r8, -(int)InstanceType.OneByteString)); a.Cmpl(Reg.rax, (int)InstanceType.TwoByteSliced - (int)InstanceType.OneByteString); a.J(Condition.above, miss);
        a.Movl(Reg.rax, Field(Reg.rdi, JSObj.kHeader)); a.Leal(Reg.rax, new Operand(Reg.rax, 0, Reg.rax, ScaleFactor.times_2));       // the index times 6
        a.Movq(Reg.r10, (long)RegExps); a.Leaq(Reg.r10, new Operand(Reg.r10, 0, Reg.rax, ScaleFactor.times_4));
        a.Cmpl(new Operand(Reg.r10, 16), 0); a.J(Condition.not_equal, miss);
        // the characters' address in rax
        a.Xorl(Reg.r9, Reg.r9); a.Movl(Reg.rax, Reg.rsi);
        a.Testl(Reg.r8, (int)InstanceType.OneByteSliced); a.J(Condition.equal, flat);
        a.Movl(Reg.r9, Field(Reg.rsi, Str.kOffset)); a.Movl(Reg.rax, Field(Reg.rsi, Str.kParent));
        a.Bind(flat);
        a.Leaq(Reg.rax, Field(Reg.rax, Str.kChars));
        a.Testl(Reg.r8, 1); a.J(Condition.equal, one);
        a.Movq(Reg.r10, new Operand(Reg.r10, 8)); a.Jmp(sequential);
        a.Bind(one); a.Movq(Reg.r10, new Operand(Reg.r10, 0)); a.Shrl(Reg.r9, 1);
        a.Bind(sequential);                                                     // (the offset as a Smi is the byte offset of two-byte characters)
        a.Addq(Reg.rax, Reg.r9);
        a.Testq(Reg.r10, Reg.r10); a.J(Condition.equal, miss);
        a.Pushq(Reg.rdi); a.Pushq(Reg.rsi); a.Subq(Reg.rsp, 8);
        a.Movl(Reg.rsi, Field(Reg.rsi, Str.kLength)); a.Shrl(Reg.rsi, 1);
        a.Movq(Reg.rdi, Reg.rax); a.Xorl(Reg.rdx, Reg.rdx); a.Movq(Reg.rcx, (long)Runtime.Captures); a.Movq(Reg.r8, (long)RegExpAssembler.BacktrackStack);
        a.Call(Reg.r10);
        a.Addq(Reg.rsp, 8); a.Popq(Reg.rsi); a.Popq(Reg.rdi);
        a.Testl(Reg.rax, Reg.rax); a.J(Condition.less, miss); a.J(Condition.equal, no);
        a.Movl(Reg.rax, (int)Odd.True); a.Ret();
        a.Bind(no); a.Movl(Reg.rax, (int)Odd.False); a.Ret();
        Miss(a, miss, Helpers.RegExpTest);
        Test = ExecutableMemory.Add(a.Code);
    }

    /// <summary>r10 === r11, true or false in r10; every other register is kept. Numbers and two-byte strings go on to C#.</summary>
    static void InitStrictEquals()
    {
        ref nint entry = ref *(nint*)((byte*)Heap.R + Jit.kStubTable + 8 * (int)Helpers.StrictEquals);
        var a = new Assembler();
        Label slow = a.NewLabel(), yes = a.NewLabel(), no = a.NewLabel(), differ = a.NewLabel(), isSmi = a.NewLabel(), done = a.NewLabel(), strings = a.NewLabel(), words = a.NewLabel(), tail = a.NewLabel(), bytes = a.NewLabel();
        Reg x = Reg.r10, y = Reg.r11, p = Reg.rax, q = Reg.rcx, n = Reg.rdx;
        a.Pushq(p); a.Pushq(q); a.Pushq(n);
        a.Cmpl(x, y); a.J(Condition.not_equal, differ);
        a.Testl(x, 1); a.J(Condition.equal, yes);
        a.Movl(p, Field(x, 0)); a.Movzxwl(p, Field(p, Map.kTypeAndSize)); a.Cmpl(p, (int)InstanceType.HeapNumber); a.J(Condition.equal, slow);
        a.Bind(yes); a.Movl(x, (int)Odd.True); a.Jmp(done);
        a.Bind(differ);
        a.Testl(x, 1); a.J(Condition.equal, isSmi);
        a.Movl(p, Field(x, 0)); a.Movzxwl(p, Field(p, Map.kTypeAndSize)); a.Cmpl(p, (int)InstanceType.HeapNumber); a.J(Condition.equal, slow);
        a.Testl(y, 1); a.J(Condition.equal, no);
        a.Movl(q, Field(y, 0)); a.Movzxwl(q, Field(q, Map.kTypeAndSize));
        a.Leal(n, new Operand(p, -(int)InstanceType.OneByteString)); a.Cmpl(n, (int)InstanceType.TwoByteSliced - (int)InstanceType.OneByteString); a.J(Condition.above, no);
        a.Leal(n, new Operand(q, -(int)InstanceType.OneByteString)); a.Cmpl(n, (int)InstanceType.TwoByteSliced - (int)InstanceType.OneByteString); a.J(Condition.above, no);
        a.Movl(n, Field(x, Str.kLength)); a.Cmpl(n, Field(y, Str.kLength)); a.J(Condition.not_equal, no);
        a.Jmp(strings);
        a.Bind(isSmi);
        a.Testl(y, 1); a.J(Condition.equal, no);
        a.Movl(q, Field(y, 0)); a.Movzxwl(q, Field(q, Map.kTypeAndSize)); a.Cmpl(q, (int)InstanceType.HeapNumber); a.J(Condition.equal, slow);
        a.Bind(no); a.Movl(x, (int)Odd.False);
        a.Bind(done); a.Popq(n); a.Popq(q); a.Popq(p); a.Ret();
        a.Bind(slow); a.Movq(n, entry); a.Movq(q, new Operand(Reg.rsp, 16)); a.Movq(new Operand(Reg.rsp, 16), n); a.Movq(p, q); a.Popq(n); a.Popq(q); a.Ret();   // (on to the C# stub, with every register as it was)

        a.Bind(strings);                                                        // of the same length, a Smi in n
        Label either = a.NewLabel();
        a.Testl(p, 2); a.J(Condition.equal, either); a.Testl(q, 2); a.J(Condition.not_equal, no);
        a.Bind(either);
        a.Testl(p, 1); a.J(Condition.not_equal, slow); a.Testl(q, 1); a.J(Condition.not_equal, slow);
        void Characters(Reg s, Reg type)
        {
            Label flat = a.NewLabel(), ready = a.NewLabel();
            a.Testl(type, (int)InstanceType.OneByteSliced); a.J(Condition.equal, flat);
            a.Movl(type, Field(s, Str.kOffset)); a.Shrl(type, 1); a.Addl(type, Field(s, Str.kParent)); a.Jmp(ready);
            a.Bind(flat); a.Movl(type, s);
            a.Bind(ready);
        }
        Characters(x, p); Characters(y, q);
        a.Shrl(n, 1);
        a.Bind(words); a.Cmpl(n, 4); a.J(Condition.below, tail);
        a.Movl(x, Field(p, Str.kChars)); a.Cmpl(x, Field(q, Str.kChars)); a.J(Condition.not_equal, no);
        a.Addl(p, 4); a.Addl(q, 4); a.Subl(n, 4); a.Jmp(words);
        a.Bind(tail); a.Testl(n, n); a.J(Condition.equal, yes);
        a.Bind(bytes); a.Movzxbl(x, Field(p, Str.kChars)); a.Movzxbl(y, Field(q, Str.kChars)); a.Cmpl(x, y); a.J(Condition.not_equal, no);
        a.Addl(p, 1); a.Addl(q, 1); a.Subl(n, 1); a.J(Condition.not_equal, bytes); a.Jmp(yes);
        entry = ExecutableMemory.Add(a.Code);
    }

    /// <summary>r10: a sliced string, r11: an index in it, a Smi; the result, a Smi, in r10 and every other register kept but r11.</summary>
    static void InitCharCodeAt()
    {
        var a = new Assembler();
        Label two = a.NewLabel();
        a.Pushq(Reg.rax);
        a.Movl(Reg.rax, Field(Reg.r10, 0)); a.Testl(Field(Reg.rax, Map.kTypeAndSize), 1);
        a.Movl(Reg.rax, Field(Reg.r10, Str.kParent));         // (keeps the flags)
        a.J(Condition.not_equal, two);
        a.Addl(Reg.r11, Field(Reg.r10, Str.kOffset)); a.Shrl(Reg.r11, 1); a.Addl(Reg.rax, Reg.r11);
        a.Movzxbl(Reg.r10, Field(Reg.rax, Str.kChars)); a.Addl(Reg.r10, Reg.r10); a.Popq(Reg.rax); a.Ret();
        a.Bind(two);
        a.Addl(Reg.rax, Field(Reg.r10, Str.kOffset)); a.Addl(Reg.rax, Reg.r11);
        a.Movzxwl(Reg.r10, Field(Reg.rax, Str.kChars)); a.Addl(Reg.r10, Reg.r10); a.Popq(Reg.rax); a.Ret();
        *(nint*)((byte*)Heap.R + Jit.kStubTable + 8 * (int)Helpers.CharCodeAt) = ExecutableMemory.Add(a.Code);
    }
}
