// V8Sharp only: keeps the interpreter's and the call paths' generic methods in
// precompiled (ReadyToRun) images. V8's handlers are in its embedded builtins.
using V8Sharp.Baseline;
using V8Sharp.Maglev;

namespace V8Sharp.Interpreter;

public static partial class InterpreterExecution
{
    delegate void VoidHandler(Isolate isolate, ref InterpreterState st, ref JSValue fp, ref byte ip);
    delegate void VoidAccHandler(Isolate isolate, ref InterpreterState st, ref JSValue fp, ref byte ip, JSValue acc);
    delegate bool BoolHandler(Isolate isolate, ref InterpreterState st, ref JSValue fp, ref byte ip);
    delegate bool BoolAccHandler(Isolate isolate, ref InterpreterState st, ref JSValue fp, ref byte ip, JSValue acc);
    delegate JSValue ValueHandler(Isolate isolate, ref InterpreterState st, ref JSValue fp, ref byte ip);
    delegate JSValue ValueAccHandler(Isolate isolate, ref InterpreterState st, ref JSValue fp, ref byte ip, JSValue acc);
    delegate JSValue TypedArrayHandler(Isolate isolate, ref JSValue fp, ref byte ip, JSValue acc);
    delegate JSValue LoopEntry(Isolate isolate, ref InterpreterState st);
    delegate int ColdHandler(Isolate isolate, ref InterpreterState st, int pc);

    /// <summary>
    /// The handlers per operand scale. The precompiler skips methods marked
    /// AggressiveOptimization, the dispatch loop among them, and so never sees
    /// the instantiations only the loop calls: without this list they are not in
    /// the image and start in RyuJIT's tier 0. Called by the unit test alone;
    /// compiling it is what makes the precompiler generate them (a delegate,
    /// not a call, so that inlined ones get a body too).
    /// </summary>
    internal static Delegate[] PrecompiledHandlers<TS>() where TS : struct, IOperandScale =>
    [
        new LoopEntry(StartupLoop<TS>),
        new ColdHandler(LoopCold<TS>),
        new TypedArrayHandler(GetKeyedTypedArray<TS>),
        new VoidAccHandler(PushContext<TS>),
        new VoidAccHandler(StaGlobal<TS>),
        new VoidAccHandler(DefineNamedOwnProperty<TS>),
        new VoidAccHandler(SetKeyedPropertySlow<TS>),
        new VoidAccHandler(StaInArrayLiteral<TS>),
        new VoidAccHandler(ForInPrepare<TS>),
        new VoidHandler(PopContext<TS>),
        new ValueAccHandler(LdaGlobal<TS>),
        new ValueAccHandler(GetKeyedProperty<TS>),
        new ValueAccHandler(GetKeyedPropertySlow<TS>),
        new ValueAccHandler(AddSlow<TS>),
        new ValueAccHandler(BinaryOp<TS>),
        new ValueAccHandler(BinarySmiOp<TS>),
        new ValueAccHandler(UnaryOp<TS>),
        new ValueAccHandler(ToNumberOrNumeric<TS>),
        new ValueAccHandler(TestEqual<TS>),
        new ValueAccHandler(Relational<TS>),
        new ValueAccHandler(TestInstanceOf<TS>),
        new ValueAccHandler(TestIn<TS>),
        new ValueAccHandler(TestEqualStrict<TS>),
        new ValueAccHandler(CreateArrayLiteral<TS>),
        new ValueAccHandler(CreateEmptyArrayLiteral<TS>),
        new ValueAccHandler(CreateObjectLiteral<TS>),
        new ValueAccHandler(CreateClosure<TS>),
        new ValueAccHandler(CreateFunctionContext<TS>),
        new ValueAccHandler(ForInEnumerate<TS>),
        new ValueAccHandler(ForInNext<TS>),
        new ValueAccHandler(CallRuntime<TS>),
        new ValueAccHandler(InvokeIntrinsic<TS>),
        new ValueAccHandler(Construct<TS>),
        new ValueAccHandler(ConstructSlow<TS>),
        new ValueHandler(GetNamedProperty<TS>),
        new ValueHandler(CallProperty<TS>),
        new ValueHandler(CallPropertySlow<TS>),
        new ValueHandler(CallProperty0<TS>),
        new ValueHandler(CallProperty0Slow<TS>),
        new ValueHandler(CallProperty1<TS>),
        new ValueHandler(CallProperty1Slow<TS>),
        new ValueHandler(CallProperty2<TS>),
        new ValueHandler(CallProperty2Slow<TS>),
        new ValueHandler(CallUndefinedReceiver<TS>),
        new ValueHandler(CallUndefinedReceiverSlow<TS>),
        new ValueHandler(CallUndefinedReceiver0<TS>),
        new ValueHandler(CallUndefinedReceiver0Slow<TS>),
        new ValueHandler(CallUndefinedReceiver1<TS>),
        new ValueHandler(CallUndefinedReceiver1Slow<TS>),
        new ValueHandler(CallUndefinedReceiver2<TS>),
        new ValueHandler(CallUndefinedReceiver2Slow<TS>),
        new BoolHandler(GetNamedPropertySlow<TS>),
        new BoolAccHandler(SetNamedProperty<TS>),
        new BoolAccHandler(SetNamedPropertySlow<TS>),
        new BoolAccHandler(SetKeyedProperty<TS>),
    ];

    internal static Delegate[] PrecompiledHandlers() =>
    [
        .. PrecompiledHandlers<SingleScale>(), .. PrecompiledHandlers<DoubleScale>(), .. PrecompiledHandlers<QuadrupleScale>(),
        .. BaselineCalls.PrecompiledCalls(),
    ];
}
