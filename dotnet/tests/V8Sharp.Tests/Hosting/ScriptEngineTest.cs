// The host API (src/V8Sharp/Hosting). Uses nothing else of the engine, as a host would.
using V8Sharp.Hosting;

namespace V8Sharp.Tests.Hosting;

public class ScriptEngineTest
{
    [Fact]
    public void ValuesGoBothWays()
    {
        using var engine = new ScriptEngine();
        ScriptContext c = engine.Context;
        Assert.Equal(3, engine.Evaluate("1 + 2").AsNumber());
        Assert.Equal("a\u00e9\ud83d\ude00", engine.Evaluate("'a\\u00e9\\u{1f600}'").AsString());
        Assert.True(engine.Evaluate("true").AsBoolean());
        Assert.Equal(ScriptValueKind.Undefined, engine.Evaluate("").Kind);
        Assert.Equal(ScriptValueKind.Null, c.Value(null).Kind);
        Assert.Equal(ScriptValueKind.BigInt, engine.Evaluate("10n").Kind);
        Assert.Equal(ScriptValueKind.Symbol, engine.Evaluate("Symbol('x')").Kind);
        Assert.Equal("Symbol(x)", engine.Evaluate("Symbol('x')").ToString());
        Assert.Equal(ScriptValueKind.Function, engine.Evaluate("(class {})").Kind);
        Assert.Equal(ScriptValueKind.Array, c.CreateArray(1, "b", null).Kind);
        Assert.Equal("[object Object]", c.CreateObject().ToString());
        c.Global["host"] = c.CreateArray(1, 2.5, "s", true, null, c.Undefined, 7L);
        Assert.Equal("""[1,2.5,"s",true,null,null,7]""", engine.Evaluate("JSON.stringify(host)").AsString());
        Assert.Throws<InvalidCastException>(() => engine.Evaluate("'1'").AsNumber());
        Assert.Equal(1, engine.Evaluate("'1'").ToNumber());
        Assert.Throws<ArgumentException>(() => c.Value(new object()));
    }

    [Fact]
    public void Objects()
    {
        using var engine = new ScriptEngine();
        ScriptValue o = engine.Context.ParseJson("""{"a": 1, "b": {"c": [10, 20]}, "5": "five"}""");
        Assert.Equal(["5", "a", "b"], o.Keys());
        Assert.Equal(20, o.Get("b").Get("c").Get(1).AsNumber());
        Assert.Equal("five", o.Get(5).AsString());
        Assert.True(o.Get("missing").IsUndefined);
        o["a"] = "changed";
        o.Set(6, 66);
        Assert.Equal("changed", o.Get("a").AsString());
        Assert.Equal(66, o.Get("6").AsNumber());
        Assert.True(o.Has("toString"));
        Assert.True(o.Delete("a"));
        Assert.False(o.Has("a"));
        ScriptValue frozen = engine.Evaluate("Object.freeze({ x: 1 })");
        Assert.Equal("Cannot assign to read only property 'x' of object '#<Object>'",
            Assert.Throws<ScriptException>(() => frozen.Set("x", 2)).Value.Get("message").AsString());
        Assert.Throws<InvalidCastException>(() => engine.Evaluate("1").Keys());
    }

    [Fact]
    public void FunctionsGoBothWays()
    {
        using var engine = new ScriptEngine();
        ScriptContext c = engine.Context;
        c.Global["add"] = c.CreateFunction("add", (_, a) => a[0].AsNumber() + a[1].AsNumber());
        Assert.Equal(5, engine.Evaluate("add(2, 3)").AsNumber());
        ScriptValue twice = engine.Evaluate("(f, x) => f(f(x))");
        Assert.Equal(16, twice.Invoke(c.CreateFunction("square", (_, a) => a[0].AsNumber() * a[0].AsNumber()), 2).AsNumber());
        Assert.Equal("b,a", engine.Evaluate("['a', 'b']").InvokeMethod("reverse").ToString());
        Assert.Equal(3, engine.Evaluate("(class { constructor(x) { this.x = x; } })").Construct(3).Get("x").AsNumber());
        ScriptValue o = engine.Evaluate("({ name: 'o' })");
        o["who"] = c.CreateFunction("who", (receiver, _) => receiver.Get("name"));
        Assert.Equal("o", o.InvokeMethod("who").AsString());
    }

    [Fact]
    public void Exceptions()
    {
        using var engine = new ScriptEngine();
        ScriptContext c = engine.Context;
        var e = Assert.Throws<ScriptException>(() => engine.Evaluate("var a = 1;\n  null.x;", "file.js"));
        Assert.Equal("Uncaught TypeError: Cannot read properties of null (reading 'x')", e.Message);
        Assert.Equal(("file.js", 2, 8), (e.ScriptName, e.Line, e.Column));
        Assert.Contains("at file.js:2:8", e.ScriptStack);
        Assert.Equal("Uncaught SyntaxError: Unexpected token ')'", Assert.Throws<ScriptException>(() => engine.Evaluate(")")).Message);
        Assert.Equal(5, Assert.Throws<ScriptException>(() => engine.Evaluate("throw 5")).Value.AsNumber());
        // A host function's exception is an Error to the script, and the original to the host.
        c.Global["fail"] = c.CreateFunction("fail", (_, _) => throw new FormatException("bad format"));
        Assert.Equal("Error: bad format", engine.Evaluate("try { fail(); } catch (e) { String(e) }").AsString());
        Assert.IsType<FormatException>(Assert.Throws<ScriptException>(() => engine.Evaluate("fail()")).InnerException);
        Assert.Null(Assert.Throws<ScriptException>(() => engine.Evaluate("throw new Error")).InnerException);
        // A script's exception keeps its value through the host.
        c.Global["run"] = c.CreateFunction("run", (_, a) => a[0].Invoke());
        Assert.True(engine.Evaluate("var x = {}; try { run(() => { throw x; }); } catch (e) { e === x }").AsBoolean());
    }

    [Fact]
    public void PromisesRunWhenTheOutermostCallReturns()
    {
        using var engine = new ScriptEngine();
        ScriptContext c = engine.Context;
        ScriptValue resolve = c.Undefined;
        c.Global["save"] = c.CreateFunction("save", (_, a) => { resolve = a[0]; return null; });
        ScriptValue promise = engine.Evaluate("new Promise(r => save(r)).then(x => x + 1)");
        Assert.False(promise.TryGetPromiseResult(out _, out _));
        resolve.Invoke(41);
        Assert.True(promise.TryGetPromiseResult(out ScriptValue? result, out bool rejected));
        Assert.Equal((42.0, false), (result!.AsNumber(), rejected));
        Assert.True(engine.Evaluate("(async () => { throw 'no'; })()").TryGetPromiseResult(out result, out rejected));
        Assert.Equal(("no", true), (result!.AsString(), rejected));
        var uncaught = new List<string>();
        engine.UncaughtException += e => uncaught.Add(e.Message);
        c.Global["queueMicrotask"] = c.CreateFunction("queueMicrotask", (_, a) => { c.QueueMicrotask(a[0]); return c.Undefined; });
        engine.Evaluate("queueMicrotask(() => { throw new Error('late'); }); 1");
        Assert.Equal(["Uncaught Error: late"], uncaught);
    }

    [Fact]
    public void Bytes()
    {
        using var engine = new ScriptEngine();
        engine.Context.Global["b"] = engine.Context.CreateArrayBuffer([1, 2, 3, 4, 5]);
        Assert.Equal(15, engine.Evaluate("new Uint8Array(b).reduce((x, y) => x + y)").AsNumber());
        Assert.Equal([1, 2, 3, 4, 5], engine.Evaluate("b").AsBytes());
        Assert.Equal([2, 3], engine.Evaluate("new Uint8Array(b, 1, 2)").AsBytes());
        Assert.Equal([4, 5], engine.Evaluate("new DataView(b, 3)").AsBytes());
        Assert.Throws<InvalidCastException>(() => engine.Evaluate("[1]").AsBytes());
    }

    [Fact]
    public void TerminateStopsAScriptAndTheEngineGoesOn()
    {
        using var engine = new ScriptEngine();
        using var timer = new Timer(_ => engine.Terminate(), null, 200, Timeout.Infinite);
        Assert.Throws<ScriptTerminatedException>(() => engine.Evaluate("for (;;) { try { for (;;); } catch {} }"));
        Assert.Equal(2, engine.Evaluate("1 + 1").AsNumber());
    }

    [Fact]
    public void ContextsAreApart()
    {
        using var engine = new ScriptEngine();
        ScriptContext second = engine.CreateContext();
        engine.Evaluate("var a = 1;");
        Assert.Equal("undefined", second.Evaluate("typeof a").AsString());
        ScriptValue o = engine.Evaluate("({ x: 1 })");
        second.Global["o"] = o;
        Assert.Equal(1, second.Evaluate("o.x").AsNumber());
        Assert.False(second.Evaluate("o instanceof Object").AsBoolean());
        Assert.True(second.Evaluate("o").Equals(o));
        using var other = new ScriptEngine();
        Assert.Throws<ArgumentException>(() => other.Context.Global["o"] = o);
    }

    [Fact]
    public void HandlesKeepTheirValuesAlive()
    {
        using var engine = new ScriptEngine();
        var handles = new List<ScriptValue>();
        ScriptValue make = engine.Evaluate("(i) => ({ i, text: 'number ' + i, list: [i, i + 1] })");
        for (int i = 0; i < 2000; i++)
        {
            handles.Add(make.Invoke(i));
            if (i % 500 == 0) engine.CollectGarbage();
        }
        engine.Evaluate("for (var i = 0, a = []; i < 300000; i++) a[i % 1000] = { i };");
        engine.CollectGarbage();
        for (int i = 0; i < handles.Count; i++)
        {
            Assert.Equal("number " + i, handles[i].Get("text").AsString());
            Assert.Equal(i + 1, handles[i].Get("list").Get(1).AsNumber());
        }
        // Equal handles find each other in a hash table.
        var set = new HashSet<ScriptValue>(handles);
        engine.Context.Global["last"] = handles[^1];
        Assert.Contains(engine.Evaluate("last"), set);
        Assert.DoesNotContain(engine.Evaluate("({})"), set);
    }

    [Fact]
    public void SeveralThreadsShareAnEngine()
    {
        using var engine = new ScriptEngine();
        engine.Evaluate("var n = 0; function add() { for (var i = 0; i < 100; i++) n++; return [n]; }");
        ScriptValue add = engine.Evaluate("add");
        Parallel.For(0, 200, _ => { add.Invoke(); });
        Assert.Equal(20000, engine.Evaluate("n").AsNumber());
    }

    [Fact]
    public void SeveralEnginesRunAtOnce() => Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 4 }, k =>
    {
        using var engine = new ScriptEngine("--stack-size=500");
        Assert.Equal(k * 1000, engine.Evaluate($"for (var s = 0, i = 0; i < 1000; i++) s += ({{ v: {k} }}).v; s").AsNumber());
        Assert.StartsWith("Uncaught RangeError", Assert.Throws<ScriptException>(() => engine.Evaluate("(function f() { f(); })()")).Message);
    });

    [Fact]
    public void AfterDispose()
    {
        var engine = new ScriptEngine();
        ScriptValue o = engine.Evaluate("({})");
        ScriptContext c = engine.Context;
        Assert.Throws<InvalidOperationException>(() =>
        {
            c.Global["f"] = c.CreateFunction("f", (_, _) => { engine.Dispose(); return null; });
            try { engine.Evaluate("f()"); } catch (ScriptException e) when (e.InnerException is not null) { throw e.InnerException; }
        });
        engine.Dispose();
        engine.Dispose();
        engine.Terminate();
        Assert.Throws<ObjectDisposedException>(() => engine.Evaluate("1"));
        Assert.Throws<ObjectDisposedException>(() => o.Get("x"));
    }

    [Fact]
    public void UnknownFlag() => Assert.ThrowsAny<ArgumentException>(() => new ScriptEngine("--no-such-flag"));
}
