// V8Sharp only: where the machine code of the methods the tiers emit as IL
// comes from. V8 generates machine code itself.
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace V8Sharp.Codegen;

/// <summary>Compiles emitted methods, by default with the runtime's JIT.</summary>
public static class EmittedCode
{
    /// <summary>
    /// An embedder's JIT for the emitted methods: called on the thread that
    /// compiles, with a <see cref="DynamicMethod"/> or a method of a created type,
    /// it leaves the method with machine code (or does nothing, and the
    /// runtime's JIT compiles it at the first call). Set before the first isolate.
    /// </summary>
    public static Action<MethodBase>? Compiler { get; set; }

    /// <summary>Compiles <paramref name="method"/> now, on this thread.</summary>
    internal static void Prepare(MethodInfo method)
    {
        if (Compiler is { } compiler) compiler(method);
        else RuntimeHelpers.PrepareMethod(method.MethodHandle);
    }

    /// <summary>Offers a finished method that the runtime's JIT would compile at its first call.</summary>
    internal static void Offer(MethodInfo method) => Compiler?.Invoke(method);
}
