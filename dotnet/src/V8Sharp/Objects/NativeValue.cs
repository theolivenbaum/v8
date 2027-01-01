#if V8SHARP_NATIVE_HEAP
// Declarations only: what JSValue needs from the native heap. The translated engine has
// src/V8Sharp.Native/NativeValue.cs instead of this file.
namespace V8Sharp.Objects;

static class NativeValue
{
    public static HeapObject? Object(uint v) => throw new NotSupportedException();
    public static uint Address(HeapObject? o) => throw new NotSupportedException();
    public static HeapObject? Reference(uint v) => throw new NotSupportedException();
    public static double Double(uint v) => throw new NotSupportedException();
    public static uint NewNumber(double d) => throw new NotSupportedException();
    public static bool IsHeapNumber(uint v) => throw new NotSupportedException();
    public static bool SameNumber(uint a, uint b) => throw new NotSupportedException();
    public static bool TryDouble(uint v, out double d) => throw new NotSupportedException();
    public static JSValue Number(double d) => throw new NotSupportedException();
}
#endif
