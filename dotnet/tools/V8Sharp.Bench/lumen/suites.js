// The published suites lumen's scripts run: v8-v7 (run-v8bench.sh,
// bench-compare.sh, reports/overnight/v8), ARES-6 (run-ares6.sh) and the Web
// Tooling Benchmark (run-web-tooling.sh). Octane (run-octane.sh) is the
// `octane` suites of V8Sharp.Bench.

// v8-v7: upstream's own warm-up and one-second measurement, unchanged. warm
// runs the whole benchmark once before the scored run.
function v7Run(label, warm) {
  var failed = null;
  function once(report) {
    BenchmarkSuite.RunSuites({
      NotifyResult: function (name, result) { if (report) lumenPrint(label + "/" + name + "(Score): " + String(result).replace(/,/g, "")); },
      NotifyError: function (name, error) { failed = name + "(Error): " + error; },
      NotifyScore: function () { }
    });
    if (failed) lumenPrint(failed);
  }
  if (warm) { once(false); waitForCompilations(); once(false); waitForCompilations(); settle(); }
  if (!failed) once(true);
}
// Scores with their fraction: a slow engine's score of 283 and a fast one's
// 50000 are otherwise rounded to three digits differently.
function v7Precise() { BenchmarkSuite.FormatScore = function (value) { return value.toFixed(3); }; }

// ARES-6: cli.js's makeBenchmarkRunner, one workload, one of its six rounds
// (--runs gives the repeats). The three figures of results.js are times; rows
// are 1000 / ms.
function aresRun(root, name, constructor, sources, warm) {
  globalThis.currentTime = nowMs;
  var body = '"use strict";\n' + sources.map(function (f) { return read(root + "/" + f); }).join("\n") + "\nvar results = [];\n" +
    "var benchmark = new " + constructor + "();\n" +
    "for (var i = 0; i < 200; ++i) { var before = currentTime(); benchmark.runIteration(); var after = currentTime(); results.push(after - before); }\n" +
    "if (warm) { waitForCompilations(); for (i = 0; i < 20; ++i) benchmark.runIteration(); waitForCompilations(); settle(); results = [];\n" +
    "  for (i = 0; i < 100; ++i) { before = currentTime(); benchmark.runIteration(); after = currentTime(); results.push(after - before); } }\n" +
    "return results;";
  var times = Function("warm", body).call(globalThis, warm); // Air/util.js reads this.performance
  function row(kind, ms) { lumenPrint("ARES-6/" + name + "/" + kind + "(Score): " + 1000 / ms); }
  function mean(a) { return a.reduce(function (p, c) { return p + c; }) / a.length; }
  if (warm) { row("warm", mean(times)); return; }
  var steady = times.slice(1).sort(function (a, b) { return b - a; });
  row("firstIteration", times[0]);
  row("averageWorstCase", mean(steady.slice(0, 4)));
  row("steadyState", mean(steady));
}

// Web Tooling: the bundle prints "   acorn: 12.34 runs/s" for the one target
// selected by __wtbOnly (fetch-lumen-inputs.sh makes the bundle read it).
function webToolingRun(bundle, target) {
  globalThis.__wtbOnly = target;
  load(bundle);
  var m = null;
  lumenOut.forEach(function (line) { m = m || /^\s*(\S+): +([\d.]+) runs\/s$/.exec(line); });
  if (!m) lumenPrint(target + "(Error): " + lumenOut.join(" | ").slice(0, 600));
  else lumenPrint("web-tooling/" + m[1] + "(Score): " + m[2]);
}

// The same function called in a loop: benchmark.js takes 20 samples of one run
// each from a cold start, so its score mixes start-up, tiering and steady
// state. Here the runs before the compiles finished are warm-up (their times
// are printed as an @runs line) and the score is the median of the rest.
function webToolingWarmRun(bundle, target) {
  globalThis.__wtbOnly = target;
  var loadStart = nowMs();
  globalThis.__wtbWarm = function (fn) {
    lumenPrint("@load " + (nowMs() - loadStart).toFixed(0) + " ms to load the bundle");
    function pass(n) {
      var times = [];
      for (var i = 0; i < n; i++) { var before = nowMs(); fn(); times.push(nowMs() - before); }
      return times;
    }
    var warm = pass(3);
    lumenPrint("@first " + warm.map(function (t) { return t.toFixed(0); }).join(" "));
    warm = warm.concat(pass(7));
    waitForCompilations();
    warm = warm.concat(pass(8));
    // .NET runs the engine's methods with instrumentation until it has compiled
    // them again optimized, one at a time in the background: up to 40% of the
    // main thread for 40 passes (chai). Warm up until it is done, at most 50
    // passes. (V8's own code needs no such step.)
    if (typeof compiledMethods === "function") {
      for (var rounds = 0; rounds < 10; rounds++) {
        var compiled = compiledMethods();
        warm = warm.concat(pass(5));
        compiled = compiledMethods() - compiled;
        lumenPrint("@warmup " + warm.length + " passes, " + compiled + " methods compiled in the last 5");
        if (compiled < 60) break;
      }
    }
    waitForCompilations();
    settle();
    if (typeof gcMark === "function") gcMark();
    if (typeof tierProfile === "function") tierProfile(true);
    lumenPrint("@measuring");
    var times = pass(7);
    lumenPrint("@measured");
    if (typeof tierProfile === "function") tierProfile(false);
    if (typeof gcReport === "function") gcReport();
    lumenPrint("@runs " + warm.concat(times).map(function (t) { return t.toFixed(0); }).join(" "));
    lumenPrint("web-tooling-warm/" + target + "(Score): " + 1000 / lumenMedian(times));
  };
  load(bundle);
}
