// WebAssembly as machine code: what compiled functions of one instance share, and how they are entered, left
// and unwound. The roles of WasmTrustedInstanceData and the jump table (src/wasm/wasm-objects.h,
// src/wasm/jump-table-assembler.h), and of the builtins GenericJSToWasmWrapper, WasmCompileLazy and
// WasmTrap* (src/builtins/x64/builtins-x64.cc, src/builtins/wasm.tq).
//
// A frame, from high to low addresses: the arguments (one slot each, the first lowest), the return address, the
// caller's frame pointer, the function's address in the store, the position of the current call, the caller's
// registers, the locals, the value stack, the outgoing arguments. One result comes back in rax or xmm0, several
// in the instance's buffer. Exceptions do not unwind through the code: C# catches them (Dispatch), and the
// code goes straight back to its entry, which throws them again.
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using V8Sharp.Base;
using V8Sharp.Base.Numbers;
using V8Sharp.Codegen;
using V8Sharp.Codegen.X64;
using V8Sharp.Objects;
using V8Sharp.Wasm;
using Wacs.Core.Instructions;
using Wacs.Core.Runtime;
using Wacs.Core.Runtime.Exceptions;
using Wacs.Core.Runtime.Types;
using Wacs.Core.Types;
using Wacs.Core.Types.Defs;
using Reg = V8Sharp.Codegen.X64.Register;
using AsmJsCode = Wacs.Core.OpCodes.AsmJsCode;
using Label = V8Sharp.Codegen.X64.Label;

namespace V8Sharp.Machine.Wasm;

/// <summary>What the code of an instance reads; r13 points to it.</summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct WasmBlock
{
    public byte* MemoryBase;
    public ulong MemorySize;
    public ulong StackLimit;
    /// <summary>The frame pointer of the entry stub's frame.</summary>
    public ulong* EntryFrame;
    /// <summary>A helper failed: <see cref="MachineWasmModule"/> has the exception.</summary>
    public int Failed, Padding;
    public nint Module;
    /// <summary>rax and xmm0 when the code came back to its entry.</summary>
    public ulong ReturnedInt, ReturnedFloat;
    /// <summary>The results of a function with several, and of helpers; after <see cref="MachineWasmModule.Run"/> all results.</summary>
    public ulong Results;
    public const int kMemoryBase = 0, kMemorySize = 8, kStackLimit = 16, kEntryFrame = 24, kFailed = 32, kModule = 40, kReturnedInt = 48, kReturnedFloat = 56, kResults = 64;
}

/// <summary>A function of an instance, as its calls find it (an entry of V8's jump table).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct WasmCell
{
    public nint Entry;
    /// <summary>1 + the index of the type that a call_indirect last found this function to have.</summary>
    public int Type;
    public int Index;
    public const int kSize = 16, kType = 8;
}

/// <summary>An instruction that the interpreter's own code runs: <paramref name="Results"/> and operands are numbers.</summary>
sealed record WasmInstructionSite(InstructionBase Instruction, WasmKind[] Operands, WasmKind[] Results);

enum WasmHelper : byte { Trap, StackOverflow, Interrupt, Compile, Call, CallIndirect, MemoryGrow, Execute, Truncate, Math, ToInt32 }

/// <summary>A compiled function.</summary>
sealed unsafe class MachineWasmFunction(MachineWasmModule module, FunctionInstance function, int index) : IWasmMachineFunction
{
    public readonly MachineWasmModule Module = module;
    public readonly FunctionInstance Function = function;
    public readonly int Index = index;
    public readonly WasmKind[] Params = WasmKinds.Of(function.Type.ParameterTypes.Types), Results = WasmKinds.Of(function.Type.ResultType.Types);
    public nint Address;

    public bool HasFastWrapper => Results.Length <= 1;

    public JSValue Call(Isolate isolate, ReadOnlySpan<JSValue> args)
    {
        int n = Params.Length;
        ulong* raw = stackalloc ulong[Math.Max(n, 1)];
        for (int i = 0; i < n; i++)
        {
            JSValue v = WasmJsFast.Arg(args, i);
            raw[i] = Params[i] switch
            {
                WasmKind.I32 => (uint)WasmJsFast.ToI32(isolate, v),
                WasmKind.I64 => (ulong)WasmJsFast.ToI64(isolate, v),
                WasmKind.F32 => BitConverter.SingleToUInt32Bits(WasmJsFast.ToF32(isolate, v)),
                _ => BitConverter.DoubleToUInt64Bits(WasmJsFast.ToF64(isolate, v)),
            };
        }
        Module.Run(this, raw, n);
        if (Results.Length == 0) return JSValue.Undefined;
        ulong r = Module.Block->Results;
        return Results[0] switch
        {
            WasmKind.I32 => WasmJsFast.FromI32((int)r),
            WasmKind.I64 => WasmJsFast.FromI64((long)r, isolate),
            WasmKind.F32 => WasmJsFast.FromF32(BitConverter.UInt32BitsToSingle((uint)r)),
            _ => WasmJsFast.FromF64(BitConverter.UInt64BitsToDouble(r)),
        };
    }

    public void InvokeFromInterpreter(ExecContext context)
    {
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new WasmRuntimeException("Runtime call stack exhausted", context.SnapshotCallStack()) { CalleeFuncAddr = Function.Address.Value };
        CompiledFrames frames = context.CompiledFrames;
        int sp = frames.Sp, segments = frames.SegmentCount;
        frames.PushSegment(context.StackHeight, context.InstructionPointer);
        try
        {
            int n = Params.Length;
            ulong* raw = stackalloc ulong[Math.Max(n, 1)];
            for (int i = n - 1; i >= 0; i--) raw[i] = MachineWasmModule.ToRaw(context.OpStack.PopAny(), Params[i]);
            Module.Run(this, raw, n);
            for (int i = 0; i < Results.Length; i++) context.OpStack.PushValue(MachineWasmModule.FromRaw((&Module.Block->Results)[i], Results[i]));
        }
        finally
        {
            frames.Sp = sp;
            frames.PopSegments(segments);
        }
    }
}

sealed unsafe class MachineWasmModule : ICompiledModule
{
    public readonly WasmEngine Engine;
    public readonly ModuleInstance Module;
    public readonly byte[] WireBytes;
    public readonly ExecContext Context;
    public readonly WasmBlock* Block;
    public readonly WasmCell* Cells;
    public readonly IFunctionInstance[] Functions;
    public readonly FuncAddr[] Addresses;
    /// <summary>The functions whose addresses follow each other from here have their cells in the same order from index FirstOwn on (call_indirect); none if Own is 0.</summary>
    public readonly long FirstAddress;
    public readonly int FirstOwn, Own;
    public readonly MemoryInstance? Memory;
    public readonly GlobalInstance[] Globals;
    public readonly TableInstance[] Tables;
    public readonly List<WasmInstructionSite> Sites = [];
    /// <summary>The types and tables of call_indirect instructions.</summary>
    public readonly List<(int Type, int Table)> IndirectCalls = [];
    readonly MachineWasmFunction?[] _code;
    readonly Frame _frame;
    readonly List<(nint, int)> _allocated = [];
    /// <summary>Storage whose address is in the code.</summary>
    public readonly List<object> Pinned = [];
    byte[]? _memory;
    GCHandle _pin, _self;
    Exception? _exception;
    public long InterruptFlags => Engine.Isolate.StackGuard.InterruptFlagsAddress;

    static nint s_entry, s_helper, s_compile, s_call;
    static readonly object s_lock = new();
    /// <summary>The offset of the bits in a <see cref="Value"/>.</summary>
    public static readonly int DataOffset = OffsetOfData();
    static int OffsetOfData() { Value v = default; return (int)Unsafe.ByteOffset(ref Unsafe.As<Value, byte>(ref v), ref Unsafe.As<DUnion, byte>(ref v.Data)); }

    static readonly string? s_trace = Environment.GetEnvironmentVariable("V8SHARP_TRACE_WASM_COMPILE");

    [ModuleInitializer]
    internal static void Initialize()
    {
        if (!Platform.Supported || !Processor()) return;
        V8Sharp.Maglev.MachineHooks.AttachWasm = static (engine, module, bytes, _) => module.Compiler = new MachineWasmModule(engine, module, bytes);
    }

    /// <summary>The instructions beyond SSE2 that the code uses; processors without them interpret.</summary>
    static bool Processor()
    {
        if (Masm.Arm64) return true;
        if (!System.Runtime.Intrinsics.X86.X86Base.IsSupported) return false;
        var one = System.Runtime.Intrinsics.X86.X86Base.CpuId(1, 0);
        var seven = System.Runtime.Intrinsics.X86.X86Base.CpuId(7, 0);
        var extended = System.Runtime.Intrinsics.X86.X86Base.CpuId(unchecked((int)0x80000001), 0);
        const int kSse41 = 1 << 19, kPopcnt = 1 << 23, kBmi1 = 1 << 3, kBmi2 = 1 << 8, kLzcnt = 1 << 5;
        return (one.Ecx & (kSse41 | kPopcnt)) == (kSse41 | kPopcnt) && (seven.Ebx & (kBmi1 | kBmi2)) == (kBmi1 | kBmi2) && (extended.Ecx & kLzcnt) != 0;
    }

    public MachineWasmModule(WasmEngine engine, ModuleInstance module, byte[] bytes)
    {
        lock (s_lock) if (s_entry == 0) GenerateStubs();
        Engine = engine;
        Module = module;
        WireBytes = bytes;
        Context = engine.Runtime.GetExecContext();
        _frame = new Frame { Module = module };
        Store store = engine.Store;
        Addresses = [.. module.FuncAddrs];
        Functions = new IFunctionInstance[Addresses.Length];
        _code = new MachineWasmFunction?[Addresses.Length];
        int results = 1;
        for (int i = 0; i < Functions.Length; i++)
        {
            Functions[i] = store[Addresses[i]];
            results = Math.Max(results, Functions[i].Type.ResultType.Arity);
        }
        for (int i = 0; module.Types.Contains((TypeIdx)i); i++)
            if (module.Types[(TypeIdx)i].Expansion is FunctionType f) results = Math.Max(results, f.ResultType.Arity);
        FirstOwn = module.Repr.ImportedFunctions.Count;
        if (FirstOwn < Addresses.Length)
        {
            FirstAddress = Addresses[FirstOwn].Value;
            while (FirstOwn + Own < Addresses.Length && Addresses[FirstOwn + Own].Value == FirstAddress + Own) Own++;
        }
        if (module.MemAddrs.Count > 0) Memory = store[module.MemAddrs[(MemIdx)0]];
        Globals = new GlobalInstance[module.GlobalAddrs.Count];
        for (int i = 0; i < Globals.Length; i++) Globals[i] = store[module.GlobalAddrs[(GlobalIdx)i]];
        Tables = new TableInstance[module.TableAddrs.Count];
        for (int i = 0; i < Tables.Length; i++) Tables[i] = store[module.TableAddrs[(TableIdx)i]];

        Cells = (WasmCell*)NativeMemory.AllocZeroed((nuint)Math.Max(1, Functions.Length), WasmCell.kSize);
        for (int i = 0; i < Functions.Length; i++)
        {
            Cells[i].Index = i;
            Cells[i].Entry = Functions[i] is FunctionInstance f && f.Module == module ? s_compile : s_call;
        }
        Block = (WasmBlock*)NativeMemory.AllocZeroed((nuint)(WasmBlock.kResults + 8 * results));
        _self = GCHandle.Alloc(this, GCHandleType.Weak);
        Block->Module = GCHandle.ToIntPtr(_self);
    }

    ~MachineWasmModule()
    {
        // (Nothing of the instance runs: an entry into its code keeps it.)
        ExecutableMemory.Free(_allocated);
        if (_pin.IsAllocated) _pin.Free();
        if (_self.IsAllocated) _self.Free();
        NativeMemory.Free(Cells);
        NativeMemory.Free(Block);
    }

    public static ulong ToRaw(in Value v, WasmKind kind) => kind is WasmKind.I32 or WasmKind.F32 ? v.Data.UInt32 : v.Data.UInt64;

    public static Value FromRaw(ulong raw, WasmKind kind) => kind switch
    {
        WasmKind.I32 => new Value((int)raw),
        WasmKind.I64 => new Value((long)raw),
        WasmKind.F32 => new Value(BitConverter.UInt32BitsToSingle((uint)raw)),
        _ => new Value(BitConverter.UInt64BitsToDouble(raw)),
    };

    // ---- Compilation ---------------------------------------------------------------------------------------------

    public ICompiledFunctionCode? GetCode(FunctionInstance function)
    {
        int index = (int)function.Index.Value;
        return function.Module == Module && (uint)index < (uint)_code.Length && ReferenceEquals(Functions[index], function) ? Compile(index) : null;
    }

    MachineWasmFunction? Compile(int index)
    {
        if (_code[index] is { } done) return done.Address != 0 ? done : null;
        var function = new MachineWasmFunction(this, (FunctionInstance)Functions[index], index);
        _code[index] = function;
        if (WasmModuleCompiler.IsForcedInterpreted(index)) { Cells[index].Entry = s_call; return null; }
        byte[]? code = WasmCompiler.Compile(this, function, out string? reason);
        if (code is not null)
        {
            function.Address = ExecutableMemory.Add(code);
            if (function.Address != 0) _allocated.Add((function.Address, code.Length));
            else reason = "no executable memory";
        }
        if (s_trace is not null) Console.Error.WriteLine(reason is null ? $"[wasm machine code {index}: {code!.Length} bytes]" : $"[wasm {index} stays interpreted: {reason}]");
        if (function.Address == 0) { Cells[index].Entry = s_call; return null; }
        if (Environment.GetEnvironmentVariable("V8SHARP_MACHINE_DUMP") is { Length: > 0 } dump) File.WriteAllBytes(Path.Combine(dump, $"wasm-{index}-{function.Address:x}.bin"), code!);
        Cells[index].Entry = function.Address;
        return function;
    }

    // ---- Entering ------------------------------------------------------------------------------------------------

    [ThreadStatic] static ulong t_stackLimit;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong StackLimit()
    {
        Platform.GetStackBounds(out byte* low, out _);
        Platform.CommitStack(low);
        // (room for the C# that the code calls, which checks the stack itself from there on)
        return t_stackLimit = (ulong)low + (256 << 10);
    }

    void UpdateMemory()
    {
        if (Memory is null) return;
        byte[] data = Memory.Data;
        if (!ReferenceEquals(data, _memory))
        {
            if (_pin.IsAllocated) _pin.Free();
            _pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            _memory = data;
            Block->MemoryBase = (byte*)_pin.AddrOfPinnedObject();
        }
        Block->MemorySize = Memory.ByteLength;
    }

    /// <summary>Runs a function; its results are in the block.</summary>
    public void Run(MachineWasmFunction function, ulong* args, int count)
    {
        WasmBlock* b = Block;
        ulong* outer = b->EntryFrame;
        b->StackLimit = t_stackLimit != 0 ? t_stackLimit : StackLimit();
        UpdateMemory();
        Machine.CleanVectors();
        Enter(function.Address, b, args, count);
        b->EntryFrame = outer;
        GC.KeepAlive(this);
        if (b->Failed == 0)
        {
            if (function.Results.Length == 1) b->Results = function.Results[0] is WasmKind.F32 or WasmKind.F64 ? b->ReturnedFloat : b->ReturnedInt;
            return;
        }
        b->Failed = 0;
        Exception e = _exception!;
        _exception = null;
        // (Not ExceptionDispatchInfo: the stack trace would grow with each crossing of a deep recursion.)
        throw e;
    }

    // (Not inlined: .NET prepares for the call at the start of the method, which has to come after CleanVectors.)
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Enter(nint code, WasmBlock* b, ulong* args, int count) => ((delegate* unmanaged<nint, WasmBlock*, ulong*, int, void>)s_entry)(code, b, args, count);

    // ---- Helpers ---------------------------------------------------------------------------------------------------

    [UnmanagedCallersOnly]
    static int Dispatch(WasmBlock* b, ulong* args, long what, ulong* frame)
    {
        var m = (MachineWasmModule)GCHandle.FromIntPtr(b->Module).Target!;
        CompiledFrames frames = m.Context.CompiledFrames;
        int sp = frames.Sp;
        try
        {
            m.Help((WasmHelper)(what >> 56), what & (1L << 56) - 1, args, frame);
            m.UpdateMemory();
            return 0;
        }
        catch (Exception e)
        {
            m._exception = e;
            b->Failed = 1;
            return 1;
        }
        finally
        {
            frames.Sp = sp;
        }
    }

    /// <summary>Puts the frames of the code from this one to the entry where stack traces find them.</summary>
    void PushFrames(ulong* frame)
    {
        CompiledFrames frames = Context.CompiledFrames;
        int count = 0;
        for (ulong* f = frame; f != Block->EntryFrame; f = (ulong*)*f) count++;
        // (Of very many the innermost: nothing looks further.)
        int room = Math.Min(count, (frames.Limit - frames.Sp) / 2);
        int top = frames.Sp += room;
        for (int i = 1; i <= room; i++, frame = (ulong*)*frame)
        {
            frames.Func[top - i] = (int)frame[-1];
            frames.Pc[top - i] = (int)frame[-2];
        }
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    void Trap(MessageTemplate template) =>
        throw new WasmTemplateTrapException(template, MessageFormatter.TemplateString(template)) { WasmFrames = Context.SnapshotCallStack() };

    void Help(WasmHelper helper, long what, ulong* args, ulong* frame)
    {
        ulong* results = &Block->Results;
        switch (helper)
        {
            case WasmHelper.Compile:
                Compile(((WasmCell*)what)->Index);
                return;
            case WasmHelper.MemoryGrow:
                try { results[0] = (uint)Memory!.GrowReturningOldSize((uint)args[0]); }
                catch (OutOfMemoryException) { results[0] = uint.MaxValue; }
                return;
            case WasmHelper.Math:
                results[0] = BitConverter.DoubleToUInt64Bits(AsmJsMath((AsmJsCode)what, BitConverter.UInt64BitsToDouble(args[0]), args));
                return;
            case WasmHelper.ToInt32:
                results[0] = (uint)Conversions.DoubleToInt32(what != 0 ? BitConverter.UInt32BitsToSingle((uint)args[0]) : BitConverter.UInt64BitsToDouble(args[0]));
                return;
            case WasmHelper.StackOverflow:
                // V8 reports the overflow at the entry of the function that could not be entered.
                PushFrames((ulong*)*frame);
                throw new WasmRuntimeException("Runtime call stack exhausted", Context.SnapshotCallStack()) { CalleeFuncAddr = (int)what };
        }
        PushFrames(frame);
        switch (helper)
        {
            case WasmHelper.Trap: Trap((MessageTemplate)what); return;
            case WasmHelper.Interrupt: Engine.Isolate.StackGuard.HandleInterrupts(); return;
            case WasmHelper.Call: CallOut(Addresses[((WasmCell*)what)->Index], Functions[((WasmCell*)what)->Index], args); return;
            case WasmHelper.CallIndirect: CallIndirect((int)what, args); return;
            case WasmHelper.Execute: Execute(Sites[(int)what], args); return;
            case WasmHelper.Truncate: results[0] = Truncate((int)what, args[0]); return;
        }
    }

    static double AsmJsMath(AsmJsCode op, double x, ulong* args) => op switch
    {
        AsmJsCode.F64Acos => Ieee754.acos(x),
        AsmJsCode.F64Asin => Ieee754.asin(x),
        AsmJsCode.F64Atan => Ieee754.atan(x),
        AsmJsCode.F64Cos => Ieee754.cos(x),
        AsmJsCode.F64Sin => Ieee754.sin(x),
        AsmJsCode.F64Tan => Ieee754.tan(x),
        AsmJsCode.F64Exp => Ieee754.exp(x),
        AsmJsCode.F64Log => Ieee754.log(x),
        AsmJsCode.F64Atan2 => Ieee754.atan2(x, BitConverter.UInt64BitsToDouble(args[1])),
        AsmJsCode.F64Pow => InternalMath.pow(x, BitConverter.UInt64BitsToDouble(args[1])),
        _ => x % BitConverter.UInt64BitsToDouble(args[1]),
    };

    /// <summary>Calls a function that is not code of this instance: a JavaScript function, one of another instance, or one that is interpreted.</summary>
    void CallOut(FuncAddr address, IFunctionInstance function, ulong* args)
    {
        ulong* results = &Block->Results;
        ExecContext context = Context;
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new WasmRuntimeException("Runtime call stack exhausted", context.SnapshotCallStack()) { CalleeFuncAddr = address.Value };
        if (function is FunctionInstance f && f.GetCompiledCode() is MachineWasmFunction code)
        {
            code.Module.Run(code, args, code.Params.Length);
            if (code.Module != this) for (int i = 0; i < code.Results.Length; i++) results[i] = (&code.Module.Block->Results)[i];
            return;
        }
        FunctionType type = function.Type;
        ValType[] parameters = type.ParameterTypes.Types, resultTypes = type.ResultType.Types;
        var values = new Value[parameters.Length];
        for (int i = 0; i < values.Length; i++) values[i] = FromRaw(args[i], WasmKinds.Of(parameters[i]));
        Value[] returned;
        if (function is HostFunction { Raw: { } raw })
        {
            returned = new Value[resultTypes.Length];
            raw(context, values, returned);
        }
        else
        {
            try { returned = Engine.Runtime.Invoke(address, values); }
            catch (UnhandledWasmException e) { throw new WasmHostException(e.ExnRef); }
        }
        for (int i = 0; i < resultTypes.Length; i++) results[i] = ToRaw(returned[i], WasmKinds.Of(resultTypes[i]));
    }

    void CallIndirect(int site, ulong* args)
    {
        var (typeIndex, table) = IndirectCalls[site];
        TableElements elements = Tables[table].Elements;
        uint index = (uint)Block->Results;
        if (index >= (uint)elements.Count) Trap(MessageTemplate.WasmTrapTableOutOfBounds);
        Value r = elements[(int)index];
        if (r.IsNullRef) Trap(MessageTemplate.WasmTrapNullFunc);
        FuncAddr address = r.GetFuncAddr(Module.Types);
        IFunctionInstance target = Engine.Store[address];
        DefType expected = Module.Types[(TypeIdx)(uint)typeIndex];
        DefType? actual = target switch { FunctionInstance f => f.DefType, HostFunction { DefType: { } d } => d, _ => null };
        if (!(actual is not null ? actual.Matches(expected, Module.Types) : target.Type.Matches(expected.Unroll.Body, Module.Types)))
            Trap(MessageTemplate.WasmTrapFuncSigMismatch);
        long own = address.Value - FirstAddress;
        if ((ulong)own < (ulong)Own) Cells[FirstOwn + own].Type = typeIndex + 1;
        CallOut(address, target, args);
    }

    void Execute(WasmInstructionSite site, ulong* args)
    {
        ExecContext context = Context;
        for (int i = 0; i < site.Operands.Length; i++) context.OpStack.PushValue(FromRaw(args[i], site.Operands[i]));
        Frame saved = context.Frame;
        context.Frame = _frame;
        try
        {
            site.Instruction.Execute(context);
        }
        catch (TrapException e) when (e.WasmFrames == null)
        {
            context.Frame = saved;
            e.WasmFrames = SnapshotAt(site.Instruction);
            throw;
        }
        catch (WasmRuntimeException e) when (e.WasmFrames == null)
        {
            context.Frame = saved;
            e.WasmFrames = SnapshotAt(site.Instruction);
            throw;
        }
        finally
        {
            context.Frame = saved;
        }
        for (int i = site.Results.Length - 1; i >= 0; i--) (&Block->Results)[i] = ToRaw(context.OpStack.PopAny(), site.Results[i]);
    }

    WasmStackFrame[] SnapshotAt(InstructionBase instruction)
    {
        WasmStackFrame[] snapshot = Context.SnapshotCallStack();
        if (snapshot.Length > 0)
        {
            WasmStackFrame top = snapshot[0];
            snapshot[0] = new WasmStackFrame(top.FuncAddr, instruction, top.ResumeContinuationAddress, top.Pc, top.Inlined);
        }
        return snapshot;
    }

    /// <summary>The truncations of values that the code's own conversion does not do; bits: 1 from f32, 2 to i64, 4 unsigned, 8 saturating.</summary>
    ulong Truncate(int kind, ulong bits)
    {
        double d = (kind & 1) != 0 ? BitConverter.UInt32BitsToSingle((uint)bits) : BitConverter.UInt64BitsToDouble(bits);
        bool wide = (kind & 2) != 0, unsigned = (kind & 4) != 0;
        double t = Math.Truncate(d);
        double low = unsigned ? 0 : wide ? -9223372036854775808.0 : -2147483648.0, end = wide ? unsigned ? 18446744073709551616.0 : 9223372036854775808.0 : unsigned ? 4294967296.0 : 2147483648.0;
        if (!(t >= low && t < end))
        {
            if ((kind & 8) == 0) Trap(MessageTemplate.WasmTrapFloatUnrepresentable);
            if (double.IsNaN(d)) return 0;
            if (t < low) return unsigned ? 0 : wide ? 1UL << 63 : 1UL << 31;
            return wide ? unsigned ? ulong.MaxValue : long.MaxValue : unsigned ? uint.MaxValue : int.MaxValue;
        }
        return wide ? unsigned ? (ulong)t : (ulong)(long)t : unsigned ? (uint)t : (uint)(int)t;
    }

    // ---- Stubs -----------------------------------------------------------------------------------------------------

    static void GenerateStubs()
    {
        // void entry(code, block, args, count)
        bool windows = Masm.Windows;
        Assembler a = Assembler.Create();
        var arm = a as V8Sharp.Codegen.Arm64.Assembler;
        int saved = windows ? 56 : 40, floats = windows ? 160 : 0;
        if (arm is not null) arm.EnterFromCSharp();
        else
        {
            a.Pushq(Reg.rbp); a.Movq(Reg.rbp, Reg.rsp);
            a.Pushq(Reg.rbx); a.Pushq(Reg.r12); a.Pushq(Reg.r13); a.Pushq(Reg.r14); a.Pushq(Reg.r15);
            if (windows) { a.Pushq(Reg.rdi); a.Pushq(Reg.rsi); }
            a.Subq(Reg.rsp, floats + 8);
            // (As in Machine.GenerateStubs, callee-saved vector registers are only used as doubles here.)
            for (int i = 0; i < floats / 16; i++) a.Movupd(new Operand(Reg.rsp, 16 * i), (XMMRegister)(6 + i));
        }
        a.Movq(Reg.r10, (Reg)Masm.Arguments[0]); a.Movq(Reg.r13, (Reg)Masm.Arguments[1]); a.Movq(Reg.rbx, (Reg)Masm.Arguments[2]); a.Movl(Reg.r12, (Reg)Masm.Arguments[3]);
        a.Movq(new Operand(Reg.r13, WasmBlock.kEntryFrame), Reg.rbp);
        a.Movq(Reg.r14, new Operand(Reg.r13, WasmBlock.kMemoryBase));
        Label copy = a.NewLabel(), copied = a.NewLabel();
        a.Leaq(Reg.rax, new Operand(Reg.r12, 1));
        a.Andl(Reg.rax, -2);
        a.Shll(Reg.rax, 3);
        a.Subq(Reg.rsp, Reg.rax);
        a.Bind(copy);
        a.Subl(Reg.r12, 1);
        a.J(Condition.less, copied);
        a.Movq(Reg.rax, new Operand(Reg.rbx, 0, Reg.r12, ScaleFactor.times_8));
        a.Movq(new Operand(Reg.rsp, 0, Reg.r12, ScaleFactor.times_8), Reg.rax);
        a.Jmp(copy);
        a.Bind(copied);
        a.Movl(Reg.r12, new Operand(Reg.r13, WasmBlock.kFailed));          // (any value: the register is the code's from here)
        a.Call(Reg.r10);
        a.Movq(new Operand(Reg.r13, WasmBlock.kReturnedInt), Reg.rax);
        a.Movsd(new Operand(Reg.r13, WasmBlock.kReturnedFloat), XMMRegister.xmm0);
        if (arm is not null) arm.LeaveToCSharp();
        else
        {
            a.Leaq(Reg.rsp, new Operand(Reg.rbp, -saved - floats - 8));
            for (int i = 0; i < floats / 16; i++) a.Movupd((XMMRegister)(6 + i), new Operand(Reg.rsp, 16 * i));
            a.Addq(Reg.rsp, floats + 8);
            if (windows) { a.Popq(Reg.rsi); a.Popq(Reg.rdi); }
            a.Popq(Reg.r15); a.Popq(Reg.r14); a.Popq(Reg.r13); a.Popq(Reg.r12); a.Popq(Reg.rbx); a.Popq(Reg.rbp);
            a.Ret();
        }
        nint entry = ExecutableMemory.Add(a.Code);

        // Where a helper that failed goes: out of all frames of the code.
        a = Assembler.Create();
        a.Movq(Reg.rbp, new Operand(Reg.r13, WasmBlock.kEntryFrame));
        if (a is V8Sharp.Codegen.Arm64.Assembler arm2) arm2.LeaveToCSharp();
        else
        {
            a.Leaq(Reg.rsp, new Operand(Reg.rbp, -saved - floats - 8));
            for (int i = 0; i < floats / 16; i++) a.Movupd((XMMRegister)(6 + i), new Operand(Reg.rsp, 16 * i));
            a.Addq(Reg.rsp, floats + 8);
            if (windows) { a.Popq(Reg.rsi); a.Popq(Reg.rdi); }
            a.Popq(Reg.r15); a.Popq(Reg.r14); a.Popq(Reg.r13); a.Popq(Reg.r12); a.Popq(Reg.rbx); a.Popq(Reg.rbp);
            a.Ret();
        }
        nint unwind = ExecutableMemory.Add(a.Code);

        s_helper = GenerateHelperStub(unwind, null);
        s_compile = GenerateHelperStub(unwind, WasmHelper.Compile);
        s_call = GenerateHelperStub(unwind, WasmHelper.Call);
        s_entry = entry;
    }

    public static nint HelperStub => s_helper;

    static ReadOnlySpan<byte> SavedRegisters => [0, 1, 2, 3, 6, 7, 8, 9, 11, 12, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29];

    /// <summary>
    /// Calls <see cref="Dispatch"/> and keeps all registers. What to do is in the scratch register, or, for the stubs that
    /// cells point to, <paramref name="ofCell"/> with the cell in the second scratch register.
    /// </summary>
    static nint GenerateHelperStub(nint unwind, WasmHelper? ofCell)
    {
        var m = new Masm();
        if (ofCell is { } h) { m.Immediate64(Masm.Scratch, (long)h << 56); m.A.Orq(Reg.r10, Reg.r11); }
        int space = Masm.ShadowSpace + 8 * SavedRegisters.Length;
        m.MoveStack(-space);
        for (int i = 0; i < SavedRegisters.Length; i++) m.Store64(Masm.StackPointer, Masm.ShadowSpace + 8 * i, SavedRegisters[i]);
        m.Move(Masm.Arguments[2], Masm.Scratch);
        m.Address(Masm.Arguments[1], Masm.StackPointer, space + 8);
        m.Move(Masm.Arguments[3], Masm.FramePointer);
        m.Move(Masm.Arguments[0], Masm.Roots);
        m.Call((nint)(delegate* unmanaged<WasmBlock*, ulong*, long, ulong*, int>)&Dispatch);
        m.Move(Masm.Scratch, Masm.Result);
        for (int i = 0; i < SavedRegisters.Length; i++) m.Load64(SavedRegisters[i], Masm.StackPointer, Masm.ShadowSpace + 8 * i);
        m.MoveStack(space);
        m.Load64(Masm.Cage, Masm.Roots, WasmBlock.kMemoryBase);
        Label failed = m.NewLabel();
        m.A.Testl(Reg.r10, Reg.r10);
        m.Jump(Cond.NotEqual, failed);
        if (ofCell == WasmHelper.Compile) { m.Load64(Masm.Scratch, Masm.Scratch2, 0); m.A.Jmp(Reg.r10); }
        else
        {
            if (ofCell == WasmHelper.Call) { m.Load64(Masm.Result, Masm.Roots, WasmBlock.kResults); m.Load64(Masm.FloatResult, Masm.Roots, WasmBlock.kResults); }
            m.A.Ret();
        }
        m.Bind(failed);
        m.A.Movq(Reg.r10, unwind);
        m.A.JmpInside(Reg.r10);
        return m.Finish();
    }
}
