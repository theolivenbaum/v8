// Port of the String, Array, RegExp and Function.prototype.call parts of
// MaglevGraphBuilder::TryReduceBuiltin and MaglevReducer::TryReduceBuiltin
// (src/maglev/maglev-graph-builder.cc, maglev-reducer-inl.h).
//
// Deviation: V8 builds the clamping of positions, the bounds checks and the
// map checks as nodes. Here one helper call does them (MaglevReducedBuiltins):
// the helpers do not deoptimize for an index out of bounds or an array
// without fast elements, they handle it.
using System.Reflection;
using V8Sharp.Objects;

namespace V8Sharp.Maglev;

public sealed partial class MaglevGraphBuilder
{
    static readonly MethodInfo[] s_callFunctionCall =
    [
        typeof(MaglevCalls).GetMethod(nameof(MaglevCalls.CallFunctionCall0))!,
        typeof(MaglevCalls).GetMethod(nameof(MaglevCalls.CallFunctionCall1))!,
        typeof(MaglevCalls).GetMethod(nameof(MaglevCalls.CallFunctionCall2))!,
        typeof(MaglevCalls).GetMethod(nameof(MaglevCalls.CallFunctionCall3))!,
        typeof(MaglevCalls).GetMethod(nameof(MaglevCalls.CallFunctionCall4))!,
    ];

    /// <summary>
    /// Function.prototype.call with a receiver that is not known to be a
    /// function: the helper tests it (V8's ReduceCall builds a generic Call
    /// node) and leaves the TypeError to the builtin.
    /// </summary>
    ValueNode? BuildFunctionPrototypeCall(JSFunction call, ValueNode function, ValueNode receiver, ValueNode[] args)
    {
        if (args.Length >= s_callFunctionCall.Length) return null;
        MethodInfo method = s_callFunctionCall[args.Length];
        var builtinArgs = new BuiltinArg[4 + args.Length];
        builtinArgs[0] = BuiltinArg.Isolate;
        for (int i = 1; i < builtinArgs.Length; i++) builtinArgs[i] = BuiltinArg.In(i - 1);
        return BuildCallBuiltin(method, method.Name, [GetConstant(call), function, receiver, .. args], builtinArgs, [],
            OpProperties.kGenericCall)!;
    }

    static bool IsUndefinedConstant(ValueNode node) => node.Opcode == Opcode.RootConstant && node.ConstantValue().IsUndefined;

    /// <summary>A String.prototype position argument as int32, <paramref name="defaultValue"/> when absent or undefined.</summary>
    ValueNode GetPosition(ValueNode[] args, int index, int defaultValue) =>
        args.Length <= index || IsUndefinedConstant(args[index]) ? GetInt32Constant(defaultValue) : GetInt32(args[index]);

    /// <summary>TryReduceStringPrototypeSlice.</summary>
    ValueNode? TryReduceStringPrototypeSlice(ValueNode receiver, ValueNode[] args)
    {
        if (receiver.Representation != ValueRepresentation.kTagged) return null;
        BuildCheckString(receiver);
        // int.MaxValue (V8: String::kMaxLength) is clamped to the length.
        return CallReduced("StringSlice", [receiver, GetPosition(args, 0, 0), GetPosition(args, 1, int.MaxValue)], NodeType.kString);
    }

    /// <summary>TryReduceStringPrototypeSubstring.</summary>
    ValueNode? TryReduceStringPrototypeSubstring(ValueNode receiver, ValueNode[] args)
    {
        if (args.Length is not (1 or 2) || receiver.Representation != ValueRepresentation.kTagged) return null;
        BuildCheckString(receiver);
        return CallReduced("StringSubstring", [receiver, GetPosition(args, 0, 0), GetPosition(args, 1, int.MaxValue)], NodeType.kString);
    }

    /// <summary>TryReduceStringPrototypeCharAt.</summary>
    ValueNode? TryReduceStringPrototypeCharAt(ValueNode receiver, ValueNode[] args)
    {
        if (receiver.Representation != ValueRepresentation.kTagged) return null;
        // Index is the undefined object. ToIntegerOrInfinity(undefined) = 0.
        ValueNode index = args.Length == 0 || IsUndefinedConstant(args[0]) ? GetInt32Constant(0) : GetInt32ElementIndex(args[0]);
        BuildCheckString(receiver);
        return CallReduced("StringCharAt", [receiver, index], NodeType.kString);
    }

    /// <summary>TryReduceStringPrototypeIndexOfIncludes.</summary>
    ValueNode? TryReduceStringPrototypeIndexOfIncludes(ValueNode receiver, ValueNode[] args, bool isIncludes)
    {
        // (No search string: "undefined"; not worth a reduction here.)
        if (args.Length == 0 || receiver.Representation != ValueRepresentation.kTagged ||
            args[0].Representation != ValueRepresentation.kTagged)
        {
            return null;
        }
        BuildCheckString(receiver);
        BuildCheckString(args[0]);
        return CallReduced(isIncludes ? "StringIncludes" : "StringIndexOf", [receiver, args[0], GetPosition(args, 1, 0)],
            isIncludes ? NodeType.kBoolean : NodeType.kSmi);
    }

    /// <summary>TryReduceArrayIsArray.</summary>
    ValueNode? TryReduceArrayIsArray(ValueNode[] args)
    {
        if (args.Length == 0) return GetBooleanConstant(false);
        ValueNode node = args[0];
        if (node.Representation != ValueRepresentation.kTagged) return GetBooleanConstant(false);
        if (CheckType(node, NodeType.kJSArray)) return GetBooleanConstant(true);
        // ObjectIsArray: a revoked proxy throws.
        return CallReduced("ObjectIsArray", [node], NodeType.kBoolean, OpProperties.kCanThrow | OpProperties.kNotIdempotent);
    }

    /// <summary>
    /// The builtins whose helper tests the receiver itself and calls
    /// <paramref name="target"/> when its fast path does not apply:
    /// TryReduceArrayIndexOf, TryReduceArrayIncludes, TryReduceRegExpPrototypeTest.
    /// </summary>
    ValueNode? CallWithFastPath(string name, JSFunction target, ValueNode receiver, ValueNode[] args, NodeType type)
    {
        if (args.Length != 1 || receiver.Representation != ValueRepresentation.kTagged) return null;
        return CallReduced(name, [GetConstant(target), receiver, args[0]], type, OpProperties.kGenericCall);
    }

    /// <summary>
    /// The same for builtins with <paramref name="count"/> arguments. V8 reduces
    /// these to nodes of their own (TryReduceArrayIteratorPrototypeNext, TryReduceMapPrototypeGet ...);
    /// here the helper has the builtin's fast path and no frame or arguments to build.
    /// </summary>
    ValueNode? CallWithFastPathOn(string name, JSFunction target, ValueNode receiver, ValueNode[] args, int count)
    {
        if (args.Length != count || receiver.Representation != ValueRepresentation.kTagged) return null;
        return CallReduced(name, [GetConstant(target), receiver, .. args], NodeType.kUnknown, OpProperties.kGenericCall);
    }

    static readonly Dictionary<string, MethodInfo> s_reducedBuiltins = LoadBuiltins(typeof(MaglevReducedBuiltins));

    ValueNode CallReduced(string name, ValueNode[] inputs, NodeType type, OpProperties properties = OpProperties.kNone)
    {
        var args = new BuiltinArg[inputs.Length + 1];
        args[0] = BuiltinArg.Isolate;
        for (int i = 0; i < inputs.Length; i++) args[i + 1] = BuiltinArg.In(i);
        ValueNode result = BuildCallBuiltin(s_reducedBuiltins[name], name, inputs, args, null, properties)!;
        if (type != NodeType.kUnknown) result.Type = type;
        return result;
    }
}
