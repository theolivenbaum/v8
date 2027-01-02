// The current context after optimized code calls an interpreted function that calls optimized code.
function inner(a, b) { return a === b; }
function same(a, b) { try { return inner(a, b) } catch (e) { throw e; } }
function t(expected) { same(1, 1); return eval('expected') }
function u(expected) { var a = same(1, 1); var f = () => eval('expected'); same(2, 2); return f() + eval('(() => expected)()'); }
let sum = 0;
for (let i = 0; i < 3000; i++) sum += t(i) + 2 * u(i);
print(sum);
