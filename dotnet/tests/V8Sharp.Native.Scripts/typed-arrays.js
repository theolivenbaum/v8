// Typed array elements in optimized code: each kind with values and indices of each kind, small and big arrays, views,
// resizable and detached buffers, accesses over the end. Prints a checksum per case: the same as V8's.
const out = typeof print === 'function' ? print : console.log;
const kinds = [Int8Array, Uint8Array, Uint8ClampedArray, Int16Array, Uint16Array, Int32Array, Uint32Array, Float32Array, Float64Array];
const values = [0, 1, -1, 127, 128, 255, 256, 300, -200, 32768, 65535, 65536, 2147483647, -2147483648, 4294967295, 0.5, 1.5, 2.5, -0.5, 254.5, 1e10, -1e10, 1e300, NaN, Infinity, -Infinity];
let digest = 0;
const add = v => { const s = Object.is(v, -0) ? '-0' : String(v); for (let i = 0; i < s.length; i++) digest = Math.imul(digest ^ s.charCodeAt(i), 16777619) >>> 0; };
const fresh = f => (0, eval)('(' + f + ')');
function fill(a, v, n) { for (let i = 0; i < n; i++) a[i] = v; }
function sum(a) { let s = 0; for (let i = 0; i < a.length; i++) s += a[i]; return s; }
function copy(to, from) { for (let i = 0; i < from.length; i++) to[i] = from[i]; }
function beyond(a, i) { return a[i]; }
function put(a, i, v) { a[i] = v; return a[i]; }
function mixed(a, b, n) { let t = 0; for (let i = 0; i < n; i++) { a[i] = a[i] + b[i] * 2; a[i + 1] = i; t = (t + a[i]) | 0; b[n - i] = t; } return t; }
function constants(a) { a[0] = 7; a[1] = -7; a[2] = 300; a[3] = 1.75; return a[0] + a[1] + a[2] + a[3]; }
function pressure(a, b, c, d, e, f, g, h, n) {
  let s0 = 0, s1 = 1, s2 = 2, s3 = 3, s4 = 4, s5 = 5, s6 = 6, s7 = 7;
  for (let i = 0; i < n; i++) { s0 += a[i]; s1 += b[i]; s2 ^= c[i]; s3 += d[i]; s4 += e[i]; s5 ^= f[i]; s6 += g[i]; s7 += h[i]; a[i] = s7; c[i] = s2; h[n - 1 - i] = s1; }
  return s0 + s1 + s2 + s3 + s4 + s5 + s6 + s7;
}
for (const K of kinds) {
  digest = 0;
  const f = [fill, sum, copy, beyond, put, mixed, constants, pressure].map(fresh);
  for (const size of [0, 1, 7, 64, 3000]) {
    const a = new K(size), b = new K(new ArrayBuffer(size * 8 + 64), 16, size);
    for (let r = 0; r < 40; r++) for (const v of r < 20 ? values.slice(0, 15) : values) { f[0](a, v, Math.min(size, 50)); if (size) add(a[0]); add(f[1](size > 100 ? a.subarray(0, 50) : a)); }
    for (let r = 0; r < 300; r++) { if (size > 10) { f[5](a, b, size > 100 ? 90 : size - 1); } f[2](b, a); add(f[1](b.subarray(0, 60))); }
    for (let r = 0; r < 3000; r++) { add(f[3](a, r % 70)); if (r > 2000) { add(f[3](a, -1)); add(f[3](a, size)); } f[4](a, r % 70, r); add(a[size - 1]); }
    if (size >= 7) for (let r = 0; r < 2000; r++) add(f[6](a));
  }
  const many = Array.from({ length: 8 }, (_, i) => new K(100).fill(i * 30));
  for (let r = 0; r < 400; r++) add(f[7](...many, 100));
  // Small arrays used once each.
  for (let r = 0; r < 20000; r++) { const t = new K(3); t[0] = r; t[1] = t[0] + 1; t[2] = t[1] * 2; digest = (digest + (t[0] + t[1] + t[2] | 0)) >>> 0; }
  out(K.name, digest.toString(16));
}
// A resizable buffer, one that is detached while the code is hot, and one array per call.
{
  digest = 0;
  const total = fresh(sum), write = fresh(put);
  const r = new ArrayBuffer(64, { maxByteLength: 4096 }), view = new Int32Array(r), fixed = new Int32Array(64);
  for (let i = 0; i < 3000; i++) { add(total(fixed)); write(fixed, i & 63, i); }
  for (let i = 0; i < 3000; i++) { if (i % 100 === 0) r.resize(64 + i); write(view, i % 20, i); add(total(view)); }
  r.resize(8); add(total(view)); add(view.length);
  const gone = new Int32Array(64).fill(3), moved = gone.buffer.transfer();
  add(total(gone)); add(write(gone, 1, 5)); add(total(new Int32Array(moved)));
  for (let i = 0; i < 3000; i++) { add(total(gone)); add(total(fixed)); write(gone, 3, i); }
  // (pins end with their buffers)
  for (let i = 0; i < 3000; i++) { const big = new Float64Array(2000); write(big, i % 2000, i + 0.5); digest = (digest + total(big)) >>> 0; }
  out('buffers', digest.toString(16));
}
