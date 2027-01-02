function make(n) { let x = n; return k => () => x + k; }
let s = 0; for (let i = 0; i < 30000; i++) { const d = make(i)(i); if ((i & 1023) === 0) { d.extra = i; s += d.extra; } s += d() & 1; } print(s);
