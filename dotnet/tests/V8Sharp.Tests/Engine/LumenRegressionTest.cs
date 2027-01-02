// Differences from V8 found by running the JavaScript of lumen's tests
// (tests/V8Sharp.Lumen.Tests) and generated programs. The expected strings are V8's.
using V8Sharp.Codegen;

namespace V8Sharp.Tests.Engine;

public class LumenRegressionTest : TestWithContext
{
    static string Run(string source, string flags = "") => Maglev.MaglevCompilerTest.Run(flags, source);

    // ElementsAccessor::IndexOfValue: the search value was sign-extended, the elements are not.
    [Fact]
    public void TypedArraySearchFindsNegativeAndLargeIntegers() => Assert.Equal("1,1,true;1,1,true;1,1,true;1,1,true;-1,-1,false", Run("""
        [[Int8Array, -128], [Int16Array, -2], [Int32Array, -2147483648], [Uint32Array, 4294967295], [Uint8Array, -1]]
          .map(([T, v]) => { var a = new T([0, v]); return [a.indexOf(v), a.lastIndexOf(v), a.includes(v)]; }).join(';')
        """));

    // PreParser had no RegExp syntax validator: the error came when the function first ran.
    [Fact]
    public void InvalidRegExpLiteralInLazyFunctionIsAnEarlyError() => Assert.Equal(
        "SyntaxError: Invalid regular expression: /(/: Unterminated group",
        Run("try { (0, eval)('function never() { return /(/; }'); 'no error' } catch (e) { String(e) }"));

    // builtins/proxy-set-prototype-of.tq names the property, although there is none.
    [Fact]
    public void ObjectSetPrototypeOfProxyWithFalsishTrap() => Assert.Equal(
        "'setPrototypeOf' on proxy: trap returned falsish for property 'undefined'|false",
        Run("""
            var p = new Proxy({}, {setPrototypeOf() { return false; }}), m;
            try { Object.setPrototypeOf(p, null); } catch (e) { m = e.message; }
            m + '|' + Reflect.setPrototypeOf(p, null)
            """));

    // NonPrimitiveToPrimitive (Torque) calls the method; JSReceiver::ToPrimitive (C++) checks it first.
    [Fact]
    public void ToPrimitiveThatIsNotCallable() => Assert.Equal(
        "number 1 is not a function|number 1 is not a function|'1' returned for property 'Symbol(Symbol.toPrimitive)' of object '#<Object>' is not a function",
        Run("""
            var o = {[Symbol.toPrimitive]: 1};
            [() => o + 1, () => `${o}`, () => parseInt(o)].map(f => { try { return f(); } catch (e) { return e.message; } }).join('|')
            """));

    // Maglev code is shared by the closures of a feedback cell: a deoptimized frame
    // belongs to the closure that was called, not to the one that was compiled.
    [Fact]
    public void DeoptimizedFrameKeepsItsClosure() => Maglev.MaglevCompilerTest.AssertSameWhenOptimized("""
        (function() {
          function make(tag) {
            function f(h) { var v = h.value; return [v, arguments.callee.tag, tag].join(); }
            f.tag = tag;
            return f;
          }
          var first = make('first'), out = [];
          for (var i = 0; i < 1000; i++) first({value: 1});
          var next = make('next'), h = {pad: 0};
          Object.defineProperty(h, 'value', {get: function g() { return g.caller.tag; }});
          for (var i = 0; i < 20; i++) out.push(next(h));
          return out.join('|');
        })()
        """);

    // The static fields holding the constants of Maglev's IL code outlive the isolate.
    [Fact]
    public void DisposedIsolateWithMaglevCodeIsCollected()
    {
        WeakReference isolate = RunAndDispose();
        for (int i = 0; i < 10 && isolate.IsAlive; i++)
        {
#if V8SHARP_NATIVE_HEAP
            Ref.CollectAll();
#endif
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(isolate.IsAlive);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static WeakReference RunAndDispose()
    {
        var flags = new FlagList();
        flags.SetFlagsFromString("--no-concurrent-recompilation --invocation-count-for-maglev=4");
        Isolate isolate = Isolate.New(flags);
        using (isolate.Enter()) Compiler.CompileAndRun(isolate, "var o = {x: 1}; function f(a) { return a.x + o.x; } for (var i = 0; i < 100; i++) f(o);");
        isolate.Deinit();
        return new WeakReference(isolate);
    }
}
