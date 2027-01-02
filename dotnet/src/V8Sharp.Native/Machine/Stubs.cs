// Code that is the same for every function: the entry from C#, the deoptimization entry, and the call of a
// function without machine code (V8's JSEntry, DeoptimizationEntry and InterpreterEntryTrampoline,
// src/builtins/x64/builtins-x64.cc).
using System.Runtime.InteropServices;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;
using Reg = V8Sharp.Codegen.X64.Register;

namespace V8Sharp.Machine;

public static unsafe partial class Machine
{
    static readonly Dictionary<nint, nint> s_withLoads = [], s_fronts = [];

    /// <summary>The helper with its common case in machine code (<see cref="FrontStubs"/>).</summary>
    public static HelperStub WithFront(string name, HelperStub stub)
    {
        if (stub.Address == 0) return stub;
        lock (s_fronts)
        {
            if (!s_fronts.TryGetValue(stub.Address, out nint front)) s_fronts[stub.Address] = front = FrontStubs.Generate(name, stub.Address);
            return front == 0 ? stub : stub with { Address = front };
        }
    }

    /// <summary>The entry for a helper that loads a named property: it looks in the isolate's table of loads first.</summary>
    public static HelperStub WithLoads(System.Reflection.MethodInfo method, HelperStub stub)
    {
        if (stub.Address != 0 && method.Name == nameof(Maglev.MaglevReducedBuiltins.RegExpPrototypeTest))
            lock (s_withLoads)
            {
                if (!s_withLoads.TryGetValue(stub.Address, out nint test)) s_withLoads[stub.Address] = test = RegExpAssembler.GenerateTest(stub.Address);
                return test == 0 ? stub : stub with { Address = test };
            }
        int nameAt = method.Name switch { nameof(Maglev.MaglevBuiltins.StoreICMegamorphic) => 5, nameof(Maglev.MaglevBuiltins.KeyedStoreICMegamorphic) => 4, _ => 0 };
        if (stub.Address != 0 && nameAt != 0)
            lock (s_withLoads)
            {
                if (!s_withLoads.TryGetValue(stub.Address, out nint store)) s_withLoads[stub.Address] = store = GenerateStore(stub.Address, nameAt == 4, nameAt);
                return store == 0 ? stub : stub with { Address = store };
            }
        bool keyed = method.Name == nameof(Baseline.BaselineBuiltins.GetKeyedPropertySlow);
        bool named = method.Name == nameof(Baseline.BaselineBuiltins.GetNamedPropertySlow);
        if (stub.Address == 0 || !keyed && !named && method.Name != nameof(Maglev.MaglevBuiltins.LoadICMegamorphic)) return WithFront(method.Name, stub);
        lock (s_withLoads)
        {
            if (!s_withLoads.TryGetValue(stub.Address, out nint address)) s_withLoads[stub.Address] = address = GenerateLoad(stub.Address, keyed, keyed || named ? 4 : 5);
            return address == 0 ? stub : stub with { Address = address };
        }
    }

    /// <summary>(isolate, vector, slot, receiver, key) or (isolate, vector, slot, receiver, cache, name).</summary>
    static nint GenerateLoad(nint helper, bool keyed, int nameArgument)
    {
        var m = new Masm();
        Assembler a = m.A;
        int o = Masm.Arguments[3], name = Masm.Windows ? Reg64.Rax : Masm.Arguments[nameArgument], x = Masm.Scratch, y = Masm.Scratch2;
        Label slow = m.NewLabel(), constant = m.NewLabel(), fields = m.NewLabel(), element = m.NewLabel(), special = m.NewLabel();
        if (Masm.Windows) m.Load(name, Masm.StackPointer, 8 + 8 * nameArgument);
        if (keyed) { m.Test(name, 1); m.Jump(Cond.NotZero, element); }
        CheckReceiver(m, o, slow);
        m.LoadHeap(y, o, Layout.JSReceiver_Map);
        a.Leal(Reg.r10, new Operand(Reg.r11, 0, (Reg)name, ScaleFactor.times_1));
        a.Shrl(Reg.r10, 3);
        a.Andl(Reg.r10, LoadEntry.kCount - 1);
        a.Shll(Reg.r10, 4);
        a.Addq(Reg.r10, new Operand(Reg.r13, MachineIsolate.kLoads));
        a.Cmpl(Reg.r11, new Operand(Reg.r10, 4));
        m.Jump(Cond.NotEqual, slow);
        a.Cmpl((Reg)name, new Operand(Reg.r10, 0));
        m.Jump(Cond.NotEqual, slow);
        m.Load(y, x, 8);
        m.CompareImmediate(y, 0);
        m.Jump(Cond.Equal, constant);
        m.Jump(Cond.Less, fields);
        m.Test(y, 1);
        m.Jump(Cond.NotZero, special);
        a.Addl(Reg.r11, (Reg)o);
        m.LoadHeap(Masm.Result, y, 0);
        a.Ret();
        m.Bind(constant);
        m.Load(Masm.Result, x, 12);
        a.Ret();
        m.Bind(fields);
        m.LoadHeap(x, o, Layout.JSObject__fields);
        a.Subl(Reg.r10, Reg.r11);
        m.LoadHeap(Masm.Result, x, 0);
        a.Ret();
        m.Bind(slow);
        m.Move(Masm.Arguments[0], Masm.Roots);                      // (the result's register on arm64)
        m.Immediate64(x, helper);
        a.Jmp(Reg.r10);

        m.Bind(special);
        Label getter = m.NewLabel(), call = m.NewLabel();
        m.CompareImmediate(y, LoadEntry.kUnlessInDictionary);
        m.Jump(Cond.NotEqual, getter);
        // NameDictionary::FindEntry in the dictionary, the last of the fields; rdi is the value if it is not there.
        {
            Label probe = m.NewLabel(), found = m.NewLabel(), missing = m.NewLabel(), leave = m.NewLabel();
            Operand Heap(Reg p, int at) => new(Reg.r14, at, p, ScaleFactor.times_1);
            a.Pushq(Reg.rsi); a.Pushq(Reg.rdx); a.Pushq(Reg.rdi);
            a.Movl(Reg.r11, Heap((Reg)name, Layout.NameDictionary__hashField));
            a.Movl(Reg.rdi, new Operand(Reg.r10, 12));
            a.Movl(Reg.r10, Heap((Reg)o, Layout.JSObject__fields));
            a.Testl(Reg.r11, 1); m.Jump(Cond.NotZero, leave);
            a.Movl(Reg.rdx, Heap(Reg.r10, 4));
            a.Testl(Reg.rdx, Reg.rdx); m.Jump(Cond.Equal, leave);
            a.Leaq(Reg.r10, new Operand(Reg.r10, 4, Reg.rdx, ScaleFactor.times_4));
            a.Movl(Reg.r10, Heap(Reg.r10, 0));
            a.Testl(Reg.r10, Reg.r10); m.Jump(Cond.Equal, leave);
            a.Movzxwl(Reg.rdx, Heap(Reg.r10, 0));
            a.Cmpl(Reg.rdx, Layout.NameDictionary__Type); m.Jump(Cond.NotEqual, leave);
            a.Movl(Reg.rsi, Heap(Reg.r10, Layout.NameDictionary__keys));
            a.Movl(Reg.rdx, Heap(Reg.rsi, 4));
            a.Subl(Reg.rdx, 1);
            a.Leaq(Reg.rsi, Heap(Reg.rsi, 8));
            // (On Windows the name is in rax: it goes to the dictionary's register, the dictionary onto the stack.)
            a.Pushq(Reg.r10);
            a.Movl(Reg.r10, (Reg)name);
            a.Movl(Reg.rax, Reg.r11); a.Shrl(Reg.rax, Name.HashShift);
            a.Movl(Reg.r11, 1);
            m.Bind(probe);
            a.Andl(Reg.rax, Reg.rdx);
            a.Cmpl(Reg.r10, new Operand(Reg.rsi, 0, Reg.rax, ScaleFactor.times_4)); m.Jump(Cond.Equal, found);
            a.Cmpl(new Operand(Reg.rsi, 0, Reg.rax, ScaleFactor.times_4), 0); m.Jump(Cond.Equal, missing);
            a.Addl(Reg.rax, Reg.r11); a.Addl(Reg.r11, 1);
            m.Jump(probe);
            m.Bind(found);
            a.Popq(Reg.rsi);
            a.Movl(Reg.rdx, Heap(Reg.rsi, Layout.NameDictionary__details)); a.Leaq(Reg.rdx, Heap(Reg.rdx, 8));
            a.Testl(new Operand(Reg.rdx, 0, Reg.rax, ScaleFactor.times_4), 1);
            m.Jump(Cond.NotZero, leave);
            a.Movl(Reg.rdx, Heap(Reg.rsi, Layout.NameDictionary__values)); a.Leaq(Reg.rdx, Heap(Reg.rdx, 8));
            a.Movl(Reg.rax, new Operand(Reg.rdx, 0, Reg.rax, ScaleFactor.times_4));
            a.Popq(Reg.rdi); a.Popq(Reg.rdx); a.Popq(Reg.rsi);
            a.Ret();
            m.Bind(missing);
            a.Addq(Reg.rsp, 8);
            a.Cmpl(Reg.rdi, (int)JSValue.TheHole._v); m.Jump(Cond.Equal, leave);
            a.Movl(Reg.rax, Reg.rdi);
            a.Popq(Reg.rdi); a.Popq(Reg.rdx); a.Popq(Reg.rsi);
            a.Ret();
            m.Bind(leave);
            a.Popq(Reg.rdi); a.Popq(Reg.rdx); a.Popq(Reg.rsi);
            m.Jump(slow);
        }

        // A call keeps no registers, unlike helpers.
        m.Bind(getter);
        m.Load(x, x, 12);
        m.CompareImmediate(y, LoadEntry.kGetter);
        m.Jump(Cond.Equal, call);
        m.LoadHeap(x, x, Layout.AccessorPair_Getter);
        m.Test(x, 1); m.Jump(Cond.NotZero, slow);
        m.CompareImmediate(x, 0); m.Jump(Cond.Equal, slow);
        m.LoadHeap16(y, x, 0);
        m.CompareImmediate(y, Layout.JSFunction__Type); m.Jump(Cond.Below, slow);
        m.CompareImmediate(y, Layout.JSFunction__Last); m.Jump(Cond.Above, slow);
        m.Bind(call);
        a.Pushq(Reg.rbx); a.Pushq(Reg.r12); a.Pushq(Reg.r15);
        a.Subq(Reg.rsp, 16);
        a.Movq(new Operand(Reg.rsp, 0), (Reg)o);
        a.Movl(Reg.rdi, Reg.r10);
        a.Xorl(Reg.rsi, Reg.rsi);
        m.Call(CallAnyStub);
        a.Addq(Reg.rsp, 16);
        a.Popq(Reg.r15); a.Popq(Reg.r12); a.Popq(Reg.rbx);
        a.Ret();

        // KeyedLoadICGeneric's GenericElementLoad: tagged elements within the bounds of an array or an ordinary object.
        if (keyed)
        {
            Label bounded = m.NewLabel();
            m.Bind(element);
            a.Movl(Reg.r11, (Reg)name);
            a.Sarl(Reg.r11, 1);
            m.Test(o, 1); m.Jump(Cond.NotZero, slow);
            m.CompareImmediate(o, 0); m.Jump(Cond.Equal, slow);
            m.LoadHeap16(x, o, 2);
            m.CompareImmediate(x, (int)InstanceType.JSObjectType); m.Jump(Cond.Equal, bounded);
            m.CompareImmediate(x, (int)InstanceType.JSArrayType); m.Jump(Cond.NotEqual, slow);
            m.LoadHeapFloat(Masm.FloatScratch, o, Layout.JSArray__length);
            m.FloatToInt(x, Masm.FloatScratch);
            m.Compare(y, x); m.Jump(Cond.AboveEqual, slow);
            m.Bind(bounded);
            m.LoadHeap(x, o, Layout.JSObject_Elements);
            a.Movzxwl(Reg.rax, new Operand(Reg.r14, 0, Reg.r10, ScaleFactor.times_1)); a.Cmpl(Reg.rax, Layout.FixedArray__Type); m.Jump(Cond.NotEqual, slow);
            m.LoadHeap(x, x, Layout.FixedArray__data);
            a.Cmpl(Reg.r11, new Operand(Reg.r14, 4, Reg.r10, ScaleFactor.times_1)); m.Jump(Cond.AboveEqual, slow);
            a.Leaq(Reg.r10, new Operand(Reg.r10, 8, Reg.r11, ScaleFactor.times_4));
            a.Movl(Reg.r11, new Operand(Reg.r14, 0, Reg.r10, ScaleFactor.times_1));
            a.Cmpl(Reg.r11, (int)JSValue.TheHole._v); m.Jump(Cond.Equal, slow);
            a.Movl(Reg.rax, Reg.r11);
            a.Ret();
        }
        return m.Finish();
    }

    /// <summary>(isolate, vector, slot, receiver, key, value) or (isolate, vector, slot, receiver, cache, name, value).</summary>
    static nint GenerateStore(nint helper, bool keyed, int nameArgument)
    {
        var m = new Masm();
        Assembler a = m.A;
        int registers = Masm.Arguments.Length;
        Reg o = (Reg)Masm.Arguments[3], name = nameArgument < registers ? (Reg)Masm.Arguments[nameArgument] : Reg.rax, entry = Reg.r10, t = Reg.r11, value = Reg.rax;
        // (With rdx pushed.)
        void LoadArgument(Reg to, int argument, int pushed)
        {
            if (argument < registers) { if (to != (Reg)Masm.Arguments[argument]) a.Movl(to, (Reg)Masm.Arguments[argument]); }
            else a.Movl(to, new Operand(Reg.rsp, pushed + 8 + 8 * (argument - (Masm.Windows ? 0 : 6))));
        }
        Operand Heap(Reg p, int at) => new(Reg.r14, at, p, ScaleFactor.times_1);
        Operand Entry(int at) => new(entry, at);
        Label slow = m.NewLabel(), restore = m.NewLabel(), element = m.NewLabel(), fits = m.NewLabel(), smi = m.NewLabel(), map = m.NewLabel(), fields = m.NewLabel(), stored = m.NewLabel(), same = m.NewLabel();
        LoadArgument(name, nameArgument, 0);
        if (keyed) { a.Testl(name, 1); m.Jump(Cond.NotZero, element); }
        CheckReceiver(m, (int)o, slow);
        a.Movl(t, Heap(o, Layout.JSReceiver_Map));
        a.Leal(entry, new Operand(t, 0, name, ScaleFactor.times_1));
        a.Shrl(entry, 3);
        a.Andl(entry, LoadEntry.kCount - 1);
        a.Shll(entry, 5);
        a.Addq(entry, new Operand(Reg.r13, MachineIsolate.kStores));
        a.Cmpl(t, Entry(4)); m.Jump(Cond.NotEqual, slow);
        a.Cmpl(name, Entry(0)); m.Jump(Cond.NotEqual, slow);
        LoadArgument(value, nameArgument + 1, 0);
        a.Movl(t, Entry(12));
        a.Testl(t, t); m.Jump(Cond.Equal, fits);
        a.Cmpl(t, StoreEntry.kSmi); m.Jump(Cond.Equal, smi);
        a.Testl(value, 1); m.Jump(Cond.NotZero, slow);
        a.Testl(value, value); m.Jump(Cond.Equal, slow);
        a.Cmpl(t, StoreEntry.kHeapObject); m.Jump(Cond.NotEqual, map);
        a.Movzxwl(t, Heap(value, 2)); a.Cmpl(t, (int)InstanceType.HeapNumberType); m.Jump(Cond.Equal, slow);
        m.Jump(fits);
        m.Bind(map);
        a.Movzxwl(t, Heap(value, 2)); a.Cmpl(t, (int)InstanceTypeChecks.FirstJSReceiver); m.Jump(Cond.Below, slow);
        a.Movl(t, Heap(value, Layout.JSReceiver_Map)); a.Cmpl(t, Entry(12)); m.Jump(Cond.NotEqual, slow);
        m.Jump(fits);
        m.Bind(smi);
        a.Testl(value, 1); m.Jump(Cond.Zero, slow);
        m.Bind(fits);
        a.Movl(t, Entry(8));
        a.Testl(t, t); m.Jump(Cond.Equal, fields);
        a.Addl(t, o);
        a.Movl(Heap(t, 0), value);
        m.Bind(stored);
        a.Movl(t, Entry(16));
        a.Testl(t, t); m.Jump(Cond.Equal, same);
        a.Movl(Heap(o, Layout.JSReceiver_Map), t);
        m.Bind(same);
        a.Ret();
        m.Bind(fields);
        a.Pushq(Reg.rdx);
        a.Movl(Reg.rdx, Heap(o, Layout.JSObject__fields));
        a.Movl(t, Entry(20));
        a.Cmpl(t, Heap(Reg.rdx, 4)); m.Jump(Cond.AboveEqual, restore);
        a.Leal(Reg.rdx, new Operand(Reg.rdx, 8, t, ScaleFactor.times_4));
        a.Movl(Heap(Reg.rdx, 0), value);
        a.Popq(Reg.rdx);
        m.Jump(stored);
        m.Bind(restore);
        a.Popq(Reg.rdx);
        m.Bind(slow);
        m.Move(Masm.Arguments[0], Masm.Roots);
        a.Movq(Reg.r10, (long)helper);
        a.Jmp(Reg.r10);

        // KeyedStoreGeneric's EmitGenericElementStore: an element that is there, of an array or an ordinary object.
        if (keyed)
        {
            Label tagged = m.NewLabel(), bounded = m.NewLabel();
            m.Bind(element);
            a.Movl(t, name);
            a.Sarl(t, 1);
            a.Testl(o, 1); m.Jump(Cond.NotZero, slow);
            a.Testl(o, o); m.Jump(Cond.Equal, slow);
            LoadArgument(value, nameArgument + 1, 0);
            a.Pushq(Reg.rdx);
            a.Movzxwl(Reg.rdx, Heap(o, 2));
            a.Cmpl(Reg.rdx, (int)InstanceType.JSObjectType); m.Jump(Cond.Equal, bounded);
            a.Cmpl(Reg.rdx, (int)InstanceType.JSArrayType); m.Jump(Cond.NotEqual, restore);
            m.LoadHeapFloat(Masm.FloatScratch, (int)o, Layout.JSArray__length);
            m.FloatToInt((int)Reg.r10, Masm.FloatScratch);
            a.Cmpl(t, Reg.r10); m.Jump(Cond.AboveEqual, restore);
            m.Bind(bounded);
            a.Movl(Reg.rdx, Heap(o, Layout.JSReceiver_Map));
            a.Movzxbl(Reg.rdx, Heap(Reg.rdx, Layout.Map_BitField2));
            a.Shrl(Reg.rdx, 2);
            a.Cmpl(Reg.rdx, (int)ElementsKind.HOLEY_ELEMENTS); m.Jump(Cond.Above, restore);
            a.Cmpl(Reg.rdx, (int)ElementsKind.PACKED_ELEMENTS); m.Jump(Cond.AboveEqual, tagged);
            a.Testl(value, 1); m.Jump(Cond.Zero, restore);
            m.Bind(tagged);
            a.Movl(Reg.r10, Heap(o, Layout.JSObject_Elements));
            a.Movzxwl(Reg.rdx, Heap(Reg.r10, 0)); a.Cmpl(Reg.rdx, Layout.FixedArray__Type); m.Jump(Cond.NotEqual, restore);
            // (Copy-on-write arrays are marked in the hash field.)
            a.Cmpl(Heap(Reg.r10, 4), 0); m.Jump(Cond.NotEqual, restore);
            a.Movl(Reg.r10, Heap(Reg.r10, Layout.FixedArray__data));
            a.Cmpl(t, Heap(Reg.r10, 4)); m.Jump(Cond.AboveEqual, restore);
            a.Leaq(Reg.r10, new Operand(Reg.r10, 8, t, ScaleFactor.times_4));
            a.Cmpl(Heap(Reg.r10, 0), (int)JSValue.TheHole._v); m.Jump(Cond.Equal, restore);
            a.Movl(Heap(Reg.r10, 0), value);
            a.Popq(Reg.rdx);
            a.Ret();
        }
        return m.Finish();
    }

    public static nint CallAnyStub, CallFunctionStub, ForwardStub;
    internal static class Reg64 { public const int Rax = 0, Rcx = 1, Rdx = 2; }

    /// <summary>The cell of the function in the function's register, in the second scratch register; slow if it is no function or has none.</summary>
    static void LoadCell(Masm m, Label slow)
    {
        int f = Masm.CallFunction, t = Masm.Scratch;
        m.Test(f, 1); m.Jump(Cond.NotZero, slow);
        m.CompareImmediate(f, 0); m.Jump(Cond.Equal, slow);
        m.LoadHeap16(t, f, 0);
        m.CompareImmediate(t, Layout.JSFunction__Type); m.Jump(Cond.Below, slow);
        m.CompareImmediate(t, Layout.JSFunction__Last); m.Jump(Cond.Above, slow);
        m.LoadHeap(t, f, Layout.JSFunction_RawFeedbackCell);
        m.CompareImmediate(t, 0); m.Jump(Cond.Equal, slow);
        m.LoadHeap(t, t, Layout.FeedbackCell_Value);
        m.Test(t, 1); m.Jump(Cond.NotZero, slow);
        m.CompareImmediate(t, 0); m.Jump(Cond.Equal, slow);
        m.LoadHeap16(Masm.Scratch2, t, 0);
        m.CompareImmediate(Masm.Scratch2, Layout.FeedbackVector__Type); m.Jump(Cond.NotEqual, slow);
        m.A.Movq(Reg.r11, new Operand(Reg.r14, Layout.FeedbackVector_CallCell, Reg.r10, ScaleFactor.times_1));
        m.A.Testq(Reg.r11, Reg.r11); m.Jump(Cond.Equal, slow);
    }

    static void CheckReceiver(Masm m, int r, Label fail)
    {
        m.Test(r, 1); m.Jump(Cond.NotZero, fail);
        m.CompareImmediate(r, 0); m.Jump(Cond.Equal, fail);
        m.LoadHeap16(Masm.Scratch, r, 2);
        m.CompareImmediate(Masm.Scratch, (int)InstanceTypeChecks.FirstJSReceiver); m.Jump(Cond.Below, fail);
    }

    /// <summary>The receiver in memory, as the function of the cell wants it.</summary>
    static void ConvertReceiver(Masm m, int b, int offset, Label slow)
    {
        Label done = m.NewLabel(), check = m.NewLabel();
        m.CompareMemory(Masm.Scratch2, kCellSloppy, 0); m.Jump(Cond.Equal, done);
        m.Load(Reg64.Rax, b, offset);
        m.CompareImmediate(Reg64.Rax, 0); m.Jump(Cond.NotEqual, check);
        m.Load(Reg64.Rax, Masm.Scratch2, kCellProxy);
        m.Store64(b, offset, Reg64.Rax);
        m.Jump(done);
        m.Bind(check);
        CheckReceiver(m, Reg64.Rax, slow);
        m.Bind(done);
    }

    /// <summary>
    /// Calls the cell's code from a frame of the stub's own (an ArgumentsAdaptorFrame: it has no site, so stack
    /// walks see no function in it) with so many arguments (at least those at source, the receiver first).
    /// </summary>
    static void AdaptedCall(Masm m, int source, int count, int receiver = -1)
    {
        Label copy = m.NewLabel(), fill = m.NewLabel(), filled = m.NewLabel();
        m.Enter();
        m.MoveStack(MachineFrame.kFirstSlot + 8);
        for (int at = MachineFrame.kFunction; at > MachineFrame.kFirstSlot; at -= 8) m.StoreImmediate64(Masm.FramePointer, at, 0);
        // (The receiver too. An odd number of words, with the five above, keeps the stack aligned to 16 bytes.)
        m.Address(Reg64.Rax, count, 1);
        m.A.Orl(Reg.rax, 1);
        m.A.Shll(Reg.rax, 3);
        m.A.Subq(Reg.rsp, Reg.rax);
        // From the last one down: undefined for those that were not passed.
        m.Bind(fill);
        m.Compare(count, Masm.CallArgc); m.Jump(Cond.LessEqual, filled);
        m.A.Movq(new Operand(Reg.rsp, 0, (Reg)count, ScaleFactor.times_8), 0);
        m.AddImmediate64(count, -1);
        m.Jump(fill);
        m.Bind(filled);
        m.Bind(copy);
        m.A.Movq(Reg.rax, new Operand((Reg)source, 0, (Reg)count, ScaleFactor.times_8));
        m.A.Movq(new Operand(Reg.rsp, 0, (Reg)count, ScaleFactor.times_8), Reg.rax);
        m.A.Subl((Reg)count, 1);
        m.Jump(Cond.GreaterEqual, copy);
        if (receiver >= 0) m.Store64(Masm.StackPointer, 0, receiver);
        m.A.Call(new Operand(Reg.r11, 0));
        m.Leave();
    }

    /// <summary>
    /// Calls anything with the arguments on the stack (Builtins::Call): the callee in the function's register. Or
    /// f.call(receiver, ...): then rdx has the function call itself, for an f that is no function.
    /// </summary>
    static nint GenerateCallAny(bool windows, bool viaCall)
    {
        var m = new Masm();
        {
            Label slow = m.NewLabel(), adapt = m.NewLabel();
            LoadCell(m, slow);
            ConvertReceiver(m, Masm.StackPointer, 8, slow);
            m.Load(Masm.Scratch, Masm.Scratch2, kCellFormal);
            m.Compare(Masm.Scratch, Masm.CallArgc);
            m.Jump(Cond.Greater, adapt);
            m.A.Jmp(new Operand(Reg.r11, 0));
            m.Bind(adapt);
            // (Fewer arguments than parameters: they move to a frame of the stub's.)
            m.Address(Reg64.Rcx, Masm.StackPointer, 8);
            AdaptedCall(m, Reg64.Rcx, Masm.Scratch);
            m.Bind(slow);
            m.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer);
            m.Address(Masm.Scratch, Masm.StackPointer, 8);
            int space = Masm.ShadowSpace + 8 + (windows && viaCall ? 16 : 0);
            m.MoveStack(-space);
            if (viaCall) { if (windows) m.Store64(Masm.StackPointer, 32, Reg64.Rdx); else m.Move(Masm.Arguments[4], Reg64.Rdx); }
            m.Move(Masm.Scratch2, Masm.CallArgc);
            m.Move(Masm.Arguments[1], Masm.CallFunction);
            m.Move(Masm.Arguments[2], Masm.Scratch2);
            m.Move(Masm.Arguments[3], Masm.Scratch);
            m.Move(Masm.Arguments[0], Masm.Roots);
            m.Call(viaCall ? (nint)(delegate* unmanaged<MachineIsolate*, uint, int, ulong*, uint, uint>)&CallFunctionSlow
                : (nint)(delegate* unmanaged<MachineIsolate*, uint, int, ulong*, uint>)&CallAnySlow);
            m.MoveStack(space);
            m.A.Ret();
        }
        return m.Finish();
    }

    static void GenerateStubs()
    {
        bool windows = Masm.Windows;

        // uint entry(code, function, argc, args, count, m)
        Assembler a = Assembler.Create();
        var arm = a as V8Sharp.Codegen.Arm64.Assembler;
        int saved = windows ? 56 : 40, floats = windows ? 160 : 0;
        if (arm is not null) arm.EnterFromCSharp();
        else
        {
            a.Pushq(Reg.rbp); a.Movq(Reg.rbp, Reg.rsp);
            a.Pushq(Reg.rbx); a.Pushq(Reg.r12); a.Pushq(Reg.r13); a.Pushq(Reg.r14); a.Pushq(Reg.r15);
            if (windows) { a.Pushq(Reg.rdi); a.Pushq(Reg.rsi); }
            a.Subq(Reg.rsp, floats + 8);
        }
        for (int i = 0; i < floats / 16; i++) a.Movsd(new Operand(Reg.rsp, 8 * i), (XMMRegister)(6 + i));
        Reg code = Reg.r10, function = Reg.r11, count = Reg.r12, args = Reg.rbx;
        if (windows)
        {
            a.Movq(code, Reg.rcx); a.Movl(function, Reg.rdx); a.Movl(Reg.rsi, Reg.r8); a.Movq(args, Reg.r9);
            a.Movl(count, new Operand(Reg.rbp, 48)); a.Movq(Reg.r13, new Operand(Reg.rbp, 56));
        }
        else
        {
            a.Movq(code, (Reg)Masm.Arguments[0]); a.Movl(function, Reg.rsi); a.Movl(Reg.rsi, Reg.rdx); a.Movq(args, Reg.rcx);
            a.Movl(count, Reg.r8); a.Movq(Reg.r13, Reg.r9);
        }
        a.Movq(Reg.r14, (long)Ref.s_base);
        a.Movq(Reg.rax, new Operand(Reg.r13, MachineIsolate.kSegment));
        a.Movq(new Operand(Reg.rax, 0), Reg.rbp);
        a.Leaq(Reg.rax, new Operand(count, 1));
        a.Andl(Reg.rax, -2);
        a.Shll(Reg.rax, 3);
        a.Subq(Reg.rsp, Reg.rax);
        Label copy = a.NewLabel();
        a.Bind(copy);
        a.Movq(Reg.rax, new Operand(args, -8, count, ScaleFactor.times_8));
        a.Movq(new Operand(Reg.rsp, -8, count, ScaleFactor.times_8), Reg.rax);
        a.Subl(count, 1);
        a.J(Condition.not_equal, copy);
        a.Movl(Reg.rdi, function);
        a.Call(code);
        if (arm is not null) arm.LeaveToCSharp();
        else
        {
            a.Leaq(Reg.rsp, new Operand(Reg.rbp, -saved - floats - 8));
            for (int i = 0; i < floats / 16; i++) a.Movsd((XMMRegister)(6 + i), new Operand(Reg.rsp, 8 * i));
            a.Addq(Reg.rsp, floats + 8);
            if (windows) { a.Popq(Reg.rsi); a.Popq(Reg.rdi); }
            a.Popq(Reg.r15); a.Popq(Reg.r14); a.Popq(Reg.r13); a.Popq(Reg.r12); a.Popq(Reg.rbx); a.Popq(Reg.rbp);
            a.Ret();
        }
        nint entry = ExecutableMemory.Add(a.Code);

        // The exit's number is in the scratch register.
        var m = new Masm();
        int space = Masm.ShadowSpace + 8 * 32 + 8;
        m.MoveStack(-space);
        for (int r = 0; r < 32; r++) m.Store64(Masm.StackPointer, Masm.ShadowSpace + 8 * r, r);
        m.Move(Masm.Arguments[1], Masm.Scratch);
        m.Address(Masm.Arguments[2], Masm.StackPointer, Masm.ShadowSpace);
        m.Move(Masm.Arguments[3], Masm.FramePointer);
        m.Move(Masm.Arguments[0], Masm.Roots);
        m.Call((nint)(delegate* unmanaged<MachineIsolate*, int, ulong*, ulong*, uint>)&Deoptimize);
        m.MoveStack(space);
        m.A.Ret();
        DeoptStub = m.Finish();

        // The callee's frame is this stub's, without a function of its own.
        m = new Masm();
        m.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer);
        m.Address(Masm.Scratch, Masm.StackPointer, 8);
        space = Masm.ShadowSpace + 8;
        m.MoveStack(-space);
        m.Move(Masm.Scratch2, Masm.CallArgc);
        m.Move(Masm.Arguments[1], Masm.CallFunction);
        m.Move(Masm.Arguments[2], Masm.Scratch2);
        m.Move(Masm.Arguments[3], Masm.Scratch);
        m.Move(Masm.Arguments[0], Masm.Roots);
        m.Call((nint)(delegate* unmanaged<MachineIsolate*, uint, int, ulong*, uint>)&CallGeneric);
        m.MoveStack(space);
        m.A.Ret();
        s_genericCall = m.Finish();
        CallAnyStub = GenerateCallAny(windows, viaCall: false);
        CallFunctionStub = GenerateCallAny(windows, viaCall: true);

        // f.apply(receiver, arguments) with the caller's own arguments; the receiver is where the argument count goes (Builtins::CallForwardVarargs).
        m = new Masm();
        {
            Label slow = m.NewLabel(), enough = m.NewLabel();
            m.Move(Reg64.Rdx, Masm.CallArgc);
            m.Load(Masm.CallArgc, Masm.FramePointer, MachineFrame.kArgc);
            m.A.Andl(Reg.rsi, int.MaxValue);
            m.CompareImmediate(Masm.CallArgc, 200);
            m.Jump(Cond.Greater, slow);
            LoadCell(m, slow);
            m.CompareMemory(Masm.Scratch2, kCellSloppy, 0);
            Label converted = m.NewLabel();
            m.Jump(Cond.Equal, converted);
            CheckReceiver(m, Reg64.Rdx, slow);
            m.Bind(converted);
            m.Load(Masm.Scratch, Masm.Scratch2, kCellFormal);
            m.Compare(Masm.Scratch, Masm.CallArgc);
            m.Jump(Cond.Greater, enough);
            m.Move(Masm.Scratch, Masm.CallArgc);
            m.Bind(enough);
            m.Address(Reg64.Rcx, Masm.FramePointer, 16);
            AdaptedCall(m, Reg64.Rcx, Masm.Scratch, Reg64.Rdx);
            m.Bind(slow);
            m.Store64(Masm.Roots, MachineIsolate.kTop, Masm.FramePointer);
            space = Masm.ShadowSpace + 8 + (windows ? 16 : 0);
            m.MoveStack(-space);
            if (windows) m.StoreImmediate64(Masm.StackPointer, 32, 0);
            m.Move(Masm.Scratch, Reg64.Rdx);
            m.Move(Masm.Arguments[2], Masm.CallFunction);
            m.Move(Masm.Arguments[3], Masm.Scratch);
            m.Address(Masm.Arguments[1], Masm.FramePointer, 0);
            if (!windows) m.Immediate(Masm.Arguments[4], 0);
            m.Move(Masm.Arguments[0], Masm.Roots);
            m.Call(ForwardArgumentsStub.Address);
            m.MoveStack(space);
            m.A.Ret();
        }
        ForwardStub = m.Finish();
        if (CallAnyStub == 0 || CallFunctionStub == 0 || ForwardStub == 0 || entry == 0 || DeoptStub == 0 || s_genericCall == 0) throw new InvalidOperationException("no executable memory");
        Volatile.Write(ref s_entry, entry);
    }
}
