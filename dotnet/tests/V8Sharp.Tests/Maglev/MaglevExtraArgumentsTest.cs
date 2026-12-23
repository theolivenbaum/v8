// Calls with more arguments than the callee's formal parameters
// (MaglevFastCalls.IgnoresExtraArguments), and reads of flattened ropes.
namespace V8Sharp.Tests.Maglev;

public class MaglevExtraArgumentsTest
{
    /// <summary>Checked against V8 14.7.</summary>
    internal const string Source = """
        var log = [], count = 0;
        function show(x) { return typeof x === 'function' ? x.name : Array.isArray(x) ? '[' + x.map(show) + ']' : typeof x === 'object' && x ? '{' + Object.keys(x).map(k => k + ':' + show(x[k])) + '}' : String(x); }
        function r(f) { try { return show(f()); } catch (e) { return e.name + ': ' + e.message; } }
        function tick(x) { count++; return x; }
        var callees = {
          strict0() { 'use strict'; return typeof this; },
          strict1: function strict1(a) { 'use strict'; return a; },
          sloppy1: function sloppy1(a) { return sloppy1.arguments.length + ':' + sloppy1.arguments[3]; },
          nested: function nested(a) { return (function inner() { return nested.arguments.length; })(1, 2, 3); },
          strictArgs: function (a) { 'use strict'; return arguments.length + ':' + arguments[4]; },
          rest: function (a, ...b) { return b; },
          arrow: (a, b) => a + b,
          deopt: function (a, b) { 'use strict'; return a.x + b; },
          throws: function (a) { 'use strict'; if (a > 1) throw new Error('t' + a); return a; },
          write: function (a, b) { 'use strict'; a = b; b = 0; return [a, b]; },
          many: function (a, b, c, d, e, f, g, h) { 'use strict'; return [a, h]; },
        };
        class K { constructor(a) { this.a = a; this.t = new.target === K; } }
        function Ctor(a) { 'use strict'; this.a = a; this.n = new.target === Ctor; }
        callees.legacy = function (o) { 'use strict'; return callees.legacy.arguments; };
        var sites = {
          known1(f, v) { return f(v, tick(2)); },
          known4(f, v) { return f(v, tick(2), tick(3), tick(4)); },
          known8(f, v) { return f(v, tick(2), 3, 4, 5, 6, 7, tick(8), 9); },
          method(f, v) { return { f }.f(v, 2, 3, 4, 5); },
          viaCall(f, v) { return f.call('s', v, 2, 3, 4); },
          viaApply(f, v) { return f.apply(null, [v, 2, 3, 4, 5]); },
          spread(f, v) { return f(...[v, 2, 3], 4); },
        };
        for (var s in sites) for (var c in callees) {
          var site = eval('(' + sites[s].toString().replace(/^\w+/, 'function') + ')'), f = callees[c], v = c === 'deopt' ? { x: 1 } : 1;
          for (var g of [site, f]) %PrepareFunctionForOptimization(g);
          for (var i = 0; i < 40; i++) r(() => site(f, v));
          %OptimizeMaglevOnNextCall(f); r(() => site(f, v)); %OptimizeMaglevOnNextCall(site);
          log.push(s + ' ' + c + ' ' + r(() => site(f, v)) + ' ' + r(() => site(f, c === 'deopt' ? { y: 0, x: 'late' } : 2)) + ' ' + r(() => site(f, v)));
        }
        // Megamorphic sites (the generic call).
        function any(f, a, b, c, d, e) { return f(a, b, c, d, e); }
        %PrepareFunctionForOptimization(any);
        for (var i = 0; i < 60; i++) for (var c in callees) r(() => any(callees[c], 1, 2, 3, 4, 5));
        %OptimizeMaglevOnNextCall(any);
        for (var c in callees) log.push('any ' + c + ' ' + r(() => any(callees[c], 1, 2, 3, 4, 5)));
        function make(C) { return new C(tick(1), tick(2), 3); }
        for (var C of [K, Ctor]) { %PrepareFunctionForOptimization(make); for (var i = 0; i < 60; i++) make(C); %OptimizeMaglevOnNextCall(make); log.push(show(make(C))); }
        log.push(count, [3, 1, 2].map(callees.strict1).join(), [1, 2].map(callees.sloppy1).join());

        function read(s, n) { var t = 0; for (var i = 0; i < n; i++) t = (t * 31 + s.charCodeAt(i)) | 0; return t + ' ' + s.length + ' ' + s.charCodeAt(s.length) + ' ' + s[1]; }
        var left = 'abcdefghijklmnop', rope = left + tick('qrstuvwxyz0123456789'), again = rope + left, uni = '\u1234\ud83d' + rope;
        %PrepareFunctionForOptimization(read); for (var i = 0; i < 40; i++) read('abc', 3); read(rope, 9); %OptimizeMaglevOnNextCall(read);
        for (var s of ['abc', rope, again, uni, rope.slice(3), again, 'xy' + again]) log.push(read(s, s.length));
        log.join('\n');
        """;

    [Fact]
    public void ExtraArgumentsAreEvaluatedAndDropped()
    {
        string interpreted = MaglevCompilerTest.Run("--no-maglev --no-sparkplug", Source);
        Assert.Contains("any strictArgs 5:5", interpreted);
        Assert.Equal(interpreted, MaglevCompilerTest.Run("--maglev", Source));
    }
}
