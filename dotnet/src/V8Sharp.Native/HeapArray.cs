// Arrays of values and of heap references (JSValue[], Map[], ...) in the native heap. The translator puts
// this type wherever the engine has such an array, and the static class wherever it calls System.Array.
// Layout: header word, length, elements (4 bytes each, or doubles; arrays of doubles, property details and text, which are no references, have type numbers of their own).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace V8Sharp.Objects;

[CollectionBuilder(typeof(HeapArray), nameof(HeapArray.Create))]
public unsafe struct HeapArray<T> : IHeapRef<HeapArray<T>>, IReadOnlyList<T> where T : unmanaged
{
    internal const int kLength = 4, kData = 8;
    public uint Ptr;
    uint IHeapRef.Address => Ptr;
    uint IHeapRef<HeapArray<T>>.Ptr => Ptr;
    static uint IHeapRef<HeapArray<T>>.First => Dispatch.ArrayType + (typeof(T) == typeof(double) ? 1u : typeof(T) == typeof(PropertyDetails) || typeof(T) == typeof(CharPair) ? 2u : 0u);
    static uint IHeapRef<HeapArray<T>>.Count => 0;
    static int IHeapRef<HeapArray<T>>.Size => kData;

    public HeapArray(int length)
    {
        if (length < 0) throw new OverflowException();
        Ptr = Ref.AllocateArray(Dispatch.ArrayType + (typeof(T) == typeof(double) ? 1u : typeof(T) == typeof(PropertyDetails) || typeof(T) == typeof(CharPair) ? 2u : 0u), length, sizeof(T));
    }

    public HeapArray(uint length) : this(checked((int)length)) { }

    public int Length
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => *(int*)(Ref.s_base + Ptr + kLength);
    }

    public ref T this[int i]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            byte* p = Ref.s_base + Ptr;
            if ((uint)i >= *(uint*)(p + kLength)) Throw();
            return ref *(T*)(p + kData + (nuint)(uint)i * (nuint)sizeof(T));
        }
    }
    public ref T this[uint i] // as .NET arrays have
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref this[(int)i];
    }
    public ref T this[ulong i]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get { if (i > int.MaxValue) Throw(); return ref this[(int)i]; }
    }
    static void Throw() => throw new IndexOutOfRangeException();

    internal ref T Data
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => ref *(T*)(Ref.s_base + Ptr + kData);
    }

    /// <summary>A null array is an empty span, as for a .NET array.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> AsSpan() => Ptr == 0 ? default : new(Ref.s_base + Ptr + kData, Length);
    public Span<T> AsSpan(int start) => AsSpan()[start..];
    public Span<T> AsSpan(int start, int length) => AsSpan().Slice(start, length);
    public Span<T> AsSpan(Range r) => AsSpan()[r];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator Span<T>(HeapArray<T> a) => a.AsSpan();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static implicit operator ReadOnlySpan<T>(HeapArray<T> a) => a.AsSpan();
    /// <summary>a[i..j], a copy.</summary>
    public HeapArray<T> Slice(int start, int length) => HeapArray.Create<T>(AsSpan(start, length));
    public HeapArray<T> Copy() => HeapArray.Create<T>(AsSpan());
    public void CopyTo(HeapArray<T> to, int index) => AsSpan().CopyTo(to.AsSpan(index));
    public void CopyTo(Span<T> to) => AsSpan().CopyTo(to);
    public T[] ToManaged() => AsSpan().ToArray();

    public Enumerator GetEnumerator() => new(this);
    IEnumerator<T> IEnumerable<T>.GetEnumerator()
    {
        for (int i = 0; i < Length; i++) yield return this[i];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => ((IEnumerable<T>)this).GetEnumerator();
    int IReadOnlyCollection<T>.Count => Length;
    T IReadOnlyList<T>.this[int i] => this[i];
    public struct Enumerator(HeapArray<T> a)
    {
        int _i = -1;
        readonly int _n = a.Length;
        public bool MoveNext() => ++_i < _n;
        public readonly T Current => a[_i];
    }

    public static bool operator ==(HeapArray<T> a, HeapArray<T> b) => a.Ptr == b.Ptr;
    public static bool operator !=(HeapArray<T> a, HeapArray<T> b) => a.Ptr != b.Ptr;
    public override bool Equals(object? o) => o is IHeapRef x && x.Address == Ptr;
    public override int GetHashCode() => (int)Ptr;
}

public static class HeapArray
{
    static class Shared<T> where T : unmanaged { public static readonly HeapArray<T> Empty = Make(); static HeapArray<T> Make() { var a = new HeapArray<T>(0); Ref.Permanent(a.Ptr); return a; } }

    public static HeapArray<T> Empty<T>() where T : unmanaged => Shared<T>.Empty;
    public static HeapArray<T> Create<T>(ReadOnlySpan<T> items) where T : unmanaged
    {
        if (items.Length == 0) return Shared<T>.Empty;
        var a = new HeapArray<T>(items.Length);
        items.CopyTo(a.AsSpan());
        return a;
    }
    /// <summary>The copy of an array that .NET made (Span.ToArray, List.ToArray).</summary>
    public static HeapArray<T> From<T>(T[] a) where T : unmanaged => Create<T>(a);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ref T GetArrayDataReference<T>(HeapArray<T> a) where T : unmanaged => ref a.Data;
    public static HeapArray<T> AllocateArray<T>(int length, bool pinned = false) where T : unmanaged => new(length);
    public static HeapArray<T> AllocateUninitializedArray<T>(int length, bool pinned = false) where T : unmanaged => new(length);

    public static unsafe nint AddressOf<T>(HeapArray<T> a, int index) where T : unmanaged => (nint)Unsafe.AsPointer(ref Unsafe.Add(ref a.Data, index));

    // ---- System.Array ----

    public static void Copy<T>(HeapArray<T> from, HeapArray<T> to, int length) where T : unmanaged => from.AsSpan(0, length).CopyTo(to.AsSpan());
    public static void Copy<T>(HeapArray<T> from, int start, HeapArray<T> to, int index, int length) where T : unmanaged => from.AsSpan(start, length).CopyTo(to.AsSpan(index));
    public static void Clear<T>(HeapArray<T> a) where T : unmanaged => a.AsSpan().Clear();
    public static void Clear<T>(HeapArray<T> a, int start, int length) where T : unmanaged => a.AsSpan(start, length).Clear();
    public static void Fill<T>(HeapArray<T> a, T x) where T : unmanaged => a.AsSpan().Fill(x);
    public static void Fill<T>(HeapArray<T> a, T x, int start, int length) where T : unmanaged => a.AsSpan(start, length).Fill(x);
    public static void Resize<T>(ref HeapArray<T> a, int length) where T : unmanaged
    {
        if (a.Ptr != 0 && a.Length == length) return;
        var b = new HeapArray<T>(length);
        if (a.Ptr != 0) a.AsSpan(0, Math.Min(a.Length, length)).CopyTo(b.AsSpan());
        a = b;
    }
    public static int IndexOf<T>(HeapArray<T> a, T x) where T : unmanaged => IndexOf(a, x, 0, a.Length);
    public static int IndexOf<T>(HeapArray<T> a, T x, int start, int length) where T : unmanaged
    {
        for (int i = start; i < start + length; i++) if (EqualityComparer<T>.Default.Equals(a[i], x)) return i;
        return -1;
    }
    public static int FindIndex<T>(HeapArray<T> a, Predicate<T> p) where T : unmanaged
    {
        for (int i = 0; i < a.Length; i++) if (p(a[i])) return i;
        return -1;
    }
    public static bool Exists<T>(HeapArray<T> a, Predicate<T> p) where T : unmanaged => FindIndex(a, p) >= 0;
    public static bool TrueForAll<T>(HeapArray<T> a, Predicate<T> p) where T : unmanaged => FindIndex(a, x => !p(x)) < 0;
    public static void Sort<T>(HeapArray<T> a, Comparison<T> c) where T : unmanaged => a.AsSpan().Sort(c);
    public static void Reverse<T>(HeapArray<T> a) where T : unmanaged => a.AsSpan().Reverse();
    public static void Sort<T>(HeapArray<T> a) where T : unmanaged => a.AsSpan().Sort();
    public static HeapArray<R> ConvertAll<T, R>(T[] a, Converter<T, R> f) where R : unmanaged
    {
        var b = new HeapArray<R>(a.Length);
        for (int i = 0; i < a.Length; i++) b[i] = f(a[i]);
        return b;
    }
    public static HeapArray<T> FindAll<T>(HeapArray<T> a, Predicate<T> p) where T : unmanaged
    {
        var found = new HeapArray<T>(a.Length);
        int n = 0;
        for (int i = 0; i < a.Length; i++) if (p(a[i])) found[n++] = a[i];
        return Create<T>(found.AsSpan(0, n));
    }
}
