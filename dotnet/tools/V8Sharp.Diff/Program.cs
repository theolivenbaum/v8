// V8Sharp.Diff: compares V8Sharp's tiers with each other and with real V8.
//
//   corpus DIR [--configs a,b] [--filter TEXT] [--jobs N] [--timeout SECONDS] [--raw 1] [--verbose 1]
//       the sessions of a corpus directory (tests/V8Sharp.Lumen.Tests/corpus)
//   fuzz [--seed N] [--count N] [--minutes M] [--shape TopLevel|Function] [--save DIR] [--jobs N] [--configs a,b]
//       generated programs; without --shape both shapes of each seed. Divergences are minimized
//       and written to DIR. The exit code is 1 if there was one.
//   dump SEED [--shape ...]
//   run FILE [--configs a,b] [--timeout SECONDS]
//       one script; prints what each engine did
using V8Sharp.Diff;

string[] positional = [.. args.TakeWhile(a => !a.StartsWith("--", StringComparison.Ordinal))];
string? Option(string name)
{
    int i = Array.IndexOf(args, "--" + name);
    return i < 0 ? null : i + 1 < args.Length ? args[i + 1] : "";
}

var configurations = (Option("configs") ?? string.Join(',', Configuration.V8Sharp.Keys)).Split(',').Select(Configuration.Get).ToArray();
var timeout = TimeSpan.FromSeconds(double.Parse(Option("timeout") ?? "20"));
int jobs = int.Parse(Option("jobs") ?? "2");

switch (positional.ElementAtOrDefault(0))
{
    case "corpus":
        return Corpus(positional[1]);
    case "run":
    {
        var session = Session.OfScript(positional[1], File.ReadAllText(positional[1]));
        foreach (var c in configurations.Prepend(Configuration.Oracle))
        {
            Console.WriteLine($"--- {c.Name}\n" + string.Join('\n', SessionRunner.Run(c, session, timeout)));
        }
        return 0;
    }
    case "fuzz":
        return Fuzz();
    case "dump":
        Console.Write(ProgramGenerator.Generate(ulong.Parse(positional[1]), Enum.Parse<ProgramShape>(Option("shape") ?? "TopLevel")).Source);
        return 0;
    default:
        Console.Error.WriteLine("usage: V8Sharp.Diff corpus DIR | fuzz | dump SEED | run FILE [options]");
        return 2;
}

int Fuzz()
{
    ulong seed = ulong.Parse(Option("seed") ?? "1");
    int count = int.Parse(Option("count") ?? "1000");
    ProgramShape[] shapes = Option("shape") is { } name ? [Enum.Parse<ProgramShape>(name)] : Enum.GetValues<ProgramShape>();
    var clock = System.Diagnostics.Stopwatch.StartNew();
    var limit = TimeSpan.FromMinutes(double.Parse(Option("minutes") ?? "1000"));
    var fuzzer = new Fuzzer(configurations);
    object gate = new();
    int agreed = 0, skipped = 0, diverged = 0;
    Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = jobs }, (k, loop) =>
    {
        if (clock.Elapsed > limit)
        {
            loop.Stop();
            return;
        }
        foreach (var shape in shapes)
        {
            ulong s = seed + (ulong)k;
            var program = ProgramGenerator.Generate(s, shape);
            var verdict = fuzzer.Check(program.Source, out _);
            string? minimized = null;
            Difference? difference = null;
            if (verdict == Verdict.Diverge)
            {
                minimized = fuzzer.Minimize(program);
                fuzzer.Check(minimized, out difference);
            }
            lock (gate)
            {
                if (verdict == Verdict.Agree) agreed++;
                if (verdict == Verdict.Inconclusive) skipped++;
                if (minimized is not null)
                {
                    diverged++;
                    Console.WriteLine($"DIVERGENCE seed {s} {shape}\n{difference?.Describe("minimized", 3000)}");
                    if (Option("save") is { } directory)
                    {
                        Directory.CreateDirectory(directory);
                        File.WriteAllText(Path.Combine(directory, $"seed-{s}-{shape.ToString().ToLowerInvariant()}.js"), minimized);
                    }
                }
                if ((agreed + skipped + diverged) % 200 == 0) Console.Error.WriteLine($"{agreed + skipped + diverged} programs, {diverged} diverged, {clock.Elapsed.TotalSeconds:F0}s");
            }
        }
    });
    Console.WriteLine($"{agreed} agree, {diverged} diverge, {skipped} over budget; seeds from {seed}, {clock.Elapsed.TotalMinutes:F1} minutes");
    return diverged == 0 ? 0 : 1;
}

int Corpus(string directory)
{
    var sessions = Session.ReadCorpus(directory);
    if (Option("filter") is { } filter) sessions = [.. sessions.Where(s => s.Id.Contains(filter, StringComparison.Ordinal))];
    string known = Path.Combine(directory, "expectations.tsv");
    var expectations = Option("raw") is null && File.Exists(known) ? Expectations.Read(known) : Expectations.None;
    int limit = Option("verbose") is null ? 400 : int.MaxValue;
    var failures = new Dictionary<string, int>();
    var spent = new Dictionary<string, TimeSpan>();
    object gate = new();
    int done = 0, expected = 0, lumenChecked = 0, lumenDiffers = 0;
    Parallel.ForEach(sessions, new ParallelOptions { MaxDegreeOfParallelism = jobs }, session =>
    {
        IReadOnlyList<StepResult> Timed(Configuration c, Session s)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var r = SessionRunner.Run(c, s, timeout);
            lock (gate)
            {
                spent[c.Name] = spent.GetValueOrDefault(c.Name) + clock.Elapsed;
                if (clock.Elapsed.TotalSeconds > 10) Console.WriteLine($"SLOW {s.Id} {c.Name} {clock.Elapsed.TotalSeconds:F1}s");
            }
            return r;
        }
        var expectation = expectations.For(session.Id);
        var differences = Comparison.Compare(session, configurations, expectation, Timed, out var oracle);
        lock (gate)
        {
            if (expectation is not null) expected++;
            foreach (var d in differences)
            {
                failures[d.Configuration] = failures.GetValueOrDefault(d.Configuration) + 1;
                Console.WriteLine("FAIL " + d.Describe(session.Id, limit));
            }
            // Lumen's expectations are only a cross-check of V8's answers.
            for (int i = 0; i < oracle.Count; i++)
            {
                if (session.Steps[i].Expected is not { } lumen || oracle[i].Display is not { } display) continue;
                lumenChecked++;
                if (LumenAgrees(lumen, display)) continue;
                lumenDiffers++;
                if (expectation is null) Console.WriteLine($"LUMEN {session.Id} step {i}\n  lumen: {lumen}\n  v8:    {(display.Length > 400 ? display[..400] + "..." : display)}");
            }
            if (++done % 200 == 0)
            {
                Console.Error.WriteLine($"{done}/{sessions.Count} heap {GC.GetTotalMemory(false) >> 20} MB, process {Environment.WorkingSet >> 20} MB");
            }
        }
    });
    foreach (var c in configurations.Prepend(Configuration.Oracle))
    {
        Console.WriteLine($"{c.Name,-14} {sessions.Count - failures.GetValueOrDefault(c.Name)}/{sessions.Count} sessions as expected, {spent.GetValueOrDefault(c.Name).TotalSeconds:F0}s");
    }
    Console.WriteLine($"{expected} sessions have an expectation; V8 differs from lumen's expected value in {lumenDiffers} of {lumenChecked} steps");
    return failures.Count == 0 ? 0 : 1;
}

// A lumen test states the name of the error it wants, and sometimes the message.
static bool LumenAgrees(string lumen, string v8)
{
    if (lumen == v8) return true;
    // lumen's tests print a BigInt without its suffix.
    if (v8.EndsWith('n') && lumen == v8[..^1]) return true;
    string kind = lumen[..lumen.IndexOf(' ')], text = lumen[(kind.Length + 1)..];
    if (kind == "value" || !(v8.StartsWith("throw ", StringComparison.Ordinal) || v8.StartsWith("syntax ", StringComparison.Ordinal))) return false;
    return text.Length == 0 || v8.Contains(text, StringComparison.Ordinal);
}
