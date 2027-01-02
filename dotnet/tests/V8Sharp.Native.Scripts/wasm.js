// Every numeric WebAssembly instruction on edge values, with its operands in parameters, as constants and computed;
// loads, stores, branches, tables, many locals and values. Prints a digest per group: the same as real V8's.
const out = typeof print === 'function' ? print : console.log;
const I = 0x7f, L = 0x7e, F = 0x7d, D = 0x7c;
const uleb = n => { const r = []; n = BigInt(n); do { let b = Number(n & 127n); n >>= 7n; if (n) b |= 128; r.push(b); } while (n); return r; };
const sleb = n => { const r = []; n = BigInt(n); for (;;) { const b = Number(n & 127n); n >>= 7n; if (n === 0n && !(b & 64) || n === -1n && (b & 64)) { r.push(b); return r; } r.push(b | 128); } };
const vec = a => [...uleb(a.length), ...a.flat(Infinity)];
const section = (id, body) => [id, ...uleb(body.length), ...body];
const str = s => vec([...s].map(c => c.charCodeAt(0)));
// functions: {params, results, locals, body}
function build(functions, { memory = [1, 3], table = null, globals = [] } = {}) {
  const types = functions.map(f => [0x60, ...vec(f.params), ...vec(f.results)]);
  const bytes = [0, 0x61, 0x73, 0x6d, 1, 0, 0, 0,
    ...section(1, vec(types)), ...section(3, vec(functions.map((_, i) => uleb(i)))),
    ...(table ? section(4, [1, 0x70, 0, ...uleb(table.length)]) : []),
    ...section(5, [1, 1, ...uleb(memory[0]), ...uleb(memory[1])]),
    ...(globals.length ? section(6, vec(globals)) : []),
    ...section(7, vec(functions.map((_, i) => [...str('f' + i), 0, ...uleb(i)]))),
    ...(table ? section(9, [1, 0, 0x41, 0, 0x0b, ...vec(table.map(uleb))]) : []),
    ...section(10, vec(functions.map(f => { const b = [...vec((f.locals || []).map(([n, t]) => [...uleb(n), t])), ...f.body.flat(Infinity), 0x0b]; return [...uleb(b.length), ...b]; })))];
  return new WebAssembly.Instance(new WebAssembly.Module(new Uint8Array(bytes))).exports;
}
const view = new DataView(new ArrayBuffer(8));
const constant = (t, v) => {
  if (t === I) return [0x41, ...sleb(v)];
  if (t === L) return [0x42, ...sleb(v)];
  if (t === F) { view.setFloat32(0, v, true); return [0x43, ...new Uint8Array(view.buffer, 0, 4)]; }
  view.setFloat64(0, v, true); return [0x44, ...new Uint8Array(view.buffer, 0, 8)];
};
const edge = {
  [I]: [0, 1, -1, 2, 7, 31, 32, 33, 127, 128, 255, 256, 32767, 32768, 65535, 65536, 0x7fffffff, -0x80000000, -0x7fffffff, 1234567, -7],
  [L]: [0n, 1n, -1n, 2n, 7n, 31n, 63n, 64n, 65n, 128n, 32768n, 0x7fffffffn, 0x80000000n, 0xffffffffn, 0x100000000n, -0x80000000n, 0x7fffffffffffffffn, -0x8000000000000000n, -0x7fffffffffffffffn, 1234567890123n, -7n, 0x8000000000000401n - (1n << 64n)],
  [F]: [0, -0, 1, -1, 0.5, -0.5, 1.5, 2.5, -2.5, 0.99999994, 2147483520, 2147483648, -2147483648, 4294967040, 4294967296, 9223371487098961920, 9223372036854775808, -9223372036854775808, 18446742974197923840, 18446744073709551616, 1e38, 1e-40, Infinity, -Infinity, NaN],
  [D]: [0, -0, 1, -1, 0.5, -0.5, 1.5, 2.5, -2.5, 0.9999999999999999, 2147483647, 2147483647.5, 2147483648, -2147483648, -2147483648.9, -2147483649, 4294967295, 4294967295.9, 4294967296, 9223372036854774784, 9223372036854775808, -9223372036854775808, 18446744073709549568, 18446744073709551616, 1e300, 1e-310, Infinity, -Infinity, NaN],
};
const show = v => typeof v === 'number' ? Object.is(v, -0) ? '-0' : String(v) : typeof v === 'bigint' ? v + 'n' : String(v);
const call = (f, ...a) => { try { return show(f(...a)); } catch (e) { return e.message; } };
let digest = 0, count = 0;
const add = s => { for (let i = 0; i < s.length; i++) digest = Math.imul(digest ^ s.charCodeAt(i), 16777619) >>> 0; count++; };
const group = name => { out(name, count, digest.toString(16)); digest = count = 0; };

const ops = [];
const range = (from, to, params, result) => { for (let o = from; o <= to; o++) ops.push({ op: [o], params, result }); };
range(0x45, 0x45, [I], I); range(0x46, 0x4f, [I, I], I); range(0x50, 0x50, [L], I); range(0x51, 0x5a, [L, L], I);
range(0x5b, 0x60, [F, F], I); range(0x61, 0x66, [D, D], I); range(0x67, 0x69, [I], I); range(0x6a, 0x78, [I, I], I);
range(0x79, 0x7b, [L], L); range(0x7c, 0x8a, [L, L], L); range(0x8b, 0x91, [F], F); range(0x92, 0x98, [F, F], F);
range(0x99, 0x9f, [D], D); range(0xa0, 0xa6, [D, D], D);
for (const [o, p, r] of [[0xa7, L, I], [0xa8, F, I], [0xa9, F, I], [0xaa, D, I], [0xab, D, I], [0xac, I, L], [0xad, I, L], [0xae, F, L], [0xaf, F, L], [0xb0, D, L], [0xb1, D, L],
  [0xb2, I, F], [0xb3, I, F], [0xb4, L, F], [0xb5, L, F], [0xb6, D, F], [0xb7, I, D], [0xb8, I, D], [0xb9, L, D], [0xba, L, D], [0xbb, F, D], [0xbc, F, I], [0xbd, D, L], [0xbe, I, F], [0xbf, L, D],
  [0xc0, I, I], [0xc1, I, I], [0xc2, L, L], [0xc3, L, L], [0xc4, L, L]]) range(o, o, [p], r);
for (let k = 0; k < 8; k++) ops.push({ op: [0xfc, k], params: [k & 2 ? D : F], result: k & 4 ? L : I });
const zero = t => constant(t, t === L ? 0n : 0), plus = { [I]: 0x6a, [L]: 0x7c, [F]: 0x92, [D]: 0xa0 };
// (x + -0 keeps x)
const computed = (t, i) => [0x20, i, ...(t === F || t === D ? constant(t, -0) : zero(t)), plus[t]];
for (const { op, params, result } of ops) {
  const n = params.length, values = edge[params[0]];
  const e = build([
    { params, results: [result], body: [params.map((_, i) => [0x20, i]), op] },
    { params, results: [result], body: [params.map((t, i) => computed(t, i)), op] },
    { params, results: [result], body: [computed(params[0], 0), params.slice(1).map((t, i) => [0x20, i + 1]), op] },
    { params, results: [result], body: [params.map((t, i) => i ? computed(t, i) : [0x20, i]), op] },
    // The result as a condition, and in a loop, where the operands are in registers.
    { params, results: [I], body: [params.map((_, i) => [0x20, i]), op, { [I]: [], [L]: [0xa7], [F]: [0xfc, 0], [D]: [0xfc, 2] }[result], 0x04, I, 0x41, 1, 0x05, 0x41, 2, 0x0b] },
    { params, results: [result], locals: [[1, I], [1, result]], body: [0x03, 0x40, params.map((_, i) => [0x20, i, 0x20, i, 0x1a]), op, 0x21, n + 1, 0x20, n, 0x41, 1, 0x6a, 0x22, n, 0x41, 3, 0x48, 0x0d, 0, 0x0b, 0x20, n + 1] },
  ]);
  for (const a of values) for (const b of n === 2 ? values : [0]) for (let f = 0; f < 6; f++) add(call(e['f' + f], a, b));
  if (n === 2) {
    const some = values.filter((_, i) => i % 2 === 0 || i < 4);
    const functions = [];
    for (const b of some) functions.push({ params: [params[0]], results: [result], body: [0x20, 0, constant(params[1], b), op] }, { params: [params[0]], results: [result], body: [constant(params[1], b), 0x20, 0, op] });
    const c = build(functions);
    for (let f = 0; f < functions.length; f++) for (const a of values) add(call(c['f' + f], a));
  }
}
group('numeric');

// Loads and stores of each kind, at and over the end.
const loads = [[0x28, I], [0x29, L], [0x2a, F], [0x2b, D], [0x2c, I], [0x2d, I], [0x2e, I], [0x2f, I], [0x30, L], [0x31, L], [0x32, L], [0x33, L], [0x34, L], [0x35, L]];
const stores = [[0x36, I], [0x37, L], [0x38, F], [0x39, D], [0x3a, I], [0x3b, I], [0x3c, L], [0x3d, L], [0x3e, L]];
const at = [0, 1, 7, 65520, 65528, 65529, 65532, 65533, 65534, 65535, 65536, -1, -8, 0x7fffffff];
for (const offset of [0, 3, 65528, 0x7ffffff0, 0xfffffff8]) {
  const functions = [];
  for (const [o, t] of stores) functions.push({ params: [I, t], results: [], body: [0x20, 0, 0x20, 1, o, 0, uleb(offset)] });
  for (const [o, t] of loads) functions.push({ params: [I], results: [t], body: [0x20, 0, o, 0, uleb(offset)] });
  for (const [o, t] of loads) for (const a of [0, 65520, 65535, -4]) functions.push({ params: [], results: [t], body: [constant(I, a), o, 0, uleb(offset)] });
  const e = build(functions);
  stores.forEach(([, t], i) => { for (const a of at) for (const v of edge[t].slice(2, 20)) { add(call(e['f' + i], a, v)); loads.forEach((_, j) => add(call(e['f' + (stores.length + j)], a))); } });
  for (let i = stores.length + loads.length; i < functions.length; i++) add(call(e['f' + i]));
}
group('memory');

// More values and locals than registers, across calls, branches and blocks with results.
{
  const many = t => {
    const f = [];
    for (let i = 0; i < 12; i++) f.push([0x20, 0, constant(t, t === L ? BigInt(i + 2) : i + 2), { [I]: 0x6c, [L]: 0x7e, [F]: 0x94, [D]: 0xa2 }[t]]);
    f.push([0x20, 0, 0x10, 1]);
    for (let i = 0; i < 12; i++) f.push({ [I]: 0x6b, [L]: 0x7d, [F]: 0x93, [D]: 0xa1 }[t]);
    return f;
  };
  for (const t of [I, L, F, D]) {
    const e = build([{ params: [t], results: [t], body: many(t) }, { params: [t], results: [t], locals: [[20, t]], body: [
      Array.from({ length: 20 }, (_, i) => [0x20, i, 0x20, 0, plus[t], 0x21, i + 1]), Array.from({ length: 20 }, (_, i) => [0x20, i + 1]), Array(19).fill(plus[t])] }]);
    for (const v of edge[t]) add(call(e.f0, v)), add(call(e.f1, v));
  }
  // br_table with and without a value; blocks with parameters and several results; select; nested calls.
  const e = build([
    { params: [I], results: [I], body: [0x02, 0x40, 0x02, 0x40, 0x02, 0x40, 0x02, 0x40, 0x20, 0, 0x0e, 6, 0, 1, 1, 2, 3, 0, 2, 0x0b, 0x41, 10, 0x0f, 0x0b, 0x41, 20, 0x0f, 0x0b, 0x41, 30, 0x0f, 0x0b, 0x41, 40] },
    { params: [I], results: [I], body: [0x41, 5, 0x02, I, 0x02, I, 0x41, 7, 0x20, 0, 0x0e, 2, 0, 1, 2, 0x0b, 0x41, 100, 0x6a, 0x0b, 0x6a] },
    { params: [I, I], results: [I, I], body: [0x20, 0, 0x20, 1, 0x02, 2, 0x20, 0, 0x0d, 0, 0x1a, 0x41, 9, 0x0b] },
    { params: [I, D, D], results: [D], body: [0x20, 1, 0x20, 2, 0x20, 0, 0x1b, 0x20, 2, 0x20, 1, 0x20, 1, 0x20, 2, 0x63, 0x1b, 0xa1] },
    { params: [I, L], results: [L], body: [0x42, 3, 0x20, 1, 0x20, 0, 0x45, 0x1b] },
    // swap in a loop with parameters: fibonacci
    { params: [I], results: [I], locals: [[1, I]], body: [0x41, 0, 0x41, 1, 0x03, 2, 0x22, 1, 0x6a, 0x20, 1, 0x20, 0, 0x41, 1, 0x6b, 0x22, 0, 0x0d, 0, 0x0b, 0x1a] },
    { params: [I], results: [I], body: [0x20, 0, 0x10, 2 + 4 + 1] },
    { params: [I], results: [I], body: [0x20, 0, 0x45, 0x04, I, 0x41, 0, 0x05, 0x20, 0, 0x41, 1, 0x6b, 0x10, 7, 0x20, 0, 0x6a, 0x0b] },
    { params: [I], results: [I], body: [0x41, 33, 0x20, 0, 0x11, 0, 0, 0x41, 21, 0x20, 0, 0x11, 0, 0, 0x6a] },
    { params: [I], results: [I], body: [0x20, 0, 0x40, 0, 0x3f, 0, 0x6a] },
    { params: [], results: [L], body: [0x23, 0, 0x42, 3, 0x7e, 0x24, 0, 0x23, 0] },
    { params: [F], results: [F], body: [0x23, 1, 0x20, 0, 0x24, 1, 0x23, 1, 0x92] },
    { params: [I, I, I], results: [I], body: [0x20, 0, 0x20, 1, 0x20, 2, 0xfc, 11, 0, 0x20, 1, 0x20, 0, 0x20, 2, 0xfc, 10, 0, 0, 0x20, 1, 0x28, 0, 0] },
    { params: [I], results: [I], body: [0x20, 0, 0x04, 0x40, 0x00, 0x0b, 0x41, 3] },
  ], { table: [0, 1, 2, 7], globals: [[L, 1, 0x42, 7, 0x0b], [F, 1, ...constant(F, 1.5), 0x0b]] });
  for (let i = 0; i < 9; i++) add(call(e.f0, i)), add(call(e.f1, i)), add(call(e.f2, i, 4)), add(call(e.f2, 0, i)), add(call(e.f4, i % 2, 77n)), add(call(e.f5, i + 1)), add(call(e.f6, i * 50));
  for (const a of edge[D]) for (const b of edge[D]) add(call(e.f3, 1, a, b)), add(call(e.f3, 0, a, b));
  for (let i = 0; i < 6; i++) add(call(e.f8, i)), add(call(e.f9, i % 3)), add(call(e.f10)), add(call(e.f11, i / 2)), add(call(e.f13, i % 2));
  for (const [a, b, c] of [[0, 100, 8], [65530, 3, 8], [3, 65530, 8], [-1, 0, 0], [65536, 65536, 0], [8, 12, 65520]]) add(call(e.f12, a, b, c));
}
group('control');
