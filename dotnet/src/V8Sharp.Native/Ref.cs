// The runtime under the translated engine (tools/V8Sharp.NativeTranslator): references to objects of the
// native heap, their type tests and fields. See docs/native-heap-plan.md.
//
// An object is a header word (type number in the low half, collector bits above) and its fields at the
// offsets the translator chose. A field that holds a .NET reference has the number of a slot in a table
// the .NET collector sees.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Codegen;

[assembly: InternalsVisibleTo("V8Sharp.TestRunner")]
[assembly: InternalsVisibleTo("V8Sharp.Tests")]
[assembly: InternalsVisibleTo("V8Sharp.Bench")]
[assembly: InternalsVisibleTo("V8Sharp.Wasm.Tests")]

namespace V8Sharp.Objects;

/// <summary>A reference to a heap object; boxed where code that knows no heap types keeps one as an object.</summary>
public interface IHeapRef { uint Address { get; } }

/// <summary>A reference to objects of class T. The numbers of a class and its subclasses are consecutive.</summary>
public interface IHeapRef<T> : IHeapRef where T : struct, IHeapRef<T>
{
    uint Ptr { get; }
    static abstract uint First { get; }
    /// <summary>How many classes derive from it.</summary>
    static abstract uint Count { get; }
    static abstract int Size { get; }
}

public static unsafe partial class Ref
{
    /// <summary>The 4 GB that 32-bit references are offsets into.</summary>
    internal static readonly byte* s_base = ReserveCage();
    const ulong kCage = 1UL << 32;
    /// <summary>What is below stays unmapped: a null reference faults.</summary>
    public const uint kFirstPage = 64 * 1024;

    static byte* ReserveCage()
    {
        byte* cage = Platform.Reserve(kCage, 1UL << 32);
        Platform.Protect(cage, kFirstPage);
        Platform.Commit(cage + kFirstPage, kFirstPage);
        NativeValue.Initialize(cage + kFirstPage);
        return cage;
    }

    // ---- Fields -----------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T At<T>(uint p, int offset) => ref Unsafe.AsRef<T>(s_base + p + offset);

    const int kSlotBits = 14;
    static readonly object?[][] s_slots = new object?[1 << 17][];
    static int s_slotCount;

    /// <summary>
    /// The slot of a field, made when the field is first used: most ropes, closures and maps never touch
    /// theirs. Slot 0 stands for "none yet".
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int AddSlot(uint p, int offset)
    {
        int slot = TakeSlot(p);
        int other = Interlocked.CompareExchange(ref At<int>(p, offset), slot, 0);
        return other == 0 ? slot : other;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ref object? Slot(int slot) =>
        ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s_slots), slot >> kSlotBits)), slot & ((1 << kSlotBits) - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ref object? SlotOf(uint p, int offset)
    {
        int slot = At<int>(p, offset);
        if (slot == 0) slot = AddSlot(p, offset);
        return ref Slot(slot);
    }

    /// <summary>A field of a .NET reference type.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T Managed<T>(uint p, int offset) => ref Unsafe.As<object?, T>(ref SlotOf(p, offset));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Read<T>(uint p, int offset) where T : class
    {
        int slot = At<int>(p, offset);
        return slot == 0 ? null! : Unsafe.As<T>(Slot(slot)!);
    }

    /// <summary>A field whose type is a struct with .NET references in it.</summary>
    public static ref T Boxed<T>(uint p, int offset)
    {
        ref object? slot = ref SlotOf(p, offset);
        return ref Unsafe.As<StrongBox<T>>(slot ??= new StrongBox<T>()).Value!;
    }

    // ---- References -------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static T Make<T>(uint p) => Unsafe.As<uint, T>(ref p);

    /// <summary>The same reference as another class of its hierarchy, unchecked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static B Up<T, B>(T x) where T : struct, IHeapRef<T> where B : struct, IHeapRef<B> => Unsafe.BitCast<T, B>(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint TypeOf(uint p) => *(ushort*)(s_base + p);

    public static Type TypeOf(HeapObject x) => Dispatch.Types[TypeOf(x.Ptr)];
    public static int Hash(HeapObject x) => (int)(x.Ptr >> 3);
    public static T New<T>() where T : struct, IHeapRef<T> => Make<T>(Allocate(T.First, T.Size));

    /// <summary>Object.MemberwiseClone.</summary>
    public static T Clone<T>(T x) where T : struct, IHeapRef<T>
    {
        uint from = x.Ptr, type = TypeOf(from);
        int size = Dispatch.Sizes[type];
        int[] managed = Dispatch.Managed[type];
        uint to = Allocate(type, size);
        new ReadOnlySpan<byte>(s_base + from + 2, size - 2).CopyTo(new Span<byte>(s_base + to + 2, size - 2));
        foreach (int at in managed)
        {
            int old = At<int>(to, Math.Abs(at));
            if (old == 0) continue;
            if (at < 0) throw new NotSupportedException("clone of " + Dispatch.Types[type]);
            At<int>(to, at) = 0;
            SlotOf(to, at) = Slot(old);
        }
        return Make<T>(to);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Same(HeapObject a, HeapObject b) => a.Ptr == b.Ptr;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Same<T>(HeapArray<T> a, HeapArray<T> b) where T : unmanaged => a.Ptr == b.Ptr;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsNull<T>(T x) where T : struct, IHeapRef<T> => x.Ptr == 0;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Has<T>(T x, out T y) where T : struct, IHeapRef<T> { y = x; return x.Ptr != 0; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Let<T>(T x, out T y) { y = x; return true; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool Test<T>(uint p) where T : struct, IHeapRef<T> =>
        p != 0 && (T.Count == 0 ? TypeOf(p) == T.First : TypeOf(p) - T.First <= T.Count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Is<T>(HeapObject x) where T : struct, IHeapRef<T> => Test<T>(x.Ptr);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Is<T>(HeapObject x, out T y) where T : struct, IHeapRef<T> { y = Make<T>(x.Ptr); return Test<T>(x.Ptr); }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T As<T>(HeapObject x) where T : struct, IHeapRef<T> => Test<T>(x.Ptr) ? Make<T>(x.Ptr) : default;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Exact<T>(HeapObject x) where T : struct, IHeapRef<T> => TypeOf(x.Ptr) == T.First;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T AsExact<T>(HeapObject x) where T : struct, IHeapRef<T> => x.Ptr != 0 && TypeOf(x.Ptr) == T.First ? Make<T>(x.Ptr) : default;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Unchecked<T>(HeapObject x) where T : struct, IHeapRef<T> => Make<T>(x.Ptr);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Cast<T>(HeapObject x) where T : struct, IHeapRef<T>
    {
        if (x.Ptr != 0 && !Test<T>(x.Ptr)) ThrowCast(x, typeof(T));
        return Make<T>(x.Ptr);
    }
    static void ThrowCast(HeapObject x, Type t) => throw new InvalidCastException($"{TypeOf(x)} is not {t}");

    // ---- References kept as an object by code that knows no heap types (the parser's AST) ----

    public static object? Box<T>(T x) where T : struct, IHeapRef<T> => x.Ptr == 0 ? null : NewBox(x);
    public static T Cast<T>(object? x) where T : struct, IHeapRef<T>
    {
        if (x is not null and not IHeapRef) throw new InvalidCastException($"{x.GetType()} is not {typeof(T)}");
        return Cast<T>(Make<HeapObject>(Address(x)));
    }
    /// <summary>ReferenceEquals of what may be two boxes of one reference.</summary>
    public static bool SameObject(object? a, object? b) => ReferenceEquals(a, b) || a is IHeapRef x && b is IHeapRef y && x.Address == y.Address;
    public static readonly IEqualityComparer<object> ByIdentity = new IdentityComparer();
    sealed class IdentityComparer : IEqualityComparer<object>
    {
        bool IEqualityComparer<object>.Equals(object? a, object? b) => SameObject(a, b);
        public int GetHashCode(object x) => x is IHeapRef r ? (int)r.Address : RuntimeHelpers.GetHashCode(x);
    }

    static uint Address(object? x) => x is IHeapRef r ? r.Address : 0;
    /// <summary>The heap object of a box, or 0.</summary>
    public static uint AddressOfBox(object? x) => Address(x);
    public static bool Is<T>(object? x) where T : struct, IHeapRef<T> => Test<T>(Address(x));
    public static bool Is<T>(object? x, out T y) where T : struct, IHeapRef<T> { uint p = Address(x); y = Make<T>(p); return Test<T>(p); }
    public static T As<T>(object? x) where T : struct, IHeapRef<T> { uint p = Address(x); return Test<T>(p) ? Make<T>(p) : default; }
    public static bool Exact<T>(object? x) where T : struct, IHeapRef<T> { uint p = Address(x); return p != 0 && TypeOf(p) == T.First; }
    public static T Unchecked<T>(object? x) where T : struct, IHeapRef<T> => Make<T>(Address(x));
}

