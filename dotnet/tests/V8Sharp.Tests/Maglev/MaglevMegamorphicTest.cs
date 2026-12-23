// LoadIC_Megamorphic / StoreIC_Megamorphic, the direct Array.prototype.push
// and shift, and StringEqual in optimized code.
namespace V8Sharp.Tests.Maglev;

public class MaglevMegamorphicTest
{
    /// <summary>
    /// Megamorphic sites and builtins on every kind of receiver, warm and
    /// after changes to the receivers' prototypes. Checked against V8 14.7.
    /// </summary>
    internal const string Source = """
        var log = [];
        function show(x) { return typeof x === 'function' ? 'fn' : typeof x === 'string' ? "'" + x + "'" : typeof x === 'symbol' ? 'sym' : Array.isArray(x) ? '[' + Array.prototype.join.call(x) + ']' : typeof x === 'object' && x ? 'obj' : Object.is(x, -0) ? '-0' : String(x); }
        function r(f) { try { return show(f()); } catch (e) { return e.name + ': ' + e.message; } }
        var shapes = []; for (var i = 0; i < 12; i++) shapes.push(eval('({f' + i + ': 1, type: ' + i + ', end: 0})'));
        class P { get type() { return 'getter ' + this.k; } set end(v) { this.k = v; } m() { return 'm'; } }
        class Q extends P { m() { return super.m() + 'q'; } }
        function make() {
          var dict = { type: 'd', gone: 1, end: 1 }; delete dict.gone; for (var i = 0; i < 40; i++) dict['x' + i] = i;
          var inherit = Object.create({ type: 'inherited', m() { return 'im'; } }), readonly = Object.create(Object.freeze({ end: 1 }));
          return [new P, new Q, dict, inherit, readonly, Object.freeze({ type: 'frozen', end: 5 }), Object.create(null), [1, 2], 'str', 5, null, undefined, sym, new Proxy({}, { get(t, k) { return 'proxy ' + String(k); }, set() { return true; } }), { end: 'smi to string' }, { end: 1.5 }, function type() { }, globalThis];
        }
        var sym = Symbol('s');
        var fns = {
          load(o) { return o.type; }, method(o) { return o.m; }, store(o) { 'use strict'; o.end = 7; return Object.getPrototypeOf(o) === P.prototype ? o.k : o.end; }, sloppy(o) { o.end = 'v'; return o.end; }, add(o) { o.fresh = 1; return o.fresh; }
        };
        function check(tag) { for (var n in fns) log.push(tag + ' ' + n + ': ' + make().map(o => r(() => fns[n](o))).join(' | ')); }
        for (var n in fns) { var f = fns[n]; %PrepareFunctionForOptimization(f); for (var i = 0; i < 60; i++) f({ __proto__: null, ...shapes[i % 12] }); for (var i = 0; i < 60; i++) f(shapes[i % 12]); %OptimizeMaglevOnNextCall(f); f(shapes[0]); }
        check('warm'); check('again');
        Object.defineProperty(P.prototype, 'type', { value: 'data now', configurable: true }); P.prototype.m = 3; check('prototype changed');
        shapes[3].type = 'string'; delete shapes[4].type; log.push(shapes.map(o => fns.load(o)).join());

        function id(x) { return x; } function empty(a) { a.length = 0; return 1; } function toDictionary(a) { a[1e6] = 1; return 2; }
        var arrays = {
          push(a, g, v) { return a.push(g === empty || g === toDictionary ? g(a) : g(v)); }, shift(a, g) { g(a); return a.shift(); }
        };
        class A extends Array { } var ro = [1, 2]; Object.defineProperty(ro, 'length', { writable: false });
        for (var n in arrays) {
          var f = arrays[n]; %PrepareFunctionForOptimization(f); for (var i = 0; i < 60; i++) f([1, 2, {}], id, 1); %OptimizeMaglevOnNextCall(f); f([1, 2, {}], id, 1);
          for (var a of [[], [1, 2], [1.5], ['a'], [, 1], [1, , 3], ro, Object.freeze([1]), Object.seal([1]), A.of(1, 2), { length: 2, 0: 'z', push: [].push, shift: [].shift }, new Proxy([1, 2], {})])
            for (var v of [1, 2.5, 'x']) log.push(n + ' ' + r(() => f(a, id, v)) + ' ' + r(() => Array.prototype.slice.call(a)) + ' ' + a.length);
          log.push(r(() => f([1, 2, 3], empty)), r(() => f([1, 2, 3], toDictionary)), r(() => f(null, id)), r(() => f({}, id)));
        }
        Array.prototype[0] = 'proto'; log.push(r(() => arrays.shift([, 1], id)), r(() => arrays.push([], id, 5))); delete Array.prototype[0];

        function eq(a, b) { return a === b; }
        %PrepareFunctionForOptimization(eq); for (var i = 0; i < 60; i++) eq('a' + i, 'b'); %OptimizeMaglevOnNextCall(eq); eq('a', 'b');
        var long = 'abcdefghijklmnopqrstuvwxyz', cons = long + String(id(1)), strings = ['', 'a', 'ab', long + '1', cons, cons.slice(0, 26), long, long.slice(1), ('x' + long).slice(1), '\u1234', JSON.parse('"\\u1234"')];
        for (var a of strings) log.push(strings.map(b => +eq(a, b)).join(''));
        log.join('\n');
        """;

    [Fact]
    public void MegamorphicAccessMatchesTheInterpreter()
    {
        string interpreted = MaglevCompilerTest.Run("--no-maglev --no-sparkplug", Source);
        Assert.Contains("prototype changed load", interpreted);
        Assert.Equal(interpreted, MaglevCompilerTest.Run("--maglev", Source));
    }
}
