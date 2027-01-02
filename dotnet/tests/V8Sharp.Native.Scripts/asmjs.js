// asm.js modules, which run as WebAssembly if they validate: division, conversions, heap accesses over the end, Math,
// function tables. Prints what the same code gives as JavaScript.
const out = typeof print === 'function' ? print : console.log;
function source(directive) {
  const unary = ['acos', 'asin', 'atan', 'cos', 'sin', 'tan', 'exp', 'log', 'ceil', 'floor', 'sqrt', 'abs'];
  return `(function Module(stdlib, foreign, heap) {
  ${directive}
  var i8 = new stdlib.Int8Array(heap), u8 = new stdlib.Uint8Array(heap), i16 = new stdlib.Int16Array(heap), u16 = new stdlib.Uint16Array(heap);
  var i32 = new stdlib.Int32Array(heap), u32 = new stdlib.Uint32Array(heap), f32 = new stdlib.Float32Array(heap), f64 = new stdlib.Float64Array(heap);
  var fround = stdlib.Math.fround, imul = stdlib.Math.imul, min = stdlib.Math.min, atan2 = stdlib.Math.atan2, pow = stdlib.Math.pow;
  ${unary.map(n => `var ${n} = stdlib.Math.${n};`).join(' ')}
  var host = foreign.host, total = 0, sum = 0.5;
  function divs(a, b) { a = a | 0; b = b | 0; return ((a | 0) / (b | 0)) | 0; }
  function divu(a, b) { a = a | 0; b = b | 0; return ((a >>> 0) / (b >>> 0)) | 0; }
  function rems(a, b) { a = a | 0; b = b | 0; return ((a | 0) % (b | 0)) | 0; }
  function remu(a, b) { a = a | 0; b = b | 0; return ((a >>> 0) % (b >>> 0)) | 0; }
  function div7(a) { a = a | 0; return ((a | 0) / 7) | 0; }
  function rem8(a) { a = a | 0; return ((a >>> 0) % 8) | 0; }
  function divm1(a) { a = a | 0; return ((a | 0) / -1) | 0; }
  function div0(a) { a = a | 0; return ((a | 0) / 0) | 0; }
  function mod(a, b) { a = +a; b = +b; return +(a % b); }
  function power(a, b) { a = +a; b = +b; return +pow(a, b); }
  function angle(a, b) { a = +a; b = +b; return +atan2(a, b); }
  function toint(a) { a = +a; return ~~a | 0; }
  function single(a) { a = fround(a); return ~~a | 0; }
  function least(a, b) { a = +a; b = +b; return +min(a, b); }
  ${unary.map(n => `function ${n}1(x) { x = +x; return +${n}(x); }`).join('\n  ')}
  function store(at, v, d) {
    at = at | 0; v = v | 0; d = +d;
    i8[at >> 0] = v; u8[(at + 1) >> 0] = v; i16[at >> 1] = v; u16[(at + 2) >> 1] = v; i32[at >> 2] = v; u32[(at + 4) >> 2] = v;
    f32[at >> 2] = fround(d); f64[at >> 3] = d;
  }
  function chained(at, v) { at = at | 0; v = v | 0; var t = 0; t = i8[at >> 0] = v; return (i32[(at + 4) >> 2] = t) | 0; }
  function load(at) {
    at = at | 0; var h = 0;
    h = imul(h ^ (i8[at >> 0] | 0), 16777619) | 0; h = imul(h ^ (u8[at >> 0] | 0), 16777619) | 0;
    h = imul(h ^ (i16[at >> 1] | 0), 16777619) | 0; h = imul(h ^ (u16[at >> 1] | 0), 16777619) | 0;
    h = imul(h ^ (i32[at >> 2] | 0), 16777619) | 0; h = imul(h ^ (u32[at >> 2] | 0), 16777619) | 0;
    return h | 0;
  }
  function loadd(at) { at = at | 0; return +(f64[at >> 3]); }
  function loadf(at) { at = at | 0; return fround(f32[at >> 2]); }
  function fixed() { i32[1024 >> 2] = 77; i8[1024] = 5; return (i32[256] | 0) + (i32[99999999] | 0) | 0; }
  function one(x) { x = x | 0; total = total + x | 0; return total | 0; }
  function two(x) { x = x | 0; return host(x | 0) | 0; }
  function three(x) { x = x | 0; sum = sum * 1.5 + +(x | 0); return ~~sum | 0; }
  function table(f, x) { f = f | 0; x = x | 0; return functions[f & 3](x | 0) | 0; }
  function primes(n) {
    n = n | 0; var i = 0, j = 0, c = 0;
    for (i = 2; (i | 0) < (n | 0); i = i + 1 | 0) u8[i >> 0] = 1;
    for (i = 2; (i | 0) < (n | 0); i = i + 1 | 0) {
      if (!(u8[i >> 0] | 0)) continue;
      c = c + 1 | 0;
      for (j = i + i | 0; (j | 0) < (n | 0); j = j + i | 0) u8[j >> 0] = 0;
    }
    switch (c & 3) { case 0: return c | 0; case 1: c = c + 1000 | 0; break; case 2: c = c + 2000 | 0; break; default: c = -c | 0; }
    return c | 0;
  }
  function deep(n) { n = n | 0; if (!n) return 0; return (deep(n - 1 | 0) | 0) + 1 | 0; }
  var functions = [one, two, three, one];
  return { divs: divs, divu: divu, rems: rems, remu: remu, div7: div7, rem8: rem8, divm1: divm1, div0: div0, mod: mod, power: power, angle: angle, toint: toint,
    single: single, least: least, ${unary.map(n => `${n}1: ${n}1`).join(', ')}, store: store, chained: chained, load: load, loadd: loadd, loadf: loadf, fixed: fixed, table: table, primes: primes, deep: deep };
})`;
}
function run(directive) {
  const lines = [], heap = new ArrayBuffer(0x10000);
  const e = (0, eval)(source(directive))(globalThis, { host: x => x * 3 - 1 }, heap);
  const ints = [0, 1, -1, 2, 7, -8, 127, 255, 65535, 65536, 0x7fffffff, -0x80000000, 1234567, -7654321];
  const numbers = [0, -0, 1, -1, 0.5, -0.5, 2.5, 1e-310, 1e9, 2147483647.5, 2147483648, -2147483649, 4294967296.5, 9007199254740993, 9223372036854775808, -9223372036854775808, 1e19, -1e19, 3.7e25, 1e300, Infinity, -Infinity, NaN];
  const show = v => Object.is(v, -0) ? '-0' : String(v);
  for (const f of ['divs', 'divu', 'rems', 'remu']) lines.push(f + ' ' + ints.map(a => ints.map(b => show(e[f](a, b)))));
  for (const f of ['div7', 'rem8', 'divm1', 'div0', 'load', 'loadd']) lines.push(f + ' ' + ints.map(a => show(e[f](a))));
  for (const f of ['mod', 'power', 'angle', 'least']) lines.push(f + ' ' + numbers.map(a => numbers.map(b => show(e[f](a, b)))));
  for (const f of ['toint', 'single', 'acos1', 'asin1', 'atan1', 'cos1', 'sin1', 'tan1', 'exp1', 'log1', 'ceil1', 'floor1', 'sqrt1', 'abs1']) lines.push(f + ' ' + numbers.map(a => show(e[f](a))));
  const memory = [];
  for (const at of [0, 8, 4097, 0xfff0, 0xfff8, 0xfffc, 0xffff, 0x10000, 0x10008, -8, -1, 0x7ffffff0]) for (const v of ints) {
    e.store(at, v, v * 1.1);
    memory.push(e.load(at), e.load(at + 4), e.loadd(at), e.loadf(at), e.chained(at, v), e.load(at + 4));
  }
  lines.push('memory ' + memory.map(show));
  lines.push('fixed ' + e.fixed() + ' table ' + Array.from({ length: 40 }, (_, i) => e.table(i, i * 7)) + ' primes ' + [e.primes(100), e.primes(1000), e.primes(5000), e.primes(7919)] + ' deep ' + e.deep(1000));
  try { e.deep(100000000); } catch (x) { lines.push(x instanceof RangeError ? x.message : 'not a RangeError'); }
  return lines;
}
const validated = run('"use asm";'), plain = run('');
let wrong = 0;
for (let i = 0; i < plain.length; i++) if (validated[i] !== plain[i]) { wrong++; out('asm.js:     ' + validated[i].slice(0, 1500)); out('JavaScript: ' + plain[i].slice(0, 1500)); }
out(plain.length + ' lines, ' + wrong + ' different');
