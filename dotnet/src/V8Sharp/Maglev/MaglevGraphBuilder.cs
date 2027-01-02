// Port of src/maglev/maglev-graph-builder.{h,cc}: builds the SSA graph of a
// function in one pass over its bytecode, using the feedback vector to
// speculate (MaglevGraphBuilder::Build, VisitSingleBytecode, the merge point
// processing, the checkpointed deopt frames, and the conversion helpers
// GetInt32 / GetFloat64 / GetTaggedValue / GetTruncatedInt32ForToNumber).
//
// This file holds the driver; the bytecode visitors are in
// MaglevGraphBuilder.Visitors.cs, property access in .PropertyAccess.cs and
// calls/inlining in .Calls.cs.
//
// Deviations (structural): bytecodes the builder does not specialise become
// CallBuiltin nodes that call the same BaselineBuiltins method the baseline
// compiler calls for that bytecode (V8 uses Generic* nodes that call the
// interpreter's builtins with feedback, which is the same thing); register
// lists those builtins read are stored into the frame first. Debug-break
// bytecodes and a few others are not supported yet: the compilation bails out
// (MaglevBailoutException) and the function stays in the lower tiers.
using System.Reflection;
using V8Sharp.Baseline;
using V8Sharp.Deoptimizer;
using V8Sharp.Interpreter;

namespace V8Sharp.Maglev;

public sealed partial class MaglevGraphBuilder
{
    readonly MaglevCompilationInfo _info;
    readonly MaglevCompilationUnit _unit;
    readonly Graph _graph;
    readonly BytecodeArrayIterator _it;
    readonly BytecodeAnalysis _analysis;
    readonly JSValue[] _constants;
    InterpreterFrameState _frame;
    BasicBlock? _currentBlock;
    readonly MergePointInterpreterFrameState?[] _mergeStates;
    // Loop headers with several forward predecessors merge them in a
    // pre-header first (V8 requires loops to be entered through the header).
    readonly MergePointInterpreterFrameState?[] _preheaderStates;
    // Loop peeling (PeelLoop): the headers of the loops whose first iteration
    // is built before the loop (loop_headers_to_peel_), cleared once peeled,
    // and the merge of the forward edges into the peeled iteration.
    readonly bool[] _peelLoop;
    readonly MergePointInterpreterFrameState?[] _peelEntryStates;
    readonly int[] _predecessorCount;
    readonly int[] _forwardPredecessorCount;
    readonly bool[] _isJumpTarget;
    readonly bool[] _loopChangesContext;

    // The frame at the start of the current bytecode (for eager deopts) and
    // its cached deopt frame (V8: latest_checkpointed_frame_).
    readonly ValueNode?[] _frameAtBytecodeStart;
    DeoptFrame? _latestCheckpointedFrame;

    // Inlining (caller_details_).
    readonly MaglevGraphBuilder? _caller;
    readonly DeoptFrame? _callerDeoptFrame;
    readonly ValueNode[]? _inlinedArguments;
    readonly ValueNode? _inlinedReceiver;
    readonly ValueNode? _inlinedClosure;
    readonly ValueNode? _inlinedContext;
    readonly ValueNode? _inlinedNewTarget;
    // Return values of an inlined function, merged into its continuation.
    readonly List<(BasicBlock Block, ValueNode Value, KnownNodeAspects Known)> _inlinedReturns = [];

    // The try blocks around the current bytecode, innermost on top
    // (catch_block_stack_), and the catch blocks' merge states.
    readonly Stack<(int End, int Handler, int ContextRegister)> _catchBlockStack = new();
    int _nextHandlerTableIndex;
    readonly MergePointInterpreterFrameState?[] _catchStates;

    // Lazy deopt result location (LazyDeoptResultLocationScope).
    Register _lazyResultLocation = Register.VirtualAccumulator();
    int _lazyResultSize = 1;

    public MaglevGraphBuilder(MaglevCompilationInfo info, MaglevCompilationUnit unit)
        : this(info, unit, null, null, null, null, null, null, null)
    {
    }

    MaglevGraphBuilder(MaglevCompilationInfo info, MaglevCompilationUnit unit, MaglevGraphBuilder? caller, DeoptFrame? callerDeoptFrame,
        ValueNode? receiver, ValueNode[]? arguments, ValueNode? closure, ValueNode? context, ValueNode? newTarget)
    {
        _info = info;
        _unit = unit;
        _graph = info.Graph;
        _caller = caller;
        _callerDeoptFrame = callerDeoptFrame;
        _inlinedReceiver = receiver;
        _inlinedArguments = arguments;
        _inlinedClosure = closure;
        _inlinedContext = context;
        _inlinedNewTarget = newTarget;
        _constants = unit.ConstantPool;
        _it = new BytecodeArrayIterator(unit.Bytecode);
        _analysis = unit.BytecodeAnalysis;
        _frame = new InterpreterFrameState(unit);
        int length = unit.Bytecode.Length + 1;
        _mergeStates = new MergePointInterpreterFrameState?[length];
        _preheaderStates = new MergePointInterpreterFrameState?[length];
        _predecessorCount = new int[length];
        _forwardPredecessorCount = new int[length];
        _isJumpTarget = new bool[length];
        _loopChangesContext = new bool[length];
        _frameAtBytecodeStart = new ValueNode?[InterpreterFrameState.SlotCount(unit)];
        _catchStates = new MergePointInterpreterFrameState?[length];
        _peelLoop = new bool[length];
        _peelEntryStates = new MergePointInterpreterFrameState?[length];
    }

    public Graph Graph => _graph;
    public MaglevCompilationUnit Unit => _unit;
    Isolate Isolate => _info.Isolate;
    FlagList Flags => _info.Isolate.Flags;

    // ---- Build ------------------------------------------------------------------------------

    /// <summary>MaglevGraphBuilder::Build for the top-level function.</summary>
    public void Build()
    {
        CheckSupported(_unit);
        CalculatePredecessorCounts();
        StartNewBlock(null);
        BuildRegisterFrameInitialization();
        if (_info.IsOsr)
        {
            BuildOsrEntry();
        }
        else
        {
            BuildBody(0);
        }
        if (_currentBlock is not null) throw new MaglevBailoutException("fell off the end of the bytecode");
        ResolveJumpTargets();
    }

    /// <summary>The bytecodes and features the builder supports; others bail out.</summary>
    internal static string? UnsupportedReason(SharedFunctionInfo shared, BytecodeArray bytecode)
    {
        var it = new BytecodeArrayIterator(bytecode);
        for (; !it.Done(); it.Advance())
        {
            Bytecode bc = it.CurrentBytecode();
            switch (bc)
            {
                case Bytecode.Illegal:
                    return "unsupported bytecode " + bc;
            }
            if (Bytecodes.IsDebugBreak(bc)) return "debug break";
        }
        return null;
    }

    static void CheckSupported(MaglevCompilationUnit unit)
    {
        string? reason = UnsupportedReason(unit.SharedFunctionInfo, unit.Bytecode);
        if (reason is not null) throw new MaglevBailoutException(reason);
    }

    /// <summary>CalculatePredecessorCounts.</summary>
    void CalculatePredecessorCounts()
    {
        BytecodeArray bytecode = _unit.Bytecode;
        // The function entry is a predecessor of offset 0 (not in an OSR compilation).
        if (!_info.IsOsr || _unit.IsInline)
        {
            _predecessorCount[0]++;
            _forwardPredecessorCount[0]++;
        }
        var it = new BytecodeArrayIterator(bytecode);
        for (; !it.Done(); it.Advance())
        {
            Bytecode bc = it.CurrentBytecode();
            int next = it.NextOffset();
            if (bc == Bytecode.JumpLoop)
            {
                int header = BytecodeAnalysis.JumpTargetOffset(it, _constants);
                _predecessorCount[header]++;
            }
            else if (Bytecodes.IsJump(bc))
            {
                int target = BytecodeAnalysis.JumpTargetOffset(it, _constants);
                _predecessorCount[target]++;
                _forwardPredecessorCount[target]++;
                _isJumpTarget[target] = true;
            }
            else if (Bytecodes.IsSwitch(bc))
            {
                foreach ((int _, int target) in BytecodeAnalysis.JumpTableTargets(it, _constants))
                {
                    _predecessorCount[target]++;
                    _forwardPredecessorCount[target]++;
                    _isJumpTarget[target] = true;
                }
                // The fallthrough is a Switch target too (VisitSwitchOnSmiNoFeedback merges into it).
                if (next < bytecode.Length) _isJumpTarget[next] = true;
            }
            if (!Bytecodes.IsUnconditionalJump(bc) && !Bytecodes.Returns(bc) && !Bytecodes.UnconditionallyThrows(bc) &&
                next < bytecode.Length)
            {
                _predecessorCount[next]++;
                _forwardPredecessorCount[next]++;
            }
            if (bc is Bytecode.PushContext or Bytecode.PopContext)
            {
                foreach (LoopInfo loop in _analysis.GetLoopInfos())
                {
                    if (loop.Contains(it.CurrentOffset())) _loopChangesContext[loop.LoopStart] = true;
                }
            }
        }
        // In an OSR compilation the OSR prologue is a predecessor of the OSR loop header.
        if (_info.IsOsr && !_unit.IsInline)
        {
            int header = _analysis.OsrEntryPoint;
            if (header < 0) throw new MaglevBailoutException("OSR offset is not a loop");
            _predecessorCount[header]++;
            _forwardPredecessorCount[header]++;
        }
        SelectLoopsToPeel();
    }

    /// <summary>
    /// CalculatePredecessorCounts' choice of loops to peel (maglev_loop_peeling):
    /// innermost, non-resumable loops smaller than maglev_loop_peeling_max_size
    /// bytes of bytecode, within maglev_loop_peeling_max_size_cumulative per
    /// compilation.
    /// </summary>
    /// <remarks>
    /// Deviation: V8 peels optimistically (maglev_optimistic_peeled_loops: a
    /// loop whose peeled iteration changed nothing is merged without a second
    /// copy); V8Sharp peels one iteration (V8's non-optimistic mode). Loops
    /// overlapping a try block's start, end or handler, and the loops of an
    /// OSR compilation up to the OSR loop, are not peeled (V8 recreates the
    /// catch merge states; V8Sharp's continuation of the OSR loop starts at
    /// its header). Loops that call are not peeled either: their header
    /// forgets what a call can change anyway (LoopEffects), and the graph is
    /// built on the main thread, where the peeled copy of their inlined calls
    /// costs more than it gains (measured on DeltaBlue, EarleyBoyer, Box2D).
    /// </remarks>
    void SelectLoopsToPeel()
    {
        if (!Flags.maglev_loop_peeling) return;
        foreach (LoopInfo loop in _analysis.GetLoopInfos())
        {
            int header = loop.LoopStart;
            int size = loop.LoopEnd - loop.LoopStart;
            if (!loop.Innermost || loop.Resumable) continue;
            if (_info.IsOsr && !_unit.IsInline && header <= _analysis.OsrEntryPoint) continue;
            if (size >= Flags.maglev_loop_peeling_max_size) continue;
            if (_info.PeeledBytecodeSize + size >= Flags.maglev_loop_peeling_max_size_cumulative) continue;
            if (HandlerRangeOverlaps(loop.LoopStart, loop.LoopEnd)) continue;
            // A loop that calls forgets at its header what a call can change
            // (LoopEffects), so a peeled iteration teaches it little and costs
            // a second copy of its inlined calls.
            if (PrescanLoopEffects(loop).Cleared) continue;
            var it = new BytecodeArrayIterator(_unit.Bytecode);
            it.SetOffset(header);
            if (it.NextOffset() >= loop.LoopEnd) continue;
            _peelLoop[header] = true;
            _info.PeeledBytecodeSize += size;
            CountPeeledLoopExits(loop);
        }
    }

    /// <summary>
    /// The jumps out of a loop to peel leave it twice, from the peeled iteration
    /// and from the loop (V8 keeps both in UpdatePredecessorCount). A loop header
    /// they lead to needs the count: with one forward edge it has no pre-header,
    /// and a second edge into it would replace the first.
    /// </summary>
    void CountPeeledLoopExits(LoopInfo loop)
    {
        var it = new BytecodeArrayIterator(_unit.Bytecode);
        for (it.SetOffset(loop.LoopStart); !it.Done() && it.CurrentOffset() < loop.LoopEnd; it.Advance())
        {
            Bytecode bc = it.CurrentBytecode();
            if (bc == Bytecode.JumpLoop) continue;
            if (Bytecodes.IsJump(bc)) CountExit(BytecodeAnalysis.JumpTargetOffset(it, _constants));
            else if (Bytecodes.IsSwitch(bc))
            {
                foreach ((int _, int target) in BytecodeAnalysis.JumpTableTargets(it, _constants)) CountExit(target);
            }
        }

        void CountExit(int target)
        {
            if (target >= loop.LoopStart && target <= loop.JumpLoopOffset) return;
            _predecessorCount[target]++;
            _forwardPredecessorCount[target]++;
        }
    }

    /// <summary>Whether a try range starts, ends or has its handler inside [start, end).</summary>
    bool HandlerRangeOverlaps(int start, int end)
    {
        byte[] tableBytes = _unit.Bytecode.HandlerTable;
        if (tableBytes.Length == 0) return false;
        var table = new Codegen.HandlerTable(tableBytes);
        for (uint i = 0; i < (uint)table.NumberOfRangeEntries(); i++)
        {
            int rangeStart = table.GetRangeStart(i), rangeEnd = table.GetRangeEnd(i), handler = table.GetRangeHandler(i);
            if (rangeStart >= start && rangeStart < end || rangeEnd > start && rangeEnd < end || handler >= start && handler < end) return true;
        }
        return false;
    }

    /// <summary>
    /// PeelLoop / BuildLoopForPeeling: the first iteration of the loop at
    /// <paramref name="header"/> as straight-line code from the merged forward
    /// edges; its back edge enters the loop, whose header starts from the
    /// peeled iteration's frame (so what the first iteration checked or loaded
    /// is known in the loop, minus the loop's effects). The interior merge
    /// states are reset for the loop itself, which BuildBody builds next.
    /// </summary>
    void PeelLoop(int header)
    {
        _peelLoop[header] = false;
        LoopInfo loop = _analysis.GetLoopInfoFor(header);
        int jumpLoop = loop.JumpLoopOffset;
        if (_info.IsTracing) Console.WriteLine($"[maglev] {_unit} peeling the loop at {header}");
        _latestCheckpointedFrame = null;
        if (_info.ActiveLoops.Count > 0) PopFinishedLoops(header);
        HandleTryBlock(header);
        ControlNode? fallthrough = null;
        if (_currentBlock is not null)
        {
            MergeIntoPeelEntry(header, _currentBlock);
            fallthrough = new ControlNode(Opcode.Jump);
            FinishBlock(fallthrough);
        }
        _pendingFallthrough = null;
        MergePointInterpreterFrameState? entry = _peelEntryStates[header];
        _peelEntryStates[header] = null;
        if (entry is null || entry.PredecessorsSoFar == 0)
        {
            _currentBlock = null;
            return;
        }
        int firstBlock = _graph.Blocks.Count;
        BasicBlock entryBlock = StartBlockFromMergeState(entry);
        entryBlock.Offset = header;
        if (fallthrough is not null) fallthrough.Target = entryBlock;
        // The forward edges into the header already built go to the peeled iteration.
        ResolveEdges(0, firstBlock, o => o == header ? entryBlock : null);

        if (_info.IsTracing) Console.WriteLine($"[maglev] {_unit} @{header} {_it.CurrentBytecode()} (peeled)");
        _inPeeledIteration = true;
        VisitSingleBytecode();
        while (true)
        {
            _it.Advance();
            int offset = _it.CurrentOffset();
            if (offset == jumpLoop)
            {
                ProcessMergePoints(offset);
                if (_currentBlock is not null) BuildPeeledBackEdge(header);
                break;
            }
            ProcessMergePoints(offset);
            if (_currentBlock is null) continue;
            if (_info.IsTracing) Console.WriteLine($"[maglev] {_unit} @{offset} {_it.CurrentBytecode()} (peeled)");
            VisitSingleBytecode();
        }
        _inPeeledIteration = false;
        // The peeled iteration's edges inside the loop go to its own blocks;
        // the loop's interior merge points start again for the loop.
        ResolveEdges(firstBlock, _graph.Blocks.Count, o => o > header && o <= jumpLoop ? ResolveEdge(o) : null);
        for (int o = header + 1; o <= jumpLoop; o++)
        {
            _mergeStates[o] = null;
            _fallthroughBlocks.Remove(o);
        }
        _pendingFallthrough = null;
        _latestCheckpointedFrame = null;
        _currentBlock = null;
    }

    /// <summary>
    /// HandleNoHeapWritesInterrupt at the back edge of the loop at
    /// <paramref name="header"/>. A loop with calls serves interrupts through
    /// a call on the slow path (Int0 0). A loop without calls (Int0 1) defers
    /// code installation, and exits to the interpreter for any other pending
    /// interrupt (an eager deopt that keeps the code, kInterrupt): a call on
    /// the back edge would make RyuJIT keep the loop's values in stack slots.
    /// </summary>
    void BuildLoopInterruptCheck(int header)
    {
        bool callFree = !PrescanLoopEffects(_analysis.GetLoopInfoFor(header)).Cleared;
        if (callFree)
        {
            AddNewNode(new Node(Opcode.HandleNoHeapWritesInterrupt) { Int0 = 1, Properties = OpProperties.kEagerDeopt | OpProperties.kNotIdempotent },
                DeoptimizeReason.kInterrupt);
        }
        else
        {
            AddNewNode(new Node(Opcode.HandleNoHeapWritesInterrupt) { Properties = OpProperties.kCanThrow | OpProperties.kNotIdempotent });
        }
    }

    /// <summary>The peeled iteration's back edge: the interrupt check, then the loop's entry edge.</summary>
    void BuildPeeledBackEdge(int header)
    {
        Checkpoint();
        BuildLoopInterruptCheck(header);
        // JumpLoop clobbers the accumulator.
        SetAccumulator(GetRootConstant(RootIndex.kUndefinedValue));
        InitializeLoopHeader(header, _currentBlock!);
        FinishBlock(new ControlNode(Opcode.Jump) { Target = _mergeStates[header]!.Block });
    }

    /// <summary>A forward edge into a loop header that is peeled: merged into the peeled iteration's entry.</summary>
    void MergeIntoPeelEntry(int header, BasicBlock pred)
    {
        MergePointInterpreterFrameState? entry = _peelEntryStates[header];
        if (entry is null)
        {
            entry = new MergePointInterpreterFrameState(_unit, header, _forwardPredecessorCount[header], _analysis.GetInLivenessFor(header), null);
            _peelEntryStates[header] = entry;
        }
        entry.Merge(this, _frame, pred);
    }

    /// <summary>
    /// Resolves the offset edges of this unit's blocks in
    /// [<paramref name="from"/>, <paramref name="to"/>) for which
    /// <paramref name="resolve"/> has a block (ResolveJumpTargets does the rest).
    /// </summary>
    void ResolveEdges(int from, int to, Func<int, BasicBlock?> resolve)
    {
        for (int b = from; b < to; b++)
        {
            ControlNode? c = _graph.Blocks[b].Control;
            if (c is null || !ReferenceEquals(c.Unit, _unit)) continue;
            switch (c.Opcode)
            {
                case Opcode.Jump:
                    if (c.Int1 != -1 && c.Target is null) c.Target = resolve(c.Int0);
                    break;
                case Opcode.BranchIfToBooleanTrue:
                case Opcode.BranchIfInt32Compare:
                case Opcode.BranchIfFloat64Compare:
                case Opcode.BranchIfReferenceEqual:
                case Opcode.BranchIfRootConstant:
                case Opcode.BranchIfUndefinedOrNull:
                case Opcode.BranchIfJSReceiver:
                case Opcode.BranchIfInt32ToBooleanTrue:
                case Opcode.BranchIfFloat64ToBooleanTrue:
                    c.Target ??= resolve(c.Int0);
                    c.FalseTarget ??= resolve(c.Int2);
                    break;
                case Opcode.Switch:
                    if (c.Obj1 is int[] offsets)
                    {
                        for (int i = 0; i < offsets.Length; i++) c.Targets![i] ??= resolve(offsets[i]);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// BuildRegisterFrameInitialization: parameters (receiver first) and the
    /// context from the frame (or the caller's values when inlined), every
    /// register undefined, the new.target / generator register.
    /// </summary>
    void BuildRegisterFrameInitialization()
    {
        int parameterCount = _unit.ParameterCount;
        // The closure is read from the frame: the code is installed on the
        // feedback vector, which all closures of a CreateClosure site share.
        _unit.Closure = _unit.IsInline
            ? _inlinedClosure!
            : _info.SpecializeToFunctionContext
            ? GetConstant(_info.Function)
            : AddNewNode(new ValueNode(Opcode.InitialValue, ValueRepresentation.kTagged)
            {
                Int0 = InterpreterRuntime.kClosureOffset,
                Type = NodeType.kJSFunction,
            });
        if (_unit.IsInline)
        {
            _frame.Set(Register.FromParameterIndex(0), _inlinedReceiver!);
            for (int i = 1; i < parameterCount; i++)
            {
                ValueNode value = i - 1 < _inlinedArguments!.Length ? _inlinedArguments[i - 1] : GetRootConstant(RootIndex.kUndefinedValue);
                _frame.Set(Register.FromParameterIndex(i), value);
            }
            _frame.Context = _inlinedContext!;
        }
        else
        {
            for (int i = 0; i < parameterCount; i++)
            {
                Register r = Register.FromParameterIndex(i);
                ValueNode value = AddNewNode(new ValueNode(Opcode.InitialValue, ValueRepresentation.kTagged) { Int0 = r.Index });
                if (i == 0) value.Type = ReceiverType();
                _frame.Set(r, value);
            }
            _frame.Context = _info.SpecializeToFunctionContext
                ? GetConstant(_info.Function.Context)
                : AddNewNode(new ValueNode(Opcode.InitialValue, ValueRepresentation.kTagged)
                {
                    Int0 = InterpreterRuntime.kContextOffset,
                    Type = NodeType.kContext,
                });
        }
        _entryContext = _frame.Context;
        ValueNode undefined = GetRootConstant(RootIndex.kUndefinedValue);
        for (int r = 0; r < _unit.RegisterCount; r++) _frame.Set(new Register(r), undefined);
        Register incoming = _unit.Bytecode.IncomingNewTargetOrGeneratorRegister;
        if (incoming.IsValid)
        {
            ValueNode newTarget = _unit.IsInline
                ? _inlinedNewTarget ?? undefined
                : AddNewNode(new ValueNode(Opcode.InitialValue, ValueRepresentation.kTagged) { Int0 = incoming.Index });
            _frame.Set(incoming, newTarget);
        }
        _frame.Accumulator = undefined;
    }

    NodeType ReceiverType()
    {
        SharedFunctionInfo shared = _unit.SharedFunctionInfo;
        // A sloppy function's receiver is converted to an object by the call.
        if (!shared.Native && shared.LanguageMode == Common.LanguageMode.Sloppy) return NodeType.kJSReceiver;
        return NodeType.kUnknown;
    }

    /// <summary>
    /// The OSR prologue: the live registers at the OSR loop header come from
    /// the interpreter frame (V8: the OSR'd frame's values as InitialValues).
    /// </summary>
    void BuildOsrEntry()
    {
        int header = _analysis.OsrEntryPoint;
        BytecodeLivenessState liveness = _analysis.GetInLivenessFor(header);
        for (int r = 0; r < _unit.RegisterCount; r++)
        {
            if (!liveness.RegisterIsLive(r)) continue;
            _frame.Set(new Register(r), AddNewNode(new ValueNode(Opcode.InitialValue, ValueRepresentation.kTagged) { Int0 = r }));
        }
        // The context may differ from the function's at the loop (a block context).
        _frame.Context = AddNewNode(new ValueNode(Opcode.InitialValue, ValueRepresentation.kTagged)
        {
            Int0 = InterpreterRuntime.kContextOffset,
            Type = NodeType.kContext,
        });
        // JumpLoop leaves the accumulator undefined.
        _frame.Accumulator = GetRootConstant(RootIndex.kUndefinedValue);
        BuildBody(0, osrHeader: header);
    }

    /// <summary>
    /// The effects a loop's body is first assumed to have: everything when it
    /// calls (its header then forgets what a call can change), nothing
    /// otherwise (checked at the back edge, see VisitJumpLoop).
    /// </summary>
    LoopEffects PrescanLoopEffects(LoopInfo loop)
    {
        var effects = new LoopEffects();
        var it = new BytecodeArrayIterator(_unit.Bytecode);
        it.SetOffset(loop.LoopStart);
        for (; !it.Done() && it.CurrentOffset() < loop.JumpLoopOffset; it.Advance())
        {
            Bytecode bc = it.CurrentBytecode();
            if (Bytecodes.IsCallOrConstruct(bc) || Bytecodes.IsCallRuntime(bc))
            {
                effects.Cleared = true;
                break;
            }
        }
        return effects;
    }

    /// <summary>
    /// At a loop's back edge: the effects its body had must be ones its header
    /// assumed; otherwise the graph is built again with them
    /// (MaglevRestartException).
    /// </summary>
    void CheckLoopEffects(int header)
    {
        List<MaglevCompilationInfo.ActiveLoop> loops = _info.ActiveLoops;
        for (int i = loops.Count - 1; i >= 0; i--)
        {
            MaglevCompilationInfo.ActiveLoop loop = loops[i];
            if (!ReferenceEquals(loop.Unit, _unit) || loop.Header != header) continue;
            loops.RemoveAt(i);
            if (loop.Assumed is not null && !loop.Observed.IsSubsetOf(loop.Assumed))
            {
                _info.LoopHints[(_unit.SharedFunctionInfo, header)] = loop.Assumed.Union(loop.Observed);
                throw new MaglevRestartException();
            }
            return;
        }
    }

    /// <summary>Drops the active loops of this unit that end before <paramref name="offset"/> (back edges never reached).</summary>
    void PopFinishedLoops(int offset)
    {
        List<MaglevCompilationInfo.ActiveLoop> loops = _info.ActiveLoops;
        for (int i = loops.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(loops[i].Unit, _unit) && loops[i].End < offset) loops.RemoveAt(i);
        }
    }

    /// <summary>Whether the bytecode at <paramref name="offset"/> starts a block through a merge state.</summary>
    bool NeedsMergeState(int offset) => _isJumpTarget[offset] || _predecessorCount[offset] > 1 || _analysis.IsLoopHeader(offset);

    /// <summary>VisitSingleBytecode over the bytecode from <paramref name="start"/>, processing merge points.</summary>
    void BuildBody(int start, int osrHeader = -1)
    {
        _it.SetOffset(start);
        if (osrHeader >= 0)
        {
            // Jump from the OSR prologue to the loop header.
            BasicBlock pred = _currentBlock!;
            MergeIntoFrameStateFrom(osrHeader, pred);
            FinishBlock(new ControlNode(Opcode.Jump) { Int0 = osrHeader });
        }
        for (; !_it.Done(); _it.Advance())
        {
            int offset = _it.CurrentOffset();
            if (_peelLoop[offset])
            {
                // The loop's first iteration, then the loop from its header.
                PeelLoop(offset);
                _it.SetOffset(offset);
            }
            ProcessMergePoints(offset);
            if (_currentBlock is null)
            {
                // Dead code: no predecessor reached this bytecode.
                continue;
            }
            if (_info.IsTracing) Console.WriteLine($"[maglev] {_unit} @{offset} {_it.CurrentBytecode()}");
            VisitSingleBytecode();
        }
        if (_info.ActiveLoops.Count > 0) PopFinishedLoops(int.MaxValue);
    }

    /// <summary>What BuildBody does at an offset before visiting its bytecode: loops, try blocks, merge points.</summary>
    void ProcessMergePoints(int offset)
    {
        if (_info.ActiveLoops.Count > 0) PopFinishedLoops(offset);
        HandleTryBlock(offset);
        if (_catchStates[offset] is { } catchState)
        {
            ProcessMergePointAtExceptionHandlerStart(offset, catchState);
        }
        else if (NeedsMergeState(offset))
        {
            ProcessMergePoint(offset);
        }
        else if (_currentBlock is null && _pendingFallthrough is not null && _pendingFallthroughOffset == offset)
        {
            StartFallthroughBlock(offset);
        }
    }

    /// <summary>
    /// HandleTryBlock: pops the try blocks that end at <paramref name="offset"/>
    /// and pushes the ones that start there (the handler table's ranges are
    /// ordered by start, outer before inner).
    /// </summary>
    void HandleTryBlock(int offset)
    {
        byte[] tableBytes = _unit.Bytecode.HandlerTable;
        if (tableBytes.Length == 0) return;
        while (_catchBlockStack.Count > 0 && offset >= _catchBlockStack.Peek().End) _catchBlockStack.Pop();
        var table = new Codegen.HandlerTable(tableBytes);
        while (_nextHandlerTableIndex < table.NumberOfRangeEntries())
        {
            uint index = (uint)_nextHandlerTableIndex;
            int start = table.GetRangeStart(index);
            if (offset < start) break;
            int end = table.GetRangeEnd(index);
            _nextHandlerTableIndex++;
            if (offset >= end) continue;
            _catchBlockStack.Push((end, table.GetRangeHandler(index), table.GetRangeData(index)));
        }
    }

    bool IsInsideTryBlock => _catchBlockStack.Count > 0;

    /// <summary>Nodes that can throw: calls, runtime and builtin calls (V8: properties().can_throw()).</summary>
    static bool CanThrowInTry(Node node) =>
        (node.Properties & (OpProperties.kCanThrow | OpProperties.kCall | OpProperties.kLazyDeopt)) != 0 || node.Opcode == Opcode.CallBuiltin;

    /// <summary>
    /// AttachExceptionHandlerInfo: a node that can throw inside a try block
    /// continues at the innermost catch block, whose state merges the frame
    /// at the node. (V8 lazy-deopts instead when the handler was never used;
    /// V8Sharp always builds the catch block, as the interpreter does not
    /// record handler use.)
    /// </summary>
    /// <remarks>
    /// A node of an inlined function called inside a try block attaches the
    /// caller's catch block (the caller's frame at the call merges into it,
    /// with what the inlined code knows, <paramref name="known"/>), as V8's
    /// inlined calls in try blocks do.
    /// </remarks>
    void AttachExceptionHandlerInfo(Node node, KnownNodeAspects? known = null)
    {
        (int _, int handler, int contextRegister) = _catchBlockStack.Peek();
        MergePointInterpreterFrameState? state = _catchStates[handler];
        if (state is null)
        {
            state = MergePointInterpreterFrameState.NewForCatchBlock(this, _unit, _analysis.GetInLivenessFor(handler), handler,
                new Register(contextRegister));
            _catchStates[handler] = state;
        }
        node.ExceptionHandler = new ExceptionHandlerInfo(state, state.PredecessorsSoFar);
        state.MergeThrow(this, _frame, known);
    }

    /// <summary>
    /// The builder of the innermost caller of this inlined function whose call
    /// is inside a try block (the catch block a throw in the inlined code
    /// continues at, after its inlined frames are dropped), or null.
    /// </summary>
    MaglevGraphBuilder? CallerInsideTryBlock()
    {
        for (MaglevGraphBuilder? b = _caller; b is not null; b = b._caller)
        {
            if (b.IsInsideTryBlock) return b;
        }
        return null;
    }

    /// <summary>
    /// ProcessMergePointAtExceptionHandlerStart: a catch block starts from the
    /// merged frames of its throws (a handler nothing can throw to is dead),
    /// with the context of its try block.
    /// </summary>
    void ProcessMergePointAtExceptionHandlerStart(int offset, MergePointInterpreterFrameState state)
    {
        if (_currentBlock is not null || NeedsMergeState(offset))
        {
            throw new MaglevBailoutException("exception handler with normal predecessors");
        }
        _latestCheckpointedFrame = null;
        _pendingFallthrough = null;
        if (state.PredecessorsSoFar == 0)
        {
            _currentBlock = null;
            return;
        }
        BasicBlock block = StartBlockFromMergeState(state);
        block.Offset = offset;
        block.IsExceptionHandler = true;
        // The throwing nodes ran (and may have had side effects) after their frames merged.
        _frame.Known.ClearUnstableMaps();
        _frame.Known.ClearLoaded();
        // (A slot whose hole threw may be initialized since.)
        _frame.Known.LoadedContextConstants.Clear();
        _info.RecordLoopEffect(clearsAll: true);
        // Isolate::UnwindAndFindHandler sets the context from the context register.
        SetCurrentContext(_frame.Context);
    }

    // A conditional branch's fallthrough when the next bytecode has no merge state.
    InterpreterFrameState? _pendingFallthrough;
    BasicBlock? _pendingFallthroughPredecessor;
    int _pendingFallthroughOffset = -1;
    readonly Dictionary<int, BasicBlock> _fallthroughBlocks = [];

    void StartFallthroughBlock(int offset)
    {
        BasicBlock pred = _pendingFallthroughPredecessor!;
        _frame = _pendingFallthrough!;
        _pendingFallthrough = null;
        _pendingFallthroughPredecessor = null;
        _pendingFallthroughOffset = -1;
        BasicBlock block = StartNewBlock(pred);
        block.Offset = offset;
        _fallthroughBlocks[offset] = block;
    }

    /// <summary>ProcessMergePoint: the bytecode at <paramref name="offset"/> starts a block with merged predecessors.</summary>
    void ProcessMergePoint(int offset)
    {
        // Merges aren't simple fallthroughs (ResetBuilderCachedState).
        _latestCheckpointedFrame = null;
        // Straight-line code falls into the merge point.
        if (_currentBlock is not null)
        {
            MergeIntoFrameStateFrom(offset, _currentBlock);
            FinishBlock(new ControlNode(Opcode.Jump) { Int0 = offset });
        }
        _pendingFallthrough = null;

        if (_analysis.IsLoopHeader(offset))
        {
            MergePointInterpreterFrameState? pre = _preheaderStates[offset];
            if (pre is not null && pre.PredecessorsSoFar > 0)
            {
                BasicBlock preBlock = StartBlockFromMergeState(pre);
                preBlock.Offset = offset;
                InitializeLoopHeader(offset, preBlock);
                FinishBlock(new ControlNode(Opcode.Jump) { Target = _mergeStates[offset]!.Block });
            }
            MergePointInterpreterFrameState? loopState = _mergeStates[offset];
            if (loopState is null || loopState.PredecessorsSoFar == 0)
            {
                _currentBlock = null;
                return;
            }
            _currentBlock = loopState.Block!;
            _frame = new InterpreterFrameState(_unit);
            _frame.CopyFrom(loopState);
            return;
        }

        MergePointInterpreterFrameState? state = _mergeStates[offset];
        if (state is null || state.PredecessorsSoFar == 0)
        {
            _currentBlock = null;
            return;
        }
        StartBlockFromMergeState(state).Offset = offset;
    }

    BasicBlock StartBlockFromMergeState(MergePointInterpreterFrameState state)
    {
        BasicBlock block = _graph.NewBlock();
        block.State = state;
        state.Block = block;
        block.Predecessors.AddRange(state.Predecessors);
        foreach (Phi phi in state.Phis)
        {
            phi.Block = block;
            block.Phis.Add(phi);
        }
        _graph.Blocks.Add(block);
        _currentBlock = block;
        _frame = new InterpreterFrameState(_unit);
        _frame.CopyFrom(state);
        return block;
    }

    /// <summary>
    /// Creates the loop header block (with its loop phis) from the entry
    /// predecessor's frame; the header's nodes are built when the builder
    /// reaches the header bytecode.
    /// </summary>
    void InitializeLoopHeader(int offset, BasicBlock entryPredecessor)
    {
        LoopInfo loop = _analysis.GetLoopInfoFor(offset);
        var state = new MergePointInterpreterFrameState(_unit, offset, _predecessorCount[offset],
            _analysis.GetInLivenessFor(offset), loop);
        _mergeStates[offset] = state;
        bool resumable = IsResumableLoop(loop);
        LoopEffects? assumed = null;
        if (_info.OptimisticLoops && !resumable)
        {
            assumed = _info.LoopHints.TryGetValue((_unit.SharedFunctionInfo, offset), out LoopEffects? hint) ? hint : PrescanLoopEffects(loop);
            if (assumed.Cleared) assumed = null;
        }
        state.InitializeLoop(this, _frame, entryPredecessor, _loopChangesContext[offset], resumable, assumed);
        // Every loop is active while its body is built (the innermost one
        // decides which allocations are tracked); only optimistic ones check
        // their effects at the back edge.
        _info.ActiveLoops.Add(new MaglevCompilationInfo.ActiveLoop(_unit, offset, loop.JumpLoopOffset, assumed));
        // The frame at the loop entry (deopt frame of hoisted untagging checks).
        var entryValues = new List<(Register, ValueNode)>();
        for (int slot = 0; slot < _frame.Values.Length; slot++)
        {
            if (!InterpreterFrameState.IsLive(_unit, state.Liveness, slot)) continue;
            if (_frame.Values[slot] is not { } v) continue;
            entryValues.Add((InterpreterFrameState.RegisterOf(_unit, slot), v));
        }
        AppendExtraArguments(entryValues);
        state.LoopEntryDeoptFrame = new InterpretedDeoptFrame(_unit, offset, offset, entryValues.ToArray(), ClosureNode, _callerDeoptFrame)
        {
            VirtualObjects = _frame.Known.VirtualObjects,
        };
        BasicBlock header = _graph.NewBlock();
        header.IsLoopHeader = true;
        header.Offset = offset;
        header.State = state;
        state.Block = header;
        header.Predecessors.Add(entryPredecessor);
        foreach (Phi phi in state.Phis)
        {
            phi.Block = header;
            header.Phis.Add(phi);
        }
        _graph.Blocks.Add(header);
    }

    /// <summary>
    /// MergeIntoFrameState: merges the current frame, coming from
    /// <paramref name="pred"/> along a forward edge, into the merge state at
    /// <paramref name="target"/> (a loop header's entry edge initialises the loop).
    /// </summary>
    void MergeIntoFrameStateFrom(int target, BasicBlock pred)
    {
        if (_peelLoop[target])
        {
            MergeIntoPeelEntry(target, pred);
            return;
        }
        if (_analysis.IsLoopHeader(target))
        {
            if (_forwardPredecessorCount[target] > 1)
            {
                // Several forward edges into a loop: merge them in a pre-header.
                MergePointInterpreterFrameState? pre = _preheaderStates[target];
                if (pre is null)
                {
                    pre = new MergePointInterpreterFrameState(_unit, target, _forwardPredecessorCount[target],
                        _analysis.GetInLivenessFor(target), null);
                    _preheaderStates[target] = pre;
                }
                pre.Merge(this, _frame, pred);
                return;
            }
            InitializeLoopHeader(target, pred);
            return;
        }
        MergePointInterpreterFrameState? state = _mergeStates[target];
        if (state is null)
        {
            state = new MergePointInterpreterFrameState(_unit, target, _predecessorCount[target],
                _analysis.GetInLivenessFor(target), null);
            _mergeStates[target] = state;
        }
        state.Merge(this, _frame, pred);
    }

    /// <summary>
    /// Ends the current block with a conditional branch: the jump edge goes to
    /// <paramref name="jumpOffset"/>, the other to the next bytecode; the
    /// branch's true target is the jump target when <paramref name="jumpOnTrue"/>.
    /// </summary>
    void BuildBranch(ControlNode branch, int jumpOffset, bool jumpOnTrue)
    {
        BasicBlock block = _currentBlock!;
        int next = _it.NextOffset();
        if (jumpOffset == next)
        {
            // Both edges go to the next bytecode.
            var jump = new ControlNode(Opcode.Jump);
            MergeOrFallthrough(next, block);
            jump.Int0 = next;
            FinishBlock(jump);
            return;
        }
        MergeIntoFrameStateFrom(jumpOffset, block);
        MergeOrFallthrough(next, block);
        if (jumpOnTrue)
        {
            branch.Int0 = jumpOffset;
            branch.Int2 = next;
        }
        else
        {
            branch.Int0 = next;
            branch.Int2 = jumpOffset;
        }
        FinishBlock(branch);
    }

    void MergeOrFallthrough(int next, BasicBlock block)
    {
        if (NeedsMergeState(next))
        {
            MergeIntoFrameStateFrom(next, block);
        }
        else
        {
            // The fallthrough block starts with a copy of this frame.
            var copy = new InterpreterFrameState(_unit);
            Array.Copy(_frame.Values, copy.Values, copy.Values.Length);
            copy.Known = _frame.Known.Clone();
            copy.DirtyParameters = _frame.DirtyParameters;
            _pendingFallthrough = copy;
            _pendingFallthroughPredecessor = block;
            _pendingFallthroughOffset = next;
        }
    }

    // ---- Blocks ---------------------------------------------------------------------------------

    BasicBlock StartNewBlock(BasicBlock? predecessor)
    {
        BasicBlock block = _graph.NewBlock();
        if (predecessor is not null) block.Predecessors.Add(predecessor);
        _graph.Blocks.Add(block);
        _currentBlock = block;
        return block;
    }

    /// <summary>Ends the current block with <paramref name="control"/>.</summary>
    void FinishBlock(ControlNode control)
    {
        BasicBlock block = _currentBlock!;
        control.Id = _graph.NewNodeId();
        control.Unit = _unit;
        if (control.BytecodeOffset < 0 && !_it.Done()) control.BytecodeOffset = Cursor;
        block.Control = control;
        _currentBlock = null;
    }

    /// <summary>
    /// Resolves the edges recorded by bytecode offset (Int0: the jump or true
    /// target, Int2: the false target) to blocks once every block of this
    /// unit exists (V8: BasicBlockRef patching).
    /// </summary>
    void ResolveJumpTargets()
    {
        foreach (BasicBlock block in _graph.Blocks)
        {
            ControlNode? c = block.Control;
            if (c is null || !ReferenceEquals(c.Unit, _unit)) continue;
            switch (c.Opcode)
            {
                case Opcode.Jump:
                    // (Int1 == -1: an inlined function's return, wired to the caller's continuation.)
                    if (c.Int1 != -1) c.Target ??= ResolveEdge(c.Int0);
                    break;
                case Opcode.BranchIfToBooleanTrue:
                case Opcode.BranchIfInt32Compare:
                case Opcode.BranchIfFloat64Compare:
                case Opcode.BranchIfReferenceEqual:
                case Opcode.BranchIfRootConstant:
                case Opcode.BranchIfUndefinedOrNull:
                case Opcode.BranchIfJSReceiver:
                case Opcode.BranchIfInt32ToBooleanTrue:
                case Opcode.BranchIfFloat64ToBooleanTrue:
                    c.Target ??= ResolveEdge(c.Int0);
                    c.FalseTarget ??= ResolveEdge(c.Int2);
                    break;
                case Opcode.Switch:
                    if (c.Obj1 is int[] offsets)
                    {
                        for (int i = 0; i < offsets.Length; i++) c.Targets![i] ??= ResolveEdge(offsets[i]);
                    }
                    break;
            }
        }
    }

    BasicBlock ResolveEdge(int offset)
    {
        if (_preheaderStates[offset]?.Block is { } pre) return pre;
        if (_mergeStates[offset]?.Block is { } merged) return merged;
        if (_fallthroughBlocks.TryGetValue(offset, out BasicBlock? fallthrough)) return fallthrough;
        throw new MaglevBailoutException("unresolved jump target " + offset);
    }

    // ---- Nodes -------------------------------------------------------------------------------------

    /// <summary>The bytecode offset after any prefix (what the frame record holds).</summary>
    int Cursor => _it.CurrentOffset() + _it.CurrentBytecodeSize() - _it.CurrentBytecodeSizeWithoutPrefix();

    /// <summary>
    /// AddNewNode: appends <paramref name="node"/> to the current block, with
    /// its deopt infos; a node with side effects invalidates unstable map facts.
    /// </summary>
    T AddNewNode<T>(T node, DeoptimizeReason reason = DeoptimizeReason.kUnknown) where T : Node
    {
        if (_frame.DirtyParameters != 0 && ObservesFrameParameters(node)) FlushDirtyParameters();
        NoteAllocationUses(node);
        node.Id = _graph.NewNodeId();
        node.Unit = _unit;
        if (!_it.Done()) node.BytecodeOffset = Cursor;
        if (node.Opcode is Opcode.CheckMaps or Opcode.LoadMap or Opcode.TransitionElementsKind &&
            NodeTypes.Is(_frame.Known.GetType(node.Inputs[0]), NodeType.kJSReceiver))
        {
            // GetCheckType: the known type of the input makes the receiver check unnecessary.
            node.CheckType = Maglev.CheckType.kOmitHeapObjectCheck;
        }
        if ((node.Properties & OpProperties.kEagerDeopt) != 0)
        {
            node.EagerDeoptInfo = NewEagerDeoptInfo(reason);
        }
        if ((node.Properties & OpProperties.kLazyDeopt) != 0)
        {
            node.LazyDeoptInfo = new LazyDeoptInfo(GetDeoptFrameForLazyDeopt(), _lazyResultLocation, _lazyResultSize);
        }
        _currentBlock!.Nodes.Add(node);
        if (_catchBlockStack.Count > 0)
        {
            if (CanThrowInTry(node)) AttachExceptionHandlerInfo(node);
        }
        else if (_caller is not null && CanThrowInTry(node) && CallerInsideTryBlock() is { } catcher)
        {
            catcher.AttachExceptionHandlerInfo(node, _frame.Known);
        }
        if (node.TrackedStore)
        {
            // A store into an allocation nothing else refers to: no other
            // object or map changes (the virtual object has the new value).
            // Checks after it cannot resume before it, as it would run again.
            _frame.Known.LoadedProperties[(node.Inputs[0], node.Int0)] = node.Inputs[1];
            _latestCheckpointedFrame = null;
        }
        else if ((node.Properties & (OpProperties.kCanWrite | OpProperties.kCall)) != 0)
        {
            MarkPossibleSideEffect(node);
            // MarkPossibleSideEffect -> ResetBuilderCachedState: later checks
            // cannot resume before this node.
            _latestCheckpointedFrame = null;
        }
        return node;
    }

    /// <summary>
    /// MarkPossibleSideEffect: what a node that writes or calls makes
    /// unknown. A simple store (a field, an element, a context slot, the
    /// frame) changes no map and only the loaded values of its own key, which
    /// then holds the stored value; anything else (calls, map transitions)
    /// clears the unstable maps and every loaded value.
    /// </summary>
    void MarkPossibleSideEffect(Node node)
    {
        KnownNodeAspects known = _frame.Known;
        if ((node.Properties & OpProperties.kCall) == 0)
        {
            switch (node.Opcode)
            {
                case Opcode.StoreTaggedField:
                case Opcode.StoreDoubleField:
                    known.ForgetPropertyKey(node.Int0);
                    _info.RecordLoopEffect(propertyKey: node.Int0);
                    known.LoadedProperties[(node.Inputs[0], node.Int0)] = node.Inputs[1];
                    return;
                case Opcode.StoreContextSlot:
                    known.ForgetContextSlot(node.Int0);
                    _info.RecordLoopEffect(contextSlot: node.Int0);
                    known.LoadedContextSlots[(node.Inputs[0], node.Int1, node.Int0)] = node.Inputs[1];
                    return;
                case Opcode.MaybeGrowFastElements:
                case Opcode.UpdateJSArrayLength:
                    foreach (int key in (ReadOnlySpan<int>)[PropertyKeys.kElements, PropertyKeys.kJSArrayLength, PropertyKeys.kFixedArrayLength])
                    {
                        known.ForgetPropertyKey(key);
                        _info.RecordLoopEffect(propertyKey: key);
                    }
                    return;
                case Opcode.TransitionElementsKind when node.Obj1 is Map[] sources:
                    // V8: only objects that may have a source map change their
                    // map, and their elements may be reallocated (Smi to double).
                    known.ClearMapsIntersecting(sources);
                    foreach (int key in (ReadOnlySpan<int>)[PropertyKeys.kElements, PropertyKeys.kFixedArrayLength])
                    {
                        known.ForgetPropertyKey(key);
                        _info.RecordLoopEffect(propertyKey: key);
                    }
                    _info.RecordLoopEffect(transitionSources: sources);
                    return;
                case Opcode.StoreMapTransition:
                    // A transition of a non-prototype object (the feedback's map is
                    // not a prototype map): what the default clears, but no
                    // prototype chain changes (the checked validity cells hold).
                    _forInState.ReceiverNeedsMapCheck = true;
                    _mayHaveChangedMaps = true;
                    known.ClearUnstableMaps(keepUnescapedAllocations: true);
                    known.ClearLoaded(keepValidityCells: true);
                    _info.RecordLoopEffect(clearsAll: true);
                    return;
                case Opcode.StorePropertyCellValue:
                    known.ForgetPropertyKey(PropertyKeys.kPropertyCellValue);
                    _info.RecordLoopEffect(propertyKey: PropertyKeys.kPropertyCellValue);
                    known.LoadedProperties[(GetConstant(JSValue.FromObject((PropertyCell)node.Obj0!)), PropertyKeys.kPropertyCellValue)] =
                        node.Inputs[0];
                    return;
                case Opcode.StoreFixedArrayElement:
                case Opcode.StoreFixedDoubleArrayElement:
                case Opcode.StoreTypedArrayElement:
                case Opcode.StoreRegister:
                case Opcode.EnterInlinedFrame:
                case Opcode.StoreGeneratorContinuation:
                case Opcode.GeneratorStore:
                    return;
            }
        }
        known.ClearUnstableMaps(keepUnescapedAllocations: true);
        known.ClearLoaded();
        _info.RecordLoopEffect(clearsAll: true);
        // ResetBuilderCachedState<is_possible_map_change>.
        _forInState.ReceiverNeedsMapCheck = true;
        _mayHaveChangedMaps = true;
    }

    /// <summary>A load of <paramref name="key"/> of <paramref name="obj"/>: the known value, or the new load (recorded).</summary>
    ValueNode BuildLoadProperty(ValueNode obj, int key, Func<ValueNode> build)
    {
        if (_frame.Known.LoadedProperties.TryGetValue((obj, key), out ValueNode? known)) return known;
        ValueNode value = build();
        _frame.Known.LoadedProperties[(obj, key)] = value;
        return value;
    }

    ValueNode GetRootConstant(RootIndex index) => _graph.GetRootConstant(index);
    ValueNode GetSmiConstant(int value) => _graph.GetSmiConstant(value);
    ValueNode GetInt32Constant(int value) => _graph.GetInt32Constant(value);
    ValueNode GetFloat64Constant(double value) => _graph.GetFloat64Constant(value);
    ValueNode GetBooleanConstant(bool value) => _graph.GetBooleanConstant(value);
    ValueNode GetConstant(JSValue value) => _graph.GetConstant(value);

    // ---- Deopt frames ---------------------------------------------------------------------------------

    ValueNode ClosureNode => _unit.Closure!;

    /// <summary>
    /// Records the frame at the start of a bytecode. The eager deopt
    /// checkpoint (GetLatestCheckpointedFrame) is kept across bytecodes until
    /// a side effect or a merge, as V8 does: a deopt then resumes at an
    /// earlier bytecode and re-executes the side-effect-free ones since, and
    /// the checks share one frame state (and one deopt exit).
    /// </summary>
    void Checkpoint()
    {
        Array.Copy(_frame.Values, _frameAtBytecodeStart, _frameAtBytecodeStart.Length);
    }

    /// <summary>GetLatestCheckpointedFrame: the frame at the start of the current bytecode.</summary>
    DeoptFrame GetLatestCheckpointedFrame()
    {
        if (_latestCheckpointedFrame is not null) return _latestCheckpointedFrame;
        int offset = _it.CurrentOffset();
        BytecodeLivenessState liveness = _analysis.GetInLivenessFor(offset);
        var values = new List<(Register, ValueNode)>();
        for (int slot = 0; slot < _frameAtBytecodeStart.Length; slot++)
        {
            if (!InterpreterFrameState.IsLive(_unit, liveness, slot)) continue;
            ValueNode? v = _frameAtBytecodeStart[slot];
            if (v is null) continue;
            values.Add((InterpreterFrameState.RegisterOf(_unit, slot), v));
        }
        AppendExtraArguments(values);
        return _latestCheckpointedFrame = new InterpretedDeoptFrame(_unit, offset, _it.NextOffset(), values.ToArray(),
            ClosureNode, _callerDeoptFrame) { VirtualObjects = _frame.Known.VirtualObjects };
    }

    /// <summary>
    /// GetDeoptFrameForLazyDeopt: the frame after the current bytecode, minus
    /// its result location (filled from the node's result).
    /// </summary>
    DeoptFrame GetDeoptFrameForLazyDeopt()
    {
        int offset = _it.CurrentOffset();
        BytecodeLivenessState liveness = _analysis.GetOutLivenessFor(offset);
        var values = new List<(Register, ValueNode)>();
        int accumulatorSlot = InterpreterFrameState.AccumulatorSlot(_unit);
        bool resultInAccumulator = _lazyResultLocation == Register.VirtualAccumulator();
        int resultSlot = InterpreterFrameState.SlotOf(_unit, _lazyResultLocation);
        for (int slot = 0; slot < _frameAtBytecodeStart.Length; slot++)
        {
            if (!InterpreterFrameState.IsLive(_unit, liveness, slot)) continue;
            if (slot == accumulatorSlot && resultInAccumulator) continue;
            if (!resultInAccumulator && slot >= resultSlot && slot < resultSlot + _lazyResultSize) continue;
            // The registers after the bytecode are the ones before it, except
            // its outputs, which are the result location.
            ValueNode? v = slot == accumulatorSlot ? _frameAtBytecodeStart[slot] : _frameAtBytecodeStart[slot];
            if (v is null) continue;
            values.Add((InterpreterFrameState.RegisterOf(_unit, slot), v));
        }
        AppendExtraArguments(values);
        return new InterpretedDeoptFrame(_unit, offset, _it.NextOffset(), values.ToArray(), ClosureNode, _callerDeoptFrame)
        {
            VirtualObjects = _frame.Known.VirtualObjects,
        };
    }

    /// <summary>
    /// The frame of this function at the current call bytecode, as the parent
    /// of an inlined callee (the callee's return value goes to the accumulator).
    /// </summary>
    DeoptFrame GetDeoptFrameForInlinedCall()
    {
        int offset = _it.CurrentOffset();
        BytecodeLivenessState liveness = _analysis.GetOutLivenessFor(offset);
        var values = new List<(Register, ValueNode)>();
        int accumulatorSlot = InterpreterFrameState.AccumulatorSlot(_unit);
        for (int slot = 0; slot < _frameAtBytecodeStart.Length; slot++)
        {
            if (slot == accumulatorSlot) continue;
            if (!InterpreterFrameState.IsLive(_unit, liveness, slot)) continue;
            ValueNode? v = _frameAtBytecodeStart[slot];
            if (v is null) continue;
            values.Add((InterpreterFrameState.RegisterOf(_unit, slot), v));
        }
        AppendExtraArguments(values);
        return new InterpretedDeoptFrame(_unit, offset, _it.NextOffset(), values.ToArray(), ClosureNode, _callerDeoptFrame)
        {
            VirtualObjects = _frame.Known.VirtualObjects,
        };
    }

    /// <summary>EmitUnconditionalDeopt: the rest of the path is dead.</summary>
    void EmitUnconditionalDeopt(DeoptimizeReason reason)
    {
        var deopt = new ControlNode(Opcode.Deopt) { Reason = reason };
        deopt.EagerDeoptInfo = NewEagerDeoptInfo(reason);
        FinishBlock(deopt);
    }

    // The call feedback of the builtin call being reduced (current_speculation_feedback_)
    // and its speculation mode (current_speculation_mode_).
    FeedbackVector? _speculationVector;
    int _speculationSlot = -1;
    SpeculationMode _speculationMode = SpeculationMode.kAllowSpeculation;

    EagerDeoptInfo NewEagerDeoptInfo(DeoptimizeReason reason) => new(GetLatestCheckpointedFrame(), reason)
    {
        FeedbackToUpdate = _speculationVector,
        FeedbackSlotToUpdate = _speculationSlot,
    };

    /// <summary>
    /// An unconditional deopt in the middle of a bytecode's reduction: the
    /// rest of the bytecode is dead (V8 returns ReduceResult::DoneWithAbort).
    /// </summary>
    void EmitUnconditionalDeoptAndAbort(DeoptimizeReason reason)
    {
        EmitUnconditionalDeopt(reason);
        throw new AbortBytecodeException();
    }

    /// <summary>Unwinds the current bytecode's visitor after an unconditional deopt.</summary>
    sealed class AbortBytecodeException : Exception
    {
    }

    // ---- Frame access ---------------------------------------------------------------------------------

    ValueNode LoadRegister(int operandIndex) => _frame.Get(_it.GetRegisterOperand(operandIndex));
    ValueNode GetAccumulator() => _frame.Accumulator;
    void SetAccumulator(ValueNode value) => _frame.Accumulator = value;
    void StoreRegister(Register r, ValueNode value)
    {
        _frame.Set(r, value);
        if (r.IsParameter && !r.IsFunctionClosure && !r.IsCurrentContext)
        {
            // A parameter assignment also goes to the frame (an inlined
            // function's too): function.arguments reads the frame's parameters
            // (V8 reads them from the optimized frame through the deopt
            // translation). The store is sunk to the next node that can
            // observe the frame (FlushDirtyParameters).
            int index = r.ToParameterIndex();
            if (index < 64)
            {
                _frame.DirtyParameters |= 1UL << index;
                return;
            }
            AddNewNode(new Node(Opcode.StoreRegister) { Inputs = [GetTaggedValue(value)], Int0 = r.Index });
        }
    }

    /// <summary>
    /// Whether a node can observe the frame's parameter slots: it calls out
    /// (function.arguments of this frame, a stack walk), throws, or reads the
    /// frame (arguments objects, builtins that take registers).
    /// </summary>
    /// <remarks>
    /// The loop interrupt check (HandleNoHeapWritesInterrupt) does not count:
    /// the interrupts it serves (termination, code installation) run no
    /// JavaScript, and in loops without calls a pending one deoptimizes.
    /// </remarks>
    static bool ObservesFrameParameters(Node node) =>
        node.Opcode == Opcode.CallBuiltin && node.Obj0 is not CallBuiltinInfo { NoFrame: true } ||
        node.Opcode is Opcode.LoadRegister or Opcode.EnterInlinedFrame or Opcode.GeneratorStore ||
        node.Opcode is not (Opcode.StoreRegister or Opcode.HandleNoHeapWritesInterrupt) &&
        (node.Properties & (OpProperties.kCall | OpProperties.kCanThrow | OpProperties.kLazyDeopt)) != 0;

    /// <summary>
    /// V8Sharp: writes the parameters assigned since the last write into the
    /// frame's parameter slots (StoreRegister). Deviation: V8 keeps assigned
    /// parameters only in the optimized frame and reads them for
    /// function.arguments through the deopt translation; V8Sharp's stack
    /// walker reads the interpreter frame, so an assignment is written there
    /// before the next node that can observe it, rather than at every
    /// assignment (a loop that assigns a parameter and calls nothing keeps it
    /// in an IL local).
    /// </summary>
    void FlushDirtyParameters()
    {
        ulong dirty = _frame.DirtyParameters;
        _frame.DirtyParameters = 0;
        for (int i = 0; dirty != 0; i++, dirty >>= 1)
        {
            if ((dirty & 1) == 0) continue;
            Register r = Register.FromParameterIndex(i);
            ValueNode? value = _frame.TryGet(r);
            if (value is null) continue;
            AddNewNode(new Node(Opcode.StoreRegister) { Inputs = [GetTaggedValue(value)], Int0 = r.Index });
        }
    }

    /// <summary>
    /// BuildTestUndetectable with MaglevReducer::TryFoldTestUndetectable: an
    /// untagged number or a receiver (under the NoUndetectableObjects
    /// protector) is not undetectable; with the protector, only null and
    /// undefined are.
    /// </summary>
    ValueNode BuildTestUndetectable(ValueNode value)
    {
        if (value.Representation != ValueRepresentation.kTagged) return GetBooleanConstant(false);
        if (value.IsConstant)
        {
            JSValue c = value.ConstantValue();
            return GetBooleanConstant(c.IsNullOrUndefined || c.HeapObjectOrNull is JSReceiver r && r.Map.IsUndetectable);
        }
        bool noUndetectable = _info.DependOnProtector(Protectors.IsNoUndetectableObjectsIntact(Isolate), "NoUndetectableObjects");
        if (noUndetectable && !NodeTypes.CanBe(GetType(value), NodeType.kNullOrUndefined)) return GetBooleanConstant(false);
        return AddNewNode(new ValueNode(Opcode.TestUndetectable, ValueRepresentation.kTagged)
        {
            Inputs = [value],
            Type = NodeType.kBoolean,
            Int0 = noUndetectable ? 1 : 0,
        });
    }

    NodeType GetType(ValueNode node) => _frame.Known.GetType(node);
    bool CheckType(ValueNode node, NodeType type) => NodeTypes.Is(GetType(node), type);
    void EnsureType(ValueNode node, NodeType type) => _frame.Known.EnsureType(node, type);

    // ---- Conversions (GetInt32 / GetFloat64 / GetTaggedValue ...) ------------------------------------

    ValueNode AddConversion(Opcode opcode, ValueRepresentation repr, ValueNode input, NodeType type = NodeType.kUnknown,
        OpProperties properties = OpProperties.kNone, DeoptimizeReason reason = DeoptimizeReason.kUnknown, int int0 = 0) =>
        AddNewNode(new ValueNode(opcode, repr) { Inputs = [input], Type = type, Properties = properties, Int0 = int0 }, reason);

    /// <summary>GetTaggedValue.</summary>
    internal ValueNode GetTaggedValue(ValueNode value)
    {
        switch (value.Representation)
        {
            case ValueRepresentation.kTagged:
                return value;
            case ValueRepresentation.kInt32:
            {
                if (value.IsConstant && value.TryGetInt32Constant(out int c)) return GetSmiConstant(c);
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.TaggedAlternative ??= AddConversion(Opcode.Int32ToNumber, ValueRepresentation.kTagged, value, NodeType.kNumber);
            }
            case ValueRepresentation.kUint32:
            {
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.TaggedAlternative ??= AddConversion(Opcode.Uint32ToNumber, ValueRepresentation.kTagged, value, NodeType.kNumber);
            }
            case ValueRepresentation.kFloat64:
            {
                if (value.Opcode == Opcode.Float64Constant) return GetConstant(JSValue.FromNumber(value.Double0));
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.TaggedAlternative ??= AddConversion(Opcode.Float64ToTagged, ValueRepresentation.kTagged, value, NodeType.kNumber);
            }
            case ValueRepresentation.kHoleyFloat64:
            {
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.TaggedAlternative ??= AddConversion(Opcode.HoleyFloat64ToTagged, ValueRepresentation.kTagged, value);
            }
            default:
                throw new MaglevBailoutException("cannot tag " + value.Representation);
        }
    }

    /// <summary>
    /// The tagged value of <paramref name="value"/> for a phi input from
    /// <paramref name="predecessor"/>: an untagged value is tagged at the end
    /// of the predecessor block (V8: the merge's EnsureTagged).
    /// </summary>
    internal bool IsTracing => _info.IsTracing;

    /// <summary>An input for a phi whose value no path uses (a dropped virtual object's field).</summary>
    internal ValueNode GetUndefinedForPhi() => GetRootConstant(RootIndex.kUndefinedValue);

    internal ValueNode GetTaggedValueForPhi(ValueNode value, BasicBlock predecessor)
    {
        // A phi input escapes an allocation (the phi is another name for it).
        EscapeDuringBuild(value);
        if (value.Representation == ValueRepresentation.kTagged) return value;
        if (value.IsConstant) return GetConstant(value.ConstantValue());
        Opcode op = value.Representation switch
        {
            ValueRepresentation.kInt32 => Opcode.Int32ToNumber,
            ValueRepresentation.kUint32 => Opcode.Uint32ToNumber,
            ValueRepresentation.kFloat64 => Opcode.Float64ToTagged,
            ValueRepresentation.kHoleyFloat64 => Opcode.HoleyFloat64ToTagged,
            _ => throw new MaglevBailoutException("cannot tag phi input"),
        };
        // Reuse a tagging of the same value in that block.
        foreach (Node n in predecessor.Nodes)
        {
            if (n.Opcode == op && n is ValueNode v && ReferenceEquals(v.Inputs[0], value)) return v;
        }
        var tagged = new ValueNode(op, ValueRepresentation.kTagged)
        {
            Inputs = [value],
            Id = _graph.NewNodeId(),
            Unit = _unit,
            Type = op == Opcode.HoleyFloat64ToTagged ? NodeType.kUnknown : NodeType.kNumber,
        };
        predecessor.Nodes.Add(tagged);
        return tagged;
    }

    /// <summary>GetInt32: an Int32 value, deoptimizing if the value is not an int32.</summary>
    ValueNode GetInt32(ValueNode value)
    {
        if (value.TryGetInt32Constant(out int constant) && value.IsConstant) return GetInt32Constant(constant);
        switch (value.Representation)
        {
            case ValueRepresentation.kInt32:
                return value;
            case ValueRepresentation.kUint32:
            {
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.Int32Alternative ??= AddConversion(Opcode.CheckedUint32ToInt32, ValueRepresentation.kInt32, value,
                    NodeType.kNumber, OpProperties.kEagerDeopt, DeoptimizeReason.kNotInt32);
            }
            case ValueRepresentation.kFloat64:
            case ValueRepresentation.kHoleyFloat64:
            {
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.Int32Alternative ??= AddConversion(Opcode.CheckedFloat64ToInt32, ValueRepresentation.kInt32, value,
                    NodeType.kNumber, OpProperties.kEagerDeopt, DeoptimizeReason.kNotInt32);
            }
            default:
            {
                if (value.IsConstant) EmitUnconditionalDeoptAndAbort(DeoptimizeReason.kNotASmi);
                if (value.Opcode is Opcode.Int32ToNumber) return value.Inputs[0];
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                if (info.Int32Alternative is { } alt) return alt;
                // A value known to be a Smi (a Smi field's value) needs no check.
                ValueNode untagged = NodeTypes.Is(GetType(value), NodeType.kSmi)
                    ? AddConversion(Opcode.UnsafeSmiUntag, ValueRepresentation.kInt32, value, NodeType.kSmi)
                    : AddConversion(Opcode.CheckedSmiUntag, ValueRepresentation.kInt32, value, NodeType.kSmi,
                        OpProperties.kEagerDeopt, DeoptimizeReason.kNotASmi);
                info = _frame.Known.GetOrCreateInfoFor(value);
                info.Int32Alternative = untagged;
                info.Type &= NodeType.kNumber;
                return untagged;
            }
        }
    }

    /// <summary>
    /// Select (MaglevSubGraphBuilder): a diamond inside the current bytecode.
    /// <paramref name="branch"/> ends the current block; its true successor
    /// computes <paramref name="ifTrue"/>, its false one
    /// <paramref name="ifFalse"/>, and the merge's phi is the result. The
    /// frame does not change, so only the known node aspects are merged.
    /// </summary>
    ValueNode Select(ControlNode branch, Func<ValueNode> ifTrue, Func<ValueNode> ifFalse)
    {
        // (The branches share the frame: no parameter stays dirty in one of them only.)
        FlushDirtyParameters();
        BasicBlock predecessor = _currentBlock!;
        KnownNodeAspects known = _frame.Known.Clone();
        FinishBlock(branch);

        BasicBlock trueBlock = StartNewBlock(predecessor);
        branch.Target = trueBlock;
        ValueNode trueValue = GetTaggedValue(ifTrue());
        BasicBlock trueEnd = _currentBlock!;
        var trueJump = new ControlNode(Opcode.Jump);
        FinishBlock(trueJump);
        KnownNodeAspects trueKnown = _frame.Known;

        _frame.Known = known;
        BasicBlock falseBlock = StartNewBlock(predecessor);
        branch.FalseTarget = falseBlock;
        ValueNode falseValue = GetTaggedValue(ifFalse());
        BasicBlock falseEnd = _currentBlock!;
        var falseJump = new ControlNode(Opcode.Jump);
        FinishBlock(falseJump);

        BasicBlock merge = StartNewBlock(trueEnd);
        merge.Predecessors.Add(falseEnd);
        trueJump.Target = merge;
        falseJump.Target = merge;
        trueKnown.Merge(_frame.Known);
        _frame.Known = trueKnown;
        if (ReferenceEquals(trueValue, falseValue)) return trueValue;
        var phi = new Phi(Register.VirtualAccumulator(), Cursor)
        {
            Id = _graph.NewNodeId(),
            Type = NodeTypes.Union(GetType(trueValue), GetType(falseValue)),
            Block = merge,
            Unit = _unit,
        };
        EscapeDuringBuild(trueValue);
        EscapeDuringBuild(falseValue);
        phi.InputList.Add(trueValue);
        phi.InputList.Add(falseValue);
        merge.Phis.Add(phi);
        return phi;
    }

    /// <summary>
    /// The Float64 operand of an arithmetic operation. A hole loaded from
    /// holey double elements as undefined (HoleyFloat64ToTagged) is its NaN
    /// here, without a check: ToNumber(undefined) is NaN, and arithmetic
    /// gives NaN for any NaN input (V8: HoleyFloat64ToMaybeNanFloat64).
    /// Comparisons and stores still see undefined.
    /// </summary>
    ValueNode GetFloat64ForArithmetic(ValueNode value, NodeType allowed)
    {
        if (value.Opcode == Opcode.HoleyFloat64ToTagged && value.Inputs[0].Representation == ValueRepresentation.kHoleyFloat64)
        {
            return value.Inputs[0];
        }
        return GetFloat64(value, allowed);
    }

    /// <summary>
    /// GetInt32ElementIndex: the int32 index of a key: Smis and int32s as they
    /// are, other values through CheckedObjectToIndex (integral numbers and
    /// array index strings; others deoptimize).
    /// </summary>
    ValueNode GetInt32ElementIndex(ValueNode key)
    {
        if (key.Representation != ValueRepresentation.kTagged || key.IsConstant) return GetInt32(key);
        if (key.Opcode is Opcode.Int32ToNumber) return key.Inputs[0];
        if (CheckType(key, NodeType.kNumber)) return GetInt32(key);
        NodeInfo info = _frame.Known.GetOrCreateInfoFor(key);
        if (info.Int32Alternative is { } alt) return alt;
        return AddNewNode(new ValueNode(Opcode.CheckedObjectToIndex, ValueRepresentation.kInt32)
        {
            Inputs = [key],
            Properties = OpProperties.kEagerDeopt,
            Type = NodeType.kSmi,
        }, DeoptimizeReason.kNotInt32);
    }

    /// <summary>GetFloat64ForToNumber: a Float64 value, deoptimizing unless the value has <paramref name="allowed"/> type.</summary>
    ValueNode GetFloat64(ValueNode value, NodeType allowed = NodeType.kNumber)
    {
        switch (value.Representation)
        {
            case ValueRepresentation.kFloat64:
                return value;
            case ValueRepresentation.kHoleyFloat64:
            {
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.Float64Alternative ??= AddConversion(Opcode.CheckedHoleyFloat64ToFloat64, ValueRepresentation.kFloat64,
                    value, NodeType.kNumber, OpProperties.kEagerDeopt, DeoptimizeReason.kHole);
            }
            case ValueRepresentation.kInt32:
            {
                if (value.IsConstant && value.TryGetInt32Constant(out int c)) return GetFloat64Constant(c);
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.Float64Alternative ??= AddConversion(Opcode.ChangeInt32ToFloat64, ValueRepresentation.kFloat64, value,
                    NodeType.kNumber);
            }
            case ValueRepresentation.kUint32:
            {
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                return info.Float64Alternative ??= AddConversion(Opcode.ChangeUint32ToFloat64, ValueRepresentation.kFloat64, value,
                    NodeType.kNumber);
            }
            default:
            {
                // A Smi (known, or assumed from kSignedSmall feedback): the float64
                // value of its int32 untagging.
                if (!value.IsConstant && (allowed == NodeType.kSmi || NodeTypes.Is(GetType(value), NodeType.kSmi)))
                {
                    return GetFloat64(GetInt32(value));
                }
                if (value.IsConstant)
                {
                    if (value.TryGetFloat64Constant(out double d)) return GetFloat64Constant(d);
                    JSValue c = value.ConstantValue();
                    if (c.IsOddball && !c.IsTheHole && NodeTypes.Is(NodeTypes.ForConstant(c), allowed))
                    {
                        return GetFloat64Constant(OddballToNumber(c));
                    }
                    if (c.IsUndefined && NodeTypes.Is(NodeType.kUndefined, allowed)) return GetFloat64Constant(double.NaN);
                    EmitUnconditionalDeoptAndAbort(DeoptimizeReason.kNotANumber);
                }
                if (value.Opcode is Opcode.Int32ToNumber) return GetFloat64(value.Inputs[0], allowed);
                if (value.Opcode is Opcode.Float64ToTagged) return value.Inputs[0];
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                if (info.Float64Alternative is { } alt) return alt;
                // The ToNumber of an oddball is not the value (a store must not store it).
                if (allowed != NodeType.kNumber && info.NumberOrOddballFloat64Alternative is { } oddballAlt) return oddballAlt;
                if (info.Int32Alternative is { } i32)
                {
                    return info.Float64Alternative = AddConversion(Opcode.ChangeInt32ToFloat64, ValueRepresentation.kFloat64, i32,
                        NodeType.kNumber);
                }
                bool number = NodeTypes.Is(GetType(value), NodeType.kNumber);
                ValueNode untagged = number
                    ? AddConversion(Opcode.UnsafeNumberToFloat64, ValueRepresentation.kFloat64, value, NodeType.kNumber)
                    : AddConversion(Opcode.CheckedNumberOrOddballToFloat64, ValueRepresentation.kFloat64, value, NodeType.kNumber,
                        OpProperties.kEagerDeopt,
                        allowed == NodeType.kNumber ? DeoptimizeReason.kNotANumber : DeoptimizeReason.kNotANumberOrOddball,
                        (int)allowed);
                info = _frame.Known.GetOrCreateInfoFor(value);
                if (number || allowed == NodeType.kNumber)
                {
                    info.Float64Alternative = untagged;
                    info.Type &= NodeType.kNumber;
                }
                else
                {
                    info.NumberOrOddballFloat64Alternative = untagged;
                }
                return untagged;
            }
        }
    }

    /// <summary>GetTruncatedInt32ForToNumber: ToInt32 of a number (or oddball), deoptimizing otherwise.</summary>
    ValueNode GetTruncatedInt32ForToNumber(ValueNode value, NodeType allowed)
    {
        switch (value.Representation)
        {
            case ValueRepresentation.kInt32:
                return value;
            case ValueRepresentation.kUint32:
            case ValueRepresentation.kFloat64:
            case ValueRepresentation.kHoleyFloat64:
            {
                if (value.IsConstant && value.TryGetFloat64Constant(out double c))
                {
                    return GetInt32Constant(Base.Numbers.Conversions.DoubleToInt32(c));
                }
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                if (info.TruncatedInt32Alternative is { } alt) return alt;
                // TruncateHoleyFloat64ToInt32: the hole is a NaN, which truncates to 0
                // like ToNumber(undefined), so no hole check.
                ValueNode f64 = value.Representation == ValueRepresentation.kUint32 ? GetFloat64(value) : value;
                return info.TruncatedInt32Alternative = AddConversion(Opcode.TruncateFloat64ToInt32, ValueRepresentation.kInt32, f64,
                    NodeType.kNumber);
            }
            default:
            {
                if (value.IsConstant)
                {
                    if (value.TryGetFloat64Constant(out double d)) return GetInt32Constant(Base.Numbers.Conversions.DoubleToInt32(d));
                    JSValue c = value.ConstantValue();
                    if ((c.IsOddball || c.IsUndefined) && !c.IsTheHole && NodeTypes.Is(NodeTypes.ForConstant(c), allowed))
                    {
                        return GetInt32Constant(Base.Numbers.Conversions.DoubleToInt32(OddballToNumber(c)));
                    }
                    EmitUnconditionalDeoptAndAbort(DeoptimizeReason.kNotANumber);
                }
                if (value.Opcode is Opcode.Int32ToNumber) return value.Inputs[0];
                NodeInfo info = _frame.Known.GetOrCreateInfoFor(value);
                if (info.Int32Alternative is { } i32) return i32;
                if (info.TruncatedInt32Alternative is { } alt) return alt;
                // Smi untagging is cached as an int32 alternative (and deopts on
                // anything else when kSignedSmall feedback assumed a Smi).
                if (allowed == NodeType.kSmi || NodeTypes.Is(GetType(value), NodeType.kSmi)) return GetInt32(value);
                if (info.Float64Alternative is { } f64)
                {
                    return info.TruncatedInt32Alternative = AddConversion(Opcode.TruncateFloat64ToInt32, ValueRepresentation.kInt32,
                        f64, NodeType.kNumber);
                }
                ValueNode truncated = AddConversion(Opcode.TruncateCheckedNumberOrOddballToInt32, ValueRepresentation.kInt32, value,
                    NodeType.kNumber, OpProperties.kEagerDeopt,
                    allowed == NodeType.kNumber ? DeoptimizeReason.kNotANumber : DeoptimizeReason.kNotANumberOrOddball, (int)allowed);
                _frame.Known.GetOrCreateInfoFor(value).TruncatedInt32Alternative = truncated;
                return truncated;
            }
        }
    }

    /// <summary>ToNumber of an oddball constant (undefined is not an Oddball in V8Sharp).</summary>
    static double OddballToNumber(JSValue c) => c.IsUndefined ? double.NaN : ((Oddball)c.Object).ToNumberValue;

    // ---- Checks ------------------------------------------------------------------------------------------

    Node AddCheck(Opcode opcode, ValueNode input, DeoptimizeReason reason, object? obj0 = null, int int0 = 0, int int1 = 0) =>
        AddNewNode(new Node(opcode) { Inputs = [input], Obj0 = obj0, Int0 = int0, Int1 = int1, Properties = OpProperties.kEagerDeopt }, reason);

    /// <summary>BuildCheckSmi.</summary>
    void BuildCheckSmi(ValueNode value)
    {
        if (CheckType(value, NodeType.kSmi)) return;
        if (value.Representation != ValueRepresentation.kTagged)
        {
            // An untagged int32 is a Smi only in the Smi range (V8 elides the
            // check when the value's range is known to be in it).
            ValueNode int32 = GetInt32(value);
            if (!IsInSmiRange(int32)) AddCheck(Opcode.CheckInt32IsSmi, int32, DeoptimizeReason.kNotASmi);
            return;
        }
        AddCheck(Opcode.CheckSmi, value, DeoptimizeReason.kNotASmi);
        EnsureType(value, NodeType.kSmi);
    }

    /// <summary>
    /// Whether an int32 node is in the Smi range by its static range (the
    /// ranges of maglev-range.h for constants, masks and shifts): a mask with a
    /// non-negative constant below 2^30, an arithmetic shift right by at least
    /// one, a logical shift right by at least two.
    /// </summary>
    static bool IsInSmiRange(ValueNode v)
    {
        const int kSmiMax = (1 << 30) - 1, kSmiMin = -(1 << 30);
        if (v.IsConstant) return v.TryGetInt32Constant(out int c) && c >= kSmiMin && c <= kSmiMax;
        switch (v.Opcode)
        {
            case Opcode.Int32BitwiseAnd:
                foreach (ValueNode input in v.Inputs)
                {
                    if (input.IsConstant && input.TryGetInt32Constant(out int mask) && mask >= 0 && mask <= kSmiMax) return true;
                }
                return false;
            case Opcode.Int32ShiftRight:
                return v.Inputs[1].IsConstant && v.Inputs[1].TryGetInt32Constant(out int sar) && (sar & 31) >= 1;
            case Opcode.Int32ShiftRightLogical:
                return v.Inputs[1].IsConstant && v.Inputs[1].TryGetInt32Constant(out int shr) && (shr & 31) >= 2;
            default:
                return false;
        }
    }

    /// <summary>BuildCheckNumber.</summary>
    void BuildCheckNumber(ValueNode value)
    {
        if (value.Representation != ValueRepresentation.kTagged || CheckType(value, NodeType.kNumber)) return;
        AddCheck(Opcode.CheckNumber, value, DeoptimizeReason.kNotANumber);
        EnsureType(value, NodeType.kNumber);
    }

    /// <summary>BuildCheckHeapObject.</summary>
    void BuildCheckHeapObject(ValueNode value)
    {
        if (value.Representation != ValueRepresentation.kTagged) EmitUnconditionalDeoptAndAbort(DeoptimizeReason.kSmi);
        // (Not a number: numbers do not fit HeapObject representation in V8Sharp.)
        if (CheckType(value, NodeType.kAnyHeapObject & ~NodeType.kHeapNumber)) return;
        AddCheck(Opcode.CheckHeapObject, value, DeoptimizeReason.kSmi);
        EnsureType(value, NodeType.kAnyHeapObject & ~NodeType.kHeapNumber);
    }

    /// <summary>BuildCheckString.</summary>
    void BuildCheckString(ValueNode value)
    {
        if (value.Representation != ValueRepresentation.kTagged) EmitUnconditionalDeoptAndAbort(DeoptimizeReason.kNotAString);
        if (CheckType(value, NodeType.kString)) return;
        AddCheck(Opcode.CheckString, value, DeoptimizeReason.kNotAString);
        EnsureType(value, NodeType.kString);
    }

    /// <summary>BuildCheckSymbol.</summary>
    void BuildCheckSymbol(ValueNode value)
    {
        if (value.Representation != ValueRepresentation.kTagged) EmitUnconditionalDeoptAndAbort(DeoptimizeReason.kNotASymbol);
        if (CheckType(value, NodeType.kSymbol)) return;
        AddCheck(Opcode.CheckSymbol, value, DeoptimizeReason.kNotASymbol);
        EnsureType(value, NodeType.kSymbol);
    }

    /// <summary>BuildCheckValue: the value is this exact object.</summary>
    /// <summary>
    /// BuildCheckInternalizedStringValueOrByReference: the key is the name, an
    /// equal string, or the primitive whose ToString is the name ("undefined",
    /// "null", "true", "false"), which the keyed IC also handled
    /// (CheckValueEqualsString; the primitive test of V8's Select is part of
    /// the check node).
    /// </summary>
    void BuildCheckInternalizedStringValueOrByReference(ValueNode value, JSString expected, DeoptimizeReason reason)
    {
        if (value.Representation != ValueRepresentation.kTagged) EmitUnconditionalDeoptAndAbort(reason);
        string s = expected.ToString();
        JSValue primitive = s switch
        {
            "undefined" => JSValue.Undefined,
            "null" => JSValue.Null,
            "true" => JSValue.True,
            "false" => JSValue.False,
            _ => JSValue.TheHole,
        };
        if (value.Opcode is Opcode.Constant or Opcode.RootConstant)
        {
            JSValue c = value.ConstantValue();
            if (c.HeapObjectOrNull is JSString cs && JSString.Equals(cs, expected)) return;
            if (!primitive.IsTheHole && c.IsIdenticalTo(primitive)) return;
            EmitUnconditionalDeoptAndAbort(reason);
        }
        AddNewNode(new Node(Opcode.CheckValueEqualsString)
        {
            Inputs = [value],
            Obj0 = expected,
            Value0 = primitive,
            Properties = OpProperties.kEagerDeopt,
        }, reason);
        if (primitive.IsTheHole) EnsureType(value, NodeType.kString);
    }

    void BuildCheckValue(ValueNode value, HeapObject expected, DeoptimizeReason reason)
    {
        if (value.Representation != ValueRepresentation.kTagged) EmitUnconditionalDeoptAndAbort(reason);
        if (value.Opcode == Opcode.Constant)
        {
            if (ReferenceEquals(value.Value0.HeapObjectOrNull, expected)) return;
            EmitUnconditionalDeoptAndAbort(reason);
        }
        AddCheck(Opcode.CheckValue, value, reason, expected);
        EnsureType(value, NodeTypes.ForConstant(expected));
    }

    /// <summary>
    /// BuildCheckMaps: the object has one of <paramref name="maps"/>. Elided
    /// when the known maps are a subset; the known maps become the checked ones.
    /// </summary>
    void BuildCheckMaps(ValueNode obj, Map[] maps)
    {
        if (obj.Representation != ValueRepresentation.kTagged) EmitUnconditionalDeoptAndAbort(DeoptimizeReason.kWrongMap);
        NodeInfo? info = _frame.Known.TryGetInfoFor(obj);
        if (info?.PossibleMaps is { } known)
        {
            bool subset = true;
            foreach (Map m in known)
            {
                if (Array.IndexOf(maps, m) < 0)
                {
                    subset = false;
                    break;
                }
            }
            if (subset) return;
            // Only the intersection can pass.
            var intersection = new List<Map>();
            foreach (Map m in maps) if (Array.IndexOf(known, m) >= 0) intersection.Add(m);
            if (intersection.Count == 0) EmitUnconditionalDeoptAndAbort(DeoptimizeReason.kWrongMap);
        }
        if (obj.Opcode == Opcode.Constant)
        {
            // (Its map is read once: the main thread can change it.)
            if (obj.Value0.HeapObjectOrNull is JSReceiver r && r.Map is var constantMap && Array.IndexOf(maps, constantMap) >= 0 && constantMap.IsStable)
            {
                RecordStableMap(obj, constantMap);
                return;
            }
        }
        // CheckMapsWithMigrationAndDeopt (Int1 = 1) when the feedback had a
        // deprecated map without migration target (the code generator emits
        // CheckMapsWithMigration when a map is a migration target).
        AddCheck(Opcode.CheckMaps, obj, DeoptimizeReason.kWrongMap, maps, int1: _hasDeprecatedMapWithoutMigrationTarget ? 1 : 0);
        RecordKnownMaps(obj, maps);
    }

    /// <summary>A constant with a stable map keeps it. The dependency is there even if the map stops being stable meanwhile: then the code is not installed.</summary>
    void RecordStableMap(ValueNode obj, Map map)
    {
        _info.AddDependency(map, Objects.DependentCode.DependencyGroups.PrototypeCheck);
        RecordKnownMaps(obj, [map]);
    }

    void RecordKnownMaps(ValueNode obj, Map[] maps)
    {
        NodeInfo info = _frame.Known.GetOrCreateInfoFor(obj);
        info.PossibleMaps = maps;
        bool anyUnstable = false;
        NodeType type = NodeType.kNone;
        foreach (Map m in maps)
        {
            if (!m.IsStable) anyUnstable = true;
            type |= NodeTypes.ForMap(m);
        }
        info.AnyMapIsUnstable = anyUnstable;
        info.Type &= type == NodeType.kNone ? NodeType.kJSReceiver : type;
        // A stable map stays the object's map unless the code is deoptimized
        // (CompilationDependencies::DependOnStableMap).
        if (!anyUnstable)
        {
            foreach (Map m in maps) _info.AddDependency(m, Objects.DependentCode.DependencyGroups.PrototypeCheck);
        }
    }

    /// <summary>The maps a value is known to have on this path, or null.</summary>
    Map[]? KnownMaps(ValueNode obj) => _frame.Known.TryGetInfoFor(obj)?.PossibleMaps;

    // ---- Builtin calls (the generic nodes) --------------------------------------------------------------

    static readonly Dictionary<string, MethodInfo> s_baselineBuiltins = LoadBaselineBuiltins();
    static readonly Dictionary<string, MethodInfo> s_maglevBuiltins = LoadBuiltins(typeof(MaglevBuiltins));
    static readonly Dictionary<string, MethodInfo> s_baselineCalls = LoadBuiltins(typeof(BaselineCalls));

    /// <summary>A generic call node calling BaselineCalls.<paramref name="name"/> (the baseline tier's call bytecodes).</summary>
    ValueNode CallBaselineCalls(string name, ValueNode[] inputs, BuiltinArg[] args)
    {
        MethodInfo method = s_baselineCalls.TryGetValue(name, out MethodInfo? m) ? m
            : throw new MaglevBailoutException("no baseline call path " + name);
        for (int i = 0; i < inputs.Length; i++) inputs[i] = GetTaggedValue(inputs[i]);
        return BuildCallBuiltin(method, name, inputs, args, null, OpProperties.kGenericCall)!;
    }

    /// <summary>
    /// BaselineBuiltins, with the property and global accesses out of line:
    /// their entry points of the same name are the interpreter's, which inline
    /// the IC's dispatch. V8's generic nodes call the LoadIC, KeyedLoadIC ...
    /// builtins; a copy of the dispatch per site costs compile time and frame size.
    /// </summary>
    static Dictionary<string, MethodInfo> LoadBaselineBuiltins()
    {
        Dictionary<string, MethodInfo> result = LoadBuiltins(typeof(BaselineBuiltins));
        foreach (string name in (ReadOnlySpan<string>)["GetNamedProperty", "SetNamedProperty", "GetKeyedProperty", "SetKeyedProperty",
                     "LdaGlobal", "LdaGlobalInsideTypeof"])
        {
            result[name] = result[name + "Slow"];
        }
        return result;
    }

    static Dictionary<string, MethodInfo> LoadBuiltins(Type type)
    {
        var result = new Dictionary<string, MethodInfo>(StringComparer.Ordinal);
        foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.Static)) result[m.Name] = m;
        return result;
    }

    /// <summary>
    /// A CallBuiltin node calling BaselineBuiltins.<paramref name="name"/>
    /// (the generic operation of a bytecode, as the baseline compiler calls it).
    /// </summary>
    ValueNode? CallBaseline(string name, ValueNode[] inputs, BuiltinArg[] args,
        (Register, ValueNode)[]? registerStores = null, OpProperties properties = OpProperties.kGenericCall)
    {
        MethodInfo method = s_baselineBuiltins.TryGetValue(name, out MethodInfo? m) ? m
            : throw new MaglevBailoutException("no baseline builtin " + name);
        return BuildCallBuiltin(method, name, inputs, args, registerStores, properties);
    }

    /// <summary>A CallBuiltin node calling MaglevBuiltins.<paramref name="name"/>.</summary>
    ValueNode? CallMaglev(string name, ValueNode[] inputs, BuiltinArg[] args, OpProperties properties,
        DeoptimizeReason reason = DeoptimizeReason.kUnknown, NodeType type = NodeType.kUnknown)
    {
        MethodInfo method = s_maglevBuiltins.TryGetValue(name, out MethodInfo? m) ? m
            : throw new InvalidOperationException("no maglev builtin " + name);
        ValueNode? result = BuildCallBuiltin(method, name, inputs, args, null, properties, reason);
        if (result is not null && type != NodeType.kUnknown) result.Type = type;
        return result;
    }

    ValueNode? BuildCallBuiltin(MethodInfo method, string name, ValueNode[] inputs, BuiltinArg[] args,
        (Register, ValueNode)[]? registerStores, OpProperties properties, DeoptimizeReason reason = DeoptimizeReason.kUnknown)
    {
        ParameterInfo[] parameters = method.GetParameters();
        for (int i = 0; i < inputs.Length; i++)
        {
            Type parameter = typeof(JSValue);
            for (int a = 0; a < args.Length; a++)
            {
                if (args[a].Kind == BuiltinArgKind.Input && args[a].Index == i) parameter = parameters[a].ParameterType;
            }
            if (parameter == typeof(int) || parameter == typeof(uint)) inputs[i] = GetInt32(inputs[i]);
            else if (parameter == typeof(double)) inputs[i] = GetFloat64(inputs[i]);
            else inputs[i] = GetTaggedValue(inputs[i]);
        }
        (Register, ValueNode)[] stores = registerStores ?? [];
        for (int i = 0; i < stores.Length; i++) stores[i].Item2 = GetTaggedValue(stores[i].Item2);
        var info = new CallBuiltinInfo(method, args, name) { RegisterStores = stores };
        var allInputs = new List<ValueNode>(inputs);
        foreach ((Register _, ValueNode v) in stores) allInputs.Add(v);
        bool deoptIfFalse = method.ReturnType == typeof(bool) && (properties & OpProperties.kEagerDeopt) != 0;
        if (method.ReturnType == typeof(void) || deoptIfFalse)
        {
            info.DeoptIfFalse = deoptIfFalse;
            AddNewNode(new Node(Opcode.CallBuiltin) { Inputs = allInputs.ToArray(), Obj0 = info, Properties = properties }, reason);
            return null;
        }
        ValueRepresentation repr = method.ReturnType == typeof(int) ? ValueRepresentation.kInt32
            : method.ReturnType == typeof(double) ? ValueRepresentation.kFloat64
            : ValueRepresentation.kTagged;
        if (method.ReturnType == typeof(bool)) throw new InvalidOperationException("bool builtin results are not values");
        var value = new ValueNode(Opcode.CallBuiltin, repr) { Inputs = allInputs.ToArray(), Obj0 = info, Properties = properties };
        AddNewNode(value, reason);
        return value;
    }
}
