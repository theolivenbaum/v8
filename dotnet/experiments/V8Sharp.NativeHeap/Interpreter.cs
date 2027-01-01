// An interpreter for the Ignition bytecodes of the test programs. It collects
// the feedback the compiler uses and continues where compiled code exits
// (Jit.Deoptimize). It is not meant to be fast.
using V8Sharp.Interpreter;

namespace V8Sharp.NativeHeap;

static unsafe class Interpreter
{
#if COUNT
    public static readonly Stack<string> Stack = [];
    public static void Watch(int seconds) { var t = new Thread(() => { Thread.Sleep(seconds * 1000); while (true) try { Console.WriteLine("at " + string.Join(" < ", Stack.Take(30))); Environment.Exit(3); } catch (InvalidOperationException) { } }) { IsBackground = true }; t.Start(); }
#endif

    /// <summary>Runs a function from its start. newTarget is the function for a construct call, else 0.</summary>
    public static uint Run(FunctionInfo f, uint function, uint* args, int argc, uint newTarget)
    {
        f.Prepare();
        f.Budget++;
        uint* r = Heap.JsStackTop;
        Heap.JsStackTop += f.FrameSize;
        for (int i = 0; i < f.Params; i++) r[i] = i < argc ? args[i] : Odd.Undefined;
        for (int i = f.Params; i < f.FrameSize; i++) r[i] = Odd.Undefined;
        r[f.Context] = Heap.At(function, JSObj.kContext);
        r[f.Closure] = function;
        if (f.UsesArguments)
        {
            int n = Math.Max(0, argc - 1);
            uint list = JSObj.NewArray(n, n);
            for (int i = 0; i < n; i++) Heap.Store(Heap.At(list, JSObj.kElements), FixedArrays.kHeader + 4 * i, args[i + 1]);
            r[f.FrameSize - 1] = list;
        }
        if (f.NewTarget >= 0) r[f.NewTarget] = newTarget == 0 ? Odd.Undefined : newTarget;
#if COUNT
        Stack.Push(f.Name);
#endif
        uint result;
        result = Resume(f, r, 0);
#if COUNT
        Stack.Pop();
#endif
        Heap.JsStackTop = r;
        return result;
    }

    static uint Invoke(Feedback fb, uint callee, uint receiver, uint* r, int first, int count)
    {
        if (!Num.IsSmi(callee) && Map.Type(callee) == InstanceType.JSFunction)
        {
            FunctionInfo t = Runtime.Function(callee);
            if (fb.Target is null) fb.Target = t; else if (fb.Target != t) fb.TargetsDiffer = true;
        }
        uint* args = Heap.JsStackTop;
        Heap.JsStackTop += count + 1;
        args[0] = receiver;
        for (int i = 0; i < count; i++) args[i + 1] = r[first + i];
        uint result = Runtime.Call(callee, args, count + 1);
        if (fb.Target?.Builtin == Builtin.CharCodeAt && !Num.IsSmi(result)) fb.Kind |= Kind.OutOfBounds;
        Heap.JsStackTop = args;
        return result;
    }

    /// <summary>Runs from a bytecode on; the frame is filled in, the accumulator included.</summary>
    public static uint Resume(FunctionInfo f, uint* r, int pc)
    {
        if (f.Handlers.Length == 0) return Loop(f, r, ref pc);
        uint* top = Heap.JsStackTop;
        while (true)
        {
            JsError error;
            try { return Loop(f, r, ref pc); }
            catch (JsError e) when (f.HandlerFor(pc) >= 0) { error = e; }
            Heap.JsStackTop = top;
            var h = f.Handlers[f.HandlerFor(pc)];
            r[f.Acc] = Runtime.Caught(error);
            r[f.Context] = r[h.Data];
            pc = h.Handler;
        }
    }

    static uint Loop(FunctionInfo f, uint* r, ref int pc)
    {
        Insn[] code = f.Code;
        int ctx = f.Context;
        ref uint acc = ref r[f.Acc];
        while (true)
        {
            ref Insn n = ref code[pc];
#if COUNT
            System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(Jit.Entries, "interpreted " + f.Id + " " + f.Name, out _)++;
#endif
            switch (n.Op)
            {
                case Bytecode.LdaUndefined: acc = Odd.Undefined; break;
                case Bytecode.LdaNull: acc = Odd.Null; break;
                case Bytecode.LdaTrue: acc = Odd.True; break;
                case Bytecode.LdaFalse: acc = Odd.False; break;
                case Bytecode.LdaTheHole or Bytecode.LdaTdzHole: acc = Odd.Hole; break;
                case Bytecode.LdaZero: acc = 0; break;
                case Bytecode.LdaSmi: acc = (uint)n.A << 1; break;
                case Bytecode.LdaConstant: acc = f.Values[n.A]; break;
                case Bytecode.Ldar: acc = r[n.A]; break;
                case Bytecode.Star: r[n.A] = acc; break;
                case Bytecode.Mov: r[n.B] = r[n.A]; break;
                case Bytecode.LdaGlobal: acc = Runtime.LoadGlobal(f.Values[n.A]); break;
                case Bytecode.StaGlobal: Runtime.StoreGlobal(f.Values[n.A], acc); break;
                case Bytecode.LdaGlobalInsideTypeof: acc = Runtime.Globals.ContainsKey(f.Values[n.A]) ? Runtime.LoadGlobal(f.Values[n.A]) : Odd.Undefined; break;
                case Bytecode.PushContext: r[n.A] = r[ctx]; r[ctx] = acc; break;
                case Bytecode.PopContext: r[ctx] = r[n.A]; break;
                case Bytecode.LdaCurrentContextSlotNoCell or Bytecode.LdaImmutableCurrentContextSlot or Bytecode.LdaCurrentContextSlot: acc = Heap.At(r[ctx], FixedArrays.kHeader + 4 * n.A); break;
                case Bytecode.LdaContextSlotNoCell or Bytecode.LdaImmutableContextSlot or Bytecode.LdaContextSlot: acc = Heap.At(Outer(r[n.A], n.C), FixedArrays.kHeader + 4 * n.B); break;
                case Bytecode.StaCurrentContextSlotNoCell or Bytecode.StaCurrentContextSlot: Heap.Store(r[ctx], FixedArrays.kHeader + 4 * n.A, acc); break;
                case Bytecode.StaContextSlotNoCell or Bytecode.StaContextSlot: Heap.Store(Outer(r[n.A], n.C), FixedArrays.kHeader + 4 * n.B, acc); break;
                case Bytecode.CreateFunctionContext or Bytecode.CreateFunctionContextWithCells: acc = Runtime.NewContext(n.B + 2, r[ctx]); break;

                case Bytecode.GetNamedProperty: f.Slot(pc).AddMap(r[n.A]); acc = Runtime.GetNamed(r[n.A], f.Values[n.B]); break;
                case Bytecode.SetNamedProperty or Bytecode.DefineNamedOwnProperty:
                    f.Slot(pc).AddMap(r[n.A]); Runtime.SetNamed(r[n.A], f.Values[n.B], acc); break;
                case Bytecode.GetKeyedProperty: { var fb = f.Slot(pc); fb.AddMap(r[n.A]); fb.AddKind(acc); acc = Runtime.GetKeyed(r[n.A], acc); break; }
                case Bytecode.SetKeyedProperty or Bytecode.StaInArrayLiteral: { var fb = f.Slot(pc); fb.AddMap(r[n.A]); fb.AddKind(r[n.B]); Runtime.SetKeyed(r[n.A], r[n.B], acc); break; }

                case Bytecode.DefineKeyedOwnProperty: Runtime.SetKeyed(r[n.A], r[n.B], acc); break;
                case Bytecode.DeletePropertyStrict or Bytecode.DeletePropertySloppy: Runtime.Delete(r[n.A], acc); acc = Odd.True; break;
                case Bytecode.SetPrototypeProperties: Runtime.SetPrototypeProperties(f, r[ctx], acc, n.A); break;
                case Bytecode.CreateBlockContext: acc = Runtime.NewContext(((V8Sharp.Objects.ScopeInfo)f.Constants[n.A]!).ContextLength(), r[ctx]); break;
                case Bytecode.CreateCatchContext: { uint c = Runtime.NewContext(3, r[ctx]); Heap.Store(c, FixedArrays.kHeader + 8, r[n.A]); acc = c; break; }
                case Bytecode.CreateRegExpLiteral: acc = Runtime.NewRegExp(f.Constants[n.A]!.ToString()!, (V8Sharp.RegExp.RegExpFlags)n.B); break;
                case Bytecode.CreateUnmappedArguments: acc = r[f.FrameSize - 1]; break;
                case Bytecode.Throw or Bytecode.ReThrow: throw Runtime.Throw(acc);
                case Bytecode.SetPendingMessage: acc = Odd.Hole; break;
                case Bytecode.ToObject: r[n.A] = Runtime.ToObject(acc); break;
                case Bytecode.TestInstanceOf: f.Slot(pc).AddMap(acc); acc = Odd.Bool(Runtime.InstanceOf(r[n.A], acc)); break;
                case Bytecode.ForInEnumerate: acc = Runtime.ForInKeys(r[n.A]); break;
                case Bytecode.ForInPrepare: r[n.A] = r[n.A + 1] = acc; r[n.A + 2] = Heap.At(acc, FixedArrays.kLength); break;
                case Bytecode.ForInNext:
                {
                    uint key = Heap.At(r[n.C + 1], FixedArrays.kHeader + 2 * (int)r[n.B]);
                    acc = Runtime.Has(r[n.A], key) ? key : Odd.Undefined;        // (V8 skips this while the map is the cached one)
                    break;
                }
                case Bytecode.ForInStep: r[n.A] += 2; break;
                case Bytecode.JumpIfForInDone or Bytecode.JumpIfForInDoneConstant: if (r[n.B] == r[n.C]) { pc = n.Target; continue; } break;
                case Bytecode.GetEnumeratedKeyedProperty: acc = Runtime.GetKeyed(r[n.A], acc); break;
                case Bytecode.GetIterator:
                {
                    uint m = Runtime.GetNamed(r[n.A], Runtime.IteratorSymbol);
                    if (m == Odd.Undefined) throw new NotSupportedException("an iterator of " + Runtime.Describe(r[n.A]));
                    acc = Invoke(f.Slot(pc), m, r[n.A], r, 0, 0);
                    break;
                }

                case Bytecode.DivSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '/'); break;
                case Bytecode.Negate: acc = Binary(f, pc, acc, unchecked((uint)-2), '*'); break;      // (-1 * x)
                case Bytecode.ModSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '%'); break;
                case Bytecode.Mod: acc = Binary(f, pc, r[n.A], acc, '%'); break;
                case Bytecode.Div: acc = Binary(f, pc, r[n.A], acc, '/'); break;
                case Bytecode.Add: acc = Binary(f, pc, r[n.A], acc, '+'); break;
                case Bytecode.Sub: acc = Binary(f, pc, r[n.A], acc, '-'); break;
                case Bytecode.Mul: acc = Binary(f, pc, r[n.A], acc, '*'); break;
                case Bytecode.AddSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '+'); break;
                case Bytecode.SubSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '-'); break;
                case Bytecode.MulSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '*'); break;
                case Bytecode.Inc: acc = Binary(f, pc, acc, 2, '+'); break;
                case Bytecode.Dec: acc = Binary(f, pc, acc, 2, '-'); break;
                case Bytecode.BitwiseAnd: acc = Binary(f, pc, r[n.A], acc, '&'); break;
                case Bytecode.BitwiseOr: acc = Binary(f, pc, r[n.A], acc, '|'); break;
                case Bytecode.BitwiseAndSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '&'); break;
                case Bytecode.BitwiseOrSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '|'); break;
                case Bytecode.ShiftLeftSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '<'); break;
                case Bytecode.ShiftRightSmi: acc = Binary(f, pc, acc, (uint)n.A << 1, '>'); break;
                case Bytecode.ToNumeric or Bytecode.ToNumber: f.Slot(pc).AddKind(acc); if (!Num.IsNumber(acc)) acc = Num.From(Runtime.ToNumber(acc)); break;

                case Bytecode.TestEqual: Kinds(f, pc, r[n.A], acc); acc = Odd.Bool(Runtime.LooseEquals(r[n.A], acc)); break;
                case Bytecode.TestEqualStrict: Kinds(f, pc, r[n.A], acc); acc = Odd.Bool(Runtime.StrictEquals(r[n.A], acc)); break;
                case Bytecode.TestReferenceEqual: acc = Odd.Bool(r[n.A] == acc); break;
                case Bytecode.TestLessThan: Kinds(f, pc, r[n.A], acc); acc = Odd.Bool(Runtime.ToNumber(r[n.A]) < Runtime.ToNumber(acc)); break;
                case Bytecode.TestGreaterThan: Kinds(f, pc, r[n.A], acc); acc = Odd.Bool(Runtime.ToNumber(r[n.A]) > Runtime.ToNumber(acc)); break;
                case Bytecode.TestLessThanOrEqual: Kinds(f, pc, r[n.A], acc); acc = Odd.Bool(Runtime.ToNumber(r[n.A]) <= Runtime.ToNumber(acc)); break;
                case Bytecode.TestGreaterThanOrEqual: Kinds(f, pc, r[n.A], acc); acc = Odd.Bool(Runtime.ToNumber(r[n.A]) >= Runtime.ToNumber(acc)); break;
                case Bytecode.TestUndefined: acc = Odd.Bool(acc == Odd.Undefined); break;
                case Bytecode.TestNull: acc = Odd.Bool(acc == Odd.Null); break;
                case Bytecode.TestUndetectable: acc = Odd.Bool(acc == Odd.Undefined || acc == Odd.Null); break;
                case Bytecode.TestTypeOf: acc = Odd.Bool(Runtime.TypeOfIs(acc, (TestTypeOfFlags.LiteralFlag)n.A)); break;
                case Bytecode.LogicalNot: acc = Odd.Bool(acc == Odd.False); break;
                case Bytecode.ToBoolean: f.Slot(pc).AddKind(acc); acc = Odd.Bool(Runtime.ToBoolean(acc)); break;
                case Bytecode.ToBooleanLogicalNot: f.Slot(pc).AddKind(acc); acc = Odd.Bool(!Runtime.ToBoolean(acc)); break;

                case Bytecode.Jump or Bytecode.JumpConstant: pc = n.Target; continue;
                case Bytecode.JumpLoop: f.Budget++; if (Runtime.Terminate) Runtime.StackGuard(); pc = n.Target; continue;
                case Bytecode.JumpIfTrue or Bytecode.JumpIfTrueConstant: if (acc == Odd.True) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfFalse or Bytecode.JumpIfFalseConstant: if (acc == Odd.False) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfToBooleanTrue or Bytecode.JumpIfToBooleanTrueConstant: f.Slot(pc).AddKind(acc); if (Runtime.ToBoolean(acc)) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfToBooleanFalse or Bytecode.JumpIfToBooleanFalseConstant: f.Slot(pc).AddKind(acc); if (!Runtime.ToBoolean(acc)) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfUndefinedOrNull or Bytecode.JumpIfUndefinedOrNullConstant: if (acc == Odd.Undefined || acc == Odd.Null) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfJSReceiver or Bytecode.JumpIfJSReceiverConstant: if (!Num.IsSmi(acc) && Map.Type(acc) >= InstanceType.JSObject) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfNull: if (acc == Odd.Null) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfNotNull: if (acc != Odd.Null) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfUndefined: if (acc == Odd.Undefined) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfNotUndefined: if (acc != Odd.Undefined) { pc = n.Target; continue; } break;
                case Bytecode.SwitchOnSmiNoFeedback:
                {
                    int target = -1;
                    foreach (var (c, t) in n.Table!) if ((uint)c << 1 == acc) target = t;
                    if (target >= 0) { pc = target; continue; }
                    break;
                }
                case Bytecode.Return: return acc;

                case Bytecode.CallProperty: acc = Invoke(f.Slot(pc), r[n.A], r[n.B], r, n.B + 1, n.C - 1); break;
                case Bytecode.CallProperty0: acc = Invoke(f.Slot(pc), r[n.A], r[n.B], r, 0, 0); break;
                case Bytecode.CallProperty1: acc = Invoke(f.Slot(pc), r[n.A], r[n.B], r, n.C, 1); break;
                case Bytecode.CallProperty2: { uint* t = Heap.JsStackTop; Heap.JsStackTop += 2; t[0] = r[n.C]; t[1] = r[n.D]; acc = Invoke(f.Slot(pc), r[n.A], r[n.B], t, 0, 2); Heap.JsStackTop = t; break; }
                case Bytecode.CallUndefinedReceiver: acc = Invoke(f.Slot(pc), r[n.A], Odd.Undefined, r, n.B, n.C); break;
                case Bytecode.CallUndefinedReceiver0: acc = Invoke(f.Slot(pc), r[n.A], Odd.Undefined, r, 0, 0); break;
                case Bytecode.CallUndefinedReceiver1: acc = Invoke(f.Slot(pc), r[n.A], Odd.Undefined, r, n.B, 1); break;
                case Bytecode.CallUndefinedReceiver2: { uint* t = Heap.JsStackTop; Heap.JsStackTop += 2; t[0] = r[n.B]; t[1] = r[n.C]; acc = Invoke(f.Slot(pc), r[n.A], Odd.Undefined, t, 0, 2); Heap.JsStackTop = t; break; }
                case Bytecode.Construct:
                {
                    Feedback fb = f.Slot(pc);
                    FunctionInfo t = Runtime.Callable(r[n.A]);
                    if (fb.Target is null) fb.Target = t; else if (fb.Target != t) fb.TargetsDiffer = true;
                    uint* args = Heap.JsStackTop;
                    Heap.JsStackTop += n.C + 1;
                    for (int i = 0; i < n.C; i++) args[i + 1] = r[n.B + i];
                    args[0] = Odd.Undefined;
                    acc = Runtime.Construct(r[n.A], args, n.C + 1);
                    Heap.JsStackTop = args;
                    break;
                }

                case Bytecode.CreateClosure: acc = JSObj.NewFunction(FunctionInfo.For((V8Sharp.Objects.SharedFunctionInfo)f.Constants[n.A]!), r[ctx], Map.Function); break;
                case Bytecode.CreateEmptyObjectLiteral: { Feedback fb = f.Slot(pc); fb.Shape ??= Runtime.NewMap(Roots2.ObjectPrototype, 4); acc = JSObj.New(fb.Shape); break; }
                case Bytecode.CreateObjectLiteral: acc = Runtime.ObjectLiteral(f, pc, n.A); break;
                case Bytecode.CreateArrayLiteral: acc = Runtime.ArrayLiteral(f, n.A); break;
                case Bytecode.CreateEmptyArrayLiteral: acc = JSObj.NewArray(0, 0); break;
                case Bytecode.CallRuntime when (V8Sharp.Runtime.FunctionId)n.A == V8Sharp.Runtime.FunctionId.DeclareGlobals:
                    Runtime.DeclareGlobals(f, f.Constants.First(static c => c is V8Sharp.Objects.FixedArray)!, r[ctx]); acc = Odd.Undefined; break;
                case Bytecode.CallRuntime when (V8Sharp.Runtime.FunctionId)n.A == V8Sharp.Runtime.FunctionId.InternalSetPrototype: Runtime.SetPrototype(r[n.B], r[n.B + 1]); acc = r[n.B]; break;
                default: throw new NotSupportedException($"{f.Name}: {n.Op}");
            }
            pc++;
        }
    }

    static uint Outer(uint context, int depth) { for (; depth > 0; depth--) context = Heap.At(context, FixedArrays.kHeader + 4); return context; }

    static void Kinds(FunctionInfo f, int pc, uint a, uint b) { Feedback fb = f.Slot(pc); fb.AddKind(a); fb.AddKind(b); }

    static uint Binary(FunctionInfo f, int pc, uint a, uint b, char op)
    {
        Feedback fb = f.Slot(pc);
        fb.AddKind(a); fb.AddKind(b);
        uint result = op switch
        {
            '+' => Runtime.Add(a, b),
            '-' => Num.From(Runtime.ToNumber(a) - Runtime.ToNumber(b)),
            '*' => Num.From(Runtime.ToNumber(a) * Runtime.ToNumber(b)),
            '/' => Num.From(Runtime.ToNumber(a) / Runtime.ToNumber(b)),
            '%' => Num.From(Runtime.ToNumber(a) % Runtime.ToNumber(b)),
            '&' => Num.From(Runtime.ToInt32(a) & Runtime.ToInt32(b)),
            '|' => Num.From(Runtime.ToInt32(a) | Runtime.ToInt32(b)),
            '<' => Num.From(Runtime.ToInt32(a) << Runtime.ToInt32(b)),
            _ => Num.From(Runtime.ToInt32(a) >> Runtime.ToInt32(b)),
        };
        if (!Num.IsSmi(result)) fb.Kind |= Kind.NotSmiResult;
        return result;
    }
}
