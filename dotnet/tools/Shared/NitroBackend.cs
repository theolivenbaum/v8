using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using NitroJIT;
using V8Sharp.Codegen;

namespace V8Sharp.Tools;

/// <summary>
/// V8SHARP_JIT=nitro (or nitro-fast: Nitro.FastCompile) compiles the IL the
/// tiers emit with the NitroJIT package instead of RyuJIT; =ryujit goes through
/// the same hook, for the same statistics. At exit prints them (@jit) or, with
/// V8SHARP_JIT_LOG=file, appends them to the file. Used by the benchmark tool, the
/// test runner and, built with -p:NitroTests=true, the unit tests.
/// </summary>
static class NitroBackend
{
    static long s_ticks, s_methods, s_codeBytes, s_maxTicks;
    static readonly ConcurrentDictionary<string, int> s_fallbacks = new();

#if NITRO_TESTS
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void AttachToTests() => AttachIfRequested(print: false);
#endif

    public static void AttachIfRequested(bool print)
    {
        string? mode = Environment.GetEnvironmentVariable("V8SHARP_JIT");
        if (string.IsNullOrEmpty(mode) || EmittedCode.Compiler is not null) return;
        bool nitro = mode.StartsWith("nitro", StringComparison.Ordinal);
        if (nitro)
        {
            // NitroJIT 11.0.1.10057 does not find the runtime's JIT before the
            // runtime has compiled something, which precompiled code avoids.
            var first = new System.Reflection.Emit.DynamicMethod("StartJit", null, null);
            first.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
            first.CreateDelegate<Action>()();
        }
        if (nitro && !Nitro.IsAvailable) throw new InvalidOperationException(Nitro.UnavailableReason);
        if (mode == "nitro-fast") Nitro.FastCompile = true;
        EmittedCode.Compiler = method =>
        {
            long start = Stopwatch.GetTimestamp();
            if (nitro)
            {
                NitroCompilation result = NitroCompiler.Compile(method);
                Interlocked.Add(ref s_codeBytes, result.CodeSize);
                if (!result.CompiledByNitro) s_fallbacks.AddOrUpdate(result.FallbackReason ?? "?", 1, static (_, n) => n + 1);
            }
            else if (method is not System.Reflection.Emit.DynamicMethod) System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle);
            long ticks = Stopwatch.GetTimestamp() - start;
            Interlocked.Add(ref s_ticks, ticks);
            Interlocked.Increment(ref s_methods);
            for (long max = s_maxTicks; ticks > max && Interlocked.CompareExchange(ref s_maxTicks, ticks, max) != max; max = s_maxTicks) { }
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            var text = new System.Text.StringBuilder(FormattableString.Invariant(
                $"@jit {mode}: {s_methods} methods, {Stopwatch.GetElapsedTime(0, s_ticks).TotalMilliseconds:F0} ms, longest {Stopwatch.GetElapsedTime(0, s_maxTicks).TotalMilliseconds:F1} ms, {s_codeBytes / 1024} KB by Nitro, {s_fallbacks.Values.Sum()} fallbacks\n"));
            foreach ((string reason, int n) in s_fallbacks.OrderByDescending(static p => p.Value)) text.Append("@jit-fallback ").Append(n).Append(' ').Append(reason).Append('\n');
            if (Environment.GetEnvironmentVariable("V8SHARP_JIT_LOG") is { Length: > 0 } log) File.AppendAllText(log, text.ToString());
            else if (print) Console.Write(text);
        };
    }
}
