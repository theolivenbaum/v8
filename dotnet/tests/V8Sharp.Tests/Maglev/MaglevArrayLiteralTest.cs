// VisitCreateArrayLiteral, VisitCreateEmptyArrayLiteral, VisitStaInArrayLiteral
// and string equality in optimized code.
namespace V8Sharp.Tests.Maglev;

public class MaglevArrayLiteralTest
{
    /// <summary>
    /// Each literal is optimized for its warm values, then given values of
    /// other elements kinds, then optimized again; copies are written to, so
    /// a literal that shared storage would show. Checked against V8 14.7.
    /// </summary>
    internal const string Source = """
        var log = [], sym = Symbol('s'), obj = { toString() { return 'O'; } };
        function show(x) {
          if (Array.isArray(x)) { var s = []; for (var i = 0; i < x.length; i++) s.push(i in x ? show(x[i]) : '<hole>'); return '[' + s.join(',') + ']'; }
          if (x === obj) return 'O'; if (typeof x === 'object' && x) return '{' + Object.keys(x).map(k => k + ':' + show(x[k])).join() + '}';
          return Object.is(x, -0) ? '-0' : typeof x === 'string' ? "'" + x + "'" : String(x);
        }
        var fns = {
          one(a) { return [a]; }, two(a, b) { return [a, b]; }, constant() { return [1, 2]; }, doubles(a) { return [a * 1.5, 2.5, a]; },
          strings(a) { return ['x', a, 'y']; }, hole(a) { return [a, , 3]; }, tail(a) { return [1, a, , ]; }, empty() { return []; },
          push(a, b) { var r = []; r.push(a); r.push(b); return r; }, set(a, b) { var r = []; r[0] = a; r[1] = b; return r; },
          nested(a) { return [[1, 2], [a, [3]], { k: [4] }]; }, nestedConstant() { return [[1, 2], [[3.5]], { k: [4, 'z'] }]; },
          object(a, b) { return { range: [a, b], loc: { start: [a], end: [] }, k: [1, 2] }; }, spread(a, b) { return [0, ...a, b, ...a]; },
          long(a) { return [1, 2, 3, 4, 5, 6, 7, 8, 9, a, 11, 12]; }, mutate(a) { var r = [1, 2, 3]; r[1] = a; r.length = 2; return r; },
          loop(a, b) { var last; for (var i = 0; i < 3; i++) { var r = [i, a]; r.push(b); last = [r, last]; } return last; },
          calls(a, b) { return [a, touch(), b, touch()]; }, thrown(a) { try { return [a, fail(a)]; } catch (e) { return [e]; } },
          eq(a, b) { return a === b; }, eq2(a, b) { return a == b; }, less(a, b) { return a < b; }
        };
        function touch() { return 7; } function fail(a) { if (a === 'throw') throw 'thrown'; return a; }
        var dyn = ['f', 'oo'].join('');
        var warm = { spread: [[1, 2], 3], eq: ['foo', 'bar'], eq2: ['foo', 'bar'], less: ['a', 'b'], strings: ['s'] };
        var odd = [[1, 2], [1.5, 2], [-0, NaN], ['throw', 'b'], [obj, 1], [undefined, null], [sym, 2n], [[9], {}], ['foo', dyn], [dyn, 'foo'], ['', ''], ['foo', 'fo'], [4294967296, -1]];
        function run(name, tag) {
          log.push(tag + ' ' + name + ': ' + odd.map(a => {
            if (name === 'spread') a = [[a[0], a[1]], a[0]];
            try {
              var r = fns[name](...a), s = show(r);
              if (Array.isArray(r)) { r[0] = 'w'; r.push('p'); if (Array.isArray(r[1])) r[1][0] = 'W'; } else if (r && r.k) { r.k[0] = 'w'; r.loc.end.push(1); r.range[1] = 'w'; }
              return s;
            } catch (e) { return e.name + ': ' + e.message; }
          }).join(' '));
        }
        for (var name in fns) {
          var f = fns[name], w = warm[name] || [1, 2];
          for (var round = 0; round < 3; round++) {
            %PrepareFunctionForOptimization(f); for (var i = 0; i < 30; i++) f(...w);
            %OptimizeMaglevOnNextCall(f); log.push('warm ' + name + ': ' + show(f(...w)));
            run(name, 'round ' + round);
          }
        }
        Object.defineProperty(Array.prototype, 1, { set() { log.push('setter'); }, get() { return 'got'; }, configurable: true });
        log.push(show(fns.two(5, 6)), show(fns.hole(5)), show(fns.constant())); delete Array.prototype[1];
        log.join('\n');
        """;

    [Fact]
    public void OptimizedLiteralsMatchTheInterpreter()
    {
        string interpreted = MaglevCompilerTest.Run("--no-maglev --no-sparkplug", Source);
        Assert.Contains("round 2 less", interpreted);
        Assert.Equal(interpreted, MaglevCompilerTest.Run("--maglev", Source));
    }

    /// <summary>A literal whose site learns another elements kind drops the code made for the old one, and settles.</summary>
    [Fact]
    public void SiteTransitionDiscardsTheCode()
    {
        const string source = """
            function f(a) { return [a]; }
            function optimized() { return (%GetOptimizationStatus(f) & 16) !== 0; }
            %PrepareFunctionForOptimization(f); f(1); f(2);
            %OptimizeMaglevOnNextCall(f); f(3); var out = [optimized()];
            f('x'); f('y'); out.push(optimized());
            %PrepareFunctionForOptimization(f); f('x'); f('y');
            %OptimizeMaglevOnNextCall(f); f('z'); f('x'); f(1); out.push(optimized(), %HasObjectElements(f(1)));
            out.join();
            """;
        Assert.Equal("true,false,true,true", MaglevCompilerTest.Run("--maglev", source));
    }
}
