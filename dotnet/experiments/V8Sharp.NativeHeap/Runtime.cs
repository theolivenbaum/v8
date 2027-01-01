// Functions, type feedback, the slow paths of property access and the few
// built-ins the test programs call.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Interpreter;
using JSValue = V8Sharp.Objects.JSValue;
using Shared = V8Sharp.Objects.SharedFunctionInfo;
using BytecodeAnalysis = V8Sharp.Maglev.BytecodeAnalysis;

namespace V8Sharp.NativeHeap;

sealed class JsError(string message) : Exception(message);

enum Builtin { None, FunctionCall, CharCodeAt, Slice, Push, Pop, FromCharCode, ParseFloat }

[Flags] enum Kind { None = 0, Smi = 1, Number = 2, Internalized = 4, String = 8, Receiver = 16, Oddball = 32, OutOfBounds = 64, NotSmiResult = 128 }

sealed class Feedback
{
    public readonly List<uint> Maps = [];
    public bool Megamorphic;
    public Kind Kind;
    public FunctionInfo? Target;
    public bool TargetsDiffer;
    public MapInfo? Shape;                                    // the map of a literal or of the objects a constructor makes
    public void AddMap(uint v)
    {
        uint map = Num.IsSmi(v) ? 0 : Heap.At(v, 0);
        if (Maps.Contains(map) || Megamorphic) return;
        if (Maps.Count == 4) { Megamorphic = true; return; }
        Maps.Add(map);
    }
    public void AddKind(uint v) => Kind |= KindOf(v);
    public static Kind KindOf(uint v) => Num.IsSmi(v) ? Kind.Smi : Map.Type(v) switch
    {
        InstanceType.HeapNumber => Kind.Number,
        InstanceType.OneByteInternalized or InstanceType.TwoByteInternalized => Kind.Internalized,
        InstanceType.OneByteString or InstanceType.TwoByteString => Kind.String,
        InstanceType.Oddball => Kind.Oddball,
        _ => Kind.Receiver,
    };
}

/// <summary>A decoded bytecode: registers are indices into the frame.</summary>
struct Insn { public Bytecode Op; public int A, B, C, D, Target, Offset; public List<(int Case, int Target)>? Table; }

/// <summary>A function: its bytecode (from V8Sharp's compiler), feedback and code.</summary>
sealed unsafe class FunctionInfo
{
    public static readonly List<FunctionInfo> All = [];
    public static Isolate Isolate = null!;
    public readonly int Id;
    public readonly string Name;
    public readonly Builtin Builtin;
    public readonly Shared? Shared;
    public int Params = 1, Locals, NewTarget = -1;          // Params counts the receiver
    public Insn[] Code = [];
    public object?[] Constants = [];
    public uint* Values;                                    // the constants as values, permanent
    public Feedback?[] Feedback = [];
    public BytecodeArray Bytecodes = null!;
    public BytecodeAnalysis Analysis = null!;
    public int[] IndexOf = [];
    public int Closures, Budget, Deopts;
    public bool DontOptimize;
    public readonly HashSet<int> BadPhis = [];              // loop phis that turned out not to be integers: (header << 8 | register)
    public uint ClosureCell;                                // holds the first closure, for specialization while it is the only one
    public CompiledCode? Compiled;

    // A frame: parameters, registers, context, closure, accumulator.
    public int Context => Params + Locals;
    public int Closure => Context + 1;
    public int Acc => Context + 2;
    public int FrameSize => Context + 3;

    public FunctionInfo(string name, Builtin builtin, int parameters) { Id = Add(); Name = name; Builtin = builtin; Params = parameters; Jit.Register(this); }

    int Add() { All.Add(this); if (All.Count > Roots.kMaxFunctions) throw new InvalidOperationException("too many functions"); return All.Count - 1; }

    static readonly Dictionary<Shared, FunctionInfo> s_byShared = [];
    public static FunctionInfo For(Shared shared) => s_byShared.TryGetValue(shared, out var f) ? f : s_byShared[shared] = new FunctionInfo(shared);

    FunctionInfo(Shared shared)
    {
        Id = Add();
        Shared = shared;
        Name = shared.Name().ToString();
        V8Sharp.Codegen.Compiler.Compile(Isolate, shared);
        Params = ((BytecodeArray)shared.FunctionData!).ParameterCount;
        Jit.Register(this);
    }

    public void Prepare()
    {
        if (Code.Length > 0 || Builtin != Builtin.None) return;
        Bytecodes = (BytecodeArray)Shared!.FunctionData!;
        Locals = Bytecodes.RegisterCount;
        JSValue[] pool = Bytecodes.ConstantPoolValues ?? InterpreterRuntime.MaterializeConstantPool(Isolate, Bytecodes);
        Analysis = new BytecodeAnalysis(Bytecodes, pool);
        Constants = new object?[pool.Length];
        uint values = Heap.AllocPermanent(FixedArrays.kHeader + 4 * pool.Length);
        Heap.At(values, 0) = Map.FixedArray; Heap.At(values, 4) = (uint)pool.Length << 1;
        Values = (uint*)(Heap.Address(values) + FixedArrays.kHeader);
        new Span<uint>(Values, pool.Length).Fill(Odd.Undefined);
        for (int i = 0; i < pool.Length; i++)
        {
            Constants[i] = pool[i].IsNumber ? pool[i].Number : pool[i]._obj;
            if (pool[i].IsNumber) { uint n = Num.From(pool[i].Number); Heap.Store(values, FixedArrays.kHeader + 4 * i, n); }
            else if (pool[i].IsString) Values[i] = Str.Intern(pool[i].Object.ToString()!);
        }
        if (Bytecodes.IncomingNewTargetOrGeneratorRegister is { IsValid: true } nt) NewTarget = Params + nt.Index;
        var code = new List<Insn>();
        IndexOf = new int[Bytecodes.Length + 1];
        for (var it = new BytecodeArrayIterator(Bytecodes); !it.Done(); it.Advance())
        {
            Bytecode op = it.CurrentBytecode();
            var insn = new Insn { Op = op, Offset = it.CurrentOffset(), Target = -1 };
            IndexOf[insn.Offset] = code.Count;
            if (op is >= Bytecode.Star15 and <= Bytecode.Star0) { insn.Op = Bytecode.Star; insn.A = Frame(it.GetStarTargetRegister()); code.Add(insn); continue; }
            int n = 0;
            ReadOnlySpan<OperandType> types = V8Sharp.Interpreter.Bytecodes.GetOperandTypes(op);
            for (int i = 0; i < types.Length; i++)
            {
                int v;
                switch (types[i])
                {
                    case OperandType.Reg or OperandType.RegOut or OperandType.RegInOut: v = Frame(it.GetRegisterOperand(i)); break;
                    case OperandType.RegList: v = it.GetRegisterListOperand(i) is { RegisterCount: > 0 } l ? Frame(l[0]) : 0; break;
                    case OperandType.RegCount: v = (int)it.GetRegisterCountOperand(i); break;
                    case OperandType.Imm: v = it.GetImmediateOperand(i); break;
                    case OperandType.UImm: v = (int)it.GetUnsignedImmediateOperand(i); break;
                    case OperandType.ConstantPoolIndex: v = (int)it.GetConstantPoolIndexOperand(i); break;
                    case OperandType.ContextSlot: v = (int)it.GetContextSlotOperand(i); break;
                    case OperandType.Flag8: v = (int)it.GetFlag8Operand(i); break;
                    case OperandType.RuntimeId: v = (int)it.GetRuntimeIdOperand(i); break;
                    default: continue;
                }
                switch (n++) { case 0: insn.A = v; break; case 1: insn.B = v; break; case 2: insn.C = v; break; default: insn.D = v; break; }
            }
            if (V8Sharp.Interpreter.Bytecodes.IsJump(op)) insn.Target = BytecodeAnalysis.JumpTargetOffset(it, pool);
            if (op == Bytecode.SwitchOnSmiNoFeedback) insn.Table = BytecodeAnalysis.JumpTableTargets(it, pool);
            code.Add(insn);
        }
        Code = code.ToArray();
        for (int i = 0; i < Code.Length; i++)
        {
            if (Code[i].Target >= 0) Code[i].Target = IndexOf[Code[i].Target];
            if (Code[i].Table is { } t) Code[i].Table = t.Select(e => (e.Case, IndexOf[e.Target])).ToList()!;
        }
        Feedback = new Feedback?[Code.Length];
    }

    int Frame(Register r) => r.IsParameter ? r.ToParameterIndex() : r.IsCurrentContext ? Context : r.IsFunctionClosure ? Closure : Params + r.Index;

    public Feedback Slot(int pc) => Feedback[pc] ??= new Feedback();
}

/// <summary>A global variable: {map, value} in permanent memory (V8's PropertyCell).</summary>
sealed class GlobalCell { public uint Cell; public int Writes; public bool Folded; }

/// <summary>src/ic/stub-cache.h: (map, name) to a field offset; negative in the properties array, 0 for an absent property.</summary>
static unsafe class StubCache
{
    struct Entry { public uint Map, Name; public int Offset; }
    const int kSize = 4096;
    static readonly Entry* s_entries = (Entry*)NativeMemory.AllocZeroed(kSize, (nuint)sizeof(Entry));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] static Entry* At(uint map, uint name) => s_entries + ((map >> 4 ^ name >> 2) & kSize - 1);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryGet(uint map, uint name, out int offset) { Entry* e = At(map, name); offset = e->Offset; return e->Map == map && e->Name == name; }
    public static void Set(uint map, uint name, int offset) { Entry* e = At(map, name); e->Map = map; e->Name = name; e->Offset = offset; }
    public static void Clear() => NativeMemory.Clear(s_entries, (nuint)(kSize * sizeof(Entry)));
}

static unsafe class Runtime
{
    public static readonly Dictionary<uint, GlobalCell> Globals = [];
    static uint s_length, s_prototype;

    public static void Init()
    {
        Map.New(InstanceType.Map, Map.kSize, 0);
        Map.OddballMap = Map.New(InstanceType.Oddball, 8, 0);
        Map.OneWordFiller = Map.New(InstanceType.Filler, 4, 0);
        Map.FreeSpace = Map.New(InstanceType.FreeSpace, 0, 0);
        Map.HeapNumber = Map.New(InstanceType.HeapNumber, Num.kSize, 0);
        Map.OneByte = Map.New(InstanceType.OneByteString, 0, 0); Map.TwoByte = Map.New(InstanceType.TwoByteString, 0, 0);
        Map.OneByteInt = Map.New(InstanceType.OneByteInternalized, 0, 0); Map.TwoByteInt = Map.New(InstanceType.TwoByteInternalized, 0, 0);
        Map.FixedArray = Map.New(InstanceType.FixedArray, 0, 0);
        Map.Cell = Map.New(InstanceType.Cell, 8, 0);
        static uint Oddball() { uint o = Heap.AllocPermanent(8); Heap.At(o, 0) = Map.OddballMap; Heap.At(o, 4) = 0; return o; }
        Odd.Hole = Oddball(); Odd.True = Oddball();
        Odd.Undefined = Oddball(); Odd.Null = Oddball(); Odd.False = Oddball();        // then the empty string: one range check finds the falsy constants
        Roots2.EmptyString = Heap.AllocPermanent(Str.kChars);
        Heap.At(Roots2.EmptyString, 0) = Map.OneByteInt; Heap.At(Roots2.EmptyString, Str.kHash) = 0; Heap.At(Roots2.EmptyString, Str.kLength) = 0;
        Str.Internalize(Roots2.EmptyString);
        Roots2.EmptyArray = Heap.AllocPermanent(FixedArrays.kHeader);
        Heap.At(Roots2.EmptyArray, 0) = Map.FixedArray; Heap.At(Roots2.EmptyArray, 4) = 0;
        s_length = Str.Intern("length"); s_prototype = Str.Intern("prototype");
        uint NewProto() => Permanent(JSObj.New(NewMap(Roots2.ObjectPrototype, 12)));
        Roots2.ObjectPrototype = NewProto(); Roots2.FunctionPrototype = NewProto(); Roots2.ArrayPrototype = NewProto(); Roots2.StringPrototype = NewProto();
        Map.Array = Map.New(InstanceType.JSArray, JSObj.kArraySize, Roots2.ArrayPrototype, 0, JSObj.kArraySize);
        Map.Function = Map.New(InstanceType.JSFunction, JSObj.kFunctionSize, Roots2.FunctionPrototype, 0, JSObj.kFunctionSize);
        void Method(uint o, string name, Builtin b, int n) => SetNamed(o, Str.Intern(name), Permanent(JSObj.NewFunction(new FunctionInfo(name, b, n), Odd.Undefined, Map.Function)));
        Method(Roots2.FunctionPrototype, "call", Builtin.FunctionCall, 2);
        Method(Roots2.StringPrototype, "charCodeAt", Builtin.CharCodeAt, 2); Method(Roots2.StringPrototype, "slice", Builtin.Slice, 3);
        Method(Roots2.ArrayPrototype, "push", Builtin.Push, 2); Method(Roots2.ArrayPrototype, "pop", Builtin.Pop, 1);
        uint global = Permanent(JSObj.New(NewMap(Roots2.ObjectPrototype, 8)));
        DeclareGlobal(Str.Intern("globalThis"), global);
        DeclareGlobal(Str.Intern("Infinity"), Num.Box(double.PositiveInfinity));
        DeclareGlobal(Str.Intern("parseFloat"), Permanent(JSObj.NewFunction(new FunctionInfo("parseFloat", Builtin.ParseFloat, 2), Odd.Undefined, Map.Function)));
        uint str = Permanent(JSObj.New(NewMap(Roots2.ObjectPrototype, 4)));
        Method(str, "fromCharCode", Builtin.FromCharCode, 2);
        DeclareGlobal(Str.Intern("String"), str);
    }

    /// <summary>Keeps an object alive for good; a collection then makes its address final.</summary>
    static uint Permanent(uint v)
    {
        uint cell = Heap.AllocPermanent(8);
        Heap.At(cell, 0) = Map.Cell; Heap.Store(cell, 4, v);
        if (Heap.IsYoung(v)) { v = 0; Heap.Collect(promotePinned: true); }
        return Heap.At(cell, 4);
    }

    public static MapInfo NewMap(uint prototype, int inObject) =>
        Map.InfoOf(Map.New(InstanceType.JSObject, JSObj.kHeader + 4 * inObject, prototype, inObject, JSObj.kHeader));

    public static GlobalCell DeclareGlobal(uint name, uint value)
    {
        if (!Globals.TryGetValue(name, out GlobalCell? c))
        {
            Globals[name] = c = new GlobalCell { Cell = Heap.AllocPermanent(8) };
            Heap.At(c.Cell, 0) = Map.Cell; Heap.At(c.Cell, 4) = Odd.Undefined;
        }
        Heap.Store(c.Cell, 4, value);
        return c;
    }

    public static void StoreGlobal(uint name, uint value)
    {
        GlobalCell c = Globals.TryGetValue(name, out var g) ? g : DeclareGlobal(name, Odd.Undefined);
        c.Writes++;
        if (c.Folded) { c.Folded = false; Jit.InvalidateAll("global " + Str.ToString(name)); }
        Heap.Store(c.Cell, 4, value);
    }

    public static uint LoadGlobal(uint name) => Globals.TryGetValue(name, out var c) ? Heap.At(c.Cell, 4) : throw new JsError($"ReferenceError: {Str.ToString(name)} is not defined");

    // ---- Properties ----------------------------------------------------------------------------------------------

    public static uint ReadField(uint o, MapInfo m, int index) =>
        index < m.InObject ? Heap.At(o, m.Header + 4 * index) : Heap.At(Heap.At(o, JSObj.kProperties), FixedArrays.kHeader + 4 * (index - m.InObject));

    public static uint GetNamed(uint receiver, uint name)
    {
        if (!Num.IsSmi(receiver) && StubCache.TryGet(Heap.At(receiver, 0), name, out int offset)) return offset == 0 ? Odd.Undefined : Heap.At(offset > 0 ? receiver : Heap.At(receiver, JSObj.kProperties), Math.Abs(offset));
        uint holder = receiver;
        if (Num.IsSmi(receiver)) throw new JsError("property of a number");
        switch (Map.Type(receiver))
        {
            case InstanceType.Oddball: throw new JsError($"TypeError: Cannot read properties of {Describe(receiver)} (reading '{Str.ToString(name)}')");
            case >= InstanceType.OneByteString and <= InstanceType.TwoByteInternalized:
                if (name == s_length) return Heap.At(receiver, Str.kLength);
                holder = Roots2.StringPrototype; break;
            case InstanceType.JSArray when name == s_length: return Heap.At(receiver, JSObj.kArrayLength);
            case InstanceType.JSFunction when name == s_prototype: return PrototypeOf(receiver);
        }
        while (holder != 0)
        {
            MapInfo m = Map.InfoOf(Heap.At(holder, 0));
            int i = m.Find(name);
            if (i >= 0)
            {
                if (holder == receiver) StubCache.Set(m.Map, name, i < m.InObject ? m.Header + 4 * i : -(FixedArrays.kHeader + 4 * (i - m.InObject)));
                return ReadField(holder, m, i);
            }
            holder = m.Prototype;
        }
        // Nowhere on the chain: true while the prototypes do not change, which Folded watches.
        for (uint p = Map.InfoOf(Heap.At(receiver, 0)).Prototype; p != 0;) { MapInfo m = Map.InfoOf(Heap.At(p, 0)); m.Folded = true; p = m.Prototype; }
        if (Map.Type(receiver) >= InstanceType.JSObject) StubCache.Set(Heap.At(receiver, 0), name, 0);
        return Odd.Undefined;
    }

    /// <summary>JSFunction's prototype, made on first use.</summary>
    public static uint PrototypeOf(uint function)
    {
        uint p = Heap.At(function, JSObj.kPrototypeOrMap);
        if (p == Odd.Hole) { p = JSObj.New(NewMap(Roots2.ObjectPrototype, 4)); Heap.Store(function, JSObj.kPrototypeOrMap, p); return p; }
        return Map.IsMap(Heap.At(p, 0)) && Map.Type(p) == InstanceType.Map ? Map.InfoOf(p).Prototype : p;
    }

    public static MapInfo InitialMap(uint function)
    {
        uint p = Heap.At(function, JSObj.kPrototypeOrMap);
        if (p != Odd.Hole && Map.Type(p) == InstanceType.Map) return Map.InfoOf(p);
        FunctionInfo f = Function(function);
        int expected = f.Shared!.ExpectedNofProperties;
        MapInfo m = NewMap(PrototypeOf(function), Math.Min(expected + 8, 250));
        Heap.Store(function, JSObj.kPrototypeOrMap, m.Map);
        return m;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FunctionInfo Function(uint f) => FunctionInfo.All[(int)Heap.At(f, JSObj.kFunctionId) >> 1];

    public static void SetNamed(uint o, uint name, uint value)
    {
        if (Num.IsSmi(o) || Map.Type(o) < InstanceType.JSObject) throw new JsError("TypeError: Cannot set properties of " + Describe(o));
        MapInfo m = Map.InfoOf(Heap.At(o, 0));
        if (m.Folded) { m.Folded = false; StubCache.Clear(); Jit.InvalidateAll("prototype"); }
        int i = m.Find(name);
        if (i < 0)
        {
            i = m.Count;
            m = m.With(name);
            if (i >= m.InObject && (Num.IsSmi(Heap.At(o, JSObj.kProperties)) || FixedArrays.Length(Heap.At(o, JSObj.kProperties)) <= i - m.InObject))
                GrowProperties(o, i - m.InObject);
            Heap.At(o, 0) = m.Map;
        }
        if (i < m.InObject) Heap.Store(o, m.Header + 4 * i, value);
        else Heap.Store(Heap.At(o, JSObj.kProperties), FixedArrays.kHeader + 4 * (i - m.InObject), value);
    }

    public static void GrowProperties(uint o, int index)
    {
        uint p = Heap.At(o, JSObj.kProperties);
        p = Num.IsSmi(p) ? FixedArrays.New(3, Odd.Undefined) : FixedArrays.Grow(p, index + 3);
        Heap.Store(o, JSObj.kProperties, p);
    }

    public static uint GetKeyed(uint o, uint key)
    {
        if (Num.IsSmi(key) && !Num.IsSmi(o))
        {
            int i = Num.ToInt(key);
            if (Map.Type(o) == InstanceType.JSArray)
            {
                if ((uint)i >= Heap.At(o, JSObj.kArrayLength) >> 1) return Odd.Undefined;
                uint v = Heap.At(Heap.At(o, JSObj.kElements), FixedArrays.kHeader + 4 * i);
                return v == Odd.Hole ? Odd.Undefined : v;
            }
            throw new JsError("keyed read of " + Describe(o));
        }
        if (!Str.Is(key)) throw new JsError("key " + Describe(key));
        uint name = Str.Internalize(key, add: false);
        return name == 0 ? Odd.Undefined : GetNamed(o, name);
    }

    public static void SetKeyed(uint o, uint key, uint value)
    {
        if (!Num.IsSmi(key)) { SetNamed(o, Str.Internalize(key), value); return; }
        int i = Num.ToInt(key), length = (int)Heap.At(o, JSObj.kArrayLength) >> 1;
        if (Map.Type(o) != InstanceType.JSArray || (uint)i > (uint)length) throw new JsError("keyed write");
        if (i == length) { Push(o, value); return; }
        Heap.Store(Heap.At(o, JSObj.kElements), FixedArrays.kHeader + 4 * i, value);
    }

    public static uint Push(uint a, uint value)
    {
        uint e = Heap.At(a, JSObj.kElements);
        int n = (int)Heap.At(a, JSObj.kArrayLength) >> 1, capacity = FixedArrays.Length(e);
        if (n >= capacity) { e = FixedArrays.Grow(e, n + 1 + (n + 1 >> 1) + 16); Heap.Store(a, JSObj.kElements, e); }   // JSObject::NewElementsCapacity
        Heap.Store(e, FixedArrays.kHeader + 4 * n, value);
        return Heap.At(a, JSObj.kArrayLength) = (uint)(n + 1) << 1;
    }

    static uint Pop(uint a)
    {
        int n = (int)Heap.At(a, JSObj.kArrayLength) >> 1;
        if (n == 0) return Odd.Undefined;
        ref uint slot = ref Heap.At(Heap.At(a, JSObj.kElements), FixedArrays.kHeader + 4 * (n - 1));
        uint v = slot;
        slot = Odd.Hole;
        Heap.At(a, JSObj.kArrayLength) = (uint)(n - 1) << 1;
        return v;
    }

    // ---- Operators -----------------------------------------------------------------------------------------------

    public static bool ToBoolean(uint v)
    {
        if (Num.IsSmi(v)) return v != 0;
        if (v == Odd.False || v == Odd.Undefined || v == Odd.Null || v == Roots2.EmptyString) return false;
        return Map.Type(v) switch
        {
            InstanceType.HeapNumber => Num.Value(v) is var d && d != 0 && !double.IsNaN(d),
            InstanceType.OneByteString or InstanceType.TwoByteString => Str.Length(v) != 0,
            _ => true,
        };
    }

    public static bool StrictEquals(uint a, uint b)
    {
        if (Num.IsNumber(a) && Num.IsNumber(b)) return Num.Value(a) == Num.Value(b);
        return a == b || (Str.Is(a) && Str.Is(b) && Str.Equals(a, b));
    }

    public static bool LooseEquals(uint a, uint b)
    {
        bool na = a == Odd.Undefined || a == Odd.Null, nb = b == Odd.Undefined || b == Odd.Null;
        if (na || nb) return na && nb;
        Kind ka = Feedback.KindOf(a), kb = Feedback.KindOf(b);
        if (ka == kb || (ka | kb) is (Kind.Smi | Kind.Number) or (Kind.String | Kind.Internalized)) return StrictEquals(a, b);
        throw new JsError($"== of {Describe(a)} and {Describe(b)}");
    }

    public static bool TypeOfIs(uint v, TestTypeOfFlags.LiteralFlag type) => type switch
    {
        TestTypeOfFlags.LiteralFlag.Number => Num.IsNumber(v),
        TestTypeOfFlags.LiteralFlag.String => Str.Is(v),
        TestTypeOfFlags.LiteralFlag.Boolean => v == Odd.True || v == Odd.False,
        TestTypeOfFlags.LiteralFlag.Undefined => v == Odd.Undefined,
        TestTypeOfFlags.LiteralFlag.Function => !Num.IsSmi(v) && Map.Type(v) == InstanceType.JSFunction,
        TestTypeOfFlags.LiteralFlag.Object => v == Odd.Null || (!Num.IsSmi(v) && Map.Type(v) is InstanceType.JSObject or InstanceType.JSArray),
        _ => false,
    };

    public static uint Add(uint a, uint b)
    {
        if (Num.IsNumber(a) && Num.IsNumber(b)) return Num.From(Num.Value(a) + Num.Value(b));
        return Str.Concat(ToStr(a), ToStr(b));
    }

    static uint ToStr(uint v) => Str.Is(v) ? v : Str.From(Describe(v));
    public static double ToNumber(uint v) => Num.IsNumber(v) ? Num.Value(v) : v == Odd.Undefined ? double.NaN : v == Odd.Null || v == Odd.False ? 0 : v == Odd.True ? 1 : throw new JsError("ToNumber " + Describe(v));
    public static int ToInt32(uint v) => Num.IsSmi(v) ? Num.ToInt(v) : ToInt32(ToNumber(v));
    public static int ToInt32(double d) => Math.Abs(d) < 9.2e18 ? (int)(long)d : double.IsFinite(d) ? (int)(uint)(long)(Math.Truncate(d) % 4294967296.0) : 0;

    public static string Describe(uint v)
    {
        if (Num.IsNumber(v)) return Num.Value(v).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Str.Is(v)) return Str.ToString(v);
        return v == Odd.Undefined ? "undefined" : v == Odd.Null ? "null" : v == Odd.True ? "true" : v == Odd.False ? "false" : "[object " + Map.Type(v) + "]";
    }

    // ---- Calls ---------------------------------------------------------------------------------------------------

    /// <summary>Calls a function; args[0] is the receiver. The arguments are on the interpreter's stack.</summary>
    public static uint Call(uint function, uint* args, int argc)
    {
        if (Num.IsSmi(function) || Map.Type(function) != InstanceType.JSFunction) throw new JsError("TypeError: " + Describe(function) + " is not a function");
        FunctionInfo f = Function(function);
        if (f.Builtin != Builtin.None) return CallBuiltin(f.Builtin, args, argc);
        if (Jit.Enabled && Jit.ShouldRun(f, function)) return Jit.Enter(f, function, args, argc);
        return Interpreter.Run(f, function, args, argc, 0);
    }

    public static uint Construct(uint function, uint* args, int argc)
    {
        MapInfo map = InitialMap(function);
        if (map.Constructions < 7 && ++map.Constructions == 7) map.ShrinkTo(Math.Min(map.InObject, map.MaxUsed()));
        uint receiver = JSObj.New(map);
        args[0] = receiver;
        FunctionInfo f = Function(function);
        uint r = Jit.Enabled && map.Constructions == 7 && Jit.ShouldRun(f, function) ? Jit.Enter(f, function, args, argc) : Interpreter.Run(f, function, args, argc, function);
        return !Num.IsSmi(r) && Map.Type(r) >= InstanceType.JSObject ? r : args[0];
    }

    public static uint CallBuiltin(Builtin b, uint* args, int argc)
    {
        uint Arg(int i) => i < argc ? args[i] : Odd.Undefined;
        switch (b)
        {
            case Builtin.FunctionCall:
                uint* inner = Heap.JsStackTop;
                int n = Math.Max(1, argc - 1);
                Heap.JsStackTop += n;
                for (int i = 0; i < n; i++) inner[i] = Arg(i + 1);
                uint r = Call(args[0], inner, n);
                Heap.JsStackTop = inner;
                return r;
            case Builtin.CharCodeAt:
                int at = ToInt32(Arg(1));
                return (uint)at < (uint)Str.Length(args[0]) ? (uint)Str.CharAt(args[0], at) << 1 : Num.Box(double.NaN);
            case Builtin.Slice: return Slice(args[0], Arg(1), Arg(2));
            case Builtin.Push: return Push(args[0], Arg(1));
            case Builtin.Pop: return Pop(args[0]);
            case Builtin.FromCharCode: return Str.Intern(((char)ToInt32(Arg(1))).ToString());
            case Builtin.ParseFloat:
                string s = Str.ToString(Arg(1)).Trim();
                int end = 0;
                while (end < s.Length && (char.IsAsciiDigit(s[end]) || s[end] is '.' or 'e' or 'E' || (s[end] is '+' or '-' && (end == 0 || s[end - 1] is 'e' or 'E')))) end++;
                return Num.From(end == 0 ? double.NaN : double.Parse(s.AsSpan(0, end), System.Globalization.CultureInfo.InvariantCulture));
        }
        throw new JsError("builtin " + b);
    }

    public static uint Slice(uint s, uint from, uint to)
    {
        int n = Str.Length(s);
        int Clamp(uint v, int missing) { if (v == Odd.Undefined) return missing; double d = ToNumber(v); return d < 0 ? (int)Math.Max(0, n + d) : (int)Math.Min(n, d); }
        return Str.Slice(s, Clamp(from, 0), Clamp(to, n));
    }

    // ---- Literals ------------------------------------------------------------------------------------------------

    public static uint ObjectLiteral(FunctionInfo f, int pc, int constant)
    {
        var d = (V8Sharp.Objects.ObjectBoilerplateDescription)f.Constants[constant]!;
        Feedback fb = f.Slot(pc);
        fb.Shape ??= NewMap(Roots2.ObjectPrototype, Math.Max(d.BackingStoreSize, d.BoilerplatePropertiesCount) is var n && n == 0 ? 4 : n);
        uint* root = Heap.JsStackTop++;
        *root = JSObj.New(fb.Shape);
        for (int i = 0; i < d.BoilerplatePropertiesCount; i++) SetNamed(*root, Str.Intern(d.Name(i).Object.ToString()!), Value(d.Value(i)));
        Heap.JsStackTop--;
        return *root;
    }

    static uint Value(JSValue v) => v.IsNumber ? Num.From(v.Number) : v.IsUndefined ? Odd.Undefined : v.IsTrue ? Odd.True : v.IsFalse ? Odd.False :
        v.IsString ? Str.Intern(v.Object.ToString()!) : v._obj == JSValue.Null._obj ? Odd.Null : 0;

    public static uint ArrayLiteral(FunctionInfo f, int constant)
    {
        var d = (V8Sharp.Objects.ArrayBoilerplateDescription)f.Constants[constant]!;
        int n = d.ConstantElements.Length;
        uint a = JSObj.NewArray(n, n);
        if (d.ConstantElements is V8Sharp.Objects.FixedArray e) for (int i = 0; i < n; i++) Heap.Store(Heap.At(a, JSObj.kElements), FixedArrays.kHeader + 4 * i, Value(e.Get(i)));
        else if (n > 0) throw new JsError("double array literal");
        return a;
    }

    public static uint NewContext(int slots, uint previous)
    {
        uint c = FixedArrays.New(slots, Odd.Undefined);
        Heap.At(c, FixedArrays.kHeader) = 0; Heap.At(c, FixedArrays.kHeader + 4) = previous;
        return c;
    }

    public static void DeclareGlobals(FunctionInfo f, object declarations, uint context)
    {
        var d = (V8Sharp.Objects.FixedArray)declarations;
        for (int i = 0; i < d.Length; i++)
        {
            JSValue v = d.Get(i);
            if (v.IsString) { uint name = Str.Intern(v.Object.ToString()!); if (!Globals.ContainsKey(name)) DeclareGlobal(name, Odd.Undefined); continue; }
            FunctionInfo inner = FunctionInfo.For((Shared)v.Object);
            StoreGlobal(Str.Intern(inner.Name), JSObj.NewFunction(inner, context, Map.Function));
            i++;
        }
    }
}
