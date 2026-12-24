// Loops peeled by Maglev (PeelLoop) whose exits lead straight into another
// loop: the exits of the peeled iteration and of the loop are both forward
// edges of its header (lodash's baseIsMatch).
namespace V8Sharp.Tests.Maglev;

public class MaglevLoopPeelingTest
{
    [Fact]
    public void SameResultWhenOptimized() => MaglevCompilerTest.AssertSameWhenOptimized("""
        (function() {
        function g(x) { return x === 8; }
        function two(o, m) {
          var i = m.length, l = i;
          while (i--) { var d = m[i]; if (d[1] === 7) return 'seven' + i; }
          while (++i < l) { d = m[i]; if (g(d[1])) return 'eight' + i; if (o.zz) o.n++; }
          return i;
        }
        // The value and type each exit brings differ.
        function types(m, k) {
          var v = 0, i = 0, s = '';
          while (true) { if (i >= m.length) break; v = m[i]; i++; if (v === k) break; }
          for (var j = 0; j < 3; j++) { s += g(v) ? 'E' : typeof v; v = m[j]; }
          return s + i;
        }
        function nested(m) {
          var n = 0;
          for (var a = 0; a < 3; a++) {
            for (var b = 0; b < m.length; b++) { if (m[b] === a) break; n += b; }
            for (var c = b; c < m.length; c++) { if (g(m[c])) n += 100; n += c; }
          }
          return n;
        }
        var M = [[['a', 1]], [['a', 8], ['b', 2]], [['a', 1], ['b', 7]], []], T = [[1, 'x', 2.5], [8, 8], [], ['q', {}, 8, 1]], K = [1, 'x', 2.5, 8, undefined];
        var h = '';
        for (var r = 0; r < 60; r++) {
          for (var i = 0; i < 400; i++) { var x = two({ zz: i & 1, n: 0 }, M[i & 3]) + types(T[(i >> 2) & 3], K[i % 5]) + nested(T[i & 3]); if (i < 20 && r % 20 == 19) h += x + ','; }
        }
        return h;
        })()
        """);

    [Fact]
    public void ALoopEnteredFromAPeeledLoopIsOptimized() =>
        Assert.Equal("true,true", MaglevCompilerTest.Run("--maglev --no-concurrent-recompilation", """
            function g(x) { return x === 8; }
            function f(m) {
              var i = m.length, l = i;
              while (i--) { var d = m[i]; if (d === 7) return false; }
              while (++i < l) { d = m[i]; if (g(d)) return false; }
              return true;
            }
            %PrepareFunctionForOptimization(f);
            for (var i = 0; i < 20; i++) f([1, 2, 3]);
            %OptimizeMaglevOnNextCall(f);
            [f([1, 2]), %ActiveTierIsMaglev(f)].join();
            """));
}
