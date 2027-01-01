// Every pair of a set of values compared, and objects given more properties than they have room for.
globalThis.run = function () {
  var text = "a string that is long enough to be cut into pieces that share its characters";
  function cut(s, a, b) { return s.slice(a, b); }
  var values = [0, -0, 1, -1, 1.5, 0.5 + 1, NaN, 1e10, 1e5 * 1e5, 1073741824, undefined, null, true, false, "", "a", cut("bab", 1, 2), "abcd", "abc" + cut("dd", 0, 1),
    cut(text, 2, 40), cut(text, 2, 41), cut(text, 2, 40) + "", cut(text + "!", 2, 40), cut(text, 3, 41), "string that is long enough to be cut i", "\u1234", "\u1234x", cut("x\u1234x", 1, 3),
    cut(text + "\u1234", 2, 40), {}, [], function () {}, "1", "NaN", "undefined"];
  function strict(a, b) { return a === b; }
  function grow(i) {
    var o = { a: i, b: "b" };
    o.c = [i]; o.d = i + 0.5; o.e = o; o.f = i; o.g = { i }; o.h = i;
    if (i % 3) { o.i = i; o.j = i; }
    return o;
  }
  var out = 0, n = 0;
  for (var round = 0; round < 30; round++)
    for (var i = 0; i < values.length; i++)
      for (var j = 0; j < values.length; j++) { n++; if (strict(values[i], values[j])) out = (out * 31 + i * 64 + j) % 1000003; }
  for (var k = 0; k < 20000; k++) { var g = grow(k); out = (out + g.c[0] + g.d * 2 + g.e.f + g.g.i + g.h + (g.i | 0) + (g.j | 0)) % 1000003; }
  // arithmetic and comparisons with constants that are not small integers, on both sides
  function mix(x) {
    return (x + 0.5) + (0.5 + x) + (x - 0.25) + (0.25 - x) + (x * 1.5) + (1.5 * x) + (x / 0.5) + (x + 3000000000) % 1000 + (x | 0) + (x & 4294967295)
      + (x < 10.5 ? 1 : 2) + (10.5 < x ? 4 : 8) + (x >= 99.5 ? 16 : 32) + (x === 7.5 ? 64 : 0) + (7.5 === x ? 128 : 0) + (x > -0.5 ? 256 : 0);
  }
  for (var m = 0; m < 20000; m++) out = (out + mix(m % 200) * 4 + mix((m % 30) / 2) * 8 + mix(-m % 50)) % 1000003;
  return n + ":" + out;
};
