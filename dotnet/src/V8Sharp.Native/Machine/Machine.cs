// Entering, leaving and walking machine code of the optimizing compiler over the native heap: the C# half
// of V8's JSEntry, InterpreterEntryTrampoline, deoptimization entry and C entry stubs
// (src/builtins/x64/builtins-x64.cc), and OptimizedJSFrame (src/execution/frames.cc).
//
// A machine frame, from high to low addresses: the arguments (receiver first), the return address, the
// caller's frame pointer, the function, the argument count (negative for a construct), the caller's context,
// the site of the current call, the window on the register stack, the spill slots, the outgoing arguments. The collector scans the stack
// conservatively, so frames need no maps. Exceptions never unwind through machine code: an entry into C#
// catches them (MachineIsolate.Pending), and the code returns or goes to its catch block.
using System.Runtime.Intrinsics.X86;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using V8Sharp.Codegen;
using V8Sharp.Interpreter;
using V8Sharp.Maglev;
using V8Sharp.Objects;

namespace V8Sharp.Machine
{
    /// <summary>What machine code reads and writes of an isolate; r13 (x28) points to it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct MachineIsolate
    {
        public uint Context;
        /// <summary>An exception is being thrown: 1 if JavaScript can catch it, else 2.</summary>
        public int Pending;
        public ulong StackLimit;
        /// <summary>The frame pointer of the innermost machine frame, set before calls.</summary>
        public ulong* Top;
        public Segment* Segment;
        /// <summary>The end of the register stack: the frames' own windows on it come after the interpreter's.</summary>
        public int RegisterTop, Padding;
        public long RegisterLimit;
        public int Index;
        /// <summary>new.target or the generator of the call being made: functions with a register for it take it from here.</summary>
        public uint Incoming;
        /// <summary>The free part of the area that machine code allocates in.</summary>
        public uint AllocationTop, AllocationEnd;
        public uint AllocationArea;
        /// <summary>Loads that compiled code can repeat (LoadEntry), found by the addresses of the map and the name.</summary>
        public LoadEntry* Loads;
        public int LoadCount;
        /// <summary>What an unmodified regexp of the current realm looks like (RegExpAssembler.Tested); zero if that is not known.</summary>
        public uint RegExpMap, RegExpPrototype, RegExpPrototypeMap, RegExpExecAt, RegExpExec, RegExpMatchInfo;
        uint _padding;
        public int* RegExpCaptures;
        public byte* RegExpStack;
        /// <summary>Stores that compiled code can repeat, as <see cref="Loads"/>.</summary>
        public StoreEntry* Stores;

        public const int kAllocationTop = 56, kLoads = 72, kRegExpMap = 84, kRegExpPrototype = 88, kRegExpPrototypeMap = 92, kRegExpExecAt = 96, kRegExpExec = 100, kRegExpMatchInfo = 104, kRegExpCaptures = 112, kRegExpStack = 120, kStores = 128, kAllocationEnd = 60, kIncoming = 52, kContext = 0, kPending = 4, kStackLimit = 8, kTop = 16, kSegment = 24, kRegisterTop = 32, kRegisterLimit = 40;
    }

    /// <summary>
    /// The value of a property of the objects with a map: at an offset in the object, at minus the offset in its
    /// array of fields, or (0) a constant, or an odd number, see MachineHooks. It is V8's stub cache for the handlers that need no code.
    /// </summary>
    public struct LoadEntry
    {
        public uint Name, Map;
        public int Offset;
        public uint Value;
        public const int kCount = 4096, kUnlessInDictionary = 1, kGetter = 3, kAccessorPair = 5;
        public static int KindOf(int index) => index switch
        {
            MachineHooks.kConstant => 0, MachineHooks.kUnlessInDictionary => kUnlessInDictionary, MachineHooks.kGetter => kGetter, _ => kAccessorPair,
        };
        public static uint IndexOf(uint name, uint map) => (name + map >> 3) & kCount - 1;
    }

    /// <summary>
    /// A store of a named property to the objects with a map: into a slot in the object, or (offset 0) an element
    /// of its array of fields; then the object gets the new map, if there is one.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Size = 32)]
    public struct StoreEntry
    {
        public uint Name, Map;
        public int Offset;
        /// <summary>What the field holds: anything, Smis, objects that are no numbers, or only objects with this map.</summary>
        public uint Check;
        public uint NewMap;
        public int Index;
        public const int kAny = 0, kSmi = 1, kHeapObject = 2;
    }

    /// <summary>One entry into machine code and the machine frames above it.</summary>
    public unsafe struct Segment
    {
        public ulong* Base;
        public ulong* Top;
        public Segment* Prev;
        public MachineIsolate* Isolate;
        public int Depth;
        /// <summary>Where on the register stack the interpreter frame starts that this entry was made for, or -1: an exit of its code may write over it.</summary>
        public int Frame;
    }

    /// <summary>Where a value is: a register (0-15 general, 16-31 floating point), a spill slot, or a constant.</summary>
    public readonly record struct Loc(Loc.Kinds Kind, int Index)
    {
        public enum Kinds : byte { None, Half, Register, Slot, Constant }
        public static Loc R(int r) => new(Kinds.Register, r);
        public static Loc S(int slot) => new(Kinds.Slot, slot);
        public static Loc C(uint value) => new(Kinds.Constant, (int)value);

        /// <summary>Slots from here down are not spill slots: the function, and the arguments (kArguments - i, the receiver first).</summary>
        public const int kFunction = -2, kArguments = -10;
        /// <summary>The offset of a slot from the frame pointer.</summary>
        public static int OffsetOf(int slot) => slot >= 0 ? MachineFrame.kFirstSlot - 8 * slot : slot == kFunction ? MachineFrame.kFunction : 16 + 8 * (kArguments - slot);
    }

    public static class MachineFrame
    {
        public const int kFunction = -8, kArgc = -16, kSavedContext = -24, kSite = -32, kWindow = -40, kFirstSlot = -48;
    }

    /// <summary>The functions at a call: outermost first.</summary>
    public sealed record SiteFrame(JSFunction Function, Loc Closure, Loc Receiver, int Pc, bool IsConstruct)
    {
        /// <summary>The arguments of an inlined function, for function.arguments.</summary>
        public (Loc At, ValueRepresentation Representation)[] Arguments = [];
    }

    public sealed class MachineExit
    {
        public required MachineCode Code;
        public int DeoptIndex, Reason;
        public (int Slot, Loc At, ValueRepresentation Representation)[] Values = [];
    }

    public sealed unsafe class MachineCode(MaglevCode code)
    {
        public readonly MaglevCode Code = code;
        public nint Address;
        public int Size, Formal;
        /// <summary>The function may read arguments beyond its parameters: they come after the parameters (and after the interpreter's registers, in OSR code).</summary>
        public bool SeesExtraArguments;
        /// <summary>Its frames have a part of the register stack, from the index in their kWindow slot.</summary>
        public bool HasWindow;
        /// <summary>A call may resume the function with its generator, which only a call with a frame passes.</summary>
        public bool IsGenerator;
        public bool TakesNewTarget;
        public int OsrValues;
        /// <summary>Nonzero once the code is invalid: its frames leave it when their current call returns.</summary>
        public int* Invalid = (int*)NativeMemory.AllocZeroed(8);
    }

    sealed unsafe class MachineState
    {
        public Isolate Isolate = null!;
        public Exception? Pending;
        public MachineIsolate* Block;
        // What the isolate's code refers to, by address or by number.
        public readonly HashSet<uint> Constants = [];
        public readonly Dictionary<object, int> ObjectIndex = new(ReferenceEqualityComparer.Instance);
        public readonly List<int> Exits = [], Sites = [];
        public readonly List<(nint Address, int Size)> Code = [];
    }

    public readonly record struct HelperStub(nint Address, string Signature);

    static unsafe partial class Helpers
    {
        static readonly Dictionary<MethodInfo, HelperStub> s_found = [];

        /// <summary>The entry for a helper method; its address is 0 if the method takes something registers cannot hold.</summary>
        public static HelperStub Find(MethodInfo method)
        {
            lock (s_found)
            {
                if (s_found.TryGetValue(method, out HelperStub stub)) return stub;
                stub = Lookup($"{method.DeclaringType!.Name}.{method.Name}({string.Join(",", method.GetParameters().Select(static p => NameOf(p.ParameterType)))})");
                return s_found[method] = stub;
            }
        }

        static string NameOf(Type t)
        {
            if (t.IsByRef) t = t.GetElementType()!;
            // (the engine's arrays of heap values are HeapArray here)
            return t.IsGenericType && t.GetGenericTypeDefinition() == typeof(HeapArray<>) ? t.GetGenericArguments()[0].Name + "[]" : t.Name;
        }

        public static HelperStub Maglev(string name)
        {
            foreach (MethodInfo m in typeof(MaglevBuiltins).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                if (m.Name == name && Find(m) is { Address: not 0 } stub) return stub;
            throw new InvalidOperationException("no entry for the helper " + name);
        }
    }

    public static unsafe partial class Machine
    {
        /// <summary>Whether this process can run machine code for its heap.</summary>
        public static bool Supported { get; } = Platform.Supported;

        static readonly List<MachineState?> s_states = [];      // (null: the isolate is gone)
        static readonly List<object?> s_objects = [null];
        static readonly List<MachineExit> s_exits = [];
        static readonly List<SiteFrame[]> s_sites = [[]];
        static readonly Stack<int> s_freeObjects = new(), s_freeExits = new(), s_freeSites = new();
        static readonly Lock s_lock = new();
        static nint s_entry;
        public static nint DeoptStub;

        public static MachineIsolate* BlockOf(Isolate isolate)
        {
            if (isolate.MachineState is MachineState known) return known.Block;
            lock (s_lock)
            {
                EnsureStubs();
                var block = (MachineIsolate*)NativeMemory.AllocZeroed((nuint)sizeof(MachineIsolate));
                block->Loads = (LoadEntry*)NativeMemory.AllocZeroed((nuint)(LoadEntry.kCount * sizeof(LoadEntry)));
                block->Stores = (StoreEntry*)NativeMemory.AllocZeroed((nuint)(LoadEntry.kCount * sizeof(StoreEntry)));
                block->RegExpCaptures = (int*)NativeMemory.Alloc(4 * 64);
                block->RegExpStack = (byte*)NativeMemory.Alloc(RegExpAssembler.kStackSize);
                var state = new MachineState { Isolate = isolate, Block = block };
                block->Index = s_states.IndexOf(null);
                if (block->Index < 0) { block->Index = s_states.Count; s_states.Add(state); } else s_states[block->Index] = state;
                isolate.MachineState = state;
                return block;
            }
        }

        public static void EnsureStubs() { if (Volatile.Read(ref s_entry) == 0) lock (s_lock) if (s_entry == 0) GenerateStubs(); }

        static void CacheLoad(Isolate isolate, Name name, Map map, int storageIndex, JSValue value)
        {
            MachineIsolate* m = BlockOf(isolate);
            m->LoadCount++;
            m->Loads[LoadEntry.IndexOf(name.Ptr, map.Ptr)] = new LoadEntry
            {
                Name = name.Ptr, Map = map.Ptr, Value = value._v,
                Offset = storageIndex < 0 ? LoadEntry.KindOf(storageIndex) : storageIndex < JSObject.kPropertyArrayStorageBase
                    ? MachineCompiler.InObject(storageIndex) : -(8 + 4 * (storageIndex - JSObject.kPropertyArrayStorageBase)),
            };
        }

        static void CacheStore(Isolate isolate, Name name, Map map, int storageIndex, int check, Map fieldClass, Map newMap)
        {
            MachineIsolate* m = BlockOf(isolate);
            m->LoadCount++;
            bool inObject = storageIndex < JSObject.kPropertyArrayStorageBase;
            m->Stores[LoadEntry.IndexOf(name.Ptr, map.Ptr)] = new StoreEntry
            {
                Name = name.Ptr, Map = map.Ptr, Check = fieldClass.Ptr != 0 ? fieldClass.Ptr : (uint)check, NewMap = newMap.Ptr,
                Offset = inObject ? MachineCompiler.InObject(storageIndex) : 0, Index = inObject ? 0 : storageIndex - JSObject.kPropertyArrayStorageBase,
            };
        }

        static void ClearLoads(MachineIsolate* m)
        {
            m->RegExpMap = 0;
            if (m->LoadCount == 0) return;
            m->LoadCount = 0;
            new Span<LoadEntry>(m->Loads, LoadEntry.kCount).Clear();
            new Span<StoreEntry>(m->Stores, LoadEntry.kCount).Clear();
        }

        /// <summary>A prototype changed: one of the current isolate's (the code of others reads its tables meanwhile).</summary>
        static void ClearLoads() { if (Isolate.Current.MachineState is MachineState s) ClearLoads(s.Block); }

        /// <summary>A collection: objects may be gone, and others be at their addresses.</summary>
        static void ClearAllLoads() { lock (s_lock) foreach (MachineState? s in s_states) if (s is not null) ClearLoads(s.Block); }

        static MachineState StateOf(MachineIsolate* m) => s_states[m->Index]!;

        /// <summary>A number for a .NET object that code passes to helpers.</summary>
        internal static int IndexOf(object? o, MachineState s)
        {
            if (o is null) return 0;
            lock (s_lock)
            {
                if (s.ObjectIndex.TryGetValue(o, out int i)) return i;
                return s.ObjectIndex[o] = Put(s_objects, s_freeObjects, Ref.Track(o));
            }
        }

        static int Put<T>(List<T> list, Stack<int> free, T x)
        {
            if (free.TryPop(out int i)) { list[i] = x; return i; }
            list.Add(x);
            return list.Count - 1;
        }

        static void Remove<T>(List<T> list, Stack<int> free, IEnumerable<int> indices, T nothing) { foreach (int i in indices) { list[i] = nothing; free.Push(i); } }

        static void Deinit(Isolate isolate)
        {
            if (isolate.MachineState is not MachineState s) return;
            lock (s_lock)
            {
                s_states[s.Block->Index] = null;
                Remove(s_objects, s_freeObjects, s.ObjectIndex.Values, null);
                Remove(s_exits, s_freeExits, s.Exits, null!);
                Remove(s_sites, s_freeSites, s.Sites, []);
            }
            V8Sharp.Codegen.ExecutableMemory.Free(s.Code);
            NativeMemory.Free(s.Block->Loads); NativeMemory.Free(s.Block->Stores); NativeMemory.Free(s.Block->RegExpCaptures); NativeMemory.Free(s.Block->RegExpStack);
            NativeMemory.Free(s.Block);
        }

        public static object? Object(int index) => s_objects[index];

        internal static int Add(MachineExit exit, MachineState s) { lock (s_lock) { int i = Put(s_exits, s_freeExits, exit); s.Exits.Add(i); return i; } }
        internal static int Add(SiteFrame[] site, MachineState s) { lock (s_lock) { int i = Put(s_sites, s_freeSites, site); s.Sites.Add(i); return i; } }
        /// <summary>What a function's code holds as long as its isolate lives.</summary>
        internal static void Keep(MachineState s, nint address, int size, HashSet<uint> constants) { lock (s_lock) { s.Code.Add((address, size)); s.Constants.UnionWith(constants); } }

        // ---- C# from machine code ------------------------------------------------------------------------------

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Isolate Enter(MachineIsolate* m)
        {
            Isolate isolate = StateOf(m).Isolate;
            isolate.Context = Unsafe.BitCast<uint, Context>(m->Context);
            isolate.RegisterStackTop = m->RegisterTop;
            return isolate;
        }

        /// <summary>An entry into C# ended with an exception: it waits while the code returns or goes to its catch block.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Catch(MachineIsolate* m, Exception e)
        {
            MachineState state = StateOf(m);
            state.Pending = e;
            m->Pending = e is JavaScriptException ? 1 : 2;
            Isolate isolate = state.Isolate;
            Segment* s = m->Segment;
            if (isolate.InterpreterFrameDepth > s->Depth) isolate.PopFramesTo(s->Depth);
            if (isolate.RegisterStackTop > m->RegisterTop) isolate.ReleaseRegisters(m->RegisterTop);
        }

        /// <summary>The value of the pending exception, which a catch block takes over.</summary>
        [UnmanagedCallersOnly]
        static uint TakeException(MachineIsolate* m)
        {
            MachineState state = StateOf(m);
            var e = (JavaScriptException)state.Pending!;
            state.Pending = null;
            m->Pending = 0;
            state.Isolate.PendingMessage = e.MessageObject is { Ptr: not 0 } message ? JSValue.FromObject(message) : JSValue.TheHole;
            return e.Value._v;
        }
        public static HelperStub TakeExceptionStub => new((nint)(delegate* unmanaged<MachineIsolate*, uint>)&TakeException, "t");

        [UnmanagedCallersOnly]
        static uint StackOverflow(MachineIsolate* m)
        {
            try { return ThrowStackOverflow(Enter(m)); }
            catch (Exception e) { Catch(m, e); return 0; }
        }
        static uint ThrowStackOverflow(Isolate isolate) { BlockOf(isolate)->Incoming = 0; isolate.StackOverflow(); return 0; }
        public static HelperStub StackOverflowStub => new((nint)(delegate* unmanaged<MachineIsolate*, uint>)&StackOverflow, "t");

        /// <summary>A double as a tagged value, in a new heap number if it must be.</summary>
        [UnmanagedCallersOnly]
        static uint NewNumber(MachineIsolate* m, double d) => NativeValue.Number(d)._v;
        public static HelperStub NewNumberStub => new((nint)(delegate* unmanaged<MachineIsolate*, double, uint>)&NewNumber, "td");

        [UnmanagedCallersOnly]
        static uint NewNumberFromInt(MachineIsolate* m, int i) => JSValue.FromInt(i)._v;
        public static HelperStub NewNumberFromIntStub => new((nint)(delegate* unmanaged<MachineIsolate*, int, uint>)&NewNumberFromInt, "ti");

        /// <summary>The int32 that a boxed number is, or a value outside the int32 range.</summary>
        [UnmanagedCallersOnly]
        static long BoxedToInt32(MachineIsolate* m, uint v)
        {
            if ((v & 1) != 0) return (int)v >> 1;
            if (!NativeValue.IsHeapNumber(v)) return long.MinValue;
            double d = NativeValue.Double(v);
            int i = JSValue.TruncateToInt32(d);
            return BitConverter.DoubleToInt64Bits(i) == BitConverter.DoubleToInt64Bits(d) ? i : long.MinValue;
        }
        public static HelperStub BoxedToInt32Stub => new((nint)(delegate* unmanaged<MachineIsolate*, uint, long>)&BoxedToInt32, "lt");

        [UnmanagedCallersOnly]
        static double Modulus(MachineIsolate* m, double a, double b) => a % b;
        public static HelperStub ModulusStub => new((nint)(delegate* unmanaged<MachineIsolate*, double, double, double>)&Modulus, "ddd");

        [UnmanagedCallersOnly]
        static uint AllocateRaw(MachineIsolate* m, int size) => Ref.AllocateInArea(size, ref m->AllocationTop, ref m->AllocationEnd, ref m->AllocationArea);
        public static HelperStub AllocateRawStub => new((nint)(delegate* unmanaged<MachineIsolate*, int, uint>)&AllocateRaw, "ti");

        /// <summary>A new object with a map's in-object slots undefined (they are already).</summary>
        [UnmanagedCallersOnly]
        static uint Allocate(MachineIsolate* m, uint map)
        {
            try { return MaglevBuiltins.FastNewObject(StateOf(m).Isolate, Unsafe.BitCast<uint, Map>(map))._v; }
            catch (Exception e) { Catch(m, e); return 0; }
        }
        public static HelperStub AllocateStub => new((nint)(delegate* unmanaged<MachineIsolate*, uint, uint>)&Allocate, "tt");

        /// <summary>An object literal: a copy of its boilerplate's fields.</summary>
        [UnmanagedCallersOnly]
        static uint AllocateLiteral(MachineIsolate* m, uint map, int fields)
        {
            try { return MaglevBuiltins.AllocateObjectLiteral(Unsafe.BitCast<uint, Map>(map), (HeapArray<JSValue>)Object(fields)!)._v; }
            catch (Exception e) { Catch(m, e); return 0; }
        }
        public static HelperStub AllocateLiteralStub => new((nint)(delegate* unmanaged<MachineIsolate*, uint, int, uint>)&AllocateLiteral, "tto");

        // ---- Calls ---------------------------------------------------------------------------------------------

        /// <summary>The cell with the code to call for closures of a vector: its machine code, or the way to the generic call.</summary>
        public static nint* CellOf(FeedbackVector vector)
        {
            lock (s_lock)
            {
                if (vector.MachineCell != 0) return (nint*)vector.MachineCell;
                var cell = (nint*)NativeMemory.AllocZeroed(kCellSize);
                SharedFunctionInfo shared = vector.SharedFunctionInfo;
                ((int*)cell)[kCellFormal / 4] = ((BytecodeArray)shared.FunctionData!).ParameterCount - 1;
                ((int*)cell)[kCellSloppy / 4] = !shared.Native && shared.LanguageMode == Common.LanguageMode.Sloppy ? 1 : 0;
                *cell = CodeOf(vector.MaglevCode) is { } c ? c.Address : s_genericCall;
                vector.MachineCell = (nint)cell;
                return cell;
            }
        }

        /// <summary>A cell: the address, the number of formal parameters, whether the receiver has to be an object, and the global proxy to replace undefined with.</summary>
        internal const int kCellFormal = 8, kCellSloppy = 12, kCellProxy = 16, kCellSize = 24;

        /// <summary>The function can be called through its cell with any arguments (the call stubs read it).</summary>
        static void OpenCell(JSFunction f)
        {
            if (!Ref.Is<FeedbackVector>(f.RawFeedbackCell.Value, out var vector) || !Ref.Is<BytecodeArray>(f.Shared.FunctionData) || f.Shared.HasBuiltinId || f.Shared.IsClassConstructor) return;
            nint* cell = CellOf(vector);
            ((uint*)cell)[kCellProxy / 4] = f.Context.NativeContext.GlobalProxyObject.Ptr;
            vector.CallCell = (nint)cell;
        }

        static nint s_genericCall;

        internal static MachineCode? CodeOf(MaglevCode? code) => code is { MarkedForDeoptimization: false } ? code.Machine as MachineCode : null;

        /// <summary>A vector got or lost its optimized code.</summary>
        static void CodeChanged(FeedbackVector vector, MaglevCode? code)
        {
            if (vector.MachineCell != 0) Volatile.Write(ref *(nint*)vector.MachineCell, CodeOf(code) is { } c ? c.Address : s_genericCall);
        }

        /// <summary>The function has no machine code: the receiver and its parameters' arguments are above the return address.</summary>
        [UnmanagedCallersOnly]
        static uint CallGeneric(MachineIsolate* m, uint function, int argc, ulong* args)
        {
            try
            {
                Isolate isolate = Enter(m);
                JSFunction f = Unsafe.BitCast<uint, JSFunction>(function);
                static JSValue V(ulong v) => Unsafe.BitCast<uint, JSValue>((uint)v);
                const int mode = (int)ConvertReceiverMode.Any;
                // (The caller passed as many arguments as the function has parameters if it does not see others.)
                var bytecode = (BytecodeArray)f.Shared.FunctionData!;
                if (argc >= bytecode.ParameterCount && MaglevFastCalls.IgnoresExtraArguments(f.Shared, bytecode)) argc = bytecode.ParameterCount - 1;
                switch (argc)
                {
                    case 0: return MaglevCalls.CallWithValues0(isolate, f, V(args[0]), mode)._v;
                    case 1: return MaglevCalls.CallWithValues1(isolate, f, V(args[0]), V(args[1]), mode)._v;
                    case 2: return MaglevCalls.CallWithValues2(isolate, f, V(args[0]), V(args[1]), V(args[2]), mode)._v;
                    case 3: return MaglevCalls.CallWithValues3(isolate, f, V(args[0]), V(args[1]), V(args[2]), V(args[3]), mode)._v;
                    case <= 6: return MaglevCalls.CallValuesN(isolate, f, V(args[0]), argc, V(args[1]), V(args[2]), V(args[3]), V(args[4]), argc > 4 ? V(args[5]) : default, argc > 5 ? V(args[6]) : default, mode)._v;
                }
                var all = new JSValue[argc];
                for (int i = 0; i < argc; i++) all[i] = V(args[1 + i]);
                return Execution.Call(isolate, JSValue.FromObject(f), V(args[0]), all)._v;
            }
            catch (Exception e) { Catch(m, e); return 0; }
        }

        /// <summary>The stub for calls of anything found no function with a cell.</summary>
        [UnmanagedCallersOnly]
        static uint CallAnySlow(MachineIsolate* m, uint callee, int argc, ulong* args)
        {
            try
            {
                Isolate isolate = Enter(m);
                static JSValue V(ulong v) => Unsafe.BitCast<uint, JSValue>((uint)v);
                const int mode = (int)ConvertReceiverMode.Any;
                JSValue f = V(callee);
                if (f._obj is { Ptr: not 0 } o && InstanceTypeChecks.IsJSFunction(o.InstanceType)) OpenCell((JSFunction)o);
                return (argc switch
                {
                    0 => MaglevCalls.CallWithValues0(isolate, f, V(args[0]), mode),
                    1 => MaglevCalls.CallWithValues1(isolate, f, V(args[0]), V(args[1]), mode),
                    2 => MaglevCalls.CallWithValues2(isolate, f, V(args[0]), V(args[1]), V(args[2]), mode),
                    3 => MaglevCalls.CallWithValues3(isolate, f, V(args[0]), V(args[1]), V(args[2]), V(args[3]), mode),
                    4 => MaglevCalls.CallWithValues4(isolate, f, V(args[0]), V(args[1]), V(args[2]), V(args[3]), V(args[4]), mode),
                    5 => MaglevCalls.CallWithValues5(isolate, f, V(args[0]), V(args[1]), V(args[2]), V(args[3]), V(args[4]), V(args[5]), mode),
                    _ => MaglevCalls.CallWithValues6(isolate, f, V(args[0]), V(args[1]), V(args[2]), V(args[3]), V(args[4]), V(args[5]), V(args[6]), mode),
                })._v;
            }
            catch (Exception e) { Catch(m, e); return 0; }
        }

        /// <summary>The stub for f.call(...) found no function with a cell.</summary>
        [UnmanagedCallersOnly]
        static uint CallFunctionSlow(MachineIsolate* m, uint callee, int argc, ulong* args, uint call)
        {
            try
            {
                static JSValue V(ulong v) => Unsafe.BitCast<uint, JSValue>((uint)v);
                JSValue f = V(callee);
                JSValue A(int i) => i < argc ? V(args[1 + i]) : default;
                if (f._obj is { Ptr: not 0 } o && InstanceTypeChecks.IsJSFunction(o.InstanceType)) OpenCell((JSFunction)o);
                Isolate isolate = Enter(m);
                return (argc switch
                {
                    0 => MaglevCalls.CallFunctionCall0(isolate, V(call), f, V(args[0])),
                    1 => MaglevCalls.CallFunctionCall1(isolate, V(call), f, V(args[0]), A(0)),
                    2 => MaglevCalls.CallFunctionCall2(isolate, V(call), f, V(args[0]), A(0), A(1)),
                    3 => MaglevCalls.CallFunctionCall3(isolate, V(call), f, V(args[0]), A(0), A(1), A(2)),
                    _ => MaglevCalls.CallFunctionCall4(isolate, V(call), f, V(args[0]), A(0), A(1), A(2), A(3)),
                })._v;
            }
            catch (Exception e) { Catch(m, e); return 0; }
        }

        // ---- The frame's arguments -----------------------------------------------------------------------------

        /// <summary>CreateMappedArguments (0), CreateUnmappedArguments (1) and CreateRestParameter (2).</summary>
        [UnmanagedCallersOnly]
        static uint CreateArguments(MachineIsolate* m, ulong* fp, int kind, uint context)
        {
            try
            {
                var function = Unsafe.BitCast<uint, JSFunction>((uint)fp[MachineFrame.kFunction / 8]);
                int argc = (int)fp[MachineFrame.kArgc / 8] & int.MaxValue;
                // (Very many of them are not copied again: the interpreter frame of the call still has them.)
                int at = argc > 1000 && (ulong*)fp[0] == m->Segment->Base && m->Segment->Frame >= 0
                    ? m->Segment->Frame + Math.Max(argc, ((BytecodeArray)function.Shared.FunctionData!).ParameterCount - 1) + InterpreterRuntime.kFixedSlotsAboveParams : -1;
                return NewArguments(Enter(m), fp + 3, argc, function, kind, context, at);
            }
            catch (Exception e) { Catch(m, e); return 0; }
        }

        [UnmanagedCallersOnly]
        static uint CreateInlinedArguments(MachineIsolate* m, ulong* sp, int argc, uint closure, int mapped)
        {
            try { return NewArguments(Enter(m), sp + Masm.InlinedArgumentsOffset / 8, argc, Unsafe.BitCast<uint, JSFunction>(closure), mapped != 0 ? 0 : 1, m->Context); }
            catch (Exception e) { Catch(m, e); return 0; }
        }
        public static HelperStub CreateInlinedArgumentsStub => new((nint)(delegate* unmanaged<MachineIsolate*, ulong*, int, uint, int, uint>)&CreateInlinedArguments, "tIpitb");

        static int CopyArguments(Isolate isolate, ulong* args, int argc, JSFunction function, out int fp)
        {
            int count = Math.Max(argc, ((BytecodeArray)function.Shared.FunctionData!).ParameterCount - 1);
            int start = isolate.AllocateRegisters(count + 1);
            fp = start + count - InterpreterRuntime.kFirstArgumentOffset;
            HeapArray<JSValue> stack = isolate.RegisterStack;
            for (int i = 0; i < argc; i++) stack[fp + InterpreterRuntime.kFirstArgumentOffset - i] = Unsafe.BitCast<uint, JSValue>((uint)args[i]);
            return start;
        }

        [UnmanagedCallersOnly]
        static uint ConstructForwardAllArgs(MachineIsolate* m, ulong* fp, uint vector, int slot, uint constructor, uint newTarget)
        {
            try
            {
                Isolate isolate = Enter(m);
                int argc = (int)fp[MachineFrame.kArgc / 8] & int.MaxValue;
                int start = CopyArguments(isolate, fp + 3, argc, Unsafe.BitCast<uint, JSFunction>((uint)fp[MachineFrame.kFunction / 8]), out int at);
                JSValue result = InterpreterCalls.ConstructForwardAllArgs(isolate, Unsafe.BitCast<uint, FeedbackVector>(vector), slot,
                    Unsafe.BitCast<uint, JSValue>(constructor), Unsafe.BitCast<uint, JSValue>(newTarget), at, argc);
                isolate.ReleaseRegisters(start);
                return result._v;
            }
            catch (Exception e) { Catch(m, e); return 0; }
        }
        public static HelperStub ConstructForwardAllArgsStub => new((nint)(delegate* unmanaged<MachineIsolate*, ulong*, uint, int, uint, uint, uint>)&ConstructForwardAllArgs, "tIptitt");

        static uint NewArguments(Isolate isolate, ulong* args, int argc, JSFunction function, int kind, uint context, int at = -1)
        {
            // (The arguments as an interpreter frame has them.)
            int start = isolate.RegisterStackTop;
            if (at < 0) CopyArguments(isolate, args, argc, function, out at);
            try
            {
                JSObject made = kind switch
                {
                    0 => InterpreterArguments.NewSloppyArguments(isolate, function, Unsafe.BitCast<uint, Context>(context), at, argc),
                    1 => InterpreterArguments.NewStrictArguments(isolate, function, at, argc),
                    _ => InterpreterArguments.NewRestParameter(isolate, function, at, argc),
                };
                return made.Ptr;
            }
            finally { isolate.ReleaseRegisters(start); }
        }
        public static HelperStub CreateArgumentsStub => new((nint)(delegate* unmanaged<MachineIsolate*, ulong*, int, uint, uint>)&CreateArguments, "tIpit");

        /// <summary>f.apply(receiver, arguments): arguments is undefined if the object was never made, and the frame has them.</summary>
        [UnmanagedCallersOnly]
        static uint ForwardArguments(MachineIsolate* m, ulong* fp, uint target, uint receiver, uint arguments)
        {
            static JSValue V(ulong v) => Unsafe.BitCast<uint, JSValue>((uint)v);
            try
            {
                Isolate isolate = Enter(m);
                if (V(target)._obj is { Ptr: not 0 } o && InstanceTypeChecks.IsJSFunction(o.InstanceType)) OpenCell((JSFunction)o);
                if (arguments != 0) return Builtins.BuiltinsFunction.CallWithArrayLike(isolate, V(target), V(receiver), V(arguments))._v;
                int argc = (int)fp[MachineFrame.kArgc / 8] & int.MaxValue;
                int start = isolate.AllocateRegisters(argc);
                HeapArray<JSValue> stack = isolate.RegisterStack;
                for (int i = 0; i < argc; i++) stack[start + i] = V(fp[3 + i]);
                JSValue result = MaglevCalls.Call(isolate, V(target), V(receiver), start, argc, ConvertReceiverMode.Any);
                isolate.ReleaseRegisters(start);
                return result._v;
            }
            catch (Exception e) { Catch(m, e); return 0; }
        }
        public static HelperStub ForwardArgumentsStub => new((nint)(delegate* unmanaged<MachineIsolate*, ulong*, uint, uint, uint, uint>)&ForwardArguments, "tIpttt");

        // ---- Machine code from C# ------------------------------------------------------------------------------

        static JSValue Run(MachineCode code, Isolate isolate, uint function, int argc, ulong* args, int count, int frame = -1)
        {
            MachineIsolate* m = BlockOf(isolate);
            Segment segment;
            segment.Frame = frame;
            Segment* outer = m->Segment;
            if (outer is not null) outer->Top = m->Top;
            segment.Prev = outer;
            segment.Isolate = m;
            segment.Base = segment.Top = null;
            m->Top = null;
            int depth = isolate.InterpreterFrameDepth;
            ref InterpreterFrameRecord record = ref isolate.PushFrame();
            record.Flags = InterpreterFrameFlags.Maglev | InterpreterFrameFlags.Machine;
            record.Activation = (nint)(&segment);
            segment.Depth = depth + 1;
            int registers = m->RegisterTop;
            int top = m->RegisterTop = isolate.RegisterStackTop;
            m->RegisterLimit = isolate.RegisterStackLimit;
            if (m->StackLimit == 0 || t_stack != m->StackLimit) SetStackLimit(m);
            Context saved = isolate.Context;
            uint context = m->Context;                  // (of the machine code that called the C# this is called from)
            m->Context = saved.Ptr;
            if (argc < 0 && m->Incoming == 0 && code.TakesNewTarget) { m->Incoming = isolate.MaglevNewTarget._v; isolate.MaglevNewTarget = default; }
            m->Segment = &segment;
            CleanVectors();
            uint result = Enter(code.Address, function, argc, args, count, m);
            m->Segment = outer;
            if (outer is not null) m->Top = outer->Top;
            m->RegisterTop = registers;
            m->Context = context;
            isolate.RegisterStackTop = top;             // (C# called from a frame with a window leaves it above that)
            isolate.Context = saved;
            isolate.PopFramesTo(depth);
            if (m->Pending != 0) Rethrow(m);
            return Unsafe.BitCast<uint, JSValue>(result);
        }

        // (Not inlined: .NET prepares for the call at the start of the method, which has to come after CleanVectors.)
        [MethodImpl(MethodImplOptions.NoInlining)]
        static uint Enter(nint code, uint function, int argc, ulong* args, int count, MachineIsolate* m) =>
            ((delegate* unmanaged<nint, uint, int, ulong*, int, MachineIsolate*, uint>)s_entry)(code, function, argc, args, count, m);

        static readonly delegate* unmanaged[SuppressGCTransition]<void> s_clean = X86Base.IsSupported && Avx.IsSupported
            ? (delegate* unmanaged[SuppressGCTransition]<void>)ExecutableMemory.Add([0xC5, 0xF8, 0x77, 0xC3]) : null;      // vzeroupper; ret

        /// <summary>
        /// Before a call from C# to native code. C# clears the locals of a method with 256-bit registers and doesn't reset
        /// them before it calls native code. Intel processors then take about 50 ns for the first SSE instruction there.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CleanVectors() { if (s_clean != null) s_clean(); }

        [ThreadStatic] static ulong t_stack;

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void SetStackLimit(MachineIsolate* m)
        {
            Platform.GetStackBounds(out byte* low, out _);
            Platform.CommitStack(low);
            // (room for the C# that machine code calls, which checks the stack itself from there on)
            m->StackLimit = t_stack = (ulong)low + (256 << 10);
        }

        static void Rethrow(MachineIsolate* m)
        {
            MachineState state = StateOf(m);
            Exception e = state.Pending!;
            state.Pending = null;
            m->Pending = 0;
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e);
        }

        /// <summary>Sets a code object's entries: for calls with its parameters' values, and for a pushed interpreter frame.</summary>
        internal static void Install(MachineCode c)
        {
            MaglevCode code = c.Code;
            code.Machine = c;
            code.Entry = (Isolate isolate, ref InterpreterState state) => RunFrame(c, isolate, ref state);
            if (c.Formal > MaglevFastCalls.kMaxArity || c.IsGenerator) return;
            code.FastCall = c.Formal switch
            {
                0 => new MaglevFastCall0((i, f, n, r) => { ulong a = r._v; return Run(c, i, f.Ptr, n, &a, 1); }),
                1 => new MaglevFastCall1((i, f, n, r, a0) => { ulong* a = stackalloc ulong[] { r._v, a0._v }; return Run(c, i, f.Ptr, n, a, 2); }),
                2 => new MaglevFastCall2((i, f, n, r, a0, a1) => { ulong* a = stackalloc ulong[] { r._v, a0._v, a1._v }; return Run(c, i, f.Ptr, n, a, 3); }),
                3 => new MaglevFastCall3((i, f, n, r, a0, a1, a2) => { ulong* a = stackalloc ulong[] { r._v, a0._v, a1._v, a2._v }; return Run(c, i, f.Ptr, n, a, 4); }),
                4 => new MaglevFastCall4((i, f, n, r, a0, a1, a2, a3) => { ulong* a = stackalloc ulong[] { r._v, a0._v, a1._v, a2._v, a3._v }; return Run(c, i, f.Ptr, n, a, 5); }),
                5 => new MaglevFastCall5((i, f, n, r, a0, a1, a2, a3, a4) => { ulong* a = stackalloc ulong[] { r._v, a0._v, a1._v, a2._v, a3._v, a4._v }; return Run(c, i, f.Ptr, n, a, 6); }),
                _ => new MaglevFastCall6((i, f, n, r, a0, a1, a2, a3, a4, a5) => { ulong* a = stackalloc ulong[] { r._v, a0._v, a1._v, a2._v, a3._v, a4._v, a5._v }; return Run(c, i, f.Ptr, n, a, 7); }),
            };
            code.FastCallArity = c.Formal;
            code.MaxFastArgc = c.SeesExtraArguments ? c.Formal : int.MaxValue;
            code.DirectEntryKind = MaglevDirectEntryKind.Frameless;
        }

        /// <summary>OSR code gets the interpreter frame's registers and context as further arguments.</summary>
        internal static void InstallOsr(MachineCode c, int registers) => c.Code.Entry = (Isolate isolate, ref InterpreterState state) => RunFrame(c, isolate, ref state, registers);

        /// <summary>A call that pushed an interpreter frame: the code runs in its place.</summary>
        static JSValue RunFrame(MachineCode c, Isolate isolate, ref InterpreterState state, int registers = -1)
        {
            int index = state.FrameIndex;
            InterpreterFrameRecord record = isolate.InterpreterFrames[index];
            uint function = record.GetFunction(isolate).Ptr;
            int argc = record.GetArgc(isolate) | (record.IsConstructor ? int.MinValue : 0);
            int count = c.Formal + 1;
            int passed = argc & int.MaxValue, extra = c.SeesExtraArguments ? Math.Max(0, passed - c.Formal) : 0;
            ulong* args = stackalloc ulong[count + registers + 1 + extra];
            for (int i = 0; i <= c.Formal; i++) args[i] = isolate.RegisterStack[state.Fp + InterpreterRuntime.kReceiverOffset - i]._v;
            if (registers >= 0)
            {
                for (int i = 0; i < registers; i++) args[count++] = isolate.RegisterStack[state.Fp + i]._v;
                args[count++] = ((Context)isolate.Context!).Ptr;
            }
            for (int i = passed - extra; i < passed; i++) args[count++] = isolate.RegisterStack[state.Fp + InterpreterRuntime.kFirstArgumentOffset - i]._v;
            if (registers < 0 && record.GetBytecode(isolate).IncomingNewTargetOrGeneratorRegister is { IsValid: true } incoming)
                BlockOf(isolate)->Incoming = isolate.RegisterStack[state.Fp + incoming.Index]._v;
            isolate.InterpreterFrameDepth = index;
            try { return Run(c, isolate, function, argc, args, count, state.Fp - InterpreterRuntime.kFixedSlotsAboveParams - Math.Max(passed, c.Formal)); }
            finally
            {
                isolate.InterpreterFrames[index] = record;
                isolate.InterpreterFrameDepth = index + 1;
            }
        }

        // ---- Deoptimization ------------------------------------------------------------------------------------

        /// <summary>
        /// Leaves the code at an exit: its values go to the deoptimizer, and the interpreter finishes the
        /// function, whose result is the frame's. registers: 16 general ones, then 16 floating point ones.
        /// </summary>
        [UnmanagedCallersOnly]
        static uint Deoptimize(MachineIsolate* m, int id, ulong* registers, ulong* fp)
        {
            try
            {
                MachineExit exit = s_exits[id];
                MaglevCode code = exit.Code.Code;
                Isolate isolate = Enter(m);
                // After the values: the receiver and the arguments.
                int formal = exit.Code.Formal, passed = (int)fp[MachineFrame.kArgc / 8] & int.MaxValue, count = exit.Code.SeesExtraArguments ? Math.Max(formal, passed) : formal;
                int size = code.MaxScratchSize + count + 1;
                if (isolate.MaglevDeoptScratch.Length < size) isolate.MaglevDeoptScratch = new HeapArray<JSValue>(size);
                HeapArray<JSValue> scratch = isolate.MaglevDeoptScratch;
                for (int i = 0; i <= count; i++) scratch[code.MaxScratchSize + i] = Unsafe.BitCast<uint, JSValue>((uint)fp[2 + (i <= formal ? i : i + exit.Code.OsrValues)]);
                foreach (var (slot, at, representation) in exit.Values)
                {
                    ulong v = at.Kind == Loc.Kinds.Register ? registers[at.Index] : *(ulong*)((byte*)fp + Loc.OffsetOf(at.Index));
                    scratch[slot] = Tagged(v, representation);
                }
                JSFunction function = Unsafe.BitCast<uint, JSFunction>((uint)fp[MachineFrame.kFunction / 8]);
                int argc = (int)fp[MachineFrame.kArgc / 8];
                // The interpreter's frame takes this frame's place.
                if (exit.Code.HasWindow) isolate.ReleaseRegisters(m->RegisterTop = (int)fp[MachineFrame.kWindow / 8]);
                m->Top = (ulong*)fp[0];
                m->Context = (uint)fp[MachineFrame.kSavedContext / 8];
                isolate.Context = Unsafe.BitCast<uint, Context>(m->Context);
                if (m->Top == m->Segment->Base && m->Segment->Frame >= 0) isolate.ReleaseRegisters(m->Segment->Frame);
                return MaglevCalls.DeoptimizeFramelessWithCount(isolate, code, exit.DeoptIndex, exit.Reason, function, argc, code.MaxScratchSize, count)._v;
            }
            catch (Exception e) { Catch(m, e); return 0; }
        }

        static JSValue Tagged(ulong v, ValueRepresentation representation) => representation switch
        {
            ValueRepresentation.kTagged => Unsafe.BitCast<uint, JSValue>((uint)v),
            ValueRepresentation.kInt32 => JSValue.FromInt((int)v),
            ValueRepresentation.kUint32 => NativeValue.Number((uint)v),
            ValueRepresentation.kHoleyFloat64 => MaglevBuiltins.HoleyFloat64ToTagged(BitConverter.UInt64BitsToDouble(v)),
            ValueRepresentation.kFloat64 => NativeValue.Number(BitConverter.UInt64BitsToDouble(v)),
            _ => throw new InvalidOperationException("no tagged value for the representation " + representation),
        };

        /// <summary>A value in a slot, for a catch block that wants it tagged.</summary>
        [UnmanagedCallersOnly]
        static uint TagSlot(MachineIsolate* m, ulong* slot, int representation) => Tagged(*slot, (ValueRepresentation)representation)._v;
        public static nint TagSlotAddress => (nint)(delegate* unmanaged<MachineIsolate*, ulong*, int, uint>)&TagSlot;

        // ---- Frames --------------------------------------------------------------------------------------------

        sealed class Frames : IMachineFrames
        {
            static ulong* TopOf(Segment* s) => s->Isolate->Segment == s ? s->Isolate->Top : s->Top;

            public int Count(nint activation)
            {
                var s = (Segment*)activation;
                int n = 0;
                for (ulong* fp = TopOf(s); fp is not null && fp != s->Base; fp = (ulong*)fp[0]) n += s_sites[(int)fp[MachineFrame.kSite / 8]].Length;
                return n;
            }

            public JSValue Argument(in MachineFrameInfo frame, int index)
            {
                if (frame.InlinedArguments is not (Loc, ValueRepresentation)[] inlined) return Unsafe.BitCast<uint, JSValue>((uint)((ulong*)frame.Arguments)[index]);
                var (at, representation) = inlined[index];
                return at.Kind == Loc.Kinds.Constant ? Unsafe.BitCast<uint, JSValue>((uint)at.Index) : Tagged(*(ulong*)((byte*)frame.Arguments + Loc.OffsetOf(at.Index)), representation);
            }

            /// <summary>A frame of the segment: the outermost one has level 0.</summary>
            public MachineFrameInfo Get(nint activation, int level)
            {
                var s = (Segment*)activation;
                int fromTop = Count(activation) - 1 - level;
                if (fromTop < 0 && level == 0) return default;            // (its frames have returned)
                for (ulong* fp = TopOf(s); fp is not null && fp != s->Base; fp = (ulong*)fp[0])
                {
                    SiteFrame[] site = s_sites[(int)fp[MachineFrame.kSite / 8]];
                    if (fromTop >= site.Length) { fromTop -= site.Length; continue; }
                    int k = site.Length - 1 - fromTop;
                    SiteFrame f = site[k];
                    uint Read(Loc at) => at.Kind switch { Loc.Kinds.Constant => (uint)at.Index, Loc.Kinds.Slot => (uint)*(ulong*)((byte*)fp + Loc.OffsetOf(at.Index)), _ => 0 };
                    JSFunction function = f.Function.Ptr != 0 ? f.Function : Unsafe.BitCast<uint, JSFunction>(Read(f.Closure));
                    int argc = (int)fp[MachineFrame.kArgc / 8], passed = argc & int.MaxValue;
                    if (k == 0 && passed > 0)
                    {
                        var bytecode = (BytecodeArray)function.Shared.FunctionData!;
                        if (passed >= bytecode.ParameterCount && MaglevFastCalls.IgnoresExtraArguments(function.Shared, bytecode)) passed = bytecode.ParameterCount - 1;
                    }
                    return new MachineFrameInfo
                    {
                        Function = function,
                        Receiver = k == 0 ? Unsafe.BitCast<uint, JSValue>((uint)fp[2]) : Unsafe.BitCast<uint, JSValue>(Read(f.Receiver)),
                        Pc = f.Pc,
                        IsConstruct = k == 0 ? argc < 0 : f.IsConstruct,
                        Argc = k == 0 ? passed : f.Arguments.Length,
                        Arguments = (nint)(k == 0 ? fp + 3 : fp),
                        InlinedArguments = k == 0 ? null : f.Arguments,
                    };
                }
                throw new InvalidOperationException("no machine frame at this level");
            }
        }

        [ModuleInitializer]
        internal static void Initialize()
        {
            InterpreterFrameRecord.MachineFrames = new Frames();
            MachineHooks.CacheLoad = CacheLoad;
            MachineHooks.CacheStore = CacheStore;
            MachineHooks.RegExpTested = static (isolate, regexp) => RegExpAssembler.Tested(isolate, BlockOf(isolate), regexp);
            MachineHooks.LoadsChanged = ClearLoads;
            Ref.s_moreRoots = static () => { ClearAllLoads(); foreach (MachineState? s in s_states) if (s is not null) { Ref.MarkRoot(s.Block->Context); Ref.MarkRoot(s.Block->Incoming); foreach (uint c in s.Constants) Ref.MarkRoot(c); } };
            MachineHooks.IsolateDeinit = Deinit;
            // (Diagnosis: where JavaScript exceptions come from.)
            if (Environment.GetEnvironmentVariable("V8SHARP_TRACE_THROW") is not null)
                AppDomain.CurrentDomain.FirstChanceException += static (_, e) =>
                {
                    foreach (MachineState? q in s_states) if (q is not null) Console.Error.WriteLine($"[throw: {e.Exception.GetType().Name}, registers {q.Isolate.RegisterStackTop} of {q.Isolate.RegisterStackLimit}, {q.Isolate.InterpreterFrameDepth} frames, machine code at {q.Block->RegisterTop}]");
                    Console.Error.WriteLine(Environment.StackTrace);
                };
            MachineHooks.RegisterTop = static isolate => isolate.MachineState is not MachineState s || s.Block->Segment is null ? 0 : s.Block->RegisterTop;
            if (!Supported) return;
            RegExpAssembler.Install();
            MaglevCompilationJob.NativeBackend = MachineCompiler.TryCompile;
            MachineHooks.CodeChanged = CodeChanged;
            MaglevCode.Invalidated = static code => { if (code.Machine is MachineCode c) *c.Invalid = 1; };
        }
    }
}
