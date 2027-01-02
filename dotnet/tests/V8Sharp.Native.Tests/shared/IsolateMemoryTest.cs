using System.Runtime.CompilerServices;
using V8Sharp.Codegen;
using V8Sharp.Objects;

namespace V8Sharp.Tests;

/// <summary>What isolates leave behind when they are disposed of.</summary>
public class IsolateMemoryTest
{
    const string kSource = """
        class P { constructor(x) { this.x = x; } get twice() { return 2 * this.x; } }
        const r = /a(b+)c/; let n = 0; const m = new Map, w = new WeakMap;
        for (let i = 0; i < 20000; i++) { const p = new P(i); n += p.twice; if (r.test('xabbc' + i)) n++; if (i % 100 === 0) { m.set(i, p); w.set(p, () => p); } }
        const big = Array.from({ length: 50000 }, (_, i) => ({ i }));
        """;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void RunOne()
    {
        Isolate isolate = Isolate.New();
        using (isolate.Enter()) Compiler.CompileAndRun(isolate, kSource);
        isolate.Deinit();
    }

    static long Live()
    {
        for (int i = 0; i < 4; i++) { Ref.CollectAll(); GC.Collect(); GC.WaitForPendingFinalizers(); }
        return Ref.LiveBytes;
    }

    [Fact]
    public void DisposedIsolatesLeaveNothing()
    {
        for (int i = 0; i < 5; i++) RunOne();
        long before = Live(), code = ExecutableMemory.BytesUsed;
        for (int i = 0; i < 30; i++) RunOne();
        long after = Live();
        // (A word on the stack that looks like a reference can keep a whole isolate's objects: 5 MB. All 30 would be 150 MB.)
        Assert.True(after - before < 24 << 20, $"{before >> 10} KB, and {after >> 10} KB after 30 more isolates");
        Assert.Equal(code, ExecutableMemory.BytesUsed);
    }
}
