// The default regexp tier-up (JSRegExp.kDefaultTierUpTicks, a deviation: V8
// compiles on first use).
using V8Sharp.Tests.Maglev;

namespace V8Sharp.Tests.Objects;

public class RegExpTierUpTest
{
    // Bytecode and native code after one and after two executions. (As in V8,
    // an interpreted regexp also has code: the interpreter trampoline.)
    const string kSource = """
        function state(re) { return (%RegexpHasBytecode(re, true) ? "b" : "-") + (%RegexpHasNativeCode(re, true) ? "n" : "-"); }
        var re = /^a[bc]+d$/, result = [];
        for (var i = 0; i < 2; i++) { result.push(String(re.test("abcbd")), state(re)); }
        result.join();
        """;

    [Theory]
    [InlineData("", "true,bn,true,-n")]
    [InlineData("--regexp-tier-up-ticks=0", "true,-n,true,-n")]
    [InlineData("--regexp-jit-all", "true,-n,true,-n")]
    [InlineData("--regexp-tier-up-ticks=2", "true,bn,true,bn")]
    [InlineData("--regexp-interpret-all", "true,bn,true,bn")]
    public void CompilesOnTheSecondExecution(string flags, string expected) =>
        Assert.Equal(expected, MaglevCompilerTest.Run(flags, kSource));

    [Fact]
    public void LongSubjectsCompileAtOnce() =>
        Assert.Equal("-n", MaglevCompilerTest.Run("", """
            var re = /^a[bc]+d$/; re.test("a" + "b".repeat(2000) + "d");
            (%RegexpHasBytecode(re, true) ? "b" : "-") + (%RegexpHasNativeCode(re, true) ? "n" : "-");
            """));
}
