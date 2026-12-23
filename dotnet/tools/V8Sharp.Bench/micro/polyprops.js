// CPU-time micro-benchmarks of polymorphic named property accesses (three
// receiver maps at one site): own fields, accessors, and element stores;
// scored as accessors.js scores them.
function benchPoly(name, fn, n) {
  fn(n >> 3);
  var best = 1e300;
  for (var round = 0; round < 7; round++) {
    var t0 = cpuTimeMs();
    fn(n);
    var t = cpuTimeMs() - t0;
    if (t < best) best = t;
  }
  print(name + '(Score): ' + Math.round(n / best / 1000 * 100) / 100);
}
function polyObjects() { return [{ a: 1, x: 1 }, { b: 1, x: 2 }, { c: 1, x: 3 }]; }

benchPoly('PolyLoad', function (n) {
  var o = polyObjects(), p = o[0], q = o[1], r = o[2], s = 0;
  for (var i = 0; i < n; i++) { var t = p; p = q; q = r; r = t; s = t.x; s = t.x; s = t.x; s = t.x; }
  return s;
}, 1000000);
benchPoly('PolyStore', function (n) {
  var o = polyObjects(), p = o[0], q = o[1], r = o[2];
  for (var i = 0; i < n; i++) { var t = p; p = q; q = r; r = t; t.x = i; t.x = i; t.x = i; t.x = i; }
  return p.x;
}, 1000000);
benchPoly('PolyGetter', function (n) {
  function A() { this.a = 1; } function B() { this.b = 1; } function C() { this.c = 1; }
  [A, B, C].forEach(function (f) { Object.defineProperty(f.prototype, 'x', { get: function () { return 1; } }); });
  var p = new A(), q = new B(), r = new C(), s = 0;
  for (var i = 0; i < n; i++) { var t = p; p = q; q = r; r = t; s = t.x; s = t.x; }
  return s;
}, 500000);
benchPoly('PolySetter', function (n) {
  function A() { this.a = 1; } function B() { this.b = 1; } function C() { this.c = 1; }
  [A, B, C].forEach(function (f) { Object.defineProperty(f.prototype, 'x', { set: function (v) { } }); });
  var p = new A(), q = new B(), r = new C();
  for (var i = 0; i < n; i++) { var t = p; p = q; q = r; r = t; t.x = i; t.x = i; }
}, 500000);
benchPoly('ElementStore', function (n) {
  var a = [1, 2, 3, 4];
  for (var i = 0; i < n; i++) { a[0] = i; a[1] = i; a[2] = i; a[3] = i; }
  return a[0];
}, 1000000);
