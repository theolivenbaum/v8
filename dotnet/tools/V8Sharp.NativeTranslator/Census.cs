// What a translation has to deal with, counted from symbols rather than text.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace V8Sharp.NativeTranslator;

static class Census
{
    public static void Run(Engine e)
    {
        var errors = e.Compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        Console.WriteLine($"{e.Compilation.SyntaxTrees.Count()} files, {errors.Count} errors");
        foreach (var d in errors.Take(10)) Console.WriteLine("  " + d);

        var types = e.Types().ToList();
        var heap = types.Where(t => e.IsHeapType(t)).ToList();
        Console.WriteLine($"\n{heap.Count} heap classes, {heap.Count(static t => t.IsAbstract)} abstract");
        static IEnumerable<IFieldSymbol> Fields(INamedTypeSymbol t) => t.GetMembers().OfType<IFieldSymbol>().Where(static f => !f.IsStatic && !f.IsConst);
        string Category(ITypeSymbol t) => e.IsValue(t) || e.IsHeapType(t) ? "tagged" : t.IsUnmanagedType ? "raw" : e.Holds(t) ? "managed, holds values: " + t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) : "managed";
        var fields = heap.SelectMany(t => Fields(t).Select(f => (Type: t, Field: f, Category: Category(f.Type)))).ToList();
        foreach (var g in fields.GroupBy(static f => f.Category).OrderByDescending(static g => g.Count())) Console.WriteLine($"  {g.Count(),4} fields {g.Key}" + (g.Count() < 6 || g.Key == "managed" ? ": " + string.Join(", ", g.Take(60).Select(static f => f.Type.Name + "." + f.Field.Name)) : ""));
        Console.WriteLine($"  {heap.Count(t => Fields(t).All(f => !Category(f.Type).StartsWith("managed")))} classes with tagged and raw fields only");

        Console.WriteLine("\nother classes whose instances hold values:");
        foreach (var t in types.Where(t => t.TypeKind == TypeKind.Class && !t.IsStatic && !e.IsHeapType(t) && Fields(t).Any(f => e.Holds(f.Type))).OrderBy(t => e.Folder(t)).ThenBy(static t => t.Name))
            Console.WriteLine($"  {e.Folder(t)}: {t.Name} ({string.Join(", ", Fields(t).Where(f => e.Holds(f.Type)).Select(static f => f.Name).Take(8))})");

        var statics = types.SelectMany(static t => t.GetMembers().OfType<IFieldSymbol>()).Where(f => f.IsStatic && !f.IsConst && e.Holds(f.Type)).ToList();
        Console.WriteLine($"\n{statics.Count} static fields hold values, {statics.Count(static f => !f.IsReadOnly)} not readonly: " + string.Join(", ", statics.Where(static f => !f.IsReadOnly).Select(static f => f.ContainingType.Name + "." + f.Name)));

        int captures = 0, referenceEquals = 0, nullToValue = 0, suppressed = 0, unwrapped = 0, virtuals = 0;
        var capturing = new List<string>(); var iterators = new List<string>();
        Parallel.ForEach(e.Compilation.SyntaxTrees, tree =>
        {
            SemanticModel m = e.Compilation.GetSemanticModel(tree);
            foreach (SyntaxNode n in tree.GetRoot().DescendantNodes())
                switch (n)
                {
                    case AnonymousFunctionExpressionSyntax f:
                        if (m.AnalyzeDataFlow(f) is { Succeeded: true } flow && flow.CapturedInside.Any(c => flow.DataFlowsIn.Contains(c, SymbolEqualityComparer.Default) && (c is ILocalSymbol l && e.Holds(l.Type) || c is IParameterSymbol p && e.Holds(p.Type))))
                            lock (capturing) capturing.Add($"{Path.GetFileName(tree.FilePath)}:{f.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
                        break;
                    case YieldStatementSyntax y:
                        lock (iterators) iterators.Add($"{Path.GetFileName(tree.FilePath)}:{y.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
                        break;
                    case InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "ReferenceEquals" } } i when i.ArgumentList.Arguments.Any(a => e.IsHeapType(m.GetTypeInfo(a.Expression).Type)):
                        Interlocked.Increment(ref referenceEquals); break;
                    case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } s when e.IsHeapType(m.GetTypeInfo(s).Type): Interlocked.Increment(ref suppressed); break;
                    case LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } l when e.IsHeapType(m.GetTypeInfo(l).ConvertedType): Interlocked.Increment(ref nullToValue); break;
                    case ExpressionSyntax x and (IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax):
                    {
                        ISymbol? s = m.GetSymbolInfo(x).Symbol;
                        ITypeSymbol? declared = s switch { ILocalSymbol a => a.Type, IParameterSymbol a => a.Type, IFieldSymbol a => a.Type, IPropertySymbol a => a.Type, IMethodSymbol a => a.ReturnType, _ => null };
                        if (declared is { NullableAnnotation: NullableAnnotation.Annotated } && e.IsHeapType(declared) && m.GetTypeInfo(x).Nullability.FlowState == NullableFlowState.NotNull) Interlocked.Increment(ref unwrapped);
                        break;
                    }
                    case MethodDeclarationSyntax d when m.GetDeclaredSymbol(d) is { } s && (s.IsVirtual || s.IsAbstract || s.IsOverride) && e.IsHeapType(s.ContainingType): Interlocked.Increment(ref virtuals); break;
                }
        });
        Console.WriteLine($"\n{captures + capturing.Count} lambdas capture values: {string.Join(" ", capturing.Order())}");
        Console.WriteLine($"{iterators.Count} yields: {string.Join(" ", iterators.Order())}");
        Console.WriteLine($"{referenceEquals} ReferenceEquals, {nullToValue} null literals, {suppressed} `!`, {unwrapped} uses of a nullable reference known not to be null, {virtuals} virtual methods of heap classes");
    }
}
