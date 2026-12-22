// lumen scripts/bench-js-workloads.mjs: the function `workloads` is lumen's
// text. Upstream takes Acorn and three Node core modules out of the running
// Node; here fetch-lumen-inputs.sh pins them (acorn 8.19.0, Node 24.22.3).
// The harness has already run Acorn's UMD bundle against `exports`.
// Parse and serialize a whole syntax tree. Separately, collect source
// locations and names of function declarations using RegExp captures.
// The scan is a text search, so it can also find examples in comments.
function workloads(parser, files) {
  function parse() {
    return files.map(function (source) {
      return JSON.stringify(parser.parse(source, { ecmaVersion: "latest" }));
    }).join("\n");
  }
  function scan() {
    var found = [];
    for (var j = 0; j < files.length; ++j) {
      var re = /\bfunction\s+([\w$]+)\s*\(/g;
      var match;
      while ((match = re.exec(files[j])) !== null) {
        found.push(j + ":" + match.index + ":" + match[1]);
      }
    }
    return found.join("\n");
  }
  // Normalize request logs for a route report. Build the corpus outside the
  // timer. Include malformed records, mixed line endings and non-ASCII paths.
  var records = [];
  var sections = ["orders", "café", "users", "検索", "images", "📦"];
  for (var r = 0; r < 256; ++r) {
    var path = "/api/" + sections[r % sections.length] + "/" + (1000 + r);
    if (r % 3) path += "/details?lang=en&page=" + r;
    var method = r % 5 ? "GET" : "POST";
    var status = r % 7 ? 200 : 404;
    records.push(r % 17 ? method + " " + path + " HTTP/1.1 " + status : "invalid record");
  }
  var log = records.join("\r\n") + "\nGET /health HTTP/2 204";
  function routes() {
    var lines = log.split(/\r?\n/);
    var request = /^([A-Z]+) ([^? ]+)(?:\?\S*)? HTTP\/[\d.]+ (\d{3})$/;
    var id = /\/\d+(?=\/|$)/g;
    var report = [];
    for (var j = 0; j < lines.length; ++j) {
      var match = request.exec(lines[j]);
      if (match) {
        report.push(match[3] + " " + match[1] + " " + match[2].replace(id, "/:id"));
      }
    }
    return report.join("\n");
  }
  function measure(fn, iterations) {
    var expected = fn();
    var samples = [];
    for (var sample = 0; sample < 3; ++sample) {
      var start = Date.now();
      for (var n = 0; n < iterations; ++n) {
        if (fn() !== expected) throw Error("Workload changed between iterations");
      }
      samples.push(Date.now() - start);
    }
    var hash = 0;
    for (var i = 0; i < expected.length; ++i) {
      hash = (Math.imul(31, hash) + expected.charCodeAt(i)) | 0;
    }
    return { iterations, samples, length: expected.length, hash };
  }
  console.log(JSON.stringify({
    acorn: parser.version,
    parse: measure(parse, 3),
    scan: measure(scan, 1000),
    routes: measure(routes, 100),
  }));
}
workloads(exports, ["path", "events", "querystring"].map(function (name) { return read(lumenInputs + "/node/" + name + ".js"); }));
