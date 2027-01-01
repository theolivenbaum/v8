// Where code keeps references to heap objects outside the heap and the machine stack: what a collector
// has to be told about. Prints one line per place.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace V8Sharp.NativeTranslator;

static class RootCensus
{
    public static void Run(Engine e)
    {
        var lines = new List<string>();
        foreach (var t in e.Types().Where(t => !e.IsHeapType(t) && t.Locations.Any(static l => l.IsInSource)))
            foreach (var f in t.GetMembers().OfType<IFieldSymbol>().Where(static f => !f.IsConst))
                if (e.Holds(f.Type))
                    lines.Add($"{(f.IsStatic ? "static" : t.IsValueType ? "struct" : "class")} {t.ToDisplayString()} :: {f.Type.ToDisplayString()} {(f.AssociatedSymbol ?? f).Name}");
        foreach (var t in e.Types().Where(e.IsHeapType))
        {
            foreach (var f in t.GetMembers().OfType<IFieldSymbol>().Where(static f => f.IsStatic && !f.IsConst)) if (e.Holds(f.Type)) lines.Add($"static {t.ToDisplayString()} :: {f.Type.ToDisplayString()} {f.Name}");
            foreach (var (m, type) in e.Fields(t)) if (e.SlotOf(m).Managed) lines.Add($"slot {t.ToDisplayString()} :: {type.ToDisplayString()} {m.Name}{(e.Holds(type) ? " HOLDS" : "")}");
        }
        foreach (var tree in e.Compilation.SyntaxTrees)
        {
            var model = e.Compilation.GetSemanticModel(tree);
            string At(SyntaxNode n) => $"{Path.GetFileName(tree.FilePath)}:{n.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
            foreach (var n in tree.GetRoot().DescendantNodes())
            {
                if (n is BaseObjectCreationExpressionSyntax or CollectionExpressionSyntax && (model.GetTypeInfo(n).ConvertedType ?? model.GetTypeInfo(n).Type) is { IsReferenceType: true } c && !e.IsHeapType(c) && !e.IsHeapArray(c) && e.Holds(c))
                    lines.Add($"container {At(n)} {c.ToDisplayString()}");
                if (n is ParenthesizedLambdaExpressionSyntax or SimpleLambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax)
                {
                    SyntaxNode body = n is LocalFunctionStatementSyntax l ? (SyntaxNode?)l.Body ?? l.ExpressionBody! : ((AnonymousFunctionExpressionSyntax)n).Body;
                    if (body is null) continue;
                    var flow = body is BlockSyntax b ? model.AnalyzeDataFlow(b) : body is ArrowExpressionClauseSyntax a ? model.AnalyzeDataFlow(a.Expression) : model.AnalyzeDataFlow((ExpressionSyntax)body);
                    var held = flow!.DataFlowsIn.Where(s => e.Holds(s is ILocalSymbol v ? v.Type : s is IParameterSymbol p ? p.Type : null) && !n.Span.Contains(s.DeclaringSyntaxReferences[0].Span)).Select(static s => s.Name).ToList();
                    if (held.Count > 0) lines.Add($"{(n is LocalFunctionStatementSyntax ? "local" : "lambda")} {At(n)} {string.Join(",", held)}");
                }
                if (n is YieldStatementSyntax) lines.Add($"yield {At(n)}");
                if (n is AwaitExpressionSyntax) lines.Add($"await {At(n)}");
            }
        }
        foreach (string s in lines.Distinct().Order(StringComparer.Ordinal)) Console.WriteLine(s);
    }
}
