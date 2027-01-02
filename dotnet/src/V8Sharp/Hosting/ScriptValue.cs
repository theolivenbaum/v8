// See ScriptEngine.cs.
using V8Sharp.Objects;

namespace V8Sharp.Hosting;

/// <summary>What <c>typeof</c> says, with null and arrays apart.</summary>
public enum ScriptValueKind { Undefined, Null, Boolean, Number, BigInt, String, Symbol, Object, Array, Function }

/// <summary>
/// A JavaScript value that the host holds (v8::Global). The value stays alive as long as this object does, or until the
/// engine is disposed. Two are equal if <c>===</c> says so.
/// </summary>
public sealed class ScriptValue : IEquatable<ScriptValue>
{
    readonly JSValue _value;

    internal ScriptValue(ScriptContext context, JSValue value) => (Context, _value) = (context, value);

    public ScriptContext Context { get; }

    /// <summary>Only with the engine entered.</summary>
    internal JSValue Raw => _value;

    T Run<T>(Func<Isolate, T> action) => Context.Engine.Run(Context, action);

    public ScriptValueKind Kind => Run(isolate =>
        _value.IsUndefined ? ScriptValueKind.Undefined :
        _value.IsNull ? ScriptValueKind.Null :
        _value.IsBoolean ? ScriptValueKind.Boolean :
        _value.IsNumber ? ScriptValueKind.Number :
        _value.IsString ? ScriptValueKind.String :
        _value.IsSymbol ? ScriptValueKind.Symbol :
        _value.IsBigInt ? ScriptValueKind.BigInt :
        ObjectOps.IsCallable(_value) ? ScriptValueKind.Function :
        _value.HeapObjectOrNull is JSArray ? ScriptValueKind.Array : ScriptValueKind.Object);

    public bool IsUndefined => Kind == ScriptValueKind.Undefined;
    public bool IsNull => Kind == ScriptValueKind.Null;

    // ---- Conversions. Those to .NET types want a value of the type: JavaScript's own are ToNumber() and ToString(). ----

    public bool AsBoolean() => Run(_ => _value.IsBoolean ? _value.IsTrue : throw Not("boolean"));
    public double AsNumber() => Run(_ => _value.IsNumber ? _value.Number : throw Not("number"));
    public string AsString() => Run(_ => _value.HeapObjectOrNull is JSString s ? s.ToString() : throw Not("string"));

    static InvalidCastException Not(string type) => new("The JavaScript value is not a " + type + ".");

    /// <summary>A copy of the bytes of an ArrayBuffer, a typed array or a DataView.</summary>
    public byte[] AsBytes() => Run(_ =>
    {
        switch (_value.HeapObjectOrNull)
        {
            case JSArrayBuffer b: return b.BackingStoreBuffer.AsSpan(0, (int)b.GetByteLength()).ToArray();
            case JSTypedArray t: return t.IsDetachedOrOutOfBounds ? [] : t.Buffer.BackingStoreBuffer.AsSpan((int)t.ByteOffset, (int)t.GetByteLength()).ToArray();
            case JSDataView v: return v.IsViewDetachedOrOutOfBounds ? [] : v.DataSpan()[..(int)v.GetByteLength()].ToArray();
            default: throw Not("buffer");
        }
    });

    /// <summary><c>Number(value)</c>, which can run script.</summary>
    public double ToNumber() => Run(isolate => ObjectOps.ToNumberValue(isolate, _value));

    /// <summary><c>Boolean(value)</c></summary>
    public bool ToBoolean() => Run(_ => ObjectOps.BooleanValue(_value));

    /// <summary><c>String(value)</c>, which can run script and so throw a <see cref="ScriptException"/>.</summary>
    public override string ToString() => Run(isolate =>
        _value.HeapObjectOrNull is Symbol symbol ? "Symbol(" + (symbol.Description.HeapObjectOrNull is JSString d ? d.ToString() : "") + ")"
            : ObjectOps.ToString(isolate, _value).ToString());

    // ---- Objects ----

    /// <summary><c>value[name]</c>. What is assigned is converted as by <see cref="ScriptContext.Value"/>; get returns a <see cref="ScriptValue"/>.</summary>
    public object? this[string name]
    {
        get => Get(name);
        set => Set(name, value);
    }

    public ScriptValue Get(string name) => Run(isolate =>
        Context.Wrap(ObjectOps.GetPropertyOrElement(isolate, _value, isolate.Factory.InternalizeString(name))));

    public ScriptValue Get(int index) => Run(isolate => Context.Wrap(ObjectOps.GetPropertyOrElement(isolate, _value, Key(isolate, index))));

    /// <summary>Assigns as strict code does: a <see cref="ScriptException"/> if the property can't be written.</summary>
    public void Set(string name, object? value) => Set(isolate => isolate.Factory.InternalizeString(name), value);

    public void Set(int index, object? value) => Set(isolate => Key(isolate, index), value);

    static Name Key(Isolate isolate, int index) => ObjectOps.ToName(isolate, JSValue.FromInt(index));

    void Set(Func<Isolate, Name> name, object? value) => Run(isolate =>
    {
        var key = new PropertyKey(isolate, name(isolate));
        var it = new LookupIterator(isolate, _value, key);
        ObjectOps.SetProperty(ref it, Context.ToScript(value), StoreOrigin.MaybeKeyed, ShouldThrow.ThrowOnError);
        return true;
    });

    /// <summary><c>name in value</c></summary>
    public bool Has(string name) => Run(isolate => JSReceiver.HasProperty(isolate, Object(), isolate.Factory.InternalizeString(name)));

    /// <summary><c>delete value[name]</c>. False if the property can't be deleted.</summary>
    public bool Delete(string name) => Run(isolate => JSReceiver.DeletePropertyOrElement(isolate, Object(), isolate.Factory.InternalizeString(name)));

    /// <summary><c>Object.keys(value)</c></summary>
    public string[] Keys() => Run(isolate =>
    {
        FixedArray keys = KeyAccumulator.GetKeys(isolate, Object(), KeyCollectionMode.OwnOnly, PropertyFilter.ENUMERABLE_STRINGS, GetKeysConversion.ConvertToString);
        var result = new string[keys.Length];
        for (int i = 0; i < result.Length; i++) result[i] = keys[i].As<JSString>().ToString();
        return result;
    });

    JSReceiver Object() => ObjectOps.AsReceiverOrNull(_value) ?? throw Not("object");

    /// <summary><c>value(...arguments)</c>, with <c>this</c> undefined.</summary>
    public ScriptValue Invoke(params object?[] arguments) => Call(JSValue.Undefined, arguments);

    /// <summary><c>value[name](...arguments)</c></summary>
    public ScriptValue InvokeMethod(string name, params object?[] arguments) => Run(isolate =>
        Get(name).Call(_value, arguments));

    ScriptValue Call(JSValue receiver, object?[] arguments) => Run(isolate =>
        Context.Wrap(Execution.Call(isolate, _value, receiver, Values(arguments))));

    /// <summary><c>new value(...arguments)</c></summary>
    public ScriptValue Construct(params object?[] arguments) => Run(isolate => Context.Wrap(Execution.New(isolate, _value, Values(arguments))));

    JSValue[] Values(object?[] arguments)
    {
        var values = new JSValue[arguments.Length];
        for (int i = 0; i < values.Length; i++) values[i] = Context.ToScript(arguments[i]);
        return values;
    }

    /// <summary>For a promise, whether it is settled, and then its value or the reason of its rejection.</summary>
    public bool TryGetPromiseResult(out ScriptValue? result, out bool rejected)
    {
        (bool settled, result, rejected) = Run(_ =>
        {
            if (_value.HeapObjectOrNull is not JSPromise promise) throw Not("promise");
            return promise.Status == PromiseState.kPending ? (false, (ScriptValue?)null, false)
                : (true, Context.Wrap(promise.Result), promise.Status == PromiseState.kRejected);
        });
        return settled;
    }

    // ---- Equality ----

    public bool Equals(ScriptValue? other) =>
        other is not null && ReferenceEquals(other.Context.Engine, Context.Engine) && Run(_ => ObjectOps.StrictEquals(_value, other._value));

    public override bool Equals(object? obj) => Equals(obj as ScriptValue);

    public override int GetHashCode() => Run(_ => _value.IsNumber ? _value.Number.GetHashCode()
        : _value.HeapObjectOrNull is JSString s ? s.ToString().GetHashCode()
        : _value.IsBigInt || _value.HeapObjectOrNull is not { } o ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o));
}
