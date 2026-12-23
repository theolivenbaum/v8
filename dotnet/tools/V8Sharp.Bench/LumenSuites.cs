// The benchmarks of the lumen JavaScript engine
// (https://github.com/lucid-softworks/lumen, MIT; lumen/README.md), ported to
// compare V8Sharp with V8 only. lumen/ holds its scripts unmodified and the
// harness; third-party inputs are fetched by lumen/fetch-lumen-inputs.sh.
using System.Text.Json;

namespace V8Sharp.Bench;

public static partial class Program
{
    /// <summary>
    /// One of lumen's scripts: its file under lumen/, how its output is read
    /// (harness.js, lumenLayouts), the inputs lumen's own runs prepend, and
    /// library files (under artifacts/lumen) evaluated in front of it.
    /// </summary>
    sealed record LumenScript(string File, string Layout, string Prelude = "", string[]? Libraries = null,
        string[]? Names = null, Dictionary<string, string>? Rename = null, bool Warm = true);

    const string Module = "var module = {exports: {}};", Exports = "var exports = {}, module = {exports: exports};";

    static readonly Dictionary<string, LumenScript> LumenScripts = new()
    {
        // scripts/bench-js-*.js. The round counts are those of lumen's docs/ for timings.
        ["dense-loops"] = new("scripts/bench-js-dense-loops.js", "nameTime"),
        ["dependencies"] = new("scripts/bench-js-dependencies.js", "nameCheckTime", "var rounds = 20000;" + Module,
            ["toposort/index.js"], ["workbook", "timetable", "queue"]),
        ["dependencies-rebuild"] = new("scripts/bench-js-dependencies.js", "nameCheckTime", "var rounds = 20000, rebuild = true;",
            Names: ["workbook", "timetable", "queue"]),
        ["dependencies-short"] = new("scripts/bench-js-dependencies.js", "nameCheckTime", "var rounds = 50000, shortRuns = true;",
            Names: ["workbook", "timetable", "queue"]),
        ["dispatch"] = new("scripts/bench-js-dispatch.js", "nameTime"),
        ["fields"] = new("scripts/bench-js-fields.js", "nameTime", "var iterations = 2000; var module = {};", ["victor/index.js"]),
        ["fresh-text"] = new("scripts/bench-js-fresh-text.js", "nameCheckTime"),
        ["graphs"] = new("scripts/bench-js-graphs.js", "nameTime"),
        ["indexed-mutation"] = new("scripts/bench-js-indexed-mutation.js", "nameCheckTime"),
        ["indexed-image"] = new("scripts/bench-js-indexed.js", "nameTime", "var kind = 0;", Rename: new() { ["0"] = "image" }),
        ["indexed-grid"] = new("scripts/bench-js-indexed.js", "nameTime", "var kind = 1;", Rename: new() { ["1"] = "grid" }),
        ["indexed-audio"] = new("scripts/bench-js-indexed.js", "nameTime", "var kind = 2; var module = {};", ["fft.js/lib/fft.js"],
            Rename: new() { ["2"] = "audio" }),
        ["motion"] = new("scripts/bench-js-motion.js", "nameTime"),
        ["payloads"] = new("scripts/bench-js-payloads.js", "nameTime", "var exports = {};", ["yallist/dist/commonjs/index.js"]),
        ["pipelines"] = new("scripts/bench-js-pipelines.js", "nameTime"),
        // Its default seed is the clock, which would make every run's results differ.
        ["private-graphs"] = new("scripts/bench-js-private-graphs.js", "nameTime", "var graphSeed = 1729;"),
        ["queues"] = new("scripts/bench-js-queues.js", "nameTime"),
        ["recalculation"] = new("scripts/bench-js-recalculation.js", "nameCheckTime", "var repetitions = 20000;" + Module,
            ["toposort/index.js"], ["invoice", "transfers", "calendar"]),
        ["records"] = new("scripts/bench-js-records.js", "nameCheckTimes"),
        ["regexp"] = new("scripts/bench-js-regexp.js", "nameCheckTime"),
        ["region"] = new("scripts/bench-js-region.js", "nameTime"),
        ["simulation"] = new("scripts/bench-js-simulation.js", "nameTime"),
        // check-js-pipelines.mjs runs stages with these.
        ["stages"] = new("scripts/bench-js-stages.js", "nameTime", "var seed = 771, rounds = 60000;"),
        ["text-registers"] = new("scripts/bench-js-text-registers.js", "nameCheckTime", "var module = {};", ["escape-string-regexp/index.js"]),
        ["trees"] = new("scripts/bench-js-trees.js", "nameTime"),
        ["typed-arrays"] = new("scripts/bench-js-typed-arrays.js", "nameCheckTime"),
        ["typed-dispatch"] = new("scripts/bench-js-typed-dispatch.js", "nameTime"),
        ["typed-streams"] = new("scripts/bench-js-typed-streams.js", "nameTime"),
        ["region-receivers"] = new("scripts/bench-region-receivers.js", "nameTime"),
        // Drivers that were Node programs: lumen's workload function, our inputs.
        ["workloads"] = new("workloads.js", "json", Exports, ["acorn/dist/acorn.js"]),
        ["yallist"] = new("yallist.js", "nameTime", "var exports = {};", ["yallist/dist/commonjs/index.js"]),
        ["bn"] = new("bn.js", "nameTime", "var module = {exports: {}};", ["bn.js/lib/bn.js"]),
        // crates/lumen/benches/*.js and its fixtures.
        ["call_dispatch"] = new("benches/call_dispatch.js", "msText"),
        ["call_dispatch_matrix"] = new("benches/call_dispatch_matrix.js", "msText"),
        ["jit_array_regions"] = new("benches/jit_array_regions.js", "msText"),
        ["jit_hot_paths"] = new("benches/jit_hot_paths.js", "msText"),
        ["jit_names_calls"] = new("benches/jit_names_calls.js", "msText"),
        ["jit_regions"] = new("benches/jit_regions.js", "msText"),
        ["jit_scalar_regions"] = new("benches/jit_scalar_regions.js", "msText"),
        // It measures the tier-up transition, which a warmed run does not have.
        ["jit_tier_up"] = new("benches/jit_tier_up.js", "tierUp", Warm: false),
        ["numeric_loops"] = new("benches/numeric_loops.js", "msText"),
        ["bool_condition_branch"] = new("benches/bool_condition_branch.js", "msText"),
        ["scalar_condition_branch"] = new("benches/scalar_condition_branch.js", "msText"),
        ["closure_calls"] = new("benches/closure_calls.js", "msText"),
        ["shared_closure_calls"] = new("benches/shared_closure_calls.js", "msText"),
    };

    /// <summary>The groups of engine.js: lumen's Rust benches with inline JavaScript.</summary>
    static readonly string[] LumenEngineGroups =
        ["engine", "collections", "array_elements", "jit_boundaries", "typed_array_stores", "internals"];

    static readonly string[] V7Benchmarks =
        ["richards", "deltablue", "crypto", "raytrace", "earley-boyer", "regexp", "splay", "navier-stokes"];

    static readonly Dictionary<string, (string Name, string Constructor, string[] Sources)> Ares6 = new()
    {
        ["air"] = ("Air", "AirBenchmark",
            [.. "symbols tmp_base arg basic_block code frequented_block inst opcode reg stack_slot tmp util custom liveness insertion_set allocate_stack payload-gbemu-executeIteration payload-imaging-gaussian-blur-gaussianBlur payload-airjs-ACLj8C payload-typescript-scanIdentifier benchmark"
                .Split(' ').Select(f => $"Air/{f}.js")]),
        ["basic"] = ("Basic", "BasicBenchmark",
            [.. "ast basic caseless_map lexer number parser random state util benchmark".Split(' ').Select(f => $"Basic/{f}.js")]),
        ["babylon"] = ("Babylon", "BabylonBenchmark", ["Babylon/index.js", "Babylon/benchmark.js"]),
        ["ml"] = ("ML", "MLBenchmark", ["ml/index.js", "ml/benchmark.js"]),
    };

    static readonly string[] WebToolingTargets =
        ["acorn", "babel", "babel-minify", "babylon", "buble", "chai", "coffeescript", "espree", "esprima", "jshint",
         "lebab", "postcss", "prepack", "prettier", "source-map", "terser", "typescript", "uglify-js"];

    /// <summary>The members of a lumen suite name without a benchmark ("lumen", "v8-v7-warm" ...), or null.</summary>
    static IEnumerable<string>? LumenExpand(string suite) => suite switch
    {
        "lumen" => LumenScripts.Keys.Select(k => "lumen:" + k),
        "lumen-warm" => LumenScripts.Where(s => s.Value.Warm).Select(s => "lumen-warm:" + s.Key),
        "lumen-engine" => LumenEngineGroups.Select(g => "lumen-engine:" + g),
        "v8-v7" or "v8-v7-warm" or "v8-v7-fork" => V7Benchmarks.Select(b => suite + ":" + b),
        "ares6" or "ares6-warm" => Ares6.Keys.Select(b => suite + ":" + b),
        "web-tooling" or "web-tooling-warm" => WebToolingTargets.Select(b => suite + ":" + b),
        // Everything lumen's overnight report and scripts run, Octane aside.
        "lumen-all" => new[] { "lumen", "lumen-warm", "lumen-engine", "v8-v7", "v8-v7-warm", "v8-v7-fork", "ares6", "ares6-warm", "web-tooling", "web-tooling-warm" }
            .SelectMany(s => LumenExpand(s)!),
        _ => null,
    };

    static (string WorkDir, string[] Files, string? Driver)? LumenWorkload(string suite)
    {
        int colon = suite.IndexOf(':');
        if (colon < 0) return null;
        string kind = suite[..colon], name = suite[(colon + 1)..];
        string dir = Path.Combine(Paths.DotnetRoot, "tools", "V8Sharp.Bench", "lumen");
        string inputs = Path.Combine(Paths.DotnetRoot, "artifacts", "lumen");
        string harness = Path.Combine(dir, "harness.js"), suites = Path.Combine(dir, "suites.js");

        string Input(string path)
        {
            string full = Path.Combine(inputs, path);
            return File.Exists(full) ? full
                : throw new FileNotFoundException("missing; run tools/V8Sharp.Bench/lumen/fetch-lumen-inputs.sh", full);
        }

        switch (kind)
        {
            case "lumen" or "lumen-warm":
            {
                if (!LumenScripts.TryGetValue(name, out var script)) throw new ArgumentException("unknown suite " + suite);
                string[] files = [.. (script.Libraries ?? []).Select(l => Input(Path.Combine("npm", l))), Path.Combine(dir, script.File)];
                string spec = JsonSerializer.Serialize(new
                {
                    label = name, files, prelude = script.Prelude, layout = script.Layout, names = script.Names,
                    rename = script.Rename, warm = kind == "lumen-warm",
                });
                return (dir, [harness], $"var lumenInputs = {JsonSerializer.Serialize(inputs)}; lumenRun({spec});");
            }
            case "lumen-engine":
                return (dir, [harness, Path.Combine(dir, "engine.js")], $"engineRun({JsonSerializer.Serialize(name)});");
            case "v8-v7" or "v8-v7-warm" or "v8-v7-fork":
            {
                string source = kind == "v8-v7-fork" ? "v8-v7-fork" : "v8-v7";
                return (dir, [harness, suites, Input(source + "/base.js"), Input($"{source}/{name}.js")],
                    $"v7Precise(); v7Run({JsonSerializer.Serialize(kind)}, {(kind == "v8-v7-warm" ? "true" : "false")});");
            }
            case "ares6" or "ares6-warm":
            {
                var (label, constructor, sources) = Ares6[name];
                Input("ares6/" + sources[0]);
                // Babylon reads its inputs relative to the ARES-6 directory.
                return (Path.Combine(inputs, "ares6"), [harness, suites],
                    $"aresRun({JsonSerializer.Serialize(Path.Combine(inputs, "ares6"))}, \"{label}\", \"{constructor}\", {JsonSerializer.Serialize(sources)}, {(kind == "ares6-warm" ? "true" : "false")});");
            }
            case "web-tooling" or "web-tooling-warm":
                return (dir, [harness, suites],
                    $"webTooling{(kind == "web-tooling-warm" ? "Warm" : "")}Run({JsonSerializer.Serialize(Input("web-tooling/cli.js"))}, {JsonSerializer.Serialize(name)});");
            default:
                return null;
        }
    }

    /// <summary>
    /// Compares the results the scripts computed ("@check" lines) with those of
    /// the first V8 engine: an engine that is fast because it is wrong is an error.
    /// </summary>
    static int PrintCheckMismatches(List<Measurement> results, string[] engines)
    {
        string? reference = engines.FirstOrDefault(e => e.StartsWith("v8:", StringComparison.Ordinal));
        if (reference is null) return 0;
        int mismatches = 0, compared = 0;
        foreach (var bySuite in results.GroupBy(r => r.Suite))
        {
            var expected = bySuite.Where(r => r.Engine == reference && r.Checks is not null).Select(r => r.Checks!).FirstOrDefault(c => c.Count > 0);
            if (expected is null) continue;
            var seen = new HashSet<string>();
            foreach (var r in bySuite.Where(r => r.Checks is not null))
                foreach (var (name, value) in r.Checks!)
                {
                    if (!expected.TryGetValue(name, out string? want)) continue;
                    compared++;
                    if (want == value || !seen.Add(r.Engine + "\t" + name)) continue;
                    mismatches++;
                    Console.WriteLine($"  WRONG RESULT {name} on {r.Engine}: {value}  ({reference}: {want})");
                }
        }
        if (compared > 0) Console.WriteLine($"results checked against {reference}: {compared} compared, {mismatches} different");
        return mismatches;
    }
}
