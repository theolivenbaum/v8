// An interpreter for the Ignition bytecodes of the test programs. It collects
// the feedback the compiler uses and continues where compiled code exits
// (Jit.Deoptimize). It is not meant to be fast.
using V8Sharp.Interpreter;

namespace V8Sharp.NativeHeap;

static unsafe class Interpreter
{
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
        if (f.NewTarget >= 0) r[f.NewTarget] = newTarget == 0 ? Odd.Undefined : newTarget;
        uint result = Resume(f, r, 0);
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
        Insn[] code = f.Code;
        int ctx = f.Context;
        ref uint acc = ref r[f.Acc];
        while (true)
        {
            ref Insn n = ref code[pc];
            switch (n.Op)
            {
                case Bytecode.LdaUndefined: acc = Odd.Undefined; break;
                case Bytecode.LdaNull: acc = Odd.Null; break;
                case Bytecode.LdaTrue: acc = Odd.True; break;
                case Bytecode.LdaFalse: acc = Odd.False; break;
                case Bytecode.LdaTheHole: acc = Odd.Hole; break;
                case Bytecode.LdaZero: acc = 0; break;
                case Bytecode.LdaSmi: acc = (uint)n.A << 1; break;
                case Bytecode.LdaConstant: acc = f.Values[n.A]; break;
                case Bytecode.Ldar: acc = r[n.A]; break;
                case Bytecode.Star: r[n.A] = acc; break;
                case Bytecode.Mov: r[n.B] = r[n.A]; break;
                case Bytecode.LdaGlobal: acc = Runtime.LoadGlobal(f.Values[n.A]); break;
                case Bytecode.StaGlobal: Runtime.StoreGlobal(f.Values[n.A], acc); break;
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
                case Bytecode.JumpLoop: f.Budget++; pc = n.Target; continue;
                case Bytecode.JumpIfTrue or Bytecode.JumpIfTrueConstant: if (acc == Odd.True) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfFalse or Bytecode.JumpIfFalseConstant: if (acc == Odd.False) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfToBooleanTrue or Bytecode.JumpIfToBooleanTrueConstant: f.Slot(pc).AddKind(acc); if (Runtime.ToBoolean(acc)) { pc = n.Target; continue; } break;
                case Bytecode.JumpIfToBooleanFalse or Bytecode.JumpIfToBooleanFalseConstant: f.Slot(pc).AddKind(acc); if (!Runtime.ToBoolean(acc)) { pc = n.Target; continue; } break;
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
                    FunctionInfo t = Runtime.Function(r[n.A]);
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
            '&' => Num.From(Runtime.ToInt32(a) & Runtime.ToInt32(b)),
            '|' => Num.From(Runtime.ToInt32(a) | Runtime.ToInt32(b)),
            '<' => Num.From(Runtime.ToInt32(a) << Runtime.ToInt32(b)),
            _ => Num.From(Runtime.ToInt32(a) >> Runtime.ToInt32(b)),
        };
        if (!Num.IsSmi(result)) fb.Kind |= Kind.NotSmiResult;
        return result;
    }
}
