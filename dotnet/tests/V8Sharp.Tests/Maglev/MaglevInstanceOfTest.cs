// Tests of instanceof in Maglev (TryBuildFastOrdinaryHasInstance's
// HasInPrototypeChain, maglev-reducer-inl.h): receivers of every kind, a
// subclass, a proxy on the chain, a constructor whose prototype changes, a
// bound function and a custom @@hasInstance; a deopt makes the feedback
// megamorphic.
namespace V8Sharp.Tests.Maglev;

public class MaglevInstanceOfTest
{
    public static TheoryData<string> Snippets => new()
    {
        """
        (function() {
          function Pair(a, b) { this.car = a; this.cdr = b; }
          function Other() {}
          function Sub() {} Sub.prototype = Object.create(Pair.prototype);
          function isPair(o) { return o instanceof Pair; }
          function count(xs) { var n = 0; for (var i = 0; i < xs.length; i++) if (xs[i] instanceof Pair) n++; return n; }
          var vals = [new Pair(1, 2), new Other(), new Sub(), 1, 'str', null, undefined, {}, [], function () {}, Object.create(null)];
          var out = [];
          for (var i = 0; i < 150; i++) {
            out.push(isPair(vals[i % vals.length]) ? 1 : 0);
            if (i % 25 == 0) out.push(count(vals));
            if (i == 100) {
              var p = new Proxy({}, { getPrototypeOf: function () { return Pair.prototype; } });
              out.push(isPair(p), isPair(Object.create(p)), count([p]));
            }
            if (i == 125) { Pair.prototype = { changed: true }; vals[0] = new Pair(3, 4); }
          }
          var bound = Pair.bind(null);
          out.push(new Pair(1, 1) instanceof bound, isPair(new Pair(5, 6)));
          Object.defineProperty(Pair, Symbol.hasInstance, { value: function () { return 'custom'; } });
          out.push(isPair(1), isPair({}));
          return out.join('');
        })()
        """,
    };

    [Theory]
    [MemberData(nameof(Snippets))]
    public void SameResultWhenOptimized(string source) => MaglevCompilerTest.AssertSameWhenOptimized(source);

    [Fact]
    public void ADeoptMakesTheFeedbackMegamorphic()
    {
        // isPair is optimized with HasInPrototypeChain; the constructor's new
        // prototype deoptimizes it, and the next optimization takes the
        // generic path, so it does not deoptimize again.
        Assert.Equal("true,false,false,true,false", MaglevCompilerTest.Run("--maglev --no-concurrent-recompilation", """
            function Pair() {}
            function isPair(o) { return o instanceof Pair; }
            %PrepareFunctionForOptimization(isPair);
            isPair(new Pair()); isPair({});
            %OptimizeFunctionOnNextCall(isPair);
            var r = [isPair(new Pair())];
            Pair.prototype = {};
            r.push(isPair(new (function () {})()));
            r.push(%ActiveTierIsMaglev(isPair));
            %OptimizeFunctionOnNextCall(isPair);
            r.push(isPair(new Pair()), isPair({}));
            r.join();
            """));
    }

    [Fact]
    public void PrimitivesAndOwnHasInstance()
    {
        // Checked against V8 14.7: a primitive left side is false only while
        // the constructor's @@hasInstance is Function.prototype's.
        Assert.Equal("true,false,false,false,true,true", MaglevCompilerTest.Run("--maglev", """
            class Even { static [Symbol.hasInstance](n) { return n % 2 === 0; } }
            class Base {} class Derived extends Base {} function Plain() {}
            function f(n) { return (n + 1) instanceof Even; }
            function g(n) { return (n * 2) instanceof Derived; }
            function h(n) { return (n | 0) instanceof Plain; }
            for (var x of [f, g, h]) { %PrepareFunctionForOptimization(x); x(1); x(2); }
            %OptimizeMaglevOnNextCall(f); %OptimizeMaglevOnNextCall(g); %OptimizeMaglevOnNextCall(h);
            var r = [f(1), f(2), g(1), h(1)];
            Object.defineProperty(Base, Symbol.hasInstance, { value: () => true });
            r.push(g(1));
            Object.defineProperty(Plain, Symbol.hasInstance, { value: () => true });
            r.push(h(1));
            r.join();
            """));
    }

    [Fact]
    public void GlobalProxyOnTheChain()
    {
        // mjsunit/turbolev/has-in-prototype-chain-wasm puts a Wasm struct (a
        // special receiver that continues the walk) on the chain; the global
        // proxy needs access checks, so the optimized code deoptimizes there
        // (V8: a deferred runtime call).
        Assert.Equal("true,true,false,true,false", MaglevCompilerTest.Run("--maglev --no-concurrent-recompilation", """
            function A() {}
            class B extends A {}
            function isA(o) { return o instanceof A; }
            %PrepareFunctionForOptimization(isA);
            isA(new B()); isA(new A()); isA({});
            %OptimizeFunctionOnNextCall(isA);
            var r = [isA(new B()), isA(new A()), isA({})];
            var b = new B();
            r.push(isA(b));
            Object.setPrototypeOf(b, globalThis);
            r.push(isA(b));
            r.join();
            """));
    }

    // The background compiler once read the constructor's map twice, and could check
    // the old one and compile in the new one.
    [Fact]
    public void HasInstanceDefinedDuringACompile() =>
        Assert.Equal("0", MaglevCompilerTest.Run("--maglev --sparkplug --no-baseline-batch-compilation --invocation-count-for-maglev=2 --invocation-count-for-feedback-allocation=1", """
            var source = `(function() {
              function A() {}
              function isA(x) { return x instanceof A; }
              var a = new A();
              for (var k = 0; k < 40; k++) {
                isA(a); isA({}); isA(k);
                if (k == 20) A.prototype = {};
                if (k == 30) Object.defineProperty(A, Symbol.hasInstance, { value: function(v) { return v === 5; } });
              }
              return isA(5);
            })()`;
            var wrong = 0;
            for (var i = 0; i < 1500; i++) if (!(0, eval)(source + '//' + i)) wrong++;
            String(wrong);
            """));
}
