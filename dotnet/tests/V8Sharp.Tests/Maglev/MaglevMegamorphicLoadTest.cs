// Megamorphic named loads of strings and of missing properties
// (MaglevBuiltins.LoadICMegamorphic), and what invalidates them.
namespace V8Sharp.Tests.Maglev;

public class MaglevMegamorphicLoadTest
{
    /// <summary>Checked against V8 14.7.</summary>
    internal const string Source = """
        var log = [], shapes = [];
        for (var i = 0; i < 12; i++) shapes.push(eval('({f' + i + ': 1, type: ' + i + '})'));
        function show(x) { return typeof x === 'function' ? 'fn ' + x.name : typeof x === 'object' && x ? 'obj' : String(x); }
        function r(f) { try { return show(f()); } catch (e) { return e.name + ': ' + e.message; } }
        function rope(n) { return 'abcdefghijklmnop' + String(n) + 'qrstuvwxyz'; }
        class Base { } class Derived extends Base { }
        var dict = { a: 1, b: 2 }; delete dict.a; for (var i = 0; i < 40; i++) dict['x' + i] = i;
        var own = Object.create(null), late = { late: 1 }, proxy = new Proxy({}, { get: (t, k) => 'proxy ' + String(k) });
        var values = ['', 'abc', rope(5), rope(1).slice(3), '\u1234', new String('wrap'), new Derived, dict, own, late, [1, 2], proxy, 5, 1.5, true, Symbol('s'), 10n, null, undefined, function f(a) { }];
        var fns = {
          type(o) { return o.type; }, missing(o) { return o.comments; }, length(o) { return o.length; },
          method(o) { return o.slice; }, call(o) { return o.toString(); }, self(o) { return o.self; }
        };
        for (var n in fns) {
          var f = fns[n]; %PrepareFunctionForOptimization(f);
          for (var i = 0; i < 80; i++) { f(shapes[i % 12]); r(() => f(values[i % values.length])); }
          %OptimizeMaglevOnNextCall(f); f(shapes[0]);
        }
        function check(tag) { for (var k = 0; k < 2; k++) for (var n in fns) log.push(tag + ' ' + n + ': ' + values.concat(shapes.slice(0, 3)).map(v => r(() => fns[n](v))).join(' | ')); }
        check('start');
        String.prototype.type = 'on String'; check('String.prototype.type');
        Object.prototype.comments = 'on Object'; check('Object.prototype.comments');
        delete Object.prototype.comments; check('deleted');
        Base.prototype.comments = 'on Base'; dict.comments = 'own of dictionary'; late.comments = 'own'; own.type = 'own'; check('own and Base');
        Object.defineProperty(String.prototype, 'self', { get() { 'use strict'; return typeof this + this; }, configurable: true }); check('strict getter');
        Object.defineProperty(String.prototype, 'self', { get() { return typeof this; } }); check('sloppy getter');
        String.prototype.slice = 7; Object.setPrototypeOf(Derived.prototype, { type: 'new chain' }); check('replaced');
        Object.setPrototypeOf(String.prototype, { comments: 'String parent' }); check('String chain');
        log.join('\n');
        """;

    [Fact]
    public void StringsAndMissingProperties()
    {
        string interpreted = MaglevCompilerTest.Run("--no-maglev --no-sparkplug", Source);
        Assert.Contains("String.prototype.type type: on String | on String", interpreted);
        Assert.Equal(interpreted, MaglevCompilerTest.Run("--maglev", Source));
    }
}
