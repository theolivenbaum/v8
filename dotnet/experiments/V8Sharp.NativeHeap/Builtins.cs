// The built-ins: what the test programs call, by V8's algorithms where the
// result can tell. Not here: property attributes (names that must not show in
// for-in are listed), species, holes read through prototypes, symbols other
// than Symbol.iterator (a string that is in no table).
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using V8Sharp.RegExp;

namespace V8Sharp.NativeHeap;

enum Builtin
{
    None,
    FunctionCall, FunctionApply, CharCodeAt, CharAt, Slice, Substring, Substr, IndexOf, LastIndexOf, Split, Replace, Match, ToLowerCase, ToUpperCase, Trim, FromCharCode, StringConstructor,
    Push, Pop, Shift, Unshift, Splice, ArraySlice, ArrayIndexOf, Join, ArrayMap, ForEach, Concat, IsArray, ArrayConstructor,
    Exec, Test, RegExpConstructor,
    HasOwnProperty, ObjectToString, Create, SetPrototypeOf, DefineProperty, Assign, Keys, ObjectConstructor,
    ErrorConstructor, ParseInt, ParseFloat, Print,
}

/// <summary>A compiled regular expression (V8's RegExpData), code per character width.</summary>
sealed class RegExpInfo
{
    public required string Source;
    public required RegExpFlags Flags;
    public int Captures;
    public readonly RegExpAssembler.Code?[] Code = new RegExpAssembler.Code?[2];
    public uint SourceString, FlagsString;
}

static unsafe partial class Runtime
{
    static uint s_constructor, s_source, s_flags, s_message, s_name, s_index, s_lastIndex, s_pending;
    public static uint IteratorSymbol;
    static MapInfo s_regExpMap = null!, s_resultMap = null!, s_errorShape = null!;
    static readonly HashSet<uint> s_builtinPrototypes = [], s_hidden = [];

    static void InitGlobals()
    {
        static uint NewProto() => Permanent(JSObj.New(NewMap(Roots2.ObjectPrototype, 24)));
        Roots2.ObjectPrototype = NewProto(); Roots2.FunctionPrototype = NewProto(); Roots2.ArrayPrototype = NewProto(); Roots2.StringPrototype = NewProto();
        Roots2.RegExpPrototype = NewProto(); Roots2.ErrorPrototype = NewProto();
        Map.Array = Map.New(InstanceType.JSArray, JSObj.kArraySize, Roots2.ArrayPrototype, 0, JSObj.kArraySize);
        Map.Function = Map.New(InstanceType.JSFunction, JSObj.kFunctionSize, Roots2.FunctionPrototype, 0, JSObj.kFunctionSize);
        s_constructor = Str.Intern("constructor"); s_source = Str.Intern("source"); s_flags = Str.Intern("flags"); s_message = Str.Intern("message");
        s_name = Str.Intern("name"); s_index = Str.Intern("index"); s_lastIndex = Str.Intern("lastIndex");
        s_hidden.Add(s_constructor);
        s_pending = Heap.AllocPermanent(8); Heap.At(s_pending, 0) = Map.Cell; Heap.At(s_pending, 4) = Odd.Undefined;
        s_regExpMap = Map.InfoOf(Map.New(InstanceType.JSRegExp, JSObj.kHeader + 8, Roots2.RegExpPrototype, 1, JSObj.kHeader + 4)).With(s_lastIndex);
        s_resultMap = Map.InfoOf(Map.New(InstanceType.JSArray, JSObj.kArraySize + 12, Roots2.ArrayPrototype, 3, JSObj.kArraySize)).With(s_index).With(Str.Intern("input")).With(Str.Intern("groups"));
        Map.RegExp = s_regExpMap.Map; Map.RegExpResult = s_resultMap.Map;
        s_errorShape = NewMap(Roots2.ErrorPrototype, 4);

        static uint Function(string name, Builtin b, int n, bool varArgs = false) => Permanent(JSObj.NewFunction(new FunctionInfo(name, b, n, varArgs), Odd.Undefined, Map.Function));
        static void Method(uint o, string name, Builtin b, int n, bool varArgs = false) => SetNamed(o, Str.Intern(name), Function(name, b, n, varArgs));
        uint Constructor(string name, Builtin b, int n, uint prototype)
        {
            uint f = Function(name, b, n, varArgs: true);
            Heap.Store(f, JSObj.kPrototypeOrMap, prototype);
            SetNamed(prototype, s_constructor, f);
            DeclareGlobal(Str.Intern(name), f);
            return f;
        }
        Method(Roots2.FunctionPrototype, "call", Builtin.FunctionCall, 2, true); Method(Roots2.FunctionPrototype, "apply", Builtin.FunctionApply, 3);
        uint s = Roots2.StringPrototype, a = Roots2.ArrayPrototype;
        Method(s, "charCodeAt", Builtin.CharCodeAt, 2); Method(s, "charAt", Builtin.CharAt, 2); Method(s, "slice", Builtin.Slice, 3); Method(s, "substring", Builtin.Substring, 3); Method(s, "substr", Builtin.Substr, 3);
        Method(s, "indexOf", Builtin.IndexOf, 3); Method(s, "lastIndexOf", Builtin.LastIndexOf, 3); Method(s, "split", Builtin.Split, 3); Method(s, "replace", Builtin.Replace, 3); Method(s, "match", Builtin.Match, 2);
        Method(s, "toLowerCase", Builtin.ToLowerCase, 1); Method(s, "toUpperCase", Builtin.ToUpperCase, 1); Method(s, "trim", Builtin.Trim, 1);
        Method(a, "push", Builtin.Push, 2, true); Method(a, "pop", Builtin.Pop, 1); Method(a, "slice", Builtin.ArraySlice, 3); Method(a, "shift", Builtin.Shift, 1); Method(a, "unshift", Builtin.Unshift, 2, true); Method(a, "splice", Builtin.Splice, 3, true); Method(a, "indexOf", Builtin.ArrayIndexOf, 3); Method(a, "join", Builtin.Join, 2);
        Method(a, "map", Builtin.ArrayMap, 3); Method(a, "forEach", Builtin.ForEach, 3); Method(a, "concat", Builtin.Concat, 2, true);
        Method(Roots2.RegExpPrototype, "exec", Builtin.Exec, 2); Method(Roots2.RegExpPrototype, "test", Builtin.Test, 2);
        Method(Roots2.ObjectPrototype, "hasOwnProperty", Builtin.HasOwnProperty, 2); Method(Roots2.ObjectPrototype, "toString", Builtin.ObjectToString, 1);
        uint o = Constructor("Object", Builtin.ObjectConstructor, 2, Roots2.ObjectPrototype);
        Method(o, "create", Builtin.Create, 3); Method(o, "setPrototypeOf", Builtin.SetPrototypeOf, 3); Method(o, "defineProperty", Builtin.DefineProperty, 4); Method(o, "assign", Builtin.Assign, 3, true); Method(o, "keys", Builtin.Keys, 2);
        Method(Constructor("String", Builtin.StringConstructor, 2, s), "fromCharCode", Builtin.FromCharCode, 2, true);
        Method(Constructor("Array", Builtin.ArrayConstructor, 2, a), "isArray", Builtin.IsArray, 2);
        Constructor("RegExp", Builtin.RegExpConstructor, 3, Roots2.RegExpPrototype);
        Constructor("Error", Builtin.ErrorConstructor, 2, Roots2.ErrorPrototype);
        SetNamed(Roots2.ErrorPrototype, s_name, Str.Intern("Error")); SetNamed(Roots2.ErrorPrototype, s_message, Roots2.EmptyString);
        foreach (string e in (string[])["TypeError", "SyntaxError", "RangeError", "ReferenceError"])
        {
            uint p = Permanent(JSObj.New(NewMap(Roots2.ErrorPrototype, 4)));
            Constructor(e, Builtin.ErrorConstructor, 2, p);
            SetNamed(p, s_name, Str.Intern(e));
            s_builtinPrototypes.Add(p);
        }
        foreach (uint p in (uint[])[Roots2.ObjectPrototype, Roots2.FunctionPrototype, a, s, Roots2.RegExpPrototype, Roots2.ErrorPrototype]) s_builtinPrototypes.Add(p);
        IteratorSymbol = Heap.AllocPermanent(Str.kChars + 4);
        Heap.At(IteratorSymbol, 0) = Map.OneByteInt; Heap.At(IteratorSymbol, Str.kHash) = 1; Heap.At(IteratorSymbol, Str.kLength) = 2; Heap.At(IteratorSymbol, Str.kChars) = '@';
        uint symbol = Permanent(JSObj.New(NewMap(Roots2.ObjectPrototype, 4)));
        SetNamed(symbol, Str.Intern("iterator"), IteratorSymbol);
        DeclareGlobal(Str.Intern("Symbol"), symbol);
        DeclareGlobal(Str.Intern("globalThis"), Permanent(JSObj.New(NewMap(Roots2.ObjectPrototype, 8))));
        DeclareGlobal(Str.Intern("undefined"), Odd.Undefined);
        DeclareGlobal(Str.Intern("Infinity"), Num.Box(double.PositiveInfinity)); DeclareGlobal(Str.Intern("NaN"), Num.Box(double.NaN));
        DeclareGlobal(Str.Intern("print"), Function("print", Builtin.Print, 2, true));
        DeclareGlobal(Str.Intern("parseInt"), Function("parseInt", Builtin.ParseInt, 3)); DeclareGlobal(Str.Intern("parseFloat"), Function("parseFloat", Builtin.ParseFloat, 2));
    }

    // ---- Exceptions ----------------------------------------------------------------------------------------------

    public static JsError Throw(uint value)
    {
        Heap.Store(s_pending, 4, value);
        return new JsError(!Num.IsSmi(value) && Map.Type(value) == InstanceType.JSObject && GetNamed(value, s_message) is var m && Str.Is(m) ? Str.ToString(m) : "uncaught", hasValue: true);
    }

    /// <summary>What a catch block gets.</summary>
    public static uint Caught(JsError e)
    {
        uint v = Heap.At(s_pending, 4);
        if (e.HasValue) { Heap.At(s_pending, 4) = Odd.Undefined; return v; }
        int colon = e.Message.IndexOf(": ", StringComparison.Ordinal);
        string name = colon > 0 ? e.Message[..colon] : "Error";
        uint c = Globals.TryGetValue(Str.Intern(name), out GlobalCell? g) ? Heap.At(g.Cell, 4) : LoadGlobal(Str.Intern("Error"));
        return NewError(c, Str.From(colon > 0 ? e.Message[(colon + 2)..] : e.Message));
    }

    static uint NewError(uint constructor, uint message)
    {
        uint o = NewObject(constructor);
        if (message != Odd.Undefined) SetNamed(o, s_message, ToStr(message));
        return o;
    }

    /// <summary>Removes and inserts elements; `items` is on the JavaScript stack.</summary>
    static void Splice(uint a, int at, int remove, uint* items, int insert)
    {
        int n = (int)Heap.At(a, JSObj.kArrayLength) >> 1;
        uint e = Heap.At(a, JSObj.kElements);
        remove = Math.Min(remove, n - at); int length = n - remove + insert;
        if (length > FixedArrays.Length(e)) { e = FixedArrays.Grow(e, length + (length >> 1) + 16); Heap.Store(a, JSObj.kElements, e); }
        static int Slot(int i) => FixedArrays.kHeader + 4 * i;
        if (insert < remove) for (int i = at + remove; i < n; i++) Heap.Store(e, Slot(i - remove + insert), Heap.At(e, Slot(i)));
        else if (insert > remove) for (int i = n - 1; i >= at + remove; i--) Heap.Store(e, Slot(i - remove + insert), Heap.At(e, Slot(i)));
        for (int i = 0; i < insert; i++) Heap.Store(e, Slot(at + i), items[i]);
        for (int i = length; i < n; i++) Heap.At(e, Slot(i)) = Odd.Hole;
        Heap.At(a, JSObj.kArrayLength) = (uint)length << 1;
    }

    /// <summary>JSObject::SetPrototype: the object moves to a map of its own.</summary>
    public static void SetPrototype(uint o, uint prototype)
    {
        if (prototype != Odd.Null && (Num.IsSmi(prototype) || Map.Type(prototype) < InstanceType.JSObject)) throw new JsError("TypeError: Object prototype may only be an Object or null: " + Describe(prototype));
        uint to = prototype == Odd.Null ? 0 : prototype;
        for (uint p = to; p != 0; p = Map.InfoOf(Heap.At(p, 0)).Prototype) if (p == o) throw new JsError("TypeError: Cyclic __proto__ value");
        MapInfo old = Map.InfoOf(Heap.At(o, 0));
        if (old.Prototype == to) return;
        MapInfo m = Map.InfoOf(Map.New(old.Type, old.Size, to, old.InObject, old.Header));
        m.Names = old.Names[..old.Count]; m.Count = old.Count; m.Constructions = 7;
        Heap.At(o, 0) = m.Map;
        old.Leave(); old.Changed();
    }

    static readonly Dictionary<uint, MapInfo> s_mapsByPrototype = [];
    /// <summary>A plain object with a prototype (Map::TransitionToPrototype, more or less).</summary>
    static uint NewWithPrototype(uint prototype)
    {
        if (prototype != Odd.Null && (Num.IsSmi(prototype) || Map.Type(prototype) < InstanceType.JSObject)) throw new JsError("TypeError: Object prototype may only be an Object or null: " + Describe(prototype));
        uint key = prototype == Odd.Null ? 0 : Heap.IsYoung(prototype) ? 1 : prototype;          // (old objects stay where they are)
        if (key == 1) return JSObj.New(NewMap(prototype, 4));
        if (!s_mapsByPrototype.TryGetValue(key, out MapInfo? m)) s_mapsByPrototype[key] = m = NewMap(key, 4);
        return JSObj.New(m);
    }
    static uint NewObject(uint constructor) => NewWithPrototype(PrototypeOf(constructor));

    public static bool InstanceOf(uint v, uint constructor)
    {
        if (Num.IsSmi(constructor) || Map.Type(constructor) != InstanceType.JSFunction) throw new JsError("TypeError: Right-hand side of 'instanceof' is not callable");
        if (Num.IsSmi(v) || Map.Type(v) < InstanceType.JSObject) return false;
        uint prototype = PrototypeOf(constructor);
        for (uint p = Map.InfoOf(Heap.At(v, 0)).Prototype; p != 0; p = Map.InfoOf(Heap.At(p, 0)).Prototype) if (p == prototype) return true;
        return false;
    }

    public static uint ToObject(uint v)
    {
        if (v == Odd.Undefined || v == Odd.Null) throw new JsError("TypeError: Cannot convert undefined or null to object");
        return v;                                           // (no wrapper objects: property access on primitives works as on them)
    }

    // ---- Keys ----------------------------------------------------------------------------------------------------

    static bool IsIndex(uint name, out uint index)
    {
        index = 0;
        int n = Str.Length(name);
        if (n is 0 or > 9 || (n > 1 && Str.CharAt(name, 0) == '0')) return false;
        for (int i = 0; i < n; i++) { char c = Str.CharAt(name, i); if (!char.IsAsciiDigit(c)) return false; index = index * 10 + c - '0'; }
        return true;
    }

    static void OwnKeys(uint o, List<uint> keys)
    {
        if (Map.Type(o) == InstanceType.JSArray)
            for (int i = 0, n = (int)Heap.At(o, JSObj.kArrayLength) >> 1; i < n; i++) if (Heap.At(Heap.At(o, JSObj.kElements), FixedArrays.kHeader + 4 * i) != Odd.Hole) keys.Add(Str.Intern(i.ToString(CultureInfo.InvariantCulture)));
        MapInfo m = Map.InfoOf(Heap.At(o, 0));
        int from = keys.Count;
        for (int i = 0; i < m.Count; i++) if (IsIndex(m.Names[i], out _)) keys.Add(m.Names[i]);
        if (keys.Count > from) keys.Sort(from, keys.Count - from, Comparer<uint>.Create(static (a, b) => { IsIndex(a, out uint x); IsIndex(b, out uint y); return x.CompareTo(y); }));
        for (int i = m.Type is InstanceType.JSRegExp ? 1 : 0; i < m.Count; i++) if (!IsIndex(m.Names[i], out _) && !s_hidden.Contains(m.Names[i])) keys.Add(m.Names[i]);
    }

    /// <summary>KeyAccumulator::GetKeys for for-in. The names are permanent, so a .NET list may hold them.</summary>
    public static uint ForInKeys(uint o)
    {
        if (Num.IsSmi(o) || Map.Type(o) < InstanceType.JSObject) 
        {
            if (!Str.Is(o)) return Roots2.EmptyArray;
            var indices = new List<uint>();
            for (int i = 0; i < Str.Length(o); i++) indices.Add(Str.Intern(i.ToString(CultureInfo.InvariantCulture)));
            return ToFixedArray(indices);
        }
        var keys = new List<uint>();
        for (uint p = o; p != 0; p = Map.InfoOf(Heap.At(p, 0)).Prototype)
        {
            if (s_builtinPrototypes.Contains(p)) continue;
            int n = keys.Count;
            OwnKeys(p, keys);
            if (n > 0) for (int i = keys.Count - 1; i >= n; i--) if (keys.IndexOf(keys[i]) < n) keys.RemoveAt(i);
        }
        return ToFixedArray(keys);
    }

    static uint ToFixedArray(List<uint> keys)
    {
        if (keys.Count == 0) return Roots2.EmptyArray;
        uint a = FixedArrays.New(keys.Count, 0);
        for (int i = 0; i < keys.Count; i++) Heap.At(a, FixedArrays.kHeader + 4 * i) = keys[i];
        return a;
    }

    public static bool HasOwn(uint o, uint key)
    {
        if (Num.IsSmi(o)) return false;
        if (Str.Is(o)) return Num.IsSmi(key) ? (uint)Num.ToInt(key) < (uint)Str.Length(o) : Str.Equals(ToStr(key), s_length);
        if (Map.Type(o) == InstanceType.JSArray)
        {
            uint i = 0;
            if (Num.IsSmi(key) ? (i = (uint)Num.ToInt(key)) >= 0 : IsIndex(ToName(key, add: true), out i)) return i < Heap.At(o, JSObj.kArrayLength) >> 1 && Heap.At(Heap.At(o, JSObj.kElements), FixedArrays.kHeader + 4 * (int)i) != Odd.Hole;
        }
        uint name = ToName(key, add: false);
        return name != 0 && (Map.InfoOf(Heap.At(o, 0)).Find(name) >= 0 || (name == s_length && Map.Type(o) == InstanceType.JSArray) || (name == s_prototype && Map.Type(o) == InstanceType.JSFunction));
    }
    public static bool Has(uint o, uint key) { if (Str.Is(o)) return true; for (; o != 0; o = Map.InfoOf(Heap.At(o, 0)).Prototype) if (HasOwn(o, key)) return true; return false; }

    // ---- Regular expressions -------------------------------------------------------------------------------------

    static readonly List<RegExpInfo> s_regExps = [];
    static readonly Dictionary<(string, RegExpFlags), int> s_regExpCache = [];
    public static readonly int* Captures = (int*)NativeMemory.Alloc(4 * 2048);

    public static uint NewRegExp(string source, RegExpFlags flags)
    {
        if (!s_regExpCache.TryGetValue((source, flags), out int id))
        {
            var data = new RegExpCompileData();
            if (!RegExpParser.ParseRegExp(source, flags, data)) throw new JsError($"SyntaxError: Invalid regular expression: /{source}/: {data.Error}");
            id = s_regExps.Count;
            var info = new RegExpInfo { Source = source, Flags = flags, Captures = data.CaptureCount };
            info.SourceString = Str.Intern(source.Length == 0 ? "(?:)" : source);
            info.FlagsString = Str.Intern(FlagText(flags));
            if (id >= Stubs.kMaxRegExps) throw new NotSupportedException("too many regular expressions");
            Stubs.RegExps[id].Slow = (flags & (RegExpFlags.Global | RegExpFlags.Sticky)) != 0 ? 1 : 0;
            s_regExps.Add(info); s_regExpCache[(source, flags)] = id;
        }
        uint r = Heap.Alloc(JSObj.kHeader + 8);
        Heap.At(r, 0) = Map.RegExp; Heap.At(r, JSObj.kProperties) = 0; Heap.At(r, JSObj.kElements) = Roots2.EmptyArray;
        Heap.At(r, JSObj.kHeader) = (uint)id << 1; Heap.At(r, JSObj.kHeader + 4) = 0;
        return r;
    }

    static string FlagText(RegExpFlags f) => (f.HasFlag(RegExpFlags.Global) ? "g" : "") + (f.HasFlag(RegExpFlags.IgnoreCase) ? "i" : "") + (f.HasFlag(RegExpFlags.Multiline) ? "m" : "") + (f.HasFlag(RegExpFlags.DotAll) ? "s" : "") + (f.HasFlag(RegExpFlags.Unicode) ? "u" : "") + (f.HasFlag(RegExpFlags.Sticky) ? "y" : "");
    static RegExpInfo RegExpOf(uint r) => CollectionsMarshal.AsSpan(s_regExps)[(int)Heap.At(r, JSObj.kHeader) >> 1];

    public static bool IsRegExpProperty(uint name) => Str.ToString(name) is "source" or "flags" or "global" or "ignoreCase" or "multiline" or "sticky" or "unicode";

    /// <summary>The properties V8 has as accessors on the prototype, or 0.</summary>
    static uint RegExpProperty(uint r, uint name)
    {
        if (name == s_lastIndex) return 0;
        RegExpInfo i = RegExpOf(r);
        return name == s_source ? i.SourceString : name == s_flags ? i.FlagsString : Str.ToString(name) switch
        {
            "global" => Odd.Bool(i.Flags.HasFlag(RegExpFlags.Global)), "ignoreCase" => Odd.Bool(i.Flags.HasFlag(RegExpFlags.IgnoreCase)), "multiline" => Odd.Bool(i.Flags.HasFlag(RegExpFlags.Multiline)),
            "sticky" => Odd.Bool(i.Flags.HasFlag(RegExpFlags.Sticky)), "unicode" => Odd.Bool(i.Flags.HasFlag(RegExpFlags.Unicode)), _ => 0,
        };
    }

    static bool Match(RegExpInfo info, uint subject, int from)
    {
        byte* chars = Str.Chars(subject, out bool two);
        int n = Str.Length(subject);
        if (from > n) return false;
        RegExpAssembler.Code code = info.Code[two ? 1 : 0] ?? Compile(info, subject, two);
        int r = RegExpAssembler.Execute(code, chars, n, from, Captures);
        return r >= 0 ? r != 0 : throw new JsError("RangeError: Maximum call stack size exceeded");
    }

    static RegExpAssembler.Code Compile(RegExpInfo info, uint subject, bool two)
    {
        var data = new RegExpCompileData();
        RegExpParser.ParseRegExp(info.Source, info.Flags, data);
        uint limit = 0;
        if (2 * (info.Captures + 1) > 2048) throw new NotSupportedException("too many captures");
        string sample = Str.ToString(Str.Length(subject) > 256 ? Str.Slice(subject, 0, 256) : subject);
        // (/g goes through the caller's loop; the code stops after one match.)
        if (!RegExpEngine.CompileIrregexp(data, info.Flags & ~RegExpFlags.Global, sample, info.Source.Length, ref limit, false, !two, true, static (mode, registers) => new RegExpAssembler(mode, registers)))
            throw new JsError("SyntaxError: " + data.Error);
        var code = (RegExpAssembler.Code)data.OtherCode!;
        ref Stubs.RegExpEntry entry = ref Stubs.RegExps[s_regExps.IndexOf(info)];
        if (two) entry.TwoByte = code.Address; else entry.OneByte = code.Address;
        return info.Code[two ? 1 : 0] = code;
    }

    public static bool Test(uint r, uint s) => ExecMatch(RegExpThis(r), ToStr(s));

    /// <summary>RegExpBuiltinExec up to the result: the match is in Captures.</summary>
    static bool ExecMatch(uint r, uint subject)
    {
        RegExpInfo info = RegExpOf(r);
        bool uses = (info.Flags & (RegExpFlags.Global | RegExpFlags.Sticky)) != 0;
        uint last = Heap.At(r, JSObj.kHeader + 4);
        int from = !uses ? 0 : Num.IsSmi(last) ? Math.Max(0, Num.ToInt(last)) : (int)Math.Clamp(ToNumber(last), 0, int.MaxValue);
        bool matched = Match(info, subject, from);
        if (uses) Heap.At(r, JSObj.kHeader + 4) = matched ? (uint)Captures[1] << 1 : 0;
        return matched;
    }

    static uint MatchResult(RegExpInfo info, uint subject)
    {
        int n = info.Captures + 1;
        int* at = stackalloc int[Math.Min(2 * n, 2048)];
        for (int i = 0; i < 2 * n; i++) at[i] = Captures[i];
        uint e = FixedArrays.New(n, Odd.Undefined);
        uint a = Heap.Alloc(JSObj.kArraySize + 12);
        Heap.At(a, 0) = Map.RegExpResult; Heap.At(a, JSObj.kProperties) = 0; Heap.At(a, JSObj.kElements) = e; Heap.At(a, JSObj.kArrayLength) = (uint)n << 1;
        Heap.At(a, JSObj.kArraySize) = (uint)at[0] << 1; Heap.At(a, JSObj.kArraySize + 4) = subject; Heap.At(a, JSObj.kArraySize + 8) = Odd.Undefined;
        for (int i = 0; i < n; i++) if (at[2 * i] >= 0) Heap.Store(e, FixedArrays.kHeader + 4 * i, Str.Slice(subject, at[2 * i], at[2 * i + 1]));
        return a;
    }

    static uint RegExpThis(uint r) => !Num.IsSmi(r) && Map.Type(r) == InstanceType.JSRegExp ? r : throw new JsError("TypeError: not a RegExp");
    static uint ThisString(uint s) => Str.Is(s) ? s : s == Odd.Undefined || s == Odd.Null ? throw new JsError("TypeError: String.prototype method called on null or undefined") : ToStr(s);

    // ---- The built-ins -------------------------------------------------------------------------------------------

    static int Integer(uint v, int missing)
    {
        if (Num.IsSmi(v)) return Num.ToInt(v);
        if (v == Odd.Undefined) return missing;
        double d = ToNumber(v);
        return double.IsNaN(d) ? 0 : (int)Math.Clamp(Math.Truncate(d), int.MinValue, int.MaxValue);
    }
    static int Relative(uint v, int missing, int n) { int i = Integer(v, missing); return i < 0 ? Math.Max(0, n + i) : Math.Min(n, i); }

    static uint CallWith(uint f, uint receiver, uint a, uint b = 1, uint c = 1)
    {
        uint* t = Heap.JsStackTop;
        t[0] = receiver; t[1] = a; t[2] = b == 1 ? 0 : b; t[3] = c == 1 ? 0 : c;
        int n = c != 1 ? 4 : b != 1 ? 3 : 2;
        Heap.JsStackTop += n;
        uint r = Call(f, t, n);
        Heap.JsStackTop = t;
        return r;
    }

    public static uint CallBuiltin(Builtin b, uint function, uint* args, int argc, bool construct = false)
    {
        uint self = args[0], a = argc > 1 ? args[1] : Odd.Undefined, a2 = argc > 2 ? args[2] : Odd.Undefined;
        switch (b)
        {
            case Builtin.FunctionCall:
            {
                uint* inner = Heap.JsStackTop;
                int n = Math.Max(1, argc - 1);
                Heap.JsStackTop += n;
                inner[0] = Odd.Undefined;
                for (int i = 1; i < argc; i++) inner[i - 1] = args[i];
                uint r = Call(self, inner, n);
                Heap.JsStackTop = inner;
                return r;
            }
            case Builtin.FunctionApply:
            {
                uint* inner = Heap.JsStackTop;
                int n = a2 == Odd.Undefined || a2 == Odd.Null ? 0 : (int)Heap.At(a2, JSObj.kArrayLength) >> 1;
                Heap.JsStackTop += n + 1;
                inner[0] = a;
                for (int i = 0; i < n; i++) { uint v = Heap.At(Heap.At(a2, JSObj.kElements), FixedArrays.kHeader + 4 * i); inner[i + 1] = v == Odd.Hole ? Odd.Undefined : v; }
                uint r = Call(self, inner, n + 1);
                Heap.JsStackTop = inner;
                return r;
            }
            case Builtin.CharCodeAt: { self = ThisString(self); int i = Integer(a, 0); return (uint)i < (uint)Str.Length(self) ? (uint)Str.CharAt(self, i) << 1 : Num.Box(double.NaN); }
            case Builtin.CharAt: { self = ThisString(self); int i = Integer(a, 0); return (uint)i < (uint)Str.Length(self) ? Str.FromCode(Str.CharAt(self, i)) : Roots2.EmptyString; }
            case Builtin.Slice: return Slice(ThisString(self), a, a2);
            case Builtin.Substring: { self = ThisString(self); int n = Str.Length(self), x = Math.Clamp(Integer(a, 0), 0, n), y = Math.Clamp(Integer(a2, n), 0, n); return Str.Slice(self, Math.Min(x, y), Math.Max(x, y)); }
            case Builtin.Substr: { self = ThisString(self); int n = Str.Length(self), x = Relative(a, 0, n); return Str.Slice(self, x, (int)Math.Min(n, x + (long)Math.Max(0, Integer(a2, n)))); }
            case Builtin.IndexOf: return Num.From(Str.IndexOf(ThisString(self), ToStr(a), Math.Max(0, Integer(a2, 0))));
            case Builtin.LastIndexOf: return Num.From(Str.LastIndexOf(ThisString(self), ToStr(a), Math.Max(0, Integer(a2, int.MaxValue))));
            case Builtin.Split: return Split(ThisString(self), a, a2 == Odd.Undefined ? int.MaxValue : Integer(a2, 0));
            case Builtin.Replace: return Replace(ThisString(self), a, a2);
            case Builtin.Match:
            {
                self = ThisString(self);
                uint r = !Num.IsSmi(a) && Map.Type(a) == InstanceType.JSRegExp ? a : NewRegExp(Describe(a), RegExpFlags.None);
                RegExpInfo info = RegExpOf(r);
                if (!info.Flags.HasFlag(RegExpFlags.Global)) return ExecMatch(r, self) ? MatchResult(info, self) : Odd.Null;
                uint list = JSObj.NewArray(0, 0);
                for (int at = 0; Match(info, self, at);) { int x = Captures[0], y = Captures[1]; at = y == x ? y + 1 : y; Push(list, Str.Slice(self, x, y)); }
                SetNamed(r, s_lastIndex, 0);
                return Heap.At(list, JSObj.kArrayLength) == 0 ? Odd.Null : list;
            }
            case Builtin.ToLowerCase: return Str.From(Str.ToString(ThisString(self)).ToLowerInvariant());
            case Builtin.ToUpperCase: return Str.From(Str.ToString(ThisString(self)).ToUpperInvariant());
            case Builtin.Trim: return Str.From(Str.ToString(ThisString(self)).Trim());
            case Builtin.FromCharCode:
            {
                if (argc == 2) return Str.FromCode((ushort)ToInt32(a));
                var text = new char[argc - 1];
                for (int i = 1; i < argc; i++) text[i - 1] = (char)ToInt32(args[i]);
                return Str.From(text);
            }
            case Builtin.StringConstructor: return construct ? throw new NotSupportedException("new String") : argc > 1 ? ToStr(a) : Roots2.EmptyString;

            case Builtin.Push: { uint n = Heap.At(self, JSObj.kArrayLength); for (int i = 1; i < argc; i++) n = Push(self, args[i]); return n; }
            case Builtin.Pop: return Pop(self);
            case Builtin.ArraySlice:
            {
                int n = (int)Heap.At(self, JSObj.kArrayLength) >> 1, x = Relative(a, 0, n), y = Math.Max(x, Relative(a2, n, n));
                uint r = JSObj.NewArray(y - x, y - x);
                CopyElements(self, x, r, 0, y - x);
                return r;
            }
            case Builtin.Shift:
            {
                uint r = Heap.At(self, JSObj.kArrayLength) == 0 ? Odd.Undefined : Heap.At(Heap.At(self, JSObj.kElements), FixedArrays.kHeader);
                Splice(self, 0, 1, null, 0);
                return r == Odd.Hole ? Odd.Undefined : r;
            }
            case Builtin.Unshift: Splice(self, 0, 0, args + 1, argc - 1); return Heap.At(self, JSObj.kArrayLength);
            case Builtin.Splice:
            {
                int n = (int)Heap.At(self, JSObj.kArrayLength) >> 1, x = Relative(a, 0, n);
                int count = argc == 1 ? 0 : argc == 2 ? n - x : Math.Clamp((int)Math.Clamp(ToNumber(a2), 0, int.MaxValue), 0, n - x);
                uint r = JSObj.NewArray(count, count);
                CopyElements(self, x, r, 0, count);
                Splice(self, x, count, args + 3, Math.Max(0, argc - 3));
                return r;
            }
            case Builtin.ArrayIndexOf:
            {
                int n = (int)Heap.At(self, JSObj.kArrayLength) >> 1;
                uint e = Heap.At(self, JSObj.kElements);
                for (int i = Relative(a2, 0, n); i < n; i++) if (StrictEquals(Heap.At(e, FixedArrays.kHeader + 4 * i), a)) return (uint)i << 1;
                return unchecked((uint)-2);
            }
            case Builtin.Join: return Join(self, a == Odd.Undefined ? "," : Describe(a));
            case Builtin.ArrayMap or Builtin.ForEach:
            {
                int n = (int)Heap.At(self, JSObj.kArrayLength) >> 1;
                uint r = b == Builtin.ArrayMap ? JSObj.NewArray(n, n) : Odd.Undefined;
                for (int i = 0; i < n && i < (int)Heap.At(self, JSObj.kArrayLength) >> 1; i++)
                {
                    uint v = Heap.At(Heap.At(self, JSObj.kElements), FixedArrays.kHeader + 4 * i);
                    if (v == Odd.Hole) continue;
                    v = CallWith(a, a2, v, (uint)i << 1, self);
                    if (r != Odd.Undefined) Heap.Store(Heap.At(r, JSObj.kElements), FixedArrays.kHeader + 4 * i, v);
                }
                return r;
            }
            case Builtin.Concat:
            {
                uint r = JSObj.NewArray(0, 0);
                for (int i = 0; i < argc; i++)
                    if (!Num.IsSmi(args[i]) && Map.Type(args[i]) == InstanceType.JSArray) for (int j = 0; j < (int)Heap.At(args[i], JSObj.kArrayLength) >> 1; j++) Push(r, Heap.At(Heap.At(args[i], JSObj.kElements), FixedArrays.kHeader + 4 * j));
                    else Push(r, args[i]);
                return r;
            }
            case Builtin.IsArray: return Odd.Bool(!Num.IsSmi(a) && Map.Type(a) == InstanceType.JSArray);
            case Builtin.ArrayConstructor:
            {
                if (argc == 2 && Num.IsSmi(a)) return Num.ToInt(a) >= 0 ? JSObj.NewArray(Num.ToInt(a), Num.ToInt(a)) : throw new JsError("RangeError: Invalid array length");
                uint r = JSObj.NewArray(0, argc - 1);
                for (int i = 1; i < argc; i++) Push(r, args[i]);
                return r;
            }

            case Builtin.Exec: { RegExpThis(self); a = ToStr(a); return ExecMatch(self, a) ? MatchResult(RegExpOf(self), a) : Odd.Null; }
            case Builtin.Test: { RegExpThis(self); return Odd.Bool(ExecMatch(self, ToStr(a))); }
            case Builtin.RegExpConstructor:
            {
                bool copy = !Num.IsSmi(a) && Map.Type(a) == InstanceType.JSRegExp;
                string flags = a2 != Odd.Undefined ? Describe(a2) : copy ? Str.ToString(RegExpOf(a).FlagsString) : "";
                return NewRegExp(copy ? RegExpOf(a).Source : a == Odd.Undefined ? "" : Describe(a), RegExpFlagsExtensions.FromString(flags) ?? throw new JsError($"SyntaxError: Invalid flags supplied to RegExp constructor '{flags}'"));
            }

            case Builtin.HasOwnProperty: return Odd.Bool(HasOwn(self, a));
            case Builtin.ObjectToString:
                return Str.From(self == Odd.Undefined ? "[object Undefined]" : self == Odd.Null ? "[object Null]" : Num.IsNumber(self) ? "[object Number]" : Str.Is(self) ? "[object String]" : Map.Type(self) switch
                {
                    InstanceType.JSArray => "[object Array]", InstanceType.JSFunction => "[object Function]", InstanceType.JSRegExp => "[object RegExp]", InstanceType.Oddball => "[object Boolean]",
                    _ => InstanceOf(self, LoadGlobal(Str.Intern("Error"))) ? "[object Error]" : "[object Object]",
                });
            case Builtin.Create: return a2 == Odd.Undefined ? NewWithPrototype(a) : throw new NotSupportedException("Object.create with descriptors");
            case Builtin.SetPrototypeOf: if (!Num.IsSmi(a) && Map.Type(a) >= InstanceType.JSObject) SetPrototype(a, a2); return a;
            case Builtin.DefineProperty:
            {
                uint descriptor = argc > 3 ? args[3] : Odd.Undefined;
                if (Has(descriptor, Str.Intern("get")) || Has(descriptor, Str.Intern("set"))) throw new NotSupportedException("an accessor");
                if (!ToBoolean(GetNamed(descriptor, Str.Intern("enumerable")))) s_hidden.Add(ToName(a2, add: true));
                SetKeyed(a, a2, GetNamed(descriptor, Str.Intern("value")));
                return a;
            }
            case Builtin.Assign:
                for (int i = 2; i < argc; i++)
                {
                    if (Num.IsSmi(args[i]) || Map.Type(args[i]) < InstanceType.JSObject) continue;
                    var keys = new List<uint>();
                    OwnKeys(args[i], keys);
                    foreach (uint k in keys) SetKeyed(a, k, GetKeyed(args[i], k));
                }
                return a;
            case Builtin.Keys:
            {
                var keys = new List<uint>();
                if (Num.IsSmi(a) || Map.Type(a) < InstanceType.JSObject) throw new NotSupportedException("Object.keys of a primitive");
                OwnKeys(a, keys);
                uint e = ToFixedArray(keys), r = JSObj.NewArray(0, 0);
                Heap.Store(r, JSObj.kElements, e); Heap.At(r, JSObj.kArrayLength) = (uint)keys.Count << 1;
                return r;
            }
            case Builtin.ObjectConstructor: return a == Odd.Undefined || a == Odd.Null ? NewWithPrototype(Roots2.ObjectPrototype) : ToObject(a);
            case Builtin.ErrorConstructor: return NewError(function, a);

            case Builtin.Print: Console.WriteLine(string.Join(" ", Enumerable.Range(1, argc - 1).Select(i => Describe(args[i])))); return Odd.Undefined;
            case Builtin.ParseInt:
            {
                if (Num.IsSmi(a) && a2 == Odd.Undefined) return a;
                string text = Describe(a).Trim();
                int radix = Integer(a2, 0), i = 0;
                bool negative = text.Length > 0 && text[0] == '-';
                if (text.Length > 0 && text[0] is '-' or '+') i++;
                if (radix is 0 or 16 && text.AsSpan(Math.Min(i, text.Length)).StartsWith("0x", StringComparison.OrdinalIgnoreCase)) { i += 2; radix = 16; }
                if (radix == 0) radix = 10;
                int start = i;
                double v = 0;
                for (; i < text.Length; i++)
                {
                    int d = char.IsAsciiDigit(text[i]) ? text[i] - '0' : char.IsAsciiLetter(text[i]) ? (text[i] | 32) - 'a' + 10 : 99;
                    if (d >= radix) break;
                    v = v * radix + d;
                }
                if (i == start || radix is < 2 or > 36) return Num.Box(double.NaN);
                if (radix == 10 && i - start > 15) v = double.Parse(text.AsSpan(start, i - start), CultureInfo.InvariantCulture);
                return Num.From(negative ? -v : v);
            }
            case Builtin.ParseFloat:
            {
                string s = Describe(a).Trim();
                int end = 0;
                while (end < s.Length && (char.IsAsciiDigit(s[end]) || s[end] is '.' or 'e' or 'E' || (s[end] is '+' or '-' && (end == 0 || s[end - 1] is 'e' or 'E')))) end++;
                for (; end > 0; end--) if (double.TryParse(s.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return Num.From(v);
                return Num.Box(s.StartsWith("Infinity", StringComparison.Ordinal) ? double.PositiveInfinity : double.NaN);
            }
        }
        throw new NotSupportedException("builtin " + b);
    }

    static void CopyElements(uint from, int at, uint to, int toAt, int n)
    {
        uint e = Heap.At(from, JSObj.kElements), t = Heap.At(to, JSObj.kElements);
        for (int i = 0; i < n; i++) Heap.Store(t, FixedArrays.kHeader + 4 * (toAt + i), Heap.At(e, FixedArrays.kHeader + 4 * (at + i)));
    }

    public static uint Slice(uint s, uint from, uint to) { int n = Str.Length(s); return Str.Slice(s, Relative(from, 0, n), Relative(to, n, n)); }

    public static uint Join(uint array, string separator)
    {
        var b = new StringBuilder();
        for (int i = 0; i < (int)Heap.At(array, JSObj.kArrayLength) >> 1; i++)
        {
            if (i > 0) b.Append(separator);
            uint v = Heap.At(Heap.At(array, JSObj.kElements), FixedArrays.kHeader + 4 * i);
            if (v != Odd.Undefined && v != Odd.Null && v != Odd.Hole) b.Append(Describe(v));
        }
        return Str.From(b.ToString());
    }

    static uint Split(uint s, uint separator, int limit)
    {
        uint list = JSObj.NewArray(0, 0);
        if (separator == Odd.Undefined) { Push(list, s); return list; }
        int n = Str.Length(s), from = 0;
        bool Add(uint part) { if (Heap.At(list, JSObj.kArrayLength) >> 1 >= (uint)limit) return false; Push(list, part); return true; }
        if (!Num.IsSmi(separator) && Map.Type(separator) == InstanceType.JSRegExp)
        {
            RegExpInfo info = RegExpOf(separator);
            if (n == 0) { if (!Match(info, s, 0)) Add(s); return list; }
            var captures = new int[2 * (info.Captures + 1)];
            for (int at = 0; at < n && Match(info, s, at);)
            {
                new Span<int>(Captures, captures.Length).CopyTo(captures);
                int x = captures[0], y = captures[1];
                if (x >= n) break;
                if (y == from && x == y) { at++; continue; }          // an empty match where the last part ended
                if (!Add(Str.Slice(s, from, x))) return list;
                for (int c = 1; c <= info.Captures; c++) if (!Add(captures[2 * c] < 0 ? Odd.Undefined : Str.Slice(s, captures[2 * c], captures[2 * c + 1]))) return list;
                from = y; at = y == x ? y + 1 : y;
            }
            Add(Str.Slice(s, from, n));
            return list;
        }
        separator = ToStr(separator);
        int m = Str.Length(separator);
        if (m == 0) { for (int i = 0; i < n; i++) Add(Str.Slice(s, i, i + 1)); return list; }
        for (int i; (i = Str.IndexOf(s, separator, from)) >= 0; from = i + m) if (!Add(Str.Slice(s, from, i))) return list;
        Add(Str.Slice(s, from, n));
        return list;
    }

    static uint Replace(uint s, uint pattern, uint with)
    {
        bool function = !Num.IsSmi(with) && Map.Type(with) == InstanceType.JSFunction;
        string replacement = function ? "" : Describe(with);
        bool regExp = !Num.IsSmi(pattern) && Map.Type(pattern) == InstanceType.JSRegExp;
        RegExpInfo? info = regExp ? RegExpOf(pattern) : null;
        int groups = info?.Captures ?? 0, n = Str.Length(s), from = 0;
        var at = new int[2 * (groups + 1)];
        StringBuilder? b = null;
        if (!regExp) pattern = ToStr(pattern);
        bool global = info is not null && info.Flags.HasFlag(RegExpFlags.Global);
        if (global) SetNamed(pattern, s_lastIndex, 0);
        for (int start = 0; start <= n;)
        {
            if (!regExp)
            {
                at[0] = Str.IndexOf(s, pattern, 0);
                if (at[0] < 0) break;
                at[1] = at[0] + Str.Length(pattern);
            }
            else if (!(global ? Match(info!, s, start) : ExecMatch(pattern, s))) break;
            else new Span<int>(Captures, at.Length).CopyTo(at);
            b ??= new StringBuilder();
            b.Append(Str.ToString(Str.Slice(s, from, at[0])));
            string? Group(int g) => at[2 * g] < 0 ? null : Str.ToString(Str.Slice(s, at[2 * g], at[2 * g + 1]));
            if (function)
            {
                uint* t = Heap.JsStackTop;
                int argc = groups + 4;
                Heap.JsStackTop += argc;
                new Span<uint>(t, argc).Fill(Odd.Undefined);
                for (int g = 0; g <= groups; g++) if (at[2 * g] >= 0) t[g + 1] = Str.Slice(s, at[2 * g], at[2 * g + 1]);
                t[groups + 2] = (uint)at[0] << 1; t[groups + 3] = s;
                b.Append(Describe(Call(with, t, argc)));
                Heap.JsStackTop = t;
            }
            else
            {
                // GetSubstitution
                for (int i = 0; i < replacement.Length; i++)
                {
                    char c = replacement[i], d = i + 1 < replacement.Length ? replacement[i + 1] : '\0';
                    if (c != '$') { b.Append(c); continue; }
                    if (d == '$') { b.Append('$'); i++; }
                    else if (d == '&') { b.Append(Group(0)); i++; }
                    else if (d == '`') { b.Append(Str.ToString(Str.Slice(s, 0, at[0]))); i++; }
                    else if (d == '\'') { b.Append(Str.ToString(Str.Slice(s, at[1], n))); i++; }
                    else if (char.IsAsciiDigit(d))
                    {
                        int g = d - '0', used = 1;
                        if (i + 2 < replacement.Length && char.IsAsciiDigit(replacement[i + 2]) && g * 10 + replacement[i + 2] - '0' is var two && two > 0 && two <= groups) { g = two; used = 2; }
                        if (g == 0 || g > groups) b.Append('$'); else { b.Append(Group(g)); i += used; }
                    }
                    else b.Append('$');
                }
            }
            from = at[1];
            start = at[1] == at[0] ? at[1] + 1 : at[1];
            if (!global) break;
        }
        if (b is null) return s;
        b.Append(Str.ToString(Str.Slice(s, from, n)));
        return Str.From(b.ToString());
    }
}
