// The interpreter's stack frames (the parts of src/execution/frames.{h,cc}
// that describe interpreted and builtin frames: InterpretedFrame,
// BuiltinExitFrame, JavaScriptStackFrameIterator and FrameSummary).
//
// A V8 interpreter frame lives on the machine stack; V8Sharp's lives on the
// isolate's register stack (architecture.md section 7). Its layout mirrors
// V8's x64 InterpreterFrameConstants so that a register operand is simply an
// offset from the frame pointer (Register index = fp-relative slot):
//
//   fp - 9 - n ... fp - 10   arguments n .. 1 (parameter registers a(n-1)..a0)
//   fp - 9                   receiver (<this>)
//   fp - 8, fp - 7           (caller fp / pc in V8; unused)
//   fp - 6                   the current context  (Register::current_context)
//   fp - 5                   the closure          (Register::function_closure)
//   fp - 4                   argc, a raw int      (Register::argument_count)
//   fp - 3                   the bytecode array   (Register::bytecode_array)
//   fp - 2                   the bytecode offset, a raw int (Register::bytecode_offset)
//   fp - 1                   the feedback vector  (Register::feedback_vector)
//   fp + 0 ...               the register file r0, r1, ...
//
// Each value is held once, in its slot. A raw int slot has no object half
// (undefined's) and the int in its payload. Besides the slots, each frame
// has a small record in Isolate.InterpreterFrames (fp, flags, the inline
// call's return offset) that the stack walker indexes; a builtin called
// from JavaScript pushes a record too (V8's builtin exit frames), so
// builtins appear in Error.stack as in V8.
using System.Runtime.CompilerServices;
using V8Sharp.Interpreter;

namespace V8Sharp
{
    /// <summary>The kinds of frames the stack walker knows.</summary>
    public enum InterpreterFrameKind : byte
    {
        /// <summary>An interpreted (bytecode) frame.</summary>
        Interpreted,
        /// <summary>A builtin called with JavaScript arguments (V8's BuiltinExitFrame / JavaScriptBuiltinContinuation).</summary>
        Builtin,
    }

    /// <summary>The bits of <see cref="InterpreterFrameRecord.Flags"/>.</summary>
    [Flags]
    public enum InterpreterFrameFlags : byte
    {
        None = 0,
        /// <summary>A builtin frame (<see cref="InterpreterFrameKind.Builtin"/>); else an interpreted frame.</summary>
        Builtin = 1,
        /// <summary>The frame was entered by [[Construct]].</summary>
        Constructor = 2,
        /// <summary>An interpreted frame that runs baseline (Sparkplug) code: V8's BaselineFrame, which has the interpreter frame's layout.</summary>
        Baseline = 4,
        /// <summary>An interpreted frame that runs Maglev code (V8's MaglevFrame).</summary>
        Maglev = 8,
        /// <summary>
        /// The frame was entered by a call from the dispatch loop of its caller
        /// without a new .NET frame (InterpreterInlineCalls); Return resumes the
        /// caller in the same loop.
        /// </summary>
        InlineCall = 16,
        /// <summary>
        /// An optimized frame whose interpreter frame is not materialized (V8's
        /// MaglevFrame: the values live in the optimized code): the record's
        /// <see cref="InterpreterFrameRecord.Activation"/> holds the closure,
        /// the bytecode offset, the receiver and the arguments
        /// (Maglev.MaglevActivation), and its register window at Fp is reserved
        /// but unwritten until a deopt materializes it (MaglevCalls.MaterializeLazyFrame).
        /// </summary>
        Lazy = 32,
        /// <summary>
        /// A <see cref="Lazy"/> frame whose code uses its register window for
        /// register-list arguments and builtin outputs (MaglevCalls.EnterLazyWindow):
        /// the window's registers are kept when a deopt materializes the frame.
        /// </summary>
        LazyWindow = 64,
#if V8SHARP_NATIVE_HEAP
        /// <summary>
        /// An entry into machine code over the native heap: the record stands for the machine frames above it
        /// (<see cref="IMachineFrames"/>), and <see cref="InterpreterFrameRecord.Activation"/> is its segment.
        /// </summary>
        Machine = 128,
#endif
    }

#if V8SHARP_NATIVE_HEAP
    /// <summary>A JavaScript frame on the machine stack.</summary>
    public struct MachineFrameInfo
    {
        public JSFunction Function;
        public JSValue Receiver;
        public int Pc, Argc;
        public bool IsConstruct;
        /// <summary>The address of the arguments (8 bytes each), or of the frame of an inlined function.</summary>
        public nint Arguments;
        public object? InlinedArguments;
    }

    /// <summary>The walker of machine frames (src/V8Sharp.Native/Machine).</summary>
    public interface IMachineFrames
    {
        int Count(nint activation);
        MachineFrameInfo Get(nint activation, int level);
        JSValue Argument(in MachineFrameInfo frame, int index);
    }
#endif

    /// <summary>
    /// A frame record: what the stack walker needs besides the frame's fixed
    /// slots. An interpreted frame keeps its function, context, bytecode
    /// array, bytecode offset, argument count and feedback vector in the
    /// fixed slots of its register stack window (V8's interpreter frame;
    /// InterpreterRuntime.Frame*), each held once; the record has the frame
    /// pointer, the flags and the inline-call return state. A builtin frame
    /// has no register window and keeps its function and receiver here.
    /// </summary>
    public struct InterpreterFrameRecord
    {
        /// <summary>The frame pointer (index into the register stack) of an interpreted frame.</summary>
        public int Fp;
        /// <summary>The caller's bytecode offset to resume at when the frame above (entered inline) returns.</summary>
        public int ReturnPc;
        /// <summary>An inline frame: the register stack top before its arguments were pushed.</summary>
        public int RegisterStart;
        public InterpreterFrameFlags Flags;
        /// <summary>The function of a builtin frame (interpreted frames keep theirs at fp - 5).</summary>
        public JSFunction? BuiltinFunction;
        /// <summary>The receiver of a builtin frame (interpreted frames keep it at fp - 9).</summary>
        public JSValue BuiltinReceiver;
        /// <summary>
        /// A lazy optimized frame (<see cref="InterpreterFrameFlags.Lazy"/>): the
        /// address of its Maglev.MaglevActivation on the .NET stack.
        /// </summary>
        public nint Activation;

        /// <summary>An optimized frame without its interpreter frame (<see cref="InterpreterFrameFlags.Lazy"/>).</summary>
        public readonly bool IsLazy => (Flags & InterpreterFrameFlags.Lazy) != 0;

#if V8SHARP_NATIVE_HEAP
        public static IMachineFrames? MachineFrames;
        public readonly bool IsMachine => (Flags & InterpreterFrameFlags.Machine) != 0;
        /// <summary>A machine frame of this record: level 0 is the outermost.</summary>
        public readonly MachineFrameInfo MachineFrame(int level) => MachineFrames!.Get(Activation, level);
#endif

        public InterpreterFrameKind Kind
        {
            readonly get => (Flags & InterpreterFrameFlags.Builtin) != 0 ? InterpreterFrameKind.Builtin : InterpreterFrameKind.Interpreted;
            set => Set(InterpreterFrameFlags.Builtin, value == InterpreterFrameKind.Builtin);
        }

        /// <summary>The frame was entered by [[Construct]].</summary>
        public bool IsConstructor
        {
            readonly get => (Flags & InterpreterFrameFlags.Constructor) != 0;
            set => Set(InterpreterFrameFlags.Constructor, value);
        }

        /// <summary>An interpreted frame that runs baseline (Sparkplug) code.</summary>
        public bool IsBaseline
        {
            readonly get => (Flags & InterpreterFrameFlags.Baseline) != 0;
            set => Set(InterpreterFrameFlags.Baseline, value);
        }

        /// <summary>An interpreted frame that runs Maglev code.</summary>
        public bool IsMaglev
        {
            readonly get => (Flags & InterpreterFrameFlags.Maglev) != 0;
            set => Set(InterpreterFrameFlags.Maglev, value);
        }

        /// <summary>The frame was entered inline from its caller's dispatch loop.</summary>
        public bool InlineCall
        {
            readonly get => (Flags & InterpreterFrameFlags.InlineCall) != 0;
            set => Set(InterpreterFrameFlags.InlineCall, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Set(InterpreterFrameFlags flag, bool value) => Flags = value ? Flags | flag : Flags & ~flag;

        /// <summary>The frame's function: the closure slot of an interpreted frame, the record's of a builtin frame.</summary>
        public readonly JSFunction GetFunction(Isolate isolate) =>
#if V8SHARP_NATIVE_HEAP
            IsMachine ? MachineFrame(0).Function :
#endif
            (Flags & (InterpreterFrameFlags.Builtin | InterpreterFrameFlags.Lazy)) == 0 ? InterpreterRuntime.FrameFunction(isolate, Fp)
            : (Flags & InterpreterFrameFlags.Builtin) != 0 ? BuiltinFunction!
            : Maglev.MaglevActivation.At(Activation).Function;

        /// <summary>The bytecode of an interpreted frame (its bytecode array slot).</summary>
        public readonly BytecodeArray GetBytecode(Isolate isolate) =>
#if V8SHARP_NATIVE_HEAP
            IsMachine ? (BytecodeArray)MachineFrame(0).Function.Shared.FunctionData! :
#endif
            (Flags & InterpreterFrameFlags.Lazy) != 0
                ? (BytecodeArray)Maglev.MaglevActivation.At(Activation).Function.Shared.FunctionData!
                : InterpreterRuntime.FrameBytecode(isolate, Fp);

        /// <summary>The current bytecode offset of an interpreted frame (its bytecode offset slot); 0 for a builtin frame.</summary>
        public readonly int GetPc(Isolate isolate) =>
#if V8SHARP_NATIVE_HEAP
            IsMachine ? MachineFrame(0).Pc :
#endif
            (Flags & (InterpreterFrameFlags.Builtin | InterpreterFrameFlags.Lazy)) == 0 ? InterpreterRuntime.FramePc(isolate, Fp)
            : (Flags & InterpreterFrameFlags.Builtin) != 0 ? 0
            : isolate.MaglevInlinedSites.OuterPc(Maglev.MaglevActivation.At(Activation).Pc);

        /// <summary>The number of functions inlined at the current offset that have no frame record (MaglevInlinedSites).</summary>
        public readonly int InlinedDepth(Isolate isolate) =>
#if V8SHARP_NATIVE_HEAP
            IsMachine ? MachineFrames!.Count(Activation) - 1 :          // (-1: an entry whose frames have returned)
#endif
            (Flags & InterpreterFrameFlags.Lazy) != 0 && Maglev.MaglevActivation.At(Activation).Pc is < 0 and int site
                ? isolate.MaglevInlinedSites.At(site).Pcs.Length - 1
                : 0;

        /// <summary>The activation of the function inlined at <paramref name="level"/> (1 is inlined into this frame's function).</summary>
        public readonly nint InlinedActivation(int level)
        {
            nint activation = Activation;
            for (; level > 0; level--) activation = Maglev.MaglevActivation.At(activation).Inner;
            return activation;
        }

        /// <summary>The actual argument count of an interpreted frame (its argument count slot).</summary>
        public readonly int GetArgc(Isolate isolate) =>
#if V8SHARP_NATIVE_HEAP
            IsMachine ? MachineFrame(0).Argc :
#endif
            (Flags & InterpreterFrameFlags.Lazy) != 0 ? Maglev.MaglevActivation.At(Activation).Argc : InterpreterRuntime.FrameArgc(isolate, Fp);

        /// <summary>The receiver of an interpreted frame (its receiver slot, or a lazy frame's activation).</summary>
        public readonly JSValue GetReceiver(Isolate isolate) =>
#if V8SHARP_NATIVE_HEAP
            IsMachine ? MachineFrame(0).Receiver :
#endif
            (Flags & InterpreterFrameFlags.Lazy) != 0
                ? Maglev.MaglevActivation.At(Activation).Receiver
                : isolate.RegisterStack[Fp + InterpreterRuntime.kReceiverOffset];
    }

    public sealed partial class Isolate
    {
        /// <summary>The maximum number of nested JavaScript frames before V8's stack overflow RangeError.</summary>
        public const int kMaxInterpreterFrames = 1 << 16;

        // Pinned (the pinned object heap) like the register stack: see Isolate.RegisterStack.
        readonly InterpreterFrameRecord[] _interpreterFrames =
            GC.AllocateArray<InterpreterFrameRecord>(kMaxInterpreterFrames, pinned: true);

        /// <summary>The frame records of the live frames; index 0 is the outermost.</summary>
        public InterpreterFrameRecord[] InterpreterFrames
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _interpreterFrames;
        }

        /// <summary>The number of live frame records.</summary>
        public int InterpreterFrameDepth;

        /// <summary>
        /// Isolate::pending_message: the message object of the exception being
        /// handled, saved and restored by try/finally (SetPendingMessage).
        /// The hole means "no message".
        /// </summary>
        public JSValue PendingMessage = JSValue.TheHole;

        /// <summary>The interpreter's per-isolate state (interrupt budgets, caches).</summary>
        public InterpreterIsolateData? InterpreterData;

        partial void InitializeInterpreter();

        /// <summary>Pushes a frame record; throws V8's stack overflow RangeError when too deep.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ref InterpreterFrameRecord PushFrame()
        {
            int depth = InterpreterFrameDepth;
            InterpreterFrameRecord[] frames = InterpreterFrames;
            if ((uint)depth >= (uint)frames.Length) StackOverflow();
            InterpreterFrameDepth = depth + 1;
            return ref frames[depth];
        }

        /// <summary>Pops frame records down to <paramref name="depth"/>, clearing them for the GC.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void PopFramesTo(int depth)
        {
            InterpreterFrameRecord[] frames = _interpreterFrames;
            for (int i = InterpreterFrameDepth - 1; i >= depth; i--) frames[i] = default;
            InterpreterFrameDepth = depth;
        }

        /// <summary>
        /// Clears the records above the live frames and the register stack
        /// above its top. Popped inline frames leave their slots (the closure,
        /// bytecode, feedback vector ...) above the stack top (deviations.md,
        /// Interpreter), which would keep a dead closure reachable across an
        /// explicit collection (gc(), WeakRef tests); CollectGarbage drops them.
        /// </summary>
        internal void ClearStaleFrameRecords()
        {
            InterpreterFrameRecord[] frames = _interpreterFrames;
            // Popped records need not be contiguous (PopFramesTo clears its
            // records), so clear the whole tail; this runs only on explicit GCs.
            frames.AsSpan(InterpreterFrameDepth).Clear();
            // The same for the values popped inline frames left above the stack top.
            int top = RegisterStackTop;
            if (RegisterStackDirtyEnd > top)
            {
                RegisterStack.AsSpan(top, RegisterStackDirtyEnd - top).Clear();
                RegisterStackDirtyEnd = top;
            }
        }
    }
}

namespace V8Sharp.Interpreter
{
    /// <summary>Per-isolate interpreter state.</summary>
    public sealed class InterpreterIsolateData
    {
    }

    /// <summary>
    /// The stack walker over interpreter frames (V8's JavaScriptStackFrameIterator
    /// + FrameSummary), registered as <see cref="Isolate.Frames"/>.
    /// </summary>
    public sealed class InterpreterFrames(Isolate isolate) : IJavaScriptFrames
    {
        // The last frame found, for walks (index, index + 1, ...).
        int _lastDepth = -1, _lastIndex, _lastRecord, _lastLevel;

        /// <summary>
        /// The frame <paramref name="index"/> counted from the top (0 is the
        /// innermost): its record, and the inlining level in it of a function
        /// inlined without a record (0 for the record's own frame).
        /// </summary>
        bool TryLocate(int index, out int record, out int level)
        {
            InterpreterFrameRecord[] frames = isolate.InterpreterFrames;
            int depth = isolate.InterpreterFrameDepth;
            record = depth - 1;
            level = 0;
            if (index < 0) return false;
            int remaining = index;
            if (index > 0 && _lastDepth == depth && index == _lastIndex + 1 && _lastRecord < depth)
            {
                if (_lastLevel > 0)
                {
                    record = _lastRecord;
                    level = _lastLevel - 1;
                    return Found(record, level);
                }
                record = _lastRecord - 1;
                remaining = 0;
            }
            for (; record >= 0; record--)
            {
                int inlined = frames[record].InlinedDepth(isolate);
                if (remaining <= inlined)
                {
                    level = inlined - remaining;
                    return Found(record, level);
                }
                remaining -= inlined + 1;
            }
            return false;

            bool Found(int r, int l)
            {
                (_lastDepth, _lastIndex, _lastRecord, _lastLevel) = (depth, index, r, l);
                return true;
            }
        }

        /// <summary>Frame index <paramref name="index"/> counted from the top (0 is the innermost frame).</summary>
        public bool TryGetFrame(int index, out JavaScriptFrameSummary summary)
        {
            if (!TryLocate(index, out int i, out int level))
            {
                summary = default;
                return false;
            }
            ref InterpreterFrameRecord frame = ref isolate.InterpreterFrames[i];
            summary = level == 0 ? Summarize(isolate, ref frame) : SummarizeInlined(isolate, ref frame, level);
            return true;
        }

        public bool TryGetArguments(int index, out JSValue[] arguments)
        {
            if (!TryLocate(index, out int i, out int level))
            {
                arguments = [];
                return false;
            }
            ref InterpreterFrameRecord frame = ref isolate.InterpreterFrames[i];
            if (frame.Kind != InterpreterFrameKind.Interpreted)
            {
                arguments = [];
                return false;
            }
#if V8SHARP_NATIVE_HEAP
            if (frame.IsMachine)
            {
                MachineFrameInfo machine = frame.MachineFrame(level);
                arguments = new JSValue[machine.Argc];
                for (int k = 0; k < arguments.Length; k++) arguments[k] = InterpreterFrameRecord.MachineFrames!.Argument(machine, k);
                return true;
            }
#endif
            arguments = frame.IsLazy
                ? Maglev.MaglevActivation.GetArguments(frame.InlinedActivation(level))
                : InterpreterRuntime.GetFrameArguments(isolate, frame.Fp, frame.GetArgc(isolate));
            return true;
        }

        /// <summary>The topmost frame that is not a builtin's: its function and bytecode offset.</summary>
        internal static JSFunction? TopInterpretedFunction(Isolate isolate, out int pc)
        {
            for (int i = isolate.InterpreterFrameDepth - 1; i >= 0; i--)
            {
                ref InterpreterFrameRecord frame = ref isolate.InterpreterFrames[i];
                if (frame.Kind != InterpreterFrameKind.Interpreted) continue;
                int level = frame.InlinedDepth(isolate);
#if V8SHARP_NATIVE_HEAP
                if (level < 0) continue;
#endif
                if (level > 0)
                {
                    JavaScriptFrameSummary inlined = SummarizeInlined(isolate, ref frame, level);
                    pc = inlined.CodeOffset;
                    return inlined.Function;
                }
                pc = frame.GetPc(isolate);
                return frame.GetFunction(isolate);
            }
            pc = 0;
            return null;
        }

        static JavaScriptFrameSummary SummarizeInlined(Isolate isolate, ref InterpreterFrameRecord frame, int level)
        {
#if V8SHARP_NATIVE_HEAP
            if (frame.IsMachine) return SummarizeMachine(isolate, frame.MachineFrame(level));
#endif
            Maglev.MaglevInlinedSites.Site site = isolate.MaglevInlinedSites.At(Maglev.MaglevActivation.At(frame.Activation).Pc);
            ref Maglev.MaglevActivation a = ref Maglev.MaglevActivation.At(frame.InlinedActivation(level));
            JSFunction function = a.Function;
            int pc = site.Pcs[level];
            int position = InterpreterRuntime.SourcePositionAt(isolate, function.Shared, (BytecodeArray)function.Shared.FunctionData!, pc);
            return new JavaScriptFrameSummary(a.Receiver, function, pc, position, site.IsConstruct[level]);
        }

#if V8SHARP_NATIVE_HEAP
        static JavaScriptFrameSummary SummarizeMachine(Isolate isolate, MachineFrameInfo f) =>
            new(f.Receiver, f.Function, f.Pc,
                InterpreterRuntime.SourcePositionAt(isolate, f.Function.Shared, (BytecodeArray)f.Function.Shared.FunctionData!, f.Pc), f.IsConstruct);
#endif

        internal static JavaScriptFrameSummary Summarize(Isolate isolate, ref InterpreterFrameRecord frame)
        {
#if V8SHARP_NATIVE_HEAP
            if (frame.IsMachine) return SummarizeMachine(isolate, frame.MachineFrame(0));
#endif
            if (frame.Kind == InterpreterFrameKind.Interpreted)
            {
                JSValue receiver = frame.GetReceiver(isolate);
                BytecodeArray bytecode = frame.GetBytecode(isolate);
                JSFunction function = frame.GetFunction(isolate);
                int pc = frame.GetPc(isolate);
                int position = InterpreterRuntime.SourcePositionAt(isolate, function.Shared, bytecode, pc);
                return new JavaScriptFrameSummary(receiver, function, pc, position, frame.IsConstructor);
            }
            return new JavaScriptFrameSummary(frame.BuiltinReceiver, frame.BuiltinFunction!, 0, 0, frame.IsConstructor);
        }
    }
}
