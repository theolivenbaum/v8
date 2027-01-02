using Microsoft.ClearScript;
using Microsoft.ClearScript.V8;
using V8Sharp.Hosting;
using V8Sharp.Oracle;
using ScriptEngine = V8Sharp.Hosting.ScriptEngine;

namespace V8Sharp.Bench;

/// <summary>The d8 surface the benchmarks use: print, load, read, d8.file.execute.</summary>
interface IBenchHost : IDisposable
{
    void LoadFile(string path);
    void Execute(string source, string name);
}

/// <summary>The real V8 through ClearScript, with the tiering flags of one mode.</summary>
sealed class OracleHost : IBenchHost
{
    readonly V8ScriptEngine _engine;
    readonly string _workDir;

    public OracleHost(string flags, string workDir)
    {
        _workDir = workDir;
        Directory.SetCurrentDirectory(workDir);
        // --allow-natives-syntax for waitForCompilations (%WaitForBackgroundOptimization);
        // it only lets the parser accept %-calls.
        // V8SHARP_BENCH_V8_FLAGS: more flags for the real V8 (e.g. --trace-deopt), the counterpart of V8SHARP_BENCH_FLAGS.
        ReferenceV8.EnsureFlags((flags + " --allow-natives-syntax " + Environment.GetEnvironmentVariable("V8SHARP_BENCH_V8_FLAGS")).Trim());
        _engine = new V8ScriptEngine(V8ScriptEngineFlags.DisableGlobalMembers);
        // ClearScript only binds public types; delegates avoid exposing one.
        _engine.AddHostObject("__print", new Action<string>(Console.WriteLine));
        _engine.AddHostObject("__load", new Action<string>(f => LoadFile(Path.Combine(_workDir, f))));
        _engine.AddHostObject("__read", new Func<string, string>(f => File.ReadAllText(Path.Combine(_workDir, f))));
        _engine.AddHostObject("cpuTimeMs", new Func<double>(Program.ThreadCpuTimeMs));
        _engine.AddHostObject("nowMs", new Func<double>(Program.NowMs));
        _engine.AddHostObject("settle", new Action(Program.Settle));
        _engine.Execute("""
            (function () {
              const p = __print, l = __load, r = __read;
              delete globalThis.__print; delete globalThis.__load; delete globalThis.__read;
              globalThis.print = function print(...a) { p(a.map(String).join(' ')); };
              globalThis.printErr = globalThis.print;
              globalThis.load = function load(f) { l(String(f)); };
              globalThis.read = function read(f) { return r(String(f)); };
              globalThis.quit = function quit() { };
              globalThis.d8 = { file: { execute: globalThis.load, read: globalThis.read } };
              globalThis.waitForCompilations = function waitForCompilations() { %WaitForBackgroundOptimization(); };
            })();
            """);
    }

    public void LoadFile(string path) => _engine.Execute(new DocumentInfo(Path.GetFileName(path)), File.ReadAllText(path));
    public void Execute(string source, string name) => _engine.Execute(new DocumentInfo(name), source);
    public void Dispose() => _engine.Dispose();
}

/// <summary>
/// V8Sharp in-process, with the V8 flags of one mode. Written against the host API, so it builds with either
/// engine (Directory.Build.props, V8SharpEngine). Scripts run on a thread with d8's deep stack.
/// </summary>
sealed class V8SharpHost : IBenchHost
{
    readonly ScriptEngine _engine;
    readonly string _workDir;
#if !V8SHARP_NATIVE_HEAP
    readonly TierProfiler? _profiler;
#endif

    /// <summary>
    /// @failed-compiles: optimizing compiles that threw. Results do not show
    /// them (the function keeps running in a lower tier), only the time does.
    /// </summary>
    static void ReportFailedCompiles()
    {
        (int count, string? first) = Isolate.FailedOptimizations;
        if (count == 0) return;
        Console.WriteLine($"@failed-compiles {count}, the first: {first?.ReplaceLineEndings(" ")}");
    }

    public V8SharpHost(string flags, string workDir)
    {
        _workDir = workDir;
        Directory.SetCurrentDirectory(workDir);
#if !V8SHARP_NATIVE_HEAP
        V8Sharp.Tools.NitroBackend.AttachIfRequested(print: true);
#endif
        _engine = new ScriptEngine(flags.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        ScriptContext context = _engine.Context;
        ScriptValue global = context.Global;
        void Install(ScriptValue target, string name, Func<ScriptValue[], object?> function) =>
            target[name] = context.CreateFunction(name, (_, args) => function(args));
        object? Print(ScriptValue[] args) { Console.WriteLine(string.Join(' ', args.AsEnumerable())); return null; }
        object? Load(ScriptValue[] args)
        {
            string path = args[0].ToString();
            context.Evaluate(File.ReadAllText(Path.Combine(_workDir, path)), path);
            return null;
        }
        object? Read(ScriptValue[] args) => File.ReadAllText(Path.Combine(_workDir, args[0].ToString()));

        Install(global, "print", Print);
        Install(global, "printErr", Print);
        Install(global, "load", Load);
        Install(global, "read", Read);
        Install(global, "quit", static _ => null);
        Install(global, "cpuTimeMs", static _ => Program.ThreadCpuTimeMs());
        Install(global, "nowMs", static _ => Program.NowMs());
        Install(global, "settle", static _ => { Program.Settle(); return null; });
        // octane-steady: compiles queued during the warm-up finish before the
        // measured runs, so the score is the generated code, not the compiler.
        Install(global, "waitForCompilations", _ => { _engine.Isolate.WaitForBackgroundCompilation(); return null; });
        // The methods .NET has compiled, in any tier (lumen/suites.js: the
        // warm-up ends when this stops growing).
        Install(global, "compiledMethods", static _ => (double)System.Runtime.JitInfo.GetCompiledMethodCount());
        // Bytes the CLR allocated on this thread (micro/cpu.js prints bytes per iteration).
        Install(global, "allocatedBytes", static _ => (double)GC.GetAllocatedBytesForCurrentThread());
        // octane-steady: the CLR heap's work over the measured runs (MB
        // allocated, collections per generation, pause time), printed as
        // @gc lines by gcReport; gcMark starts the window.
        Install(global, "gcMark", static _ => { GcWindow.Mark(); return null; });
        Install(global, "gcReport", static _ => { GcWindow.Report(); ReportFailedCompiles(); return null; });
#if !V8SHARP_NATIVE_HEAP
        // V8SHARP_TIER_PROFILE=1: sample the tiers in the measured runs of
        // octane-steady (tierProfile(on), called by the driver; TierProfiler).
        if (Environment.GetEnvironmentVariable("V8SHARP_TIER_PROFILE") == "1")
        {
            _profiler = TierProfiler.Attach(_engine.Isolate);
            Install(global, "tierProfile", args => { if (args[0].ToBoolean()) _profiler.Resume(); else _profiler.Pause(); return null; });
        }
#endif
        ScriptValue d8 = context.CreateObject(), file = context.CreateObject();
        Install(file, "execute", Load);
        Install(file, "read", Read);
        d8["file"] = file;
        global["d8"] = d8;
    }

    void RunOnLargeStack(string source, string name)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                _engine.Evaluate(source, name);
            }
            catch (Exception e)
            {
                failure = e is ScriptException ? new InvalidOperationException(name + ": uncaught " + e.Message, e) : e;
            }
        }, 256 * 1024 * 1024);
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public void LoadFile(string path) => RunOnLargeStack(File.ReadAllText(path), Path.GetFileName(path));
    public void Execute(string source, string name) => RunOnLargeStack(source, name);

    public void Dispose()
    {
#if !V8SHARP_NATIVE_HEAP
        if (_profiler is null) return;
        _profiler.Stop();
        int top = int.TryParse(Environment.GetEnvironmentVariable("V8SHARP_TIER_PROFILE_TOP"), out int t) ? t : 40;
        using (_engine.Isolate.Enter()) _profiler.Report(Console.Out, top);
#endif
    }
}

/// <summary>The CLR heap's work over a window of a measurement (octane-steady's measured runs).</summary>
static class GcWindow
{
    static long _bytes;
    static int _g0, _g1, _g2;
    static TimeSpan _pause;
    static bool _marked;

    static GcTrace? _trace;

    public static void Mark()
    {
        if (_marked) return;
        _marked = true;
        if (Environment.GetEnvironmentVariable("V8SHARP_BENCH_GCTRACE") == "1") _trace = new GcTrace();
        _bytes = GC.GetTotalAllocatedBytes(precise: true);
        _g0 = GC.CollectionCount(0);
        _g1 = GC.CollectionCount(1);
        _g2 = GC.CollectionCount(2);
        _pause = GC.GetTotalPauseDuration();
    }

    public static void Report()
    {
        if (!_marked) return;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        double mb = (GC.GetTotalAllocatedBytes(precise: true) - _bytes) / 1048576.0;
        double pause = (GC.GetTotalPauseDuration() - _pause).TotalMilliseconds;
        Console.WriteLine(string.Format(ci, "@gc allocMB {0:F1} gen0 {1} gen1 {2} gen2 {3} pauseMs {4:F1} heapMB {5:F1}",
            mb, GC.CollectionCount(0) - _g0, GC.CollectionCount(1) - _g1, GC.CollectionCount(2) - _g2, pause,
            GC.GetGCMemoryInfo().HeapSizeBytes / 1048576.0));
        _trace?.Print();
    }
}

/// <summary>
/// V8SHARP_BENCH_GCTRACE=1: per collection over the GC window, its
/// generation, pause (suspension to restart) and the bytes it promoted
/// (GCHeapStats), summed by generation.
/// </summary>
sealed class GcTrace : System.Diagnostics.Tracing.EventListener
{
    readonly object _lock = new();
    readonly long[] _count = new long[3], _promoted0 = new long[3], _promoted1 = new long[3];
    readonly double[] _pauseMs = new double[3];
    int _depth;
    DateTime _suspend;
    readonly System.Text.StringBuilder _gen2Kinds = new();

    protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Informational, (System.Diagnostics.Tracing.EventKeywords)0x1);
    }

    protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
    {
        string? name = e.EventName;
        if (name is null || e.Payload is null) return;
        lock (_lock)
        {
            if (name.StartsWith("GCStart", StringComparison.Ordinal))
            {
                int i = e.PayloadNames!.IndexOf("Depth");
                _depth = i >= 0 ? Math.Min(2, Convert.ToInt32(e.Payload[i], System.Globalization.CultureInfo.InvariantCulture)) : 0;
                _count[_depth]++;
                // Type: 0 blocking, 1 background, 2 blocking during a background GC.
                if (_depth == 2) _gen2Kinds.Append(' ').Append(Get(e, "Type")).Append('/').Append(Get(e, "Reason"));
            }
            else if (name.StartsWith("GCSuspendEEBegin", StringComparison.Ordinal))
            {
                _suspend = e.TimeStamp;
            }
            else if (name.StartsWith("GCRestartEEEnd", StringComparison.Ordinal) && _suspend != default)
            {
                _pauseMs[_depth] += (e.TimeStamp - _suspend).TotalMilliseconds;
                _suspend = default;
            }
            else if (name.StartsWith("GCHeapStats", StringComparison.Ordinal))
            {
                _promoted0[_depth] += Get(e, "TotalPromotedSize0");
                _promoted1[_depth] += Get(e, "TotalPromotedSize1");
            }
        }
    }

    static long Get(System.Diagnostics.Tracing.EventWrittenEventArgs e, string field)
    {
        int i = e.PayloadNames!.IndexOf(field);
        return i >= 0 ? Convert.ToInt64(e.Payload![i], System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    public void Print()
    {
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        lock (_lock)
        {
            for (int g = 0; g < 3; g++)
            {
                if (_count[g] == 0) continue;
                Console.WriteLine(string.Format(ci, "@gc-trace gen{0}: {1} GCs, pause {2:F1} ms ({3:F2} ms each), promoted from gen0 {4:F1} MB, from gen1 {5:F1} MB",
                    g, _count[g], _pauseMs[g], _pauseMs[g] / _count[g], _promoted0[g] / 1048576.0, _promoted1[g] / 1048576.0));
            }
            if (_gen2Kinds.Length > 0) Console.WriteLine("@gc-trace gen2 type/reason:" + _gen2Kinds);
        }
    }
}
