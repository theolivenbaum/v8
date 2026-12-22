// MaglevCalls.CallBuiltinOrBound: the Call builtin for builtins,
// Function.prototype.call and bound functions with the arguments as values.
namespace V8Sharp.Tests.Maglev;

public class MaglevGenericCallsTest
{
    /// <summary>
    /// The output was checked against V8 14.7: receivers, argument counts,
    /// chains of bound functions, errors, stack traces and stack overflows.
    /// </summary>
    [Fact]
    public void BuiltinsCallAndBoundFunctions()
    {
        const string source = """
            var log = []; function add(x,y){'use strict'; return [this===undefined?'u':typeof this==='object'&&this?this.n:this,x,y,arguments.length].join();}
            function sloppy(x){ return typeof this+(this===globalThis)+x; }
            class K { constructor(){} }
            var o={n:'o',hasOwn:Object.prototype.hasOwnProperty}, bnd=add.bind(o), b1=add.bind(o,7), chain=add; for(let i=0;i<5000;i++) chain=chain.bind(i);
            var has=Object.prototype.hasOwnProperty, slice=Array.prototype.slice, push=Array.prototype.push, idx=String.prototype.indexOf;
            function r(f){ try { return String(f()); } catch(e){ return e.name+':'+e.message; } }
            function t(h,s,p,q){ return [
             h.call(o,'n'), h.call(o,'zz'), h.call('abc','length'), s.call([1,2,3,4],1,3), s.call('xyz'), s.call({length:2,0:5,1:6}), s.call([1,2,3]),
             add.call(o,1), add.call(null,1,2), add.call(), add.call(o,1,2,3,4,5), sloppy.call(null,1), sloppy.call(3,1), sloppy.call(undefined,2),
             bnd(1), bnd(1,2), bnd(), b1(8), b1(8,9), chain(1,2), bnd.call(5,1), b1.call(5,1), add.call.call(add,o,3), h.call.call(h,o,'n'),
             q.call('hello','l'), q.call('hello','l',3), p.call([],1,2,3), 'aXbX'.split('X').map(String.prototype.toLowerCase.call,String.prototype.toLowerCase).join('-'),
             r(()=>K.call(o)), r(()=>h.call(null,'n')), r(()=>add.call.call(5)), r(()=>s.call(undefined)), r(()=>new bnd(1).n), r(()=>K.bind(o)()),
             Math.max.call(null,1,5,3,2,4,9), Math.max.bind(null)(3,8), [3,1,2].sort.call([9,8,7]).join('/'), r(()=>new Proxy(add,{}).call(o,1)), eval.call(null,'typeof o') ].join(' | '); }
            %PrepareFunctionForOptimization(t); var first=t(has,slice,push,idx); for(let i=0;i<400;i++) if(t(has,slice,push,idx)!==first) throw 'diff '+i; %OptimizeMaglevOnNextCall(t); for(let i=0;i<50;i++) if(t(has,slice,push,idx)!==first) throw 'diff opt '+t(has,slice,push,idx)+'\n'+first; log.push(first);
            function deep(f,n){ return n?f.call(o,f,n-1):new Error('x').stack.split('\n').slice(1,4).map(x=>x.replace(/\(.*[\\/]/,'(')).join(';'); } for(let i=0;i<2000;i++) deep(deep,5); log.push(deep(deep,3)); var rec=function(){ return rec.call(o); }; log.push(r(rec)); var bb; bb=(function(){ return bb(); }).bind(o); log.push(r(bb)); log.join('\n');
            """;
        string expected = MaglevCompilerTest.Run("--no-maglev", source);
        Assert.Contains("true | false | true | 2,3 | x,y,z | 5,6 | 1,2,3 | o,1,,1 | ,1,2,2 | u,,,0 | o,1,2,5 | objecttrue1", expected);
        Assert.Contains("RangeError", expected);
        Assert.Equal(expected, MaglevCompilerTest.Run("--maglev --no-maglev-native", source));
        Assert.Equal(expected, MaglevCompilerTest.Run("--maglev", source));
    }
}
