// lumen's Rust benches that hold their JavaScript inline, as one script:
//   crates/lumen/benches/engine.rs, collections.rs, array_elements.rs,
//   jit_boundaries.rs, typed_array_stores.rs, and the parse stage of internals.rs
// with the measuring method of benches/support/harness.rs: a calibrated batch
// per sample and the fastest sample per operation. engine.rs evaluates its
// source text every time (parse + run); the others define functions once and
// time calls. Rows are operations per second.
//
// Not ported: engine start-up (Engine::new, not reachable from script), the
// lexer and snapshot stages of internals.rs (lumen internals), and the
// interpreter-tier rows of typed_array_stores.rs (use the :jitless engines).
var engineCases = [];
function engineCase(group, name, op) { engineCases.push([group + "/" + name, op]); }
function evalCase(group, name, source) { engineCase(group, name, function () { return (0, eval)(source); }); }
// Setup in a scope of its own; `call` is an expression over it.
function callCase(group, name, setup, call) { engineCase(group, name, Function(setup + "\nreturn function () { return " + call + "; };")()); }

// ---- engine.rs
evalCase("engine", "fib(28)", "(function fib(n){return n<2?n:fib(n-1)+fib(n-2)})(28)");
evalCase("engine", "arith-loop-100k", "(()=>{let s=0;for(let i=0;i<100000;i++){s+=i*2-1;s^=i&7;}return s})()");
evalCase("engine", "array-ops-10k", "(()=>{let a=[];for(let i=0;i<10000;i++)a.push(i*3);let s=0;for(let i=0;i<a.length;i++)s+=a[i];return a.map(x=>x+1).filter(x=>x&1).reduce((p,c)=>p+c,0)+s;})()");
evalCase("engine", "object-props-10k", "(()=>{let o={};for(let i=0;i<10000;i++)o['k'+(i&255)]=i;let s=0;for(const k in o)s+=o[k];return s;})()");
evalCase("engine", "string-ops-5k", "(()=>{let parts=[];for(let i=0;i<5000;i++)parts.push('item-'+i);let joined=parts.join(',');return joined.split(',').filter(s=>s.length>6).length;})()");
evalCase("engine", "slice-non-ascii-200k", "(()=>{let s='\\u00e9'+'x'.repeat(200000)+'\\u2014';let n=0;for(let i=0;i<200;i++){n+=s.slice(i*900).length;n+=s.slice(i*900,i*900+8).length;}return n;})()");
evalCase("engine", "json-roundtrip", "(()=>{let o={items:[],meta:{n:0}};for(let i=0;i<1000;i++)o.items.push({id:i,name:'n'+i,ok:(i&1)===0});o.meta.n=o.items.length;let s=JSON.stringify(o);return JSON.parse(s).items.length;})()");
evalCase("engine", "regex-exec-2k", "(()=>{let re=/([a-z]+)-(\\d+)/g;let text='';for(let i=0;i<2000;i++)text+='item-'+i+' ';let n=0,m;while((m=re.exec(text))!==null)n+=m[2].length;return n;})()");
evalCase("engine", "sort-5k", "(()=>{let a=[];let x=12345;for(let i=0;i<5000;i++){x=(x*1103515245+12345)&0x7fffffff;a.push(x);}a.sort((p,q)=>p-q);return a[0]+a[a.length-1];})()");

// ---- collections.rs
[100, 1000, 10000].forEach(function (size) {
  ["Map", "Set"].forEach(function (kind) {
    var insert = kind === "Map" ? "set(i,i)" : "add(i)", lookup = kind === "Map" ? "get(i)===i" : "has(i)";
    var setup = "function build() { let c=new " + kind + "(); for(let i=0;i<" + size + ";i++) c." + insert + "; return c.size; }" +
      "let stored=new " + kind + "(); for(let i=0;i<" + size + ";i++) stored." + insert + ";" +
      "function lookup() { let hits=0; for(let i=0;i<" + size + ";i++) if(stored." + lookup + ") hits++; return hits; }";
    callCase("collections", kind + "/build/" + size, setup, "build()");
    callCase("collections", kind + "/lookup/" + size, setup, "lookup()");
  });
});

// ---- array_elements.rs
var packed = "var packed=[];for(var i=0;i<4096;i++)packed.push(i);" +
  "function packedRead(){var sum=0;for(var i=0;i<packed.length;i++)sum+=packed[i];return sum;}" +
  "function packedStore(){for(var i=0;i<packed.length;i++)packed[i]=i+1;return packed[4095];}" +
  "function packedLength(){var sum=0;for(var i=0;i<10000;i++)sum+=packed.length;return sum;}";
callCase("array_elements", "packed/read-4096", packed, "packedRead()");
callCase("array_elements", "packed/store-4096", packed, "packedStore()");
callCase("array_elements", "packed/length-10k", packed, "packedLength()");
var fill = "function fill(seal){var sum=0;for(var i=1;i<=256;i++){" +
  "var a=new Array(i).fill(i);if(seal)Object.seal(a);sum+=a[i-1];}" +
  "if(sum!==32896)throw Error('fill checksum');return sum;}";
callCase("array_elements", "packed/fill-256", fill, "fill(false)");
callCase("array_elements", "packed/fill-seal-256", fill, "fill(true)");
callCase("array_elements", "packed/push-shift-queue-256",
  "function queue(){var q=[];for(var i=0;i<256;i++)q.push(i);var sum=0;for(var i=0;i<4096;i++){q.push(i);sum+=q.shift();}return sum;}", "queue()");
callCase("array_elements", "holey/read-4096",
  "var holey=new Array(4096);for(var i=0;i<4096;i+=2)holey[i]=i;function holeyRead(){var sum=0;for(var i=0;i<holey.length;i++)sum+=holey[i]||0;return sum;}", "holeyRead()");
callCase("array_elements", "iterator/values-4096",
  "var iterable=[];for(var i=0;i<4096;i++)iterable.push(i);function iterate(){var sum=0;for(var value of iterable)sum+=value;return sum;}", "iterate()");
callCase("array_elements", "iterator/generator-4096",
  "function* range(n){for(var i=0;i<n;i++)yield i;}function drainGenerator(){var sum=0;for(var value of range(4096))sum+=value;return sum;}", "drainGenerator()");
callCase("array_elements", "typed/read-4096",
  "var typed=new Uint32Array(4096);for(var i=0;i<typed.length;i++)typed[i]=i;function typedRead(){var sum=0;for(var i=0;i<typed.length;i++)sum+=typed[i];return sum;}", "typedRead()");
var sorting = "var keys=[];for(var i=0;i<4096;i++)keys.push((i*2654435761+19)%4096);" +
  "var words=keys.map(x=>'key'+(10000+x)), ints=new Int32Array(keys);" +
  "var big=new BigInt64Array(keys.map(x=>BigInt(x)));function desc(a,b){return b-a;}";
callCase("array_elements", "sort/strings-4096", sorting, "words.toSorted()[0]");
callCase("array_elements", "sort/bigint-4096", sorting, "big.toSorted()[0]");
callCase("array_elements", "sort/int32-4096", sorting, "ints.toSorted()[0]");
callCase("array_elements", "sort/compare-4096", sorting, "keys.toSorted(desc)[0]");

// ---- jit_boundaries.rs
callCase("jit_boundaries", "polymorphic-local-props-100k",
  "const polymorphicLocalObjects=[{value:1},{a:0,value:2},{b:0,c:0,value:3},{d:0,e:0,f:0,value:4}," +
  "{g:0,h:0,i:0,j:0,value:5},{k:0,l:0,m:0,n:0,o:0,value:6},{p:0,q:0,r:0,s:0,t:0,u:0,value:7}," +
  "{v:0,w:0,x:0,y:0,z:0,aa:0,ab:0,value:8}];" +
  "function runPolymorphicLocalProps(){let sum=0;for(let i=0;i<100000;i++){" +
  "let object=polymorphicLocalObjects[i&7];sum+=object.value;}return sum;}", "runPolymorphicLocalProps()");

// ---- typed_array_stores.rs
callCase("typed_array_stores", "typed-store-u32-4096",
  "var typed=new Uint32Array(4096);function storeTyped(){for(var i=0;i<typed.length;i++)typed[i]=i+1;return typed[4095];}", "storeTyped()");
callCase("typed_array_stores", "typed-store-bigint64-4096",
  "var typed=new BigInt64Array(4096);function storeTyped(){for(var i=0;i<typed.length;i++)typed[i]=BigInt(i);return typed[4095];}", "storeTyped()");
callCase("typed_array_stores", "dataview-set-u16-le-4096",
  "var view=new DataView(new ArrayBuffer(8192));function storeView(){for(var i=0;i<4096;i++)view.setUint16(i*2,i,true);return view.getUint16(8190,true);}", "storeView()");
callCase("typed_array_stores", "dataview-set-u16-be-4096",
  "var view=new DataView(new ArrayBuffer(8192));function storeView(){for(var i=0;i<4096;i++)view.setUint16(i*2,i,false);return view.getUint16(8190,false);}", "storeView()");
callCase("typed_array_stores", "dataview-set-bigint64-be-4096",
  "var view=new DataView(new ArrayBuffer(32768));function storeView(){for(var i=0;i<4096;i++)view.setBigInt64(i*8,BigInt(i),false);return view.getBigInt64(32760,false);}", "storeView()");

// ---- internals.rs: its two sources, compiled with Function. A different
// trailing comment each time keeps the engines' compilation caches out.
var kitchenSink = "class Point{constructor(x,y){this.x=x;this.y=y;}dist(){return Math.hypot(this.x,this.y);}}\n" +
  "const pts=Array.from({length:100},(_,i)=>new Point(i,i*2));\n" +
  "async function sum(xs){let t=0;for await(const x of xs)t+=x;return t;}\n" +
  "const f=(a,b=1,...rest)=>a+b+rest.reduce((p,c)=>p+c,0);\n" +
  "const {a,b,...c}={a:1,b:2,d:3,e:4};\n" +
  "const g=function*(){yield* [1,2,3];};\n" +
  "for(const p of pts){if(p.dist()>10)break;}\n";
var large = "";
for (var n = 0; n < 500; n++)
  large += "function handler" + n + "(req, res) {\n  const id = req.params.id * " + n + " + 1;\n" +
    "  const items = req.body.items.filter(x => x.kind === 'a" + n + "');\n" +
    "  return res.json({ id, count: items.length, ok: id > " + n + " });\n}\n";
var salt = 0;
engineCase("internals", "parse/kitchen-sink", function () { return typeof Function(kitchenSink + "//" + salt++); });
engineCase("internals", "parse/large-500fn", function () { return typeof Function(large + "//" + salt++); });

function engineMeasure(op) {
  function batch(iters) { var start = nowMs(); for (var i = 0; i < iters; i++) op(); return nowMs() - start; }
  var targetMs = 25, iters = 1;
  for (;;) {
    var elapsed = batch(iters);
    if (elapsed >= targetMs || iters >= 1e9) break;
    iters = Math.ceil(iters * Math.min(1000, Math.max(2, targetMs / Math.max(elapsed, 0.001))));
  }
  // Compiles finish, the installed code runs, .NET re-tiers it (the skill's rule).
  waitForCompilations(); batch(iters); batch(iters); waitForCompilations(); settle();
  var best = Infinity;
  for (var s = 0; s < 10; s++) best = Math.min(best, batch(iters) / iters);
  return best;
}
function engineRun(group) {
  engineCases.forEach(function (c) {
    if (c[0].slice(0, c[0].indexOf("/")) !== group) return;
    var name = "engine.js/" + c[0], check;
    for (var i = 0; i < 5; i++) check = c[1]();
    lumenPrint(name + "(Score): " + 1000 / engineMeasure(c[1]));
    lumenPrint("@check " + name + "\t" + String(check));
  });
}
