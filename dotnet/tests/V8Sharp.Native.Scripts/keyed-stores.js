// keyed stores of new names
let h=0; const mix=v=>{const s=String(v);for(let i=0;i<s.length;i++)h=h*31+s.charCodeAt(i)|0};
function put(o,k,v){o[k]=v}
function strict(o,k,v){'use strict';try{o[k]=v}catch(e){mix(e.message)}}
const proto={get g(){return 1},set s(v){mix('set'+v)},ro:1}; Object.defineProperty(proto,'ro',{value:5,writable:false});
const dproto=Object.create(null); for(let i=0;i<50;i++)dproto['d'+i]=i; delete dproto.d3; Object.defineProperty(dproto,'d7',{writable:false}); Object.defineProperty(dproto,'d8',{set(v){mix('d8'+v)}});
for(let r=0;r<60;r++)for(const mk of [()=>({}),()=>Object.create(null),()=>Object.create(proto),()=>Object.create(Object.create(dproto)),()=>[],()=>function(){},()=>Object.preventExtensions({a:1}),()=>Object.seal({a:1}),()=>Object.freeze({a:1}),()=>new Proxy({},{set(t,k,v){t[k]=v;return true}}),()=>{class A{static x=1}return A},()=>new Map,()=>new Int8Array(3),()=>Object.create(new Int8Array(3)),()=>{const a=new Int8Array(3);a.q=1;delete a.q;return a},()=>Object.create([1,2]),()=>Object.create(new Proxy({},{set(t,k,v,rc){mix('ps'+String(k));return Reflect.set(t,k,v,rc)}}))]){
  const o=mk(), sy=Symbol('q');
  for(const f of [put,strict]) for(const k of ['a','b','g','s','ro','d3','d7','d8','d9','__proto__x','1','-1','01','1e3','length','constructor','toString',sy,Symbol.toStringTag,Symbol.toPrimitive,...Array.from({length:f===put?40:3},(_,i)=>'k'+r%3+'_'+i)]) { if(o instanceof Function&&k==='length')continue; if(typeof k==='symbol'&&k!==sy&&r%5)continue; if(k===Symbol.toPrimitive)f(o,k,undefined);else f(o,k,k===Symbol.toStringTag?'T':r) }
  delete o.b; put(o,'b',2); put(o,'z'+r,3); for(let i=0;i<30;i++)put(o,'w'+i,i);
  mix(Object.keys(o).join()); mix(Reflect.ownKeys(o).length); for(const k in o)mix(k); mix(JSON.stringify(o)); mix(Object.prototype.toString.call(o)); mix(o.b+'|'+o.w7);
}
(globalThis.print??console.log)(h);
