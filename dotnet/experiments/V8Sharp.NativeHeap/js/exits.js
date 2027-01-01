// Ways out of compiled code: exceptions through compiled and inlined frames,
// code that becomes invalid while it is on the stack, stack overflow.
function Err(n) { this.n = n; }
function thrower(i) { if (i % 3 == 0) throw new Err(i); return i; }
function inlinedCatch(i) { var before = i * 2; try { before += thrower(i); } catch (e) { return before + 1000 + e.n; } return before; }
function outerCatch(i) { var a = i + 1, b = [i]; try { return middle(i) + a; } catch (e) { b.push(e.n); return b[0] + b[1] + a; } }
function middle(i) { return thrower(i) + thrower(i + 1); }
function nested(i) {
  var log = "";
  for (var k = 0; k < 3; k++) {
    try {
      try { log += thrower(i + k); } catch (e) { log += "c" + e.n; if (k == 1) throw e; }
      log += ";";
    } catch (e) { log += "o" + e.n; }
  }
  return log;
}
function withFinally(i) { var s = 0; try { s += thrower(i); } catch (e) { s += 7; } finally { s += 100; } return s; }
function rethrow(i) { try { return middle(i); } catch (e) { throw new Err(e.n + 0.5); } }
function typeError(o) { try { return o.a.b; } catch (e) { return e instanceof TypeError ? "TypeError" : "other"; } }
function undefinedCall(o) { try { return o.nope(1); } catch (e) { return e instanceof TypeError ? "call" : "other"; } }
function construct(i) { try { return new Thrower(i).v; } catch (e) { return 0 - e.n; } }
function Thrower(i) { this.v = thrower(i); }

// Lazy deoptimization: the callee changes what the caller's code relies on.
function A(x) { this.x = x; }
A.prototype.get = function () { return this.x; };
var swap = 0;
function change() {
  swap++;
  if (swap % 50 == 0) { var k = swap / 50; A.prototype.get = k % 2 ? function () { return this.x * 10; } : function () { return this.x; }; }
  return 1;
}
var noinline = [change];
function relies(a, i) { var keep = i * 3; var r = a.get(); r += noinline[0](); r += a.get(); return r + keep; }
var flag = 1;
function setFlag(v) { if (v % 40 == 0) flag = v; return v; }
var set = [setFlag];
function readsGlobal(v) { var x = flag; var y = set[0](v); return x * 1000 + flag + y; }
function inlineOuter(a, i) { return relies(a, i) + relies(a, i + 1); }
function throwAfterChange(i) { A.prototype["p" + (i % 5)] = i; throw new Err(i); }
var tac = [throwAfterChange];
function catchesInInvalid(a, i) { var s = a.get(); try { s += tac[0](i); } catch (e) { s += e.n; } return s + a.get(); }
function makeIn(i) { this.a = i; if (i % 60 == 0) A.prototype["q" + i] = i; }
var mk = [makeIn];
function constructsInInvalid(a, i) { var o = new mk[0](i); return o.a + a.get(); }

function deep(n) { return n == 0 ? 0 : 1 + deep(n - 1); }
function endless(n) { return 1 + endless(n + 1); }
function overflow() { try { endless(0); return "no"; } catch (e) { return e instanceof RangeError ? "range" : "other"; } }

function run() {
  var h = 0, out = [], a = new A(5);
  function mix(v) { var s = "" + v; for (var i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) & 0xFFFFFF; }
  flag = 1;
  for (var i = 0; i < 1500; i++) {
    mix(inlinedCatch(i)); mix(outerCatch(i)); mix(nested(i % 7)); mix(withFinally(i));
    try { mix(rethrow(i)); } catch (e) { mix(e.n); }
    mix(typeError(i % 2 ? { a: null } : { a: { b: i } })); mix(undefinedCall(a)); mix(construct(i));
    mix(relies(a, i)); mix(readsGlobal(i)); mix(inlineOuter(a, i)); mix(catchesInInvalid(a, i)); mix(constructsInInvalid(a, i));
    mix(deep(i % 50));
  }
  out.push(h, overflow(), swap % 100 == 0);
  return out.join(":");
}
