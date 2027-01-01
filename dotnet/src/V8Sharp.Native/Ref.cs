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

public static unsafe class Ref
{
    /// <summary>The 4 GB that 32-bit references are offsets into.</summary>
    internal static readonly byte* s_base = ReserveCage();
    const ulong kCage = 1UL << 32;
    const uint kChunk = 256 * 1024;
    /// <summary>Nothing is collected yet: stop a runaway script before it takes the machine's memory.</summary>
    const long kLimit = 5L << 29;
    /// <summary>What is below stays unmapped: a null reference faults.</summary>
    public const uint kFirstPage = 64 * 1024;
    static long s_next = 2 * kFirstPage;

    static byte* ReserveCage()
    {
        byte* cage = Platform.Reserve(kCage, 1UL << 32);
        Platform.Commit(cage + kFirstPage, kFirstPage);
        NativeValue.Initialize(cage + kFirstPage);
        return cage;
    }

    [ThreadStatic] static uint t_top, t_end;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Allocate(uint type, int size)
    {
        uint top = t_top, end = top + (((uint)size + 7) & ~7u);
        if (end > t_end) return AllocateSlow(type, size);
        t_top = end;
        *(uint*)(s_base + top) = type;
        if (Dispatch.Managed[type].Length != 0) AddSlots(type, top);
        return top;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static uint AllocateSlow(uint type, int size)
    {
        long chunk = Interlocked.Add(ref s_next, kChunk) - kChunk;
        if (chunk + kChunk > kLimit) throw new OutOfMemoryException("V8Sharp: the native heap is full");
        Platform.Commit(s_base + chunk, kChunk);
        t_top = (uint)chunk;
        t_end = (uint)(chunk + kChunk);
        return Allocate(type, size);
    }

    /// <summary>An array: header, length, elements. Zeroed.</summary>
    public static uint AllocateArray(uint type, int length, int elementSize)
    {
        long size = HeapArray<uint>.kData + (long)length * elementSize;
        uint p = size < kChunk / 4 ? Allocate(type, (int)size) : AllocateLarge(type, size);
        *(int*)(s_base + p + HeapArray<uint>.kLength) = length;
        return p;
    }

    static uint AllocateLarge(uint type, long size)
    {
        size = (size + kFirstPage - 1) & ~(long)(kFirstPage - 1);
        long p = Interlocked.Add(ref s_next, size) - size;
        if (p + size > kLimit) throw new OutOfMemoryException("V8Sharp: the native heap is full");
        Platform.Commit(s_base + p, (nuint)size);
        *(uint*)(s_base + p) = type;
        return (uint)p;
    }

    // ---- Fields -----------------------------------------------------------------------------------------

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T At<T>(uint p, int offset) => ref Unsafe.AsRef<T>(s_base + p + offset);

    const int kSlotBits = 14;
    static readonly object?[][] s_slots = new object?[1 << 17][];
    static int s_slotCount;

    static void AddSlots(uint type, uint p)
    {
        foreach (int offset in Dispatch.Managed[type])
        {
            int slot = Interlocked.Increment(ref s_slotCount);
            if (Volatile.Read(ref s_slots[slot >> kSlotBits]) is null) Interlocked.CompareExchange(ref s_slots[slot >> kSlotBits], new object?[1 << kSlotBits], null);
            At<int>(p, Math.Abs(offset)) = slot;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ref object? Slot(int slot) =>
        ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(s_slots), slot >> kSlotBits)), slot & ((1 << kSlotBits) - 1));

    /// <summary>A field of a .NET reference type.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T Managed<T>(uint p, int offset) => ref Unsafe.As<object?, T>(ref Slot(At<int>(p, offset)));

    /// <summary>A field whose type is a struct with .NET references in it.</summary>
    public static ref T Boxed<T>(uint p, int offset)
    {
        ref object? slot = ref Slot(At<int>(p, offset));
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
        Span<int> slots = stackalloc int[managed.Length];
        for (int i = 0; i < managed.Length; i++) slots[i] = At<int>(to, Math.Abs(managed[i]));
        new ReadOnlySpan<byte>(s_base + from + 4, size - 4).CopyTo(new Span<byte>(s_base + to + 4, size - 4));
        for (int i = 0; i < managed.Length; i++)
        {
            if (managed[i] < 0) throw new NotSupportedException("clone of " + Dispatch.Types[type]);
            Slot(slots[i]) = Slot(At<int>(to, managed[i]));
            At<int>(to, managed[i]) = slots[i];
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

    public static object? Box<T>(T x) where T : struct, IHeapRef<T> => x.Ptr == 0 ? null : x;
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
    public static bool Is<T>(object? x) where T : struct, IHeapRef<T> => Test<T>(Address(x));
    public static bool Is<T>(object? x, out T y) where T : struct, IHeapRef<T> { uint p = Address(x); y = Make<T>(p); return Test<T>(p); }
    public static T As<T>(object? x) where T : struct, IHeapRef<T> { uint p = Address(x); return Test<T>(p) ? Make<T>(p) : default; }
    public static bool Exact<T>(object? x) where T : struct, IHeapRef<T> { uint p = Address(x); return p != 0 && TypeOf(p) == T.First; }
    public static T Unchecked<T>(object? x) where T : struct, IHeapRef<T> => Make<T>(Address(x));
}

/// <summary>WeakReference to a heap object. Strong until the heap has a collector.</summary>
public sealed class HeapWeakReference<T>(T target) where T : struct, IHeapRef<T>
{
    T _target = target;
    public bool TryGetTarget(out T t) { t = _target; return t.Ptr != 0; }
    public void SetTarget(T t) => _target = t;
}

/// <summary>ConditionalWeakTable with heap references as keys or values. Strong until the heap has a collector.</summary>
public sealed class EphemeronTable<K, V> : IEnumerable<KeyValuePair<K, V>> where K : notnull
{
    readonly Dictionary<K, V> _entries = new(typeof(K).IsValueType ? null : (IEqualityComparer<K>)(object)ReferenceEqualityComparer.Instance);
    public bool TryGetValue(K k, out V v) { lock (_entries) return _entries.TryGetValue(k, out v!); }
    public void Add(K k, V v) { lock (_entries) _entries.Add(k, v); }
    public bool TryAdd(K k, V v) { lock (_entries) return _entries.TryAdd(k, v); }
    public void AddOrUpdate(K k, V v) { lock (_entries) _entries[k] = v; }
    public bool Remove(K k) { lock (_entries) return _entries.Remove(k); }
    public bool Remove(K k, out V v) { lock (_entries) return _entries.Remove(k, out v!); }
    public void Clear() { lock (_entries) _entries.Clear(); }
    public V GetValue(K k, Func<K, V> f) => GetOrAdd(k, f);
    public V GetOrAdd(K k, Func<K, V> f) { lock (_entries) return _entries.TryGetValue(k, out V? v) ? v : _entries[k] = f(k); }
    public V GetOrAdd(K k, V v) { lock (_entries) return _entries.TryGetValue(k, out V? old) ? old : _entries[k] = v; }
    public V GetOrCreateValue(K k) => GetOrAdd(k, static _ => Activator.CreateInstance<V>());
    public IEnumerator<KeyValuePair<K, V>> GetEnumerator() { lock (_entries) return ((IEnumerable<KeyValuePair<K, V>>)_entries.ToArray()).GetEnumerator(); }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
