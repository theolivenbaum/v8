// Translates the whole engine in memory, compiles it, and counts the lines that no rule covers.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace V8Sharp.NativeTranslator;

static class Check
{
    /// <summary>Writes a test project as it has to be for the engine over the native heap.</summary>
    public static int Tests(Engine e, string output, string project)
    {
        string source = Path.GetFullPath(Path.Combine(e.Source, "../../tests", project)).Replace('\\', '/') + "/";
        foreach (SyntaxTree tree in e.Compilation.SyntaxTrees.Where(t => t.FilePath.StartsWith(source)))
        {
            string f = Path.Combine(output, tree.FilePath[source.Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f, new Translator(e, e.Compilation.GetSemanticModel(tree)).Visit(tree.GetRoot())!.ToFullString());
        }
        return 0;
    }

    /// <summary>Translates the engine and compiles the result; the number of errors.</summary>
    public static int Run(Engine e, string? output)
    {
        var options = (CSharpParseOptions)e.Compilation.SyntaxTrees.First().Options;
        var done = e.Compilation.SyntaxTrees.Where(static t => Path.GetFileName(t.FilePath) != "NativeValue.cs").AsParallel().AsOrdered().Select(tree =>
        {
            var t = new Translator(e, e.Compilation.GetSemanticModel(tree));
            string text = t.Visit(tree.GetRoot())!.ToFullString();
            return (tree.FilePath, Tree: CSharpSyntaxTree.ParseText(text, options, tree.FilePath), t.Hazards, t.Rules, Lines: tree.GetText().Lines.Count);
        }).ToList();
        string generated = Skeleton.Generate(e), stubs = HelperStubs.Generate(e);
        if (output is not null)
        {
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "Skeleton.g.cs"), generated);
            File.WriteAllText(Path.Combine(output, "HelperStubs.g.cs"), stubs);
            foreach (var d in done) { string f = Path.Combine(output, Path.GetRelativePath(e.Source, d.FilePath).Replace('\\', '/').Replace("../", "")); Directory.CreateDirectory(Path.GetDirectoryName(f)!); File.WriteAllText(f, d.Tree.ToString()); }
        }
        var c = CSharpCompilation.Create("V8Sharp", [.. done.Select(static d => d.Tree), CSharpSyntaxTree.ParseText(generated, options, "Skeleton.g.cs"), CSharpSyntaxTree.ParseText(stubs, options, "HelperStubs.g.cs"), .. Directory.EnumerateFiles(Path.Combine(e.Source, "../V8Sharp.Native"), "*.cs", SearchOption.AllDirectories).Where(static f => !f.Contains("/obj/") && !f.Contains("/bin/")).Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f))], e.Compilation.References, e.Compilation.Options);
        var errors = c.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();

        Console.WriteLine("rules applied: " + string.Join(", ", done.SelectMany(static d => d.Rules).GroupBy(static r => r.Key).OrderByDescending(static g => g.Sum(static r => r.Value)).Select(static g => $"{g.Key} {g.Sum(static r => r.Value)}")));
        Console.WriteLine($"\n{"folder",-14}{"lines",8}{"errors",8}{"hazards",8}{"by hand",9}");
        foreach (var g in done.GroupBy(d => e.Folder(d.FilePath)).OrderByDescending(static g => g.Sum(static d => d.Lines)))
        {
            var paths = g.Select(static d => d.FilePath).ToHashSet();
            int bad = errors.Where(x => paths.Contains(x.Location.SourceTree?.FilePath ?? "")).Select(static x => (x.Location.SourceTree!.FilePath, x.Location.GetLineSpan().StartLinePosition.Line)).Distinct().Count();
            int hazards = g.Sum(static d => d.Hazards.Select(static h => h.Line).Distinct().Count()), lines = g.Sum(static d => d.Lines);
            Console.WriteLine($"{g.Key,-14}{lines,8}{bad,8}{hazards,8}{100.0 * (bad + hazards) / lines,8:f1}%");
        }
        Console.WriteLine($"\n{errors.Count} errors:");
        foreach (var g in errors.GroupBy(static x => x.Id).OrderByDescending(static g => g.Count()).Take(25)) Console.WriteLine($"  {g.Count(),5} {g.Key} {string.Join(" | ", g.Take(3).Select(static x => $"{Path.GetFileName(x.Location.SourceTree?.FilePath)}:{x.Location.GetLineSpan().StartLinePosition.Line + 1} {x.GetMessage()}"))}");
        if (output is not null) File.WriteAllLines(Path.Combine(output, "errors.txt"), errors.Select(static x => $"{Path.GetFileName(x.Location.SourceTree?.FilePath)}:{x.Location.GetLineSpan().StartLinePosition.Line + 1} {x.Id} {x.GetMessage()}").Order());
        Console.WriteLine("\nhazards:");
        foreach (var g in done.SelectMany(static d => d.Hazards).GroupBy(static h => h.What).OrderByDescending(static g => g.Count())) Console.WriteLine($"  {g.Count(),5} {g.Key}");
        return errors.Count;
    }
}
