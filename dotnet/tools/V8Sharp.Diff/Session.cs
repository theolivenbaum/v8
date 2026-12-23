// What a comparison runs: a sequence of scripts and modules in one realm.
using System.Text;
using System.Text.Json;

namespace V8Sharp.Diff;

public enum StepKind { Script, Module, RegExp }

/// <summary>One source handed to the engine. A regexp step has the pattern in
/// <paramref name="Source"/> and the flags in <paramref name="Key"/>; a module
/// step has its name in <paramref name="Key"/>.</summary>
public sealed record Step(StepKind Kind, string Source, string Key = "", string? Expected = null);

public sealed record ModuleFile(string Specifier, string Referrer, string? Type, string? Key, string? Source);

public sealed record Session(string Id, IReadOnlyList<Step> Steps, IReadOnlyList<ModuleFile> Modules)
{
    public static Session OfScript(string id, string source) => new(id, [new Step(StepKind.Script, source)], []);

    /// <summary>Reads corpus.jsonl of V8Sharp.Lumen.Tests (its README has the format).</summary>
    public static List<Session> ReadCorpus(string directory)
    {
        var files = new Dictionary<string, string>();
        foreach (string f in Directory.GetFiles(Path.Combine(directory, "files"))) files[Path.GetFileName(f)] = File.ReadAllText(f);
        var sessions = new List<Session>();
        foreach (string line in File.ReadLines(Path.Combine(directory, "corpus.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            var steps = new List<Step>();
            foreach (var s in e.GetProperty("steps").EnumerateArray())
            {
                switch (s.GetProperty("kind").GetString())
                {
                    case "regexp":
                        steps.Add(new Step(StepKind.RegExp, Text(s, "pattern")!, Text(s, "flags")!));
                        break;
                    case "module":
                        steps.Add(new Step(StepKind.Module, Source(s, files)!, Text(s, "key") ?? "main", Expected(s)));
                        break;
                    default:
                        string prefix = s.TryGetProperty("strict", out var strict) && strict.GetBoolean() ? "'use strict'; " : "";
                        steps.Add(new Step(StepKind.Script, prefix + Source(s, files), "", Expected(s)));
                        break;
                }
            }
            var modules = new List<ModuleFile>();
            if (e.TryGetProperty("modules", out var list))
            {
                foreach (var m in list.EnumerateArray())
                {
                    modules.Add(new ModuleFile(Text(m, "specifier")!, Text(m, "referrer")!, Text(m, "type"), Text(m, "key"), Source(m, files)));
                }
            }
            sessions.Add(new Session(Text(e, "id")!, steps, modules));
        }
        return sessions;
    }

    static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? String(v) : null;

    /// <summary>GetString, for text with lone surrogates (GetString throws on them).</summary>
    static string String(JsonElement v)
    {
        try { return v.GetString()!; }
        catch (InvalidOperationException) { }
        string raw = v.GetRawText();
        var sb = new StringBuilder(raw.Length);
        for (int i = 1; i < raw.Length - 1; i++)
        {
            char c = raw[i];
            if (c != '\\') { sb.Append(c); continue; }
            c = raw[++i];
            if (c == 'u')
            {
                sb.Append((char)Convert.ToInt32(raw.Substring(i + 1, 4), 16));
                i += 4;
                continue;
            }
            sb.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'f' => '\f', _ => c });
        }
        return sb.ToString();
    }

    static string? Source(JsonElement e, Dictionary<string, string> files)
    {
        if (!e.TryGetProperty("src", out var src)) return null;
        if (src.ValueKind == JsonValueKind.String) return String(src);
        var sb = new StringBuilder();
        foreach (var part in src.EnumerateArray())
        {
            sb.Append(part.ValueKind == JsonValueKind.String ? String(part) : files[part.GetProperty("file").GetString()!]);
        }
        return sb.ToString();
    }

    /// <summary>Lumen's expectation: "value V", "throw Name: message" or "syntax message".</summary>
    static string? Expected(JsonElement e)
    {
        if (!e.TryGetProperty("expected", out var x)) return null;
        string kind = x.GetProperty("out").GetString()!;
        string? value = Text(x, "value"), message = Text(x, "message");
        return kind + " " + value + (message is null ? "" : ": " + message);
    }
}
