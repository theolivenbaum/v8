// The entry for a pushed interpreter frame, compiled only for functions whose
// calls need it (MaglevCode.FrameEntry, MaglevCodeGenerator.TryGenerateDirectEntryOnly).
using V8Sharp.Codegen;
using V8Sharp.Maglev;

namespace V8Sharp.Tests.Maglev;

public class MaglevFrameEntryTest
{
    const string Flags = "--allow-natives-syntax --maglev --no-maglev-native --no-sparkplug --invocation-count-for-maglev=20 " +
                         "--max-maglev-inlined-bytecode-size=0 --max-maglev-inlined-bytecode-size-small=0";

    static MaglevCode CodeOf(JSValue function) =>
        ((FeedbackVector)((JSFunction)function.Object).RawFeedbackCell.Value!).MaglevCode!;

    [Fact]
    public void FrameEntryIsCompiledWhenCallsNeedIt()
    {
        var flagList = new FlagList();
        flagList.SetFlagsFromString(Flags);
        Isolate isolate = Isolate.New(flagList);
        using (isolate.Enter())
        {
            JSValue sum = Compiler.CompileAndRun(isolate, """
                function add(a, b) { return a + b; }
                function sum() { var t = 0; for (var i = 0; i < arguments.length; i++) t = add(t, arguments[i]); return t; }
                for (var i = 0; i < 5000; i++) sum(i, 1);
                %WaitForBackgroundOptimization();
                sum
                """);
            MaglevCode direct = CodeOf(sum);
            Assert.Equal(MaglevDirectEntryKind.LazyFrame, direct.DirectEntryKind);
            Assert.Equal(MaglevCode.FrameEntryState.kDeferred, direct.FrameEntry);
            Assert.Null(direct.Entry);

            // More arguments than the direct entry takes: right in the lower tier, then in the new code.
            JSValue result = Compiler.CompileAndRun(isolate, """
                var out = [];
                for (var i = 0; i < 40; i++) out.push(sum(1, 2, 3, 4, 5, 6, 7, 8, 9, i));
                %WaitForBackgroundOptimization();
                for (var i = 0; i < 40; i++) out.push(sum(1, 2, 3, 4, 5, 6, 7, 8, 9, i));
                out.push(sum(1, 2), sum(1, 2, 3, 4, 5, 6, 7, 8, 'x', {}));
                out.every((x, i) => i >= 80 || x === 45 + i % 40) + ',' + out.slice(80)
                """);
            Assert.Equal("true,3,36x[object Object]", result.ToString());
            MaglevCode both = CodeOf(sum);
            Assert.NotSame(direct, both);
            Assert.False(direct.MarkedForDeoptimization);
            Assert.Equal(MaglevCode.FrameEntryState.kReady, both.FrameEntry);
            Assert.NotNull(both.Entry);
        }
    }
}
