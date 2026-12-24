// The in operator's IC (AccessorAssembler::GenerateKeyedHasIC and its
// megamorphic and polymorphic-name stubs). Expected values are the oracle's
// (V8 14.7).
using V8Sharp.Codegen;

namespace V8Sharp.Tests.IC;

public class KeyedHasTest : TestWithContext
{
    public KeyedHasTest()
    {
        i_isolate.Flags.lazy_feedback_allocation = false;
    }

    string RunString(string source) => ObjectOps.ToString(i_isolate, Compiler.CompileAndRun(i_isolate, source)).ToString();

    // Every kind of receiver, holder and key, at a megamorphic site and at a
    // warm site of its own, with prototypes that change between the tests.
    [Fact]
    public void AnswersForEveryKindOfHolderAndKey()
    {
        Assert.Equal(
            "11111111111100000011111111111111111111111111111111111100000011111100000011111100000011111111111100000011111111" +
            "11110000001111110000000000000000001111110000001111111111110000001111110000001111110000000000001111111111111111" +
            "11000000000000111111000000111111000000111111111111111111111111111111TypeErrorTypeErrorTypeErrorTypeErrorTypeEr" +
            "rorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErro" +
            "rTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeError000000000000111111111111truefalse1111111111111" +
            "11111111111111111111111000000111111111111111111111111000000111111000000111111111111000000111111111111000000111" +
            "11100000000000000000011111100000011111111111100000011111111111111111100000000000011111111111111111111111100000" +
            "0111111000000111111000000111111111111111111111111111111TypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorT" +
            "ypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTyp" +
            "eErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeError000000000000111111111111truefalse11111111111111111111111111" +
            "11111111110000001111111111111111111111110000001111110000001111111111110000001111111111110000001111110000000000" +
            "00000000111111000000111111111111000000111111000000111111000000000000111111111111111111000000000000111111000000" +
            "111111000000111111111111111111111111111111TypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeE" +
            "rrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErrorTypeErr" +
            "orTypeErrorTypeErrorTypeErrorTypeError000000000000111111111111truefalsefalsefalsefalsefalsefalsefalsefalsefals" +
            "efalsefalsetruetruetruetruetruetruetruetruetruetruefalsefalsefalsefalsefalsefalsefalsefalsefalsefalsetruetruet" +
            "ruetruetruetruetruetruetruetrue|36",
            RunString("""
            var out = [], traps = [];
            function show(f, o, k) { var v; try { v = f(o, k); } catch (e) { v = e.name; } out.push(v === true ? 1 : v === false ? 0 : v); }
            function mega(o, k) { return k in o; }
            for (var i = 0; i < 20; i++) { var o = {}; o['m' + i] = i; mega(o, 'm' + i); mega(o, 'absent' + i); }
            function dict(o) { o.gone = 1; delete o.gone; for (var i = 0; i < 1100; i++) o['f' + i] = i; delete o.f5; return o; }
            var sym = Symbol('s');
            var base = { inherited: 1, get acc() { throw new Error('called'); }, [sym]: undefined };
            var d = dict({ own: undefined, get g() { throw new Error('called'); } });
            var fast = Object.setPrototypeOf({ tag: 1 }, base), onDict = Object.setPrototypeOf({ t: 1 }, d), nul = Object.assign(Object.create(null), { a: 1 });
            var proxied = Object.setPrototypeOf({ x: 1 }, new Proxy({}, { has: (t, k) => { traps.push(String(k)); return k === 'yes'; } }));
            var typed = new Uint8Array(3), onTyped = Object.setPrototypeOf({ x: 1 }, new Uint8Array(3)), str = new String('abc');
            var holey = [1, , 3], dbl = [1.5, , 2.5], sparse = []; sparse[5000] = 1;
            var args = (function () { return arguments; })(1, 2);
            class P { #q = 1; static has(o) { return #q in o; } }
            var cases = [[d, 'own'], [d, 'g'], [d, 'f5'], [d, 'f6'], [d, 'toString'], [fast, 'tag'], [fast, 'inherited'], [fast, 'acc'], [fast, sym], [fast, 'nope'],
              [onDict, 'f7'], [onDict, 'nope'], [nul, 'a'], [nul, 'toString'], [proxied, 'x'], [proxied, 'yes'], [proxied, 'no'], [typed, 'length'], [typed, 1], [typed, 3], [typed, '1'],
              [typed, '-0'], [typed, 1.5], [typed, -1], [onTyped, 1], [onTyped, '7'], [str, 'length'], [str, 1], [str, '3'], [holey, 0], [holey, 1], [holey, 2], [holey, 3], [holey, -1], [holey, 'length'],
              [holey, '2'], [dbl, 0], [dbl, 1], [dbl, 9], [sparse, 5000], [sparse, 4999], [args, 0], [args, 2], [args, 'length'], [mega, 'name'], [mega, 'prototype'], [globalThis, 'sym'], [globalThis, 'Array'],
              [null, 'x'], [undefined, 'x'], [5, 'x'], ['s', 'length'], [holey, true], [holey, null], [holey, { toString() { return '0'; } }], [{ undefined: 1 }, undefined]];
            var rt = k => typeof k === 'string' ? (k + '!').slice(0, -1) : k;
            for (var r = 0; r < 3; r++) {
              // The megamorphic site, and a site per case (monomorphic, warmed up).
              for (var [o, k] of cases) {
                var site = new Function('o', 'k', 'return k in o;');
                for (var i = 0; i < 4; i++) show(site, o, i & 1 ? rt(k) : k);
                show(mega, o, k); show(mega, o, rt(k));
              }
              // Changes are seen by the next test.
              out.push(P.has(new P), P.has({}));
              if (r == 0) { base.nope = 1; delete base.inherited; Array.prototype[1] = 'x'; d.f5 = 1; }
              if (r == 1) { delete base.nope; Object.setPrototypeOf(base, { nope: 1 }); delete Array.prototype[1]; }
            }
            // One warm site whose answer changes under it.
            function t(o, k) { return k in o; }
            var pr = { a: 1 }, c = Object.create(pr); c.z = 1;
            for (var i = 0; i < 40; i++) { if (i == 10) pr.b = 1; if (i == 20) delete pr.b; if (i == 30) c.b = 1; out.push(t(c, 'b')); }
            out.join('') + '|' + traps.length;
            """));
    }

    [Fact]
    public void WarmSitesDoNotMiss()
    {
        RunString("""
            function name(o) { return 'x' in o; }
            function any(o, k) { return k in o; }
            function element(a, i) { return i in a; }
            var objs = [];
            for (var i = 0; i < 20; i++) { var o = {}; o['p' + i] = i; o.x = 1; objs.push(o); }
            function warm() {
              var n = 0;
              for (var r = 0; r < 10; r++) {
                if (name(objs[0])) n++;
                for (var i = 0; i < 20; i++) { if (any(objs[i], 'p' + i)) n++; if (any(objs[i], 'q' + i)) n++; }
                for (var i = 0; i < 20; i++) if (element(objs, i)) n++;
              }
              return n;
            }
            warm();
            """);
        var stats = V8Sharp.IC.ICIsolateState.Get(i_isolate);
        long misses = stats.KeyedLoadMisses;
        Assert.Equal("410", RunString("warm()"));
        Assert.Equal(misses, stats.KeyedLoadMisses);
    }
}
