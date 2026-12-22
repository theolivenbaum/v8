// Runs a session in a fresh isolate of one engine and describes everything
// observable about each step as text, so that engines compare by string.
using System.Globalization;
using System.Text;
using V8Sharp.Base.Numbers;
using V8Sharp.TestRunner.Engines;

namespace V8Sharp.Diff;

/// <param name="Completion">"value V", "throw E" or "terminated".</param>
/// <param name="Output">Printed lines and unhandled rejections.</param>
/// <param name="Display">String(value) or "Name: message", what lumen's tests compare.</param>
public sealed record StepResult(string Completion, string Output, string? Display)
{
    public bool Agrees(StepResult other) => Completion == other.Completion && Output == other.Output;
    public override string ToString() => Output.Length == 0 ? Completion : Output + Completion;
}

/// <summary>An engine in one flag configuration.</summary>
public sealed class Configuration
{
    public const string BaseFlags = "--allow-natives-syntax --expose-gc --harmony-shadow-realm --js-immutable-arraybuffer --js-nonextensible-applies-to-private";

    // Features the ported revision (15.6) ships and the oracle's 14.7 has behind a flag.
    const string OracleFlags = "--js-iterator-sequencing --js-iterator-join --js-esm-ns-reexport";

    /// <summary>The ways to run V8Sharp, by name. The point of most of lumen's tests is that tiers agree.</summary>
    public static readonly IReadOnlyDictionary<string, string> V8Sharp = new Dictionary<string, string>
    {
        ["default"] = "",
        ["jitless"] = "--jitless",
        ["sparkplug"] = "--always-sparkplug",
        // Compiled on the main thread: with a background compile a short script would be
        // over before its code is used ("default" covers that path).
        ["maglev"] = "--no-concurrent-recompilation --maglev --invocation-count-for-maglev=4",
        ["maglev-native"] = "--no-concurrent-recompilation --maglev --invocation-count-for-maglev=4 --no-maglev-native-loops-only",
    };

    static readonly Lazy<Configuration> s_oracle = new(() => new Configuration("v8", new OracleEngine(), OracleFlags));

    public string Name { get; }
    public IJsEngine Engine { get; }

    Configuration(string name, IJsEngine engine, string flags)
    {
        Name = name;
        Engine = engine;
        engine.SetFlags((BaseFlags + " " + flags).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Real V8. Its flags are process-global, so there is one.</summary>
    public static Configuration Oracle => s_oracle.Value;

    /// <summary>A named V8Sharp configuration, or a flag string starting with "--".</summary>
    public static Configuration Get(string name) =>
        new(name, new V8SharpEngine(), name.StartsWith("--", StringComparison.Ordinal) ? name : V8Sharp[name]);
}

public sealed class SessionRunner : IJsHost
{
    // Subjects a regexp step is executed on.
    const string RegExpProbe = """
        (function (r) {
          'use strict';
          const out = [r.source, r.flags];
          for (const s of ['', 'a', 'abc', 'ABC', 'aaaaab', 'foo bar 123', '\u{1F4A9}x', '\uD83D', 'K\u212A\u017Fs', 'a\nb\r\nc', '\u00E9\u0130\u0131', 'xyzzy-0_9'])
            { r.lastIndex = 0; const m = r.exec(s); out.push(m && [m.index, ...m], r.lastIndex); }
          return out;
        })
        """;

    /// <summary>
    /// The process's working set at which running scripts are terminated: a
    /// generated program can double a string until the machine is out of memory.
    /// </summary>
    const long MemoryLimit = 4L << 30;

    readonly StringBuilder _output = new();
    readonly List<(object Promise, object? Value)> _rejections = [];
    readonly Session _session;
    readonly List<(IJsRealm Realm, object Serialize)> _realms = [];
    readonly Dictionary<string, string> _moduleKeys = [];
    IJsIsolate _isolate = null!;

    SessionRunner(Session session) => _session = session;

    /// <summary>Runs the session on a thread of its own with a deep stack.</summary>
    public static IReadOnlyList<StepResult> Run(Configuration configuration, Session session, TimeSpan timeout)
    {
        var results = new List<StepResult>();
        Exception? failure = null;
        var runner = new SessionRunner(session);
        var thread = new Thread(() =>
        {
            try { runner.RunSteps(configuration, results, timeout); }
            catch (Exception e) { failure = e; }
        }, 256 * 1024 * 1024) { IsBackground = true, Name = session.Id };
        thread.Start();
        thread.Join();
        if (failure is not null) results.Add(new StepResult("host failure " + failure, "", null));
        return results;
    }

    void RunSteps(Configuration configuration, List<StepResult> results, TimeSpan timeout)
    {
        _isolate = configuration.Engine.CreateIsolate(this);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var watchdog = new Timer(_ =>
        {
            if (clock.Elapsed >= timeout || Environment.WorkingSet > MemoryLimit) _isolate.TerminateExecution();
        }, null, 100, 100);
        try
        {
            Install(_isolate.MainRealm);
            for (int i = 0; i < _session.Steps.Count; i++)
            {
                Step step = _session.Steps[i];
                _output.Clear();
                _rejections.Clear();
                Completion c = step.Kind switch
                {
                    StepKind.Script => _isolate.MainRealm.RunScript(step.Source, "step" + i + ".js"),
                    StepKind.Module => _isolate.MainRealm.RunModule(step.Source, ModuleName(step.Key)),
                    _ => RunRegExp(step, i),
                };
                for (int pumps = 0; pumps < 100 && _isolate.PumpMessageLoop(); pumps++) { }
                results.Add(Describe(c));
                if (c.Kind == CompletionKind.Terminated) break;
            }
        }
        finally
        {
            using var done = new ManualResetEvent(false);
            if (watchdog.Dispose(done)) done.WaitOne();
            _isolate.Dispose();
        }
    }

    Completion RunRegExp(Step step, int index)
    {
        var c = _isolate.MainRealm.RunScript("new RegExp(" + Quote(step.Source) + "," + Quote(step.Key) + ")", "step" + index + ".js");
        if (c.Kind != CompletionKind.Normal) return c;
        var probe = _isolate.MainRealm.RunScript(RegExpProbe, "probe" + index + ".js");
        return _isolate.MainRealm.Call(probe.Value!, null, c.Value);
    }

    StepResult Describe(Completion c)
    {
        string output = _output.ToString();
        foreach (var (_, value) in _rejections) output += "[unhandled rejection] " + Serialize(value) + "\n";
        if (c.Kind == CompletionKind.Terminated) return new StepResult("terminated", output, null);
        if (c.Kind == CompletionKind.Normal)
        {
            return new StepResult("value " + Serialize(c.Value), output, "value " + Display(c.Value));
        }
        return new StepResult("throw " + Serialize(c.Exception!.Exception), output,
            (c.Exception.IsSyntaxError ? "syntax " : "throw ") + Display(c.Exception.Exception));
    }

    static string Quote(string s) => V8Sharp.Oracle.ReferenceV8.JsQuote(s);

    static string? Primitive(object? v) => v switch
    {
        null => "null",
        JsUndefined => "undefined",
        bool b => b ? "true" : "false",
        // ClearScript hands over a completion value of -0 as the integer 0.
        double d => Conversions.DoubleToCString(d == 0 ? 0 : d),
        _ => null,
    };

    

    string Serialize(object? v)
    {
        if (Primitive(v) is { } p) return p;
        var c = _realms[0].Realm.Call(_realms[0].Serialize, null, v);
        return c.Kind == CompletionKind.Normal ? c.Value as string ?? "<no text>" : "<" + c.Kind + ">";
    }

    string Display(object? v)
    {
        if (v is string s) return s;
        return Primitive(v) ?? Serialize(v);
    }

    object Install(IJsRealm realm)
    {
        int id = _realms.Count;
        var c = realm.RunScript(s_prelude, "prelude" + id + ".js");
        if (c.Kind != CompletionKind.Normal) throw new InvalidOperationException("prelude: " + c.Exception?.Exception);
        var helpers = realm.Call(c.Value!, null,
            realm.CreateFunction("print", (_, args) =>
            {
                // A runaway loop that prints ends at the watchdog; its output is not worth the memory.
                if (_output.Length < 1 << 20) _output.Append(args[0]).Append('\n');
                return JsUndefined.Value;
            }),
            realm.CreateFunction("createRealm", (_, _) => Install(_isolate.CreateRealm(_isolate.MainRealm))),
            realm.CreateFunction("evalScript", (_, args) =>
            {
                var r = _realms[(int)(double)args[0]!].Realm.RunScript((string)args[1]!, "evalScript.js");
                return r.Kind switch
                {
                    CompletionKind.Normal => r.Value,
                    CompletionKind.Throw => throw new JsThrowValue(r.Exception!.Exception),
                    _ => throw new JsTermination(),
                };
            }),
            (double)id);
        if (helpers.Kind != CompletionKind.Normal) throw new InvalidOperationException("prelude: " + helpers.Exception?.Exception);
        _realms.Add((realm, realm.GetProperty(helpers.Value!, "serialize").Value!));
        return realm.GetProperty(helpers.Value!, "$262").Value!;
    }

    static readonly string s_prelude = ReadPrelude();

    static string ReadPrelude()
    {
        using var stream = typeof(SessionRunner).Assembly.GetManifestResourceStream("V8Sharp.Diff.prelude.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // --- IJsHost ---

    string ModuleName(string key)
    {
        string name = key.StartsWith('/') ? key : "/" + key;
        _moduleKeys[name] = key;
        return name;
    }

    public ModuleSource LoadModule(string specifier, string referrer, string? type)
    {
        string from = _moduleKeys.GetValueOrDefault(referrer, referrer);
        foreach (var m in _session.Modules)
        {
            if (m.Specifier != specifier || (m.Referrer != from && m.Referrer != "*") || m.Type != type || m.Source is null) continue;
            return new ModuleSource(ModuleName(m.Key!), m.Source, type == "json", type == "bytes" ? Encoding.Latin1.GetBytes(m.Source) : null);
        }
        throw new JsHostError("Error", "module not found: " + specifier);
    }

    public void OnPromiseRejection(IJsRealm realm, PromiseRejectionKind kind, object promise, object? value, JsExceptionInfo? message = null)
    {
        if (kind == PromiseRejectionKind.RejectedWithoutHandler) _rejections.Add((promise, value));
        else _rejections.RemoveAll(r => r.Promise.Equals(promise));
    }

    public void WriteStdout(string text) => _output.Append(text);

    public void WriteStderr(string text) => _output.Append(text);
}
