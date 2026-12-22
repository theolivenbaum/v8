// lumen scripts/check-js-pipelines.mjs: the bn.js part. The function
// `arithmetic` is lumen's text; the harness has already run bn.js.
function arithmetic(iterations) {
  var BN = module.exports;
  var bytes = [], seed = 18382;
  for (var j = 0; j < 80; ++j) {
    seed = (seed * 1664525 + 1013904223) >>> 0;
    bytes.push(seed >>> 24);
  }
  var x = new BN(bytes), y = new BN(bytes.slice().reverse()), z = new BN(1);
  var now = Date.now();
  for (var i = 0; i < iterations; ++i) {
    z = z.add(x.mul(y)).ushrn(7);
    x = x.addn(i & 255);
  }
  console.log("bn", Date.now() - now, z.toString(16));
}
arithmetic(10000);
