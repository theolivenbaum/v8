// The common cases of small operations in machine code, as V8's builtins do them (src/builtins/*.tq,
// builtins-string-gen.cc, builtins-constructor-gen.cc): a stub runs in place of the C# function, and goes on to
// it with the arguments unchanged for everything else. It may change the registers that C# functions may.
using V8Sharp.Codegen.X64;
using V8Sharp.Maglev;
using V8Sharp.Objects;
using V8Sharp.Roots;
using Reg = V8Sharp.Codegen.X64.Register;
using static V8Sharp.Codegen.X64.Condition;

namespace V8Sharp.Machine;

sealed unsafe class FrontStubs
{
    readonly Assembler a = Assembler.Create();
    readonly Label slow;
    const Reg rax = Reg.rax, r10 = Reg.r10, r11 = Reg.r11, cage = Reg.r14, block = Reg.r13;
    static Reg Argument(int i) => (Reg)Masm.Arguments[i];
    const int Undefined = 0;
    static int True => (int)JSValue.True._v;
    static int False => (int)JSValue.False._v;
    static int Hole => (int)JSValue.TheHole._v;

    FrontStubs() { a.EntryPoint(); slow = a.NewLabel(); }

    /// <summary>The stub for a function of the helpers, or 0.</summary>
    public static nint Generate(string name, nint helper)
    {
        var s = new FrontStubs();
        bool systemV = !Masm.Windows;
        switch (name)
        {
            case nameof(MaglevBuiltins.IsInternalizedString): s.IsInternalized(); break;
            case nameof(MaglevBuiltins.StringEqual): s.StringEqual(Argument(1), Argument(2)); break;
            case nameof(MaglevReducedBuiltins.StrictEqual): s.StrictEqual(Argument(1), Argument(2)); break;
            case nameof(MaglevBuiltins.StringAt):
            case nameof(MaglevReducedBuiltins.StringCharAt): s.CharAt(Argument(1), Argument(2)); break;
            case nameof(MaglevBuiltins.ArrayPop): s.ArrayPop(Argument(1)); break;
            case nameof(MaglevBuiltins.MaybeGrowFastElements): s.GrowForStore(Argument(1), Argument(2), Argument(3)); break;
            case nameof(MaglevBuiltins.MaybeGrowFastElementsForPush): s.GrowForPush(Argument(1), Argument(2), Argument(3)); break;
            case nameof(MaglevBuiltins.StringAdd): s.StringAdd(Argument(1), Argument(2)); break;
            // (These need more registers than Windows leaves for arguments.)
            case nameof(MaglevBuiltins.HasInPrototypeChain) when systemV: s.HasInPrototypeChain(); break;
            case nameof(MaglevBuiltins.NewContext) when systemV: s.NewContext(); break;
            case nameof(MaglevBuiltins.FastNewClosure) when systemV: s.NewClosure(); break;
            case nameof(MaglevReducedBuiltins.StringSlice) when systemV: s.Slice(substring: false); break;
            case nameof(MaglevReducedBuiltins.StringSubstring) when systemV: s.Slice(substring: true); break;
            case nameof(MaglevBuiltins.ContextOfFunction): s.a.Movl(rax, Heap(Argument(1), Layout.JSFunction_Context)); s.a.Ret(); break;
            default: return 0;
        }
        s.a.Bind(s.slow);
        s.a.Movq((Reg)Masm.Arguments[0], block);
        s.a.Movq(r10, (long)helper);
        s.a.Jmp(r10);
        return V8Sharp.Codegen.ExecutableMemory.Add(s.a.Code);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------

    static Operand Heap(Reg p, int at) => new(cage, at, p, ScaleFactor.times_1);
    void Return(int value) { if (value == 0) a.Xorl(rax, rax); else a.Movl(rax, value); a.Ret(); }
    void IfNotEqual(Label l) => a.J(not_equal, l);
    void IfEqual(Label l) => a.J(equal, l);
    /// <summary>x: a heap object; else one of the labels.</summary>
    void HeapObject(Reg x, Label smi, Label undefined) { a.Testl(x, 1); IfNotEqual(smi); a.Testl(x, x); IfEqual(undefined); }
    static int Header(int type, InstanceType instanceType) => type | (int)instanceType << 16;

    /// <summary>to = the length of the string s.</summary>
    void StringLength(Reg to, Reg s)
    {
        Label sequential = a.NewLabel(), done = a.NewLabel();
        a.Movzxwl(to, Heap(s, 0));
        a.Cmpl(to, Layout.SeqString__Type); IfEqual(sequential);
        a.Movl(to, Heap(s, Layout.ConsString__length));             // (the same place in a SlicedString)
        a.Jmp(done);
        a.Bind(sequential);
        a.Movl(to, Heap(s, Layout.SeqString__length));
        a.Bind(done);
    }

    /// <summary>to = the address of the first character of a flat string with its text in the heap.</summary>
    void Characters(Reg to, Reg s, Label other)
    {
        Label sequential = a.NewLabel(), done = a.NewLabel();
        a.Movzxwl(to, Heap(s, 0));
        a.Cmpl(to, Layout.SeqString__Type); IfEqual(sequential);
        a.Cmpl(to, Layout.SlicedString__Type); IfNotEqual(other);
        a.Movl(to, Heap(s, Layout.SlicedString__parent));
        a.Movl(to, Heap(to, Layout.SeqString__chars));
        a.Testl(to, to); IfEqual(other);
        // to + 2 * offset, without another register
        a.Addl(to, Heap(s, Layout.SlicedString__offset)); a.Addl(to, Heap(s, Layout.SlicedString__offset));
        a.Jmp(done);
        a.Bind(sequential);
        a.Movl(to, Heap(s, Layout.SeqString__chars));
        a.Testl(to, to); IfEqual(other);
        a.Bind(done);
        a.Leaq(to, Heap(to, 8));
    }

    /// <summary>rax = the string of the character in c.</summary>
    void SingleCharacter(Reg c, Label other)
    {
        a.Cmpl(c, 0xFF); a.J(above, other);
        a.Movl(rax, new Operand(cage, (int)(ReadOnlyRoots.SingleCharacterStringTable.Ptr + 8), c, ScaleFactor.times_4));
        a.Ret();
    }

    /// <summary>rax = so many zeroed bytes, in r11 before, a multiple of 8. Changes r11.</summary>
    void Allocate()
    {
        a.Movl(rax, new Operand(block, MachineIsolate.kAllocationTop));
        a.Addl(r11, rax);
        a.Cmpl(r11, new Operand(block, MachineIsolate.kAllocationEnd)); a.J(above, slow);
        a.Movl(new Operand(block, MachineIsolate.kAllocationTop), r11);
    }

    // ---- Strings -------------------------------------------------------------------------------------------

    void IsInternalized()
    {
        Reg v = Argument(1);
        Label no = a.NewLabel();
        HeapObject(v, no, no);
        a.Movzxwl(rax, Heap(v, 2)); a.Cmpl(rax, (int)InstanceTypeChecks.LastString); a.J(above, no);
        a.Movzxbl(rax, Heap(v, Layout.JSString__headerFlags));
        a.Ret();
        a.Bind(no);
        Return(0);
    }

    /// <summary>StringEqual (builtins-string-gen.cc GenerateStringEqual).</summary>
    void StringEqual(Reg l, Reg r)
    {
        const int kLongest = 64;                                    // (longer ones are compared with vectors in C#)
        Reg t = Argument(3);
        Label yes = a.NewLabel(), no = a.NewLabel(), next = a.NewLabel();
        a.Cmpl(l, r); IfEqual(yes);
        a.Movzxbl(rax, Heap(l, Layout.JSString__headerFlags));
        a.Movzxbl(r10, Heap(r, Layout.JSString__headerFlags));
        a.Testl(rax, r10); IfNotEqual(no);
        StringLength(rax, l); StringLength(r10, r);
        a.Cmpl(rax, r10); IfNotEqual(no);
        a.Cmpl(rax, kLongest); a.J(above, slow);
        a.Testl(rax, rax); IfEqual(yes);
        Characters(r10, l, slow); Characters(r11, r, slow);
        // From the last character down.
        a.Bind(next);
        a.Subl(rax, 1); a.J(less, yes);
        a.Movzxwl(t, new Operand(r10, 0, rax, ScaleFactor.times_2));
        a.Xorl(t, new Operand(r11, 0, rax, ScaleFactor.times_2));
        a.Testl(t, 0xFFFF); IfEqual(next);
        a.Bind(no);
        Return(False);
        a.Bind(yes);
        Return(True);
    }

    void StrictEqual(Reg l, Reg r)
    {
        Label same = a.NewLabel(), yes = a.NewLabel(), no = a.NewLabel(), left = a.NewLabel(), strings = a.NewLabel();
        a.Cmpl(l, r); IfEqual(same);
        // A number may be a Smi and a heap number, and two bigints may be equal.
        HeapObject(r, left, no);
        a.Movzxwl(rax, Heap(r, 2));
        a.Cmpl(rax, (int)InstanceType.HeapNumberType); IfEqual(slow);
        a.Cmpl(rax, (int)InstanceType.BigIntType); IfEqual(slow);
        HeapObject(l, no, no);
        a.Cmpl(rax, (int)InstanceTypeChecks.LastString); a.J(above, no);
        a.Movzxwl(rax, Heap(l, 2)); a.Cmpl(rax, (int)InstanceTypeChecks.LastString); a.J(above, no);
        a.Jmp(strings);
        a.Bind(left);
        HeapObject(l, no, no);
        a.Movzxwl(rax, Heap(l, 2)); a.Cmpl(rax, (int)InstanceType.HeapNumberType); IfEqual(slow);
        a.Bind(no);
        Return(False);
        a.Bind(same);
        // (NaN is not equal to itself.)
        HeapObject(l, yes, yes);
        a.Movzxwl(rax, Heap(l, 2)); a.Cmpl(rax, (int)InstanceType.HeapNumberType); IfEqual(slow);
        a.Bind(yes);
        Return(True);
        a.Bind(strings);
        StringEqual(l, r);
    }

    void CharAt(Reg s, Reg index)
    {
        StringLength(rax, s);
        a.Cmpl(index, rax); a.J(above_equal, slow);
        Characters(r10, s, slow);
        a.Movl(r11, index);
        a.Movzxwl(r11, new Operand(r10, 0, r11, ScaleFactor.times_2));
        SingleCharacter(r11, slow);
    }

    /// <summary>StringAdd for a result that is no flat string.</summary>
    void StringAdd(Reg l, Reg r)
    {
        Reg length = Argument(3);
        Label left = a.NewLabel(), right = a.NewLabel();
        StringLength(rax, l); a.Testl(rax, rax); IfEqual(right);
        StringLength(length, r); a.Testl(length, length); IfEqual(left);
        a.Addl(length, rax);
        a.Cmpl(length, ConsString.kMinLength); a.J(below, slow);
        a.Cmpl(length, JSString.kMaxLength); a.J(above, slow);
        a.Movl(r11, (Layout.ConsString__Size + 7) & ~7);
        Allocate();
        a.Movl(Heap(rax, 0), Header(Layout.ConsString__Type, InstanceType.ConsStringType));
        a.Movl(Heap(rax, Layout.JSString__hashField), (int)Name.kEmptyHashField);
        a.Movl(Heap(rax, Layout.ConsString__first), l);
        a.Movl(Heap(rax, Layout.ConsString__second), r);
        a.Movl(Heap(rax, Layout.ConsString__length), length);
        a.Ret();
        a.Bind(left); a.Movl(rax, l); a.Ret();
        a.Bind(right); a.Movl(rax, r); a.Ret();
    }

    /// <summary>String.prototype.slice and substring with numbers (SubString in builtins-string-gen.cc).</summary>
    void Slice(bool substring)
    {
        Reg s = Argument(1), from = Argument(4), count = Argument(5), x = Reg.rdi;                            // (the first argument, or none)
        Label empty = a.NewLabel(), whole = a.NewLabel(), sliced = a.NewLabel(), one = a.NewLabel(), copy = a.NewLabel(), flat = a.NewLabel();
        StringLength(r10, s);
        void Clamp(Reg to, Reg value)
        {
            Label positive = a.NewLabel(), high = a.NewLabel();
            a.Movl(to, value);
            a.Testl(to, to); a.J(greater_equal, positive);
            if (!substring) { a.Addl(to, r10); a.J(greater_equal, high); }
            a.Xorl(to, to);
            a.Jmp(high);
            a.Bind(positive);
            a.Cmpl(to, r10); a.J(less_equal, high);
            a.Movl(to, r10);
            a.Bind(high);
        }
        Clamp(from, Argument(2)); Clamp(count, Argument(3));
        a.Subl(count, from);
        if (substring)
        {
            Label ordered = a.NewLabel();
            a.J(greater_equal, ordered);
            a.Addl(from, count); a.Negl(count);
            a.Bind(ordered);
            a.Testl(count, count);
        }
        a.J(less_equal, empty);
        a.Cmpl(count, r10); IfEqual(whole);
        a.Cmpl(count, 2); IfEqual(slow);                            // (may be in the string table)
        a.Cmpl(count, SlicedString.kMinLength); a.J(below, flat);

        // A part of a flat string: parts of parts point at the whole.
        a.Movzxwl(r10, Heap(s, 0));
        a.Movl(x, s);
        Label parent = a.NewLabel();
        a.Cmpl(r10, Layout.SeqString__Type); IfEqual(parent);
        a.Cmpl(r10, Layout.SlicedString__Type); IfNotEqual(slow);
        a.Movl(x, Heap(s, Layout.SlicedString__parent));
        a.Addl(from, Heap(s, Layout.SlicedString__offset));
        a.Bind(parent);
        a.Movl(r11, (Layout.SlicedString__Size + 7) & ~7);
        Allocate();
        a.Movl(Heap(rax, 0), Header(Layout.SlicedString__Type, InstanceType.SlicedStringType));
        a.Movl(Heap(rax, Layout.JSString__hashField), (int)Name.kEmptyHashField);
        a.Movl(Heap(rax, Layout.SlicedString__parent), x);
        a.Movl(Heap(rax, Layout.SlicedString__offset), from);
        a.Movl(Heap(rax, Layout.SlicedString__length), count);
        a.Ret();

        // A short one: a copy.
        a.Bind(flat);
        Characters(r10, s, slow);
        a.Cmpl(count, 1); IfEqual(one);
        a.Leaq(r10, new Operand(r10, 0, from, ScaleFactor.times_2));
        const int kSize = (Layout.SeqString__Size + 7) & ~7;
        a.Leal(r11, new Operand(count, kSize + 8 + 7, count, ScaleFactor.times_1)); a.Andl(r11, ~7);
        Allocate();
        a.Movl(Heap(rax, 0), Header(Layout.SeqString__Type, InstanceType.SeqStringType));
        a.Movl(Heap(rax, Layout.JSString__hashField), (int)Name.kEmptyHashField);
        a.Movl(Heap(rax, Layout.SeqString__length), count);
        a.Leal(x, new Operand(rax, kSize));
        a.Movl(Heap(rax, Layout.SeqString__chars), x);
        a.Movl(Heap(x, 0), (int)Dispatch.ArrayType + 2);
        a.Leal(r11, new Operand(count, 1)); a.Shrl(r11, 1);
        a.Movl(Heap(x, 4), r11);
        a.Leaq(x, Heap(x, 8));
        a.Bind(copy);
        a.Movzxwl(r11, new Operand(r10, -2, count, ScaleFactor.times_2));
        a.Movw(new Operand(x, -2, count, ScaleFactor.times_2), r11);
        a.Subl(count, 1); IfNotEqual(copy);
        a.Ret();

        a.Bind(one);
        a.Movzxwl(r11, new Operand(r10, 0, from, ScaleFactor.times_2));
        SingleCharacter(r11, slow);
        a.Bind(empty);
        Return((int)ReadOnlyRoots.empty_string.Ptr);
        a.Bind(whole);
        a.Movl(rax, s); a.Ret();
    }

    // ---- Objects -------------------------------------------------------------------------------------------

    void HasInPrototypeChain()
    {
        Reg obj = Argument(1), function = Argument(2), functionMap = Argument(3), protoOrMap = Argument(4), prototype = Argument(5);
        Label unknown = a.NewLabel(), no = a.NewLabel(), yes = a.NewLabel(), next = a.NewLabel();
        a.Cmpl(functionMap, Heap(function, Layout.JSReceiver_Map)); IfNotEqual(unknown);
        a.Cmpl(protoOrMap, Heap(function, Layout.JSFunction_PrototypeOrInitialMap)); IfNotEqual(unknown);
        HeapObject(obj, no, no);
        a.Movzxwl(rax, Heap(obj, 2)); a.Cmpl(rax, (int)InstanceTypeChecks.FirstJSReceiver); a.J(below, no);
        a.Movl(r10, obj);
        a.Bind(next);
        a.Movl(r10, Heap(r10, Layout.JSReceiver_Map));
        a.Movzxwl(rax, Heap(r10, Layout.Map__instanceType)); a.Cmpl(rax, (int)InstanceType.JSProxyType); IfEqual(unknown);
        a.Movzxbl(rax, Heap(r10, Layout.Map_BitField)); a.Testl(rax, Map.Bits1.IsAccessCheckNeededBit); IfNotEqual(unknown);
        a.Movl(r10, Heap(r10, Layout.Map_Prototype));
        a.Testl(r10, r10); IfEqual(no);
        a.Cmpl(r10, prototype); IfNotEqual(next);
        Return(1);
        a.Bind(no);
        Return(0);
        a.Bind(unknown);
        Return(2);
    }

    /// <summary>FastNewFunctionContext: the context and its slots.</summary>
    void NewContext()
    {
        Reg previous = Argument(1), scopeInfo = Argument(2), kind = Argument(3), length = Argument(4), native = Argument(5);
        const int kSize = (Layout.Context__Size + 7) & ~7;
        Label known = a.NewLabel();
        a.Leal(r11, new Operand(length, 1)); a.Andl(r11, ~1); a.Shll(r11, 2); a.Addl(r11, kSize + 8);
        Allocate();
        a.Movl(native, Heap(previous, Layout.Context__nativeContext));
        a.Testl(native, native); IfNotEqual(known);
        a.Movl(native, previous);
        a.Bind(known);
        a.Leal(r10, new Operand(rax, kSize));
        a.Movl(Heap(rax, 0), Header(Layout.Context__Type, InstanceType.ContextType));
        a.Movl(Heap(rax, Layout.Context__headerFlags), kind);
        a.Movl(Heap(rax, Layout.Context_Slots), r10);
        a.Movl(Heap(rax, Layout.Context__nativeContext), native);
        a.Movl(Heap(rax, kSize), (int)Dispatch.ArrayType);
        a.Movl(Heap(rax, kSize + 4), length);
        a.Movl(Heap(rax, kSize + 8 + 4 * (int)Context.Field.SCOPE_INFO_INDEX), scopeInfo);
        a.Movl(Heap(rax, kSize + 8 + 4 * (int)Context.Field.PREVIOUS_INDEX), previous);
        a.Ret();
    }

    /// <summary>FastNewClosure, for a cell that has had several closures.</summary>
    void NewClosure()
    {
        Reg map = Argument(1), shared = Argument(2), context = Argument(3), cell = Argument(4);
        a.Movzxbl(r10, Heap(cell, Layout.FeedbackCell__closures)); a.Cmpl(r10, FeedbackCell.kManyClosures); IfNotEqual(slow);
        a.Movl(r11, (Layout.JSFunction__Size + 7) & ~7);
        Allocate();
        a.Movzxwl(r10, Heap(map, Layout.Map__instanceType)); a.Shll(r10, 16); a.Orl(r10, Layout.JSFunction__Type);
        a.Movl(Heap(rax, 0), r10);
        a.Movl(Heap(rax, Layout.JSFunction_Map), map);
        a.Movl(Heap(rax, Layout.JSFunction__fields), (int)JSReceiver.EmptyFields.Ptr);
        a.Movl(Heap(rax, Layout.JSFunction_Elements), (int)FixedArray.Empty.Ptr);
        a.Movl(Heap(rax, Layout.JSFunction_Shared), shared);
        a.Movl(Heap(rax, Layout.JSFunction_Context), context);
        a.Movl(Heap(rax, Layout.JSFunction_RawFeedbackCell), cell);
        a.Ret();
    }

    // ---- Arrays --------------------------------------------------------------------------------------------

    /// <summary>r10 = the writable elements of an array (a FixedArray or FixedDoubleArray).</summary>
    void WritableElements(Reg array)
    {
        a.Movl(r10, Heap(array, Layout.JSObject_Elements));
        a.Cmpl(Heap(r10, 4), 0); IfNotEqual(slow);                  // (copy on write)
    }

    /// <summary>A store below the capacity: to an element, or to the one after the last.</summary>
    void GrowForStore(Reg obj, Reg index, Reg isJSArray)
    {
        Label tagged = a.NewLabel(), writable = a.NewLabel();
        WritableElements(obj);
        a.Movzxwl(rax, Heap(r10, 0));
        a.Cmpl(rax, Layout.FixedArray__Type); IfEqual(tagged);
        a.Cmpl(rax, Layout.FixedDoubleArray__Type); IfNotEqual(slow);
        a.Bind(tagged);
        a.Movl(r11, Heap(r10, Layout.FixedArray__data));
        a.Testl(r11, r11); IfEqual(slow);
        a.Cmpl(index, Heap(r11, 4)); a.J(above_equal, slow);
        a.Testl(isJSArray, isJSArray); IfEqual(writable);
        a.Movsd(XMMRegister.xmm0, Heap(obj, Layout.JSArray__length)); a.Cvttsd2si(r11, XMMRegister.xmm0);
        a.Cmpl(index, r11); a.J(below, writable); IfNotEqual(slow);
        a.Addl(r11, 1);
        a.Cvtlsi2sd(XMMRegister.xmm0, r11);
        a.Movsd(Heap(obj, Layout.JSArray__length), XMMRegister.xmm0);
        a.Bind(writable);
        a.Movl(rax, r10);
        a.Ret();
    }

    void GrowForPush(Reg array, Reg oldLength, Reg count)
    {
        Label tagged = a.NewLabel();
        WritableElements(array);
        a.Movzxwl(rax, Heap(r10, 0));
        a.Cmpl(rax, Layout.FixedArray__Type); IfEqual(tagged);
        a.Cmpl(rax, Layout.FixedDoubleArray__Type); IfNotEqual(slow);
        a.Bind(tagged);
        a.Movl(r11, Heap(r10, Layout.FixedArray__data));
        a.Testl(r11, r11); IfEqual(slow);
        a.Movl(rax, oldLength); a.Addl(rax, count);
        a.Cmpl(rax, Heap(r11, 4)); a.J(above, slow);
        a.Cvtlsi2sd(XMMRegister.xmm0, rax);
        a.Movsd(Heap(array, Layout.JSArray__length), XMMRegister.xmm0);
        a.Movl(rax, r10);
        a.Ret();
    }

    void ArrayPop(Reg array)
    {
        Label empty = a.NewLabel(), value = a.NewLabel();
        a.Movl(r10, Heap(array, Layout.JSReceiver_Map));
        a.Movzxbl(r10, Heap(r10, Layout.Map_BitField2)); a.Shrl(r10, 2);
        a.Cmpl(r10, (int)ElementsKind.HOLEY_ELEMENTS); a.J(above, slow);
        a.Movsd(XMMRegister.xmm0, Heap(array, Layout.JSArray__length)); a.Cvttsd2si(r11, XMMRegister.xmm0);
        a.Testl(r11, r11); IfEqual(empty);
        WritableElements(array);
        a.Movl(r10, Heap(r10, Layout.FixedArray__data));
        a.Subl(r11, 1);
        a.Cmpl(r11, Heap(r10, 4)); a.J(above_equal, slow);
        a.Leaq(r10, new Operand(r10, 8, r11, ScaleFactor.times_4));
        a.Movl(rax, Heap(r10, 0));
        a.Movl(Heap(r10, 0), Hole);
        a.Cvtlsi2sd(XMMRegister.xmm0, r11);
        a.Movsd(Heap(array, Layout.JSArray__length), XMMRegister.xmm0);
        a.Cmpl(rax, Hole); IfNotEqual(value);
        a.Bind(empty);
        a.Xorl(rax, rax);
        a.Bind(value);
        a.Ret();
    }
}
