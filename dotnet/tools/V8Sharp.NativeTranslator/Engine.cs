// Loads src/V8Sharp as the compiler sees it.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace V8Sharp.NativeTranslator;

sealed class Engine
{
    public readonly string Source;
    public readonly CSharpCompilation Compilation;
    public readonly INamedTypeSymbol HeapObject, Value;

    public Engine(string dotnet)
    {
        Source = Path.Combine(dotnet, "src/V8Sharp");
        var options = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, preprocessorSymbols: ["NET11_0", "NET11_0_OR_GREATER", "NET10_0_OR_GREATER", "RELEASE"]);
        string obj = Path.Combine(Source, "obj") + "/", bin = Path.Combine(Source, "bin") + "/";
        var files = Directory.EnumerateFiles(Source, "*.cs", SearchOption.AllDirectories).Where(f => !f.StartsWith(obj) && !f.StartsWith(bin))
            .Concat(Directory.EnumerateFiles(Path.Combine(obj, "Release/net11.0"), "*.cs")).Order(StringComparer.Ordinal);
        var trees = files.AsParallel().AsOrdered().Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f)).ToArray();
        string framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string output = Path.Combine(bin, "Release/net11.0");
        var references = Directory.EnumerateFiles(framework, "*.dll").Where(static f => Path.GetFileName(f) is var n && (n.StartsWith("System.") || n is "mscorlib.dll" or "netstandard.dll" || n.StartsWith("Microsoft.Win32.")) && !n.Contains(".Native"))
            .Concat(Directory.EnumerateFiles(output, "V8Sharp.*.dll")).Select(static f => MetadataReference.CreateFromFile(f));
        Compilation = CSharpCompilation.Create("V8Sharp", trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true, concurrentBuild: true));
        HeapObject = Compilation.GetTypeByMetadataName("V8Sharp.Objects.HeapObject")!;
        Value = Compilation.GetTypeByMetadataName("V8Sharp.Objects.JSValue")!;
    }

    /// <summary>A class that becomes an object of the native heap.</summary>
    public bool IsHeapType(ITypeSymbol? t)
    {
        for (; t is not null; t = t.BaseType) if (SymbolEqualityComparer.Default.Equals(t, HeapObject)) return true;
        return t is null && false;
    }

    /// <summary>A type parameter that stands for heap objects.</summary>
    public bool IsHeapLike(ITypeParameterSymbol p) => p.ConstraintTypes.Any(IsHeapType);

    public bool IsValue(ITypeSymbol? t) => SymbolEqualityComparer.Default.Equals(t, Value);

    /// <summary>Whether a variable of the type holds JavaScript values: itself, in an element, or in a type argument or field of a struct.</summary>
    public bool Holds(ITypeSymbol? t) => Holds(t, 0);
    bool Holds(ITypeSymbol? t, int depth) => t switch
    {
        null => false,
        _ when depth > 4 => false,
        _ when IsValue(t) || IsHeapType(t) => true,
        IArrayTypeSymbol a => Holds(a.ElementType, depth + 1),
        ITypeParameterSymbol p => p.ConstraintTypes.Any(IsHeapType),
        INamedTypeSymbol { TypeKind: TypeKind.Delegate } => false,
        INamedTypeSymbol n => n.TypeArguments.Any(x => Holds(x, depth + 1)) ||
            (n.TypeKind == TypeKind.Struct && n.SpecialType == SpecialType.None && n.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && Holds(f.Type, depth + 1))),
        _ => false,
    };

    public IEnumerable<INamedTypeSymbol> Types()
    {
        var work = new Stack<INamespaceOrTypeSymbol>([Compilation.Assembly.GlobalNamespace]);
        while (work.TryPop(out var s))
            foreach (var m in s.GetMembers())
            {
                if (m is INamespaceOrTypeSymbol t) work.Push(t);
                if (m is INamedTypeSymbol n) yield return n;
            }
    }

    public string Folder(ISymbol s) => Folder(s.Locations.FirstOrDefault(static l => l.IsInSource)?.SourceTree?.FilePath);
    public string Folder(string? path) => path is null ? "?" : Path.GetRelativePath(Source, path).Split('/')[0];
}
