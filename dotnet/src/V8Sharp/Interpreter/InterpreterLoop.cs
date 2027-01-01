// Port of the bytecode handlers of src/interpreter/interpreter-generator.cc
// (and the parts of interpreter-assembler.cc they are built from): one switch
// over the bytecodes of Bytecodes.List.cs. Each case does what the handler of
// the same name does; the helpers it calls are the builtins and runtime
// functions the handler calls (ICs in V8Sharp.IC, runtime functions in
// V8Sharp.Runtime, the call/construct builtins in InterpreterCalls).
//
// The loop keeps the accumulator, the bytecode offset, the context and the
// feedback vector in locals, and the register file on the isolate's register
// stack (operands address it relative to the frame pointer).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.IC;
using V8Sharp.Runtime;
using static V8Sharp.Interpreter.Operands;
using BOF = V8Sharp.Interpreter.BinaryOperationFeedback;
using COF = V8Sharp.Interpreter.CompareOperationFeedback;

namespace V8Sharp.Interpreter;

public static partial class InterpreterExecution
{
    /// <summary>
    /// The dispatch loop, specialized per operand scale. For SingleScale it runs
    /// until the frame returns or suspends; for the prefixed scales it runs one
    /// bytecode and returns to the SingleScale loop.
    /// </summary>
    // The shape of this method is dictated by RyuJIT: a method with more than
    // 512 locals (inlinee temps count) stops inlining, and one with more than
    // JitMaxLocalsToTrack stops promoting structs, which puts the accumulator
    // (a 16-byte JSValue) and the offset in memory and makes every handler
    // copy them. So the loop keeps only the handlers whose fast path is a few
    // instructions; everything else is one call to a NoInlining handler in
    // InterpreterHandlers.cs (the same body the case had), with the operands
    // decoded there. The handlers take (isolate, st, fp, code, pc, acc), which
    // fits the six argument registers plus xmm0. RyuJIT inlines in IL order,
    // so the most frequent handlers come first in the switch, and handlers
    // of one shape share a case (the relational comparisons, the bitwise
    // operators): check with the MethodJitInliningFailed events ("too many
    // locals") after changing the loop.
    //
    // AggressiveOptimization: the loop runs for the whole life of a frame and
    // of every frame it calls inline, so it is entered rarely; with tiered
    // compilation it would run as OSR code (tier-0 frame layout, no struct
    // promotion) and rarely reach tier 1, and its tier-0 instrumentation never
    // produces a profile for it anyway.
    //
    // This file is compiled twice (V8Sharp.csproj): with STARTUP_LOOP it is
    // StartupLoop, the copy that runs while RyuJIT compiles Loop
    // (InterpreterLoopTier).
#if STARTUP_LOOP
    static JSValue StartupLoop<TS>(Isolate isolate, ref InterpreterState st) where TS : struct, IOperandScale
#else
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static JSValue Loop<TS>(Isolate isolate, ref InterpreterState st) where TS : struct, IOperandScale
#endif
    {
        int S = typeof(TS) == typeof(SingleScale) ? 1 : typeof(TS) == typeof(DoubleScale) ? 2 : 4;
        // The state that is not in these locals (the function, its bytecode,
        // constants, feedback vector and context, the frame pointer) lives in
        // {st}: a small set of locals lets the JIT keep them in registers
        // across the dispatch switch.
        ref JSValue fpSlot = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(isolate.RegisterStack), st.Fp);
        ref byte ip = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(InterpreterRuntime.FrameBytecode(ref fpSlot).Bytecodes), st.Pc);
        JSValue acc = st.Accumulator;
        bool stepped = false;
        JSValue called;
        int callLength;
#if V8SHARP_NATIVE_HEAP
        // The native format's fast paths work on the 32-bit words of two Smis (2i + 1) and leave every
        // other case to the handlers: RyuJIT stops inlining in a method of this size, and then even
        // `_obj` and `_num` are calls. Bit i: feedback i (TypeIndex) already covers Smis.
        const uint NativeBinarySmi = 31u << (int)BOF.TypeIndex.SignedSmall | 1u << (int)BOF.TypeIndex.Any;
        const uint NativeCompareSmi = 15u << (int)COF.TypeIndex.SignedSmall | 1u << (int)COF.TypeIndex.Any;
#endif
        // A call or return run in this loop (InterpreterInlineCalls) switches
        // frames by updating {st} and reloading the locals here.
        goto start;
    reload:
        acc = st.Accumulator;
        fpSlot = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(st.Isolate.RegisterStack), st.Fp);
        ip = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(InterpreterRuntime.FrameBytecode(ref fpSlot).Bytecodes), st.Pc);
        goto start;
    // The end of the call handlers: {called} is the result, or the marker that
    // the callee's frame was entered. One copy, for the inlining budget.
    called:
        if (!ReferenceEquals(called._obj, InterpreterInlineCalls.FrameEnteredMarker))
        {
            acc = called;
            ip = ref Unsafe.Add(ref ip, callLength);
            goto starLookahead;
        }
    // A call entered its callee in this loop (InterpreterInlineCalls): the
    // frame and bytecode are in st.ResumeFp and st.ResumeIp, and the callee
    // starts with an undefined accumulator. (A return resumes its caller at
    // the Star lookahead.)
    entered:
        acc = default;
        fpSlot = ref st.ResumeFp;
        ip = ref st.ResumeIp;
    // V8's StarDispatchLookahead (Bytecodes::IsStarLookahead): a handler
    // that writes the accumulator and is often followed by a short Star
    // does the Star itself when the next bytecode is one, which saves that
    // bytecode's dispatch. The short Stars are the last opcodes, so one
    // compare tests for them. (Single operand scale only, as in V8.)
    // It stands before the loop because RyuJIT inlines in IL order: at the
    // end of the method the inlining budget had run out and every Star here
    // was a call to StoreRegister.
    starLookahead:
        if (typeof(TS) == typeof(SingleScale) && (uint)(ip - (byte)Bytecodes.kFirstShortStar) <= (uint)(Bytecodes.kLastShortStar - Bytecodes.kFirstShortStar))
        {
            StoreRegister(ref Unsafe.Add(ref fpSlot, (int)Bytecode.Star0 - ip), acc);
            ip = ref Unsafe.Add(ref ip, 1);
        }
    start:

        while (true)
        {
            if ((typeof(TS) != typeof(SingleScale)))
            {
                if (stepped)
                {
                    st.Pc = PcOf(ref fpSlot, ref ip);
                    st.Accumulator = acc;
                    return default;
                }
                stepped = true;
            }

            // The offset is not stored in the frame record here: the handlers
            // that call out store it (SavePc), as V8's SaveBytecodeOffset.
#if BYTECODE_STATS
            BytecodeStats.Count(ip, Unsafe.Add(ref ip, 1));
#endif
            switch ((Bytecode)ip)
            {
                // ---- Loading the accumulator -----------------------------------------
                case Bytecode.Ldar:
                    acc = Reg<TS>(ref fpSlot, ref ip, 1);
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;
                case Bytecode.LdaZero:
                    acc = JSValue.Zero;
                    ip = ref Unsafe.Add(ref ip, 1);
                    goto starLookahead;
                case Bytecode.LdaSmi:
                    acc = JSValue.FromInt(Signed<TS>(ref ip, 1));
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    goto starLookahead;
                case Bytecode.LdaUndefined:
                    acc = default(JSValue);
                    ip = ref Unsafe.Add(ref ip, 1);
                    goto starLookahead;
                case Bytecode.LdaNull:
                    acc = JSValue.Null;
                    ip = ref Unsafe.Add(ref ip, 1);
                    goto starLookahead;
                case Bytecode.LdaTheHole:
                case Bytecode.LdaTdzHole:
                    acc = JSValue.TheHole;
                    ip = ref Unsafe.Add(ref ip, 1);
                    goto starLookahead;
                case Bytecode.LdaTrue:
                    acc = JSValue.True;
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                case Bytecode.LdaFalse:
                    acc = JSValue.False;
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                case Bytecode.LdaConstant:
                    acc = InterpreterRuntime.FrameBytecode(ref fpSlot).ConstantPoolValues![Unsigned<TS>(ref ip, 1)];
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    goto starLookahead;

                // Deviation: V8Sharp has no ContextCells (script/function context
                // cells are an optimizing-tier device that V8 --jitless disables),
                // so the cell and no-cell variants are the same load and store.
                case Bytecode.LdaContextSlotNoCell:
                case Bytecode.LdaContextSlot:
                case Bytecode.LdaImmutableContextSlot:
                {
                    Context c = Reg<TS>(ref fpSlot, ref ip, 1).UncheckedAs<Context>();
                    int depth = Unsigned<TS>(ref ip, 1 + 2 * S);
                    while (depth-- > 0) c = Unsafe.As<Context>(c.Slots[(int)Context.Field.PREVIOUS_INDEX]._obj!);
                    acc = c.Slots[Unsigned<TS>(ref ip, 1 + S)];
                    ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                    goto starLookahead;
                }
                case Bytecode.LdaCurrentContextSlotNoCell:
                case Bytecode.LdaCurrentContextSlot:
                case Bytecode.LdaImmutableCurrentContextSlot:
                    acc = InterpreterRuntime.FrameContext(ref fpSlot).Slots[Unsigned<TS>(ref ip, 1)];
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    goto starLookahead;

                // ---- Register loads ----------------------------------------------------
                case Bytecode.Star:
                    StoreRegister(ref Reg<TS>(ref fpSlot, ref ip, 1), acc);
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    // Deviation: a Ldar after a long Star (functions with more than
                    // 16 registers spill and reload this way: 11% of zlib's
                    // bytecodes are this pair) runs here without its dispatch,
                    // in the manner of V8's Star lookahead (StarDispatchLookahead),
                    // which V8 has only for the short Stars.
                    if (typeof(TS) == typeof(SingleScale) && (Bytecode)ip == Bytecode.Ldar)
                    {
                        acc = Reg<TS>(ref fpSlot, ref ip, 1);
                        ip = ref Unsafe.Add(ref ip, 2);
                    }
                    continue;
                case Bytecode.Mov:
                    StoreRegister(ref Reg<TS>(ref fpSlot, ref ip, 1 + S),
                        Reg<TS>(ref fpSlot, ref ip, 1));
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    continue;
                case Bytecode.Star15:
                case Bytecode.Star14:
                case Bytecode.Star13:
                case Bytecode.Star12:
                case Bytecode.Star11:
                case Bytecode.Star10:
                case Bytecode.Star9:
                case Bytecode.Star8:
                case Bytecode.Star7:
                case Bytecode.Star6:
                case Bytecode.Star5:
                case Bytecode.Star4:
                case Bytecode.Star3:
                case Bytecode.Star2:
                case Bytecode.Star1:
                case Bytecode.Star0:
                    // The short Star codes are the last opcodes, Star15 .. Star0
                    // (Bytecodes.kFirstShortStar): r(Star0 - opcode).
                    StoreRegister(ref Unsafe.Add(ref fpSlot, (int)Bytecode.Star0 - ip), acc);
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;

                case Bytecode.PushContext:
                    PushContext<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;
                case Bytecode.PopContext:
                    PopContext<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;

                // ---- Test operations -------------------------------------------------------
                case Bytecode.TestReferenceEqual:
                {
                    JSValue lhs = Reg<TS>(ref fpSlot, ref ip, 1);
                    acc = JSValue.FromBoolean(ReferenceEquals(lhs._obj, acc._obj) &&
                        (!ReferenceEquals(lhs._obj, NumberTag.Instance) ||
                         BitConverter.DoubleToInt64Bits(lhs._num) == BitConverter.DoubleToInt64Bits(acc._num)));
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;
                }
                case Bytecode.TestNull:
                    acc = JSValue.FromBoolean(ReferenceEquals(acc._obj, Oddball.Null));
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                case Bytecode.TestUndefined:
                    acc = JSValue.FromBoolean(acc._obj is null);
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                case Bytecode.TestUndetectable:
                    // x == null: hot in object-graph code (Richards, DeltaBlue).
                    acc = JSValue.FromBoolean(acc._obj is null || ReferenceEquals(acc._obj, Oddball.Null) || IsUndetectableReceiver(acc._obj));
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                case Bytecode.TestTypeOf:
                    acc = JSValue.FromBoolean(TestTypeOf(acc, (TestTypeOfFlags.LiteralFlag)Byte(ref ip, 1)));
                    ip = ref Unsafe.Add(ref ip, 2);
                    continue;

                // ---- Globals ---------------------------------------------------------------
                case Bytecode.LdaGlobal:
                case Bytecode.LdaGlobalInsideTypeof:
                {
                    // LoadGlobalIC.Load's hit on a global object PropertyCell.
                    FeedbackVector? fv = InterpreterRuntime.FrameFeedbackVector(ref fpSlot);
                    if (fv is not null && fv.Slots[Unsigned<TS>(ref ip, 1 + S)]._obj.AsPropertyCell() is { } cell)
                    {
                        JSValue value = cell.Value;
                        if (!ReferenceEquals(value._obj, Oddball.TheHole) && !ReferenceEquals(value._obj, Oddball.PropertyCellHole) &&
                            cell.PropertyDetails.Kind == PropertyKind.Data)
                        {
                            acc = value;
                            ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                            goto starLookahead;
                        }
                    }
                    acc = LdaGlobal<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    goto starLookahead;
                }
                case Bytecode.StaGlobal:
                    StaGlobal<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    continue;

                // ---- Context stores ------------------------------------------------------------
                case Bytecode.StaContextSlotNoCell:
                case Bytecode.StaContextSlot:
                {
                    Context c = Reg<TS>(ref fpSlot, ref ip, 1).UncheckedAs<Context>();
                    int depth = Unsigned<TS>(ref ip, 1 + 2 * S);
                    while (depth-- > 0) c = Unsafe.As<Context>(c.Slots[(int)Context.Field.PREVIOUS_INDEX]._obj!);
                    c.Slots[Unsigned<TS>(ref ip, 1 + S)] = acc;
                    ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                    continue;
                }
                case Bytecode.StaCurrentContextSlotNoCell:
                case Bytecode.StaCurrentContextSlot:
                    InterpreterRuntime.FrameContext(ref fpSlot).Slots[Unsigned<TS>(ref ip, 1)] = acc;
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;

                // ---- Property loads ------------------------------------------------------------------
                case Bytecode.GetNamedProperty:
                {
                    // The monomorphic hits of AccessorAssembler::HandleLoadICHandlerCase
                    // (LoadIC.LoadNamed): an own field, a constant on the prototype
                    // chain (methods), an array's length. Polymorphic feedback is
                    // LoadIC.LoadNamed's: a call here would keep {o} live across it,
                    // and the JIT would spill it on the monomorphic path too.
                    HeapObject? o = Reg<TS>(ref fpSlot, ref ip, 1)._obj;
                    FeedbackVector? fv = InterpreterRuntime.FrameFeedbackVector(ref fpSlot);
                    if (fv is not null && o is not null && o.InstanceType >= InstanceTypeChecks.FirstJSReceiver)
                    {
                        JSValue[] slots = fv.Slots;
                        int slot = Unsigned<TS>(ref ip, 1 + 2 * S);
                        if ((uint)(slot + 1) < (uint)slots.Length &&
                            ReferenceEquals(Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slots), slot)._obj, Unsafe.As<JSReceiver>(o).Map))
                        {
                            // An own field: the index is in the handler slot's payload
                            // (FeedbackNexus.EncodeHandler), as V8 reads a Smi handler.
                            ref JSValue handlerSlot = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slots), slot + 1);
                            int field = FeedbackNexus.DecodeOwnField(handlerSlot);
                            if (field >= 0)
                            {
                                acc = Unsafe.As<JSObject>(o).FieldAt(field);
                                ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                                goto starLookahead;
                            }
                            if (handlerSlot._obj.AsLoadHandler() is { } handler)
                            {
                                if (handler.IsPrototypeConstant && handler.IsValid)
                                {
                                    acc = handler.Data;
                                    ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                                    goto starLookahead;
                                }
                                if (handler.HandlerKind == LoadHandler.Kind.kArrayLength)
                                {
                                    // Recorded only for JSArray maps (JSArray::kLengthOffset).
                                    acc = Unsafe.As<JSArray>(o).Length;
                                    ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                                    goto starLookahead;
                                }
                            }
                        }
                    }
                    {
                        JSValue loaded = o is not null && o.InstanceType >= InstanceTypeChecks.FirstJSReceiver
                            ? GetNamedProperty<TS>(st.Isolate, ref st, ref fpSlot, ref ip)
                            : InterpreterInlineCalls.NotHandled;
                        if (ReferenceEquals(loaded._obj, InterpreterInlineCalls.NotHandledMarker))
                        {
                            loaded = GetNamedPropertySlow<TS>(st.Isolate, ref st, ref fpSlot, ref ip) ? InterpreterInlineCalls.FrameEntered : st.Accumulator;
                        }
                        if (ReferenceEquals(loaded._obj, InterpreterInlineCalls.FrameEnteredMarker)) goto entered;
                        acc = loaded;
                    }
                    ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                    goto starLookahead;
                }
                case Bytecode.GetKeyedProperty:
                {
#if V8SHARP_NATIVE_HEAP
                    // Its own method: inlined here, the field and type helpers it needs no longer fit RyuJIT's budget.
                    JSValue element = typeof(TS) == typeof(SingleScale) && (acc._v & 1) != 0 ? LoadFastElement(ref fpSlot, ref ip, (int)acc._v >> 1) : InterpreterInlineCalls.NotHandled;
                    acc = ReferenceEquals(element._obj, InterpreterInlineCalls.NotHandledMarker) ? GetKeyedPropertyGeneral<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc) : element;
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    goto starLookahead;
#else
                    // KeyedLoadIC.Load's element hits (monomorphic, or polymorphic
                    // as KeyedLoadIC.LoadSlow): an in-bounds, non-hole element of a
                    // fast elements kind.
                    HeapObject? o = Reg<TS>(ref fpSlot, ref ip, 1)._obj;
                    FeedbackVector? fv = InterpreterRuntime.FrameFeedbackVector(ref fpSlot);
                    if (fv is not null && acc._obj == NumberTag.Instance && o is not null && o.InstanceType >= InstanceTypeChecks.FirstJSReceiver)
                    {
                        JSValue[] slots = fv.Slots;
                        int slot = Unsigned<TS>(ref ip, 1 + S);
                        HeapObject? feedback = slots[slot]._obj;
                        Map map = Unsafe.As<JSReceiver>(o).Map;
                        HeapObject? found = ReferenceEquals(feedback, map) ? slots[slot + 1]._obj
                            : feedback.AsFixedArray() is { } polymorphic ? FindPolymorphicHandler(polymorphic, map) : null;
                        if (found.AsLoadHandler() is { } handler && handler.FastElementsMode != 0 && JSValue.TryGetIndex(acc._num, out int index))
                        {
                            // The map matched the handler's receiver map: {o} is a JSObject.
                            FixedArrayBase elements = Unsafe.As<JSObject>(o).Elements;
                            if (!handler.IsJSArray || index < Unsafe.As<JSArray>(o).Length._num)
                            {
                                if (elements.AsFixedArray() is { } fixedArray)
                                {
                                    JSValue[] data = fixedArray._data;
                                    if ((uint)index < (uint)data.Length && !ReferenceEquals(data[index]._obj, Oddball.TheHole))
                                    {
                                        acc = data[index];
                                        ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                                        goto starLookahead;
                                    }
                                }
                                else if (elements.AsFixedDoubleArray() is { } doubleArray)
                                {
                                    double[] data = doubleArray._data;
                                    if ((uint)index < (uint)data.Length && !FixedDoubleArray.IsHoleBits(data[index]))
                                    {
                                        acc = JSValue.FromNumber(data[index]);
                                        ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                                        goto starLookahead;
                                    }
                                }
                            }
                        }
                    }
                    {
                        JSValue loaded = o.AsJSTypedArray() is not null ? GetKeyedTypedArray<TS>(st.Isolate, ref fpSlot, ref ip, acc) : InterpreterInlineCalls.NotHandled;
                        acc = ReferenceEquals(loaded._obj, InterpreterInlineCalls.NotHandledMarker) ? GetKeyedPropertySlow<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc) : loaded;
                    }
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    goto starLookahead;
#endif
                }

                // ---- Property stores ------------------------------------------------------------------------
                case Bytecode.SetNamedProperty:
                case Bytecode.DefineNamedOwnProperty:
                {
                    // The monomorphic hits of StoreIC.StoreNamed and
                    // StoreIC.DefineNamedOwn: a store to an own field, or a
                    // transition that adds one (the same handlers).
                    HeapObject? o = Reg<TS>(ref fpSlot, ref ip, 1)._obj;
                    FeedbackVector? fv = InterpreterRuntime.FrameFeedbackVector(ref fpSlot);
                    if (fv is not null && o is not null && o.InstanceType >= InstanceTypeChecks.FirstJSReceiver)
                    {
                        JSValue[] slots = fv.Slots;
                        int slot = Unsigned<TS>(ref ip, 1 + 2 * S);
                        // A field store handler is only recorded for a JSObject map.
                        if ((uint)(slot + 1) < (uint)slots.Length &&
                            ReferenceEquals(Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slots), slot)._obj, Unsafe.As<JSReceiver>(o).Map))
                        {
                            // A field store encoded in the handler slot's payload
                            // (FeedbackNexus.EncodeHandler), or the handler's own fields.
                            ref JSValue handlerSlot = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(slots), slot + 1);
                            long encoded = FeedbackNexus.DecodeFieldStore(handlerSlot);
                            if (encoded != 0 ? StoreIC.TryStoreEncodedField(Unsafe.As<JSObject>(o), encoded, acc)
                                : handlerSlot._obj.AsStoreHandler() is { } handler && StoreIC.TryStoreOwnField(Unsafe.As<JSObject>(o), handler, acc))
                            {
                                ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                                continue;
                            }
                        }
                    }
                    if ((Bytecode)ip == Bytecode.SetNamedProperty)
                    {
                        if (o is not null && InstanceTypeChecks.IsJSObject(o.InstanceType)
                            ? SetNamedProperty<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc)
                            : SetNamedPropertySlow<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc)) goto entered;
                    }
                    else DefineNamedOwnProperty<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                    continue;
                }
                case Bytecode.SetKeyedProperty:
                {
                    // KeyedStoreIC.Store's monomorphic in-bounds element store.
                    HeapObject? o = Reg<TS>(ref fpSlot, ref ip, 1)._obj;
                    JSValue key = Reg<TS>(ref fpSlot, ref ip, 1 + S);
                    FeedbackVector? fv = InterpreterRuntime.FrameFeedbackVector(ref fpSlot);
                    if (fv is not null && key._obj == NumberTag.Instance && o is not null && o.InstanceType >= InstanceTypeChecks.FirstJSReceiver)
                    {
                        JSValue[] slots = fv.Slots;
                        int slot = Unsigned<TS>(ref ip, 1 + 2 * S);
                        if (ReferenceEquals(slots[slot]._obj, Unsafe.As<JSReceiver>(o).Map) && slots[slot + 1]._obj.AsStoreHandler() is { } handler &&
                            handler.IsSimpleElementStore && handler.IsValid && ElementAccess.TryStoreInBounds(Unsafe.As<JSObject>(o), key._num, acc))
                        {
                            ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                            continue;
                        }
                    }
                    if (o.AsJSTypedArray() is null || !SetKeyedProperty<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc)) SetKeyedPropertySlow<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                    continue;
                }
                case Bytecode.StaInArrayLiteral:
                    StaInArrayLiteral<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                    continue;

                // ---- Compare operations -------------------------------------------------------------------------------
                case Bytecode.TestEqual:
                {
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) & acc._v & 1) != 0 && (NativeCompareSmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        bool yes = Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) == acc._v;
                        acc = yes ? JSValue.True : JSValue.False;
                        ip = ref Unsafe.Add(ref ip, 3);
                        if (ip == (byte)Bytecode.JumpIfFalse) ip = ref Unsafe.Add(ref ip, yes ? 2 : Unsafe.Add(ref ip, 1));
                        continue;
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    JSValue lhs = Reg<TS>(ref fpSlot, ref ip, 1);
                    if (lhs._obj == NumberTag.Instance && acc._obj == NumberTag.Instance &&
                        NumberCompareFeedbackCovered(Unsafe.Add(ref ip, 1 + S), lhs._num, acc._num))
                    {
                        acc = lhs._num == acc._num ? JSValue.True : JSValue.False;
                        ip = ref Unsafe.Add(ref ip, 2 + S);
                        continue;
                    }
#endif
                    acc = TestEqual<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    continue;
                }
                case Bytecode.TestEqualStrict:
                {
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) & acc._v & 1) != 0 && (NativeCompareSmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        bool yes = Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) == acc._v;
                        acc = yes ? JSValue.True : JSValue.False;
                        ip = ref Unsafe.Add(ref ip, 3);
                        if (ip == (byte)Bytecode.JumpIfFalse) ip = ref Unsafe.Add(ref ip, yes ? 2 : Unsafe.Add(ref ip, 1));
                        continue;
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    JSValue lhs = Reg<TS>(ref fpSlot, ref ip, 1);
                    if (lhs._obj == NumberTag.Instance && acc._obj == NumberTag.Instance &&
                        NumberCompareFeedbackCovered(Unsafe.Add(ref ip, 1 + S), lhs._num, acc._num))
                    {
                        acc = lhs._num == acc._num ? JSValue.True : JSValue.False;
                        ip = ref Unsafe.Add(ref ip, 2 + S);
                        continue;
                    }
#endif
                    acc = TestEqualStrict<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    continue;
                }
                case Bytecode.TestLessThan:
                case Bytecode.TestGreaterThan:
                case Bytecode.TestLessThanOrEqual:
                case Bytecode.TestGreaterThanOrEqual:
                {
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) & acc._v & 1) != 0 && (NativeCompareSmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        int l = (int)Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))), r = (int)acc._v;
                        bool yes = ip == (byte)Bytecode.TestLessThan ? l < r : ip == (byte)Bytecode.TestGreaterThan ? l > r : ip == (byte)Bytecode.TestLessThanOrEqual ? l <= r : l >= r;
                        acc = yes ? JSValue.True : JSValue.False;
                        ip = ref Unsafe.Add(ref ip, 3);
                        if (ip == (byte)Bytecode.JumpIfFalse) ip = ref Unsafe.Add(ref ip, yes ? 2 : Unsafe.Add(ref ip, 1));
                        continue;
                    }
#endif
#if V8SHARP_NATIVE_HEAP
                    acc = Relational<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#else
                    // The four relational comparisons share one case, so the number
                    // path is inlined once (every inlined call site costs RyuJIT
                    // locals, and the loop is at its limit): TestLessThan ..
                    // TestGreaterThanOrEqual are consecutive, bit 0 swaps the
                    // operands (>, >=) and bit 1 includes equality (<=, >=).
                    JSValue lhs = Reg<TS>(ref fpSlot, ref ip, 1);
                    if (lhs._obj == NumberTag.Instance && acc._obj == NumberTag.Instance &&
                        NumberCompareFeedbackCovered(Unsafe.Add(ref ip, 1 + S), lhs._num, acc._num))
                    {
                        int k = ip - (int)Bytecode.TestLessThan;
                        double l = lhs._num, r = acc._num;
                        double a = (k & 1) == 0 ? l : r, b = (k & 1) == 0 ? r : l;
                        bool result = (k & 2) == 0 ? a < b : a <= b;
                        acc = result ? JSValue.True : JSValue.False;
                    }
                    else
                    {
                        // Also numbers whose feedback changes (Relational updates it).
                        acc = Relational<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    }
#endif
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    continue;
                }
                case Bytecode.TestInstanceOf:
                    acc = TestInstanceOf<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    continue;
                case Bytecode.TestIn:
                    acc = TestIn<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    continue;
                case Bytecode.ToNumber:
                case Bytecode.ToNumeric:
                    if (acc._obj == NumberTag.Instance)
                    {
                        InterpreterOps.ToNumberFeedbackForNumber(InterpreterRuntime.FrameFeedbackVector(ref fpSlot), Unsigned<TS>(ref ip, 1), acc._num);
                    }
                    else
                    {
                        acc = ToNumberOrNumeric<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    }
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;
                case Bytecode.ToBoolean:
                case Bytecode.ToBooleanLogicalNot:
                    acc = JSValue.FromBoolean(ToBoolean(acc) == ((Bytecode)ip == Bytecode.ToBoolean));
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                // ---- Control flow --------------------------------------------------------------------------------------------------
                case Bytecode.JumpLoop:
                {
                    int relative = Unsigned<TS>(ref ip, 1);
                    acc = default(JSValue);
                    // The budget interrupt (V8: UpdateInterruptBudget on the backward
                    // jump, with the stack/interrupt check folded in).
#if V8SHARP_NATIVE_HEAP
                    if (CountLoop(st.Isolate, ref fpSlot, relative))
#else
                    FeedbackCell cell = InterpreterRuntime.FrameFunction(ref fpSlot).RawFeedbackCell;
                    if ((cell.InterruptBudget -= relative) < 0 || st.Isolate.StackGuard.HasPendingInterrupts)
#endif
                    {
                        int loopPc = PcOf(ref fpSlot, ref ip);
                        if (JumpLoopInterrupt(st.Isolate, ref st, ref fpSlot, loopPc, osr: typeof(TS) == typeof(SingleScale)))
                        {
                            // OSR to Maglev code at the loop header (Run continues there).
                            st.Pc = loopPc - relative;
                            st.Accumulator = default;
                            st.OsrToMaglev = true;
                            return default;
                        }
                    }
                    ip = ref Unsafe.Subtract(ref ip, relative);
#if !V8SHARP_NATIVE_HEAP // no baseline code on this heap
                    // OSR to baseline code when the SharedFunctionInfo has some and the
                    // closure has a feedback vector (InterpreterAssembler::OnStackReplacement,
                    // case 3): Run continues the frame in it at the loop header.
                    // (JumpLoop reloads the feedback vector from the closure when the
                    // frame's cache is empty.)
                    if (st.Isolate.MayHaveBaselineCode && InterpreterRuntime.FrameFunction(ref fpSlot).Shared.BaselineCode is not null &&
                        (InterpreterRuntime.FrameFeedbackVector(ref fpSlot) ?? InterpreterRuntime.FrameFunction(ref fpSlot).RawFeedbackCell.Value.AsFeedbackVector()) is { } osrVector)
                    {
                        Unsafe.Add(ref fpSlot, InterpreterRuntime.kFeedbackVectorOffset) = osrVector;
                        st.Pc = PcOf(ref fpSlot, ref ip);
                        st.Accumulator = acc;
                        st.OsrToBaseline = true;
                        if (typeof(TS) != typeof(SingleScale)) st.Done = true;
                        return acc;
                    }
#endif
#if STARTUP_LOOP
                    if (typeof(TS) == typeof(SingleScale) && InterpreterLoopTier.IsReady<TS>())
                    {
                        st.Pc = PcOf(ref fpSlot, ref ip);
                        st.Accumulator = acc;
                        st.SwitchLoop = true;
                        return default;
                    }
#endif
                    continue;
                }
                case Bytecode.Jump:
                    ip = ref Unsafe.Add(ref ip, Unsigned<TS>(ref ip, 1));
                    continue;
                // The jumps of huge functions whose offset is in the constant pool
                // (Emscripten code); the rest of the *Constant jumps are in LoopCold.
                case Bytecode.JumpConstant:
                    ip = ref Unsafe.Add(ref ip, (int)InterpreterRuntime.FrameBytecode(ref fpSlot).ConstantPoolValues![Unsigned<TS>(ref ip, 1)]._num);
                    continue;
                case Bytecode.JumpIfTrueConstant:
                case Bytecode.JumpIfFalseConstant:
                    ip = ref Unsafe.Add(ref ip, ReferenceEquals(acc._obj, (Bytecode)ip == Bytecode.JumpIfTrueConstant ? Oddball.True : Oddball.False)
                        ? (int)InterpreterRuntime.FrameBytecode(ref fpSlot).ConstantPoolValues![Unsigned<TS>(ref ip, 1)]._num : 1 + S);
                    continue;
                case Bytecode.JumpIfToBooleanTrueConstant:
                case Bytecode.JumpIfToBooleanFalseConstant:
                    ip = ref Unsafe.Add(ref ip, ToBoolean(acc) == ((Bytecode)ip == Bytecode.JumpIfToBooleanTrueConstant)
                        ? (int)InterpreterRuntime.FrameBytecode(ref fpSlot).ConstantPoolValues![Unsigned<TS>(ref ip, 1)]._num : 1 + S);
                    continue;
                case Bytecode.JumpIfToBooleanTrue:
                case Bytecode.JumpIfToBooleanFalse:
                    ip = ref Unsafe.Add(ref ip, ToBoolean(acc) == ((Bytecode)ip == Bytecode.JumpIfToBooleanTrue) ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfTrue:
                    ip = ref Unsafe.Add(ref ip, ReferenceEquals(acc._obj, Oddball.True) ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfFalse:
                    ip = ref Unsafe.Add(ref ip, ReferenceEquals(acc._obj, Oddball.False) ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfNull:
                    ip = ref Unsafe.Add(ref ip, ReferenceEquals(acc._obj, Oddball.Null) ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfNotNull:
                    ip = ref Unsafe.Add(ref ip, !ReferenceEquals(acc._obj, Oddball.Null) ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfUndefined:
                    ip = ref Unsafe.Add(ref ip, acc._obj is null ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfNotUndefined:
                    ip = ref Unsafe.Add(ref ip, acc._obj is not null ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfUndefinedOrNull:
                    ip = ref Unsafe.Add(ref ip, acc._obj is null || ReferenceEquals(acc._obj, Oddball.Null) ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfJSReceiver:
                    ip = ref Unsafe.Add(ref ip, acc._obj is not null && acc._obj.InstanceType >= InstanceTypeChecks.FirstJSReceiver ? Unsigned<TS>(ref ip, 1) : 1 + S);
                    continue;
                case Bytecode.JumpIfForInDone:
                {
                    JSValue index = Reg<TS>(ref fpSlot, ref ip, 1 + S);
                    JSValue cacheLength = Reg<TS>(ref fpSlot, ref ip, 1 + 2 * S);
                    // Both are numbers (ForInPrepare / ForInStep).
                    ip = ref Unsafe.Add(ref ip, index._num == cacheLength._num ? Unsigned<TS>(ref ip, 1) : 1 + 3 * S);
                    continue;
                }
                case Bytecode.SwitchOnSmiNoFeedback:
                {
                    int tableStart = Unsigned<TS>(ref ip, 1);
                    int tableLength = Unsigned<TS>(ref ip, 1 + S);
                    int caseValueBase = Signed<TS>(ref ip, 1 + 2 * S);
                    int caseValue = (int)acc._num - caseValueBase;
                    if (caseValue >= 0 && caseValue < tableLength)
                    {
                        ip = ref Unsafe.Add(ref ip, (int)InterpreterRuntime.FrameBytecode(ref fpSlot).ConstantPoolValues![tableStart + caseValue]._num);
                    }
                    else
                    {
                        ip = ref Unsafe.Add(ref ip, 1 + 3 * S);
                    }
                    continue;
                }

                case Bytecode.Throw:
                    // Runtime_Throw: Isolate::Throw creates the message, then the
                    // exception unwinds to the handler of this frame (dispatched
                    // directly when there is one) or leaves the frame.
                    ThrowAccumulator(st.Isolate, ref st, PcOf(ref fpSlot, ref ip), acc);
                    ip = ref IpAt(st.Bytecode, st.Pc);
                    acc = st.Accumulator;
                    continue;
                case Bytecode.Return:
                {
                    // UpdateInterruptBudgetOnReturn: the weight is the current bytecode offset.
                    FeedbackCell cell = InterpreterRuntime.FrameFunction(ref fpSlot).RawFeedbackCell;
                    if ((cell.InterruptBudget -= PcOf(ref fpSlot, ref ip) + 1) < 0) InterpreterTiering.OnBudgetInterrupt(st.Isolate, InterpreterRuntime.FrameFunction(ref fpSlot), withStackCheck: false);
                    if ((typeof(TS) != typeof(SingleScale)))
                    {
                        st.Done = true;
                        st.Accumulator = acc;
                    }
                    else
                    {
                        // Returned to a caller running in this loop (InterpreterInlineCalls):
                        // the accumulator is the result, unless a construct frame
                        // returned its receiver instead.
                        int returned = InterpreterInlineCalls.ReturnInline(st.Isolate, ref st, acc);
#if STARTUP_LOOP
                        if (returned != InterpreterInlineCalls.kReturnNotInline && InterpreterLoopTier.IsReady<TS>())
                        {
                            st.Pc = PcOf(ref st.ResumeFp, ref st.ResumeIp);
                            if (returned == InterpreterInlineCalls.kReturnedAccumulator) st.Accumulator = acc;
                            st.SwitchLoop = true;
                            return default;
                        }
#endif
                        if (returned == InterpreterInlineCalls.kReturnedAccumulator)
                        {
                            // The caller usually stores the result (CallProperty .. Star).
                            fpSlot = ref st.ResumeFp;
                            ip = ref st.ResumeIp;
                            goto starLookahead;
                        }
                        if (returned != InterpreterInlineCalls.kReturnNotInline)
                        {
                            // A construct frame's receiver (`x = new F()` .. Star).
                            acc = st.Accumulator;
                            fpSlot = ref st.ResumeFp;
                            ip = ref st.ResumeIp;
                            goto starLookahead;
                        }
                    }
                    return acc;
                }
                // ---- Calls ------------------------------------------------------------------------------------------
                // A call to a function with bytecode enters it in this loop (the
                // handler sets up the frame and returns
                // InterpreterInlineCalls.FrameEntered); anything else returns
                // the result.
                case Bytecode.CallAnyReceiver:
                case Bytecode.CallProperty:
                    called = IsInlineCallee(Reg<TS>(ref fpSlot, ref ip, 1))
                            ? CallProperty<TS>(st.Isolate, ref st, ref fpSlot, ref ip) : CallPropertySlow<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    callLength = 1 + 4 * S;
                    goto called;
                case Bytecode.CallProperty0:
                    called = IsInlineCallee(Reg<TS>(ref fpSlot, ref ip, 1))
                            ? CallProperty0<TS>(st.Isolate, ref st, ref fpSlot, ref ip) : CallProperty0Slow<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    callLength = 1 + 3 * S;
                    goto called;
                case Bytecode.CallProperty1:
                    called = IsInlineCallee(Reg<TS>(ref fpSlot, ref ip, 1))
                            ? CallProperty1<TS>(st.Isolate, ref st, ref fpSlot, ref ip) : CallProperty1Slow<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    callLength = 1 + 4 * S;
                    goto called;
                case Bytecode.CallProperty2:
                    called = IsInlineCallee(Reg<TS>(ref fpSlot, ref ip, 1))
                            ? CallProperty2<TS>(st.Isolate, ref st, ref fpSlot, ref ip) : CallProperty2Slow<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    callLength = 1 + 5 * S;
                    goto called;
                case Bytecode.CallUndefinedReceiver:
                    called = IsInlineCallee(Reg<TS>(ref fpSlot, ref ip, 1))
                            ? CallUndefinedReceiver<TS>(st.Isolate, ref st, ref fpSlot, ref ip) : CallUndefinedReceiverSlow<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    callLength = 1 + 4 * S;
                    goto called;
                case Bytecode.CallUndefinedReceiver0:
                    called = IsInlineCallee(Reg<TS>(ref fpSlot, ref ip, 1))
                            ? CallUndefinedReceiver0<TS>(st.Isolate, ref st, ref fpSlot, ref ip) : CallUndefinedReceiver0Slow<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    callLength = 1 + 2 * S;
                    goto called;
                case Bytecode.CallUndefinedReceiver1:
                    called = IsInlineCallee(Reg<TS>(ref fpSlot, ref ip, 1))
                            ? CallUndefinedReceiver1<TS>(st.Isolate, ref st, ref fpSlot, ref ip) : CallUndefinedReceiver1Slow<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    callLength = 1 + 3 * S;
                    goto called;
                case Bytecode.CallUndefinedReceiver2:
                    called = IsInlineCallee(Reg<TS>(ref fpSlot, ref ip, 1))
                            ? CallUndefinedReceiver2<TS>(st.Isolate, ref st, ref fpSlot, ref ip) : CallUndefinedReceiver2Slow<TS>(st.Isolate, ref st, ref fpSlot, ref ip);
                    callLength = 1 + 4 * S;
                    goto called;
                case Bytecode.CallRuntime:
                    acc = CallRuntime<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 3 + 2 * S);
                    continue;
                case Bytecode.InvokeIntrinsic:
                    acc = InvokeIntrinsic<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + 2 * S);
                    continue;

                // ---- Construct ----------------------------------------------------------------------------------------
                case Bytecode.Construct:
                    {
                        JSValue constructed = Construct<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                        if (ReferenceEquals(constructed._obj, InterpreterInlineCalls.FrameEnteredMarker)) goto entered;
                        acc = constructed;
                    }
                    ip = ref Unsafe.Add(ref ip, 1 + 4 * S);
                    goto starLookahead;

                // ---- Unary operators ------------------------------------------------------------------------------
                case Bytecode.Inc:
#if V8SHARP_NATIVE_HEAP
                    if ((acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 1) & 1) != 0)
                    {
                        long sum = (long)(int)acc._v + 2;
                        if (sum == (int)sum)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)sum);
                            ip = ref Unsafe.Add(ref ip, 2);
                            goto starLookahead;
                        }
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    if (acc._obj == NumberTag.Instance)
                    {
                        byte feedback = Unsafe.Add(ref ip, 1);
                        if (InterpreterOps.IsNumberFeedbackSaturated(feedback) ||
                            InterpreterOps.BinaryFeedbackIncludesSmi(feedback) && InterpreterOps.TryGetSmi(acc._num, out int i) &&
                            i != JSValue.SmiMaxValue)
                        {
                            acc = JSValue.FromNumber(acc._num + 1);
                            ip = ref Unsafe.Add(ref ip, 2);
                            goto starLookahead;
                        }
                    }
#endif
                    // Also numbers whose feedback changes (UnaryOp updates it).
                    acc = UnaryOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2);
                    goto starLookahead;
                case Bytecode.Dec:
#if V8SHARP_NATIVE_HEAP
                    if ((acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 1) & 1) != 0)
                    {
                        long sum = (long)(int)acc._v - 2;
                        if (sum == (int)sum)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)sum);
                            ip = ref Unsafe.Add(ref ip, 2);
                            goto starLookahead;
                        }
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    if (acc._obj == NumberTag.Instance)
                    {
                        byte feedback = Unsafe.Add(ref ip, 1);
                        if (InterpreterOps.IsNumberFeedbackSaturated(feedback) ||
                            InterpreterOps.BinaryFeedbackIncludesSmi(feedback) && InterpreterOps.TryGetSmi(acc._num, out int i) &&
                            i != JSValue.SmiMinValue)
                        {
                            acc = JSValue.FromNumber(acc._num - 1);
                            ip = ref Unsafe.Add(ref ip, 2);
                            goto starLookahead;
                        }
                    }
#endif
                    // Also numbers whose feedback changes (UnaryOp updates it).
                    acc = UnaryOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2);
                    goto starLookahead;
                case Bytecode.Negate:
                case Bytecode.BitwiseNot:
                    acc = UnaryOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2);
                    continue;
                case Bytecode.LogicalNot:
                    acc = JSValue.FromBoolean(!ReferenceEquals(acc._obj, Oddball.True));
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                case Bytecode.TypeOf:
                    acc = InterpreterOps.TypeOf(st.Isolate, acc, InterpreterRuntime.FrameFeedbackVector(ref fpSlot), Unsigned<TS>(ref ip, 1));
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    goto starLookahead;

                // ---- Binary operators with an immediate ---------------------------------------------------------
                case Bytecode.AddSmi:
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        long sum = (long)(int)acc._v + 2 * (sbyte)Unsafe.Add(ref ip, 1);
                        if (sum == (int)sum)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)sum);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    if (acc._obj == NumberTag.Instance)
                    {
                        byte feedback = Unsafe.Add(ref ip, 1 + S);
                        int imm = Signed<TS>(ref ip, 1);
                        if (InterpreterOps.IsNumberFeedbackSaturated(feedback) ||
                            InterpreterOps.BinaryFeedbackIncludesSmi(feedback) && InterpreterOps.TryGetSmi(acc._num, out int l) &&
                            InterpreterOps.IsSmiRange(l + imm))
                        {
                            acc = JSValue.FromNumber(acc._num + imm);
                            ip = ref Unsafe.Add(ref ip, 2 + S);
                            goto starLookahead;
                        }
                    }
#endif
                    // Also numbers whose feedback changes (BinarySmiOp updates it).
                    acc = BinarySmiOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    goto starLookahead;
                case Bytecode.SubSmi:
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        long sum = (long)(int)acc._v - 2 * (sbyte)Unsafe.Add(ref ip, 1);
                        if (sum == (int)sum)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)sum);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    if (acc._obj == NumberTag.Instance)
                    {
                        byte feedback = Unsafe.Add(ref ip, 1 + S);
                        int imm = Signed<TS>(ref ip, 1);
                        if (InterpreterOps.IsNumberFeedbackSaturated(feedback) ||
                            InterpreterOps.BinaryFeedbackIncludesSmi(feedback) && InterpreterOps.TryGetSmi(acc._num, out int l) &&
                            InterpreterOps.IsSmiRange(l - imm))
                        {
                            acc = JSValue.FromNumber(acc._num - imm);
                            ip = ref Unsafe.Add(ref ip, 2 + S);
                            goto starLookahead;
                        }
                    }
#endif
                    // Also numbers whose feedback changes (BinarySmiOp updates it).
                    acc = BinarySmiOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    goto starLookahead;
                case Bytecode.MulSmi:
                case Bytecode.DivSmi:
                case Bytecode.ModSmi:
#if V8SHARP_NATIVE_HEAP
                    // A remainder of a non-negative Smi by a positive one (a negative dividend can give -0).
                    if (typeof(TS) == typeof(SingleScale) && ip == (byte)Bytecode.ModSmi && (acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        int x = (int)acc._v >> 1, y = (sbyte)Unsafe.Add(ref ip, 1);
                        if (x >= 0 && y > 0)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)x % (uint)y << 1 | 1);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
                    acc = BinarySmiOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    continue;
                case Bytecode.BitwiseOrSmi:
                case Bytecode.BitwiseXorSmi:
                case Bytecode.BitwiseAndSmi:
                case Bytecode.ShiftLeftSmi:
                case Bytecode.ShiftRightSmi:
                case Bytecode.ShiftRightLogicalSmi:
                {
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        int x = (int)acc._v, y = (sbyte)Unsafe.Add(ref ip, 1);
                        long z = ip == (byte)Bytecode.BitwiseAndSmi ? x & (y << 1 | 1)
                            : ip == (byte)Bytecode.BitwiseOrSmi ? x | y << 1
                            : ip == (byte)Bytecode.ShiftRightSmi ? x >> (y & 31) | 1
                            : ip == (byte)Bytecode.ShiftLeftSmi ? ((long)((x >> 1) << (y & 31)) << 1) | 1
                            : ip == (byte)Bytecode.BitwiseXorSmi ? x ^ y << 1
                            : ((long)((uint)(x >> 1) >> (y & 31)) << 1) | 1;
                        if (z == (int)z)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)z);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
#if V8SHARP_NATIVE_HEAP
                    acc = BinarySmiOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#else
                    // One call site for the six operators (InterpreterBitwise.TryAnySmi).
                    JSValue result = InterpreterBitwise.TryAnySmi((Bytecode)ip, acc, Signed<TS>(ref ip, 1),
                        ref Unsafe.Add(ref ip, 1 + S));
                    acc = result._obj is not null ? result : BinarySmiOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#endif
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    continue;
                }

                // ---- Binary operators ----------------------------------------------------------------------
                case Bytecode.Add:
                {
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) & acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        long sum = (long)(int)Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) + (int)acc._v - 1;
                        if (sum == (int)sum)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)sum);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    JSValue lhs = Reg<TS>(ref fpSlot, ref ip, 1);
                    if (lhs._obj == NumberTag.Instance && acc._obj == NumberTag.Instance)
                    {
                        byte feedback = Unsafe.Add(ref ip, 1 + S);
                        if (InterpreterOps.IsNumberFeedbackSaturated(feedback) ||
                            InterpreterOps.BinaryFeedbackIncludesSmi(feedback) && InterpreterOps.TryGetSmi(lhs._num, out int l) && InterpreterOps.TryGetSmi(acc._num, out int r) && InterpreterOps.IsSmiRange(l + r))
                        {
                            acc = JSValue.FromNumber(lhs._num + acc._num);
                            ip = ref Unsafe.Add(ref ip, 2 + S);
                            goto starLookahead;
                        }
                    }
#endif
                    // Also numbers whose feedback changes (AddSlow updates it).
#if V8SHARP_NATIVE_HEAP
                    acc = NumberOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#else
                    acc = AddSlow<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#endif
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    goto starLookahead;
                }
                case Bytecode.Sub:
                {
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) & acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        long sum = (long)(int)Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) - (int)acc._v + 1;
                        if (sum == (int)sum)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)sum);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    JSValue lhs = Reg<TS>(ref fpSlot, ref ip, 1);
                    if (lhs._obj == NumberTag.Instance && acc._obj == NumberTag.Instance)
                    {
                        byte feedback = Unsafe.Add(ref ip, 1 + S);
                        if (InterpreterOps.IsNumberFeedbackSaturated(feedback) ||
                            InterpreterOps.BinaryFeedbackIncludesSmi(feedback) && InterpreterOps.TryGetSmi(lhs._num, out int l) && InterpreterOps.TryGetSmi(acc._num, out int r) && InterpreterOps.IsSmiRange(l - r))
                        {
                            acc = JSValue.FromNumber(lhs._num - acc._num);
                            ip = ref Unsafe.Add(ref ip, 2 + S);
                            goto starLookahead;
                        }
                    }
#endif
                    // Also numbers whose feedback changes (BinaryOp updates it).
#if V8SHARP_NATIVE_HEAP
                    acc = NumberOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#else
                    acc = BinaryOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#endif
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    goto starLookahead;
                }
                case Bytecode.Mul:
                {
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) & acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        // The untagged left times the doubled right, then the tag; zero may be -0.
                        long sum = (long)((int)Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) >> 1) * ((int)acc._v - 1) + 1;
                        if (sum == (int)sum && sum != 1)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)sum);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
#if !V8SHARP_NATIVE_HEAP
                    JSValue lhs = Reg<TS>(ref fpSlot, ref ip, 1);
                    if (lhs._obj == NumberTag.Instance && acc._obj == NumberTag.Instance)
                    {
                        byte feedback = Unsafe.Add(ref ip, 1 + S);
                        if (InterpreterOps.IsNumberFeedbackSaturated(feedback) ||
                            InterpreterOps.BinaryFeedbackIncludesSmi(feedback) && InterpreterOps.IsSmiDouble(lhs._num) && InterpreterOps.IsSmiDouble(acc._num) && InterpreterOps.IsSmiDouble(lhs._num * acc._num))
                        {
                            acc = JSValue.FromNumber(lhs._num * acc._num);
                            ip = ref Unsafe.Add(ref ip, 2 + S);
                            goto starLookahead;
                        }
                    }
#endif
                    // Also numbers whose feedback changes (BinaryOp updates it).
#if V8SHARP_NATIVE_HEAP
                    acc = NumberOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#else
                    acc = BinaryOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#endif
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    goto starLookahead;
                }
                case Bytecode.Div:
                case Bytecode.Mod:
#if V8SHARP_NATIVE_HEAP
                    // A remainder of a non-negative Smi by a positive one (a negative dividend can give -0).
                    if (typeof(TS) == typeof(SingleScale) && ip == (byte)Bytecode.Mod && (Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) & acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        int x = (int)Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) >> 1, y = (int)acc._v >> 1;
                        if (x >= 0 && y > 0)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)x % (uint)y << 1 | 1);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
#if V8SHARP_NATIVE_HEAP
                    acc = NumberOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#else
                    acc = BinaryOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#endif
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    continue;
                case Bytecode.BitwiseOr:
                case Bytecode.BitwiseXor:
                case Bytecode.BitwiseAnd:
                case Bytecode.ShiftLeft:
                case Bytecode.ShiftRight:
                case Bytecode.ShiftRightLogical:
                {
#if V8SHARP_NATIVE_HEAP
                    if (typeof(TS) == typeof(SingleScale) && (Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))) & acc._v & 1) != 0 && (NativeBinarySmi >> Unsafe.Add(ref ip, 2) & 1) != 0)
                    {
                        int x = (int)Unsafe.As<JSValue, uint>(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)(sbyte)Unsafe.Add(ref ip, 1))), y = (int)acc._v >> 1;
                        long z = ip == (byte)Bytecode.BitwiseAnd ? x & (y << 1 | 1)
                            : ip == (byte)Bytecode.BitwiseOr ? x | y << 1
                            : ip == (byte)Bytecode.ShiftRight ? x >> (y & 31) | 1
                            : ip == (byte)Bytecode.ShiftLeft ? ((long)((x >> 1) << (y & 31)) << 1) | 1
                            : ip == (byte)Bytecode.BitwiseXor ? x ^ y << 1
                            : ((long)((uint)(x >> 1) >> (y & 31)) << 1) | 1;
                        if (z == (int)z)
                        {
                            acc = Unsafe.BitCast<uint, JSValue>((uint)(int)z);
                            ip = ref Unsafe.Add(ref ip, 3);
                            goto starLookahead;
                        }
                    }
#endif
#if V8SHARP_NATIVE_HEAP
                    acc = BinaryOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#else
                    // One call site for the six operators (InterpreterBitwise.TryAny).
                    JSValue lhs = Reg<TS>(ref fpSlot, ref ip, 1);
                    JSValue result = acc._obj == NumberTag.Instance && lhs._obj == NumberTag.Instance
                        ? InterpreterBitwise.TryAny((Bytecode)ip, lhs._num, acc._num, ref Unsafe.Add(ref ip, 1 + S))
                        : default;
                    acc = result._obj is not null ? result : BinaryOp<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
#endif
                    ip = ref Unsafe.Add(ref ip, 2 + S);
                    continue;
                }

                // ---- for-in / for-of ------------------------------------------------------------------------------------------------------
                case Bytecode.ForInEnumerate:
                    acc = ForInEnumerate<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;
                case Bytecode.ForInPrepare:
                    ForInPrepare<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    acc = JSValue.Zero;
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    continue;
                case Bytecode.ForInNext:
                    acc = ForInNext<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 4 * S);
                    continue;
                case Bytecode.ForInStep:
                {
                    ref JSValue index = ref Reg<TS>(ref fpSlot, ref ip, 1);
                    index = JSValue.FromNumber(index._num + 1);
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;
                }
                case Bytecode.CreateArrayLiteral:
                    acc = CreateArrayLiteral<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + 2 * S);
                    continue;
                case Bytecode.CreateEmptyArrayLiteral:
                    acc = CreateEmptyArrayLiteral<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + S);
                    continue;
                case Bytecode.CreateObjectLiteral:
                    acc = CreateObjectLiteral<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + 2 * S);
                    continue;
                case Bytecode.CreateEmptyObjectLiteral:
                    acc = CreateEmptyObjectLiteral(st.Isolate, ref st);
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                case Bytecode.CreateClosure:
                    acc = CreateClosure<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 2 + 2 * S);
                    continue;
                case Bytecode.CreateFunctionContext:
                case Bytecode.CreateFunctionContextWithCells:
                case Bytecode.CreateEvalContext:
                    acc = CreateFunctionContext<TS>(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    ip = ref Unsafe.Add(ref ip, 1 + 2 * S);
                    continue;

                // ---- Arguments allocation --------------------------------------------------------------------------------------
                case Bytecode.CreateMappedArguments:
                    acc = CreateMappedArguments(st.Isolate, ref st);
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;
                case Bytecode.CreateUnmappedArguments:
                    acc = CreateUnmappedArguments(st.Isolate, ref st);
                    ip = ref Unsafe.Add(ref ip, 1);
                    continue;

                case Bytecode.Wide:
                case Bytecode.ExtraWide:
                {
                    if ((typeof(TS) != typeof(SingleScale))) ThrowNestedPrefix();
                    // LdaSmi with a 16-bit immediate (loop bounds, constants) and
                    // the register moves of functions with more than 128 registers
                    // (Emscripten code) are the frequent prefixed bytecodes; the
                    // others run in RunWide, out of this method for its inlining
                    // budget (they were here, and pushed the helpers of the
                    // unprefixed handlers over it).
                    if ((Bytecode)ip == Bytecode.Wide)
                    {
                        Bytecode wide = (Bytecode)Unsafe.Add(ref ip, 1);
                        if (wide == Bytecode.LdaSmi)
                        {
                            acc = JSValue.FromInt(Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref ip, 2)));
                            ip = ref Unsafe.Add(ref ip, 4);
                            goto starLookahead;
                        }
                        if (wide == Bytecode.Ldar)
                        {
                            acc = Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref ip, 2)));
                            ip = ref Unsafe.Add(ref ip, 4);
                            continue;
                        }
                        if (wide == Bytecode.Star)
                        {
                            StoreRegister(ref Unsafe.Subtract(ref Unsafe.Subtract(ref fpSlot, kRegBase), (nint)Unsafe.ReadUnaligned<short>(ref Unsafe.Add(ref ip, 2))), acc);
                            ip = ref Unsafe.Add(ref ip, 4);
                            continue;
                        }
                    }
                    called = RunWide(st.Isolate, ref st, ref fpSlot, ref ip, acc);
                    if (!ReferenceEquals(called._obj, InterpreterInlineCalls.NotHandledMarker))
                    {
                        if (ReferenceEquals(called._obj, InterpreterInlineCalls.FrameEnteredMarker)) goto entered;
                        acc = called;
                        ip = ref st.ResumeIp;
                        goto starLookahead;
                    }
                    st.Pc = PcOf(ref fpSlot, ref ip) + 1;
                    st.Accumulator = acc;
                    if (RunPrefixed(st.Isolate, ref st)) return st.Accumulator;
                    // A call handler may have entered a frame (st describes it).
                    goto reload;
                }

                default:
                {
                    // The rare bytecodes (LoopCold): they are out of this method so the
                    // JIT's inlining budget goes to the frequent handlers.
                    st.Accumulator = acc;
                    int next = LoopCold<TS>(st.Isolate, ref st, PcOf(ref fpSlot, ref ip));
                    acc = st.Accumulator;
                    if (next >= 0)
                    {
                        ip = ref IpAt(st.Bytecode, next);
                        continue;
                    }
                    if (next == kColdReload) goto reload;
                    return acc;
                }
            }
        }
    }

#if !STARTUP_LOOP
    const int kColdReload = -1;
    const int kColdReturn = -2;

    /// <summary>
    /// The handlers of the bytecodes that are rare in hot code. Returns the next
    /// bytecode offset, or kColdReload / kColdReturn; the accumulator is passed in
    /// <see cref="InterpreterState.Accumulator"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int LoopCold<TS>(Isolate isolate, ref InterpreterState st, int pc) where TS : struct, IOperandScale
    {
        int S = typeof(TS) == typeof(SingleScale) ? 1 : typeof(TS) == typeof(DoubleScale) ? 2 : 4;
        ref JSValue fpSlot = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(isolate.RegisterStack), st.Fp);
        ref byte code = ref MemoryMarshal.GetArrayDataReference(st.Bytecode.Bytecodes);
        InterpreterRuntime.SetFramePc(ref fpSlot, pc);
        JSValue acc = st.Accumulator;
        switch ((Bytecode)Unsafe.Add(ref code, pc))
        {
            // ---- Prefixes ----------------------------------------------------------
            // ---- Lookup slots ------------------------------------------------------------------
            case Bytecode.LdaLookupSlot:
                acc = RuntimeScopes.LoadLookupSlot(isolate, st.Context, st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)].UncheckedAs<JSString>(),
                    ShouldThrow.ThrowOnError);
                pc += 1 + S;
                goto next;
            case Bytecode.LdaLookupSlotInsideTypeof:
                acc = RuntimeScopes.LoadLookupSlot(isolate, st.Context, st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)].UncheckedAs<JSString>(),
                    ShouldThrow.DontThrow);
                pc += 1 + S;
                goto next;
            case Bytecode.LdaLookupContextSlotNoCell:
            case Bytecode.LdaLookupContextSlot:
            case Bytecode.LdaLookupContextSlotNoCellInsideTypeof:
            case Bytecode.LdaLookupContextSlotInsideTypeof:
            {
                int slot = Unsigned<TS>(ref code, pc + 1 + S);
                int depth = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                Context? slotContext = InterpreterOps.ContextWithoutExtensionsUpToDepth(st.Context, depth);
                if (slotContext is not null)
                {
                    acc = slotContext.Slots[slot];
                }
                else
                {
                    Bytecode b = (Bytecode)Unsafe.Add(ref code, pc);
                    bool insideTypeof = b is Bytecode.LdaLookupContextSlotNoCellInsideTypeof or Bytecode.LdaLookupContextSlotInsideTypeof;
                    acc = RuntimeScopes.LoadLookupSlot(isolate, st.Context, st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)].UncheckedAs<JSString>(),
                        insideTypeof ? ShouldThrow.DontThrow : ShouldThrow.ThrowOnError);
                }
                pc += 1 + 3 * S;
                goto next;
            }
            case Bytecode.LdaLookupGlobalSlot:
            case Bytecode.LdaLookupGlobalSlotInsideTypeof:
            {
                int depth = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                bool insideTypeof = (Bytecode)Unsafe.Add(ref code, pc) == Bytecode.LdaLookupGlobalSlotInsideTypeof;
                var name = st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)].UncheckedAs<JSString>();
                if (InterpreterOps.ContextWithoutExtensionsUpToDepth(st.Context, depth) is not null)
                {
                    int slot = Unsigned<TS>(ref code, pc + 1 + S);
                    acc = LoadGlobalIC.Load(isolate, st.FeedbackVector, slot, st.Context, name, insideTypeof ? TypeofMode.Inside : TypeofMode.NotInside);
                }
                else
                {
                    acc = RuntimeScopes.LoadLookupSlot(isolate, st.Context, name,
                        insideTypeof ? ShouldThrow.DontThrow : ShouldThrow.ThrowOnError);
                }
                pc += 1 + 3 * S;
                goto next;
            }
            case Bytecode.StaLookupSlot:
            {
                var name = st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)].UncheckedAs<JSString>();
                byte flags = (byte)Byte(ref code, pc + 1 + S);
                acc = RuntimeScopes.StoreLookupSlot(isolate, st.Context, name, acc,
                    StoreLookupSlotFlags.GetLanguageMode(flags) == LanguageMode.Strict
                        ? V8Sharp.Common.LanguageMode.Strict
                        : V8Sharp.Common.LanguageMode.Sloppy,
                    StoreLookupSlotFlags.IsLookupHoistingMode(flags));
                pc += 2 + S;
                goto next;
            }
            case Bytecode.GetNamedPropertyFromSuper:
            {
                JSValue receiver = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                var name = st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1 + S)].UncheckedAs<Name>();
                int slot = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                acc = LoadIC.LoadSuper(isolate, st.FeedbackVector, slot, receiver, acc, name);
                pc += 1 + 3 * S;
                goto next;
            }
            case Bytecode.GetEnumeratedKeyedProperty:
            {
                JSValue obj = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                JSValue enumIndex = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + S));
                JSValue cacheType = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + 2 * S));
                int slot = Unsigned<TS>(ref code, pc + 1 + 3 * S);
                acc = KeyedLoadIC.LoadEnumerated(isolate, st.FeedbackVector, slot, obj, acc, enumIndex, cacheType);
                pc += 1 + 4 * S;
                goto next;
            }
            case Bytecode.GetPrivateField:
            {
                Context c = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)).UncheckedAs<Context>();
                int slotIndex = Unsigned<TS>(ref code, pc + 1 + S);
                int depth = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                JSValue symbol = InterpreterRuntime.GetContextAtDepth(c, depth).Slots[slotIndex];
                JSValue obj = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + 3 * S));
                int slot = Unsigned<TS>(ref code, pc + 1 + 4 * S);
                acc = KeyedLoadIC.Load(isolate, st.FeedbackVector, slot, obj, symbol);
                pc += 1 + 5 * S;
                goto next;
            }

            // ---- Module variables -------------------------------------------------------------------
            case Bytecode.LdaModuleVariable:
            {
                int cellIndex = Signed<TS>(ref code, pc + 1);
                int depth = Unsigned<TS>(ref code, pc + 1 + S);
                acc = InterpreterOps.LoadModuleVariable(isolate, InterpreterRuntime.GetContextAtDepth(st.Context, depth), cellIndex);
                pc += 1 + 2 * S;
                goto next;
            }
            case Bytecode.StaModuleVariable:
            {
                int cellIndex = Signed<TS>(ref code, pc + 1);
                int depth = Unsigned<TS>(ref code, pc + 1 + S);
                InterpreterOps.StoreModuleVariable(isolate, InterpreterRuntime.GetContextAtDepth(st.Context, depth), cellIndex, acc);
                pc += 1 + 2 * S;
                goto next;
            }
            case Bytecode.DefineKeyedOwnProperty:
            {
                JSValue obj = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                JSValue key = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + S));
                int flags = Byte(ref code, pc + 1 + 2 * S);
                int slot = Unsigned<TS>(ref code, pc + 2 + 2 * S);
                KeyedStoreIC.DefineKeyedOwn(isolate, st.FeedbackVector, slot, obj, key, acc, (DefineKeyedOwnPropertyFlags)flags);
                pc += 2 + 3 * S;
                goto next;
            }
            case Bytecode.DefineKeyedOwnPropertyInLiteral:
            {
                JSValue obj = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                JSValue name = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + S));
                int flags = Byte(ref code, pc + 1 + 2 * S);
                int slot = Unsigned<TS>(ref code, pc + 2 + 2 * S);
                RuntimeObject.DefineKeyedOwnPropertyInLiteral(isolate, obj, name, acc,
                    (DefineKeyedOwnPropertyInLiteralFlags)flags, st.FeedbackVector, slot);
                pc += 2 + 3 * S;
                goto next;
            }
            case Bytecode.SetPrototypeProperties:
            {
                JSValue boilerplate = st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)];
                int startSlot = Unsigned<TS>(ref code, pc + 1 + S);
                acc = RuntimeLiterals.SetPrototypeProperties(isolate, st.Context, acc, boilerplate.UncheckedAs<ObjectBoilerplateDescription>(),
                    JSFunctionFeedback.GetClosureFeedbackCellArray(st.Function), startSlot);
                pc += 1 + 2 * S;
                goto next;
            }
            case Bytecode.SetPrivateField:
            {
                Context c = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)).UncheckedAs<Context>();
                int slotIndex = Unsigned<TS>(ref code, pc + 1 + S);
                int depth = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                JSValue symbol = InterpreterRuntime.GetContextAtDepth(c, depth).Slots[slotIndex];
                JSValue obj = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + 3 * S));
                int slot = Unsigned<TS>(ref code, pc + 1 + 4 * S);
                KeyedStoreIC.Store(isolate, st.FeedbackVector, slot, obj, symbol, acc);
                pc += 1 + 5 * S;
                goto next;
            }
            case Bytecode.Exp:
                acc = InterpreterOps.Binary(isolate, Operation.Exponentiate, Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)), acc,
                    ref Unsafe.Add(ref code, pc + 1 + S));
                pc += 2 + S;
                goto next;
            case Bytecode.Add_StringConstant_Internalize:
            {
                JSValue lhs = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                int slot = Unsigned<TS>(ref code, pc + 1 + S);
                int variant = Byte(ref code, pc + 1 + 2 * S);
                acc = InterpreterOps.AddStringConstantAndInternalize(isolate, st.FeedbackVector, slot, lhs, acc,
                    (AddStringConstantAndInternalizeVariant)variant);
                pc += 2 + 2 * S;
                goto next;
            }
            case Bytecode.ExpSmi:
                acc = InterpreterOps.Binary(isolate, Operation.Exponentiate, acc, JSValue.FromInt(Signed<TS>(ref code, pc + 1)),
                    ref Unsafe.Add(ref code, pc + 1 + S));
                pc += 2 + S;
                goto next;
            case Bytecode.DeletePropertyStrict:
                acc = RuntimeObject.DeleteProperty(isolate, Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)), acc,
                    V8Sharp.Common.LanguageMode.Strict);
                pc += 1 + S;
                goto next;
            case Bytecode.DeletePropertySloppy:
                acc = RuntimeObject.DeleteProperty(isolate, Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)), acc,
                    V8Sharp.Common.LanguageMode.Sloppy);
                pc += 1 + S;
                goto next;
            case Bytecode.GetSuperConstructor:
                Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)) = InterpreterOps.GetSuperConstructor(isolate, acc.As<JSFunction>());
                pc += 1 + S;
                goto next;
            case Bytecode.FindNonDefaultConstructorOrConstruct:
            {
                var thisFunction = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)).As<JSFunction>();
                JSValue newTarget = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + S));
                int output = Signed<TS>(ref code, pc + 1 + 2 * S);
                InterpreterOps.FindNonDefaultConstructorOrConstruct(isolate, thisFunction, newTarget,
                    out JSValue first, out JSValue second);
                Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + output) = first;
                Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + output - 1) = second;
                pc += 1 + 3 * S;
                goto next;
            }
            case Bytecode.CallWithSpread:
            {
                JSValue callee = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                int first = InterpreterRuntime.kRegisterOperandBase - Signed<TS>(ref code, pc + 1 + S);
                int count = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                int slot = Unsigned<TS>(ref code, pc + 1 + 3 * S);
                InterpreterCalls.CollectCallFeedback(isolate, st.FeedbackVector, slot, callee);
                acc = InterpreterCalls.CallWithSpread(isolate, callee, isolate.RegisterStack.AsSpan(st.Fp + first, count));
                pc += 1 + 4 * S;
                goto next;
            }
            case Bytecode.CallRuntimeForPair:
            {
                int id = Short(ref code, pc + 1);
                int first = InterpreterRuntime.kRegisterOperandBase - Signed<TS>(ref code, pc + 3);
                int count = Unsigned<TS>(ref code, pc + 3 + S);
                int output = Signed<TS>(ref code, pc + 3 + 2 * S);
                JSValue result0 = RuntimeTable.CallForPair(isolate, (FunctionId)id, isolate.RegisterStack.AsSpan(st.Fp + first, count),
                    out JSValue result1);
                Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + output) = result0;
                Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + output - 1) = result1;
                acc = result0;
                pc += 3 + 3 * S;
                goto next;
            }
            case Bytecode.CallJSRuntime:
            {
                int index = Byte(ref code, pc + 1);
                int first = InterpreterRuntime.kRegisterOperandBase - Signed<TS>(ref code, pc + 2);
                int count = Unsigned<TS>(ref code, pc + 2 + S);
                JSValue target = st.Context.NativeContext.Slots[index];
                acc = InterpreterCalls.Call(isolate, target, default(JSValue), st.Fp + first, count,
                    ConvertReceiverMode.NullOrUndefined);
                pc += 2 + 2 * S;
                goto next;
            }
            case Bytecode.ConstructWithSpread:
            {
                JSValue constructor = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                int first = InterpreterRuntime.kRegisterOperandBase - Signed<TS>(ref code, pc + 1 + S);
                int count = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                int slot = Unsigned<TS>(ref code, pc + 1 + 3 * S);
                acc = InterpreterCalls.ConstructWithSpread(isolate, st.FeedbackVector, slot, constructor, acc, isolate.RegisterStack.AsSpan(st.Fp + first, count));
                pc += 1 + 4 * S;
                goto next;
            }
            case Bytecode.ConstructForwardAllArgs:
            {
                JSValue constructor = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                int slot = Unsigned<TS>(ref code, pc + 1 + S);
                acc = InterpreterCalls.ConstructForwardAllArgs(isolate, st.FeedbackVector, slot, constructor, acc, st.Fp, st.Argc);
                pc += 1 + 2 * S;
                goto next;
            }

            // ---- Cast operators ---------------------------------------------------------------------------------------
            case Bytecode.ToName:
                acc = ObjectOps.ToName(isolate, acc);
                pc += 1;
                goto next;
            case Bytecode.ToObject:
                Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)) = acc.IsJSReceiver ? acc : ObjectOps.ToObject(isolate, acc);
                pc += 1 + S;
                goto next;
            case Bytecode.ToString:
                if (!acc.IsString) acc = ObjectOps.ToString(isolate, acc);
                pc += 1;
                goto next;

            // ---- Literals ----------------------------------------------------------------------------------------------
            case Bytecode.CreateRegExpLiteral:
            {
                JSValue pattern = st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)];
                int slot = Unsigned<TS>(ref code, pc + 1 + S);
                int flags = Short(ref code, pc + 1 + 2 * S);
                acc = RuntimeLiterals.CreateRegExpLiteral(isolate, st.FeedbackVector, slot, pattern.UncheckedAs<JSString>(), flags);
                pc += 3 + 2 * S;
                goto next;
            }
            case Bytecode.CreateArrayFromIterable:
                acc = InterpreterIterators.IterableToListWithSymbolLookup(isolate, acc);
                pc += 1;
                goto next;
            case Bytecode.CloneObject:
            {
                JSValue source = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                int flags = Byte(ref code, pc + 1 + S);
                int slot = Unsigned<TS>(ref code, pc + 2 + S);
                acc = CloneObjectIC.Clone(isolate, st.FeedbackVector, slot, source, CreateObjectLiteralFlags.DecodeFlags((byte)flags));
                pc += 2 + 2 * S;
                goto next;
            }
            case Bytecode.GetTemplateObject:
            {
                JSValue description = st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)];
                int slot = Unsigned<TS>(ref code, pc + 1 + S);
                acc = RuntimeLiterals.GetTemplateObject(isolate, st.Function.Shared, description.UncheckedAs<TemplateObjectDescription>(), st.FeedbackVector, slot);
                pc += 1 + 2 * S;
                goto next;
            }

            // ---- Context allocation ----------------------------------------------------------------------------------------
            case Bytecode.CreateBlockContext:
                acc = isolate.Factory.NewBlockContext(st.Context, st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)].UncheckedAs<ScopeInfo>());
                pc += 1 + S;
                goto next;
            case Bytecode.CreateCatchContext:
            {
                JSValue exception = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                var scopeInfo = st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1 + S)].UncheckedAs<ScopeInfo>();
                acc = isolate.Factory.NewCatchContext(st.Context, scopeInfo, exception);
                pc += 1 + 2 * S;
                goto next;
            }
            case Bytecode.CreateWithContext:
            {
                JSValue obj = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                var scopeInfo = st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1 + S)].UncheckedAs<ScopeInfo>();
                acc = RuntimeScopes.PushWithContext(isolate, st.Context, obj, scopeInfo);
                pc += 1 + 2 * S;
                goto next;
            }
            case Bytecode.CreateRestParameter:
                acc = InterpreterArguments.NewRestParameter(isolate, st.Function, st.Fp, st.Argc);
                pc += 1;
                goto next;
            case Bytecode.JumpConstant:
                pc += (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num;
                goto next;
            case Bytecode.JumpIfNullConstant:
                pc += acc.IsNull ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfNotNullConstant:
                pc += !acc.IsNull ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfUndefinedConstant:
                pc += acc.IsUndefined ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfNotUndefinedConstant:
                pc += !acc.IsUndefined ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfUndefinedOrNullConstant:
                pc += acc.IsNullOrUndefined ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfTrueConstant:
                pc += acc.IsTrue ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfFalseConstant:
                pc += acc.IsFalse ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfJSReceiverConstant:
                pc += acc.IsJSReceiver ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfForInDoneConstant:
            {
                JSValue index = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + S));
                JSValue cacheLength = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + 2 * S));
                pc += index.IsIdenticalTo(cacheLength) ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + 3 * S;
                goto next;
            }
            case Bytecode.JumpIfToBooleanTrueConstant:
                pc += InterpreterOps.ToBoolean(acc) ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.JumpIfToBooleanFalseConstant:
                pc += !InterpreterOps.ToBoolean(acc) ? (int)st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]._num : 1 + S;
                goto next;
            case Bytecode.ForOfNext:
            {
                JSValue obj = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                JSValue next = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1 + S));
                int slot = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                acc = InterpreterIterators.ForOfNext(isolate, st.FeedbackVector, slot, obj, next);
                pc += 1 + 3 * S;
                goto next;
            }

            // ---- Non-local control flow ------------------------------------------------------------------------------------------------
            case Bytecode.SetPendingMessage:
            {
                JSValue previous = isolate.PendingMessage;
                isolate.PendingMessage = acc;
                acc = previous;
                pc += 1;
                goto next;
            }
            case Bytecode.ReThrow:
            {
                // Runtime_ReThrow: rethrows with the pending message.
                JSMessageObject? message = isolate.PendingMessage.HeapObjectOrNull as JSMessageObject;
                if (TryDispatchToHandler(isolate, ref st, acc, message))
                {
                    pc = st.Pc;
                    acc = st.Accumulator;
                    goto next;
                }
                throw new JavaScriptException(acc, message);
            }
            case Bytecode.ThrowReferenceErrorIfTdzHole:
                if (acc.IsTheHole)
                {
                    RuntimeScopes.ThrowAccessedUninitializedVariable(isolate, st.Bytecode.ConstantPoolValues![Unsigned<TS>(ref code, pc + 1)]);
                }
                pc += 1 + S;
                goto next;
            case Bytecode.ThrowSuperNotCalledIfTdzHole:
                if (acc.IsTheHole) isolate.ThrowReferenceError(MessageTemplate.SuperNotCalled);
                pc += 1;
                goto next;
            case Bytecode.ThrowSuperAlreadyCalledIfNotTdzHole:
                if (!acc.IsTheHole) isolate.ThrowReferenceError(MessageTemplate.SuperAlreadyCalled);
                pc += 1;
                goto next;
            case Bytecode.ThrowIfNotSuperConstructor:
            {
                JSValue constructor = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                if (!ObjectOps.IsConstructor(constructor)) RuntimeClasses.ThrowNotSuperConstructor(isolate, constructor, st.Function);
                pc += 1 + S;
                goto next;
            }

            // ---- Generators ---------------------------------------------------------------------------------------------------------------
            case Bytecode.SwitchOnGeneratorState:
            {
                JSValue maybeGenerator = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                if (maybeGenerator.IsUndefined)
                {
                    pc += 1 + 3 * S;
                    goto next;
                }
                var generator = maybeGenerator.As<JSGeneratorObject>();
                int state = generator.ContinuationValue;
                generator.ContinuationValue = JSGeneratorObject.kGeneratorExecuting;
                st.Context = generator.Context;
                isolate.Context = st.Context;
                int tableStart = Unsigned<TS>(ref code, pc + 1 + S);
                int tableLength = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                if ((uint)state >= (uint)tableLength) throw new InvalidOperationException("V8Sharp: bad generator state");
                pc += (int)st.Bytecode.ConstantPoolValues![tableStart + state]._num;
                goto next;
            }
            case Bytecode.SuspendGenerator:
            {
                var generator = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)).As<JSGeneratorObject>();
                int first = InterpreterRuntime.kRegisterOperandBase - Signed<TS>(ref code, pc + 1 + S);
                int count = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                int suspendId = Unsigned<TS>(ref code, pc + 1 + 3 * S);
                InterpreterGenerators.ExportParametersAndRegisterFile(isolate, generator, st.Fp, first, count);
                generator.Context = st.Context;
                generator.ContinuationValue = suspendId;
                // Store the bytecode offset in the [input_or_debug_pos] field, to be used by
                // the inspector.
                generator.InputOrDebugPos = JSValue.FromInt(pc);
                if ((typeof(TS) != typeof(SingleScale)))
                {
                    st.Done = true;
                    st.Accumulator = acc;
                }
                st.Accumulator = acc;
                return kColdReturn;
            }
            case Bytecode.ResumeGenerator:
            {
                var generator = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1)).As<JSGeneratorObject>();
                int first = InterpreterRuntime.kRegisterOperandBase - Signed<TS>(ref code, pc + 1 + S);
                int count = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                InterpreterGenerators.ImportRegisterFile(isolate, generator, st.Fp, first, count);
                // Return the generator's input_or_debug_pos in the accumulator.
                acc = generator.InputOrDebugPos;
                pc += 1 + 3 * S;
                goto next;
            }

            // ---- Iterator protocol --------------------------------------------------------------------------------------------------------
            case Bytecode.GetIterator:
            {
                JSValue receiver = Unsafe.Subtract(ref fpSlot, -InterpreterRuntime.kRegisterOperandBase + Signed<TS>(ref code, pc + 1));
                int loadSlot = Unsigned<TS>(ref code, pc + 1 + S);
                int callSlot = Unsigned<TS>(ref code, pc + 1 + 2 * S);
                acc = InterpreterIterators.GetIterator(isolate, st.FeedbackVector, loadSlot, callSlot, receiver);
                pc += 1 + 3 * S;
                goto next;
            }
            case Bytecode.ArrayDestructure:
            {
                int first = InterpreterRuntime.kRegisterOperandBase - Signed<TS>(ref code, pc + 1);
                int count = Unsigned<TS>(ref code, pc + 1 + S);
                InterpreterIterators.ArrayDestructure(isolate, acc, isolate.RegisterStack.AsSpan(st.Fp + first, count));
                acc = default(JSValue);
                pc += 1 + 2 * S;
                goto next;
            }

            // ---- Debugger, coverage, abort ---------------------------------------------------------------------------------------------------
            case Bytecode.Debugger:
                // Runtime_HandleDebuggerStatement: no debugger is attached.
                acc = default(JSValue);
                pc += 1;
                goto next;
            case Bytecode.IncBlockCounter:
                InterpreterOps.IncBlockCounter(isolate, st.Function, Unsigned<TS>(ref code, pc + 1));
                pc += 1 + S;
                goto next;
            case Bytecode.Abort:
                RuntimeInternal.Abort(isolate, Byte(ref code, pc + 1));
                pc += 2;
                goto next;


            default:
                throw new InvalidOperationException(
                    $"V8Sharp: unexpected bytecode {(Bytecode)Unsafe.Add(ref code, pc)} at offset {pc}");
        }
    next:
        st.Accumulator = acc;
        return pc;
    }
#endif
}
