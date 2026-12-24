// KeyedStoreIC_Megamorphic's property stores (EmitGenericPropertyStore): fields
// of every representation, additions through a transition, and what a prototype
// says about the name; and clones of copy-on-write literals. The expected
// output is the oracle's (V8 14.7).
using V8Sharp.Codegen;

namespace V8Sharp.Tests.IC;

public class KeyedStoreGenericTest : TestWithContext
{
    public KeyedStoreGenericTest()
    {
        i_isolate.Flags.lazy_feedback_allocation = false;
    }

    [Fact]
    public void MatchesV8()
    {
        string actual = ObjectOps.ToString(i_isolate, Compiler.CompileAndRun(i_isolate, Source)).ToString();
        Assert.Equal(Expected.ReplaceLineEndings("\n"), actual);
    }

    const string Source = """
            var out = [], sym = Symbol('s');
            function put(o, k, v) { o[k] = v; }
            function strict(o, k, v) { 'use strict'; try { o[k] = v; } catch (e) { return e.constructor.name + e.message; } return 'ok'; }
            for (var i = 0; i < 30; i++) { put({ ['m' + i]: 1 }, 'n' + i, i); strict({ ['m' + i]: 1 }, 'n' + i, i); }
            function dump(o) { return Reflect.ownKeys(o).map(k => { var d = Object.getOwnPropertyDescriptor(o, k); return String(k) + ':' + (d.get || d.set ? 'acc' : typeof d.value == 'object' && d.value ? '{' + Object.keys(d.value) + '}' : String(d.value)) + (d.writable ? 'w' : '-') + (d.enumerable ? 'e' : '-') + (d.configurable ? 'c' : '-'); }).join(); }
            var keys = ['alpha', 'beta', 'gamma', 'delta', 'eps', 'zeta', 'eta', 'theta', 'iota', sym, ['al', 'phb'].join('')];
            var values = [1, 2 ** 40, 1.5, NaN, -0, 'str', null, undefined, true, {}, { x: 1 }, [1], function f() {}, Symbol.iterator, 5n];
            class Base { constructor() { this.first = 1; } }
            class Derived extends Base { constructor() { super(); this.second = 2; } }
            var makers = [() => ({}), () => ({ a: 1, b: 2, c: 3, d: 4, e: 5 }), () => new Base, () => new Derived, () => [1, 2], () => function () {}, () => Object.create(null), () => Object.create({ up: 1 }), () => new Map, () => new Error('m'), () => new Uint8Array(2)];
            // Every shape takes every value: the fields' representations and types generalize.
            for (var m of makers) for (var r = 0; r < values.length * 2; r++) {
              var o = m(); if (o instanceof Error) delete o.stack;
              for (var j = 0; j < keys.length; j++) put(o, keys[j], values[(r + j) % values.length]);
              for (var j = 0; j < keys.length; j++) put(o, keys[j], values[(r + 2 * j) % values.length]);
              if (r % 7 == 0) out.push(dump(o));
            }
            // What a prototype says after the transition exists.
            function shape() { return new Derived; }
            for (var i = 0; i < 20; i++) put(shape(), 'late', i);
            var hits = []; Object.defineProperty(Base.prototype, 'late', { set(v) { hits.push(v); }, get() { return 'g'; }, configurable: true });
            var o = shape(); put(o, 'late', 7); out.push(dump(o), hits.join(), strict(shape(), 'late', 8), hits.join());
            delete Base.prototype.late; o = shape(); put(o, 'late', 9); out.push(dump(o));
            Object.defineProperty(Object.prototype, 'late', { value: 0, writable: false, configurable: true });
            o = shape(); put(o, 'late', 10); out.push(dump(o), strict(shape(), 'late', 11)); delete Object.prototype.late; o = shape(); put(o, 'late', 12); out.push(dump(o));
            Object.setPrototypeOf(Base.prototype, new Proxy({}, { set(t, k, v, rec) { hits.push('proxy ' + String(k)); return Reflect.set(t, k, v, rec); } }));
            o = shape(); put(o, 'late', 13); out.push(dump(o), hits.join()); Object.setPrototypeOf(Base.prototype, Object.prototype); o = shape(); put(o, 'late', 14); out.push(dump(o));
            // Transitions of the same name with other attributes or kinds.
            for (var i = 0; i < 10; i++) { var h = { q: 1 }; Object.defineProperty(h, 'odd', { value: 1, enumerable: false, writable: true, configurable: true }); var g = { q: 1 }; Object.defineProperty(g, 'odd', { get() { return 1; }, configurable: true }); var n = { q: 1 }; put(n, 'odd', i); put(h, 'odd', i); put(g, 'odd', i); if (i == 9) out.push(dump(h), dump(g), dump(n)); }
            for (var fn of [Object.freeze, Object.seal, Object.preventExtensions]) for (var i = 0; i < 6; i++) { var z = fn({ q: 1 }); put(z, 'more', 1); put(z, 'q', 2); if (i == 5) out.push(dump(z), strict(z, 'more', 1), strict(z, 'q', 3)); }
            // Names with protectors, prototypes as receivers, many properties, keys that are indices.
            var p1 = Promise.resolve(1); put(p1, 'then', undefined); put(p1, 'constructor', 5); out.push(dump(p1));
            function K() {} put(K.prototype, 'm1', 1); put(K.prototype, 'm2', () => 2); out.push(new K().m1 + new K().m2());
            var many = {}; for (var i = 0; i < 1500; i++) put(many, 'p' + i, i); out.push(Object.keys(many).length + '/' + many.p1499);
            var ix = {}; put(ix, '7', 'a'); put(ix, 7, 'b'); put(ix, '-7', 'c'); put(ix, 1.5, 'd'); put(ix, { toString() { return 'obj'; } }, 'e'); out.push(dump(ix));
            out.push(strict(null, 'a', 1), strict(undefined, 'a', 1), strict(5, 'a', 1), strict('s', 'length', 1));
            // Clones never share a literal's elements with an array written in place.
            function lit() { return ['c', 'a', 'b']; } function num() { return [3, 1, 2]; }
            for (var i = 0; i < 20; i++) for (var f of [lit, num]) { var a = f(); var rs = [a.toReversed(), a.toSorted(), a.with(0, 9), a.toSpliced(0, 1), a.slice(), a.slice().reverse(), a.slice().sort(), [...a].fill(0), a.concat().reverse(), Array.from(a).reverse()]; if (f().join() != (f == lit ? 'c,a,b' : '3,1,2') || a.join() != f().join()) throw new Error('shared'); if (i == 19) out.push(rs.join('|')); }
            out.join('\n');
            """;

    const string Expected = """
            alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            a:1wec,b:2wec,c:3wec,d:4wec,e:5wec,alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            a:1wec,b:2wec,c:3wec,d:4wec,e:5wec,alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            a:1wec,b:2wec,c:3wec,d:4wec,e:5wec,alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            a:1wec,b:2wec,c:3wec,d:4wec,e:5wec,alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            a:1wec,b:2wec,c:3wec,d:4wec,e:5wec,alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            first:1wec,alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            first:1wec,alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            first:1wec,alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            first:1wec,alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            first:1wec,alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            first:1wec,second:2wec,alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            first:1wec,second:2wec,alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            first:1wec,second:2wec,alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            first:1wec,second:2wec,alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            first:1wec,second:2wec,alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            0:1wec,1:2wec,length:2w--,alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            0:1wec,1:2wec,length:2w--,alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            0:1wec,1:2wec,length:2w--,alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            0:1wec,1:2wec,length:2w--,alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            0:1wec,1:2wec,length:2w--,alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            length:0--c,name:--c,prototype:{}w--,alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            length:0--c,name:--c,prototype:{}w--,alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            length:0--c,name:--c,prototype:{}w--,alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            length:0--c,name:--c,prototype:{}w--,alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            length:0--c,name:--c,prototype:{}w--,alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            message:mw-c,alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            message:mw-c,alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            message:mw-c,alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            message:mw-c,alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            message:mw-c,alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            0:0wec,1:0wec,alpha:1wec,beta:1.5wec,gamma:0wec,delta:nullwec,eps:truewec,zeta:{x}wec,eta:function f() {}wec,theta:5wec,iota:1099511627776wec,alphb:strwec,Symbol(s):NaNwec
            0:0wec,1:0wec,alpha:undefinedwec,beta:{}wec,gamma:{0}wec,delta:Symbol(Symbol.iterator)wec,eps:1wec,zeta:1.5wec,eta:0wec,theta:nullwec,iota:truewec,alphb:function f() {}wec,Symbol(s):{x}wec
            0:0wec,1:0wec,alpha:5wec,beta:1099511627776wec,gamma:NaNwec,delta:strwec,eps:undefinedwec,zeta:{}wec,eta:{0}wec,theta:Symbol(Symbol.iterator)wec,iota:1wec,alphb:0wec,Symbol(s):1.5wec
            0:0wec,1:0wec,alpha:nullwec,beta:truewec,gamma:{x}wec,delta:function f() {}wec,eps:5wec,zeta:1099511627776wec,eta:NaNwec,theta:strwec,iota:undefinedwec,alphb:{0}wec,Symbol(s):{}wec
            0:0wec,1:0wec,alpha:Symbol(Symbol.iterator)wec,beta:1wec,gamma:1.5wec,delta:0wec,eps:nullwec,zeta:truewec,eta:{x}wec,theta:function f() {}wec,iota:5wec,alphb:NaNwec,Symbol(s):1099511627776wec
            first:1wec,second:2wec
            7
            ok
            7,8
            first:1wec,second:2wec,late:9wec
            first:1wec,second:2wec
            TypeErrorCannot assign to read only property 'late' of object '#<Derived>'
            first:1wec,second:2wec,late:12wec
            first:1wec,second:2wec,late:13wec
            7,8,proxy first,proxy second,proxy late
            first:1wec,second:2wec,late:14wec
            q:1wec,odd:9w-c
            q:1wec,odd:acc--c
            q:1wec,odd:9wec
            q:1-e-
            TypeErrorCannot add property more, object is not extensible
            TypeErrorCannot assign to read only property 'q' of object '#<Object>'
            q:2we-
            TypeErrorCannot add property more, object is not extensible
            ok
            q:2wec
            TypeErrorCannot add property more, object is not extensible
            ok
            then:undefinedwec,constructor:5wec
            3
            1500/1499
            7:bwec,-7:cwec,1.5:dwec,obj:ewec
            TypeErrorCannot set properties of null (setting 'a')
            TypeErrorCannot set properties of undefined (setting 'a')
            TypeErrorCannot create property 'a' on number '5'
            TypeErrorCannot assign to read only property 'length' of string 's'
            b,a,c|a,b,c|9,a,b|a,b|c,a,b|b,a,c|a,b,c|0,0,0|b,a,c|b,a,c
            2,1,3|1,2,3|9,1,2|1,2|3,1,2|2,1,3|1,2,3|0,0,0|2,1,3|2,1,3
            """;
}
