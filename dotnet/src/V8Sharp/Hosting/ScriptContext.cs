// See ScriptEngine.cs.
using V8Sharp.Builtins;
using V8Sharp.Codegen;
using V8Sharp.Objects;

namespace V8Sharp.Hosting;

/// <summary>
/// A function of the host's that scripts can call. What it returns is converted as by <see cref="ScriptContext.Value"/>.
/// What it throws becomes a JavaScript Error with the same message; a <see cref="ScriptException"/> throws its value again.
/// </summary>
public delegate object? ScriptFunction(ScriptValue receiver, ScriptValue[] arguments);

/// <summary>A set of global objects that scripts run with (v8::Context).</summary>
public sealed class ScriptContext
{
    internal readonly NativeContext Native;

    internal ScriptContext(ScriptEngine engine, NativeContext native) => (Engine, Native) = (engine, native);

    public ScriptEngine Engine { get; }

    /// <summary><c>globalThis</c>.</summary>
    public ScriptValue Global => Engine.Run(this, _ => Wrap(Native.GlobalProxyObject));

    /// <summary>Runs a script and returns its completion value.</summary>
    /// <param name="source">The script.</param>
    /// <param name="name">What stack traces call it.</param>
    /// <exception cref="ScriptException">The script threw, or has a syntax error.</exception>
    /// <exception cref="ScriptTerminatedException"><see cref="ScriptEngine.Terminate"/> was called.</exception>
    public ScriptValue Evaluate(string source, string name = "") => Engine.Run(this, isolate =>
    {
        JSFunction function = Compiler.CompileScript(isolate, isolate.Factory.NewStringFromUtf16(source), isolate.Factory.NewStringFromUtf16(name));
        return Wrap(Compiler.RunScript(isolate, function));
    });

    /// <summary><c>JSON.parse</c>.</summary>
    public ScriptValue ParseJson(string json) => Engine.Run(this, isolate =>
        Wrap(Json.JsonParser.Parse(isolate, isolate.Factory.NewStringFromUtf16(json), JSValue.Undefined)));

    /// <summary>A JavaScript value for null, a bool, a number type, a string, or a <see cref="ScriptValue"/> of this engine.</summary>
    /// <exception cref="ArgumentException">Another type, or a value of another engine.</exception>
    public ScriptValue Value(object? value) => Engine.Run(this, _ => Wrap(ToScript(value)));

    public ScriptValue Undefined => Engine.Run(this, _ => Wrap(JSValue.Undefined));

    /// <summary><c>{}</c></summary>
    public ScriptValue CreateObject() => Engine.Run(this, isolate => Wrap(isolate.Factory.NewJSObject(Native.ObjectFunction)));

    /// <summary>An array of values that <see cref="Value"/> can convert.</summary>
    public ScriptValue CreateArray(params object?[] values) => Engine.Run(this, isolate =>
    {
        var elements = new FixedArray(values.Length);
        for (int i = 0; i < values.Length; i++) elements[i] = ToScript(values[i]);
        return Wrap(isolate.Factory.NewJSArrayWithElements(elements));
    });

    /// <summary>An ArrayBuffer with a copy of <paramref name="bytes"/>.</summary>
    public ScriptValue CreateArrayBuffer(byte[] bytes) => Engine.Run(this, isolate =>
    {
        JSArrayBuffer buffer = isolate.Factory.NewJSArrayBufferAndBackingStore((ulong)bytes.Length)
            ?? throw new InsufficientMemoryException();
        bytes.CopyTo(buffer.BackingStoreBuffer.AsSpan());
        return Wrap(buffer);
    });

    /// <summary>A JavaScript function that calls <paramref name="function"/>.</summary>
    public ScriptValue CreateFunction(string name, ScriptFunction function) => Engine.Run(this, isolate =>
    {
        var data = new FunctionTemplateInfo(new HostFunction(this, function).Invoke) { Length = 0 };
        SharedFunctionInfo info = isolate.Factory.NewSharedFunctionInfo(isolate.Factory.InternalizeString(name), data,
            Builtin.HandleApiCallOrConstruct, 0, false);
        info.BuiltinId = Builtin.HandleApiCallOrConstruct;
        info.LanguageMode = LanguageMode.Sloppy;
        info.Native = true;
        info.UpdateFunctionMapIndex();
        return Wrap(isolate.Factory.NewFunction(info, Native, Native.StrictFunctionWithoutPrototypeMap));
    });

    /// <summary>Calls a function once the outermost call into the engine is about to return, in turn with promise callbacks (a browser's <c>queueMicrotask</c>).</summary>
    public void QueueMicrotask(ScriptValue function) => Engine.Run(this, isolate =>
    {
        if (!ObjectOps.IsCallable(ToScript(function))) throw new ArgumentException("Not a function.", nameof(function));
        isolate.DefaultMicrotaskQueue.EnqueueMicrotask(isolate, function.Raw.As<JSReceiver>());
        return true;
    });

    sealed class HostFunction(ScriptContext context, ScriptFunction function)
    {
        public JSValue Invoke(Isolate isolate, in BuiltinArguments args)
        {
            var arguments = new ScriptValue[args.ArgcWithoutReceiver];
            for (int i = 0; i < arguments.Length; i++) arguments[i] = context.Wrap(args.Arguments[i]);
            ScriptValue receiver = context.Wrap(args.Receiver);
            try
            {
                return context.ToScript(function(receiver, arguments));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return context.Engine.ThrowHostException(context, e);
            }
        }
    }

    // ---- For the other classes here (with the engine entered) ----

    internal ScriptValue Wrap(JSValue value) => new(this, value);

    internal JSValue ToScript(object? value)
    {
        switch (value)
        {
            case null: return JSValue.Null;
            case ScriptValue v:
                if (!ReferenceEquals(v.Context.Engine, Engine)) throw new ArgumentException("The value belongs to another engine.");
                return v.Raw;
            case string s: return Engine.Isolate.Factory.NewStringFromUtf16(s);
            case bool b: return JSValue.FromBoolean(b);
            case int i: return JSValue.FromInt(i);
            case double d: return JSValue.FromNumber(d);
            case float or decimal or byte or sbyte or short or ushort or uint or long or ulong:
                return JSValue.FromNumber(Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture));
            default: throw new ArgumentException("There is no JavaScript value for a " + value.GetType() + ".");
        }
    }
}
