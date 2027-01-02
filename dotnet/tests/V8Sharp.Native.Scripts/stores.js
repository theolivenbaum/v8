// Stores to objects of many shapes, changing while compiled code runs
const out = []; const p = x => out.push(String(x));
const log = console.log;
function named(o, v) { o.foo = v; } function named2(o, v) { o.bar = v; o.baz = v; } function keyed(o, k, v) { o[k] = v; }
function strict(o, k, v) { 'use strict'; o[k] = v; }
function shape(i) { const o = {}; for (let j = 0; j < i % 23; j++) o['p' + (i % 7) + j] = j; return o; }
const show = o => { const d = Object.getOwnPropertyDescriptors(o); return Reflect.ownKeys(d).map(k => String(k) + '=' + (d[k].get || d[k].set ? 'acc' : typeof d[k].value === 'object' && d[k].value ? 'obj' : Object.is(d[k].value, -0) ? '-0' : String(d[k].value)) + (d[k].writable ? 'w' : '') + (d[k].enumerable ? 'e' : '')).join(','); };
const vals = [1, 'str', 1.5, null, undefined, { a: 1 }, [1], -0, true, 2 ** 40, NaN, shape(3), () => 1, Symbol.iterator, 7];
const keys = ['a', 'b', 'foo', 'bar', 'length', 'toString', '__proto__x', 'then', Symbol.for('s'), '3', 'constructor', 'p10', 'p11'];
function round(tag, n) {
  let h = 0; const add = s => { for (let i = 0; i < s.length; i++) h = h * 31 + s.charCodeAt(i) | 0; };
  for (let r = 0; r < n; r++) for (let i = 0; i < 60; i++) {
    const o = shape(i), v = vals[(i + r) % vals.length];
    named(o, v); named(o, vals[r % vals.length]); named2(o, v);
    for (let q = 0; q < 4; q++) { const k = keys[(i * 3 + r + q) % keys.length]; keyed(o, k, vals[(r + q) % vals.length]); try { strict(o, k, v); } catch (e) { add(e.message); } }
    add(show(o));
  }
  p(tag + ' ' + h);
}
round('a', 120);
const arrs = () => [[1, 2, 3], [1, , 3], ['a', {}], [1.5, 2.5], Object.freeze([1, 2]), Object.seal([1, 2]), new Int8Array(3), { 0: 1, 1: 2 }, { length: 2 }, (function () { return arguments; })(1, 2, 3), new Array(10), [], Object.preventExtensions([5, 6]), new Proxy([1, 2], {})];
function elems(tag, n) { let h = ''; for (let r = 0; r < n; r++) { h = ''; arrs().forEach((a, i) => { for (let k = 0; k < 4; k++) { const v = vals[(i + k + r % 5) % vals.length]; if (a instanceof Int8Array && typeof v === 'symbol') continue; keyed(a, k, v); keyed(a, k, k); if (r % 3) keyed(a, '1', 'one'); keyed(a, -1, 4); keyed(a, 1.5, 5); } h += show(a) + a.length + ';'; }); if (r > n - 15) p(tag + h); } }
elems('b', 300);
function lit() { return [1, 2, 3]; } let sum = 0; for (let i = 0; i < 3000; i++) { const a = lit(); keyed(a, i % 3, i); sum += a[0] + a[1] + a[2]; } p(sum);
// Prototypes that get in the way, and out again.
const proto = {}; const kid = i => { const o = Object.create(proto); for (let j = 0; j < i % 13; j++) o['q' + j] = j; return o; };
let seen = 0; function kids(tag) { let h = ''; for (let r = 0; r < 40; r++) for (let i = 0; i < 13; i++) { const o = kid(i); named(o, r); keyed(o, 'bar', r); keyed(o, 'foo', r + 1); h = (h + show(o) + seen).slice(-300); } p(tag + h); }
kids('c'); Object.defineProperty(proto, 'foo', { set(v) { seen += v; }, configurable: true }); kids('d'); delete proto.foo; kids('e');
Object.defineProperty(proto, 'bar', { value: 1, writable: false, configurable: true }); kids('f'); delete proto.bar; kids('g');
Object.defineProperty(Object.prototype, 'foo', { set(v) { seen = (seen + typeof v).length; }, configurable: true }); kids('h'); round('i', 20); delete Object.prototype.foo; kids('j'); round('k', 20);
const fr = []; for (let i = 0; i < 40; i++) { const o = shape(i); o.foo = 1; if (i % 4 == 0) Object.freeze(o); if (i % 4 == 1) Object.defineProperty(o, 'foo', { writable: false }); if (i % 4 == 2) Object.preventExtensions(o); fr.push(o); }
for (let r = 0; r < 100; r++) for (const o of fr) { named(o, r); keyed(o, 'bar', r); try { strict(o, 'foo', r); } catch (e) { if (r == 99) p(e.message); } } p(fr.map(show).join('|'));
function Cls(v) { this.x = v; } const cs = []; for (let i = 0; i < 2000; i++) { const o = shape(i); keyed(o, 'child', i < 1000 ? new Cls(i) : i < 1500 ? shape(i) : i); cs.push(o); } function get(o) { return typeof o.child; } p(cs.map(get).join().length);
const res = out.join('\n'); log(out.length + ' ' + [...res].reduce((h, c) => h * 31 + c.charCodeAt(0) | 0, 0)); if (globalThis.SHOW) log(res);
