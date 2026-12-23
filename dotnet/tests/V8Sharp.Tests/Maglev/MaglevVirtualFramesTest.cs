// Virtual inlined frames (MaglevCodeGenerator, "Virtual inlined frames"; V8's
// OptimizedJSFrame::Summarize) and function context specialization
// (MaglevGraphBuilder::TrySpecializeLoadContextSlotToFunctionContext).
namespace V8Sharp.Tests.Maglev;

public class MaglevVirtualFramesTest
{
    /// <summary>
    /// Stack traces, function.arguments and .caller, exceptions, lazy deopts,
    /// language modes, contexts and recursion through functions inlined without
    /// frame records, entered from other code (their direct entry).
    /// </summary>
    [Fact]
    public void InlinedFramesAreSeenByStackWalksAndDeopts()
    {
        const string source = """
            function call_outer(a, b) { return outer(a, b); }
            function call_strictOuter(a, b) { return strictOuter(a, b); }
            function call_sloppyOuter(a, b) { return sloppyOuter(a, b); }
            function call_ctxOuter(a, b) { return ctxOuter(a, b); }
            function call_rec(a, b) { return rec(a, b); }
            // Virtual inlined frames: stack walks, arguments, lazy/eager deopts, contexts.
            var pad='';
            function via(f, a, b) { return f(a, b); }
            function viaBig(f, a, b) { var r = via(f, a, b); return r; }
            function opt(f, warm) { %PrepareFunctionForOptimization(f); warm(); warm(); %OptimizeMaglevOnNextCall(f); }
            [call_outer, call_strictOuter, call_sloppyOuter, call_ctxOuter, call_rec].forEach(f => {  });
            var mode = 0, log = [];
            function leaf(x) {
              if (mode === 1) log.push(new Error('e').stack.split('\n').slice(1, 6).map(s => s.trim().replace(/^.*?(\w+ \()?[^( ]*?(:\d+:\d+)\)?$/, '$1$2')).join(' < '));
              if (mode === 2) log.push(JSON.stringify([].slice.call(mid.arguments || [])), JSON.stringify([].slice.call(low.arguments || [])), String(leaf.caller && leaf.caller.name));
              if (mode === 3) throw new Error('boom' + x);
              if (mode === 4) { %DeoptimizeFunction(outer); }
              if (mode === 5) { log.push(low.caller && low.caller.name); return 1.5; }
              return x + 1;
            }
            %NeverOptimizeFunction(leaf);
            function low(a, b) { var t = leaf(a); return t + b; }
            function mid(a, b, c) { var u = low(a, 2); var v = low(b, 3); return u * v + (c === undefined ? 0 : c); }
            function Ctor(a) { this.v = low(a, 1); }
            function outer(p, q) { var s = 0; for (var i = 0; i < 2; i++) s += mid(p + i, q); s += new Ctor(p).v; return s + low(q, 9); }
            [low, mid, Ctor].forEach(f => %PrepareFunctionForOptimization(f));
            opt(outer, () => call_outer(1, 2));
            log.push(outer(1, 2));
            for (mode of [1, 2, 3, 0, 4, 0, 5, 0]) {
              try { log.push(mode + ':' + call_outer(3, 4)); } catch (e) { log.push(e.message + ' ' + e.stack.split('\n').slice(1, 6).map(s => s.trim().replace(/^.*?(\w+ \()?[^( ]*?(:\d+:\d+)\)?$/, '$1$2')).join(' < ')); }
              if (mode === 0) { %PrepareFunctionForOptimization(outer); call_outer(1, 2); %OptimizeMaglevOnNextCall(outer); call_outer(1, 2); }
            }
            // Sloppy code inlined in strict code: a failed store is silent in one, throws in the other.
            var frozen = Object.freeze({ x: 1 });
            function sloppySet(o, k) { o[k] = 2; return leaf(1); }
            function strictSet(o, k) { 'use strict'; o[k] = 2; return leaf(1); }
            function strictOuter(o, k) { 'use strict'; return sloppySet(o, k); }
            function sloppyOuter(o, k) { return strictSet(o, k); }
            [sloppySet, strictSet].forEach(f => %PrepareFunctionForOptimization(f));
            var ok = { x: 1 };
            opt(strictOuter, () => call_strictOuter(ok, 'x')); opt(sloppyOuter, () => call_sloppyOuter(ok, 'x'));
            call_strictOuter(ok, 'x'); call_sloppyOuter(ok, 'x');
            for (var f of [strictOuter, sloppyOuter]) { try { log.push(f.name + ' ' + globalThis['call_'+f.name](frozen, 'x')); } catch (e) { log.push(f.name + ' ' + e.message); } }
            // Block contexts in inlined code, then a closure of the caller.
            function blocks(n) { var fs = []; for (let i = 0; i < n; i++) { fs.push(() => i); leaf(i); } return fs[n - 1](); }
            function ctxOuter(n) { let z = n; var g = () => z; var r = blocks(n); return r * 100 + g(); }
            %PrepareFunctionForOptimization(blocks); opt(ctxOuter, () => call_ctxOuter(3)); log.push(ctxOuter(4), call_ctxOuter(5));
            // Recursion through an optimized function; a getter; an inner function thrown through.
            function rec(n) { return n === 0 ? new Error().stack.split('\n').length : wrap(n); }
            function wrap(n) { return call_rec(n - 1); }
            %PrepareFunctionForOptimization(wrap); opt(rec, () => call_rec(3)); log.push(rec(3), call_rec(20));

            log.join('\n');
            """;
        string expected = MaglevCompilerTest.Run("--no-maglev", source);
        Assert.Contains("boom3", expected);
        // The IL backend's frames; the native backend has its own.
        Assert.Equal(expected, MaglevCompilerTest.Run("--maglev --no-maglev-native", source));
        Assert.Equal(expected, MaglevCompilerTest.Run("--maglev", source));
    }

    /// <summary>
    /// Context slots of the only closure of a function are constants until they
    /// are assigned, or a second closure is created; the hole still throws.
    /// </summary>
    [Fact]
    public void SpecializedContextSlots() => MaglevCompilerTest.AssertSameWhenOptimized("""
            var out = [];
            var m = (function () { function helper(x) { return x + 1; } const K = { a: 5 }; let n = 0; var v = 1;
              function hot(i) { n = n + K.a; return helper(i) + v; }
              return { hot, get: () => n, setV: (x) => { v = x; } }; })();
            function mk(k) { function add(x) { return x + k; } return function f(x) { return add(x); }; }
            for (var i = 0; i < 10; i++) m.hot(i); 
            out.push(m.hot(1), m.get()); m.setV(10); out.push(m.hot(1), m.get());
            var a = mk(1); %PrepareFunctionForOptimization(a); a(1); a(2); %OptimizeFunctionOnNextCall(a); out.push(a(1));
            var b = mk(100); out.push(b(1), a(1)); %PrepareFunctionForOptimization(b); b(1); %OptimizeFunctionOnNextCall(b); out.push(b(1), a(1), b("s"), a("t"));
            function t() { try { return hole(); } catch (e) { return e.name; } function hole() { return z; } let z = 3; }
            out.push(t());
            out.join();
            """);
}
