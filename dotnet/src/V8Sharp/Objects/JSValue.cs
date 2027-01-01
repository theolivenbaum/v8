// The port of V8's Tagged<Object>: see dotnet/docs/architecture.md section 3.
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace V8Sharp.Objects;

/// <summary>
/// A JavaScript value: undefined, a number, or a reference to a
/// <see cref="HeapObject"/>. 16 bytes, never allocates for numbers. On the
/// native heap (V8SHARP_NATIVE_HEAP, docs/native-heap-plan.md) it is 4 bytes, as in V8:
/// 0 for undefined, a Smi with the low bit set, or a reference (a number that is
/// no Smi is a heap number). This file is the only one that knows the format.
/// </summary>
public readonly struct JSValue : IEquatable<JSValue>
{
#if V8SHARP_NATIVE_HEAP
    internal readonly uint _v;
    /// <summary>For the code generators that know the managed format only; they do not run on this heap.</summary>
    internal long _bits => throw new NotSupportedException();
    JSValue(uint v) => _v = v;

    /// <summary>The object, null for undefined, or the number tag.</summary>
    internal HeapObject? _obj
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => NativeValue.Object(_v);
    }

    /// <summary>The object of a slot that never holds a Smi.</summary>
    internal HeapObject? _ref
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => NativeValue.Reference(_v);
    }

    internal double _num
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_v & 1) != 0 ? (int)_v >> 1 : NativeValue.Double(_v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JSValue(HeapObject obj) => _v = NativeValue.Address(obj);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JSValue(double number)
    {
        int i = TruncateToInt32(number);
        _v = BitConverter.DoubleToInt64Bits(i) == BitConverter.DoubleToInt64Bits(number) && (uint)(i - SmiMinValue) <= (uint)(SmiMaxValue - SmiMinValue)
            ? (uint)(i << 1 | 1) : NativeValue.NewNumber(number);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue FromNumber(double d) => new(d);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue FromInt(int i) => (uint)(i - SmiMinValue) <= (uint)(SmiMaxValue - SmiMinValue) ? new((uint)(i << 1 | 1)) : new(NativeValue.NewNumber(i));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue FromObject(HeapObject? o) => new(o);

    public bool IsUndefined
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _v == 0;
    }
    public bool IsNumber
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_v & 1) != 0 || NativeValue.IsHeapNumber(_v);
    }
    public bool IsSmi
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_v & 1) != 0;
    }

    // ---- Slots of the register stack, fields and feedback (the managed format stores their halves apart) ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StoreSlot(ref JSValue slot, JSValue value) => slot = value;
    /// <summary>A raw int of 31 bits.</summary>
    internal int Raw
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)_v >> 1;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StoreRaw(ref JSValue slot, int value) => slot = new((uint)(value << 1 | 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UpdateRaw(ref JSValue slot, int value) => slot = new((uint)(value << 1 | 1));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StorePayload(ref JSValue slot, JSValue value) { }
    /// <summary>What <see cref="FromHalves"/> needs beside the object: here, all of the value.</summary>
    internal long Payload
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _v;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSValue FromHalves(HeapObject? obj, long payload) => new((uint)payload);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ClearPayload(ref JSValue slot) { }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StoreReference(ref JSValue slot, JSValue value) => slot = value;
    /// <summary>Adds to a slot that always holds a number (a call count).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Increment(ref JSValue slot, int by)
    {
        long sum = (long)(int)slot._v + 2L * by;
        slot = (slot._v & 1) != 0 && sum == (int)sum ? new((uint)(int)sum) : FromNumber(slot._num + by);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsIdenticalTo(in JSValue other) => _v == other._v || (_v & other._v & 1) == 0 && NativeValue.SameNumber(_v, other._v);
#else
    internal readonly HeapObject? _obj;
    /// <summary>The object of a slot that never holds a Smi (the native format need not test for one).</summary>
    internal HeapObject? _ref
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _obj;
    }
    /// <summary>
    /// The number payload as its bit pattern. A long rather than a double
    /// field: the System V x64 ABI has no callee-saved XMM registers, so the
    /// JIT keeps a double that lives across calls (the interpreter's
    /// accumulator) in memory, while a long gets a callee-saved general
    /// register. It also makes the value two integer words for the calling
    /// convention (passed and returned in general registers).
    /// </summary>
    internal readonly long _bits;

    /// <summary>The number payload (meaningful when <see cref="IsNumber"/>).</summary>
    internal double _num
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => BitConverter.Int64BitsToDouble(_bits);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    JSValue(HeapObject? obj, double num)
    {
        _obj = obj;
        _bits = BitConverter.DoubleToInt64Bits(num);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JSValue(HeapObject obj)
    {
        _obj = obj;
        _bits = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public JSValue(double number)
    {
        _obj = NumberTag.Instance;
        _bits = BitConverter.DoubleToInt64Bits(number);
    }

#endif

    public static JSValue Undefined => default;
    public static readonly JSValue Null = new(Oddball.Null);
    public static readonly JSValue True = new(Oddball.True);
    public static readonly JSValue False = new(Oddball.False);
    public static readonly JSValue TheHole = new(Oddball.TheHole);
    /// <summary>
    /// V8's canonical quiet NaN, std::numeric_limits&lt;double&gt;::quiet_NaN()
    /// (0x7FF8000000000000). .NET's double.NaN is 0xFFF8000000000000 (sign bit
    /// set); the bits are observable through Float64Array and DataView.
    /// </summary>
    public static readonly double QuietNaN = BitConverter.Int64BitsToDouble(0x7FF8000000000000);
    public static readonly JSValue NaN = new(QuietNaN);
    public static readonly JSValue Zero = new(0.0);
    public static readonly JSValue MinusZero = new(-0.0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue FromBoolean(bool b) => b ? True : False;

#if !V8SHARP_NATIVE_HEAP
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue FromNumber(double d) => new(NumberTag.Instance, d);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue FromInt(int i) => new(NumberTag.Instance, i);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue FromObject(HeapObject? o) => new(o, 0);

    /// <summary>
    /// An object value whose otherwise unused payload carries
    /// <paramref name="payload"/> (the field index of a field handler in a
    /// feedback slot: FeedbackNexus.EncodeHandler). The payload of an object
    /// value is not part of its identity (<see cref="IsIdenticalTo"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSValue FromObjectWithPayload(HeapObject o, long payload) => new(o, BitConverter.Int64BitsToDouble(payload));

    // ---- Slots whose halves are stored apart (a reference half that does not change needs no write barrier) ----

    /// <summary>A raw int (the object half is null).</summary>
    internal int Raw
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (int)_bits;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StoreRaw(ref JSValue slot, int value)
    {
        Unsafe.AsRef(in slot._obj) = null;
        Unsafe.AsRef(in slot._bits) = value;
    }
    /// <summary>A raw int over another one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void UpdateRaw(ref JSValue slot, int value) => Unsafe.AsRef(in slot._bits) = value;
    /// <summary>The payload half of <see cref="StoreSlot"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StorePayload(ref JSValue slot, JSValue value) => Unsafe.AsRef(in slot._bits) = value._bits;
    internal long Payload
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _bits;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSValue FromHalves(HeapObject? obj, long payload) => new(obj, BitConverter.Int64BitsToDouble(payload));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ClearPayload(ref JSValue slot) => Unsafe.AsRef(in slot._bits) = 0;
    /// <summary>The reference half of <see cref="StoreSlot"/>: skipped when the slot already holds it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StoreReference(ref JSValue slot, JSValue value)
    {
        if (!ReferenceEquals(slot._obj, value._obj)) Unsafe.AsRef(in slot._obj) = value._obj;
    }
    /// <summary>Adds to a slot that always holds a number (a call count), without storing the tag.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Increment(ref JSValue slot, int by) => Unsafe.AsRef(in slot._bits) = BitConverter.DoubleToInt64Bits(slot._num + by);
#endif

    public static implicit operator JSValue(HeapObject obj) => new(obj);

    // ---- Type tests --------------------------------------------------------

#if !V8SHARP_NATIVE_HEAP
    public bool IsUndefined
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _obj is null;
    }
#endif

#if V8SHARP_NATIVE_HEAP
    public bool IsNull { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _v == NativeValue.Address(Oddball.Null); }
    public bool IsNullOrUndefined { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _v == 0 || _v == NativeValue.Address(Oddball.Null); }
    public bool IsTrue { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _v == NativeValue.Address(Oddball.True); }
    public bool IsFalse { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _v == NativeValue.Address(Oddball.False); }
    public bool IsBoolean => IsTrue || IsFalse;
    public bool IsTheHole { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => _v == NativeValue.Address(Oddball.TheHole); }
#else
    public bool IsNull => ReferenceEquals(_obj, Oddball.Null);
    public bool IsNullOrUndefined => _obj is null || ReferenceEquals(_obj, Oddball.Null);
    public bool IsTrue => ReferenceEquals(_obj, Oddball.True);
    public bool IsFalse => ReferenceEquals(_obj, Oddball.False);
    public bool IsBoolean => ReferenceEquals(_obj, Oddball.True) || ReferenceEquals(_obj, Oddball.False);
    public bool IsTheHole => ReferenceEquals(_obj, Oddball.TheHole);
#endif

#if !V8SHARP_NATIVE_HEAP
    public bool IsNumber
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ReferenceEquals(_obj, NumberTag.Instance);
    }

    /// <summary>
    /// Whether V8 would represent this value as a Smi: an integral number in
    /// the 31-bit range that is not -0 (V8's default pointer-compression config).
    /// </summary>
    public bool IsSmi
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => IsNumber && IsSmiDouble(_num);
    }
#endif

    /// <summary>
    /// Whether a double would be a Smi in V8 (31-bit, integral, not -0).
    /// Comparing the bits of the int round trip rejects fractions, NaN and -0
    /// in one compare (a double compare needs a parity branch for NaN and
    /// cannot tell -0 from 0).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsSmiDouble(double d)
    {
        int i = TruncateToInt32(d);
        return BitConverter.DoubleToInt64Bits(i) == BitConverter.DoubleToInt64Bits(d) &&
            (uint)(i - SmiMinValue) <= (uint)(SmiMaxValue - SmiMinValue);
    }

    /// <summary>
    /// The double truncated to an int32, or int.MinValue when it is NaN or out
    /// of range (cvttsd2si). C#'s (int) cast saturates, which costs a NaN mask
    /// and a compare; callers that check the round trip do not need it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int TruncateToInt32(double d) =>
        Sse2.IsSupported ? Sse2.ConvertToInt32WithTruncation(Vector128.CreateScalarUnsafe(d))
            : d > int.MinValue - 1.0 && d < int.MaxValue + 1.0 ? (int)d : int.MinValue;

#if !V8SHARP_NATIVE_HEAP
    /// <summary>
    /// Stores <paramref name="value"/> into a heap slot (a field or an element),
    /// skipping the reference half when the slot already holds the same one: a
    /// Number over a Number (the tag never changes) or the same object needs no
    /// GC write barrier.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void StoreSlot(ref JSValue slot, JSValue value)
    {
        if (!ReferenceEquals(slot._obj, value._obj)) Unsafe.AsRef(in slot._obj) = value._obj;
        Unsafe.AsRef(in slot._bits) = value._bits;
    }
#endif

    /// <summary>
    /// The array index a number key names when it is an integer in [0, 2^31):
    /// V8's TryToIntptr for a keyed access (-0 is index 0).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetIndex(double d, out int index)
    {
        int i = TruncateToInt32(d);
        index = i;
        return i >= 0 && i == d;
    }

    public const int SmiMinValue = -(1 << 30);
    public const int SmiMaxValue = (1 << 30) - 1;

    /// <summary>True for heap objects (anything that is neither undefined nor a number).</summary>
    public bool IsHeapObject => _obj is not null && !ReferenceEquals(_obj, NumberTag.Instance);

    // An instance-type range check: `is JSString` of an abstract class is a
    // call to the runtime's cast helper.
    public bool IsString
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _obj is { } o && o.InstanceType <= InstanceTypeChecks.LastString;
    }

    /// <summary>The string, or null for anything else (a cheap `is JSString`).</summary>
    public JSString? StringOrNull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _obj is { } o && o.InstanceType <= InstanceTypeChecks.LastString ? Unsafe.As<JSString>(o) : null;
    }
    public bool IsSymbol => _obj.AsSymbol() is not null;
    public bool IsName => _obj.AsName() is not null;
    public bool IsBigInt => _obj.AsBigInt() is not null;
    public bool IsOddball => _obj.AsOddball() is not null;

    public bool IsJSReceiver
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _obj is not null && _obj.InstanceType >= InstanceTypeChecks.FirstJSReceiver;
    }

    public bool IsJSObject => _obj is not null && _obj.InstanceType >= InstanceTypeChecks.FirstJSObject;

    public InstanceType? InstanceTypeOrNull => IsHeapObject ? _obj!.InstanceType : null;

    // ---- Accessors ---------------------------------------------------------

    public double Number
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { Debug.Assert(IsNumber); return _num; }
    }

    /// <summary>The heap object, or null for undefined and numbers.</summary>
    public HeapObject? HeapObjectOrNull
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ReferenceEquals(_obj, NumberTag.Instance) ? null : _obj;
    }

    /// <summary>The heap object; the caller has established <see cref="IsHeapObject"/>.</summary>
    public HeapObject Object
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { Debug.Assert(IsHeapObject); return _obj!; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T As<T>() where T : HeapObject
    {
        // The exact type inline (every sealed class) before the cast helper: see HeapObjectCasts.
        HeapObject? o = _obj;
        if (typeof(T) == typeof(JSReceiver) || typeof(T) == typeof(JSObject) || typeof(T) == typeof(JSString) || typeof(T) == typeof(Name))
        {
            if (o is not null && HeapObjectCasts.HasAbstractType<T>(o)) return Unsafe.As<T>(o);
        }
        else if (o is not null && o.GetType() == typeof(T))
        {
            return Unsafe.As<T>(o);
        }
        return (T)o!;
    }

    /// <summary>
    /// <see cref="As{T}"/> without the type check, for values whose type an
    /// invariant guarantees (bytecode constants and the registers the bytecode
    /// generator reserves): the checked cast of a non-sealed class is a helper call.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T UncheckedAs<T>() where T : HeapObject
    {
        Debug.Assert(_obj is T);
        return Unsafe.As<T>(_ref!);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T? AsOrNull<T>() where T : HeapObject
    {
        HeapObject? o = _obj;
        if (typeof(T) == typeof(JSReceiver) || typeof(T) == typeof(JSObject) || typeof(T) == typeof(JSString) || typeof(T) == typeof(Name))
        {
            return o is not null && HeapObjectCasts.HasAbstractType<T>(o) ? Unsafe.As<T>(o) : null;
        }
        return o is not null && o.GetType() == typeof(T) ? Unsafe.As<T>(o) : o as T;
    }

    public bool BooleanValue => ReferenceEquals(_obj, Oddball.True);

    // ---- Identity ----------------------------------------------------------

#if !V8SHARP_NATIVE_HEAP
    /// <summary>
    /// Bit identity, V8's <c>a == b</c> on tagged words (for numbers: same bits,
    /// so NaN == NaN with the same payload and 0 != -0). Not a JS equality.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsIdenticalTo(in JSValue other) =>
        ReferenceEquals(_obj, other._obj) &&
        (!ReferenceEquals(_obj, NumberTag.Instance) || BitConverter.DoubleToInt64Bits(_num) == BitConverter.DoubleToInt64Bits(other._num));
#endif

    public bool Equals(JSValue other) => IsIdenticalTo(other);
    public override bool Equals(object? obj) => obj is JSValue v && IsIdenticalTo(v);
    public override int GetHashCode() =>
        IsNumber ? _num.GetHashCode() : _obj is null ? 0 : RuntimeHelpers.GetHashCode(_obj);

    public override string ToString() =>
        _obj is null ? "undefined" : IsNumber ? _num.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : _obj.ToString() ?? "";
}
