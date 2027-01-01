// The builtins Maglev calls for reduced calls of String, Array and RegExp
// methods (MaglevGraphBuilder.Builtins.cs): V8's StringSlice, StringSubstring,
// StringAt, StringIndexOf and ObjectIsArray nodes and the ArrayIndexOf* and
// ArrayIncludes* builtins. The String receivers were checked by the code.
using System.Runtime.CompilerServices;
using V8Sharp.Builtins;
using V8Sharp.Interpreter;
using V8Sharp.Objects;

namespace V8Sharp.Maglev;

public static class MaglevReducedBuiltins
{
    static int ClampRelative(int index, int length) => index < 0 ? Math.Max(index + length, 0) : Math.Min(index, length);

    public static JSValue StringSlice(Isolate isolate, JSValue receiver, int start, int end)
    {
        JSString s = Unsafe.As<JSString>(receiver._obj!);
        int length = s.Length;
        start = ClampRelative(start, length);
        end = ClampRelative(end, length);
        return end <= start ? ReadOnlyRoots.empty_string : BuiltinsString.SubString(isolate, s, start, end);
    }

    public static JSValue StringSubstring(Isolate isolate, JSValue receiver, int start, int end)
    {
        JSString s = Unsafe.As<JSString>(receiver._obj!);
        int length = s.Length;
        start = Math.Clamp(start, 0, length);
        end = Math.Clamp(end, 0, length);
        return BuiltinsString.SubString(isolate, s, Math.Min(start, end), Math.Max(start, end));
    }

    public static JSValue StringCharAt(Isolate isolate, JSValue receiver, int index)
    {
        JSString s = Unsafe.As<JSString>(receiver._obj!);
        return (uint)index < (uint)s.Length ? MaglevBuiltins.StringAt(isolate, receiver, index) : ReadOnlyRoots.empty_string;
    }

    public static int StringIndexOf(Isolate isolate, JSValue receiver, JSValue search, int start)
    {
        JSString s = Unsafe.As<JSString>(receiver._obj!);
        return BuiltinsString.StringIndexOf(s, Unsafe.As<JSString>(search._obj!), Math.Clamp(start, 0, s.Length));
    }

    public static JSValue StringIncludes(Isolate isolate, JSValue receiver, JSValue search, int start) =>
        StringIndexOf(isolate, receiver, search, start) >= 0 ? JSValue.True : JSValue.False;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue ObjectIsArray(Isolate isolate, JSValue value)
    {
        if (value._obj is not { } o) return JSValue.False;
        InstanceType type = o.InstanceType;
        if (type == InstanceType.JSArrayType) return JSValue.True;
        return type == InstanceType.JSProxyType ? ProxyIsArray(isolate, value) : JSValue.False;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static JSValue ProxyIsArray(Isolate isolate, JSValue value) => JSValue.FromBoolean(ObjectOps.IsArray(isolate, value));

    public static JSValue ArrayIndexOf(Isolate isolate, JSValue target, JSValue receiver, JSValue search) =>
        BuiltinsArray.TryFastIndexOf(isolate, receiver, search, out int index)
            ? JSValue.FromInt(index)
            : MaglevCalls.CallWithValues1(isolate, target, receiver, search, (int)ConvertReceiverMode.Any);

    public static JSValue ArrayIncludes(Isolate isolate, JSValue target, JSValue receiver, JSValue search) =>
        BuiltinsArray.TryFastIncludes(isolate, receiver, search, out bool found)
            ? JSValue.FromBoolean(found)
            : MaglevCalls.CallWithValues1(isolate, target, receiver, search, (int)ConvertReceiverMode.Any);

    /// <summary>
    /// Array.prototype.push(value) of a receiver whose maps are not known at
    /// the call (evaluating the argument could have changed them): the
    /// builtin's fast path. V8's TurboFan checks the maps of the load of
    /// "push" again (MapInference::RelyOnMapsPreferStability).
    /// </summary>
    public static JSValue ArrayPush(Isolate isolate, JSValue target, JSValue receiver, JSValue value) =>
        BuiltinsArray.TryFastPush(isolate, Unsafe.As<JSFunction>(target._obj!), receiver, value, out JSValue length)
            ? length
            : MaglevCalls.CallWithValues1(isolate, target, receiver, value, (int)ConvertReceiverMode.Any);

    /// <summary>Array.prototype.shift: the builtin's fast path (TryFastArrayShift).</summary>
    public static JSValue ArrayShift(Isolate isolate, JSValue target, JSValue receiver) =>
        BuiltinsArray.TryFastShift(isolate, receiver, out JSValue first)
            ? first
            : MaglevCalls.CallWithValues0(isolate, target, receiver, (int)ConvertReceiverMode.Any);

    public static JSValue RegExpPrototypeTest(Isolate isolate, JSValue target, JSValue receiver, JSValue str)
    {
        if (str._obj is { IsString: true } && BuiltinsRegExp.HasInitialRegExpMap(isolate, receiver._obj) &&
            BuiltinsRegExp.IsFastRegExpPermissive(isolate, receiver))
        {
#if V8SHARP_NATIVE_HEAP
            MachineHooks.RegExpTested?.Invoke(isolate, Unsafe.As<JSRegExp>(receiver._obj!));
#endif
            return JSValue.FromBoolean(BuiltinsRegExp.RegExpPrototypeExecBodyWithoutResultFast(isolate,
                Unsafe.As<JSRegExp>(receiver._obj!), Unsafe.As<JSString>(str._obj!)) is not null);
        }
        return MaglevCalls.CallWithValues1(isolate, target, receiver, str, (int)ConvertReceiverMode.Any);
    }

    /// <summary>
    /// A strict comparison of any two values (V8's StringEqual with
    /// kStringsOrOddballs and the StrictEqual builtin). It records no
    /// feedback: the code does not depend on the operands' types.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue StrictEqual(Isolate isolate, JSValue left, JSValue right)
    {
        HeapObject? l = left._obj;
        if (ReferenceEquals(l, right._obj) && !ReferenceEquals(l, NumberTag.Instance)) return JSValue.True;
        return StrictEqualSlow(left, right);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    static JSValue StrictEqualSlow(JSValue left, JSValue right)
    {
        HeapObject? l = left._obj, r = right._obj;
        if (ReferenceEquals(l, NumberTag.Instance))
        {
            return ReferenceEquals(r, NumberTag.Instance) && left._num == right._num ? JSValue.True : JSValue.False;
        }
        if (l is null || r is null) return JSValue.False;
        // Two internalized strings are equal only if they are the same object.
        if (l.IsString && r.IsString && Unsafe.As<JSString>(l).IsInternalized && Unsafe.As<JSString>(r).IsInternalized) return JSValue.False;
        return ObjectOps.StrictEquals(left, right) ? JSValue.True : JSValue.False;
    }
}
