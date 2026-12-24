// Object.keys (arrays that share the enum cache copy-on-write), the array
// searches and hasOwnProperty, each with its fast path and what falls off it.
// The expected output is the oracle's (V8 14.7).
using V8Sharp.Codegen;

namespace V8Sharp.Tests.Builtins;

public class KeysAndSearchFastPathsTest : TestWithContext
{
    [Fact]
    public void MatchesV8()
    {
        string actual = ObjectOps.ToString(i_isolate, Compiler.CompileAndRun(i_isolate, Source)).ToString();
        Assert.Equal(Expected.ReplaceLineEndings("\n"), actual);
    }

    const string Source = """
            var out = [];
            function show() { out.push(JSON.stringify([].slice.call(arguments).map(function (v) { return v === undefined ? 'u' : v !== v ? 'NaN' : typeof v == 'object' && v ? v : String(v); }))); }
            // Arrays of keys share the map's enum cache: writes must not reach it.
            function P() { this.a = 1; this.b = 2; this.c = 3; }
            var writers = [
              k => { k[0] = 'z'; }, k => { k.push('q'); }, k => k.pop(), k => k.shift(), k => k.unshift('w'), k => k.sort((x, y) => x < y ? 1 : -1),
              k => k.reverse(), k => k.splice(1, 1), k => k.splice(0, 1, 'x', 'y'), k => k.fill(7), k => k.copyWithin(0, 1), k => { k.length = 1; k[1] = 'n'; },
              k => { k.length = 0; k.push('p'); }, k => { k[1] = 1.5; }, k => { k[9] = 'far'; }, k => { delete k[1]; }, k => Object.freeze(k),
              k => { k[1]++; }, k => { Object.defineProperty(k, 0, { get() { return 'g'; } }); }, k => Reflect.set(k, 2, 'r'), k => { k[k.length] = 'end'; },
              k => { var c = k.slice(); c[0] = 'copy'; c.push(1); }, k => { var c = k.concat(); c[1] = 'copy'; }, k => { var c = [...k]; c[0] = 'copy'; },
              k => { var c = Array.from(k); c[0] = 'copy'; }, k => { var c = k.slice(1); c[0] = 'copy'; }, k => { [k[0], k[2]] = [k[2], k[0]]; }];
            for (var w of writers) for (var i = 0; i < 40; i++) {
              var o = new P, k = Object.keys(o); w(k); var fresh = Object.keys(o), seen = []; for (var p in o) seen.push(p);
              if (fresh.join() != 'a,b,c' || seen.join() != 'a,b,c' || Object.getOwnPropertyNames(o).join() != 'a,b,c') throw new Error('leak ' + w);
              if (i == 39) show(k, k.length);
            }
            var big = new P; big.d = 4; for (var i = 0; i < 40; i++) { var k = Object.keys(new P); k.push(i); }
            show(Object.keys(big), Object.keys(new P), Object.keys({}), Object.keys([4, 5]), Object.keys('ab'));
            var e = Object.keys({}); e.push(1); show(e, Object.keys({}), []);
            // indexOf, lastIndexOf, includes.
            var u, sym = Symbol(), ob = {}, joined = ['ab', 'cd'].join(''), n = 1;
            var arrays = [[1, 2, 'abcd', u, null, NaN, -0, ob, sym, 10n, true, 'abcd', 1], [, 1, , 'x', u, , 1], [1.5, 2.5, NaN, , 0, 1.5], [1, 2, 3, 1], [], ['if', 'then', 'else', 'if'], [2n ** 70n, 'é', 'abc' + n]];
            var keys = [1, 2, 'abcd', joined, u, null, NaN, 0, -0, ob, {}, sym, 10n, 2n ** 70n, true, false, 1.5, 'x', 'if', ['i', 'f'].join(''), 'abc1', 'é', '1'];
            function search(a, v) { return [a.indexOf(v), a.lastIndexOf(v), a.includes(v)]; }
            for (var r = 0; r < 300; r++) for (var a of arrays) for (var v of keys) { var got = search(a, v); if (r == 299) out.push(got.join('/')); }
            for (var from of [-100, -3, -1, -0, 0, 1, 2, 5, 100, NaN, u, '1', 1.7, Infinity, -Infinity]) for (var a of arrays) out.push([a.indexOf(1, from), a.lastIndexOf(1, from), a.includes(1, from)].join('/'));
            var s = [1, 2, 3, 4, 5, 6]; show(s.lastIndexOf(6, { valueOf() { s.length = 2; return 5; } })); s = [1, 2, 3, 4, 5, 6]; show(s.lastIndexOf(2, { valueOf() { s.length = 2; return 5; } }));
            s = [1, 2, 3]; show(s.indexOf(3, { valueOf() { s.length = 1; return 0; } })); s = ['a', 'b', 'c']; show(s.lastIndexOf('c', { valueOf() { s[2] = 1; return 2; } }));
            Array.prototype[2] = 'proto'; show([1, , , 4].indexOf('proto'), [1, , , 4].lastIndexOf('proto'), [1, , , 4].includes('proto')); delete Array.prototype[2];
            show([1, 2, , 4, 5].slice(1, 4), [1.5, , 2].slice(1), [1, 2, 3].slice(-2, -1), [].slice(1), ['a', 'b'].slice(1, 9));
            // hasOwnProperty on every kind of object and key.
            var has = Object.prototype.hasOwnProperty, dict = {}; for (var i = 0; i < 1200; i++) dict['k' + i] = i; delete dict.k3;
            class Q { #x = 1; y = 2; get z() { return 1; } }
            var logs = [], px = new Proxy({ k1: 1 }, { getOwnPropertyDescriptor(t, k) { logs.push(String(k)); return Reflect.getOwnPropertyDescriptor(t, k); } });
            var objects = [new P, dict, [1, , 3], 'str', 5, function f(a) {}, px, new Uint8Array(2), Object.create({ a: 1 }), new String('ab'), arguments0(1, 2), globalThis, new Q, { 5: 1, '-1': 2, 4294967295: 3, [sym]: 1 }, new Date, /x/, Object.freeze({ a: 1 }), new Map, Q];
            function arguments0() { return arguments; }
            var names = ['a', 'k1', 'k3', 'k9', ['k', 9].join(''), 0, 1, '0', '1', '01', 'length', sym, 5, '5', -1, '-1', 4294967295, '4294967295', 'name', 'prototype', 'nope', 1.5, null, u, { toString() { return 'a'; } }, 'y', 'z', 'lastIndex', 'has', ''];
            function own(o, k) { return has.call(o, k); } function own2(o, k) { return Object.hasOwn(o, k); }
            for (var r = 0; r < 60; r++) for (var o of objects) { var line = ''; for (var k of names) line += +own(o, k) + '' + +own2(o, k); if (r == 59) out.push(line); }
            for (var t of [null, u]) try { has.call(t, 'a'); } catch (x) { show(x.message); }
            try { has.call({}, { toString() { throw new Error('key'); } }); } catch (x) { show(x.message); } show(logs.length);
            var g = new P; show(own(g, 'late')); g.late = 1; show(own(g, 'late')); delete g.late; show(own(g, 'late')); delete g.a; show(own(g, 'a'), g.hasOwnProperty('b'));
            out.join('\n');
            """;

    const string Expected = """
            [["z","b","c"],"3"]
            [["a","b","c","q"],"4"]
            [["a","b"],"2"]
            [["b","c"],"2"]
            [["w","a","b","c"],"4"]
            [["c","b","a"],"3"]
            [["c","b","a"],"3"]
            [["a","c"],"2"]
            [["x","y","b","c"],"4"]
            [[7,7,7],"3"]
            [["b","c","c"],"3"]
            [["a","n"],"2"]
            [["p"],"1"]
            [["a",1.5,"c"],"3"]
            [["a","b","c",null,null,null,null,null,null,"far"],"10"]
            [["a",null,"c"],"3"]
            [["a","b","c"],"3"]
            [["a",null,"c"],"3"]
            [["g","b","c"],"3"]
            [["a","b","r"],"3"]
            [["a","b","c","end"],"4"]
            [["a","b","c"],"3"]
            [["a","b","c"],"3"]
            [["a","b","c"],"3"]
            [["a","b","c"],"3"]
            [["a","b","c"],"3"]
            [["c","b","a"],"3"]
            [["a","b","c","d"],["a","b","c"],[],["0","1"],["0","1"]]
            [[1],[],[]]
            0/12/true
            1/1/true
            2/11/true
            2/11/true
            3/3/true
            4/4/true
            -1/-1/true
            6/6/true
            6/6/true
            7/7/true
            -1/-1/false
            8/8/true
            9/9/true
            -1/-1/false
            10/10/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            1/6/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            4/4/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            3/3/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/true
            -1/-1/false
            -1/-1/true
            4/4/true
            4/4/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/5/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/3/true
            1/1/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/3/true
            0/3/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            2/2/true
            1/1/true
            -1/-1/false
            0/-1/true
            1/-1/true
            -1/-1/false
            0/-1/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            12/0/true
            6/1/true
            -1/-1/false
            3/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            12/12/true
            6/6/true
            -1/-1/false
            3/3/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/0/true
            1/-1/true
            -1/-1/false
            0/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/0/true
            1/-1/true
            -1/-1/false
            0/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            12/0/true
            1/1/true
            -1/-1/false
            3/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            12/0/true
            6/1/true
            -1/-1/false
            3/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            12/0/true
            6/1/true
            -1/-1/false
            -1/3/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/12/false
            -1/6/false
            -1/-1/false
            -1/3/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/0/true
            1/-1/true
            -1/-1/false
            0/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/0/true
            1/-1/true
            -1/-1/false
            0/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            12/0/true
            1/1/true
            -1/-1/false
            3/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            12/0/true
            1/1/true
            -1/-1/false
            3/0/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            -1/12/false
            -1/6/false
            -1/-1/false
            -1/3/false
            -1/-1/false
            -1/-1/false
            -1/-1/false
            0/-1/true
            1/-1/true
            -1/-1/false
            0/-1/true
            -1/-1/false
            -1/-1/false
            -1/-1/false
            ["-1"]
            ["1"]
            ["-1"]
            ["-1"]
            ["2","2","true"]
            [[2,null,4],[null,2],[2],[],["b"]]
            110000000000000000000000000000000000000000000000110000000000
            001100111100000000000000000000000000000000000000000000000000
            000000000011001100001100000000000000000000000000000000000000
            000000000011111111001100000000000000000000000000000000000000
            000000000000000000000000000000000000000000000000000000000000
            000000000000000000001100000000000000111100000000000000000000
            001100000000000000000000000000000000000000000000000000000000
            000000000011111111000000000000000000000000000000000000000000
            000000000000000000000000000000000000000000000000000000000000
            000000000011111111001100000000000000000000000000000000000000
            000000000011111111001100000000000000000000000000000000000000
            110000000000000000000000000000000000000000000011110000001100
            000000000000000000000000000000000000000000000000001100000000
            000000000000000000000011111111111111000000000000000000000000
            000000000000000000000000000000000000000000000000000000000000
            000000000000000000000000000000000000000000000000000000110000
            110000000000000000000000000000000000000000000000110000000000
            000000000000000000000000000000000000000000000000000000000000
            000000000000000000001100000000000000111100000000000000000000
            ["Cannot convert undefined or null to object"]
            ["Cannot convert undefined or null to object"]
            ["key"]
            ["3600"]
            ["false"]
            ["true"]
            ["false"]
            ["false","true"]
            """;
}
