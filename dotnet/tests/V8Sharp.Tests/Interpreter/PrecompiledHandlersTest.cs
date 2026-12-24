// V8Sharp only: every handler the dispatch loop can call is in the list that
// puts it in a precompiled image (InterpreterPrecompilation.cs).
using System.Reflection;

using V8Sharp.Interpreter;

namespace V8Sharp.Tests.Interpreter;

public class PrecompiledHandlersTest
{
    [Fact]
    public void ListsEveryHandlerPerScale()
    {
        // GetNamedPropertyNormal is reached from a listed handler, the loop itself
        // is AggressiveOptimization, and the last two are tiny and inlined.
        string[] notListed = ["Loop", "GetNamedPropertyNormal", "Scale", "Reg", "PrecompiledHandlers", "RunOne"];
        string[] expected = [.. typeof(InterpreterExecution)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.IsGenericMethodDefinition && !notListed.Contains(m.Name)).Select(m => m.Name).Order(StringComparer.Ordinal)];
        foreach (Type scale in (Type[])[typeof(SingleScale), typeof(DoubleScale), typeof(QuadrupleScale)])
        {
            Assert.Equal(expected, InterpreterExecution.PrecompiledHandlers().Select(d => d.Method)
                .Where(m => m.IsGenericMethod && m.DeclaringType == typeof(InterpreterExecution) && m.GetGenericArguments()[0] == scale)
                .Select(m => m.Name).Order(StringComparer.Ordinal));
        }
    }
}
