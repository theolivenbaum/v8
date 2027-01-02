// Loops in optimized code, in try blocks and outside, are left by interrupts and go on.
function inTry(n) { let s = 0; try { for (let i = 0; i < n; i++) s = (s + i) | 0; } catch (e) { s = -1; } return s; }
function nested(n) { let s = 0; for (let i = 0; i < n; i++) { try { for (let j = 0; j < 3; j++) { s = (s + j * i) | 0; if (i === n - 1) throw j; } } catch (e) { s ^= 7 + e; } } return s; }
function plain(n) { let s = 0; for (let i = 0; i < n; i++) s = (s + i * 3) | 0; return s; }
let r = 0;
for (let k = 0; k < 40; k++) { r = (r * 31 + inTry(20000 + k) + nested(3000 + k) + plain(20000 + k)) | 0; const a = []; for (let i = 0; i < 2000; i++) a.push({ i }); r += a.length; }
print(r);
