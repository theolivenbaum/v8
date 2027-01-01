// V8Sharp.NativeHeap [--jit] [--stress N] [--nursery MB] [--runs N] [--terminate MS] file.js: runs the file, then its run() function.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using V8Sharp.Common;

namespace V8Sharp.NativeHeap;

static unsafe class Program
{
    static int Main(string[] args)
    {
        int result = 0;
        var t = new Thread(() => result = Start(args), 64 << 20);
        t.Start(); t.Join();
        return result;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Start(string[] args) { ulong marker = 0; return Run(args, (byte*)(&marker + 1)); }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Run(string[] args, byte* stackBase)
    {
        int Option(string name, int fallback) => Array.IndexOf(args, name) is >= 0 and var i ? int.Parse(args[i + 1]) : fallback;
        int runs = Option("--runs", 50);
        Isolate isolate = Isolate.New(new FlagList());
        using var scope = isolate.Enter();
        FunctionInfo.Isolate = isolate;
        Heap.Init(Option("--nursery", 16), stackBase);
        Runtime.Init();
        Jit.Init();
        Jit.Trace = args.Contains("--trace");
        Jit.Enabled = args.Contains("--jit");
        Heap.Stress = Option("--stress", 0);
        Heap.StressMajor = args.Contains("--major");
        string file = args[^1];
#if COUNT
        if (Option("--watch", 0) is > 0 and var seconds) Interpreter.Watch(seconds);
#endif
        var script = V8Sharp.Codegen.Compiler.CompileScript(isolate, isolate.Factory.NewStringFromUtf16(File.ReadAllText(file)), isolate.Factory.NewStringFromUtf16(file));
        if (args.Contains("--census")) { Census(FunctionInfo.For(script.Shared)); return 0; }
        uint* r = Heap.JsStackTop;
        Heap.JsStackTop += 2;
        r[0] = JSObj.NewFunction(FunctionInfo.For(script.Shared), Odd.Undefined, Map.Function);
        r[1] = Odd.Undefined;
        Runtime.Call(r[0], r + 1, 1);
        uint name = Str.Intern("run");
        r[0] = Runtime.Globals.ContainsKey(name) ? Runtime.LoadGlobal(name) : Runtime.GetNamed(Runtime.LoadGlobal(Str.Intern("globalThis")), name);
        if (Option("--terminate", 0) is > 0 and var ms)
        {
            using var timer = new Timer(static _ => Runtime.RequestTermination(), null, ms, Timeout.Infinite);
            long begin = Stopwatch.GetTimestamp();
            try { Runtime.Call(r[0], r + 1, 1); Console.WriteLine("WRONG: it ended"); return 1; }
            catch (OperationCanceledException) { Console.WriteLine($"{Path.GetFileName(file)}: terminated after {Stopwatch.GetElapsedTime(begin).TotalMilliseconds:f0} ms, compiles {Jit.Compiles}"); return 0; }
        }
        var times = new List<double>();
        string? first = null;
        for (int i = 0; i < runs; i++)
        {
#if COUNT
            if (i == runs - 1) { Array.Clear(Jit.Counts); Jit.Entries.Clear(); }
#endif
            long start = Stopwatch.GetTimestamp();
            uint v = Runtime.Call(r[0], r + 1, 1);
            times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            string s = Runtime.Describe(v);
            first ??= s;
            if (s != first) { Console.WriteLine($"WRONG: run {i} gave {s}, the first {first}"); return 1; }
            if (Heap.Stress > 0) Heap.Verify();
        }
        var warm = times.Skip(times.Count / 2).Order().ToList();
        Console.WriteLine(FormattableString.Invariant($"{Path.GetFileName(file)}: {first}  median {warm[warm.Count / 2]:f3} ms, first {times[0]:f1} ms, scavenges {Heap.Scavenges}, majors {Heap.Majors}, pinned {Heap.PinnedObjects}, gc {Heap.GcMs / runs:f2} ms/run, compiles {Jit.Compiles}, deopts {Jit.Deopts}, lazy {Jit.LazyDeopts}"));
#if COUNT
        for (int i = 0; i < Jit.Counts.Length; i++) if (Jit.Counts[i] > 0) Console.WriteLine($"  {(Helpers)i,-14} {Jit.Counts[i]}");
        foreach (var (k, v) in Jit.Entries.OrderByDescending(static e => e.Value)) Console.WriteLine($"  call {k}: {v}");
        foreach (FunctionInfo f in FunctionInfo.All) if (f.DontOptimize) Console.WriteLine($"  never compiled: {f.Id}");
#endif
        return 0;
    }

    /// <summary>The bytecodes and runtime functions of a script, without running it.</summary>
    static void Census(FunctionInfo script)
    {
        var counts = new SortedDictionary<string, int>();
        var seen = new HashSet<FunctionInfo>();
        void Visit(FunctionInfo f)
        {
            if (!seen.Add(f)) return;
            f.Prepare();
            foreach (Insn n in f.Code)
            {
                string key = n.Op is V8Sharp.Interpreter.Bytecode.CallRuntime or V8Sharp.Interpreter.Bytecode.InvokeIntrinsic ? n.Op + ":" + (V8Sharp.Runtime.FunctionId)n.A : n.Op.ToString();
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
            foreach (object? c in f.Constants) if (c is V8Sharp.Objects.SharedFunctionInfo s) Visit(FunctionInfo.For(s)); else if (c is V8Sharp.Objects.FixedArray a) for (int i = 0; i < a.Length; i++) if (a.Get(i)._obj is V8Sharp.Objects.SharedFunctionInfo t) Visit(FunctionInfo.For(t));
        }
        Visit(script);
        Console.WriteLine($"{seen.Count} functions; " + string.Join(" ", counts.Select(static c => c.Key + "=" + c.Value)));
    }
}
