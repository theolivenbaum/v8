// Functions, type feedback, the slow paths of property access and the few
// built-ins the test programs call.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Interpreter;
using JSValue = V8Sharp.Objects.JSValue;
using Shared = V8Sharp.Objects.SharedFunctionInfo;
using BytecodeAnalysis = V8Sharp.Maglev.BytecodeAnalysis;

namespace V8Sharp.NativeHeap;

/// <summary>A JavaScript exception. Its value waits in a root; an error the engine throws gets its object only when script catches it.</summary>
sealed class JsError(string message, bool hasValue = false) : Exception(message) { public readonly bool HasValue = hasValue; }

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
        InstanceType.OneByteString or InstanceType.TwoByteString or InstanceType.OneByteSliced or InstanceType.TwoByteSliced => Kind.String,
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
    public int Waits;
    public readonly HashSet<int> BadPhis = [];              // loop phis that turned out not to be integers: (header << 8 | register)
    public uint ClosureCell;                                // holds the first closure, for specialization while it is the only one
    public CompiledCode? Compiled;
    public readonly Dependents OnlyClosure = new();
    public readonly bool UsesArguments;                     // needs the actual arguments: calls go through C#
    public (int Start, int End, int Handler, int Data)[] Handlers = [];

    // A frame: parameters, registers, context, closure, accumulator.
    public int Context => Params + Locals;
    public int Closure => Context + 1;
    public int Acc => Context + 2;
    public int FrameSize => Context + 3 + (UsesArguments ? 1 : 0);   // (then the arguments object)

    public FunctionInfo(string name, Builtin builtin, int parameters, bool varArgs = false) { Id = Add(); Name = name; Builtin = builtin; Params = parameters; UsesArguments = varArgs; Jit.Register(this); }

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
        for (var it = new BytecodeArrayIterator((BytecodeArray)shared.FunctionData!); !it.Done(); it.Advance())
            if (it.CurrentBytecode() is Bytecode.CreateUnmappedArguments or Bytecode.CreateMappedArguments or Bytecode.CreateRestParameter) UsesArguments = true;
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
                    case OperandType.Reg or OperandType.RegOut or OperandType.RegInOut or OperandType.RegPair or OperandType.RegOutPair or OperandType.RegOutTriple or OperandType.RegOutList: v = Frame(it.GetRegisterOperand(i)); break;
                    case OperandType.RegList: v = it.GetRegisterListOperand(i) is { RegisterCount: > 0 } l ? Frame(l[0]) : 0; break;
                    case OperandType.RegCount: v = (int)it.GetRegisterCountOperand(i); break;
                    case OperandType.Imm: v = it.GetImmediateOperand(i); break;
                    case OperandType.UImm: v = (int)it.GetUnsignedImmediateOperand(i); break;
                    case OperandType.ConstantPoolIndex: v = (int)it.GetConstantPoolIndexOperand(i); break;
                    case OperandType.ContextSlot: v = (int)it.GetContextSlotOperand(i); break;
                    case OperandType.Flag16: v = (int)it.GetFlag16Operand(i); break;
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
        if (Bytecodes.HandlerTable.Length == 0) return;
        var table = new V8Sharp.Codegen.HandlerTable(Bytecodes.HandlerTable);
        Handlers = new (int, int, int, int)[table.NumberOfRangeEntries()];
        for (uint i = 0; i < Handlers.Length; i++) Handlers[i] = (table.GetRangeStart(i), table.GetRangeEnd(i), IndexOf[table.GetRangeHandler(i)], Params + table.GetRangeData(i));
    }

    /// <summary>HandlerTable::LookupHandlerIndexForRange: the innermost handler around an instruction, or -1.</summary>
    public int HandlerFor(int pc)
    {
        int found = -1, at = Handlers.Length == 0 ? 0 : Code[pc].Offset;
        for (int i = 0; i < Handlers.Length; i++) if (at >= Handlers[i].Start && at < Handlers[i].End && (found < 0 || Handlers[i].Start >= Handlers[found].Start)) found = i;
        return found;
    }

    int Frame(Register r) => r.IsCurrentContext ? Context : r.IsFunctionClosure ? Closure : r.IsParameter ? r.ToParameterIndex() : Params + r.Index;

    public Feedback Slot(int pc) => Feedback[pc] ??= new Feedback();
}

/// <summary>A global variable: {map, value} in permanent memory (V8's PropertyCell).</summary>
sealed class GlobalCell { public uint Cell; public int Writes; public bool Folded; public readonly Dependents Code = new(); }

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

static unsafe partial class Runtime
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
        Map.OneByteSliced = Map.New(InstanceType.OneByteSliced, Str.kSlicedSize, 0); Map.TwoByteSliced = Map.New(InstanceType.TwoByteSliced, Str.kSlicedSize, 0);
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
        InitGlobals();
    }

    /// <summary>Keeps an object alive for good; a collection then makes its address final.</summary>
    public static uint Permanent(uint v)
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
        Heap.Store(c.Cell, 4, value);
        if (c.Folded) { c.Folded = false; c.Code.Invalidate("a global"); }
    }

    public static uint LoadGlobal(uint name) => Globals.TryGetValue(name, out var c) ? Heap.At(c.Cell, 4) : throw new JsError($"ReferenceError: {Str.ToString(name)} is not defined");

    // ---- Properties ----------------------------------------------------------------------------------------------

    public static uint ReadField(uint o, MapInfo m, int index) =>
        index < m.InObject ? Heap.At(o, m.Header + 4 * index) : Heap.At(Heap.At(o, JSObj.kProperties), FixedArrays.kHeader + 4 * (index - m.InObject));

    public static uint GetNamed(uint receiver, uint name)
    {
        if (!Num.IsSmi(receiver) && StubCache.TryGet(Heap.At(receiver, 0), name, out int offset)) return offset == 0 ? Odd.Undefined : Heap.At(offset > 0 ? receiver : Heap.At(receiver, JSObj.kProperties), Math.Abs(offset));
        uint holder = receiver;
        if (Num.IsNumber(receiver) || receiver == Odd.True || receiver == Odd.False) holder = Roots2.ObjectPrototype;    // (no Number and Boolean here)
        else switch (Map.Type(receiver))
        {
            case InstanceType.Oddball: throw new JsError($"TypeError: Cannot read properties of {Describe(receiver)} (reading '{Str.ToString(name)}')");
            case >= InstanceType.OneByteString and <= InstanceType.TwoByteSliced:
                if (name == s_length) return Heap.At(receiver, Str.kLength);
                holder = Roots2.StringPrototype; break;
            case InstanceType.JSArray when name == s_length: return Heap.At(receiver, JSObj.kArrayLength);
            case InstanceType.JSFunction when name == s_prototype: return PrototypeOf(receiver);
            case InstanceType.JSRegExp when RegExpProperty(receiver, name) is var v && v != 0: return v;
        }
        uint from = holder;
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
        if (from != receiver) return Odd.Undefined;
        for (uint p = Map.InfoOf(Heap.At(receiver, 0)).Prototype; p != 0;) { MapInfo m = Map.InfoOf(Heap.At(p, 0)); m.Fold(); p = m.Prototype; }
        StubCache.Set(Heap.At(receiver, 0), name, 0);
        return Odd.Undefined;
    }

    /// <summary>JSFunction's prototype, made on first use.</summary>
    public static uint PrototypeOf(uint function)
    {
        uint p = Heap.At(function, JSObj.kPrototypeOrMap);
        if (p == Odd.Hole)
        {
            p = JSObj.New(NewMap(Roots2.ObjectPrototype, 4));
            Heap.Store(function, JSObj.kPrototypeOrMap, p);
            SetNamed(p, s_constructor, function);
            return p;
        }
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
        if (Map.Type(o) == InstanceType.JSArray && name == s_length) { SetArrayLength(o, value); return; }
        if (Map.Type(o) == InstanceType.JSFunction && name == s_prototype)
        {
            if (Num.IsSmi(value) || Map.Type(value) < InstanceType.JSObject) throw new JsError("TypeError: a function prototype that is not an object");
            uint p = Heap.At(o, JSObj.kPrototypeOrMap);
            if (p != Odd.Hole && Map.Type(p) == InstanceType.Map) throw new NotSupportedException("a new prototype after construction");
            Heap.Store(o, JSObj.kPrototypeOrMap, value);
            return;
        }
        int i = m.Find(name);
        bool relied = m.Folded;
        if (i < 0)
        {
            i = m.Count;
            m = m.With(name);
            if (i >= m.InObject && (Num.IsSmi(Heap.At(o, JSObj.kProperties)) || FixedArrays.Length(Heap.At(o, JSObj.kProperties)) <= i - m.InObject))
                GrowProperties(o, i - m.InObject);
            MapInfo old = Map.InfoOf(Heap.At(o, 0));
            Heap.At(o, 0) = m.Map;
            old.Leave();
            if (relied) old.Changed();
        }
        if (i < m.InObject) Heap.Store(o, m.Header + 4 * i, value);
        else Heap.Store(Heap.At(o, JSObj.kProperties), FixedArrays.kHeader + 4 * (i - m.InObject), value);
        if (relied) m.Changed();
    }

    public static void GrowProperties(uint o, int index)
    {
        uint p = Heap.At(o, JSObj.kProperties);
        p = Num.IsSmi(p) ? FixedArrays.New(3, Odd.Undefined) : FixedArrays.Grow(p, index + 3);
        Heap.Store(o, JSObj.kProperties, p);
    }

    /// <summary>A property key as an internalized string. Objects keep integer keys as names too: there are no dictionary elements here.</summary>
    static uint ToName(uint key, bool add) => Str.Is(key) ? Str.Internalize(key, add) : Str.Internalize(Str.From(Describe(key)), add);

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
            if (Str.Is(o)) return (uint)i < (uint)Str.Length(o) ? Str.FromCode(Str.CharAt(o, i)) : Odd.Undefined;
        }
        uint name = ToName(key, add: false);
        if (Str.Is(o) && name != 0 && IsIndex(name, out uint at)) return at < (uint)Str.Length(o) ? Str.FromCode(Str.CharAt(o, (int)at)) : Odd.Undefined;
        if (name != 0 && !Num.IsSmi(o) && Map.Type(o) == InstanceType.JSArray && IsIndex(name, out at)) return GetKeyed(o, at << 1);
        if (name != 0) return GetNamed(o, name);
        if (o == Odd.Undefined || o == Odd.Null) throw new JsError($"TypeError: Cannot read properties of {Describe(o)} (reading '{Describe(key)}')");
        return Odd.Undefined;
    }

    public static void SetKeyed(uint o, uint key, uint value)
    {
        if (!Num.IsSmi(key) && !Num.IsSmi(o) && Map.Type(o) == InstanceType.JSArray && Str.Is(key) && IsIndex(key, out uint at)) key = at << 1;
        if (!Num.IsSmi(key) || Num.IsSmi(o) || Map.Type(o) != InstanceType.JSArray) { SetNamed(o, ToName(key, add: true), value); return; }
        int i = Num.ToInt(key), length = (int)Heap.At(o, JSObj.kArrayLength) >> 1;
        if (i < 0 || i > length + 1024) throw new NotSupportedException("a sparse array");
        while (length < i) { Push(o, Odd.Hole); length++; }
        if (i == length) { Push(o, value); return; }
        Heap.Store(Heap.At(o, JSObj.kElements), FixedArrays.kHeader + 4 * i, value);
    }

    static void SetArrayLength(uint a, uint value)
    {
        int n = Num.ToInt(value), old = (int)Heap.At(a, JSObj.kArrayLength) >> 1;
        if (!Num.IsSmi(value) || n < 0) throw new JsError("RangeError: Invalid array length");
        for (; old < n; old++) Push(a, Odd.Hole);
        for (int i = n; i < old; i++) Heap.At(Heap.At(a, JSObj.kElements), FixedArrays.kHeader + 4 * i) = Odd.Hole;
        Heap.At(a, JSObj.kArrayLength) = value;
    }

    public static void Delete(uint o, uint key)
    {
        if (Num.IsSmi(o) || Map.Type(o) < InstanceType.JSObject) throw new JsError("TypeError: delete");
        uint name = ToName(key, add: false);
        MapInfo m = Map.InfoOf(Heap.At(o, 0));
        int at = name == 0 ? -1 : m.Find(name);
        if (at < 0) return;
        MapInfo to = m.Without(name);
        for (int i = at; i < to.Count; i++)
        {
            uint v = ReadField(o, m, i + 1);
            if (i < m.InObject) Heap.Store(o, m.Header + 4 * i, v); else Heap.Store(Heap.At(o, JSObj.kProperties), FixedArrays.kHeader + 4 * (i - m.InObject), v);
        }
        if (to.Count < m.InObject) Heap.At(o, m.Header + 4 * to.Count) = Map.OneWordFiller;
        Heap.At(o, 0) = to.Map;
        m.Leave(); m.Changed();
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

    public static bool IsObject(uint v) => !Num.IsSmi(v) && Map.Type(v) >= InstanceType.JSObject;

    /// <summary>StackGuard::HandleInterrupts: the limit was passed, or moved to get attention.</summary>
    public static void StackGuard()
    {
        ulong marker = 0;
        if ((ulong)&marker < Heap.RealStackLimit) throw new JsError("RangeError: Maximum call stack size exceeded");
        Heap.R->StackLimit = Heap.RealStackLimit;
        if (Terminate) { Terminate = false; throw new OperationCanceledException("execution terminated"); }
    }
    public static volatile bool Terminate;
    public static void RequestTermination() { Terminate = true; Volatile.Write(ref Heap.R->StackLimit, ulong.MaxValue); }

    // ---- Operators -----------------------------------------------------------------------------------------------

    public static bool ToBoolean(uint v)
    {
        if (Num.IsSmi(v)) return v != 0;
        if (v == Odd.False || v == Odd.Undefined || v == Odd.Null || v == Roots2.EmptyString) return false;
        return Map.Type(v) switch
        {
            InstanceType.HeapNumber => Num.Value(v) is var d && d != 0 && !double.IsNaN(d),
            >= InstanceType.OneByteString and <= InstanceType.TwoByteSliced => Str.Length(v) != 0,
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
        if (((ka | kb) & Kind.Receiver) != 0) return (ka & kb) != 0 ? a == b : throw new NotSupportedException("== of an object and a primitive");
        return ToNumber(a) == ToNumber(b);
    }

    public static bool TypeOfIs(uint v, TestTypeOfFlags.LiteralFlag type) => type switch
    {
        TestTypeOfFlags.LiteralFlag.Number => Num.IsNumber(v),
        TestTypeOfFlags.LiteralFlag.String => Str.Is(v),
        TestTypeOfFlags.LiteralFlag.Boolean => v == Odd.True || v == Odd.False,
        TestTypeOfFlags.LiteralFlag.Undefined => v == Odd.Undefined,
        TestTypeOfFlags.LiteralFlag.Function => !Num.IsSmi(v) && Map.Type(v) == InstanceType.JSFunction,
        TestTypeOfFlags.LiteralFlag.Object => v == Odd.Null || (!Num.IsSmi(v) && Map.Type(v) is InstanceType.JSObject or InstanceType.JSArray or InstanceType.JSRegExp),
        _ => false,
    };

    public static uint Add(uint a, uint b)
    {
        if (Num.IsNumber(a) && Num.IsNumber(b)) return Num.From(Num.Value(a) + Num.Value(b));
        return Str.Concat(ToStr(a), ToStr(b));
    }

    public static uint ToStr(uint v) => Str.Is(v) ? v : Num.IsSmi(v) && (int)v >= 0 && v < 20 ? Str.FromCode('0' + (int)(v >> 1)) : Str.From(Describe(v));
    public static double ToNumber(uint v) => Num.IsNumber(v) ? Num.Value(v) : v == Odd.Undefined ? double.NaN : v == Odd.Null || v == Odd.False ? 0 : v == Odd.True ? 1 :
        Str.Is(v) ? V8Sharp.Base.Numbers.Conversions.StringToDouble(Str.ToString(v), V8Sharp.Base.Numbers.ConversionFlag.AllowNonDecimalPrefix) : throw new NotSupportedException("ToNumber of an object");
    public static int ToInt32(uint v) => Num.IsSmi(v) ? Num.ToInt(v) : ToInt32(ToNumber(v));
    public static int ToInt32(double d) => Math.Abs(d) < 9.2e18 ? (int)(long)d : double.IsFinite(d) ? (int)(uint)(long)(Math.Truncate(d) % 4294967296.0) : 0;

    public static string Describe(uint v)
    {
        if (Num.IsSmi(v)) return Num.ToInt(v).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (Num.IsNumber(v)) return V8Sharp.Base.Numbers.Conversions.DoubleToCString(Num.Value(v));
        if (Str.Is(v)) return Str.ToString(v);
        if (v == Odd.Undefined) return "undefined";
        if (v == Odd.Null) return "null";
        if (v == Odd.True) return "true";
        if (v == Odd.False) return "false";
        switch (Map.Type(v))
        {
            case InstanceType.JSRegExp: return "/" + Str.ToString(RegExpProperty(v, s_source)) + "/" + Str.ToString(RegExpProperty(v, s_flags));
            case InstanceType.JSArray: return Str.ToString(Join(v, ","));
            case InstanceType.JSObject when GetNamed(v, s_message) is var m && Str.Is(m): return Describe(GetNamed(v, s_name)) + ": " + Str.ToString(m);
            default: return Map.Type(v) == InstanceType.JSFunction ? "function " + Function(v).Name : "[object Object]";
        }
    }

    // ---- Calls ---------------------------------------------------------------------------------------------------

    /// <summary>Calls a function; args[0] is the receiver. The arguments are on the interpreter's stack.</summary>
    public static uint Call(uint function, uint* args, int argc)
    {
        if (Num.IsSmi(function) || Map.Type(function) != InstanceType.JSFunction) throw new JsError("TypeError: " + Describe(function) + " is not a function");
        FunctionInfo f = Function(function);
        if (f.Builtin != Builtin.None) return CallBuiltin(f.Builtin, function, args, argc);
        byte here;
        if (&here < (byte*)Heap.R->StackLimit) StackGuard();
        if (Jit.Enabled && Jit.ShouldRun(f, function)) return Jit.Enter(f, function, args, argc);
        return Interpreter.Run(f, function, args, argc, 0);
    }

    public static FunctionInfo Callable(uint v) => !Num.IsSmi(v) && Map.Type(v) == InstanceType.JSFunction ? Function(v) : throw new JsError("TypeError: " + Describe(v) + " is not a constructor");

    public static uint Construct(uint function, uint* args, int argc)
    {
        if (Num.IsSmi(function) || Map.Type(function) != InstanceType.JSFunction) throw new JsError("TypeError: " + Describe(function) + " is not a constructor");
        if (Function(function).Builtin is var b && b != Builtin.None) return CallBuiltin(b, function, args, argc, construct: true);
        MapInfo map = InitialMap(function);
        if (map.Constructions < 7 && ++map.Constructions == 7) map.ShrinkTo(Math.Min(map.InObject, map.MaxUsed()));
        uint receiver = JSObj.New(map);
        args[0] = receiver;
        FunctionInfo f = Function(function);
        uint r = Jit.Enabled && map.Constructions == 7 && Jit.ShouldRun(f, function) ? Jit.Enter(f, function, args, argc) : Interpreter.Run(f, function, args, argc, function);
        return !Num.IsSmi(r) && Map.Type(r) >= InstanceType.JSObject ? r : args[0];
    }

    // ---- Literals ------------------------------------------------------------------------------------------------

    static readonly Dictionary<object, MapInfo> s_literalShapes = new(ReferenceEqualityComparer.Instance);

    public static uint ObjectLiteral(FunctionInfo f, int pc, int constant)
    {
        var d = (V8Sharp.Objects.ObjectBoilerplateDescription)f.Constants[constant]!;
        uint o = ObjectLiteral(d);
        f.Slot(pc).Shape = s_literalShapes[d];
        return o;
    }

    /// <summary>The map an object literal ends with, or null if it has duplicate names.</summary>
    public static MapInfo? LiteralShape(V8Sharp.Objects.ObjectBoilerplateDescription d)
    {
        if (!s_literalShapes.TryGetValue(d, out MapInfo? m)) return null;
        for (int i = 0; i < d.BoilerplatePropertiesCount; i++) { uint name = Name(d.Name(i)); if (m.Find(name) >= 0) return null; m = m.With(name); }
        return m;
    }

    static uint ObjectLiteral(V8Sharp.Objects.ObjectBoilerplateDescription d)
    {
        if (!s_literalShapes.TryGetValue(d, out MapInfo? shape)) s_literalShapes[d] = shape = NewMap(Roots2.ObjectPrototype, Math.Max(d.BackingStoreSize, d.BoilerplatePropertiesCount) is var n && n == 0 ? 4 : n);
        uint o = JSObj.New(shape);
        for (int i = 0; i < d.BoilerplatePropertiesCount; i++) SetNamed(o, Name(d.Name(i)), Value(d.Value(i)));
        return o;
    }

    static uint Name(JSValue v) => v.IsNumber ? Str.Intern(V8Sharp.Base.Numbers.Conversions.DoubleToCString(v.Number)) : Str.Intern(v.Object.ToString()!);

    /// <summary>Runtime_SetPrototypeProperties: F.prototype.a = ...; F.prototype.b = ...; in one bytecode.</summary>
    public static uint SetPrototypeProperties(FunctionInfo f, uint context, uint function, int constant)
    {
        var d = (V8Sharp.Objects.ObjectBoilerplateDescription)f.Constants[constant]!;
        uint prototype = GetNamed(function, s_prototype), v = Odd.Undefined;
        for (int i = 0; i < d.BoilerplatePropertiesCount; i++)
        {
            JSValue value = d.Value(i);
            v = value._obj is Shared shared ? JSObj.NewFunction(FunctionInfo.For(shared), context, Map.Function) : Value(value);
            SetNamed(prototype, Name(d.Name(i)), v);
        }
        return v;
    }

    public static uint Value(JSValue v) => v.IsNumber ? Num.From(v.Number) : v.IsUndefined ? Odd.Undefined : v.IsTrue ? Odd.True : v.IsFalse ? Odd.False :
        v.IsString ? Str.Intern(v.Object.ToString()!) : v._obj == JSValue.Null._obj ? Odd.Null : v._obj switch
        {
            V8Sharp.Objects.ObjectBoilerplateDescription o => ObjectLiteral(o),
            V8Sharp.Objects.ArrayBoilerplateDescription a => ArrayLiteral(a),
            V8Sharp.Objects.Oddball => 0,                   // (stored by the code that follows)
            var other => throw new NotSupportedException("a literal with " + other),
        };

    public static uint ArrayLiteral(FunctionInfo f, int constant) => ArrayLiteral((V8Sharp.Objects.ArrayBoilerplateDescription)f.Constants[constant]!);

    static uint ArrayLiteral(V8Sharp.Objects.ArrayBoilerplateDescription d)
    {
        int n = d.ConstantElements.Length;
        uint a = JSObj.NewArray(n, n);
        if (d.ConstantElements is V8Sharp.Objects.FixedArray e) for (int i = 0; i < n; i++) { uint v = Value(e.Get(i)); Heap.Store(Heap.At(a, JSObj.kElements), FixedArrays.kHeader + 4 * i, v); }
        else if (n > 0) throw new NotSupportedException("a double array literal");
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
