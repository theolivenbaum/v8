// Runs lumen's benchmark scripts unmodified and turns what they print into
// V8Sharp.Bench rows. The scripts time themselves with Date.now() and print
// "name time checksum" lines in a few layouts; the checksums are compared
// between the engines by `compare`, so a fast wrong answer is an error.
//
// spec: {label, files, prelude, layout, names, warm}
//   layout  how a printed line is read (see lumenLayouts)
//   names   only lines of these names carry a time (others are checksums only)
//   warm    run the script repeatedly in one realm and score the last passes
var lumenOut = [], lumenPrint;
(function () {
  var shellPrint = print;
  lumenPrint = function (s) { shellPrint(s); };
  print = function () { lumenOut.push(Array.prototype.map.call(arguments, String).join(" ")); };
  if (typeof console === "undefined") globalThis.console = {};
  console.log = print;
  // Many timings are a few ms on V8: whole milliseconds are too coarse.
  Date.now = function () { return nowMs(); };
})();

function lumenMedian(a) { a = a.slice().sort(function (x, y) { return x - y; }); return a[a.length >> 1]; }

// Each layout returns [name, ms, check] or null when the line has no time.
var lumenLayouts = {
  // name ms rest...        ("sprite updates 12.3 1023292655")
  nameTime: function (s) { var m = /^(\S.*?) (-?\d+(?:\.\d+)?)(?: (.*))?$/.exec(s); return m && [m[1], +m[2], m[3] || ""]; },
  // name checksum ms       ("events 1015096002 15.1ms"); the name may hold a size
  nameCheckTime: function (s) { var m = /^(\S+(?: \d+(?= \S+ ))?) (\S+) (\d+(?:\.\d+)?)(?:ms)?$/.exec(s); return m && [m[1], +m[3], m[2]]; },
  // name checksum ms,ms,...
  nameCheckTimes: function (s) { var m = /^(\S+) (\S+) ([\d.,]+)$/.exec(s); return m && [m[1], lumenMedian(m[3].split(",").map(Number)), m[2]]; },
  // name: 3 ms (value)  |  name 3 ms, checksum value
  msText: function (s) { var m = /^(.+?):? ([\d.]+) ms(?: per million)?,?(.*)$/.exec(s); return m && [m[1], +m[2], m[3].trim()]; },
  // tier-up 5 ms, warm 0.2 ms per batch
  tierUp: function (s) { var m = /^tier-up ([\d.]+) ms, warm ([\d.]+) ms/.exec(s); return m && [["tier-up", +m[1], ""], ["warm", +m[2], ""]]; },
  // {"parse":{"iterations":3,"samples":[...],"length":..,"hash":..},...}
  json: function (s) {
    var o = JSON.parse(s), rows = [];
    for (var k in o) if (o[k].samples) rows.push([k, lumenMedian(o[k].samples), o[k].length + ":" + o[k].hash]);
    return rows;
  },
};

function lumenDigest(s) {
  if (s.length <= 100) return s;
  for (var h = 0, i = 0; i < s.length; i++) h = (Math.imul(h, 31) + s.charCodeAt(i)) | 0;
  return "length " + s.length + " hash " + h;
}

function lumenParse(spec) {
  var rows = [], extra = [], layout = lumenLayouts[spec.layout];
  lumenOut.forEach(function (line) {
    var r = layout(line);
    if (r && !Array.isArray(r[0])) r = [r];
    var used = r && r.filter(function (x) { return x[1] > 0 && (!spec.names || spec.names.indexOf(x[0]) >= 0); });
    if (used && used.length) rows.push.apply(rows, used); else extra.push(line);
  });
  lumenOut = [];
  if (!rows.length) throw Error("no timings in the output of " + spec.label + ": " + extra.join(" | ").slice(0, 200));
  return { rows: rows, extra: extra.join("\n") };
}

function lumenRun(spec) {
  var results = [];
  if (!spec.warm) {
    // As upstream: one classic script in a fresh realm.
    if (spec.prelude) (0, eval)(spec.prelude);
    spec.files.forEach(function (f) { load(f); });
    results.push(lumenParse(spec));
  } else {
    // The same source as the body of a function, called repeatedly: V8 and
    // V8Sharp both keep feedback and optimized code across the calls. The
    // script's top-level variables become locals of that function.
    var pass = (0, eval)("(function () {" + (spec.prelude || "") + spec.files.map(function (f) { return read(f); }).join("\n") + "\n})");
    // Bounded by time, so a slow engine does not spend minutes warming up.
    var run = function (atLeast, atMost, budgetMs) {
      var start = nowMs(), out = [];
      for (var i = 0; i < atMost && (i < atLeast || nowMs() - start < budgetMs); i++) { pass(); out.push(lumenParse(spec)); }
      return out;
    };
    run(2, 10, 1000);
    waitForCompilations();
    run(2, 10, 1000);        // the installed code, so .NET tiers the emitted IL
    waitForCompilations();
    settle();
    results = run(3, 15, 1500);
  }
  var first = results[0];
  first.rows.forEach(function (row, i) {
    var name = spec.label + "/" + (spec.rename && spec.rename[row[0]] || row[0]);
    var ms = lumenMedian(results.map(function (r) { return r.rows[i][1]; }));
    results.forEach(function (r) {
      if (r.rows[i][2] !== row[2]) throw Error(name + " changed its result between passes: " + row[2] + " / " + r.rows[i][2]);
    });
    lumenPrint(name + "(Score): " + 1000 / ms);
    lumenPrint("@check " + name + "\t" + lumenDigest(row[2]));
  });
  if (first.extra) lumenPrint("@check " + spec.label + "/output\t" + lumenDigest(first.extra));
}
