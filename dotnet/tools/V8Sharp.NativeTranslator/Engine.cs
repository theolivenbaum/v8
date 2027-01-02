// Loads src/V8Sharp as the compiler sees it.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace V8Sharp.NativeTranslator;

sealed class Engine
{
    public readonly string Source;
    public readonly CSharpCompilation Compilation;
    public readonly INamedTypeSymbol HeapObject, Value;

    public Engine(string dotnet, string? tests = null)
    {
        dotnet = dotnet.Replace('\\', '/');               // (the filters below and the output's names expect one separator)
        Source = $"{dotnet}/src/V8Sharp";
        var options = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, preprocessorSymbols: ["NET11_0", "NET11_0_OR_GREATER", "NET10_0_OR_GREATER", "RELEASE", "V8SHARP_NATIVE_HEAP"]);
        string obj = Source + "/obj/", bin = Source + "/bin/";
        string shell = Path.Combine(dotnet, "src/V8Sharp.D8");
        var files = Directory.EnumerateFiles(Source, "*.cs", SearchOption.AllDirectories).Select(static f => f.Replace('\\', '/')).Where(f => !f.StartsWith(obj) && !f.StartsWith(bin))
            .Concat(Directory.EnumerateFiles(shell, "*.cs"))
            // The test runner's view of the engine uses heap types as well.
            .Concat([Path.Combine(dotnet, "tools/V8Sharp.TestRunner/Engines/V8SharpEngine.cs"), Path.Combine(dotnet, "tools/V8Sharp.TestRunner/Engines/IJsEngine.cs")])
            .Concat(Directory.EnumerateFiles(obj + "Release/net11.0", "*.cs")).Select(static f => f.Replace('\\', '/')).Order(StringComparer.Ordinal);
        // A test project is translated as a part of the engine, whose internals it sees.
        if (tests is not null)
        {
            string project = $"{dotnet}/tests/{tests}";
            files = files.Concat(Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories).Select(static f => f.Replace('\\', '/')).Where(f => !f.StartsWith(project + "/obj/") && !f.StartsWith(project + "/bin/"))).Order(StringComparer.Ordinal);
        }
        var trees = files.AsParallel().AsOrdered().Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f)).ToArray();
        string framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string output = Path.Combine(bin, "Release/net11.0");
        var references = Directory.EnumerateFiles(framework, "*.dll").Where(static f => Path.GetFileName(f) is var n && (n.StartsWith("System.") || n is "mscorlib.dll" or "netstandard.dll" || n.StartsWith("Microsoft.Win32.")) && !n.Contains(".Native"))
            .Concat(Directory.EnumerateFiles(output, "V8Sharp.*.dll")).Select(static f => MetadataReference.CreateFromFile(f));
        if (tests is not null)
        {
            trees = [.. trees, CSharpSyntaxTree.ParseText("global using Xunit;", options, "Xunit.g.cs")];
            references = references.Concat(Directory.EnumerateFiles($"{dotnet}/tests/{tests}/bin/Release/net11.0", "*.dll").Where(f => Path.GetFileName(f) is var n &&
                n is not "V8Sharp.dll" && n != tests + ".dll" && !File.Exists(Path.Combine(output, n)) && !File.Exists(Path.Combine(framework, n)) && !n.StartsWith("ClearScriptV8")).Select(static f => MetadataReference.CreateFromFile(f)));
        }
        Compilation = CSharpCompilation.Create("V8Sharp", trees, references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
            nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true, concurrentBuild: true));
        HeapObject = Compilation.GetTypeByMetadataName("V8Sharp.Objects.HeapObject")!;
        Value = Compilation.GetTypeByMetadataName("V8Sharp.Objects.JSValue")!;
        Skeleton.Engine = this;
        LayOut();
    }

    /// <summary>A class that becomes an object of the native heap.</summary>
    public bool IsHeapType(ITypeSymbol? t)
    {
        for (; t is not null; t = t.BaseType) if (SymbolEqualityComparer.Default.Equals(t, HeapObject)) return true;
        return t is null && false;
    }

    /// <summary>An array whose elements are values or heap references: a HeapArray&lt;T&gt; of the native heap.</summary>
    public bool IsHeapArray(ITypeSymbol? t) => t is IArrayTypeSymbol { Rank: 1, ElementType: var x } && (x.SpecialType == SpecialType.System_Double || x.Name is "PropertyDetails" or "CharPair" || IsValue(x) || IsHeapType(x) || IsHeapArray(x) || x is ITypeParameterSymbol p && IsHeapLike(p));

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

    // ---- Layout: a header word (type number, instance type), then the fields of the base, then a class's own. ----

    public readonly record struct Slot(int Offset, bool Managed, int Size);
    readonly Dictionary<ISymbol, Slot> _slots = new(SymbolEqualityComparer.Default);
    readonly Dictionary<INamedTypeSymbol, int> _sizes = new(SymbolEqualityComparer.Default);
    readonly Dictionary<INamedTypeSymbol, (int First, int Last)> _numbers = new(SymbolEqualityComparer.Default);
    /// <summary>Sizes the layout assumes, for the generated start-up check.</summary>
    public readonly Dictionary<string, int> Assumed = [];

    /// <summary>The field behind an automatic property, or the field itself, with its place.</summary>
    public Slot SlotOf(ISymbol member) => _slots[member];
    public int SizeOf(INamedTypeSymbol t) => _sizes[t];
    public (int First, int Last) NumberOf(INamedTypeSymbol t) => _numbers[t];
    public IEnumerable<(ISymbol Member, ITypeSymbol Type)> Fields(INamedTypeSymbol t) => t.GetMembers().OfType<IFieldSymbol>().Where(static f => !f.IsStatic && !f.IsConst)
        .Select(static f => (f.AssociatedSymbol ?? f, f.Type));

    public void LayOut()
    {
        var all = Types().Where(IsHeapType).ToList();
        int next = 0;
        void Number(INamedTypeSymbol t)
        {
            int first = ++next;
            int offset = t.BaseType is { } b && IsHeapType(b) ? _sizes[b] : 4;
            // Widest first, as the CLR does, so that small fields fill one hole.
            foreach (var (member, type) in Fields(t).OrderByDescending(f => Measure(f.Type)?.Align ?? 4))
            {
                var m = Measure(type);
                (int size, int align) = m ?? (4, 4);
                if (m is not null && !IsHeapType(type)) Assumed[Skeleton.Name(type)] = size;
                if (member.Name == "InstanceType" && SymbolEqualityComparer.Default.Equals(t, HeapObject)) { _slots[member] = new Slot(2, false, 2); continue; } // in the header word
                offset = (offset + align - 1) / align * align;
                _slots[member] = new Slot(offset, m is null, size);
                offset += size;
            }
            _sizes[t] = t.Name == "NumberTag" ? 16 : offset;   // (a heap number has its double at 8: NativeValue)
            foreach (var d in all.Where(x => SymbolEqualityComparer.Default.Equals(x.BaseType, t)).OrderBy(static x => x.ToDisplayString(), StringComparer.Ordinal)) Number(d);
            _numbers[t] = (first, next);
        }
        Number(HeapObject);
    }

    /// <summary>Size and alignment of a type without references the .NET collector must see; null for the others.</summary>
    (int Size, int Align)? Measure(ITypeSymbol t)
    {
        int basic = t.SpecialType switch
        {
            SpecialType.System_Boolean or SpecialType.System_Byte or SpecialType.System_SByte => 1,
            SpecialType.System_Char or SpecialType.System_Int16 or SpecialType.System_UInt16 => 2,
            SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Single => 4,
            SpecialType.System_Int64 or SpecialType.System_UInt64 or SpecialType.System_Double or SpecialType.System_IntPtr or SpecialType.System_UIntPtr => 8,
            _ => 0,
        };
        if (basic != 0) return (basic, basic);
        if (IsHeapType(t) || IsHeapArray(t) || t is ITypeParameterSymbol p && IsHeapLike(p)) return (4, 4);
        if (t is not INamedTypeSymbol { IsValueType: true } n) return null;
        if (n.EnumUnderlyingType is { } u) return Measure(u);
        if (n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return Measure(n.TypeArguments[0]) is { } of ? (of.Size + of.Align, of.Align) : null;
        if (!n.Locations.Any(static l => l.IsInSource)) return null;
        int size = 0, align = 1;
        foreach (var f in n.GetMembers().OfType<IFieldSymbol>().Where(static f => !f.IsStatic))
        {
            if (Measure(f.Type) is not { } m) return null;
            size = (size + m.Align - 1) / m.Align * m.Align + m.Size;
            align = Math.Max(align, m.Align);
        }
        size = (Math.Max(size, 1) + align - 1) / align * align;
        if (n.GetAttributes().FirstOrDefault(static a => a.AttributeClass?.Name == "InlineArrayAttribute") is { } inline) size *= (int)inline.ConstructorArguments[0].Value!;
        return (size, align);
    }

    /// <summary>
    /// Where a field of the heap has references: offsets of words the collector can trust, and negated those
    /// in structs whose layout is the CLR's business, which it checks first.
    /// </summary>
    public IEnumerable<int> Pointers(ITypeSymbol t, Slot s)
    {
        if (s.Managed || !Holds(t) && !IsHeapArray(t) && !(t is ITypeParameterSymbol p && IsHeapLike(p))) yield break;
        if (t is not INamedTypeSymbol { IsValueType: true } || IsValue(t)) { yield return s.Offset; yield break; }
        // (Structs of nothing but values and references, such as the in-object slots, can be trusted too.)
        int sign = OnlyReferences(t) ? 1 : -1;
        for (int at = s.Offset; at < s.Offset + s.Size; at += 4) yield return sign * at;
    }

    bool OnlyReferences(ITypeSymbol t) => IsValue(t) || IsHeapType(t) || IsHeapArray(t) ||
        t is INamedTypeSymbol { IsValueType: true, EnumUnderlyingType: null, SpecialType: SpecialType.None } n && n.Locations.Any(static l => l.IsInSource) &&
        n.GetMembers().OfType<IFieldSymbol>().Where(static f => !f.IsStatic).ToArray() is { Length: > 0 } fields && fields.All(f => OnlyReferences(f.Type));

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
    public string Folder(string? path) => path is null ? "?" : Path.GetRelativePath(Source, path).Replace('\\', '/').Split('/')[0];
}
