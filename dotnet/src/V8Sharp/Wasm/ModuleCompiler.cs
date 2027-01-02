// Port of the compilation policy of src/wasm/module-compiler.cc and
// src/wasm/function-compiler.cc: when functions are compiled (lazily on the
// first call, V8's --wasm-lazy-compilation, or all at instantiation) and with
// what (WasmCompilationUnit::ExecuteCompilation).
//
// V8 compiles with Liftoff first and tiers hot functions up to TurboFan.
// V8Sharp has one compiler, the Liftoff port in Baseline/, whose IL RyuJIT
// compiles with full optimization (RyuJIT is V8Sharp's optimizing tier for
// wasm; deviations.md). --liftoff, --no-liftoff and --wasm-tier-up all select
// it; --wasm-jitless (implied by --jitless) keeps every function in the
// interpreter, V8's DrumBrake analogue.
using System.Runtime.CompilerServices;
using V8Sharp.Wasm.Baseline;
using Wacs.Core.Runtime.Types;

namespace V8Sharp.Wasm;

internal sealed class WasmModuleCompiler
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("V8SHARP_TRACE_WASM_COMPILE") == "1";

    /// <summary>V8SHARP_WASM_COMPILE_LOG=file: appends one line per compiled or declined function (coverage statistics).</summary>
    static readonly string? s_log = Environment.GetEnvironmentVariable("V8SHARP_WASM_COMPILE_LOG");
    static readonly object s_logLock = new();
    static readonly bool s_disabled = Environment.GetEnvironmentVariable("V8SHARP_WASM_INTERPRETER") == "1";

    /// <summary>
    /// V8SHARP_WASM_INTERPRET_FUNCTIONS=1,3: function indices the compiler
    /// leaves to the interpreter (to test mixed compiled and interpreted code).
    /// </summary>
    static readonly HashSet<int> s_interpreted = ParseIndices(Environment.GetEnvironmentVariable("V8SHARP_WASM_INTERPRET_FUNCTIONS"));

    static HashSet<int> ParseIndices(string? list)
    {
        var set = new HashSet<int>();
        if (list is null) return set;
        foreach (string s in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int i)) set.Add(i);
        }
        return set;
    }

    readonly WasmEngine _engine;

    // Compile-ahead: a function being compiled compiles the functions it
    // calls directly first, so that its calls to them are direct IL calls.
    // Bounded per first call so that one call does not compile a whole module.
    const int kMaxCompileAheadDepth = 4;
    const int kMaxCompileAheadFunctions = 64;
    [ThreadStatic] static int t_compileDepth;
    [ThreadStatic] static int t_compiledAhead;

    /// <summary>Whether a callee of the function being compiled may be compiled ahead of its first call.</summary>
    internal static bool MayCompileAhead() =>
        t_compileDepth <= kMaxCompileAheadDepth && t_compiledAhead < kMaxCompileAheadFunctions;

    internal static void CountCompileAhead() => t_compiledAhead++;

    WasmModuleCompiler(WasmEngine engine) => _engine = engine;

    /// <summary>
    /// Whether the isolate compiles wasm (V8: not --wasm-jitless). This compiler makes IL, which a program compiled
    /// ahead of time can't; there the native engine compiles wasm to machine code itself (src/V8Sharp.Native/Machine/Wasm).
    /// </summary>
    public static bool IsEnabled(Isolate isolate) =>
        !s_disabled && (RuntimeFeature.IsDynamicCodeSupported || ToMachineCode) && !isolate.Flags.wasm_jitless && !isolate.Flags.jitless;

    /// <summary>Whether wasm becomes machine code directly (V8SHARP_WASM_MACHINE=1: also where IL could be made).</summary>
#if V8SHARP_NATIVE_HEAP
    public static bool ToMachineCode { get; } = Maglev.MachineHooks.AttachWasm is not null &&
        (!RuntimeFeature.IsDynamicCodeSupported || Environment.GetEnvironmentVariable("V8SHARP_WASM_MACHINE") == "1");
#else
    public const bool ToMachineCode = false;
#endif

    /// <summary>
    /// Sets up compiled code for a new instance (V8: the NativeModule's code
    /// table and the instance's dispatch tables), compiling every function
    /// now unless compilation is lazy.
    /// </summary>
    public static void Attach(WasmEngine engine, WasmInstanceObject instanceObject)
    {
        Isolate isolate = engine.Isolate;
        if (!IsEnabled(isolate)) return;
        ModuleInstance module = instanceObject.Instance;
#if V8SHARP_NATIVE_HEAP
        if (ToMachineCode)
        {
            Maglev.MachineHooks.AttachWasm!(engine, module, instanceObject.ModuleObject.WireBytes, instanceObject.ModuleObject.IsAsmJs);
            return;
        }
#endif
        var data = new WasmInstanceData(engine, module, instanceObject.ModuleObject.WireBytes, new WasmModuleCompiler(engine),
            instanceObject.ModuleObject.SharedCode);
        data.AsmJs = instanceObject.ModuleObject.IsAsmJs;
        module.Compiler = data;
        // The code compiled for earlier instances of the module serves this
        // one (V8: one NativeModule per module). All of it is installed now:
        // shared code calls the shared code of its callees directly.
        data.SharedCode.InstallInto(data);
        if (!isolate.Flags.wasm_lazy_compilation)
        {
            // CompileNativeModule: every function, eagerly.
            for (int i = data.ImportedFunctionCount; i < data.Code.Length; i++)
            {
                WasmCode code = data.Code[i];
                if (code.Instance == data && code.State == WasmCodeState.Lazy) code.Compile();
            }
        }
    }

    /// <summary>
    /// WasmCompilationUnit::ExecuteFunctionCompilation: compiles one function,
    /// or returns null (the function stays in the interpreter).
    /// </summary>
    /// <summary>Whether V8SHARP_WASM_INTERPRET_FUNCTIONS keeps the function in the interpreter.</summary>
    internal static bool IsForcedInterpreted(int functionIndex) => s_interpreted.Contains(functionIndex);

    public Delegate? CompileFunction(WasmCode code, out string? bailout, bool tierUp = false)
    {
        Delegate? result;
        if (s_interpreted.Contains(code.FunctionIndex))
        {
            bailout = "V8SHARP_WASM_INTERPRET_FUNCTIONS";
            return null;
        }
        int instructions = 0, generic = 0;
        if (t_compileDepth == 0) t_compiledAhead = 0;
        t_compileDepth++;
        try
        {
            result = LiftoffCompiler.Compile(code, tierUp, out bailout, out instructions, out generic);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // A compiler failure must not change what the program does: the
            // function runs in the interpreter.
            bailout = "compiler error: " + e.GetType().Name + ": " + e.Message;
            result = null;
        }
        finally
        {
            t_compileDepth--;
        }
        if (s_log is not null)
        {
            lock (s_logLock)
            {
                File.AppendAllText(s_log, (result is null ? "bailout\t" + bailout : "compiled") + "\t" + instructions + "\t" + generic + "\n");
            }
        }
        if (s_trace)
        {
            Console.Error.WriteLine(result is null
                ? $"[wasm-compile] function #{code.FunctionIndex} bailed out: {bailout}"
                : $"[wasm-compile] function #{code.FunctionIndex} compiled{(tierUp ? " (tier-up)" : "")} ({instructions} instructions, {code.ILSize} bytes of IL, {code.InlinedCalls} calls inlined)");
        }
        return result;
    }
}
