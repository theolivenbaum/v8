// The String, Array, RegExp, Function.prototype.call and strict equality
// reductions (MaglevGraphBuilder.Builtins.cs, MaglevReducedBuiltins.cs).
namespace V8Sharp.Tests.Maglev;

public class MaglevReducedBuiltinsTest
{
    /// <summary>
    /// Every operand is tried in code optimized for ordinary operands (so the
    /// odd ones deoptimize or take the helper's slow path) and again in code
    /// optimized afterwards. The output was checked against V8 14.7.
    /// </summary>
    internal const string Source = """
        var log = [];
        function r(f) { try { return fmt(f()); } catch (e) { return e.name + ':' + e.message; } }
        function fmt(x) { return typeof x === 'string' ? JSON.stringify(x) : Object.is(x, -0) ? '-0' : typeof x === 'symbol' ? 'sym' : Array.isArray(x) ? '[' + x + ']' : typeof x === 'object' && x ? 'obj' : String(x); }
        var fns = {
          slice1(s, a) { return s.slice(a); }, slice2(s, a, b) { return s.slice(a, b); }, slice0(s) { return s.slice(); }, last(s) { return s.slice(-1); },
          sub1(s, a) { return s.substring(a); }, sub2(s, a, b) { return s.substring(a, b); }, sub0(s) { return s.substring(); },
          charAt(s, a) { return s.charAt(a); }, charAt0(s) { return s.charAt(); }, undef(s, a) { return s.slice(a, undefined); }, undef0(s, a) { return s.slice(undefined, a); },
          indexOf(s, a) { return s.indexOf(a); }, indexOf2(s, a, b) { return s.indexOf(a, b); }, includes(s, a) { return s.includes(a); }, includes2(s, a, b) { return s.includes(a, b); }, indexOf0(s) { return s.indexOf(); },
          isArray(s) { return Array.isArray(s); }, isArray0() { return Array.isArray(); },
          test(s, a) { return s.test(a); }, test0(s) { return s.test(); },
          call0(s) { return s.call(); }, call1(s, a) { return s.call(a); }, call2(s, a, b) { return s.call(a, b); }, call5(s, a, b) { return s.call(a, b, 1, 2, 3); }, call7(s, a, b) { return s.call(a, b, 1, 2, 3, 4, 5); },
          eq(s, a) { return s === a; }, ne(s, a) { return s !== a; }, eqs(s) { return s === 'foo'; }, eqb(s, a) { if (s === a) return 1; return 2; }
        };
        var warm = {
          slice1: [['hello', 1]], slice2: [['hello', 1, 3]], slice0: [['a']], last: [['hello']], sub1: [['hello', 2]], sub2: [['hello', 3, 1]], sub0: [['a']], charAt: [['hello', 1]], charAt0: [['a']],
          undef: [['hello', 1]], undef0: [['hello', 2]], indexOf: [['hello', 'l'], [[1, 2, 3], 2]], indexOf2: [['hello', 'l', 3]], includes: [['hello', 'l']], includes2: [['hello', 'l', 1]], indexOf0: [['xundefined']],
          isArray: [[[1]], [{}]], isArray0: [[]], test: [[/l+/, 'hello']], test0: [[/undef/]],
          call0: [[function () { return typeof this; }]], call1: [[function () { return typeof this; }, 1]], call2: [[function (a) { return a; }, 1, 2]],
          call5: [[function () { return arguments.length; }, 1, 2]], call7: [[function () { return arguments.length; }, 1, 2]],
          eq: [['a', 'b'], [undefined, 'a']], ne: [['a', null], ['a', 'b']], eqs: [['foo'], [undefined]], eqb: [['a', 'b'], [{}, 'a']]
        };
        var global = /l/g, sticky = /l/y, own = /l/, proxy = Proxy.revocable([], {}), live = new Proxy([], {}); own.exec = function () { return null; }; proxy.revoke();
        class K { constructor() { } }
        var cons = 'abcdefgh'.repeat(3) + 'zyxwvutsrqponm' + Math.min(1, 2), sym = Symbol('s'), obj = {}, big = 10n ** 20n, dyn = ['f', 'oo'].join(''), long = 'wx'.repeat(40);
        var odd = [
          ['hello', -2, 4], ['hello', 10, 20], ['hello', -20, -1], ['hello', 1.7, 3.9], ['hello', NaN, Infinity], ['hello', '1', '3'], ['hello', undefined, null], ['hello', { valueOf() { return 1; } }, 4], ['', 0, 0], [cons, 5, 30], [cons, 'zyx', 2], [cons, cons, 0], ['hello', 'l', -5], ['hello', 'l', 99], ['hello', '', 99], ['hello', '', 2], ['hello', 2147483648, -2147483648], ['hello', -2147483648, 2147483647],
          [new String('wrapped'), 1, 3], [12345, 1, 3], [null, 1], [undefined, 1], [sym, 1], ['hello', sym], ['hello', /l/], [String.prototype, 0],
          [[1, , 3], undefined], [[1, , 3], 3], [[1.5, , NaN], NaN], [[1.5, 2.5], 2.5], [['foo', 'bar'], dyn], [[], 1], [[big], 10n ** 20n], [[NaN], NaN], [[-0], 0], [{ length: 2, 1: 'x', indexOf: Array.prototype.indexOf, includes: Array.prototype.includes }, 'x'], [[1, 2, 3], '2'], [[obj, 1], obj], [new Uint8Array([1, 2]), 2], [live, 1], [proxy.proxy, 1],
          [global, 'hello'], [global, 'hello'], [global, 'hello'], [sticky, 'llo'], [sticky, 'llo'], [own, 'hello'], [/5/, 1567], [/null/, null], [{ test: RegExp.prototype.test, exec() { return {}; } }, 'q'], [RegExp.prototype, 'x'],
          [K, 1], [K.prototype, 1], [5, 1], [function () { 'use strict'; return this; }, null, 3], [function () { return typeof this; }, null, 3], [Math.max, 1, 5], [Object.prototype.hasOwnProperty, { a: 1 }, 'a'], [(function (a) { return this + a; }).bind(7), 1, 2], [new Proxy(function (a) { return a; }, {}), 1, 2],
          [1, 1], [NaN, NaN], [0, -0], [1, '1'], [dyn, 'foo'], ['foo', dyn], [long, 'wx'.repeat(40)], [big, 10n ** 20n], [1n, 1], [undefined, undefined], [null, undefined], [null, null], [true, true], [true, 1], [sym, sym], [obj, obj], [obj, {}], ['foo', new String('foo')], [1.5, 1.5]
        ];
        function run(name, tag) {
          global.lastIndex = sticky.lastIndex = 0;
          log.push(tag + ' ' + name + ': ' + odd.map(a => r(() => fns[name](...a))).join(' '));
        }
        for (var name in fns) {
          var f = fns[name]; %PrepareFunctionForOptimization(f);
          for (var i = 0; i < 200; i++) for (var a of warm[name]) f(...a);
          %OptimizeMaglevOnNextCall(f);
          log.push('warm ' + name + ': ' + warm[name].map(a => r(() => f(...a))).join(' '));
          run(name, 'first');
          %PrepareFunctionForOptimization(f); for (var i = 0; i < 20; i++) for (var a of warm[name]) f(...a); %OptimizeMaglevOnNextCall(f);
          run(name, 'again');
        }
        RegExp.prototype.exec = function () { return null; }; log.push(r(() => fns.test(/l/, 'l'))); Object.prototype[1] = 'p'; log.push(r(() => fns.indexOf([0, , 2], 'p')), r(() => fns.includes([0, , 2], 'p')));
        log.join('\n');
        """;

    [Fact]
    public void ReducedBuiltinsMatchTheInterpreter()
    {
        string expected = MaglevCompilerTest.Run("--no-maglev", Source);
        Assert.Contains("warm slice2: \"el\"", expected);
        Assert.Equal(expected, MaglevCompilerTest.Run("--maglev --no-maglev-native", Source));
        Assert.Equal(expected, MaglevCompilerTest.Run("--maglev", Source));
    }
}
