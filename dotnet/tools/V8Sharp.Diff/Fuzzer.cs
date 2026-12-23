// The driver of the differential fuzzer: generates programs, compares, and
// minimizes what differs (lumen-difftest's fuzz_parent and minimize_capped).
namespace V8Sharp.Diff;

public enum Verdict
{
    Agree,
    Diverge,

    /// <summary>
    /// Not comparable: a generated program can run, grow or recurse without bound, and
    /// ran out of the time or memory budget or would overflow the stack.
    /// </summary>
    Inconclusive,
}

public sealed class Fuzzer(IReadOnlyList<Configuration> configurations)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(4);

    public Verdict Check(GeneratedProgram program, out Difference? difference)
    {
        difference = null;
        return program.CallsItself ? Verdict.Inconclusive : Check(program.Source, out difference);
    }

    /// <summary>Compares V8 and every configuration on one program.</summary>
    public Verdict Check(string source, out Difference? difference)
    {
        bool inconclusive = false;
        var differences = Comparison.Compare(Session.OfScript("program", source), configurations, null, (c, s) =>
        {
            var r = inconclusive ? [] : SessionRunner.Run(c, s, Timeout);
            if (r.Count == 0 || r[0].Completion == "terminated") inconclusive = true;
            return r;
        }, out _);
        difference = differences.Count == 0 || inconclusive ? null : differences[0];
        return inconclusive ? Verdict.Inconclusive : difference is null ? Verdict.Agree : Verdict.Diverge;
    }

    /// <summary>Statement-granular delta debugging: drops chunks of lines as long as the program still diverges.</summary>
    public string Minimize(GeneratedProgram program)
    {
        List<string> lines = [.. program.Source.Split('\n')];
        int end = program.LastLine;
        for (int chunk = Math.Max((end - program.FirstLine) / 2, 1); ; chunk /= 2)
        {
            for (int i = program.FirstLine; i < end;)
            {
                int stop = Math.Min(i + chunk, end);
                List<string> candidate = [.. lines[..i], .. lines[stop..]];
                if (Check(string.Join('\n', candidate), out _) == Verdict.Diverge)
                {
                    lines = candidate;
                    end -= stop - i;
                }
                else
                {
                    i = stop;
                }
            }
            if (chunk <= 1) break;
        }
        return string.Join('\n', lines);
    }
}
