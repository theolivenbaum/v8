// Type tests of heap objects: V8's Is<T>/TryCast<T> (src/objects/casting.h,
// instance-type-checkers.h), an instance type comparison.
//
// C#'s "is" and "as" are calls into the runtime's cast helpers in precompiled
// (ReadyToRun) code, for sealed classes too, and while the process warms up
// those helpers run with the CLR's profiling counters in them. These tests are
// a comparison inline in every tier: the exact type for a sealed class, the
// instance type range for the abstract ones.
using System.Runtime.CompilerServices;
using V8Sharp.IC;
using V8Sharp.Interpreter;

namespace V8Sharp.Objects;

internal static class HeapObjectCasts
{
    /// <summary>Whether <paramref name="o"/> is a T, for the abstract classes with an instance type range.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool HasAbstractType<T>(HeapObject o)
    {
        if (typeof(T) == typeof(JSReceiver)) return InstanceTypeChecks.IsJSReceiver(o.InstanceType);
        if (typeof(T) == typeof(JSObject)) return InstanceTypeChecks.IsJSObject(o.InstanceType);
        if (typeof(T) == typeof(JSString)) return InstanceTypeChecks.IsString(o.InstanceType);
        return InstanceTypeChecks.IsName(o.InstanceType);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSReceiver? AsJSReceiver(this HeapObject? o) =>
        o is not null && InstanceTypeChecks.IsJSReceiver(o.InstanceType) ? Unsafe.As<JSReceiver>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSObject? AsJSObject(this HeapObject? o) =>
        o is not null && InstanceTypeChecks.IsJSObject(o.InstanceType) ? Unsafe.As<JSObject>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Name? AsName(this HeapObject? o) =>
        o is not null && InstanceTypeChecks.IsName(o.InstanceType) ? Unsafe.As<Name>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSString? AsJSString(this HeapObject? o) =>
        o is not null && InstanceTypeChecks.IsString(o.InstanceType) ? Unsafe.As<JSString>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static SeqString? AsSeqString(this object? o) =>
        o is not null && o.GetType() == typeof(SeqString) ? Unsafe.As<SeqString>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ConsString? AsConsString(this object? o) =>
        o is not null && o.GetType() == typeof(ConsString) ? Unsafe.As<ConsString>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static SlicedString? AsSlicedString(this object? o) =>
        o is not null && o.GetType() == typeof(SlicedString) ? Unsafe.As<SlicedString>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Symbol? AsSymbol(this object? o) =>
        o is not null && o.GetType() == typeof(Symbol) ? Unsafe.As<Symbol>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Oddball? AsOddball(this object? o) =>
        o is not null && o.GetType() == typeof(Oddball) ? Unsafe.As<Oddball>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static BigInt? AsBigInt(this object? o) =>
        o is not null && o.GetType() == typeof(BigInt) ? Unsafe.As<BigInt>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Map? AsMap(this object? o) =>
        o is not null && o.GetType() == typeof(Map) ? Unsafe.As<Map>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FixedArray? AsFixedArray(this object? o) =>
        o is not null && o.GetType() == typeof(FixedArray) ? Unsafe.As<FixedArray>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FixedDoubleArray? AsFixedDoubleArray(this object? o) =>
        o is not null && o.GetType() == typeof(FixedDoubleArray) ? Unsafe.As<FixedDoubleArray>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSFunction? AsJSFunction(this object? o) =>
        o is not null && o.GetType() == typeof(JSFunction) ? Unsafe.As<JSFunction>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSArray? AsJSArray(this object? o) =>
        o is not null && o.GetType() == typeof(JSArray) ? Unsafe.As<JSArray>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSProxy? AsJSProxy(this object? o) =>
        o is not null && o.GetType() == typeof(JSProxy) ? Unsafe.As<JSProxy>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSRegExp? AsJSRegExp(this object? o) =>
        o is not null && o.GetType() == typeof(JSRegExp) ? Unsafe.As<JSRegExp>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSGlobalObject? AsJSGlobalObject(this object? o) =>
        o is not null && o.GetType() == typeof(JSGlobalObject) ? Unsafe.As<JSGlobalObject>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSGlobalProxy? AsJSGlobalProxy(this object? o) =>
        o is not null && o.GetType() == typeof(JSGlobalProxy) ? Unsafe.As<JSGlobalProxy>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSPrimitiveWrapper? AsJSPrimitiveWrapper(this object? o) =>
        o is not null && o.GetType() == typeof(JSPrimitiveWrapper) ? Unsafe.As<JSPrimitiveWrapper>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSTypedArray? AsJSTypedArray(this object? o) =>
        o is not null && o.GetType() == typeof(JSTypedArray) ? Unsafe.As<JSTypedArray>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSBoundFunction? AsJSBoundFunction(this object? o) =>
        o is not null && o.GetType() == typeof(JSBoundFunction) ? Unsafe.As<JSBoundFunction>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static LoadHandler? AsLoadHandler(this object? o) =>
        o is not null && o.GetType() == typeof(LoadHandler) ? Unsafe.As<LoadHandler>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static StoreHandler? AsStoreHandler(this object? o) =>
        o is not null && o.GetType() == typeof(StoreHandler) ? Unsafe.As<StoreHandler>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static AccessorPair? AsAccessorPair(this object? o) =>
        o is not null && o.GetType() == typeof(AccessorPair) ? Unsafe.As<AccessorPair>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static AccessorInfo? AsAccessorInfo(this object? o) =>
        o is not null && o.GetType() == typeof(AccessorInfo) ? Unsafe.As<AccessorInfo>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static PropertyCell? AsPropertyCell(this object? o) =>
        o is not null && o.GetType() == typeof(PropertyCell) ? Unsafe.As<PropertyCell>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static SharedFunctionInfo? AsSharedFunctionInfo(this object? o) =>
        o is not null && o.GetType() == typeof(SharedFunctionInfo) ? Unsafe.As<SharedFunctionInfo>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static FeedbackVector? AsFeedbackVector(this object? o) =>
        o is not null && o.GetType() == typeof(FeedbackVector) ? Unsafe.As<FeedbackVector>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static TransitionArray? AsTransitionArray(this object? o) =>
        o is not null && o.GetType() == typeof(TransitionArray) ? Unsafe.As<TransitionArray>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static NumberDictionary? AsNumberDictionary(this object? o) =>
        o is not null && o.GetType() == typeof(NumberDictionary) ? Unsafe.As<NumberDictionary>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static WeakCell? AsWeakCell(this object? o) =>
        o is not null && o.GetType() == typeof(WeakCell) ? Unsafe.As<WeakCell>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static NativeContext? AsNativeContext(this object? o) =>
        o is not null && o.GetType() == typeof(NativeContext) ? Unsafe.As<NativeContext>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSPromise? AsJSPromise(this object? o) =>
        o is not null && o.GetType() == typeof(JSPromise) ? Unsafe.As<JSPromise>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ScopeInfo? AsScopeInfo(this object? o) =>
        o is not null && o.GetType() == typeof(ScopeInfo) ? Unsafe.As<ScopeInfo>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static BytecodeArray? AsBytecodeArray(this object? o) =>
        o is not null && o.GetType() == typeof(BytecodeArray) ? Unsafe.As<BytecodeArray>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static AllocationSite? AsAllocationSite(this object? o) =>
        o is not null && o.GetType() == typeof(AllocationSite) ? Unsafe.As<AllocationSite>(o) : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static JSArgumentsObject? AsJSArgumentsObject(this object? o) =>
        o is not null && o.GetType() == typeof(JSArgumentsObject) ? Unsafe.As<JSArgumentsObject>(o) : null;
}
