// The code object of a Maglev-compiled function: V8's Code of kind MAGLEV
// (src/objects/code.h) with its DeoptimizationData (the translations of
// src/deoptimizer/frame-translation-builder.h, which maglev-code-generator.cc
// writes for every deopt exit).
//
// V8Sharp's translation is the list of interpreter frames to materialise
// (outermost first) and, per frame, the registers it restores; the values
// themselves are written by the code's deopt exit into the isolate's deopt
// scratch buffer in that order (V8 reads them from the optimized frame's
// stack slots and registers instead).
using V8Sharp.Deoptimizer;
using V8Sharp.Interpreter;

namespace V8Sharp.Maglev;

/// <summary>
/// The entry point of Maglev code: runs the frame <paramref name="state"/>
/// describes (built by InterpreterExecution.EnterFrame, or the interpreter's
/// frame at an OSR loop header) until it returns or deoptimizes.
/// </summary>
public delegate JSValue MaglevCodeEntry(Isolate isolate, ref InterpreterState state);

// The direct call entries of Maglev code (MaglevCalls, "Direct calls"): the
// callee closure, the call's argument count, the receiver and one value per
// formal parameter (undefined for the missing ones). Bound to their code.
public delegate JSValue MaglevFastCall0(Isolate isolate, JSFunction function, int argc, JSValue receiver);
public delegate JSValue MaglevFastCall1(Isolate isolate, JSFunction function, int argc, JSValue receiver, JSValue a0);
public delegate JSValue MaglevFastCall2(Isolate isolate, JSFunction function, int argc, JSValue receiver, JSValue a0, JSValue a1);
public delegate JSValue MaglevFastCall3(Isolate isolate, JSFunction function, int argc, JSValue receiver, JSValue a0, JSValue a1,
    JSValue a2);
public delegate JSValue MaglevFastCall4(Isolate isolate, JSFunction function, int argc, JSValue receiver, JSValue a0, JSValue a1,
    JSValue a2, JSValue a3);
public delegate JSValue MaglevFastCall5(Isolate isolate, JSFunction function, int argc, JSValue receiver, JSValue a0, JSValue a1,
    JSValue a2, JSValue a3, JSValue a4);
public delegate JSValue MaglevFastCall6(Isolate isolate, JSFunction function, int argc, JSValue receiver, JSValue a0, JSValue a1,
    JSValue a2, JSValue a3, JSValue a4, JSValue a5);

/// <summary>
/// Thrown and caught inside one Maglev method by its deopt exits, which
/// end in a throw so that RyuJIT treats them as cold (MaglevCodeGenerator.
/// EmitDeoptExits); it never leaves the method.
/// </summary>
public sealed class MaglevDeoptUnwind : Exception
{
}

/// <summary>The kinds of direct call entries (architecture.md section 9.2).</summary>
public enum MaglevDirectEntryKind
{
    /// <summary>No direct entry (OSR code, too many parameters, resumable functions).</summary>
    None,
    /// <summary>Builds the callee's interpreter frame and record.</summary>
    Frameful,
    /// <summary>Leaf code: no frame and no record.</summary>
    Frameless,
    /// <summary>A lazy frame record pointing at a MaglevActivation; the interpreter frame is built at a deopt.</summary>
    LazyFrame,
}

public static class MaglevFastCalls
{
    /// <summary>The most formal parameters a direct call entry takes.</summary>
    public const int kMaxArity = 6;

    public static readonly Type[] DelegateTypes =
    [
        typeof(MaglevFastCall0), typeof(MaglevFastCall1), typeof(MaglevFastCall2), typeof(MaglevFastCall3),
        typeof(MaglevFastCall4), typeof(MaglevFastCall5), typeof(MaglevFastCall6),
    ];

    /// <summary>
    /// The call entry of a function without optimized code, by arity: the Call
    /// builtin with the arguments that were passed (FeedbackVector.CallEntry).
    /// </summary>
    public static readonly Delegate[] GenericEntries =
    [
        new MaglevFastCall0(static (isolate, f, argc, r) => Generic(isolate, f, argc, r, default, default, default, default, default, default)),
        new MaglevFastCall1(static (isolate, f, argc, r, a0) => Generic(isolate, f, argc, r, a0, default, default, default, default, default)),
        new MaglevFastCall2(static (isolate, f, argc, r, a0, a1) => Generic(isolate, f, argc, r, a0, a1, default, default, default, default)),
        new MaglevFastCall3(static (isolate, f, argc, r, a0, a1, a2) => Generic(isolate, f, argc, r, a0, a1, a2, default, default, default)),
        new MaglevFastCall4(static (isolate, f, argc, r, a0, a1, a2, a3) => Generic(isolate, f, argc, r, a0, a1, a2, a3, default, default)),
        new MaglevFastCall5(static (isolate, f, argc, r, a0, a1, a2, a3, a4) => Generic(isolate, f, argc, r, a0, a1, a2, a3, a4, default)),
        new MaglevFastCall6(Generic),
    ];

    /// <summary>
    /// Whether a function can be called without the arguments beyond its
    /// formal parameters: its code does not read them, and it is not a sloppy
    /// normal function, whose f.arguments does
    /// (Builtins.FunctionPrototypeLegacyArgumentsGetter). Deviation: V8 always
    /// pushes every argument, which costs it one store each.
    /// </summary>
    public static bool IgnoresExtraArguments(SharedFunctionInfo shared, BytecodeArray bytecode) =>
        !(shared.Kind == FunctionKind.NormalFunction && shared.LanguageMode == LanguageMode.Sloppy) &&
        !MaglevCodeGenerator.ReadsActualArguments(bytecode);

    /// <summary>The generic entry with the arity of <paramref name="entry"/>.</summary>
    public static Delegate GenericEntryLike(Delegate entry) => GenericEntries[Array.IndexOf(DelegateTypes, entry.GetType())];

    static JSValue Generic(Isolate isolate, JSFunction function, int argc, JSValue receiver, JSValue a0, JSValue a1, JSValue a2, JSValue a3,
        JSValue a4, JSValue a5)
    {
        const int mode = (int)ConvertReceiverMode.Any;
        return argc switch
        {
            0 => MaglevCalls.CallWithValues0(isolate, function, receiver, mode),
            1 => MaglevCalls.CallWithValues1(isolate, function, receiver, a0, mode),
            2 => MaglevCalls.CallWithValues2(isolate, function, receiver, a0, a1, mode),
            3 => MaglevCalls.CallWithValues3(isolate, function, receiver, a0, a1, a2, mode),
            _ => MaglevCalls.CallValuesN(isolate, function, receiver, argc, a0, a1, a2, a3, a4, a5, mode),
        };
    }
}

/// <summary>A frame of a deopt translation.</summary>
public sealed class DeoptFrameData
{
    /// <summary>The inlining depth: the frame record is the optimized frame's + this.</summary>
    public int InliningDepth;
    /// <summary>Inlined frames: the call's argument count and kind (for pushing the frame at a deopt).</summary>
    public int Argc;
    public bool IsConstruct;
    /// <summary>An inlined frame's function; null when the closure is a run-time value spilled at <see cref="ClosureScratchSlot"/>, and for the optimized function's own frame, which holds its closure.</summary>
    public JSFunction? Function;
    /// <summary>The scratch slot of the closure of an inlined closure of a feedback cell, or -1.</summary>
    public int ClosureScratchSlot = -1;
    public SharedFunctionInfo Shared = null!;
    public BytecodeArray Bytecode = null!;
    public FeedbackVector? FeedbackVector;
    /// <summary>The offset of the bytecode (its prefix included) the frame is at.</summary>
    public int BytecodeOffset;
    /// <summary>The offset of the next bytecode (where a frame at a call continues).</summary>
    public int NextOffset;
    /// <summary>The registers restored from the scratch buffer (Register.Index; the context and accumulator by their special registers).</summary>
    public Register[] Registers = [];
    /// <summary>Values the Deoptimizer creates (elided arguments objects), by register position; null if none.</summary>
    public ArgumentsObjectKind[]? Materialize;
    /// <summary>
    /// The captured objects (elided allocations) the registers hold, by
    /// register position: an index into DeoptPoint.CapturedObjects, or -1;
    /// null if none.
    /// </summary>
    public int[]? Captured;
    /// <summary>The translation's literals (constant values), by register position (where IsConstant); null if none.</summary>
    public JSValue[]? Constants;
    public bool[]? IsConstant;
    /// <summary>
    /// The scratch buffer index of each register's value (-1 for literals and
    /// materialized objects). Every value of a code has its own slot, so deopt
    /// exits whose values overlap share the code that spills them.
    /// </summary>
    public int[] ScratchSlots = [];
}

/// <summary>
/// A captured object of a translation (BeginCapturedObject): an elided
/// allocation the Deoptimizer materializes, its in-object fields from the
/// scratch buffer or literals.
/// </summary>
public sealed class CapturedObjectData
{
    /// <summary>The map the object was allocated with (its in-object slot class).</summary>
    public Map AllocatedMap = null!;
    /// <summary>The object's map at the deopt point.</summary>
    public Map Map = null!;
    /// <summary>The scratch index of each field's value, or -1 for a literal.</summary>
    public int[] FieldSlots = [];
    /// <summary>The literal of each field whose FieldSlots entry is -1.</summary>
    public JSValue[] FieldConstants = [];
    /// <summary>The captured object (index in the point's) each field holds, or -1; null if none.</summary>
    public int[]? FieldCaptured;
}

/// <summary>A deopt exit (DeoptimizationData entry: kind, reason, translation).</summary>
public sealed class DeoptPoint
{
    /// <summary>The objects the deopt materializes (elided allocations), or null.</summary>
    public CapturedObjectData[]? CapturedObjects;
    public DeoptimizeKind Kind;
    public DeoptimizeReason Reason;
    /// <summary>The frames, outermost first; the last is the frame execution continues in.</summary>
    public DeoptFrameData[] Frames = [];
    /// <summary>Lazy deopts: where the result of the call goes in the top frame.</summary>
    public Register ResultLocation = Register.VirtualAccumulator();
    /// <summary>Lazy deopts: the scratch index of the result, or -1 (the call wrote its outputs to the frame itself).</summary>
    public int ResultScratchIndex = -1;
    /// <summary>The number of times this exit was taken.</summary>
    public int Count;
}

/// <summary>Code of kind MAGLEV.</summary>
public sealed class MaglevCode
{
    public MaglevCode(JSFunction function, FeedbackVector feedbackVector, int osrOffset)
    {
        Function = function;
        SharedFunctionInfo = function.Shared;
        FeedbackVector = feedbackVector;
        OsrOffset = osrOffset;
    }

    public JSFunction Function { get; }
    public SharedFunctionInfo SharedFunctionInfo { get; }
    public FeedbackVector FeedbackVector { get; }
    /// <summary>The JumpLoop offset an OSR code is entered at, or -1.</summary>
    public int OsrOffset { get; }
    /// <summary>The loop header OSR code continues at (the interpreter's pc at the OSR entry).</summary>
    public int OsrEntryPoint { get; internal set; } = -1;

    public static CodeKind Kind => CodeKind.MAGLEV;

    public MaglevCodeEntry Entry { get; internal set; } = null!;

    // The entry for a pushed interpreter frame is a second method beside a
    // lazy or frameless direct entry, and only calls with more arguments than
    // parameters use it. A concurrent compile does not generate it: when such
    // calls come, the function is compiled again with both entries (V8Sharp
    // only: V8's code has one body for all calls), and they run the function's
    // lower tier until then. Entry is null unless FrameEntry is kReady.
    internal enum FrameEntryState { kReady, kDeferred, kRequested }
    internal volatile FrameEntryState FrameEntry;
    int _frameEntryCalls;
    const int kFrameEntryCallsForCompile = 16;

    /// <summary>Whether <see cref="Entry"/> can run now (for a call about to push a frame for it).</summary>
    internal bool IsFrameEntryReady(Isolate isolate) => FrameEntry == FrameEntryState.kReady || RequestFrameEntry(isolate);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    bool RequestFrameEntry(Isolate isolate)
    {
        if (FrameEntry == FrameEntryState.kDeferred && ++_frameEntryCalls >= kFrameEntryCallsForCompile)
        {
            _frameEntryCalls = 0;
            if (Maglev.MaglevCompiler.CompileFrameEntry(isolate, this)) FrameEntry = FrameEntryState.kRequested;
        }
        return false;
    }

    /// <summary>
    /// The direct call entry (a MaglevFastCall delegate of the function's
    /// formal parameter count), or null (OSR code, too many parameters).
    /// </summary>
    public Delegate? FastCall;
    /// <summary>The formal parameter count of <see cref="FastCall"/> (-1 without one).</summary>
    public int FastCallArity = -1;
    /// <summary>
    /// The most arguments a call through <see cref="FastCall"/> may pass:
    /// FastCallArity, or any number when nothing can observe the extra ones
    /// (<see cref="MaglevFastCalls.IgnoresExtraArguments"/>). The entry gets
    /// at most FastCallArity of them (<see cref="PassedArgc"/>).
    /// </summary>
    public int MaxFastArgc = -1;

    /// <summary>The argument count (a construct's sign bit kept) the direct entry gets for a call with <paramref name="argc"/> arguments.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int PassedArgc(int argc) =>
        (argc & int.MaxValue) > FastCallArity ? FastCallArity | (argc & int.MinValue) : argc;

    /// <summary>How <see cref="FastCall"/> builds the callee's frame (MaglevCodeGenerator).</summary>
    public MaglevDirectEntryKind DirectEntryKind { get; internal set; }

    /// <summary>Code::marked_for_deoptimization: activations deoptimize lazily when control returns to them.</summary>
    public bool MarkedForDeoptimization;

#if V8SHARP_NATIVE_HEAP
    /// <summary>The machine code over the native heap (src/V8Sharp.Native/Machine).</summary>
    public object? Machine;
    public static Action<MaglevCode>? Invalidated;
#endif

    /// <summary>The closure and its context are constants of the code (Code::is_context_specialized).</summary>
    public bool SpecializedToFunctionContext { get; internal set; }

    public DeoptPoint[] DeoptPoints { get; internal set; } = [];
    /// <summary>The code was generated and jitted on the background compile thread.</summary>
    public bool CompiledConcurrently { get; internal set; }

    /// <summary>Why the concurrent job could not generate the code (a bailout of the code generator), or null.</summary>
    public string? FailureReason { get; internal set; }
    /// <summary>The background job's time (IL generation and RyuJIT), for --trace-opt.</summary>
    public double BackgroundMs { get; internal set; }
    /// <summary>The call feedback slots eager deopts disallow speculation for (EagerDeoptInfo.FeedbackToUpdate).</summary>
    public (FeedbackVector Vector, int Slot)[] SpeculationFeedback { get; internal set; } = [];
    public int MaxScratchSize { get; internal set; }

    /// <summary>The dependencies registered for the code (CompilationDependencies).</summary>
    public CompilationDependency[] Dependencies { get; internal set; } = [];
    /// <summary>The instance size predictions of the code's inlined allocations (checked at commit).</summary>
    public (Map Map, int InObjectProperties)[] InstanceSizePredictions { get; internal set; } = [];

    /// <summary>The region methods of code split for RyuJIT's limits (MaglevCodeGenerator.Regions.cs), or null.</summary>
    public System.Reflection.MethodInfo[]? RegionMethods { get; internal set; }

    /// <summary>The native code (MaglevNativeCodeGenerator), or null for IL code.</summary>
    internal MaglevNativeCode? Native;
    public bool IsNative => Native is not null;
    public int NativeCodeSize => Native?.CodeSize ?? 0;

    public int ILSize { get; internal set; }
    /// <summary>What RyuJIT's optimization limits count (MaglevILEmitter), for --trace-opt-verbose.</summary>
    public (int Instructions, int BlockBoundaries, int LocalReferences, int Locals) ILCounts { get; internal set; }
    public int NodeCount { get; internal set; }
    public int InlinedFunctionCount { get; internal set; }

    public override string ToString() => $"<MaglevCode {MaglevCompiler.DebugName(SharedFunctionInfo)}{(OsrOffset >= 0 ? " OSR@" + OsrOffset : "")}{(IsNative ? " native" : "")}>";
}

#if V8SHARP_NATIVE_HEAP
/// <summary>Set by the machine code backend when the process starts: no static initializer may run then, as it would allocate on a thread without JavaScript.</summary>
public static class MachineHooks
{
    /// <summary>A vector got or lost its optimized code.</summary>
    public static Action<FeedbackVector, MaglevCode?>? CodeChanged;
    /// <summary>The end of the register stack as machine code has it, or 0 if none runs.</summary>
    public static Func<Isolate, int>? RegisterTop;
    /// <summary>
    /// A load that machine code may repeat by itself for the name and the map: the value in this storage index,
    /// or, if it is negative, what it says of the value given, until <see cref="LoadsChanged"/>.
    /// </summary>
    public static Action<Isolate, Name, Map, int, JSValue>? CacheLoad;
    /// <summary>
    /// The same for a store to a field: what it holds (0 anything, 1 Smis, 2 objects that are no numbers, or objects with
    /// the first map) and the map that the object has afterwards, if it is another.
    /// </summary>
    public static Action<Isolate, Name, Map, int, int, Map?, Map?>? CacheStore;
    /// <summary>
    /// The value is the property's; that of objects whose own dictionary does not have it; what calling it returns; what
    /// calling the getter of this pair returns. (Objects with a dictionary and no value: only if the dictionary has it.)
    /// </summary>
    public const int kConstant = -1, kUnlessInDictionary = -2, kGetter = -3, kAccessorPair = -4;
    public static Action? LoadsChanged;
    /// <summary>The isolate will not run again: its code and what that holds can go.</summary>
    public static Action<Isolate>? IsolateDeinit;
    /// <summary>RegExp.prototype.test of an unmodified regexp ran here; machine code may do it the next time.</summary>
    public static Action<Isolate, JSRegExp>? RegExpTested;
    /// <summary>Compiles the functions of a new WebAssembly instance to machine code when they are first called: the module, its bytes, and whether it was asm.js.</summary>
    public static Action<Wasm.WasmEngine, Wacs.Core.Runtime.Types.ModuleInstance, byte[], bool>? AttachWasm;
}
#endif
