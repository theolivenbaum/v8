// TryReduceArrayIteratorPrototypeNext, TryReduceMapPrototypeGet, TryReduceSetPrototypeHas,
// TryReduceWeakMapPrototypeGet, TryReduceReflectGet/Has, TryReduceObjectPrototypeHasOwnProperty,
// codePointAt, Number.isNaN, and calls of own getters, in optimized code.
using V8Sharp.Codegen;
using V8Sharp.Objects;

namespace V8Sharp.Tests.Maglev;

public class MaglevReducedCollectionsTest : TestWithContext
{
    /// <summary>The expected text is what Node (V8) prints for the script.</summary>
    [Fact]
    public void MatchesV8()
    {
        string actual = ObjectOps.ToString(i_isolate, Compiler.CompileAndRun(i_isolate, Source)).ToString();
        Assert.Equal(Expected.ReplaceLineEndings("\n"), actual);
    }

    const string Source = """
        // reductions of built-ins and own getters
        const out=[]; function log(...a){out.push(a.map(String).join(' '));}
        function next(it){return it.next();}
        function drive(a,make){let it=make(a),r,s='';do{r=next(it);s+=String(r.value)+','+r.done+';';}while(!r.done);r=next(it);return s+r.value+r.done;}
        function mget(m,k){return m.get(k);} function mhas(m,k){return m.has(k);}
        function own(o,k){return Object.prototype.hasOwnProperty.call(o,k)+'|'+o.hasOwnProperty(k);}
        function cp(s,i){return s.codePointAt(i);} function nan(x){return Number.isNaN(x);}
        function rg(o,k){return Reflect.get(o,k);} function rh(o,k){return Reflect.has(o,k);}
        const t=f=>{try{return f();}catch(e){return e.name+': '+e.message;}};
        const mk=(g,s)=>{const o={a:1};Object.defineProperty(o,'x',{get:g,set:s,enumerable:true,configurable:true});o.b=2;return o;};
        let calls=0; function g1(){calls++;return this.b;} function g2(){return 'two'+this.a;}
        function rx(o){return o.x;}
        const proto=Object.create({inherited:7},{pg:{get(){return this.a+'pg';},configurable:true}}); const kid=Object.create(proto); kid.a=5;
        const dict={}; for(let i=0;i<2000;i++)dict['k'+i]=i; delete dict.k5;
        const keys=[{}, {}, Symbol('s')], m=new Map([[1,'one'],['s','str'],[keys[0],'obj'],[NaN,'nan'],[-0,'zero'],['1.5',0],[1.5,'f']]), w=new WeakMap([[keys[0],'w0'],[keys[2],'sym']]), st=new Set([1,'s',keys[1],NaN]);
        const arrs=[[1,2,3],[1.5,,2.5],['a',,{}],[],[,],Object.assign([1,2],{2:undefined}),Object.freeze([9,8])];
        const sparse=[1]; sparse[5000000]=2;
        const p=new Proxy({q:1},{has(t,k){return k==='zz';},get(t,k,r){return 'px'+String(k);}});
        for(let round=0;round<400;round++){
          const L=round%100===0||round===399;
          const a=[];
          for(const x of arrs)a.push(drive(x,y=>y[Symbol.iterator]()));
          a.push(drive([4,5],y=>y.entries()),drive([4,5],y=>y.keys()),drive(new Uint8Array([7,8]),y=>y.values()),drive({length:2,0:'z'},y=>Array.prototype.values.call(y)),drive(new Map([[1,2]]),y=>y.values()));
          for(const k of [1,'s','s'+'',keys[0],keys[1],NaN,0,-0,1.5,'1.5',undefined,null])a.push(mget(m,k),mhas(m,k),mhas(st,k));
          for(const k of [...keys,1,'s',undefined])a.push(mget(w,k),mhas(w,k));
          for(const [o,k] of [[kid,'a'],[kid,'inherited'],[dict,'k7'],[dict,'k5'],[[1,,3],1],[[1,,3],2],['str','length'],[kid,'pg'],[kid,keys[2]]])a.push(own(o,k));
          for(const [s,i] of [['a😀b',0],['a😀b',1],['a😀b',2],['a😀b',9],['a😀b',-1],['a😀b',1.5],['a😀b','1'],['x'+round+'😀'+'y',String(round).length+1],['\ud83d',0],['a',undefined]])a.push(cp(s,i));
          for(const x of [NaN,1,1.5,'a',undefined,null,{},0/0])a.push(nan(x));
          for(const [o,k] of [[kid,'a'],[kid,'pg'],[kid,'inherited'],[kid,'nope'],[dict,'k9'],[dict,'k5'],[[5,6],1],[[5,6],'length'],[p,'zz'],[p,'q'],[kid,keys[2]],[sparse,5000000]])a.push(rg(o,k),rh(o,k));
          a.push(rx(mk(g1)),rx(mk(g1)),rx(mk(g2)),rx(mk(undefined,()=>1)),rx({x:3}),t(()=>rx(mk(()=>{throw new RangeError('g');}))));
          if(round%50===49)a.push(t(()=>mget({},1)),t(()=>mget(st,1)),t(()=>mhas(5,1)),t(()=>next({next:Array.prototype[Symbol.iterator].call([]).next})),t(()=>rg(5,'a')),t(()=>rh(undefined,'a')),t(()=>cp.call(null,Object.create({codePointAt:String.prototype.codePointAt,toString(){return 'obj'}}),0)),t(()=>own(null,'a')));
          if(L)log(round,a.join(' '));
        }
        // the array changes while it is iterated
        function grow(){const a=[1,2];let n=0;for(const it=a[Symbol.iterator]();;){const r=next(it);if(r.done)break;if(n++<5)a.push(r.value*2);if(n==3)a.length=3;}return a.join();}
        for(let i=0;i<300;i++)grow(); log(grow(),calls);
        // redefined getters are seen by optimized code
        const o=mk(g1); const r1=rx(o); Object.defineProperty(o,'x',{get:()=>'new'}); log(r1,rx(o));
        Object.defineProperty(proto,'pg',{get(){return 'changed';}}); log(rg(kid,'pg'),kid.pg);
        Array.prototype[1]='hole'; log(drive([1,,3],y=>y.values())); delete Array.prototype[1];
        out.join('\n');
        """;

    const string Expected = """
        0 1,false;2,false;3,false;undefined,true;undefinedtrue 1.5,false;undefined,false;2.5,false;undefined,true;undefinedtrue a,false;undefined,false;[object Object],false;undefined,true;undefinedtrue undefined,true;undefinedtrue undefined,false;undefined,true;undefinedtrue 1,false;2,false;undefined,false;undefined,true;undefinedtrue 9,false;8,false;undefined,true;undefinedtrue 0,4,false;1,5,false;undefined,true;undefinedtrue 0,false;1,false;undefined,true;undefinedtrue 7,false;8,false;undefined,true;undefinedtrue z,false;undefined,false;undefined,true;undefinedtrue 2,false;undefined,true;undefinedtrue one true true str true true str true true obj true false  false true nan true true zero true false zero true false f true false 0 true false  false false  false false w0 true  false sym true  false  false  false true|true false|false true|true false|false false|false true|true true|true false|false false|false 97 128512 56832   128512 128512 128512 55357 97 true false false false false false false true 5 true 5pg true 7 true  false 9 true  false 6 true 2 true pxzz true pxq false  false 2 true 2 2 two1  3 RangeError: g
        100 1,false;2,false;3,false;undefined,true;undefinedtrue 1.5,false;undefined,false;2.5,false;undefined,true;undefinedtrue a,false;undefined,false;[object Object],false;undefined,true;undefinedtrue undefined,true;undefinedtrue undefined,false;undefined,true;undefinedtrue 1,false;2,false;undefined,false;undefined,true;undefinedtrue 9,false;8,false;undefined,true;undefinedtrue 0,4,false;1,5,false;undefined,true;undefinedtrue 0,false;1,false;undefined,true;undefinedtrue 7,false;8,false;undefined,true;undefinedtrue z,false;undefined,false;undefined,true;undefinedtrue 2,false;undefined,true;undefinedtrue one true true str true true str true true obj true false  false true nan true true zero true false zero true false f true false 0 true false  false false  false false w0 true  false sym true  false  false  false true|true false|false true|true false|false false|false true|true true|true false|false false|false 97 128512 56832   128512 128512 128512 55357 97 true false false false false false false true 5 true 5pg true 7 true  false 9 true  false 6 true 2 true pxzz true pxq false  false 2 true 2 2 two1  3 RangeError: g
        200 1,false;2,false;3,false;undefined,true;undefinedtrue 1.5,false;undefined,false;2.5,false;undefined,true;undefinedtrue a,false;undefined,false;[object Object],false;undefined,true;undefinedtrue undefined,true;undefinedtrue undefined,false;undefined,true;undefinedtrue 1,false;2,false;undefined,false;undefined,true;undefinedtrue 9,false;8,false;undefined,true;undefinedtrue 0,4,false;1,5,false;undefined,true;undefinedtrue 0,false;1,false;undefined,true;undefinedtrue 7,false;8,false;undefined,true;undefinedtrue z,false;undefined,false;undefined,true;undefinedtrue 2,false;undefined,true;undefinedtrue one true true str true true str true true obj true false  false true nan true true zero true false zero true false f true false 0 true false  false false  false false w0 true  false sym true  false  false  false true|true false|false true|true false|false false|false true|true true|true false|false false|false 97 128512 56832   128512 128512 128512 55357 97 true false false false false false false true 5 true 5pg true 7 true  false 9 true  false 6 true 2 true pxzz true pxq false  false 2 true 2 2 two1  3 RangeError: g
        300 1,false;2,false;3,false;undefined,true;undefinedtrue 1.5,false;undefined,false;2.5,false;undefined,true;undefinedtrue a,false;undefined,false;[object Object],false;undefined,true;undefinedtrue undefined,true;undefinedtrue undefined,false;undefined,true;undefinedtrue 1,false;2,false;undefined,false;undefined,true;undefinedtrue 9,false;8,false;undefined,true;undefinedtrue 0,4,false;1,5,false;undefined,true;undefinedtrue 0,false;1,false;undefined,true;undefinedtrue 7,false;8,false;undefined,true;undefinedtrue z,false;undefined,false;undefined,true;undefinedtrue 2,false;undefined,true;undefinedtrue one true true str true true str true true obj true false  false true nan true true zero true false zero true false f true false 0 true false  false false  false false w0 true  false sym true  false  false  false true|true false|false true|true false|false false|false true|true true|true false|false false|false 97 128512 56832   128512 128512 128512 55357 97 true false false false false false false true 5 true 5pg true 7 true  false 9 true  false 6 true 2 true pxzz true pxq false  false 2 true 2 2 two1  3 RangeError: g
        399 1,false;2,false;3,false;undefined,true;undefinedtrue 1.5,false;undefined,false;2.5,false;undefined,true;undefinedtrue a,false;undefined,false;[object Object],false;undefined,true;undefinedtrue undefined,true;undefinedtrue undefined,false;undefined,true;undefinedtrue 1,false;2,false;undefined,false;undefined,true;undefinedtrue 9,false;8,false;undefined,true;undefinedtrue 0,4,false;1,5,false;undefined,true;undefinedtrue 0,false;1,false;undefined,true;undefinedtrue 7,false;8,false;undefined,true;undefinedtrue z,false;undefined,false;undefined,true;undefinedtrue 2,false;undefined,true;undefinedtrue one true true str true true str true true obj true false  false true nan true true zero true false zero true false f true false 0 true false  false false  false false w0 true  false sym true  false  false  false true|true false|false true|true false|false false|false true|true true|true false|false false|false 97 128512 56832   128512 128512 128512 55357 97 true false false false false false false true 5 true 5pg true 7 true  false 9 true  false 6 true 2 true pxzz true pxq false  false 2 true 2 2 two1  3 RangeError: g TypeError: m.get is not a function TypeError: m.get is not a function TypeError: m.has is not a function TypeError: Method Array Iterator.prototype.next called on incompatible receiver #<Object> TypeError: Reflect.get called on non-object TypeError: Reflect.has called on non-object 111 TypeError: Cannot convert undefined or null to object
        1,2,2 800
        2 new
        changed changed
        1,false;hole,false;3,false;undefined,true;undefinedtrue
        """;
}
