// Port of the load ICs of src/ic/ic.cc (LoadIC, LoadGlobalIC, KeyedLoadIC and
// the KeyedHasIC flavour) with their miss handlers (Runtime_LoadIC_Miss,
// Runtime_KeyedLoadIC_Miss, Runtime_LoadGlobalIC_Miss ...), and of the load
// handler dispatch of src/ic/accessor-assembler.cc (HandleLoadICHandlerCase,
// HandleLoadICSmiHandlerCase, HandleLoadICProtoHandler, LoadIC_BytecodeHandler,
// the megamorphic stub cache probe).
using System.Runtime.CompilerServices;
using V8Sharp.Builtins;
using V8Sharp.Interpreter;
using V8Sharp.Runtime;

namespace V8Sharp.IC;

public sealed class LoadIC : IC
{
    public LoadIC(Isolate isolate, FeedbackVector? vector, int slot, FeedbackSlotKind kind)
        : base(isolate, vector, slot, kind) { }

    bool ShouldThrowReferenceError() => IsLoadGlobalIC && _kind == FeedbackSlotKind.kLoadGlobalNotInsideTypeof;

    // ---- Interpreter entry points (AccessorAssembler) -------------------------------------

    /// <summary>
    /// GetNamedProperty: LoadIC_BytecodeHandler. Tries the monomorphic and
    /// polymorphic feedback, then the stub cache when megamorphic, then misses.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue LoadNamed(Isolate isolate, FeedbackVector? vector, int slot, JSValue receiver, Name name) =>
        LoadNamedCore(isolate, vector, slot, receiver, name, false, out _);

    /// <summary>
    /// <see cref="LoadNamed"/> for the interpreter, which calls JavaScript
    /// getters as it calls functions (V8's accessor handlers call the getter
    /// with the CallFunction builtin, on the same stack): when the feedback's
    /// handler is a JavaScript getter (own, kAccessorPair, or on the prototype
    /// chain, kAccessorFromPrototype), returns undefined with the getter in
    /// <paramref name="getter"/> and loads nothing; the caller calls it with
    /// the receiver.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue LoadNamedOrGetter(Isolate isolate, FeedbackVector? vector, int slot, JSValue receiver, Name name,
        out JSFunction? getter) =>
        LoadNamedCore(isolate, vector, slot, receiver, name, true, out getter);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static JSValue LoadNamedCore(Isolate isolate, FeedbackVector? vector, int slot, JSValue receiver, Name name,
        bool wantGetter, out JSFunction? getter)
    {
        getter = null;
        if (vector is not null)
        {
            HeapObject? o = receiver._obj;
            if (o is not null && o.InstanceType >= InstanceTypeChecks.FirstJSReceiver)
            {
                JSValue[] slots = vector.Slots;
                var r = Unsafe.As<JSReceiver>(o);
                Map map = r.Map;
                HeapObject? feedback = slots[slot]._obj;
                HeapObject? found = null;
                if (ReferenceEquals(feedback, map))
                {
                    found = slots[slot + 1]._obj;
                }
                else if (feedback.AsFixedArray() is { } polymorphic)
                {
                    // AccessorAssembler::HandlePolymorphicCase: the (map, handler) pairs.
                    JSValue[] data = polymorphic.Data;
                    for (int i = 0; i + 1 < data.Length; i += 2)
                    {
                        if (ReferenceEquals(data[i]._obj, map))
                        {
                            found = data[i + 1]._obj;
                            break;
                        }
                    }
                }
                else if (ReferenceEquals(feedback, ReadOnlyRoots.megamorphic_symbol) && isolate.ICState is { } icState)
                {
                    // LoadIC_Megamorphic: TryProbeStubCache.
                    found = icState.LoadStubCache.Get(name, map);
                }
                if (found.AsLoadHandler() is { } handler)
                {
                    // The hits of AccessorAssembler::HandleLoadICHandlerCase handled
                    // here: an own field, and a constant on the prototype chain (methods).
                    if (handler.OwnFieldIndex >= 0) return Unsafe.As<JSObject>(r).FieldAt(handler.OwnFieldIndex);
                    if (handler.IsPrototypeConstant && handler.IsValid) return handler.Data;
                    if (handler.PrototypeFieldIndex >= 0 && handler.IsValid)
                    {
                        // HandleLoadICProtoHandler for a field of the holder: the
                        // validity cell guards the chain, so the holder's map too.
                        JSValue value = Unsafe.As<JSObject>(handler.Holder!).FieldAt(handler.PrototypeFieldIndex);
                        if (!ReferenceEquals(value._obj, Oddball.Uninitialized)) return value;
                    }
                    // JSArray length: V8's field load of JSArray::kLengthOffset
                    // (kField with kArrayLengthFieldDescriptorIndex); the handler
                    // is recorded only for JSArray maps.
                    if (handler.HandlerKind == LoadHandler.Kind.kArrayLength) return Unsafe.As<JSArray>(r).Length;
                    // LoadHandler::LoadFullChain for a missing property: the
                    // validity cell guards the chain; a dictionary-mode receiver
                    // could have it (LookupOnLookupStartObject).
                    if (handler.HandlerKind == LoadHandler.Kind.kNonExistent && handler.IsValid && !map.IsDictionaryMap) return default;
                    // LoadHandler::LoadNormal: the property dictionary of the
                    // receiver, or of the holder when the receiver is fast (a
                    // dictionary-mode receiver could have the name itself);
                    // CallGetterIfAccessor for an accessor pair.
                    if (handler.HandlerKind == LoadHandler.Kind.kNormal && handler.IsValid &&
                        (handler.Holder is null ? map.IsDictionaryMap : !map.IsDictionaryMap) &&
                        (handler.Holder ?? r).AsJSObject() is { HasFastProperties: false } dictionaryHolder && dictionaryHolder.AsJSGlobalObject() is null)
                    {
                        NameDictionary dictionary = dictionaryHolder.PropertyDictionary;
                        InternalIndex entry = dictionary.FindEntry(name);
                        if (entry.IsFound)
                        {
                            JSValue value = dictionary.ValueAt(entry);
                            if (dictionary.DetailsAt(entry).Kind == PropertyKind.Data) return value;
                            if (wantGetter && value._obj.AsAccessorPair() is { } pair && pair.Getter._obj.AsJSFunction() is { } dictionaryGetter)
                            {
                                getter = dictionaryGetter;
                                return default;
                            }
                        }
                    }
                    // A builtin getter on the prototype chain whose fast case needs
                    // no frame (typed array length: BuiltinFastPaths.TryCall0).
                    if (handler.HandlerKind == LoadHandler.Kind.kAccessorFromPrototype && handler.IsValid && !map.IsDictionaryMap)
                    {
                        if (BuiltinFastPaths.TryCall0(isolate, handler.Data, receiver, out JSValue getterResult)) return getterResult;
                        if (wantGetter && handler.Data._obj.AsJSFunction() is { } prototypeGetter)
                        {
                            getter = prototypeGetter;
                            return default;
                        }
                    }
                    // An own accessor of a fast-mode receiver (the map check
                    // covers the descriptor, so the pair is the receiver's).
                    if (wantGetter && handler.HandlerKind == LoadHandler.Kind.kAccessorPair && handler.IsValid &&
                        Unsafe.As<AccessorPair>(handler.Data._obj!).Getter._obj.AsJSFunction() is { } ownGetter)
                    {
                        getter = ownGetter;
                        return default;
                    }
                    // F.prototype (LoadHandler::LoadFunctionPrototype: LoadJSFunctionPrototype).
                    if (handler.HandlerKind == LoadHandler.Kind.kFunctionPrototype && r.AsJSFunction() is { } function &&
                        !function.PrototypeRequiresRuntimeLookup() && function.HasPrototype)
                    {
                        return function.Prototype;
                    }
                }
            }
            else if (o is not null && o.IsString)
            {
                // A String receiver: the monomorphic hits on the (native
                // context's) String map, string.length and String.prototype
                // methods (LoadHandler::LoadStringLength and a constant on the
                // prototype chain in HandleLoadICHandlerCase).
                JSValue[] slots = vector.Slots;
                if (slots[slot]._obj.AsMap() is { } feedbackMap && slots[slot + 1]._obj.AsLoadHandler() is { } handler &&
                    ReferenceEquals(feedbackMap, isolate.Context?.NativeContext.ICPrimitiveMaps?.StringMap))
                {
                    if (handler.HandlerKind == LoadHandler.Kind.kStringLength) return JSValue.FromInt(Unsafe.As<JSString>(o).Length);
                    if (handler.IsPrototypeConstant && handler.IsValid) return handler.Data;
                }
            }
        }
        return LoadNamedSlow(isolate, vector, slot, receiver, name);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static JSValue LoadNamedSlow(Isolate isolate, FeedbackVector? vector, int slot, JSValue receiver, Name name)
    {
        if (vector is not null)
        {
            Map? map = ICMaps.MapOf(isolate, receiver);
            if (map is not null)
            {
                JSValue feedback = vector.Slots[slot];
                HeapObject? handler = null;
                if (ReferenceEquals(feedback._obj, map))
                {
                    handler = vector.Slots[slot + 1].HeapObjectOrNull;
                }
                else if (feedback._obj.AsFixedArray() is { } polymorphic)
                {
                    handler = FindPolymorphicHandler(polymorphic, map);
                }
                else if (ReferenceEquals(feedback._obj, ReadOnlyRoots.megamorphic_symbol))
                {
                    handler = ICIsolateState.Get(isolate).LoadStubCache.Get(name, map);
                }
                if (handler.AsLoadHandler() is { } loadHandler && TryHandleLoad(isolate, loadHandler, receiver, name, out JSValue result))
                {
                    return result;
                }
            }
        }
        else if (isolate.Flags.use_ic)
        {
            // LoadIC_NoFeedback: probe the megamorphic cache, then the runtime.
            Map? map = ICMaps.MapOf(isolate, receiver);
            if (map is not null && ICIsolateState.Get(isolate).LoadStubCache.Get(name, map).AsLoadHandler() is { } cached &&
                TryHandleLoad(isolate, cached, receiver, name, out JSValue result))
            {
                return result;
            }
        }
        return Miss(isolate, vector, slot, receiver, name);
    }

    /// <summary>The handler for <paramref name="map"/> in a polymorphic (map, handler) array.</summary>
    public static HeapObject? FindPolymorphicHandler(FixedArray array, Map map)
    {
        JSValue[] data = array.Data;
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            if (ReferenceEquals(data[i]._obj, map)) return data[i + 1].HeapObjectOrNull;
        }
        return null;
    }

    /// <summary>Runtime_LoadIC_Miss / LoadNoFeedbackIC_Miss.</summary>
    public static JSValue Miss(Isolate isolate, FeedbackVector? vector, int slot, JSValue receiver, Name name)
    {
        ICIsolateState.Get(isolate).LoadMisses++;
        var ic = new LoadIC(isolate, vector, slot, FeedbackSlotKind.kLoadProperty);
        ic.UpdateState(receiver, name);
        return ic.Load(receiver, name);
    }

    /// <summary>
    /// GetNamedPropertyFromSuper: LoadSuperIC with the home object's prototype
    /// as the lookup start object.
    /// </summary>
    public static JSValue LoadSuper(Isolate isolate, FeedbackVector? vector, int slot, JSValue receiver, JSValue homeObject, Name name)
    {
        JSReceiver? prototype = homeObject.As<JSReceiver>().Map.Prototype;
        JSValue lookupStart = prototype is null ? JSValue.Null : prototype;
        if (lookupStart.IsNullOrUndefined)
        {
            // In V8 the LoadSuperIC throws the "load from null" error on the lookup start object.
            return ErrorUtils.ThrowLoadFromNullOrUndefined(isolate, lookupStart, name);
        }
        var ic = new LoadIC(isolate, vector, slot, FeedbackSlotKind.kLoadProperty);
        // Deviation: the super load does not update feedback (V8's LoadSuperIC
        // caches handlers for the lookup start object map, with the receiver
        // passed to getters); V8Sharp performs the generic lookup.
        return RuntimeObject.GetObjectProperty(isolate, lookupStart, name, receiver, out _);
    }

    /// <summary>
    /// Executes a load handler (AccessorAssembler::HandleLoadICHandlerCase).
    /// Returns false when the handler does not apply (the caller misses).
    /// </summary>
    public static bool TryHandleLoad(Isolate isolate, LoadHandler handler, JSValue receiver, Name name, out JSValue result)
    {
        result = default;
        if (!handler.IsValid) return false;
        JSReceiver? holder = handler.Holder;
        if (handler.LookupOnLookupStartObject && receiver.HeapObjectOrNull.AsJSObject() is { } startObject &&
            !startObject.HasFastProperties)
        {
            // A dictionary-mode lookup start object may have the property itself.
            if (startObject.AsJSGlobalObject() is { } global)
            {
                if (global.GlobalDictionary.FindEntry(name).IsFound) return false;
            }
            else if (startObject.PropertyDictionary.FindEntry(name).IsFound)
            {
                return false;
            }
        }
        switch (handler.HandlerKind)
        {
            case LoadHandler.Kind.kField:
            {
                JSObject target = (JSObject)(holder ?? receiver.As<JSReceiver>());
                result = target.FieldAt(handler.FieldIndex);
                if (ReferenceEquals(result.HeapObjectOrNull, Oddball.Uninitialized)) return false;
                return true;
            }
            case LoadHandler.Kind.kConstantFromPrototype:
                result = handler.Data;
                return true;
            case LoadHandler.Kind.kNonExistent:
                result = JSValue.Undefined;
                return true;
            case LoadHandler.Kind.kAccessorFromPrototype:
                // A builtin getter's fast case first (typed array length), as
                // the getter builtin takes it on entry.
                if (!BuiltinFastPaths.TryCall0(isolate, handler.Data, receiver, out result))
                {
                    result = ObjectOps.GetPropertyWithDefinedGetter(isolate, receiver, handler.Data.As<JSReceiver>());
                }
                return true;
            case LoadHandler.Kind.kAccessorPair:
            {
                JSValue getter = handler.Data.As<AccessorPair>().Getter;
                if (!getter.IsJSReceiver)
                {
                    result = JSValue.Undefined;
                    return true;
                }
                result = ObjectOps.GetPropertyWithDefinedGetter(isolate, receiver, getter.As<JSReceiver>());
                return true;
            }
            case LoadHandler.Kind.kNormal:
            {
                JSReceiver target = holder ?? receiver.As<JSReceiver>();
                if (target.HasFastProperties || target.AsJSGlobalObject() is not null) return false;
                NameDictionary dictionary = target.PropertyDictionary;
                InternalIndex entry = dictionary.FindEntry(name);
                if (!entry.IsFound) return false;
                PropertyDetails details = dictionary.DetailsAt(entry);
                result = dictionary.ValueAt(entry);
                if (details.Kind != PropertyKind.Data)
                {
                    // CallGetterIfAccessor: a JavaScript getter is called with the
                    // receiver; anything else (AccessorInfo) takes the miss.
                    if (result._obj.AsAccessorPair() is not { } pair) return false;
                    JSValue pairGetter = pair.Getter;
                    if (!pairGetter.IsJSReceiver)
                    {
                        result = JSValue.Undefined;
                        return true;
                    }
                    result = ObjectOps.GetPropertyWithDefinedGetter(isolate, receiver, pairGetter.As<JSReceiver>());
                }
                return true;
            }
            case LoadHandler.Kind.kGlobal:
            {
                var cell = handler.Data.As<PropertyCell>();
                result = cell.Value;
                if (result.IsTheHole || ReferenceEquals(result.HeapObjectOrNull, Oddball.PropertyCellHole)) return false;
                if (cell.PropertyDetails.Kind != PropertyKind.Data) return false;
                return true;
            }
            case LoadHandler.Kind.kStringLength:
                if (receiver.HeapObjectOrNull.AsJSString() is not { } s) return false;
                result = JSValue.FromInt(s.Length);
                return true;
            case LoadHandler.Kind.kStringWrapperLength:
                if (receiver.HeapObjectOrNull.AsJSPrimitiveWrapper() is not { Value.IsString: true } wrapper) return false;
                result = JSValue.FromInt(wrapper.Value.As<JSString>().Length);
                return true;
            case LoadHandler.Kind.kArrayLength:
                if (receiver.HeapObjectOrNull.AsJSArray() is not { } array) return false;
                result = array.Length;
                return true;
            case LoadHandler.Kind.kFunctionPrototype:
            {
                if (receiver.HeapObjectOrNull.AsJSFunction() is not { } function || function.PrototypeRequiresRuntimeLookup()) return false;
                // LoadJSFunctionPrototype: a prototype that is not allocated yet
                // (V8's hole in prototype_or_initial_map) takes the runtime path,
                // which allocates it.
                if (!function.HasPrototype) return false;
                result = function.Prototype;
                return true;
            }
            case LoadHandler.Kind.kNativeDataProperty:
            {
                // Call the AccessorInfo getter with the holder.
                var info = handler.Data.As<AccessorInfo>();
                JSReceiver target = holder ?? receiver.As<JSReceiver>();
                if (!info.HasGetter || target.AsJSObject() is not { } targetObject) return false;
                result = info.Getter!(isolate, receiver, targetObject, name);
                return true;
            }
            case LoadHandler.Kind.kModuleExport:
            {
                result = handler.Data.As<Cell>().Value;
                if (result.IsTheHole) return false;
                return true;
            }
            case LoadHandler.Kind.kProxy:
            {
                JSReceiver target = holder ?? receiver.As<JSReceiver>();
                if (target.AsJSProxy() is not { } proxy) return false;
                result = JSProxy.GetProperty(isolate, proxy, name, receiver, out _);
                return true;
            }
            case LoadHandler.Kind.kSlow:
                result = RuntimeObject.GetObjectProperty(isolate, receiver, name, receiver, out _);
                return true;
            default:
                return false;
        }
    }

    // ---- IC proper ------------------------------------------------------------------------

    /// <summary>LookupForRead (ic.cc).</summary>
    static void LookupForRead(ref LookupIterator it, bool isHasProperty)
    {
        for (;; it.Next())
        {
            switch (it.State)
            {
                case LookupIterator.StateKind.TRANSITION:
                    throw new UnreachableException();
                case LookupIterator.StateKind.JSPROXY:
                    return;
                case LookupIterator.StateKind.WASM_OBJECT:
                    continue;
                case LookupIterator.StateKind.INTERCEPTOR:
                    // Interceptors are not ported (no embedder API).
                    continue;
                case LookupIterator.StateKind.ACCESS_CHECK:
                    // ICs know how to perform access checks on global proxies.
                    if (!it.Isolate.IsAccessCheckNeeded(it.GetHolder<JSObject>())) continue;
                    return;
                case LookupIterator.StateKind.MODULE_NAMESPACE:
                    if (JSDeferredModuleNamespace.TriggersEvaluation(ref it)) return;
                    // Once a deferred module is evaluated, we will fallback to perform IC
                    // as an ordinary module namespace. This way it can be either ACCESSOR
                    // or NOT_FOUND state.
                    continue;
                case LookupIterator.StateKind.ACCESSOR:
                case LookupIterator.StateKind.TYPED_ARRAY_INDEX_NOT_FOUND:
                case LookupIterator.StateKind.DATA:
                case LookupIterator.StateKind.STRING_LOOKUP_START_OBJECT:
                case LookupIterator.StateKind.NOT_FOUND:
                    return;
            }
        }
    }

    /// <summary>LoadIC::Load.</summary>
    public JSValue Load(JSValue obj, Name name, bool updateFeedback = true, JSValue? receiverOrNull = null)
    {
        bool useIc = _state != InlineCacheState.NO_FEEDBACK && _isolate.Flags.use_ic && updateFeedback;
        JSValue receiver = receiverOrNull ?? obj;

        // If the object is undefined or null it's illegal to try to get any
        // of its properties; throw a TypeError in that case.
        if (IsAnyHas ? !obj.IsJSReceiver : obj.IsNullOrUndefined)
        {
            if (useIc)
            {
                // Ensure the IC state progresses.
                UpdateLookupStartObjectMap(obj);
                if (_lookupStartObjectMap is not null) SetCache(name, LoadHandler.LoadSlow(_isolate));
            }
            if (IsAnyHas)
            {
                return _isolate.ThrowTypeError(MessageTemplate.InvalidInOperatorUse, name, obj);
            }
            return ErrorUtils.ThrowLoadFromNullOrUndefined(_isolate, obj, name);
        }

        // If we encounter an object with a deprecated map, we want to update the
        // feedback vector with the migrated map.
        // Mark ourselves as RECOMPUTE_HANDLER so that we don't turn megamorphic due
        // to seeing the same map and handler.
        if (MigrateDeprecated(_isolate, obj)) UpdateState(obj, name);

        JSObject.MakePrototypesFast(obj, WhereToStart.StartAtReceiver, _isolate);
        UpdateLookupStartObjectMap(obj);

        var key = new PropertyKey(_isolate, name);
        var it = new LookupIterator(_isolate, receiver, key, obj);

        // Named lookup in the object.
        LookupForRead(ref it, IsAnyHas);

        if (it.IsFound || !ShouldThrowReferenceError())
        {
            // Update inline cache and stub cache.
            if (useIc) UpdateCaches(ref it);

            if (IsAnyHas)
            {
                // Named lookup in the object.
                return JSValue.FromBoolean(JSReceiver.HasProperty(ref it));
            }

            // Get the property.
            JSValue result = ObjectOps.GetProperty(ref it, IsLoadGlobalIC);
            if (it.IsFound || !ShouldThrowReferenceError()) return result;
        }
        return _isolate.ThrowReferenceError(MessageTemplate.NotDefined, name);
    }

    /// <summary>LoadIC::UpdateCaches.</summary>
    void UpdateCaches(ref LookupIterator lookup)
    {
        if (_lookupStartObjectMap is null) return;
        HeapObject handler;
        if (lookup.State == LookupIterator.StateKind.ACCESS_CHECK)
        {
            handler = LoadHandler.LoadSlow(_isolate);
        }
        else if (!lookup.IsFound)
        {
            if (lookup.IsAnyPrivateName())
            {
                handler = LoadHandler.LoadSlow(_isolate);
            }
            else
            {
                handler = LoadHandler.LoadNonExistent(_isolate, LookupStartObjectMap);
            }
        }
        else if (IsLoadGlobalIC && lookup.State == LookupIterator.StateKind.JSPROXY)
        {
            // If there is proxy just install the slow stub since we need to call the
            // HasProperty trap for global loads.
            handler = LoadHandler.LoadSlow(_isolate);
        }
        else if (lookup.State == LookupIterator.StateKind.MODULE_NAMESPACE)
        {
            return;
        }
        else
        {
            if (IsLoadGlobalIC)
            {
                if (lookup.State == LookupIterator.StateKind.DATA &&
                    ReferenceEquals(lookup.GetReceiver().HeapObjectOrNull, lookup.Holder) &&
                    lookup.Holder.AsJSGlobalObject() is not null)
                {
                    // Now update the cell in the feedback vector.
                    _nexus.ConfigurePropertyCellMode(lookup.GetPropertyCell());
                    return;
                }
            }
            handler = ComputeHandler(ref lookup);
        }
        // Can't use {lookup->name()} because the LookupIterator might be in
        // "elements" mode for keys that are strings representing integers above
        // JSArray::kMaxIndex.
        SetCache(lookup.GetName(), handler);
    }

    /// <summary>LoadIC::ComputeHandler.</summary>
    HeapObject ComputeHandler(ref LookupIterator lookup)
    {
        JSValue receiver = lookup.GetReceiver();
        JSValue lookupStartObject = lookup.LookupStartObject;
        // `in` cannot be called on strings, and will always return true for string
        // wrapper length and function prototypes.
        if (!IsAnyHas && !lookup.IsElement())
        {
            Name lookupName = lookup.Name;
            if (lookupStartObject.IsString && ReferenceEquals(lookupName, ReadOnlyRoots.length_string))
            {
                return LoadHandler.LoadStringLength;
            }
            if (ObjectOps.IsStringWrapper(lookupStartObject) && ReferenceEquals(lookupName, ReadOnlyRoots.length_string))
            {
                return LoadHandler.LoadStringWrapperLength;
            }
            // Use specialized code for getting prototype of functions.
            if (lookupStartObject.HeapObjectOrNull.AsJSFunction() is { } function &&
                ReferenceEquals(lookupName, ReadOnlyRoots.prototype_string) && !function.PrototypeRequiresRuntimeLookup())
            {
                return LoadHandler.LoadFunctionPrototype;
            }
        }

        Map map = LookupStartObjectMap;
        bool holderIsLookupStartObject = ReferenceEquals(lookupStartObject.HeapObjectOrNull, lookup.Holder);

        switch (lookup.State)
        {
            case LookupIterator.StateKind.INTERCEPTOR:
                return LoadHandler.LoadSlow(_isolate);

            case LookupIterator.StateKind.ACCESSOR:
            {
                if (lookup.Holder.AsJSObject() is not { } holder) return LoadHandler.LoadSlow(_isolate);
                // Use simple field loads for some well-known callback properties.
                // The method will only return true for absolute truths based on the
                // lookup start object maps.
                if (Accessors.IsJSObjectFieldAccessor(_isolate, map, lookup.Name, out _))
                {
                    return LoadHandler.LoadArrayLength;
                }
                if (holder is JSModuleNamespace ns)
                {
                    JSValue cell = ns.Exports.Lookup(_isolate, lookup.Name);
                    if (cell.HeapObjectOrNull is not Cell exportCell) return LoadHandler.LoadSlow(_isolate);
                    LoadHandler exportHandler = LoadHandler.LoadModuleExport(_isolate, exportCell);
                    if (holderIsLookupStartObject) return exportHandler;
                    return LoadHandler.LoadFromPrototype(_isolate, map, holder, LoadHandler.Kind.kModuleExport,
                        data: exportCell);
                }

                HeapObject accessors = lookup.GetAccessors();
                if (accessors.AsAccessorPair() is { } accessorPair)
                {
                    JSValue getter = accessorPair.Getter;
                    if (!(getter.HeapObjectOrNull.AsJSFunction() is { } getterFunction && getterFunction.Map.IsCallable))
                    {
                        return LoadHandler.LoadSlow(_isolate);
                    }
                    if (holder.HasFastProperties)
                    {
                        if (holderIsLookupStartObject) return LoadHandler.LoadAccessorPair(_isolate, accessorPair);
                        return LoadHandler.LoadFromPrototype(_isolate, map, holder, LoadHandler.Kind.kAccessorFromPrototype,
                            data: getter);
                    }
                    // A dictionary-mode holder (object literals with accessors are
                    // dictionaries): LoadHandler::LoadNormal, whose dictionary load
                    // calls the getter (CallGetterIfAccessor). Global objects keep
                    // the slow path (V8 uses LoadGlobal there).
                    if (holder.AsJSGlobalObject() is not null) return LoadHandler.LoadSlow(_isolate);
                    if (holderIsLookupStartObject) return LoadHandler.LoadNormal(_isolate);
                    return LoadHandler.LoadFromPrototype(_isolate, map, holder, LoadHandler.Kind.kNormal);
                }

                if (accessors.AsAccessorInfo() is { } info)
                {
                    if (info.ReplaceOnAccess || !info.HasGetter || !holder.HasFastProperties ||
                        !receiver.IsJSReceiver)
                    {
                        return LoadHandler.LoadSlow(_isolate);
                    }
                    LoadHandler nativeHandler = LoadHandler.LoadNativeDataProperty(_isolate, info);
                    if (holderIsLookupStartObject) return nativeHandler;
                    return LoadHandler.LoadFromPrototype(_isolate, map, holder, LoadHandler.Kind.kNativeDataProperty, data: info);
                }
                return LoadHandler.LoadSlow(_isolate);
            }

            case LookupIterator.StateKind.DATA:
            {
                JSReceiver holder = lookup.Holder!;
                if (lookup.IsElement(holder)) return LoadHandler.LoadSlow(_isolate);
                if (lookup.IsDictionaryHolder)
                {
                    if (holder.AsJSGlobalObject() is not null)
                    {
                        return LoadHandler.LoadFromPrototype(_isolate, map, holder, LoadHandler.Kind.kGlobal,
                            data: lookup.GetPropertyCell());
                    }
                    if (holderIsLookupStartObject) return LoadHandler.LoadNormal(_isolate);
                    if (lookup.Constness == PropertyConstness.Const)
                    {
                        // Deviation: V8 --dict-property-const-tracking is off, so this
                        // is not reached for dictionary holders in V8 either.
                    }
                    return LoadHandler.LoadFromPrototype(_isolate, map, holder, LoadHandler.Kind.kNormal);
                }

                FieldIndex field = lookup.GetFieldIndex();
                if (holderIsLookupStartObject) return LoadHandler.LoadField(_isolate, field);
                if (lookup.Constness == PropertyConstness.Const)
                {
                    JSValue value = lookup.GetDataValue();
                    // Non internalized strings could turn into thin/cons strings
                    // when internalized.
                    if (!(value.HeapObjectOrNull.AsJSString() is { } vs && !vs.IsInternalized) &&
                        !ReferenceEquals(value.HeapObjectOrNull, Oddball.Uninitialized))
                    {
                        return LoadHandler.LoadFromPrototype(_isolate, map, holder, LoadHandler.Kind.kConstantFromPrototype,
                            data: value);
                    }
                }
                return LoadHandler.LoadFromPrototype(_isolate, map, holder, LoadHandler.Kind.kField, field.StorageIndex);
            }

            case LookupIterator.StateKind.TYPED_ARRAY_INDEX_NOT_FOUND:
                return LoadHandler.LoadNonExistent(_isolate);

            case LookupIterator.StateKind.JSPROXY:
            {
                // Private names on JSProxy is currently not supported.
                if (lookup.Name is { IsAnyPrivate: true }) return LoadHandler.LoadSlow(_isolate);
                if (holderIsLookupStartObject) return LoadHandler.LoadProxy(_isolate);
                return LoadHandler.LoadFromPrototype(_isolate, map, lookup.Holder!, LoadHandler.Kind.kProxy);
            }

            default:
                return LoadHandler.LoadSlow(_isolate);
        }
    }
}

/// <summary>V8's LoadGlobalIC: loads of global variables (script context lexicals, then the global object).</summary>
public static class LoadGlobalIC
{
    /// <summary>
    /// LdaGlobal: the LoadGlobalIC feedback is a script-context slot (lexical
    /// variable), a PropertyCell of the global object, or a handler.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue Load(Isolate isolate, FeedbackVector? vector, int slot, Context context, Name name, TypeofMode typeofMode)
    {
        if (vector is not null)
        {
            JSValue feedback = vector.Slots[slot];
            if (feedback._obj.AsPropertyCell() is { } cell)
            {
                JSValue value = cell.Value;
                if (!value.IsTheHole && !ReferenceEquals(value.HeapObjectOrNull, Oddball.PropertyCellHole) &&
                    cell.PropertyDetails.Kind == PropertyKind.Data)
                {
                    return value;
                }
            }
            else if (feedback.IsNumber)
            {
                // Lexical variable in a script context.
                int config = (int)feedback._num;
                int contextIndex = config & FeedbackNexus.kContextIndexMask;
                int slotIndex = (config >> FeedbackNexus.kSlotIndexShift) & FeedbackNexus.kSlotIndexMask;
                ScriptContextTable table = context.NativeContext.ScriptContextTable;
                JSValue value = table.Get(contextIndex).Slots[slotIndex];
                if (!value.IsTheHole) return value;
            }
        }
        return Miss(isolate, vector, slot, context, name, typeofMode);
    }

    /// <summary>Runtime_LoadGlobalIC_Miss.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static JSValue Miss(Isolate isolate, FeedbackVector? vector, int slot, Context context, Name name, TypeofMode typeofMode)
    {
        FeedbackSlotKind kind = typeofMode == TypeofMode.Inside
            ? FeedbackSlotKind.kLoadGlobalInsideTypeof
            : FeedbackSlotKind.kLoadGlobalNotInsideTypeof;
        var ic = new LoadGlobalICImpl(isolate, vector, slot, kind);
        ic.UpdateState(context.GlobalObject, name);
        return ic.Load(context, name);
    }

    sealed class LoadGlobalICImpl(Isolate isolate, FeedbackVector? vector, int slot, FeedbackSlotKind kind)
        : IC(isolate, vector, slot, kind)
    {
        public new void UpdateState(JSValue lookupStartObject, JSValue name) => base.UpdateState(lookupStartObject, name);

        /// <summary>LoadGlobalIC::Load.</summary>
        public JSValue Load(Context context, Name name)
        {
            NativeContext nativeContext = context.NativeContext;
            JSGlobalObject global = nativeContext.GlobalObject;
            if (name.AsJSString() is { } strName)
            {
                // Look up in script context table.
                ScriptContextTable scriptContexts = nativeContext.ScriptContextTable;
                if (scriptContexts.Lookup(strName, out ScopeInfo.VariableLookupResult lookupResult))
                {
                    Context scriptContext = scriptContexts.Get(lookupResult.ContextIndex);
                    if (scriptContext.IsElementTdzHole(lookupResult.SlotIndex))
                    {
                        // Do not install stubs and stay pre-monomorphic for
                        // uninitialized accesses.
                        return _isolate.ThrowReferenceError(MessageTemplate.AccessedUninitializedVariable, name);
                    }
                    bool useIc = _state != InlineCacheState.NO_FEEDBACK && _isolate.Flags.use_ic;
                    if (useIc)
                    {
                        // 'const' Variables are mutable if REPL mode is enabled.
                        if (!_nexus.ConfigureLexicalVarMode(lookupResult.ContextIndex, lookupResult.SlotIndex,
                                Globals.IsImmutableLexicalVariableMode(lookupResult.Mode) && !lookupResult.IsReplMode))
                        {
                            // Given combination of indices can't be encoded, so use slow stub.
                            UpdateLookupStartObjectMap(global);
                            SetCache(name, LoadHandler.LoadSlow(_isolate));
                        }
                    }
                    return scriptContext.Slots[lookupResult.SlotIndex];
                }
            }
            var ic = new LoadIC(_isolate, _vector, _slot, _kind);
            return ic.Load(global, name);
        }
    }
}

/// <summary>V8's KeyedLoadIC (and KeyedHasIC).</summary>
public sealed class KeyedLoadIC : IC
{
    public KeyedLoadIC(Isolate isolate, FeedbackVector? vector, int slot, FeedbackSlotKind kind)
        : base(isolate, vector, slot, kind) { }

    // ---- Interpreter entry points ---------------------------------------------------------

    /// <summary>GetKeyedProperty: KeyedLoadIC with element fast paths.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JSValue Load(Isolate isolate, FeedbackVector? vector, int slot, JSValue obj, JSValue key)
    {
        // A monomorphic typed array element load (Emscripten's HEAP8/HEAP32 ...):
        // the element handler's map check, then the cached data. (The
        // polymorphic and String cases are LoadSlow's: more code here keeps
        // RyuJIT from inlining this path into the interpreter's handler.)
        if (vector is not null && key.IsNumber && obj._obj.AsJSTypedArray() is { } typedArray)
        {
            JSValue[] slots = vector.Slots;
            if (ReferenceEquals(slots[slot]._obj, typedArray.Map) && slots[slot + 1]._obj.AsLoadHandler() is { HandlerKind: LoadHandler.Kind.kElement } typedHandler &&
                (ElementAccess.TryLoadTypedElementFast(isolate, typedArray, key._num, out JSValue typedResult) ||
                 ElementAccess.TryLoadFastElement(isolate, typedArray, key._num, typedHandler, out typedResult)))
            {
                return typedResult;
            }
        }
        else if (vector is not null && key.IsNumber && ICMaps.AsJSObject(obj._obj) is { } jsObject)
        {
            JSValue[] slots = vector.Slots;
            if (ReferenceEquals(slots[slot]._obj, jsObject.Map) && slots[slot + 1]._obj.AsLoadHandler() is { } handler &&
                handler.HandlerKind == LoadHandler.Kind.kElement &&
                ElementAccess.TryLoadFastElement(isolate, jsObject, key._num, handler, out JSValue result))
            {
                return result;
            }
        }
        return LoadSlow(isolate, vector, slot, obj, key);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static JSValue LoadSlow(Isolate isolate, FeedbackVector? vector, int slot, JSValue obj, JSValue key)
    {
        if (vector is not null && isolate.Flags.use_ic)
        {
            JSValue feedback = vector.Slots[slot];
            // KeyedLoadIC_Megamorphic.
            if (ReferenceEquals(feedback._obj, ReadOnlyRoots.megamorphic_symbol)) return LoadGeneric(isolate, vector, slot, obj, key);
            // A named key that matches the keyed IC's name: the handlers are named-load handlers.
            Name? name = key.HeapObjectOrNull.AsName();
            if (name.AsJSString() is { IsInternalized: false } keyString)
            {
                // KeyedLoadIC_Megamorphic's TryInternalizeString: a key built at
                // run time (a substring, a concatenation) probes with its
                // internalized copy if there is one; with none, no object has
                // a property of that name and the miss handles it.
                name = isolate.StringTable.TryLookupExisting(keyString);
            }
            if (name is not null)
            {
                if (ReferenceEquals(feedback._obj, name) && ICMaps.MapOf(isolate, obj).AsMap() is { } map &&
                    vector.Slots[slot + 1]._obj.AsFixedArray() is { } namedFeedback &&
                    LoadIC.FindPolymorphicHandler(namedFeedback, map).AsLoadHandler() is { } namedHandler &&
                    LoadIC.TryHandleLoad(isolate, namedHandler, obj, name, out JSValue namedResult))
                {
                    return namedResult;
                }
                if (ReferenceEquals(feedback._obj, ReadOnlyRoots.megamorphic_symbol) && name.IsUniqueName &&
                    ICMaps.MapOf(isolate, obj).AsMap() is { } megaMap &&
                    ICIsolateState.Get(isolate).LoadStubCache.Get(name, megaMap).AsLoadHandler() is { } cached &&
                    LoadIC.TryHandleLoad(isolate, cached, obj, name, out JSValue cachedResult))
                {
                    return cachedResult;
                }
            }
            else if (ICMaps.AsJSObject(obj._obj) is { } jsObject && key.IsNumber && feedback._obj.AsFixedArray() is { } polymorphic &&
                     LoadIC.FindPolymorphicHandler(polymorphic, jsObject.Map).AsLoadHandler() is { HandlerKind: LoadHandler.Kind.kElement or LoadHandler.Kind.kElementWithTransition } elementHandler)
            {
                // HandlePolymorphicCase: a typed array of one of several kinds
                // (pdf.js's byte streams) reads its cached data first.
                if (jsObject.AsJSTypedArray() is { } typedArray && elementHandler.HandlerKind == LoadHandler.Kind.kElement &&
                    ElementAccess.TryLoadTypedElementFast(isolate, typedArray, key._num, out JSValue typedResult))
                {
                    return typedResult;
                }
                if (ElementAccess.TryLoadFastElement(isolate, jsObject, key._num, elementHandler, out JSValue elementResult)) return elementResult;
            }
            else if (obj._obj is { IsString: true } stringObject && key.IsNumber &&
                     ReferenceEquals(feedback._obj, isolate.Context?.NativeContext.ICPrimitiveMaps?.StringMap))
            {
                // LoadIndexedString (a ConsString is flattened once, then
                // indexed in its flat copy).
                JSString str = Unsafe.As<JSString>(stringObject);
                double index = key._num;
                if (index >= 0 && index < str.Length && (int)index == index)
                {
                    return isolate.Factory.LookupSingleCharacterStringFromCode(str.Get((int)index));
                }
            }
        }
        return Miss(isolate, vector, slot, obj, key, FeedbackSlotKind.kLoadKeyed);
    }

    /// <summary>
    /// AccessorAssembler::KeyedLoadICGeneric (KeyedLoadIC_Megamorphic): a
    /// megamorphic keyed load looks the key up itself and goes to the runtime's
    /// GetProperty, not the IC miss, for what it does not handle; only a unique
    /// name absent from a fast-mode receiver and from the stub cache misses
    /// (GenericPropertyLoad's stub cache miss). Element keys load fast
    /// elements in bounds; V8 also loads dictionary elements, holes and
    /// out-of-bounds keys inline (GenericElementLoad), here the runtime does.
    /// </summary>
    internal static JSValue LoadGeneric(Isolate isolate, FeedbackVector vector, int slot, JSValue obj, JSValue key)
    {
        if (key._obj.AsJSString() is { } keyText && obj._obj.AsJSObject() is { } ordinary)
        {
            // TryInternalizeString: a key built at run time does not use the stub cache.
            JSString? uniqueKey = keyText.IsInternalized ? keyText : isolate.StringTable.TryLookupExisting(keyText);
            if (uniqueKey is not null && TryLoadGenericFast(ordinary, uniqueKey, useStubCache: ReferenceEquals(uniqueKey, keyText), out JSValue fastResult))
            {
                return fastResult;
            }
        }
        // Smis, null and undefined, and receivers requiring non-standard element
        // accesses (strings and string wrappers, proxies, interceptors, access
        // checks) are the runtime's.
        if (obj._obj.AsJSObject() is not { } receiver || Map.IsCustomElementsReceiverMap(receiver.Map))
        {
            return RuntimeLoad(isolate, obj, key);
        }
        if (key.IsNumber)
        {
            // GenericElementLoad: fast elements in bounds here; holes, typed
            // arrays and other kinds in the runtime.
            if (receiver.AsJSTypedArray() is null && ElementAccess.TryLoadInBounds(receiver, key._num, out JSValue element)) return element;
            return RuntimeLoad(isolate, obj, key);
        }
        if (key.HeapObjectOrNull.AsName() is not { } name) return RuntimeLoad(isolate, obj, key);
        bool useStubCache = true;
        if (name.AsJSString() is { IsInternalized: false } keyString)
        {
            // TryInternalizeString: no internalized copy means the runtime (V8
            // returns through it, as named interceptors may still match); with
            // one, GenericPropertyLoad without the stub cache (too much traffic
            // on it, as V8 measured).
            if (isolate.StringTable.TryLookupExisting(keyString) is not { } internalized) return RuntimeLoad(isolate, obj, key);
            name = internalized;
            useStubCache = false;
        }
        // TryToName: an array index string is an element key.
        if (name.AsJSString() is { } nameString && nameString.AsArrayIndex(out _)) return RuntimeLoad(isolate, obj, key);
        return GenericPropertyLoad(isolate, vector, slot, receiver, name, key, useStubCache);
    }

    /// <summary><see cref="LoadGeneric"/>'s case of an internalized name on an ordinary object, for Reflect.get.</summary>
    internal static bool TryLoadGenericFast(Isolate isolate, JSValue obj, JSValue key, out JSValue result)
    {
        if (key._obj.AsJSString() is { IsInternalized: true } name && obj._obj.AsJSObject() is { } receiver)
        {
            return TryLoadGenericFast(receiver, name, useStubCache: false, out result);
        }
        result = default;
        return false;
    }

    /// <summary>
    /// KeyedLoadICGeneric's common case in one method (V8's is one stub): an
    /// internalized string that is no array index, read from an ordinary
    /// object or its prototype chain. False for everything GenericPropertyLoad
    /// treats specially: accessors, the stub cache (a name that is not an own
    /// property of a fast receiver), typed arrays and special receivers.
    /// </summary>
    static bool TryLoadGenericFast(JSObject receiver, JSString name, bool useStubCache, out JSValue result)
    {
        uint field = name.RawHashField;
        // TryToName: an array index string is an element key.
        if (!Name.IsHashFieldComputed(field) || Name.IsIntegerIndex(field)) goto Slow;
        uint hash = field >> Name.HashShift;
        JSObject holder = receiver;
        while (true)
        {
            Map map = holder.Map;
            if (!Map.HasOrdinaryNamedLookup(map)) goto Slow;
            if (map.IsDictionaryMap)
            {
                switch (holder.PropertyDictionary.TryGetData(name, hash, out result))
                {
                    case NameDictionary.LookupState.kData: return true;
                    case NameDictionary.LookupState.kAccessor: goto Slow;
                }
            }
            else
            {
                DescriptorArray descriptors = map.InstanceDescriptors;
                InternalIndex descriptor = descriptors.Search(name, map.NumberOfOwnDescriptors);
                if (descriptor.IsFound) return TryLoadFastOwnProperty(map, descriptors, descriptor, holder, out result);
                if (useStubCache && ReferenceEquals(holder, receiver)) goto Slow;
            }
            JSReceiver? proto = map.Prototype;
            if (proto is null)
            {
                result = JSValue.Undefined;
                return true;
            }
            if (proto.AsJSObject() is not { } next) goto Slow;
            holder = next;
        }
    Slow:
        result = default;
        return false;
    }

    /// <summary>AccessorAssembler::GenericPropertyLoad for a lookup start object that is not special.</summary>
    static JSValue GenericPropertyLoad(Isolate isolate, FeedbackVector vector, int slot, JSObject receiver, Name name, JSValue key,
        bool useStubCache)
    {
        Map map = receiver.Map;
        if (!map.IsDictionaryMap)
        {
            // Try looking up the property on the receiver; if unsuccessful, look
            // for a handler in the stub cache.
            DescriptorArray descriptors = map.InstanceDescriptors;
            InternalIndex descriptor = descriptors.Search(name, map);
            if (descriptor.IsFound)
            {
                return TryLoadFastOwnProperty(map, descriptors, descriptor, receiver, out JSValue value)
                    ? value
                    : RuntimeLoad(isolate, receiver, key);
            }
            if (useStubCache)
            {
                if (name.AsSymbol() is { IsPrivate: true }) return RuntimeLoad(isolate, receiver, key);
                if (ICIsolateState.Get(isolate).LoadStubCache.Get(name, map).AsLoadHandler() is { } cached &&
                    LoadIC.TryHandleLoad(isolate, cached, receiver, name, out JSValue cachedResult))
                {
                    return cachedResult;
                }
                // KeyedLoadGeneric_miss.
                return Miss(isolate, vector, slot, receiver, name, FeedbackSlotKind.kLoadKeyed);
            }
        }
        else
        {
            NameDictionary properties = receiver.PropertyDictionary;
            InternalIndex entry = properties.FindEntry(name);
            if (entry.IsFound)
            {
                PropertyDetails details = properties.DetailsAt(entry);
                // CallGetterIfAccessor: accessors are the runtime's here.
                if (details.Kind != PropertyKind.Data) return RuntimeLoad(isolate, receiver, key);
                return properties.ValueAt(entry);
            }
        }

        // lookup_prototype_chain.
        if (name.AsSymbol() is { IsPrivate: true }) return name.IsAnyPrivateName ? RuntimeLoad(isolate, receiver, key) : JSValue.Undefined;
        Map holderMap = map;
        while (true)
        {
            // Bailout if it can be an integer indexed exotic case.
            if (holderMap.InstanceType == InstanceType.JSTypedArrayType) return RuntimeLoad(isolate, receiver, key);
            JSReceiver? proto = holderMap.Prototype;
            if (proto is null) return JSValue.Undefined;
            holderMap = proto.Map;
            // TryGetOwnProperty: special receivers and accessors are the runtime's.
            if (proto.AsJSObject() is not { } holder || Map.IsSpecialReceiverMap(holderMap)) return RuntimeLoad(isolate, receiver, key);
            if (!holderMap.IsDictionaryMap)
            {
                DescriptorArray descriptors = holderMap.InstanceDescriptors;
                InternalIndex descriptor = descriptors.Search(name, holderMap);
                if (descriptor.IsFound)
                {
                    return TryLoadFastOwnProperty(holderMap, descriptors, descriptor, holder, out JSValue value)
                        ? value
                        : RuntimeLoad(isolate, receiver, key);
                }
            }
            else
            {
                NameDictionary properties = holder.PropertyDictionary;
                InternalIndex entry = properties.FindEntry(name);
                if (entry.IsFound)
                {
                    PropertyDetails details = properties.DetailsAt(entry);
                    if (details.Kind != PropertyKind.Data) return RuntimeLoad(isolate, receiver, key);
                    return properties.ValueAt(entry);
                }
            }
        }
    }

    /// <summary>
    /// LoadPropertyFromFastObject for a data property (a field or a constant);
    /// false for accessors and fields not yet initialized, which take the
    /// runtime path (CallGetterIfAccessor's slow cases).
    /// </summary>
    static bool TryLoadFastOwnProperty(Map map, DescriptorArray descriptors, InternalIndex descriptor, JSObject holder, out JSValue value)
    {
        PropertyDetails details = descriptors.GetDetails(descriptor);
        value = default;
        if (details.Kind != PropertyKind.Data) return false;
        if (details.Location == PropertyLocation.Field)
        {
            value = holder.RawFastPropertyAt(FieldIndex.ForDetails(map, details));
            return !ReferenceEquals(value.HeapObjectOrNull, Oddball.Uninitialized);
        }
        value = descriptors.GetStrongValue(descriptor);
        return true;
    }

    /// <summary>KeyedLoadGeneric_slow: Runtime::kGetProperty.</summary>
    static JSValue RuntimeLoad(Isolate isolate, JSValue obj, JSValue key) => RuntimeObject.GetObjectProperty(isolate, obj, key, obj, out _);

    /// <summary>
    /// GetEnumeratedKeyedProperty: a keyed load whose key comes from for-in
    /// (EnumeratedKeyedLoadIC); with the receiver's map still the enum cache
    /// type, the key is an own fast property.
    /// </summary>
    public static JSValue LoadEnumerated(Isolate isolate, FeedbackVector? vector, int slot, JSValue obj, JSValue key,
        JSValue enumIndex, JSValue cacheType)
    {
        if (obj.HeapObjectOrNull.AsJSObject() is { } jsObject && ReferenceEquals(jsObject.Map, cacheType.HeapObjectOrNull) &&
            jsObject.HasFastProperties)
        {
            // The enum cache of the map lists the keys in descriptor order; the
            // enum index is the descriptor index of the key.
            Map map = jsObject.Map;
            var descriptor = new InternalIndex((int)enumIndex.Number);
            DescriptorArray descriptors = map.InstanceDescriptors;
            if (descriptor.AsInt < map.NumberOfOwnDescriptors &&
                ReferenceEquals(descriptors.GetKey(descriptor), key.HeapObjectOrNull))
            {
                PropertyDetails details = descriptors.GetDetails(descriptor);
                if (details.Kind == PropertyKind.Data && details.Location == PropertyLocation.Field)
                {
                    FieldIndex index = FieldIndex.ForDetails(map, details);
                    JSValue value = jsObject.RawFastPropertyAt(index);
                    if (!ReferenceEquals(value.HeapObjectOrNull, Oddball.Uninitialized)) return value;
                }
            }
        }
        return Load(isolate, vector, slot, obj, key);
    }

    /// <summary>Runtime_KeyedLoadIC_Miss / Runtime_KeyedHasIC_Miss.</summary>
    public static JSValue Miss(Isolate isolate, FeedbackVector? vector, int slot, JSValue obj, JSValue key, FeedbackSlotKind kind)
    {
        ICIsolateState.Get(isolate).KeyedLoadMisses++;
        var ic = new KeyedLoadIC(isolate, vector, slot, kind);
        ic.UpdateState(obj, key);
        return ic.Load(obj, key);
    }

    // ---- IC proper ----------------------------------------------------------------------------

    enum KeyType { kIntPtr, kName, kBailout }

    /// <summary>TryConvertKey (ic.cc).</summary>
    static KeyType TryConvertKey(JSValue key, Isolate isolate, out long indexOut, out Name? nameOut)
    {
        indexOut = 0;
        nameOut = null;
        if (key.IsUndefined)
        {
            nameOut = ReadOnlyRoots.undefined_string;
            return KeyType.kName;
        }
        if (key.IsNull)
        {
            nameOut = ReadOnlyRoots.null_string;
            return KeyType.kName;
        }
        if (key.IsTrue)
        {
            nameOut = ReadOnlyRoots.true_string;
            return KeyType.kName;
        }
        if (key.IsFalse)
        {
            nameOut = ReadOnlyRoots.false_string;
            return KeyType.kName;
        }
        if (key.IsNumber)
        {
            double num = key.Number;
            if (!(num >= -EngineGlobals.kMaxSafeInteger)) return KeyType.kBailout;
            if (num > EngineGlobals.kMaxSafeInteger) return KeyType.kBailout;
            indexOut = (long)num;
            if (indexOut != num) return KeyType.kBailout;
            return KeyType.kIntPtr;
        }
        if (key.HeapObjectOrNull.AsJSString() is { } str)
        {
            JSString internalized = isolate.Factory.InternalizeString(str);
            if (internalized.AsArrayIndex(out uint maybeArrayIndex))
            {
                if (maybeArrayIndex <= int.MaxValue)
                {
                    indexOut = maybeArrayIndex;
                    return KeyType.kIntPtr;
                }
                // {key} is a string representation of an array index beyond the range
                // that the IC could handle. Don't try to take the named-property path.
                return KeyType.kBailout;
            }
            nameOut = internalized;
            return KeyType.kName;
        }
        if (key.HeapObjectOrNull.AsSymbol() is { } symbol)
        {
            nameOut = symbol;
            return KeyType.kName;
        }
        return KeyType.kBailout;
    }

    static bool CanCache(JSValue receiver, InlineCacheState state, Isolate isolate)
    {
        if (!isolate.Flags.use_ic || state == InlineCacheState.NO_FEEDBACK) return false;
        if (!receiver.IsJSReceiver && !receiver.IsString) return false;
        return receiver.HeapObjectOrNull.AsJSPrimitiveWrapper() is null;
    }

    JSValue RuntimeLoad(JSValue obj, JSValue key, out bool isFound)
    {
        if (IsKeyedLoadIC) return RuntimeObject.GetObjectProperty(_isolate, obj, key, obj, out isFound);
        isFound = false;
        return RuntimeObject.HasProperty(_isolate, obj, key);
    }

    /// <summary>KeyedLoadIC::Load.</summary>
    public JSValue Load(JSValue obj, JSValue key)
    {
        if (MigrateDeprecated(_isolate, obj)) return RuntimeLoad(obj, key, out _);

        KeyType keyType = TryConvertKey(key, _isolate, out long maybeIndex, out Name? maybeName);

        if (keyType == KeyType.kName) return LoadNamedKey(obj, key, maybeName!);

        JSValue result = RuntimeLoad(obj, key, out bool isFound);

        if (keyType == KeyType.kIntPtr && CanCache(obj, _state, _isolate) && maybeIndex >= 0 &&
            maybeIndex <= JSObject.kMaxElementIndex)
        {
            KeyedAccessLoadMode loadMode = GetNewKeyedLoadMode(obj, (ulong)maybeIndex, isFound);
            UpdateLoadElement(obj, loadMode);
        }

        if (!_vectorSet && _state != InlineCacheState.NO_FEEDBACK && _state != InlineCacheState.MEGAMORPHIC)
        {
            ConfigureVectorStateMegamorphic(key);
        }
        return result;
    }

    /// <summary>
    /// KeyedLoadIC::Load with a name key: LoadIC::Load on the keyed IC's nexus
    /// and state (KeyedLoadIC derives from LoadIC in V8).
    /// </summary>
    JSValue LoadNamedKey(JSValue obj, JSValue key, Name name)
    {
        var loadIc = new LoadIC(_isolate, _vector, _slot, _kind);
        loadIc.ShareState(this);
        JSValue result = loadIc.Load(obj, name);
        if (!loadIc._vectorSet && _state != InlineCacheState.NO_FEEDBACK)
        {
            ConfigureVectorStateMegamorphic(key);
        }
        return result;
    }

    // ---- Element handlers -----------------------------------------------------------------------

    static bool AllowConvertHoleElementToUndefined(Isolate isolate, Map receiverMap)
    {
        if (receiverMap.InstanceType == InstanceType.JSTypedArrayType) return true;
        // For other {receiver}s we need to check the "no elements" protector.
        if (Protectors.IsNoElementsIntact(isolate))
        {
            if (InstanceTypeChecks.IsString(receiverMap.InstanceType)) return true;
            if (InstanceTypeChecks.IsJSObject(receiverMap.InstanceType))
            {
                // For other JSObjects (including JSArrays) we can only continue if
                // the {receiver}s prototype is either the initial Object.prototype
                // or the initial Array.prototype, which are both guarded by the
                // "no elements" protector checked above.
                JSReceiver? prototype = receiverMap.Prototype;
                if (prototype is null) return false;
                NativeContext nc = isolate.NativeContext;
                if (ReferenceEquals(prototype, nc.InitialObjectPrototype) || ReferenceEquals(prototype, nc.InitialArrayPrototype))
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static bool IsOutOfBoundsAccess(JSValue receiver, ulong index)
    {
        ulong length;
        switch (receiver.HeapObjectOrNull)
        {
            case JSArray array:
                length = (ulong)array.Length.Number;
                break;
            case JSTypedArray typedArray:
                length = typedArray.GetLength();
                break;
            case JSObject obj:
                length = (ulong)obj.Elements.Length;
                break;
            case JSString s:
                length = (ulong)s.Length;
                break;
            default:
                return false;
        }
        return index >= length;
    }

    /// <summary>GetNewKeyedLoadMode (ic.cc).</summary>
    KeyedAccessLoadMode GetNewKeyedLoadMode(JSValue receiver, ulong index, bool isFound)
    {
        Map? receiverMap = ICMaps.MapOf(_isolate, receiver);
        if (receiverMap is null || !AllowConvertHoleElementToUndefined(_isolate, receiverMap)) return KeyedAccessLoadMode.kInBounds;

        // Always handle holes when the elements kind is HOLEY_ELEMENTS, since the
        // optimizer compilers can not benefit from this information to narrow the
        // type.
        ElementsKind elementsKind = receiverMap.ElementsKind;
        bool alwaysHandleHoles = elementsKind == ElementsKind.HOLEY_ELEMENTS;

        // In bound access and did not read a hole.
        if (isFound) return alwaysHandleHoles ? KeyedAccessLoadMode.kHandleHoles : KeyedAccessLoadMode.kInBounds;

        // OOB access.
        if (IsOutOfBoundsAccess(receiver, index))
        {
            return alwaysHandleHoles ? KeyedAccessLoadMode.kHandleOOBAndHoles : KeyedAccessLoadMode.kHandleOOB;
        }

        // Read a hole.
        bool handleHole = ElementsKinds.IsHoleyElementsKind(elementsKind);
        return handleHole ? KeyedAccessLoadMode.kHandleHoles : KeyedAccessLoadMode.kInBounds;
    }

    /// <summary>KeyedLoadIC::UpdateLoadElement.</summary>
    void UpdateLoadElement(JSValue receiver, KeyedAccessLoadMode newLoadMode)
    {
        Map receiverMap = ICMaps.MapOf(_isolate, receiver)!;
        _lookupStartObjectMap = receiverMap;

        var targetMapsAndHandlers = new List<(Map Map, JSValue Handler)>();
        _nexus.ExtractMapsAndHandlers(targetMapsAndHandlers);

        if (targetMapsAndHandlers.Count == 0)
        {
            HeapObject handler = LoadElementHandler(receiverMap, newLoadMode);
            ConfigureVectorState(null, receiverMap, handler);
            return;
        }

        foreach ((Map map, _) in targetMapsAndHandlers)
        {
            if (map.InstanceType is InstanceType.JSPrimitiveWrapperType or InstanceType.JSProxyType) return;
        }

        // The first time a receiver is seen that is a transitioned version of the
        // previous monomorphic receiver type, assume the new ElementsKind is the
        // monomorphic type.
        if (_state == InlineCacheState.MONOMORPHIC && receiver.HeapObjectOrNull.AsJSObject() is { } jsObject &&
            ElementsKinds.IsMoreGeneralElementsKindTransition(targetMapsAndHandlers[0].Map.ElementsKind,
                jsObject.GetElementsKind()))
        {
            HeapObject handler = LoadElementHandler(receiverMap, newLoadMode);
            ConfigureVectorState(null, receiverMap, handler);
            return;
        }

        // Determine the list of receiver maps that this call site has seen,
        // adding the map that was just encountered.
        KeyedAccessLoadMode oldLoadMode = KeyedAccessLoadMode.kInBounds;
        bool added = true;
        foreach ((Map map, _) in targetMapsAndHandlers)
        {
            if (ReferenceEquals(map, receiverMap)) added = false;
        }
        if (receiverMap.IsDeprecated) added = false;
        if (added)
        {
            targetMapsAndHandlers.Add((receiverMap, JSValue.Undefined));
        }
        else
        {
            oldLoadMode = GetKeyedAccessLoadModeFor(receiverMap);
            if (!AllowedHandlerChange(oldLoadMode, newLoadMode)) return;
        }

        // If the maximum number of receiver maps has been exceeded, use the generic
        // version of the IC.
        if (targetMapsAndHandlers.Count > _isolate.Flags.max_valid_polymorphic_map_count) return;

        KeyedAccessLoadMode loadMode = oldLoadMode | newLoadMode;
        var newMapsAndHandlers = new List<(Map Map, JSValue Handler)>(targetMapsAndHandlers.Count);
        var maps = new Map[targetMapsAndHandlers.Count];
        for (int i = 0; i < maps.Length; i++) maps[i] = targetMapsAndHandlers[i].Map;
        foreach ((Map oldMap, JSValue oldHandler) in targetMapsAndHandlers)
        {
            // Filter out deprecated maps to ensure their instances get migrated.
            if (oldMap.IsDeprecated) continue;
            KeyedAccessLoadMode oldMode = oldHandler.HeapObjectOrNull.AsLoadHandler() is { } lh ? LoadModeOf(lh) : KeyedAccessLoadMode.kInBounds;
            Map? tmap = oldMap.FindElementsKindTransitionedMap(_isolate, maps);
            // Mark all stable receiver maps that have elements kind transition map
            // among receiver_maps as unstable because the ICs and the optimizing
            // compilers may perform an elements kind transition for this kind of
            // receivers.
            if (tmap is not null && oldMap.IsStable) oldMap.NotifyLeafMapLayoutChange(_isolate);
            newMapsAndHandlers.Add((oldMap, LoadElementHandler(oldMap, GetUpdatedLoadModeForMap(oldMap, oldMode, loadMode), tmap)));
        }
        if (newMapsAndHandlers.Count == 0)
        {
            ConfigureVectorState(null, receiverMap, LoadElementHandler(receiverMap, newLoadMode));
        }
        else if (newMapsAndHandlers.Count == 1)
        {
            ConfigureVectorState(null, newMapsAndHandlers[0].Map, newMapsAndHandlers[0].Handler);
        }
        else
        {
            ConfigureVectorState(null, newMapsAndHandlers);
        }
    }

    static KeyedAccessLoadMode LoadModeOf(LoadHandler handler) =>
        (handler.AllowOutOfBounds ? KeyedAccessLoadMode.kHandleOOB : 0) |
        (handler.AllowHandlingHole ? KeyedAccessLoadMode.kHandleHoles : 0);

    KeyedAccessLoadMode GetKeyedAccessLoadModeFor(Map map)
    {
        JSValue handler = _nexus.FindHandlerForMap(map);
        return handler.HeapObjectOrNull.AsLoadHandler() is { } lh ? LoadModeOf(lh) : KeyedAccessLoadMode.kInBounds;
    }

    static bool AllowedHandlerChange(KeyedAccessLoadMode oldMode, KeyedAccessLoadMode newMode) =>
        ((oldMode ^ (oldMode | newMode)) & KeyedAccessLoadMode.kHandleOOBAndHoles) != 0;

    KeyedAccessLoadMode GetUpdatedLoadModeForMap(Map map, KeyedAccessLoadMode oldLoadMode, KeyedAccessLoadMode loadMode)
    {
        if (!AllowConvertHoleElementToUndefined(_isolate, map)) return KeyedAccessLoadMode.kInBounds;
        bool allowReadingHoleElement = ElementsKinds.IsHoleyElementsKind(map.ElementsKind);
        bool allowOob = ((oldLoadMode | loadMode) & KeyedAccessLoadMode.kHandleOOB) != 0;
        bool allowHoles = allowReadingHoleElement && ((oldLoadMode | loadMode) & KeyedAccessLoadMode.kHandleHoles) != 0;
        return (allowOob ? KeyedAccessLoadMode.kHandleOOB : 0) | (allowHoles ? KeyedAccessLoadMode.kHandleHoles : 0);
    }

    /// <summary>KeyedLoadIC::LoadElementHandler.</summary>
    HeapObject LoadElementHandler(Map receiverMap, KeyedAccessLoadMode loadMode, Map? transitionTarget = null)
    {
        InstanceType instanceType = receiverMap.InstanceType;
        bool allowOob = (loadMode & KeyedAccessLoadMode.kHandleOOB) != 0;
        bool allowHoles = (loadMode & KeyedAccessLoadMode.kHandleHoles) != 0;
        if (InstanceTypeChecks.IsString(instanceType))
        {
            if (IsAnyHas) return LoadHandler.LoadSlow(_isolate);
            return LoadHandler.LoadIndexedString(_isolate, allowOob);
        }
        if (!InstanceTypeChecks.IsJSReceiver(instanceType)) return LoadHandler.LoadSlow(_isolate);
        if (instanceType == InstanceType.JSProxyType) return LoadHandler.LoadProxy(_isolate);

        ElementsKind elementsKind = receiverMap.ElementsKind;
        if (ElementsKinds.IsSloppyArgumentsElementsKind(elementsKind)) return LoadHandler.LoadSlow(_isolate);
        bool isJSArray = instanceType == InstanceType.JSArrayType;
        if (isJSArray && transitionTarget is not null && ElementsKinds.IsFastElementsKind(elementsKind))
        {
            return LoadHandler.TransitionAndLoadElement(_isolate, transitionTarget.ElementsKind, allowOob, allowHoles);
        }
        return LoadHandler.LoadElement(_isolate, elementsKind, isJSArray, allowOob, allowHoles);
    }
}

/// <summary>Package-private access to the LoadIC internals for the keyed IC's named path.</summary>
public static class KeyedHasIC
{
    /// <summary>KeyedHasIC: KeyedLoadIC with LoadAccessMode::kHas.</summary>
    public static JSValue Has(Isolate isolate, FeedbackVector? vector, int slot, JSValue obj, JSValue key)
    {
        if (!obj.IsJSReceiver)
        {
            return isolate.ThrowTypeError(MessageTemplate.InvalidInOperatorUse, key, obj);
        }
        if (vector is null || !isolate.Flags.use_ic) return RuntimeObject.HasProperty(isolate, obj, key);

        HeapObject? feedback = vector.Slots[slot]._obj;
        if (ReferenceEquals(feedback, ReadOnlyRoots.megamorphic_symbol))
        {
            // KeyedHasIC_Megamorphic: HasProperty (CodeStubAssembler), which
            // uses and updates no cache.
            return TryHasGenericFast(isolate, obj, key, out bool found) ? JSValue.FromBoolean(found) : RuntimeObject.HasProperty(isolate, obj, key);
        }
        HeapObject? name = key._obj;
        // TryInternalizeString: a key built at run time.
        if (name.AsJSString() is { IsInternalized: false } keyString) name = isolate.StringTable.TryLookupExisting(keyString);
        if (feedback is not null && ReferenceEquals(feedback, name))
        {
            // KeyedHasIC_PolymorphicName: the (map, handler) pairs of the name.
            if (vector.Slots[slot + 1]._obj.AsFixedArray() is { } pairs &&
                LoadIC.FindPolymorphicHandler(pairs, Unsafe.As<JSReceiver>(obj._obj!).Map).AsLoadHandler() is { } handler &&
                TryHandleHas(handler, obj, out bool found))
            {
                return JSValue.FromBoolean(found);
            }
        }
        else if (key.IsNumber && obj._obj.AsJSObject() is { } receiver &&
                 (ReferenceEquals(feedback, receiver.Map) ||
                  feedback.AsFixedArray() is { } maps && LoadIC.FindPolymorphicHandler(maps, receiver.Map).AsLoadHandler() is not null) &&
                 !Map.IsCustomElementsReceiverMap(receiver.Map) && receiver.AsJSTypedArray() is null &&
                 ElementAccess.TryLoadInBounds(receiver, key._num, out _))
        {
            // The element handlers' case that needs no load mode.
            return JSValue.True;
        }
        return KeyedLoadIC.Miss(isolate, vector, slot, obj, key, FeedbackSlotKind.kHasKeyed);
    }

    /// <summary>
    /// HandleLoadICHandlerCase with LoadAccessMode::kHas for the handlers whose
    /// answer is known from the map and the validity cell alone; a dictionary
    /// mode receiver or holder is looked up by the caller's miss.
    /// </summary>
    static bool TryHandleHas(LoadHandler handler, JSValue obj, out bool found)
    {
        found = handler.HandlerKind != LoadHandler.Kind.kNonExistent;
        return handler.IsValid && Unsafe.As<JSReceiver>(obj._obj!).HasFastProperties &&
               handler.HandlerKind is LoadHandler.Kind.kField or LoadHandler.Kind.kConstantFromPrototype or
                   LoadHandler.Kind.kAccessorFromPrototype or LoadHandler.Kind.kAccessorPair or LoadHandler.Kind.kNonExistent;
    }

    /// <summary>
    /// CodeStubAssembler::HasProperty for ordinary objects: a string or symbol
    /// that is no array index looked up along a prototype chain of plain
    /// descriptors and dictionaries, and an element in bounds. False for the rest.
    /// </summary>
    internal static bool TryHasGenericFast(Isolate isolate, JSValue obj, JSValue key, out bool found)
    {
        found = false;
        if (obj._obj.AsJSObject() is not { } holder) return false;
        if (key.IsNumber)
        {
            return found = !Map.IsCustomElementsReceiverMap(holder.Map) && holder.AsJSTypedArray() is null &&
                           ElementAccess.TryLoadInBounds(holder, key._num, out _);
        }
        Name? name = key._obj.AsName();
        if (name is null) return false;
        if (name.AsJSString() is { IsInternalized: false } keyString)
        {
            name = isolate.StringTable.TryLookupExisting(keyString);
            if (name is null) return false;
        }
        if (name.AsJSString() is { } text)
        {
            // TryToName: an array index string is an element key.
            uint field = text.RawHashField;
            if (!Name.IsHashFieldComputed(field) || Name.IsIntegerIndex(field)) return false;
        }
        else if (name.AsSymbol() is { IsPrivate: true }) return false;
        while (true)
        {
            Map map = holder.Map;
            if (!Map.HasOrdinaryNamedLookup(map)) return false;
            if (map.IsDictionaryMap ? holder.PropertyDictionary.FindEntry(name).IsFound
                                    : map.InstanceDescriptors.Search(name, map).IsFound)
            {
                return found = true;
            }
            JSReceiver? proto = map.Prototype;
            if (proto is null) return true;
            if (proto.AsJSObject() is not { } next) return false;
            holder = next;
        }
    }
}
