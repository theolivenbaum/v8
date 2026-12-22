// Runs the JavaScript of lumen's tests, and generated programs, through
// V8Sharp's tiers and real V8. The README says where the corpus comes from.
using V8Sharp.Diff;

// Each test uses its own threads; V8Sharp's timings under load only add timeouts.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace V8Sharp.Lumen.Tests;

public class LumenTests
{
    static readonly string s_corpus = Path.Combine(AppContext.BaseDirectory, "corpus");
    static readonly string s_regressions = Path.Combine(AppContext.BaseDirectory, "regressions");
    static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(120);

    static readonly Configuration[] s_configurations = [.. Configuration.V8Sharp.Keys.Select(Configuration.Get)];

    /// <summary>V8SHARP_LUMEN_FULL=1: every session in every configuration, and more generated programs.</summary>
    static bool Full => Environment.GetEnvironmentVariable("V8SHARP_LUMEN_FULL") is { Length: > 0 };

    static int Setting(string name, int value) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out int v) ? v : value;

    static readonly ParallelOptions s_parallel = new()
    {
        MaxDegreeOfParallelism = Setting("V8SHARP_LUMEN_JOBS", Math.Max(1, Environment.ProcessorCount / 2)),
    };

    static IReadOnlyList<StepResult> Run(Configuration c, Session s) => SessionRunner.Run(c, s, s_timeout);

    /// <summary>
    /// Every session of the corpus against V8. By default each session runs in one
    /// configuration, taking turns, so that a run stays short and still covers every
    /// source and every configuration.
    /// </summary>
    [Fact]
    public void CorpusAgreesWithV8()
    {
        var sessions = Session.ReadCorpus(s_corpus);
        var expectations = Expectations.Read(Path.Combine(s_corpus, "expectations.tsv"));
        var failures = new List<string>();
        Parallel.For(0, sessions.Count, s_parallel, i =>
        {
            Configuration[] configurations = Full ? s_configurations : [s_configurations[i % s_configurations.Length]];
            foreach (var d in Comparison.Compare(sessions[i], configurations, expectations.For(sessions[i].Id), Run, out _))
            {
                lock (failures) failures.Add(d.Describe(sessions[i].Id));
            }
        });
        Assert.True(failures.Count == 0, $"{failures.Count} differences\n" + string.Join('\n', failures));
    }

    [Fact]
    public void ExpectationsNameSessions()
    {
        var ids = Session.ReadCorpus(s_corpus).Select(s => s.Id).ToList();
        foreach (string line in File.ReadLines(Path.Combine(s_corpus, "expectations.tsv")))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            string[] fields = line.Split('\t');
            var e = new Expectation(fields[0], fields[1], fields[2]);
            Assert.True(ids.Exists(e.Matches), "no session: " + line);
        }
    }

    // lumen's scripts/check-js-*: "compare stdout byte for byte across engines". The clock is
    // stopped because the pipelines print how long they took.
    static Session Script(string id, string prefix, params string[] files) =>
        Session.OfScript(id, "Date.now = () => 0;\n" + prefix +
            string.Join('\n', files.Select(f => File.ReadAllText(Path.Combine(s_corpus, "scripts", f)))));

    static void AgreesEverywhere(Session session, Configuration[]? configurations = null)
    {
        var differences = Comparison.Compare(session, configurations ?? s_configurations, null, Run, out var oracle);
        Assert.StartsWith("value", oracle[^1].Completion);
        Assert.True(differences.Count == 0, string.Join('\n', differences.Select(d => FirstLine(session.Id, d))));
    }

    /// <summary>The scripts print thousands of lines: shows the first that differs.</summary>
    static string FirstLine(string id, Difference d)
    {
        string[] expected = d.Expected!.ToString().Split('\n'), actual = d.Actual!.ToString().Split('\n');
        int i = 0;
        while (i < expected.Length && i < actual.Length && expected[i] == actual[i]) i++;
        return $"{id} {d.Configuration} line {i}\n  {d.Reference}: {expected.ElementAtOrDefault(i)}\n  {d.Configuration}: {actual.ElementAtOrDefault(i)}";
    }

    [Theory]
    [InlineData("check-js-regexp.js")]
    [InlineData("check-js-regexp-backtracking.js")]
    public void RegExpScripts(string file) => AgreesEverywhere(Script(file, "", file));

    [Theory]
    [InlineData(73)]
    [InlineData(901)]
    [InlineData(771)]
    [InlineData(229)]
    [InlineData(1482)]
    [InlineData(1984)]
    [InlineData(4713)]
    public void Pipelines(int seed)
    {
        // lumen: 105 rounds for the first two seeds, 60000 for the others, and the interpreter only for the short ones.
        bool isLong = seed != 73 && seed != 901 && Full;
        AgreesEverywhere(Script("pipelines " + seed, $"var seed={seed}, rounds={(isLong ? 60000 : 105)};\n",
            "bench-js-pipelines.js", "bench-js-stages.js"), isLong ? [Configuration.Get("default")] : null);
    }

    /// <summary>Programs the fuzzer once found a difference with, minimized.</summary>
    [Fact]
    public void FuzzerRegressions()
    {
        foreach (string path in Directory.GetFiles(s_regressions, "*.js").Order(StringComparer.Ordinal))
        {
            var differences = Comparison.Compare(Session.OfScript(Path.GetFileName(path), File.ReadAllText(path)),
                s_configurations, null, Run, out _);
            Assert.True(differences.Count == 0, string.Join('\n', differences.Select(d => d.Describe(path, 3000))));
        }
    }

    /// <summary>
    /// Fresh generated programs. V8SHARP_FUZZ_SEED and V8SHARP_FUZZ_COUNT choose others;
    /// `dotnet run --project tools/V8Sharp.Diff -- fuzz` runs longer and minimizes.
    /// </summary>
    [Fact]
    public void GeneratedProgramsAgree()
    {
        int seed = Setting("V8SHARP_FUZZ_SEED", 1), count = Setting("V8SHARP_FUZZ_COUNT", Full ? 2000 : 50);
        var fuzzer = new Fuzzer(s_configurations);
        var failures = new List<string>();
        Parallel.For(0, count, s_parallel, k =>
        {
            foreach (var shape in Enum.GetValues<ProgramShape>())
            {
                string source = ProgramGenerator.Generate((ulong)(seed + k), shape).Source;
                if (fuzzer.Check(source, out var d) != Verdict.Diverge) continue;
                lock (failures) failures.Add(d!.Describe($"seed {seed + k} {shape}", 2000));
            }
        });
        Assert.True(failures.Count == 0, string.Join('\n', failures));
    }
}
