// The API for programs that run JavaScript: the counterpart of include/v8-isolate.h, v8-context.h and
// v8-persistent-handle.h. Engine values (JSValue, JSObject ...) do not appear in it: with the native heap the
// collector does not see one that only a host object holds, so a host holds ScriptValue handles instead.
// The same host code runs on both engines.
using V8Sharp.Codegen;
using V8Sharp.Common;
using V8Sharp.Init;
using V8Sharp.Objects;

namespace V8Sharp.Hosting;

/// <summary>
/// A JavaScript engine with its own heap of objects (v8::Isolate). One thread at a time can use it; a second one
/// waits. Several engines can run at once. Dispose it when done: that gives back its memory, and the values that came
/// from it can't be used any more.
/// </summary>
public sealed class ScriptEngine : IDisposable
{
    readonly Isolate _isolate;
    readonly object _lock = new();
    int _depth;
    volatile bool _disposed;

    /// <param name="flags">V8 flags, such as <c>--stack-size=500</c> or <c>--jitless</c>.</param>
    /// <exception cref="ArgumentException">A flag is unknown or has a wrong value.</exception>
    public ScriptEngine(params ReadOnlySpan<string> flags)
    {
        FlagList list = FlagList.Default.Clone();
        foreach (string flag in flags)
            if (list.SetFlagsFromCommandLine([flag]).Count != 0) throw new ArgumentException("Not a flag, or not a value for it: " + flag, nameof(flags));
        _isolate = Isolate.New(list);
        _isolate.DefaultMicrotaskQueue.UncaughtException += (_, e) => UncaughtException?.Invoke(Exception(Context!, e));
        Context = new ScriptContext(this, _isolate.InitialNativeContext!);
    }

    /// <summary>The engine's first context.</summary>
    public ScriptContext Context { get; }

    /// <summary>An exception that no script can catch, such as one thrown by a function passed to <see cref="ScriptContext.QueueMicrotask"/>.</summary>
    public event Action<ScriptException>? UncaughtException;

    /// <summary>A further set of global objects in this engine (v8::Context::New). Its values can be passed to other contexts.</summary>
    public ScriptContext CreateContext()
    {
        using (Enter(null))
        {
            NativeContext context = Bootstrapper.CreateEnvironment(_isolate);
            context.SecurityToken = _isolate.InitialNativeContext!.SecurityToken;
            return new ScriptContext(this, context);
        }
    }

    /// <summary>Runs a script in <see cref="Context"/>.</summary>
    /// <inheritdoc cref="ScriptContext.Evaluate"/>
    public ScriptValue Evaluate(string source, string name = "") => Context.Evaluate(source, name);

    /// <summary>
    /// Stops the running script with a <see cref="ScriptTerminatedException"/>, which it cannot catch. For other threads,
    /// for example after a time limit. If nothing runs, the next script is stopped. The engine can be used again afterwards.
    /// </summary>
    public void Terminate()
    {
        if (!_disposed) _isolate.RequestTerminateExecution();
    }

    /// <summary>A full garbage collection.</summary>
    public void CollectGarbage()
    {
        using (Enter(null)) _isolate.CollectGarbage();
    }

    /// <summary>Runs work that waits for the host, such as FinalizationRegistry callbacks. Returns whether there was any.</summary>
    public bool RunPendingTasks() => Run(Context, static isolate => isolate.HasPendingTasks && isolate.RunPendingTasks(0));

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_depth > 0) throw new InvalidOperationException("The engine is running a script.");
            _disposed = true;
            _isolate.Deinit();
        }
    }

    // ---- For the other classes here ----

    internal Isolate Isolate => _isolate;

    /// <summary>The engine is this thread's until the scope is disposed.</summary>
    internal Scope Enter(ScriptContext? context)
    {
        Monitor.Enter(_lock);
        if (_disposed)
        {
            Monitor.Exit(_lock);
            throw new ObjectDisposedException(nameof(ScriptEngine));
        }
        return new Scope(this, _isolate.Enter(), _isolate.EnterContext((context ?? Context)?.Native ?? _isolate.InitialNativeContext!));
    }

    internal readonly struct Scope(ScriptEngine engine, Isolate.IsolateScope isolate, Isolate.SaveContext context) : IDisposable
    {
        public void Dispose()
        {
            context.Dispose();
            isolate.Dispose();
            Monitor.Exit(engine._lock);
        }
    }

    /// <summary>Runs <paramref name="action"/>, then the microtasks if this is the outermost call (v8::MicrotasksPolicy::kAuto), and turns exceptions into the public ones.</summary>
    internal T Run<T>(ScriptContext context, Func<Isolate, T> action)
    {
        using (Enter(context))
        {
            _depth++;
            try
            {
                T result = action(_isolate);
                if (_depth == 1) Execution.PerformMicrotaskCheckpoint(_isolate);
                return result;
            }
            catch (TerminationException)
            {
                if (_depth == 1) _isolate.CancelTerminateExecution();
                throw new ScriptTerminatedException();
            }
            catch (JavaScriptException e)
            {
                throw Exception(context, e);
            }
            finally
            {
                _depth--;
            }
        }
    }

    // The exception that a host function threw, and the error that JavaScript saw for it.
    Exception? _hostException;
    JSValue _hostError;

    internal JSValue ThrowHostException(ScriptContext context, Exception e)
    {
        switch (e)
        {
            case TerminationException or ScriptTerminatedException: throw new TerminationException();
            case ScriptException s when ReferenceEquals(s.Value.Context.Engine, this): return _isolate.Throw(s.Value.Raw);
        }
        _hostException = e;
        _hostError = _isolate.Factory.NewError(context.Native.ErrorFunction, _isolate.Factory.NewStringFromUtf16(e.Message));
        return _isolate.Throw(_hostError);
    }

    ScriptException Exception(ScriptContext context, JavaScriptException e)
    {
        JSValue error = e.Value;
        string message = e.Message, name = "";
        int line = 0, column = 0;
        if (e.MessageObject is { } m)
        {
            name = m.Script.Name.HeapObjectOrNull is JSString n ? n.ToString() : "";
            if (m.StartPosition >= 0) (line, column) = (m.GetLineNumber(), m.GetColumnNumber() + 1);
        }
        Exception? inner = null;
        if (_hostException is not null && error.IsIdenticalTo(_hostError)) inner = _hostException;
        (_hostException, _hostError) = (null, default);
        string stack = "";
        try
        {
            if (error.IsJSReceiver && ObjectOps.GetProperty(_isolate, error, _isolate.Factory.InternalizeString("stack")).HeapObjectOrNull is JSString s) stack = s.ToString();
        }
        catch (JavaScriptException) { }     // (a getter of the script's)
        return new ScriptException(message, new ScriptValue(context, error), name, line, column, stack, inner);
    }
}

/// <summary>A script threw, or could not be compiled.</summary>
public sealed class ScriptException : Exception
{
    internal ScriptException(string message, ScriptValue value, string name, int line, int column, string stack, Exception? inner) : base(message, inner) =>
        (Value, ScriptName, Line, Column, ScriptStack) = (value, name, line, column, stack);

    /// <summary>What was thrown: an Error object, usually.</summary>
    public ScriptValue Value { get; }

    /// <summary>Where: the name that the script was run with, and the line and column, from 1. 0 if unknown.</summary>
    public string ScriptName { get; }
    public int Line { get; }
    public int Column { get; }

    /// <summary>The error's <c>stack</c>, or "". <see cref="Exception.InnerException"/> is the .NET exception, if a host function threw it.</summary>
    public string ScriptStack { get; }
}

/// <summary><see cref="ScriptEngine.Terminate"/> stopped the script.</summary>
public sealed class ScriptTerminatedException() : Exception("The script was terminated.");
