// Object layouts (words of 4 bytes, V8's order: map, properties-or-hash, elements,
// then the class's fields and the in-object properties), hidden classes and
// strings. The parts of a Map the collector and generated code read are in the
// heap; descriptors and transitions are .NET objects (MapInfo) in the prototype.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace V8Sharp.NativeHeap;

enum InstanceType : uint
{
    Map, Oddball, Filler, FreeSpace, HeapNumber,
    // bit 0: two-byte; +2: internalized; bit 4: a part of another string
    OneByteString = 12, TwoByteString = 13, OneByteInternalized = 14, TwoByteInternalized = 15,
    FirstWithPointers = 16,
    OneByteSliced = 16, TwoByteSliced = 17,
    FixedArray = 18, Cell = 19, JSObject = 20, JSArray = 21, JSFunction = 22, JSRegExp = 23,
}

static unsafe class Map
{
    // {map, type | size in bytes << 16 (0: the object has a length), info index, prototype}
    public const int kTypeAndSize = 4, kInfo = 8, kPrototype = 12, kSize = 16;
    public static readonly List<MapInfo> Infos = [];
    public static uint Meta, OddballMap, OneWordFiller, FreeSpace, HeapNumber, OneByte, TwoByte, OneByteInt, TwoByteInt, FixedArray, Cell, Array, Function, OneByteSliced, TwoByteSliced, RegExp, RegExpResult;

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint TypeOf(uint map) => *(ushort*)(Heap.Base + map - 1 + kTypeAndSize);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static InstanceType Type(uint obj) => (InstanceType)TypeOf(Heap.At(obj, 0));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static MapInfo InfoOf(uint map) => CollectionsMarshal.AsSpan(Infos)[(int)Heap.At(map, kInfo) >> 1];
    public static bool IsMap(uint v) => (v & 1) != 0 && *(uint*)(Heap.Base + v - 1) == Meta;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int SizeOf(byte* o)
    {
        uint w = *(uint*)(Heap.Base + *(uint*)o - 1 + kTypeAndSize);
        return (w >> 16) != 0 ? (int)(w >> 16) : VariableSize(o, (InstanceType)w);
    }

    static int VariableSize(byte* o, InstanceType type) => type switch
    {
        InstanceType.FixedArray => FixedArrays.kHeader + 4 * (int)(((uint*)o)[1] >> 1),
        InstanceType.FreeSpace => (int)((uint*)o)[1],
        InstanceType.OneByteString or InstanceType.OneByteInternalized => (Str.kChars + (int)(((uint*)o)[2] >> 1) + 3) & ~3,
        InstanceType.TwoByteString or InstanceType.TwoByteInternalized => (Str.kChars + 2 * (int)(((uint*)o)[2] >> 1) + 3) & ~3,
        _ => throw new InvalidOperationException($"no size: {type}"),
    };

    public static uint New(InstanceType type, int size, uint prototype, int inObject = 0, int header = 0)
    {
        uint m = Heap.AllocPermanent(kSize);
        if (Meta == 0) Meta = m;
        Heap.At(m, 0) = Meta;
        Heap.At(m, kTypeAndSize) = (uint)type | (uint)size << 16;
        Heap.At(m, kInfo) = (uint)Infos.Count << 1;
        Heap.At(m, kPrototype) = 0;
        Heap.Store(m, kPrototype, prototype);
        Infos.Add(new MapInfo(m, type, header, inObject));
        return m;
    }
}

/// <summary>A hidden class: its descriptors and transitions.</summary>
sealed class MapInfo(uint map, InstanceType type, int header, int inObject)
{
    public readonly uint Map = map;
    public readonly InstanceType Type = type;
    public readonly int Header = header;
    public int InObject = inObject;
    public uint[] Names = [];
    public int Count;
    Dictionary<uint, int>? _index;
    public readonly Dictionary<uint, MapInfo> Transitions = [];
    public MapInfo? Parent;
    /// <summary>The map of an object used as a prototype, whose properties (or their absence) code or the stub cache rely on (V8: a prototype validity cell).</summary>
    public bool Folded { get; private set; }
    public readonly Dependents Properties = new(), Stores = new(), Stable = new();
    /// <summary>No object has left this map for another (V8: Map::is_stable).</summary>
    public bool IsStable { get; private set; } = true;
    public void Fold() { if (Folded) return; Folded = true; StubCache.ClearStores(); Stores.Invalidate("a store to a prototype"); }
    public void Changed() { if (!Folded) return; Folded = false; StubCache.Clear(); Properties.Invalidate("a prototype"); }
    public void Leave() { if (!IsStable) return; IsStable = false; Stable.Invalidate("a stable map"); }
    public int Constructions;                               // in-object slack tracking, on a constructor's initial map

    public uint Prototype { get => Heap.At(Map, NativeHeap.Map.kPrototype); set => Heap.Store(Map, NativeHeap.Map.kPrototype, value); }
    public int Size => (int)(Heap.At(Map, NativeHeap.Map.kTypeAndSize) >> 16);

    public int Find(uint name)
    {
        if (Count <= 8) return Names.AsSpan(0, Count).IndexOf(name);
        if (_index is null) { _index = []; for (int i = 0; i < Count; i++) _index[Names[i]] = i; }
        return _index.GetValueOrDefault(name, -1);
    }

    /// <summary>Map::TransitionToDataProperty.</summary>
    public MapInfo With(uint name)
    {
        if (Transitions.TryGetValue(name, out MapInfo? to)) return to;
        uint m = NativeHeap.Map.New(Type, Size, Prototype, InObject, Header);
        to = NativeHeap.Map.InfoOf(m);
        to.Names = new uint[Count + 1];
        Names.AsSpan(0, Count).CopyTo(to.Names);
        to.Names[Count] = name;
        to.Count = Count + 1;
        to.Parent = this;
        Transitions.Add(name, to);
        return to;
    }

    /// <summary>The map of an object of this map without one of its properties (V8 makes the object slow, or steps back a transition).</summary>
    public MapInfo Without(uint name)
    {
        if (Parent is not null && Names[Count - 1] == name) return Parent;
        MapInfo m = this;
        while (m.Parent is not null) m = m.Parent;
        for (int i = m.Count; i < Count; i++) if (Names[i] != name) m = m.With(Names[i]);
        return m;
    }

    /// <summary>Map::CompleteInobjectSlackTracking: the unused in-object words of the whole tree go; in existing objects they hold fillers.</summary>
    public void ShrinkTo(int inObject)
    {
        StubCache.Clear();
        InObject = inObject;
        ref uint w = ref Heap.At(Map, NativeHeap.Map.kTypeAndSize);
        w = w & 0xFFFF | (uint)(Header + 4 * inObject) << 16;
        foreach (MapInfo t in Transitions.Values) t.ShrinkTo(inObject);
    }
    public int MaxUsed() { int n = Count; foreach (MapInfo t in Transitions.Values) n = Math.Max(n, t.MaxUsed()); return n; }
}

static unsafe class FixedArrays
{
    public const int kLength = 4, kHeader = 8;
    public static uint New(int length, uint fill)
    {
        uint a = Heap.Alloc(kHeader + 4 * length);
        Heap.At(a, 0) = Map.FixedArray; Heap.At(a, kLength) = (uint)length << 1;
        new Span<uint>(Heap.Address(a) + kHeader, length).Fill(fill);
        return a;
    }
    public static int Length(uint a) => (int)Heap.At(a, kLength) >> 1;
    public static uint Grow(uint a, int length)
    {
        uint b = New(length, Odd.Hole);                     // (the allocation may move nothing: a is pinned by this frame)
        int n = Math.Min(Length(a), length);
        if (Heap.IsYoung(b)) Unsafe.CopyBlock(Heap.Address(b) + kHeader, Heap.Address(a) + kHeader, (uint)n * 4);
        else for (int i = 0; i < n; i++) Heap.Store(b, kHeader + 4 * i, Heap.At(a, kHeader + 4 * i));
        return b;
    }
}

static unsafe class Odd
{
    public static uint Undefined, Null, True, False, Hole;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint Bool(bool b) => b ? True : False;
}

static unsafe class JSObj
{
    public const int kProperties = 4, kElements = 8, kHeader = 12, kArrayLength = 12, kArraySize = 16;
    // JSFunction: the function's index (Smi), its context, its prototype or initial map
    public const int kFunctionId = 12, kContext = 16, kPrototypeOrMap = 20, kFunctionSize = 24;

    public static uint New(MapInfo map)
    {
        int size = map.Size;
        uint o = Heap.Alloc(size);
        Heap.At(o, 0) = map.Map; Heap.At(o, kProperties) = 0; Heap.At(o, kElements) = Roots2.EmptyArray;
        new Span<uint>(Heap.Address(o) + kHeader, (size - kHeader) / 4).Fill(Map.OneWordFiller);
        return o;
    }

    public static uint NewArray(int length, int capacity)
    {
        uint e = capacity == 0 ? Roots2.EmptyArray : FixedArrays.New(capacity, Odd.Hole);
        uint a = Heap.Alloc(kArraySize);
        Heap.At(a, 0) = Map.Array; Heap.At(a, kProperties) = 0; Heap.At(a, kElements) = e; Heap.At(a, kArrayLength) = (uint)length << 1;
        return a;
    }

    public static uint NewFunction(FunctionInfo f, uint context, uint map)
    {
        uint o = Heap.Alloc(kFunctionSize);
        Heap.At(o, 0) = map; Heap.At(o, kProperties) = 0; Heap.At(o, kElements) = Roots2.EmptyArray;
        Heap.At(o, kFunctionId) = (uint)f.Id << 1; Heap.At(o, kContext) = context; Heap.At(o, kPrototypeOrMap) = Odd.Hole;
        if (++f.Closures == 1)
        {
            f.ClosureCell = Heap.AllocPermanent(8);
            Heap.At(f.ClosureCell, 0) = Map.Cell;
            Heap.Store(f.ClosureCell, 4, o);
        }
        else if (f.Closures == 2) f.OnlyClosure.Invalidate("a second closure");
        return o;
    }
}

static class Roots2 { public static uint EmptyArray, EmptyString, ObjectPrototype, FunctionPrototype, ArrayPrototype, StringPrototype, RegExpPrototype, ErrorPrototype; }

static unsafe class Num
{
    public const int kValue = 4, kSize = 12;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool IsSmi(uint v) => (v & 1) == 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int ToInt(uint smi) => (int)smi >> 1;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool FitsSmi(int i) => (i << 1 >> 1) == i;
    public static uint From(int i) => FitsSmi(i) ? (uint)(i << 1) : Box(i);
    public static uint From(double d) { int i = (int)d; return i == d && FitsSmi(i) && (i != 0 || !double.IsNegative(d)) ? (uint)(i << 1) : Box(d); }
    public static uint Box(double d) { uint n = Heap.Alloc(kSize); Heap.At(n, 0) = Map.HeapNumber; Unsafe.WriteUnaligned(Heap.Address(n) + kValue, d); return n; }
    public static bool IsNumber(uint v) => IsSmi(v) || Heap.At(v, 0) == Map.HeapNumber;
    public static double Value(uint v) => IsSmi(v) ? ToInt(v) : Unsafe.ReadUnaligned<double>(Heap.Address(v) + kValue);
}

/// <summary>Strings: sequential {map, hash, length, characters}, or a part of one {map, 0, length, parent, offset}. Property names are internalized.</summary>
static unsafe class Str
{
    public const int kHash = 4, kLength = 8, kChars = 12, kParent = 12, kOffset = 16, kSlicedSize = 20, kMinSliced = 13;
    static uint[] s_table = new uint[1 << 14];
    static int s_count;

    public static bool Is(uint v) => (v & 1) != 0 && Map.Type(v) is >= InstanceType.OneByteString and <= InstanceType.TwoByteSliced;
    public static bool IsInternalized(uint v) => (v & 1) != 0 && Map.Type(v) is InstanceType.OneByteInternalized or InstanceType.TwoByteInternalized;
    public static bool IsTwoByte(uint s) => ((uint)Map.Type(s) & 1) != 0;
    public static int Length(uint s) => (int)Heap.At(s, kLength) >> 1;

    /// <summary>The characters. They stay where they are until the next allocation in the heap.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Chars(uint s, out bool twoByte)
    {
        InstanceType type = Map.Type(s);
        twoByte = ((uint)type & 1) != 0;
        if (type < InstanceType.OneByteSliced) return Heap.Address(s) + kChars;
        return Heap.Address(Heap.At(s, kParent)) + kChars + ((int)Heap.At(s, kOffset) >> 1 << (twoByte ? 1 : 0));
    }
    public static char CharAt(uint s, int i) { byte* p = Chars(s, out bool two); return two ? ((char*)p)[i] : (char)p[i]; }
    public static string ToString(uint s) { byte* p = Chars(s, out bool two); return two ? new string((char*)p, 0, Length(s)) : System.Text.Encoding.Latin1.GetString(p, Length(s)); }

    public static uint New(int length, bool twoByte)
    {
        uint s = Heap.Alloc((kChars + (length << (twoByte ? 1 : 0)) + 3) & ~3);
        Heap.At(s, 0) = twoByte ? Map.TwoByte : Map.OneByte; Heap.At(s, kHash) = 0; Heap.At(s, kLength) = (uint)length << 1;
        return s;
    }

    public static uint From(ReadOnlySpan<char> text)
    {
        if (text.Length == 0 && Roots2.EmptyString != 0) return Roots2.EmptyString;
        bool two = text.ContainsAnyExceptInRange('\0', '\xFF');
        uint s = New(text.Length, two);
        if (two) text.CopyTo(new Span<char>(Heap.Address(s) + kChars, text.Length));
        else System.Text.Encoding.Latin1.GetBytes(text, new Span<byte>(Heap.Address(s) + kChars, text.Length));
        return s;
    }

    /// <summary>A string of one character (Latin-1 ones are shared: V8's single_character_string_table).</summary>
    public static uint FromCode(int c)
    {
        if (c < 256) return Stubs.SingleCharacters[c] != 0 ? Stubs.SingleCharacters[c] : Stubs.SingleCharacters[c] = Intern(((char)c).ToString());
        return From([(char)c]);
    }

    /// <summary>Factory::NewProperSubString.</summary>
    public static uint Slice(uint s, int from, int to)
    {
        int n = to - from;
        if (n <= 0) return Roots2.EmptyString;
        if (from == 0 && to == Length(s)) return s;
        if (n == 1) return FromCode(CharAt(s, from));
        bool two;
        if (n >= kMinSliced)
        {
            uint r = Heap.Alloc(kSlicedSize);
            two = IsTwoByte(s);
            uint parent = s;
            int offset = from;
            if (Map.Type(s) >= InstanceType.OneByteSliced) { parent = Heap.At(s, kParent); offset += (int)Heap.At(s, kOffset) >> 1; }
            Heap.At(r, 0) = two ? Map.TwoByteSliced : Map.OneByteSliced; Heap.At(r, kHash) = 0; Heap.At(r, kLength) = (uint)n << 1;
            Heap.At(r, kParent) = parent; Heap.At(r, kOffset) = (uint)offset << 1;
            return r;
        }
        byte* p = Chars(s, out two);
        if (two) { char* copy = stackalloc char[kMinSliced]; new Span<char>((char*)p + from, n).CopyTo(new Span<char>(copy, n)); return From(new ReadOnlySpan<char>(copy, n)); }
        uint t = New(n, false);
        p = Chars(s, out _);                                // (the allocation may have moved an unpinned parent)
        Unsafe.CopyBlockUnaligned(Heap.Address(t) + kChars, p + from, (uint)n);
        return t;
    }

    static void CopyTo(uint s, byte* to, bool twoByte)
    {
        byte* p = Chars(s, out bool two);
        int n = Length(s);
        if (two == twoByte) Unsafe.CopyBlockUnaligned(to, p, (uint)(n << (two ? 1 : 0)));
        else if (twoByte) for (int i = 0; i < n; i++) ((char*)to)[i] = (char)p[i];
        else for (int i = 0; i < n; i++) to[i] = (byte)((char*)p)[i];
    }

    public static uint Concat(uint a, uint b)
    {
        int n = Length(a), m = Length(b);
        if (n == 0) return b;
        if (m == 0) return a;
        bool two = IsTwoByte(a) || IsTwoByte(b);
        uint r = New(n + m, two);
        CopyTo(a, Heap.Address(r) + kChars, two);
        CopyTo(b, Heap.Address(r) + kChars + (n << (two ? 1 : 0)), two);
        return r;
    }

    public static bool Equals(uint a, uint b)
    {
        if (a == b) return true;
        int n = Length(a);
        if (n != Length(b) || (IsInternalized(a) && IsInternalized(b))) return false;
        byte* p = Chars(a, out bool ta), q = Chars(b, out bool tb);
        if (ta == tb) return new ReadOnlySpan<byte>(p, n << (ta ? 1 : 0)).SequenceEqual(new ReadOnlySpan<byte>(q, n << (ta ? 1 : 0)));
        for (int i = 0; i < n; i++) if ((ta ? ((char*)p)[i] : p[i]) != (tb ? ((char*)q)[i] : q[i])) return false;
        return true;
    }

    public static int IndexOf(uint s, uint pattern, int from)
    {
        int n = Length(s), m = Length(pattern);
        from = Math.Min(from, n);
        if (m == 0) return from;
        byte* p = Chars(s, out bool two), q = Chars(pattern, out bool patternTwo);
        if (!two && patternTwo) return -1;
        int i;
        if (!two) i = new ReadOnlySpan<byte>(p + from, n - from).IndexOf(new ReadOnlySpan<byte>(q, m));
        else
        {
            char[] wide = new char[m];
            fixed (char* w = wide) CopyTo(pattern, (byte*)w, true);
            i = new ReadOnlySpan<char>((char*)p + from, n - from).IndexOf(wide);
        }
        return i < 0 ? -1 : i + from;
    }

    public static int LastIndexOf(uint s, uint pattern, int from)
    {
        int m = Length(pattern);
        for (int i = Math.Min(from, Length(s) - m); i >= 0; i--)
        {
            int j = 0;
            while (j < m && CharAt(s, i + j) == CharAt(pattern, j)) j++;
            if (j == m) return i;
        }
        return -1;
    }

    /// <summary>Of the characters, whatever their width; kept in sequential strings.</summary>
    static uint Hash(uint s)
    {
        uint h = Heap.At(s, kHash);
        if (h != 0) return h;
        h = 2166136261;
        byte* p = Chars(s, out bool two);
        int n = Length(s);
        if (two) for (int i = 0; i < n; i++) h = (h ^ ((char*)p)[i]) * 16777619;
        else for (int i = 0; i < n; i++) h = (h ^ p[i]) * 16777619;
        h = (h ^ h >> 15) | 1;
        if (Map.Type(s) < InstanceType.OneByteSliced) Heap.At(s, kHash) = h;
        return h;
    }

    /// <summary>The internalized string equal to s, or 0 if there is none and add is false.</summary>
    public static uint Internalize(uint s, bool add = true)
    {
        if (IsInternalized(s)) return s;
        uint hash = Hash(s);
        int mask = s_table.Length - 1, i = (int)hash & mask;
        for (; s_table[i] != 0; i = i + 1 & mask) if (Heap.At(s_table[i], kHash) == hash && Equals(s_table[i], s)) return s_table[i];
        if (!add) return 0;
        bool two = IsTwoByte(s);
        if (two) { byte* p = Chars(s, out _); two = new ReadOnlySpan<char>(p, Length(s)).ContainsAnyExceptInRange('\0', '\xFF'); }
        uint r = Heap.AllocPermanent((kChars + (Length(s) << (two ? 1 : 0)) + 3) & ~3);
        Heap.At(r, 0) = two ? Map.TwoByteInt : Map.OneByteInt; Heap.At(r, kHash) = hash; Heap.At(r, kLength) = Heap.At(s, kLength);
        CopyTo(s, Heap.Address(r) + kChars, two);
        s_table[i] = r;
        if (++s_count * 2 > s_table.Length)
        {
            uint[] old = s_table;
            s_table = new uint[old.Length * 2];
            foreach (uint o in old)
            {
                if (o == 0) continue;
                int j = (int)Heap.At(o, kHash) & (s_table.Length - 1);
                while (s_table[j] != 0) j = j + 1 & (s_table.Length - 1);
                s_table[j] = o;
            }
        }
        return r;
    }
    public static uint Intern(string s) => Internalize(From(s));
}

/// <summary>Code that relies on something, to be thrown away when that changes (V8: DependentCode).</summary>
sealed class Dependents
{
    List<CompiledCode>? _code;
    public void Add(CompiledCode c) => (_code ??= []).Add(c);
    public void Invalidate(string why)
    {
        if (_code is not { } list) return;
        _code = null;
        Jit.Invalidate(list, why);
    }
}
