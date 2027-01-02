using System.Runtime.CompilerServices;

namespace V8Sharp.Tests;

static class TestRoots
{
    /// <summary>The tests have static fields with heap references.</summary>
    [ModuleInitializer]
    internal static void Register() => V8Sharp.Objects.Ref.AddRoots(typeof(TestRoots).Assembly);
}
