// Port of the fast element access paths of src/ic/accessor-assembler.cc
// (EmitElementLoad, HandleLoadICSmiHandlerLoadNamedCase's element case) and
// src/codegen/code-stub-assembler.cc (EmitElementStore, CheckForCapacityGrow)
// for the fast elements kinds and typed arrays. Everything else (dictionary,
// sealed/frozen, sloppy arguments) misses to the runtime.
using System.Runtime.CompilerServices;

namespace V8Sharp.IC;

public static class ElementAccess
{
    /// <summary>
    /// A keyed load through an element handler. Returns false when the
    /// handler does not apply (the caller misses).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryLoadFastElement(Isolate isolate, JSObject obj, double key, LoadHandler handler, out JSValue result)
    {
        result = default;
        if (handler.HandlerKind == LoadHandler.Kind.kElementWithTransition)
        {
            // Runtime_TransitionElementsKindWithKind, then the element load.
            if (obj.AsJSArray() is null || !ElementsKinds.IsFastElementsKind(obj.Map.ElementsKind)) return false;
            JSObject.TransitionElementsKind(isolate, obj, handler.ElementsKind);
            if (obj.Map.ElementsKind != handler.ElementsKind) return false;
        }
        if (!ElementsKinds.IsFastElementsKind(handler.ElementsKind))
        {
            if (ElementsKinds.IsTypedArrayOrRabGsabTypedArrayElementsKind(handler.ElementsKind) && obj.AsJSTypedArray() is { } typedArray)
            {
                return TryLoadTypedElement(isolate, typedArray, key, handler, out result);
            }
            // Dictionary, nonextensible, sealed and frozen elements take the runtime.
            return false;
        }
        int index = JSValue.TruncateToInt32(key);
        if (index != key || index < 0) return false;
        // Typed arrays keep their data in the buffer (their elements are the
        // empty byte array): they miss to the runtime.
        if (ElementsKinds.IsTypedArrayOrRabGsabTypedArrayElementsKind(obj.Map.ElementsKind)) return false;
        FixedArrayBase elements = obj.Elements;
        int length = handler.IsJSArray ? (int)Unsafe.As<JSArray>(obj).Length._num : elements.Length;
        if (index >= length)
        {
            if (!handler.AllowOutOfBounds || !Protectors.IsNoElementsIntact(isolate)) return false;
            result = JSValue.Undefined;
            return true;
        }
        if (elements.AsFixedArray() is { } fixedArray)
        {
            if (!ElementsKinds.IsSmiOrObjectElementsKind(handler.ElementsKind)) return false;
            JSValue value = fixedArray._data[index];
            if (value.IsTheHole)
            {
                if (!handler.AllowHandlingHole || !Protectors.IsNoElementsIntact(isolate)) return false;
                value = JSValue.Undefined;
            }
            result = value;
            return true;
        }
        if (elements.AsFixedDoubleArray() is { } doubleArray)
        {
            if (!ElementsKinds.IsDoubleElementsKind(handler.ElementsKind)) return false;
            double d = doubleArray._data[index];
            if (FixedDoubleArray.IsHoleBits(d))
            {
                if (!handler.AllowHandlingHole || !Protectors.IsNoElementsIntact(isolate)) return false;
                result = JSValue.Undefined;
                return true;
            }
            result = JSValue.FromNumber(d);
            return true;
        }
        return false;
    }

    /// <summary>
    /// EmitElementLoad for an in-bounds element of a typed array whose data is
    /// cached in the array (<see cref="JSTypedArray.FastData"/>): no buffer or
    /// backing store loads. False when the slower checks are needed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryLoadTypedElementFast(Isolate isolate, JSTypedArray array, double key, out JSValue result)
    {
        byte[]? data = array.FastData;
        if (data is not null && JSValue.TryGetIndex(key, out int index) && (uint)index < (uint)array.FastLength &&
            (Protectors.IsArrayBufferDetachingIntact(isolate) || !array.Buffer.WasDetached))
        {
            result = TypedArrayElementsOps.LoadElement(isolate, data, array.FastByteOffset, array.Map.ElementsKind, index);
            return true;
        }
        result = default;
        return false;
    }

    /// <summary>
    /// EmitElementStore of a Number into an in-bounds element of a typed array
    /// of a Number kind whose data is cached in the array (see
    /// <see cref="TryLoadTypedElementFast"/>). False when the slower checks are needed.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryStoreTypedElementFast(Isolate isolate, JSTypedArray array, double key, JSValue value)
    {
        byte[]? data = array.FastData;
        if (data is not null && value.IsNumber && JSValue.TryGetIndex(key, out int index) && (uint)index < (uint)array.FastLength)
        {
            ElementsKind kind = array.Map.ElementsKind;
            if (!ElementsKinds.IsBigIntTypedArrayElementsKind(kind) &&
                (Protectors.IsArrayBufferDetachingIntact(isolate) || !array.Buffer.WasDetached) &&
                (Protectors.IsArrayBufferMutableIntact(isolate) || !array.Buffer.IsImmutable))
            {
                TypedArrayElementsOps.StoreElement(data, array.FastByteOffset, kind, index, value._num);
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// EmitElementLoad for the typed array kinds: an in-bounds element, or
    /// undefined out of bounds (including detached) when the handler allows it.
    /// </summary>
    static bool TryLoadTypedElement(Isolate isolate, JSTypedArray array, double key, LoadHandler handler, out JSValue result)
    {
        if (TryLoadTypedElementFast(isolate, array, key, out result)) return true;
        long index = (long)key;
        if (index != key || index < 0) return false;
        if (TypedArrayElementsOps.TryGetFixedLength(array, out ulong fixedLength))
        {
            if ((ulong)index < fixedLength)
            {
                array.InitializeFastData();
                result = TypedArrayElementsOps.LoadElement(isolate, array, array.Map.ElementsKind, (int)index);
                return true;
            }
            if (!handler.AllowOutOfBounds) return false;
            result = JSValue.Undefined;
            return true;
        }
        ulong length = array.GetLength();
        if ((ulong)index >= length)
        {
            if (!handler.AllowOutOfBounds) return false;
            result = JSValue.Undefined;
            return true;
        }
        result = TypedArrayElementsOps.Load(isolate, array, (ulong)index);
        return true;
    }

    /// <summary>
    /// A keyed store through an element handler (EmitElementStore for the fast
    /// kinds). Returns false when the store needs the runtime (a value that
    /// does not fit the elements kind, a copy-on-write store, growth beyond
    /// the handler's store mode ...); the caller then misses.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryStoreFastElement(Isolate isolate, JSObject obj, double key, StoreHandler handler, JSValue value)
    {
        if (!handler.IsValid) return false;
        int index = JSValue.TruncateToInt32(key);
        if (index != key || index < 0) return false;
        if (handler.ElementsTransitionMap.AsMap() is { } transition)
        {
            // ElementsTransitionAndStore: the pessimistic transition to the most
            // general kind among the polymorphic receiver maps, then the store.
            // JSObject.TransitionElementsKind also feeds the transition back to
            // the allocation site (V8's CSA bails out to the runtime for that).
            if (!ElementsKinds.IsFastElementsKind(obj.Map.ElementsKind) ||
                !ElementsKinds.IsFastElementsKind(transition.ElementsKind) || obj.Elements.IsCowArray)
            {
                return false;
            }
            JSObject.TransitionElementsKind(isolate, obj, transition.ElementsKind);
        }
        ElementsKind kind = obj.Map.ElementsKind;
        if (!ElementsKinds.IsFastElementsKind(kind))
        {
            return ElementsKinds.IsTypedArrayOrRabGsabTypedArrayElementsKind(handler.ElementsKind) && obj.AsJSTypedArray() is { } typedArray &&
                   TryStoreTypedElement(isolate, typedArray, key, handler, value);
        }

        // The value must fit the elements kind without a transition.
        if (ElementsKinds.IsSmiElementsKind(kind))
        {
            if (!value.IsSmi) return false;
        }
        else if (ElementsKinds.IsDoubleElementsKind(kind))
        {
            if (!value.IsNumber) return false;
        }

        FixedArrayBase elements = obj.Elements;
        if (elements.IsCowArray) return false;
        JSArray? array = obj.AsJSArray();
        int length = array is not null ? (int)array.Length._num : elements.Length;
        if (index >= length)
        {
            // CheckForCapacityGrow: only an append at the end of a JSArray.
            if (array is null || handler.StoreMode != KeyedAccessStoreMode.kGrowAndHandleCOW || index != length) return false;
            // The appended index is a hole on the receiver: the prototype chain decides.
            if (!Protectors.IsNoElementsIntact(isolate)) return false;
            if (index >= elements.Length)
            {
                if (!ElementsAccessor.ForKind(kind).GrowCapacity(isolate, obj, (uint)index)) return false;
                if (obj.Map.ElementsKind != kind) return false;
                elements = obj.Elements;
            }
            if (!WriteElement(elements, kind, index, value)) return false;
            array.Length = JSValue.FromInt(index + 1);
            return true;
        }
        // Storing into a hole must look at the prototype chain (a setter or a
        // read-only element there) unless the NoElements protector is intact.
        if (ElementsKinds.IsHoleyElementsKind(kind) && !Protectors.IsNoElementsIntact(isolate) && IsHoleAt(elements, index))
        {
            return false;
        }
        return WriteElement(elements, kind, index, value);
    }

    /// <summary>
    /// GenericElementLoad (KeyedLoadIC_Megamorphic) for an element of a fast
    /// kind that is in bounds and not a hole, without a handler. False when
    /// the runtime must decide (holes and out-of-bounds keys look at the
    /// prototype chain, which V8 checks inline with BranchIfPrototypesHaveNoElements).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryLoadInBounds(JSObject obj, double key, out JSValue result)
    {
        result = default;
        if (!JSValue.TryGetIndex(key, out int index)) return false;
        if (obj.InstanceType == InstanceType.JSArrayType && index >= Unsafe.As<JSArray>(obj).Length._num) return false;
        ElementsKind kind = obj.Map.ElementsKind;
        FixedArrayBase elements = obj.Elements;
        if (elements.AsFixedArray() is { } fixedArray)
        {
            JSValue[] data = fixedArray._data;
            if ((uint)index >= (uint)data.Length || !ElementsKinds.IsSmiOrObjectElementsKind(kind)) return false;
            JSValue value = data[index];
            if (ReferenceEquals(value._obj, Oddball.TheHole)) return false;
            result = value;
            return true;
        }
        if (elements.AsFixedDoubleArray() is { } doubleArray)
        {
            double[] data = doubleArray._data;
            if ((uint)index >= (uint)data.Length || !ElementsKinds.IsDoubleElementsKind(kind) || FixedDoubleArray.IsHoleBits(data[index]))
            {
                return false;
            }
            result = JSValue.FromNumber(data[index]);
            return true;
        }
        return false;
    }

    /// <summary>
    /// The in-bounds case of TryStoreFastElement that needs no transition, no
    /// growth and no prototype chain check: an element of a fast kind that the
    /// value fits, stored over a non-hole value (so holey kinds need no
    /// NoElements protector). False when the full path must decide.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryStoreInBounds(JSObject obj, double key, JSValue value)
    {
        if (!JSValue.TryGetIndex(key, out int index)) return false;
        FixedArrayBase elements = obj.Elements;
        ElementsKind kind = obj.Map.ElementsKind;
        if (obj.InstanceType == InstanceType.JSArrayType && index >= Unsafe.As<JSArray>(obj).Length._num) return false;
        if (elements.AsFixedArray() is { } fixedArray)
        {
            JSValue[] data = fixedArray._data;
            if ((uint)index >= (uint)data.Length || fixedArray.IsCowArray) return false;
            if (ElementsKinds.IsSmiElementsKind(kind))
            {
                if (!value.IsSmi) return false;
            }
            else if (!ElementsKinds.IsObjectElementsKind(kind))
            {
                return false;
            }
            ref JSValue slot = ref data[index];
            if (ReferenceEquals(slot._obj, Oddball.TheHole)) return false;
            JSValue.StoreSlot(ref slot, value);
            return true;
        }
        if (elements.AsFixedDoubleArray() is { } doubleArray)
        {
            double[] data = doubleArray._data;
            if ((uint)index >= (uint)data.Length || !ElementsKinds.IsDoubleElementsKind(kind) ||
                !ReferenceEquals(value._obj, NumberTag.Instance) || FixedDoubleArray.IsHoleBits(data[index]))
            {
                return false;
            }
            doubleArray.Set(index, value._num);
            return true;
        }
        return false;
    }

    /// <summary>
    /// EmitElementStoreTypedArray for a value that needs no conversion (a
    /// Number, or a BigInt for the BigInt kinds; anything else takes the
    /// runtime, which converts it). Out of bounds, including detached, the
    /// store is skipped when the handler's store mode ignores out-of-bounds
    /// stores and misses otherwise.
    /// </summary>
    static bool TryStoreTypedElement(Isolate isolate, JSTypedArray array, double key, StoreHandler handler, JSValue value)
    {
        if (TryStoreTypedElementFast(isolate, array, key, value)) return true;
        if (ElementsKinds.IsBigIntTypedArrayElementsKind(handler.ElementsKind) ? value._obj.AsBigInt() is null : !value.IsNumber)
        {
            return false;
        }
        long index = (long)key;
        if (index != key) return false;
        if (value.IsNumber && TypedArrayElementsOps.TryGetFixedLength(array, out ulong fixedLength) && (ulong)index < fixedLength &&
            !array.Buffer.IsImmutable)
        {
            array.InitializeFastData();
            TypedArrayElementsOps.StoreElement(array, array.Map.ElementsKind, (int)index, value._num);
            return true;
        }
        bool ignoresOob = handler.StoreMode == KeyedAccessStoreMode.kIgnoreTypedArrayOOB;
        if (ignoresOob)
        {
            // An immutable buffer must throw in the runtime.
            if (array.Buffer.IsImmutable) return false;
            if (!TypedArrayElementsOps.TryGetLengthAndValidate(array, TypedArrayAccessMode.kRead, out ulong readLength)) return true;
            // Skip the store beyond the length or to a negative index.
            if ((ulong)index >= readLength) return true;
        }
        else
        {
            if (!TypedArrayElementsOps.TryGetLengthAndValidate(array, TypedArrayAccessMode.kWrite, out ulong length)) return false;
            if ((ulong)index >= length) return false;
        }
        TypedArrayElementsOps.StoreNumeric(array, (ulong)index, value);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    /// <summary>
    /// EmitGenericElementStore (KeyedStoreGeneric) for a fast elements kind
    /// the value fits without a transition: in-bounds stores, holes included,
    /// and the append at a JSArray's length (growing its capacity), when no
    /// prototype has elements (BranchIfPrototypesHaveNoElements). False when
    /// the runtime must decide (transitions, other growth, prototype objects,
    /// read-only lengths).
    /// </summary>
    public static bool TryStoreGeneric(Isolate isolate, JSObject obj, double key, JSValue value)
    {
        if (TryStoreInBounds(obj, key, value)) return true;
        if (!JSValue.TryGetIndex(key, out int index)) return false;
        Map map = obj.Map;
        ElementsKind kind = map.ElementsKind;
        if (!ElementsKinds.IsFastElementsKind(kind) || map.IsPrototypeMap) return false;
        if (ElementsKinds.IsSmiElementsKind(kind))
        {
            if (!value.IsSmi) return false;
        }
        else if (ElementsKinds.IsDoubleElementsKind(kind) && !value.IsNumber)
        {
            return false;
        }
        FixedArrayBase elements = obj.Elements;
        if (elements.IsCowArray || !PrototypesHaveNoElements(map)) return false;
        JSArray? array = obj.AsJSArray();
        int length = array is not null ? (int)array.Length._num : elements.Length;
        if (index < length)
        {
            // A hole (TryStoreInBounds stored everything else it could).
            return index < elements.Length && IsHoleAt(elements, index) && WriteElement(elements, kind, index, value);
        }
        // The append at the end of a JSArray (V8: if_grow, for JSArrays only).
        if (array is null || index != length || JSArray.HasReadOnlyLength(array)) return false;
        if (index >= elements.Length)
        {
            if (!ElementsAccessor.ForKind(kind).GrowCapacity(isolate, obj, (uint)index)) return false;
            if (obj.Map.ElementsKind != kind) return false;
            elements = obj.Elements;
        }
        if (!WriteElement(elements, kind, index, value)) return false;
        array.Length = JSValue.FromInt(index + 1);
        return true;
    }

    /// <summary>
    /// BranchIfPrototypesHaveNoElements: every prototype is an ordinary
    /// JSObject without elements, so a hole or an index past the end reads
    /// undefined and a store there finds no setter.
    /// </summary>
    static bool PrototypesHaveNoElements(Map map)
    {
        for (JSReceiver? prototype = map.Prototype; prototype is not null; prototype = prototype.Map.Prototype)
        {
            if (Map.IsSpecialReceiverMap(prototype.Map) || prototype.AsJSObject() is not { } p || p.Elements.Length != 0 ||
                !ElementsKinds.IsFastElementsKind(p.Map.ElementsKind) && p.Map.ElementsKind != ElementsKind.DICTIONARY_ELEMENTS)
            {
                return false;
            }
        }
        return true;
    }

    static bool IsHoleAt(FixedArrayBase elements, int index) => elements switch
    {
        FixedArray fixedArray => fixedArray.IsTheHole(index),
        FixedDoubleArray doubleArray => doubleArray.IsTheHole(index),
        _ => false,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool WriteElement(FixedArrayBase elements, ElementsKind kind, int index, JSValue value)
    {
        if (elements.AsFixedArray() is { } fixedArray)
        {
            if (!ElementsKinds.IsSmiOrObjectElementsKind(kind)) return false;
            JSValue.StoreSlot(ref fixedArray._data[index], value);
            return true;
        }
        if (elements.AsFixedDoubleArray() is { } doubleArray)
        {
            if (!ElementsKinds.IsDoubleElementsKind(kind)) return false;
            doubleArray.Set(index, value._num);
            return true;
        }
        return false;
    }
}
