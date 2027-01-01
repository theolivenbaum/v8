// Port of src/objects/name.h, name-inl.h, symbol parts of name.h, and the
// representation classes of src/objects/string.h (SeqString, ConsString,
// SlicedString). String operations are in String.cs.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Strings;

namespace V8Sharp.Objects;

/// <summary>V8's PrivateSymbolKind.</summary>
public enum PrivateSymbolKind : byte
{
    Public,
    Internal,
    FieldName,
    Brand,
}

/// <summary>
/// V8's Name: a string or a symbol, with the raw hash field (V8's layout,
/// including the cached array index of short integer-index strings).
/// </summary>
public abstract partial class Name : HeapObject
{
    protected Name(InstanceType instanceType) : base(instanceType) => _hashField = kEmptyHashField;

    /// <summary>V8's raw hash field; <see cref="kEmptyHashField"/> until computed.</summary>
    internal uint RawHashField
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _hashField;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => _hashField = value;
    }

    public enum HashFieldType : uint
    {
        Hash = 0b10,
        IntegerIndex = 0b00,
        ForwardingIndex = 0b01,
        Empty = 0b11,
    }

    // HashFieldTypeBits = BitField<HashFieldType, 0, 2>; HashBits = Next<uint32_t, 30>.
    public const int HashFieldTypeMask = 0b11;
    public const int HashShift = 2;
    public const uint HashBitsMax = (1u << 30) - 1;
    public const int kHashNotComputedMask = 1;
    public const uint kEmptyHashField = (uint)HashFieldType.Empty;

    public const int kMaxCachedArrayIndexLength = 7;
    public const uint kMaxArrayIndex = uint.MaxValue - 1;
    public const int kMaxArrayIndexSize = 10;
    public const int kMaxIntegerIndexSize = 16;
    public const ulong kMaxSafeIntegerUint64 = 9007199254740991UL;
    public const int kArrayIndexValueBits = 24;
    public const uint kArrayIndexValueMask = (1u << kArrayIndexValueBits) - 1;
    public const int kArrayIndexLengthBits = 32 - kArrayIndexValueBits - 2;
    public const int ArrayIndexValueShift = 2;
    public const int ArrayIndexLengthShift = ArrayIndexValueShift + kArrayIndexValueBits;
    public const uint kDoesNotContainCachedArrayIndexMask =
        (~(uint)kMaxCachedArrayIndexLength << ArrayIndexLengthShift) | HashFieldTypeMask;
    public const uint kDoesNotContainIntegerOrForwardingIndexMask = 0b10;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsHashFieldComputed(uint rawHashField) => (rawHashField & kHashNotComputedMask) == 0;

    public static bool IsHash(uint rawHashField) => (rawHashField & HashFieldTypeMask) == (uint)HashFieldType.Hash;

    public static bool IsIntegerIndex(uint rawHashField) => (rawHashField & HashFieldTypeMask) == (uint)HashFieldType.IntegerIndex;

    public static uint CreateHashFieldValue(uint hash, HashFieldType type) =>
        ((hash & HashBitsMax) << HashShift) | (uint)type;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool ContainsCachedArrayIndex(uint rawHashField) =>
        (rawHashField & kDoesNotContainCachedArrayIndexMask) == 0;

    public bool HasHashCode => IsHashFieldComputed(RawHashField);

    /// <summary>V8's EnsureRawHash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint EnsureRawHash()
    {
        uint field = RawHashField;
        if (IsHashFieldComputed(field)) return field;
        return Unsafe.As<JSString>(this).ComputeAndSetRawHash();
    }

    /// <summary>V8's EnsureHash: the 30-bit hash, computing it if needed.</summary>
    public uint EnsureHash() => EnsureRawHash() >> HashShift;

    /// <summary>V8's hash(): the hash of a name whose hash is already computed.</summary>
    public uint Hash
    {
        get
        {
            Debug.Assert(HasHashCode);
            return RawHashField >> HashShift;
        }
    }

    public bool TryGetHash(out uint hash)
    {
        uint field = RawHashField;
        hash = field >> HashShift;
        return IsHashFieldComputed(field);
    }

    /// <summary>Name::Equals: identity, or equal string contents.</summary>
    public bool Equals(Name other)
    {
        if (ReferenceEquals(other, this)) return true;
        if (this.AsJSString() is not { } a || other.AsJSString() is not { } b) return false;
        if (a.IsInternalized && b.IsInternalized) return false;
        return a.SlowEquals(b);
    }

    /// <summary>True for internalized strings and symbols (V8's IsUniqueName).</summary>
    public bool IsUniqueName => this.AsSymbol() is not null || Unsafe.As<JSString>(this).IsInternalized;

    public bool IsArrayIndex() => this.AsJSString() is { } s && s.AsArrayIndex(out _);

    public bool AsArrayIndex(out uint index)
    {
        if (this.AsJSString() is { } s) return s.AsArrayIndex(out index);
        index = 0;
        return false;
    }

    public bool AsIntegerIndex(out ulong index)
    {
        if (this.AsJSString() is { } s) return s.AsIntegerIndex(out index);
        index = 0;
        return false;
    }

    /// <summary>
    /// Whether this name can affect the behaviour of the object it is a key of
    /// (Symbol.toStringTag, Symbol.toPrimitive, "toJSON", "get", "then").
    /// </summary>
    public bool IsInteresting()
    {
        if (this.AsSymbol() is { } sym) return sym.IsInterestingSymbol;
        return ReferenceEquals(this, Roots.ReadOnlyRoots.toJSON_string) ||
               ReferenceEquals(this, Roots.ReadOnlyRoots.get_string) ||
               ReferenceEquals(this, Roots.ReadOnlyRoots.then_string);
    }

    public bool IsAnyPrivate => this.AsSymbol() is { } s && s.IsAnyPrivate;
    public bool IsPrivateInternal => this.AsSymbol() is { } s && s.IsPrivateInternal;
    public bool IsAnyPrivateName => this.AsSymbol() is { } s && s.IsAnyPrivateName;
    public bool IsPrivateBrand => this.AsSymbol() is { } s && s.IsPrivateBrand;
}

/// <summary>A JavaScript string (UTF-16 code units). Operations are in String.cs.</summary>
public abstract partial class JSString : Name
{
    protected JSString(InstanceType instanceType) : base(instanceType) { }

    public abstract int Length { get; }

    /// <summary>True once this string is the canonical copy in the string table.</summary>
    public bool IsInternalized
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get => _headerFlags != 0;
        internal set => _headerFlags = value ? (byte)1 : (byte)0;
    }

    /// <summary>
    /// The internalized copy of this string, once known (V8 turns such a string
    /// into a ThinString; ours keep their representation and remember the
    /// canonical copy here).
    /// </summary>
    internal JSString? InternalizedForward;

    /// <summary>Returns the flat contents, flattening a rope in place (V8's String::Flatten).</summary>
    public abstract string Flatten();

    /// <summary>True when <see cref="Flatten"/> does not need to allocate (V8's IsFlat).</summary>
    public abstract bool IsFlat { get; }

    public override string ToString() => Flatten();
}

/// <summary>A flat string (V8's SeqTwoByteString; one-byte storage is not modelled).</summary>
public sealed class SeqString : JSString
{
#if V8SHARP_NATIVE_HEAP
    // The text is in the heap; a .NET string is made for the callers that need one, and kept if it is long.
    const int kKeepValue = 128;
    /// <summary>Text from this length on stays a .NET string (<see cref="_chars"/> is null): a few maximum-length strings would fill the heap's 4 GB range.</summary>
    const int kExternalText = 1 << 24;
    /// <summary>Tells the heap about memory that its objects keep alive outside it.</summary>
    internal static Action<long>? ExternalMemoryAllocated;
    readonly CharPair[] _chars;
    readonly int _length;
    string? _value;

    public SeqString(string value) : this(value.Length < kExternalText ? value : default, default)
    {
        if (value.Length >= kExternalText)
        {
            _length = value.Length;
            ExternalMemoryAllocated?.Invoke(2L * value.Length);
        }
        if (value.Length >= kKeepValue) _value = value;
    }

    public SeqString(ReadOnlySpan<char> value) : this(value, default) { }

    /// <summary>The concatenation of two texts.</summary>
    public SeqString(ReadOnlySpan<char> first, ReadOnlySpan<char> second) : this(first.Length + second.Length)
    {
        Span<char> chars = Writable;
        first.CopyTo(chars);
        second.CopyTo(chars[first.Length..]);
    }

    /// <summary>A string whose text the caller writes (<see cref="Writable"/>) before anything reads it.</summary>
    internal SeqString(int length) : base(InstanceType.SeqStringType)
    {
        _length = length;
        if (length >= kExternalText)
        {
            _value = new string('\0', length);
            ExternalMemoryAllocated?.Invoke(2L * length);
            return;
        }
        _chars = new CharPair[(length + 1) >> 1];
    }

    internal Span<char> Writable => MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(Chars), _length);

    [MethodImpl(MethodImplOptions.NoInlining)]
    ReadOnlySpan<char> ExternalChars() => _value.AsSpan();

    public ReadOnlySpan<char> Chars
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _length < kExternalText
            ? MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<CharPair, char>(ref MemoryMarshal.GetArrayDataReference(_chars)), _length)
            : ExternalChars();
    }

    public string Value
    {
        get
        {
            if (_value is { } known) return known;
            string value = Chars.ToString();
            if (_length >= kKeepValue) _value = value;
            return value;
        }
    }

    public override int Length => _length;
#else
    public readonly string Value;

    public SeqString(string value) : base(InstanceType.SeqStringType) => Value = value;
    public SeqString(ReadOnlySpan<char> value) : this(new string(value)) { }
    public SeqString(ReadOnlySpan<char> first, ReadOnlySpan<char> second) : this(string.Concat(first, second)) { }

    public ReadOnlySpan<char> Chars
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Value.AsSpan();
    }

    public override int Length => Value.Length;
#endif
    public override bool IsFlat => true;
    public override string Flatten() => Value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal char CharAt(int index) =>
#if V8SHARP_NATIVE_HEAP
        Chars[index];
#else
        Value[index];
#endif
}

#if V8SHARP_NATIVE_HEAP
/// <summary>Two code units: the element of a string's text, so that it is an array of the heap's 4-byte elements.</summary>
public readonly struct CharPair
{
    readonly uint _pair;
}
#endif

/// <summary>
/// A rope produced by concatenation (V8's ConsString). Flattening replaces the
/// children with the flat result, as V8's in-place flattening does (a flattened
/// cons string keeps first = flat, second = empty).
/// </summary>
public sealed class ConsString : JSString
{
    /// <summary>Minimum length for a cons string (shorter results are flat).</summary>
    public const int kMinLength = 13;

    JSString _first;
    JSString? _second;
#if !V8SHARP_NATIVE_HEAP
    string? _flat;
#endif
    readonly int _length;

    public ConsString(JSString first, JSString second) : base(InstanceType.ConsStringType)
    {
        _first = first;
        _second = second;
        _length = checked(first.Length + second.Length);
    }

    public override int Length => _length;
    // ConsString::IsFlat: second()->length() == 0.
#if V8SHARP_NATIVE_HEAP
    public override bool IsFlat => _second is null || _second.Length == 0;
#else
    /// <summary>The contents once flattened, else null.</summary>
    internal string? FlatOrNull => _flat;
    public override bool IsFlat => _flat is not null || _second is null || _second.Length == 0;
#endif
    public JSString First => _first;
    public JSString? Second => _second;

    /// <summary>ConsString::set_first. Does not update the length, as in V8.</summary>
    public void SetFirst(JSString first)
    {
        _first = first;
#if !V8SHARP_NATIVE_HEAP
        _flat = null;
#endif
    }

    /// <summary>ConsString::set_second. Does not update the length, as in V8.</summary>
    public void SetSecond(JSString second)
    {
        _second = second;
#if !V8SHARP_NATIVE_HEAP
        _flat = null;
#endif
    }

#if V8SHARP_NATIVE_HEAP
    public override string Flatten() => FlatSeq().Value;

    /// <summary>The flat string with the contents, which is the first child from now on.</summary>
    internal SeqString FlatSeq()
    {
        SeqString flat;
        if (_second is null || _second.Length == 0)
        {
            if (_first.AsSeqString() is { } first) { _second = null; return first; }
            flat = new SeqString(_first.FlatSpan());
        }
        else if (_first.Length == 0 && _second.AsSeqString() is { } second) flat = second;
        else
        {
            flat = new SeqString(_length);
            WriteToFlat(this, flat.Writable);
        }
        _first = flat;
        _second = null;
        return flat;
    }
#else
    public override string Flatten()
    {
        if (_flat is not null) return _flat;
        // String::SlowFlatten: cons strings with an empty first part and a
        // sequential second part are canonicalized without copying.
        if (_first.Length == 0 && _second.AsSeqString() is { } seq)
        {
            _first = seq;
            _second = null;
            return _flat = seq.Value;
        }
        if ((_second is null || _second.Length == 0) && _first.AsSeqString() is { } firstSeq)
        {
            _second = null;
            return _flat = firstSeq.Value;
        }
        string flat = string.Create(_length, this, static (span, root) => WriteToFlat(root, span));
        _flat = flat;
        _first = new SeqString(flat);
        _second = null;
        return flat;
    }
#endif

    /// <summary>
    /// String::WriteToFlat for a cons string: copies the characters of
    /// <paramref name="source"/> into <paramref name="sink"/>, recursing into
    /// the shorter child and looping on the longer, so the recursion depth is
    /// logarithmic in the length however the rope leans.
    /// </summary>
    static void WriteToFlat(JSString source, Span<char> sink)
    {
        while (true)
        {
            if (source.AsConsString() is { } cons)
            {
#if !V8SHARP_NATIVE_HEAP
                if (cons._flat is not null)
                {
                    cons._flat.AsSpan().CopyTo(sink);
                    return;
                }
#endif
                JSString first = cons._first;
                JSString? second = cons._second;
                if (second is null)
                {
                    source = first;
                    continue;
                }
                int boundary = first.Length;
                if (sink.Length - boundary < boundary)
                {
                    // The second part is shorter: recurse into it, loop on the first.
                    if (sink.Length > boundary) WriteToFlat(second, sink[boundary..]);
                    source = first;
                    sink = sink[..boundary];
                }
                else
                {
                    if (boundary > 0) WriteToFlat(first, sink[..boundary]);
                    source = second;
                    sink = sink[boundary..];
                }
                continue;
            }
            if (source.AsSeqString() is { } seq)
            {
                seq.Chars.CopyTo(sink);
                return;
            }
            source.FlatSpan().CopyTo(sink);
            return;
        }
    }
}

/// <summary>
/// A substring view of a flat string (V8's SlicedString). Created by
/// Factory.NewSubString for results of at least <see cref="kMinLength"/> characters.
/// </summary>
public sealed class SlicedString : JSString
{
    public const int kMinLength = 13;

    readonly JSString _parent;
    readonly int _offset;
    readonly int _length;
#if !V8SHARP_NATIVE_HEAP
    string? _flat;
#endif

    public SlicedString(JSString parent, int offset, int length) : base(InstanceType.SlicedStringType)
    {
        Debug.Assert(parent.AsSeqString() is not null);
        _parent = parent;
        _offset = offset;
        _length = length;
    }

    public JSString Parent => _parent;
    public int Offset => _offset;
    public override int Length => _length;
    public override bool IsFlat => true;

    /// <summary>The characters, without materialising a new string.</summary>
#if V8SHARP_NATIVE_HEAP
    public ReadOnlySpan<char> AsSpan() => _parent.FlatSpan().Slice(_offset, _length);

    public override string Flatten() => AsSpan().ToString();
#else
    public ReadOnlySpan<char> AsSpan() => _parent.Flatten().AsSpan(_offset, _length);

    public override string Flatten() => _flat ??= _parent.Flatten().Substring(_offset, _length);
#endif
}

public sealed class Symbol : Name
{
    public Symbol(JSValue description) : base(InstanceType.SymbolType)
    {
        Description = description;
        SetHash(IdentityHash.Next());
    }

    /// <summary>undefined or a string.</summary>
    public JSValue Description { get; set; }

    public PrivateSymbolKind PrivateSymbolKind { get; set; }

    public bool IsWellKnownSymbol { get; set; }
    public bool IsInPublicSymbolTable { get; set; }
    public bool IsInterestingSymbol { get; set; }

    public new bool IsAnyPrivate => PrivateSymbolKind != PrivateSymbolKind.Public;
    public new bool IsPrivateInternal => PrivateSymbolKind == PrivateSymbolKind.Internal;
    public new bool IsAnyPrivateName => PrivateSymbolKind >= PrivateSymbolKind.FieldName;
    public new bool IsPrivateBrand => PrivateSymbolKind == PrivateSymbolKind.Brand;

    // Kept for existing callers of the skeleton API.
    public bool IsPrivate => IsAnyPrivate;
    public bool IsPrivateName => IsAnyPrivateName;

    /// <summary>
    /// Assigns the symbol's hash (V8: a random identity hash at allocation).
    /// </summary>
    internal void SetHash(uint hash) => RawHashField = CreateHashFieldValue(hash, HashFieldType.Hash);

    public override string ToString() => $"Symbol({(Description.IsUndefined ? "" : Description.ToString())})";
}
