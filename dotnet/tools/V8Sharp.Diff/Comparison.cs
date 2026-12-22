// Compares V8Sharp's configurations with real V8, or with each other where the
// oracle is known not to be able to answer.
namespace V8Sharp.Diff;

public sealed record Expectation(string Pattern, string Category, string Reason)
{
    /// <summary>Output that differs from run to run (timings): nothing can be compared.</summary>
    public const string Nondeterministic = "nondeterministic";

    /// <summary>An endless loop, or a test of the host's memory: not run.</summary>
    public const string NotRun = "not-run";

    public bool Matches(string id) =>
        Pattern.EndsWith('*') ? id.StartsWith(Pattern[..^1], StringComparison.Ordinal) : id == Pattern;
}

/// <summary>A session's known differences from the oracle: "pattern TAB category TAB reason" lines.</summary>
public sealed class Expectations
{
    readonly List<Expectation> _list = [];

    public static readonly Expectations None = new();

    public static Expectations Read(string path)
    {
        var e = new Expectations();
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            string[] fields = line.Split('\t');
            e._list.Add(new Expectation(fields[0], fields[1], fields[2]));
        }
        return e;
    }

    public Expectation? For(string id) => _list.Find(e => e.Matches(id));
}

/// <param name="Configuration">The configuration that differs.</param>
/// <param name="Reference">What it was compared with: "v8", or another configuration.</param>
/// <param name="Step">The first step that differs, or -1 for a stale expectation.</param>
public sealed record Difference(string Configuration, string Reference, int Step, StepResult? Expected, StepResult? Actual)
{
    public string Describe(string id, int limit = 400) => Step < 0
        ? $"{id}: {Configuration} agrees with V8; remove its line from the expectations"
        : $"{id} step {Step} {Configuration}\n  {Reference}: {Short(Expected, limit)}\n  {Configuration}: {Short(Actual, limit)}";

    static string Short(StepResult? r, int limit)
    {
        string s = r?.ToString() ?? "(nothing)";
        return s.Length <= limit ? s : s[..limit] + "...";
    }
}

public static class Comparison
{
    /// <summary>
    /// Runs the session everywhere. Each configuration has to agree with V8; for a
    /// session with an expectation the first configuration must still differ (or
    /// the expectation is stale) and the others must agree with the first.
    /// </summary>
    public static List<Difference> Compare(Session session, IReadOnlyList<Configuration> configurations, Expectation? expectation,
        Func<Configuration, Session, IReadOnlyList<StepResult>> run, out IReadOnlyList<StepResult> oracle)
    {
        var differences = new List<Difference>();
        oracle = [];
        if (expectation?.Category == Expectation.NotRun) return differences;
        oracle = run(Configuration.Oracle, session);
        if (expectation?.Category == Expectation.Nondeterministic)
        {
            foreach (var c in configurations) run(c, session);
            return differences;
        }
        IReadOnlyList<StepResult> reference = oracle;
        string name = Configuration.Oracle.Name;
        for (int i = 0; i < configurations.Count; i++)
        {
            var actual = run(configurations[i], session);
            Difference? d = FirstDifference(configurations[i].Name, name, reference, actual);
            if (expectation is not null && i == 0)
            {
                if (d is null) differences.Add(new Difference(configurations[i].Name, name, -1, null, null));
                reference = actual;
                name = configurations[i].Name;
                continue;
            }
            if (d is not null) differences.Add(d);
        }
        return differences;
    }

    static Difference? FirstDifference(string name, string reference, IReadOnlyList<StepResult> expected, IReadOnlyList<StepResult> actual)
    {
        for (int i = 0; i < Math.Max(expected.Count, actual.Count); i++)
        {
            StepResult? e = i < expected.Count ? expected[i] : null, a = i < actual.Count ? actual[i] : null;
            if (e is null || a is null || !a.Agrees(e)) return new Difference(name, reference, i, e, a);
        }
        return null;
    }
}
