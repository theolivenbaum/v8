// Small operations that compiled code does itself: strings, contexts, closures, arrays, instanceof
let h = 0; const mix = v => { const s = typeof v === 'symbol' ? 'sym' : typeof v + ':' + (Object.is(v, -0) ? '-0' : String(v)); for (let i = 0; i < s.length; i++) h = h * 31 + s.charCodeAt(i) | 0; };
const base = 'The quick brown fox, jumps over \u0100\xff the lazy dog', cons = base + '|' + base, flat = cons.slice(0), part = base.slice(4, 40); flat.charCodeAt(3);
const strs = ['', 'a', '\u0101', 'ab', 'abc', 'abd', 'a' + 'bc', base, part, flat, cons, ('x' + Date).slice(0, 1) + 'bc', 'fox', 'foxes', base.slice(16, 19), 'z'.repeat(70), 'z'.repeat(69) + 'y', 'z'.repeat(35) + 'z'.repeat(35), 'The quick bro', 'The quick brown'];
const nums = [0, 1, 2, 3, 5, 12, 13, 14, 20, 100, -1, -2, -3, -13, -14, -100];
function slice(s, a, b) { return s.slice(a, b); } function sub(s, a, b) { return s.substring(a, b); } function eq(a, b) { return a === b; } function seq(a, b) { return a == b; }
function at(s, i) { return s.charAt(i); } function ix(s, i) { return s[i]; } function add(a, b) { return a + b; }
for (let r = 0; r < 12; r++) for (const s of strs) { for (const a of nums) { mix(at(s, a)); mix(ix(s, a)); for (const b of nums) { mix(slice(s, a, b)); mix(sub(s, a, b)); } } for (const t of strs) { mix(eq(s, t)); mix(seq(s, t)); mix(add(s, t)); mix(eq(slice(s, 0, 5), slice(t, 0, 5))); mix(add(s, t).length); } }
const any = [undefined, null, true, false, 0, -0, 1, 1.5, NaN, 2 ** 31, 1 + 0.5 - 0.5, 'a', '1', '', 10n, 2n ** 70n, 2n ** 70n + 0n, Symbol.iterator, {}, [], base, cons];
for (let r = 0; r < 200; r++) for (const a of any) for (const b of any) mix(eq(a, b));
// contexts and closures
function make(n) { let x = n, y = [n]; return { inc: () => ++x, get: () => x + y.length, deep: k => () => x + k + n }; }
let sum = 0; for (let i = 0; i < 30000; i++) { const o = make(i); o.inc(); const d = o.deep(i & 7); sum = sum + o.get() + d() | 0; if ((i & 1023) === 0) { function named() { } d.extra = i; sum += d.extra + named.name.length + (typeof named.prototype === 'object'); } } mix(sum);
// arrays
function push(a, v) { a.push(v); return a.length; } function pop(a) { return a.pop(); }
const frozen = Object.freeze([1, 2]), lit = () => [1, 2, 3];
for (let i = 0; i < 20000; i++) { const a = lit(), d = [1.5, 2.5], o = ['x', {}], e = [], hole = [1, , 3]; push(a, i); mix(pop(a)); mix(pop(a)); push(d, .5); mix(pop(d)); push(o, 'y'); mix(pop(o)); mix(pop(e)); push(e, 1); mix(e.length); pop(hole); mix(pop(hole)); push(hole, 'q'); if (i % 1000 === 0) { mix(JSON.stringify([a, d, o, e, hole])); try { push(frozen, 3); } catch (x) { mix(x.message); } try { pop(frozen); } catch (x) { mix(x.message); } } }
// instanceof
class A { } class B extends A { } function F() { } const objs = [new A, new B, new F, Object.create(null), Object.create(new B), new Proxy(new B, {}), 1, 'a', undefined, null, {}, []];
function io(o, C) { return o instanceof C; }
function ia(o) { return o instanceof A; } function ib(o) { return o instanceof B; } function ifn(o) { return o instanceof F; }
for (let i = 0; i < 20000; i++) for (const o of objs) { sum += ia(o) + 2 * ib(o) + 4 * ifn(o); if (i % 100 === 0) for (const C of [A, B, F, Object, Array]) mix(io(o, C)); } mix(sum);
F.prototype = A.prototype; for (const o of objs) mix(ifn(o));
// new strings as property keys
function keys(pre, text) { const o = {}, m = new Map; for (let i = 0; i + 15 < text.length; i++) for (const k of [pre + text.slice(i, i + 4), pre + text.slice(i, i + 14), text.slice(i, i + 3), text.slice(i, i + 15), text.substring(i, i + 7)]) { o[k] = (o[k] || 0) + 1; m.set(k, (m.get(k) || 0) + 1); } return [JSON.stringify(o), JSON.stringify([...m])]; }
for (let i = 0; i < 300; i++) for (const t of keys('$' + (i & 3) + 'prefix that is long', base + i + base)) mix(t);
console.log(h);
