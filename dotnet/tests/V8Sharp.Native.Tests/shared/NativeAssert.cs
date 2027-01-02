// xunit's assertions about references, for references that are structs here: in an object they are boxes, one each.
global using Assert = V8Sharp.Tests.NativeAssert;
using System.Runtime.CompilerServices;
using V8Sharp.Objects;

namespace V8Sharp.Tests;

public class NativeAssert : Xunit.Assert
{
    /// <summary>The object itself: null for a null reference.</summary>
    static object? Of(object? x) => x switch { IHeapRef { Address: 0 } => null, IHeapRef r => r.Address, _ => x };

    public static new void Same(object? expected, object? actual) { if (!Is(expected, actual)) Xunit.Assert.Equal(expected, actual); }
    public static new void NotSame(object? expected, object? actual) { if (Is(expected, actual)) throw new Xunit.Sdk.XunitException($"Assert.NotSame() Failure: {actual}"); }
    static bool Is(object? a, object? b) => (Of(a), Of(b)) is var (x, y) && (x is uint ? x.Equals(y) : (object?)x == y);

    public static new void Null(object? x) => Xunit.Assert.Null(Of(x));
    public static new void NotNull(object? x) => Xunit.Assert.NotNull(Of(x));

    public static new T IsType<T>(object? x)
    {
        if (x is not IHeapRef r) return Xunit.Assert.IsType<T>(x);
        uint address = r.Address;
        Xunit.Assert.Equal(typeof(T), address == 0 ? null : Ref.TypeOf(Unsafe.As<uint, HeapObject>(ref address)));
        return Unsafe.As<uint, T>(ref address);
    }
}
