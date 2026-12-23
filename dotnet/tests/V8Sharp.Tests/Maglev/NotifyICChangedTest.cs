// TieringManager::NotifyICChanged, called by IC::OnFeedbackChanged.
namespace V8Sharp.Tests.Maglev;

public class NotifyICChangedTest
{
    /// <summary>
    /// A function whose ICs keep changing is not optimized before they settle
    /// (minimum_invocations_after_ic_update); a stable one is.
    /// </summary>
    [Fact]
    public void ICChangesDelayTheTierUp()
    {
        const string source = """
            function changing(o) { return o.x; } function stable(o) { return o.x; }
            function run(f, change) {
              for (var i = 0; i < 4000; i++) {
                if (change && i % 50 === 0) %ClearFunctionFeedback(f);
                f({ x: 1 });
              }
              return (%GetOptimizationStatus(f) & 16) !== 0;
            }
            [run(stable, false), run(changing, true)].join();
            """;
        Assert.Equal("true,false", MaglevCompilerTest.Run("--maglev --no-maglev-osr --no-concurrent-recompilation", source));
    }

    /// <summary>An IC change after %OptimizeOsr does not cancel the on-stack replacement.</summary>
    [Fact]
    public void ICChangeKeepsTheOsrRequest()
    {
        const string source = """
            function late(o) { return o.y; }
            function g() {
              var optimized = false;
              for (var i = 0; i < 40; i++) {
                if (i === 5) { %OptimizeOsr(); late({ y: 1 }); g.z = i; }
                if (i > 5 && (%GetOptimizationStatus(g) & (1 << 18)) !== 0) optimized = true;
              }
              return optimized;
            }
            %PrepareFunctionForOptimization(g); String(g());
            """;
        Assert.Equal("true", MaglevCompilerTest.Run("--maglev --maglev-osr", source));
    }
}
