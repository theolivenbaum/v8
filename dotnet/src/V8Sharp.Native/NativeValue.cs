// The 32-bit value format on the native heap: see Objects/JSValue.cs. 0 is undefined, an odd word a Smi
// (the integer above the low bit), an even one a reference. A heap number has the type number of
// NumberTag and its double at offset 16, so the engine's tests against the tag are type tests here.
using System.Runtime.CompilerServices;

namespace V8Sharp.Objects;

static class NativeValue
{
    const int kValue = 16;

    /// <summary>The object whose tests say "number", for a Smi, which has none.</summary>
    public const uint kTag = Ref.kFirstPage;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HeapObject Object(uint v) { HeapObject o = default; o.Ptr = (v & 1) != 0 ? kTag : v; return o; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static HeapObject Reference(uint v) { HeapObject o = default; o.Ptr = v; return o; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsUndefined(JSValue v) => v._v == 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsObject<T>(JSValue v, T o) where T : struct, IHeapRef<T> => v._v == o.Ptr;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Address(HeapObject o) => o.Ptr;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Double(uint v) => Ref.At<double>(v, kValue);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsHeapNumber(uint v) => v != 0 && Ref.At<ushort>(v, 0) == TypeNumber;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNumber(HeapObject o) => IsHeapNumber(o.Ptr);

    /// <summary>The bytes at an address that stays (a pinned array).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe ref byte Bytes(nint p) => ref *(byte*)p;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static uint NewNumber(double d)
    {
        uint p = Ref.Allocate(TypeNumber, kValue + 8);
        Ref.At<InstanceType>(p, 8) = InstanceType.HeapNumberType;
        Ref.At<double>(p, kValue) = d;
        return p;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool SameNumber(uint a, uint b) =>
        ((a | b) & 1) == 0 && IsHeapNumber(a) && IsHeapNumber(b) && Ref.At<long>(a, kValue) == Ref.At<long>(b, kValue);

    static uint TypeNumber
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => First<NumberTag>();
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint First<T>() where T : struct, IHeapRef<T> => T.First;

    /// <summary>Makes the tag object; the heap calls it before anything else is allocated.</summary>
    public static unsafe void Initialize(byte* tag)
    {
        *(uint*)tag = TypeNumber;
        *(InstanceType*)(tag + 8) = InstanceType.HeapNumberType;
    }
}
