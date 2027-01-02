// stores below, at and beyond the length, on packed, holey, double and copy-on-write arrays and plain objects
function st(a, i, v) { a[i] = v; return a.length; }
function mk(k) { switch (k) { case 0: return [1, 2, 3]; case 1: return [1.5, 2.5]; case 2: return [1, , 3]; case 3: return ['a', {}]; case 4: return []; case 5: return { 0: 1, 1: 2 }; case 6: return [1.5, , 2.5]; } }
let out = [];
for (let r = 0; r < 300; r++) for (let k = 0; k < 7; k++) {
  const f = new Function('a', 'i', 'v', '/*' + k + '*/ a[i] = v; return a.length;');
  mk.f ??= []; const g = mk.f[k] ??= f; const a = mk(k);
  for (const i of [0, 2, 3, 3, 4, 5, 6, 9]) { const l = g(a, i, k == 1 || k == 6 ? i + .5 : i); if (r > 297) out.push(l); }
  if (r > 297) out.push(JSON.stringify(a));
}
const lit = () => [7, 8, 9]; for (let i = 0; i < 2000; i++) { const a = lit(); a[0] = i; a[3] = i; if (lit()[0] !== 7 || a.length !== 4) throw i; }
print(out.join());
