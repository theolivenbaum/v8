// Rewrites the engine's source for heap references that are structs. Every rule works on the types the
// compiler sees in the original, so what would change meaning without an error is covered too.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace V8Sharp.NativeTranslator;

sealed class Translator(Engine e, SemanticModel model) : CSharpSyntaxRewriter
{
    const string R = "global::V8Sharp.Objects.Ref.";
    int _temporaries;
    /// <summary>Lines whose meaning changes and that no rule covers: (line, what).</summary>
    public readonly List<(int Line, string What)> Hazards = [];
    public readonly Dictionary<string, int> Rules = [];

    string Temp() => "__t" + _temporaries++;
    void Rule(string name) => Rules[name] = Rules.GetValueOrDefault(name) + 1;
    void Hazard(SyntaxNode n, string what) => Hazards.Add((n.GetLocation().GetLineSpan().StartLinePosition.Line, what));
    bool Heap(ITypeSymbol? t) => e.IsHeapType(t) || t is ITypeParameterSymbol p && e.IsHeapLike(p);
    bool Heap(ExpressionSyntax x) => Heap(model.GetTypeInfo(x).Type);
    ExpressionSyntax V(ExpressionSyntax x) => ((ExpressionSyntax)Visit(x)!).WithoutTrivia();
    static ExpressionSyntax Parse(string s, SyntaxNode like) => ParseExpression(s).WithTriviaFrom(like);

    // ---- Types and declarations ----

    public override SyntaxNode? VisitNullableType(NullableTypeSyntax n)
    {
        if (!Heap(model.GetTypeInfo(n.ElementType).Type)) return base.VisitNullableType(n);
        Rule("nullable annotation");
        return ((TypeSyntax)Visit(n.ElementType)!).WithTriviaFrom(n);
    }

    public override SyntaxNode? VisitTypeParameterConstraintClause(TypeParameterConstraintClauseSyntax n)
    {
        if (!n.Constraints.OfType<TypeConstraintSyntax>().Any(c => e.IsHeapType(model.GetTypeInfo(c.Type).Type))) return base.VisitTypeParameterConstraintClause(n);
        Rule("type parameter constraint");
        return ParseMemberDeclaration($"void M<{n.Name}>() where {n.Name} : struct, global::V8Sharp.Objects.IHeapRef<{n.Name}> {{}}") is MethodDeclarationSyntax m ? m.ConstraintClauses[0].WithTriviaFrom(n) : n;
    }

    public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax n)
    {
        if (model.GetDeclaredSymbol(n) is not { } t || !e.IsHeapType(t)) return base.VisitClassDeclaration(n);
        Rule("class to struct");
        var c = (ClassDeclarationSyntax)base.VisitClassDeclaration(n)!;
        var modifiers = c.Modifiers.Where(static m => !m.IsKind(SyntaxKind.AbstractKeyword) && !m.IsKind(SyntaxKind.SealedKeyword) && !m.IsKind(SyntaxKind.PartialKeyword)).Append(Token(SyntaxKind.PartialKeyword).WithTrailingTrivia(Space));
        // A primary constructor becomes an ordinary one: its parameters would be state of the reference.
        var members = c.Members;
        if (c.ParameterList is { } p) members = members.Insert(0, ParseMemberDeclaration($"public {c.Identifier.Text}{p.ToString().ReplaceLineEndings(" ")} {{ }}")!);
        else if (!t.Constructors.Any(static k => !k.IsStatic && !k.IsImplicitlyDeclared)) { }
        var interfaces = t.Interfaces.Length == 0 ? null : c.BaseList;
        return StructDeclaration(c.AttributeLists, TokenList(modifiers), Token(SyntaxKind.StructKeyword).WithTrailingTrivia(Space), c.Identifier.WithTrailingTrivia(LineFeed), c.TypeParameterList, null,
            interfaces is null ? null : BaseList(SeparatedList<BaseTypeSyntax>(t.Interfaces.Select(static i => SimpleBaseType(ParseTypeName(Skeleton.Name(i)))))), c.ConstraintClauses, c.OpenBraceToken.IsKind(SyntaxKind.None) ? Token(SyntaxKind.OpenBraceToken) : c.OpenBraceToken, members, c.CloseBraceToken.IsKind(SyntaxKind.None) ? Token(SyntaxKind.CloseBraceToken) : c.CloseBraceToken, default).WithTriviaFrom(n);
    }

    static SyntaxTokenList Plain(SyntaxTokenList m)
    {
        bool isProtected = m.Any(SyntaxKind.ProtectedKeyword);
        var kept = m.Where(static t => t.Kind() is not (SyntaxKind.AbstractKeyword or SyntaxKind.VirtualKeyword or SyntaxKind.OverrideKeyword or SyntaxKind.SealedKeyword or SyntaxKind.ProtectedKeyword) ).ToList();
        if (isProtected) { kept.RemoveAll(static t => t.Kind() is SyntaxKind.PrivateKeyword or SyntaxKind.InternalKeyword); kept.Insert(0, Token(SyntaxKind.InternalKeyword).WithTrailingTrivia(Space)); }
        return TokenList(kept);
    }
    bool InHeapType(SyntaxNode n) => n.Parent is ClassDeclarationSyntax c && model.GetDeclaredSymbol(c) is { } t && e.IsHeapType(t);
    static readonly ArrowExpressionClauseSyntax Throw = ArrowExpressionClause(ParseExpression(" throw null!"));
    static readonly SyntaxToken Semicolon = Token(SyntaxKind.SemicolonToken).WithTrailingTrivia(LineFeed);

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax n)
    {
        var m = (MethodDeclarationSyntax)base.VisitMethodDeclaration(n)!;
        if (!InHeapType(n)) return m;
        if (n.Modifiers.Any(SyntaxKind.VirtualKeyword) || n.Modifiers.Any(SyntaxKind.AbstractKeyword)) Hazard(n, "virtual method of a heap type needs a dispatch on the instance type");
        if (n.Identifier.Text == "ToString") return m;
        m = m.WithModifiers(Plain(m.Modifiers));
        return m.Body is null && m.ExpressionBody is null && n.Modifiers.Any(SyntaxKind.AbstractKeyword) ? m.WithExpressionBody(Throw).WithSemicolonToken(Semicolon) : m;
    }

    public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax n)
    {
        var p = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration(n)!;
        if (!InHeapType(n) || n.Modifiers.Any(SyntaxKind.StaticKeyword)) return p;
        if (n.Modifiers.Any(SyntaxKind.VirtualKeyword) || n.Modifiers.Any(SyntaxKind.AbstractKeyword)) Hazard(n, "virtual property of a heap type needs a dispatch on the instance type");
        p = p.WithModifiers(Plain(p.Modifiers));
        bool automatic = p.AccessorList is { } l && l.Accessors.All(static a => a.Body is null && a.ExpressionBody is null);
        if (!automatic) return p;
        Rule("field of a heap object");
        return ParseMemberDeclaration($"{string.Concat(p.Modifiers.Where(static t => !t.IsKind(SyntaxKind.RequiredKeyword)).Select(static t => t.Text + " "))}ref {p.Type.ToString()} {p.Identifier.Text} => ref {R}Field<{p.Type.ToString()}>();")!.WithTriviaFrom(n);
    }

    public override SyntaxNode? VisitFieldDeclaration(FieldDeclarationSyntax n)
    {
        var f = (FieldDeclarationSyntax)base.VisitFieldDeclaration(n)!;
        if (!InHeapType(n) || n.Modifiers.Any(SyntaxKind.StaticKeyword) || n.Modifiers.Any(SyntaxKind.ConstKeyword)) return f;
        Rule("field of a heap object");
        if (f.Declaration.Variables.Count > 1) Hazard(n, "several fields in one declaration");
        string modifiers = string.Concat(Plain(f.Modifiers).Where(static t => t.Kind() is not (SyntaxKind.ReadOnlyKeyword or SyntaxKind.VolatileKeyword)).Select(static t => t.Text + " "));
        return ParseMemberDeclaration($"{modifiers}ref {f.Declaration.Type} {f.Declaration.Variables[0].Identifier.Text} => ref {R}Field<{f.Declaration.Type}>();")!.WithTriviaFrom(n);
    }

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax n)
    {
        var c = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(n)!;
        return InHeapType(n) && !n.Modifiers.Any(SyntaxKind.StaticKeyword) ? c.WithInitializer(null).WithModifiers(TokenList(Token(SyntaxKind.PublicKeyword).WithTrailingTrivia(Space))).WithLeadingTrivia(n.GetLeadingTrivia()) : c;
    }

    public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax n)
    {
        if (n.Parent is MemberAccessExpressionSyntax m && m.Name == n || n.Parent is QualifiedNameSyntax q && q.Right == n || model.GetSymbolInfo(n).Symbol is not { } s) return n;
        if (s is INamedTypeSymbol { ContainingType: { } c } t && e.IsHeapType(c)) { Rule("nested type of a base"); return ParseTypeName(Skeleton.Name(t)).WithTriviaFrom(n); }
        return n;
    }

    // ---- Expressions ----

    public override SyntaxNode? VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax n)
    {
        if (!n.IsKind(SyntaxKind.SuppressNullableWarningExpression) || !(Heap(n.Operand) || Heap(model.GetTypeInfo(n).ConvertedType))) return base.VisitPostfixUnaryExpression(n);
        Rule("null suppression");
        return V(n.Operand).WithTriviaFrom(n);
    }

    public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax n)
    {
        if (!n.IsKind(SyntaxKind.NullLiteralExpression) || !Heap(model.GetTypeInfo(n).ConvertedType)) return n;
        Rule("null");
        return Parse($"default({Skeleton.Name(model.GetTypeInfo(n).ConvertedType!)})", n);
    }

    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax n)
    {
        if (model.GetSymbolInfo(n).Symbol is IMethodSymbol m)
        {
            var a = n.ArgumentList.Arguments;
            if (m is { Name: "ReferenceEquals", ContainingType.SpecialType: SpecialType.System_Object } && a.Any(x => Heap(x.Expression)))
            {
                Rule("ReferenceEquals");
                return Parse($"{R}Same({V(a[0].Expression)}, {V(a[1].Expression)})", n);
            }
            if (m is { Name: "As", ContainingType.Name: "Unsafe", TypeArguments: [var to] } && Heap(to))
            {
                Rule("Unsafe.As");
                return Parse($"{R}Unchecked<{Skeleton.Name(to)}>({V(a[0].Expression)})", n);
            }
            if (m is { Name: "GetType", ContainingType.SpecialType: SpecialType.System_Object } && n.Expression is MemberAccessExpressionSyntax { Expression: var on } && Heap(on)) Hazard(n, "GetType of a heap object");
        }
        return base.VisitInvocationExpression(n);
    }

    public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax n)
    {
        if (n.IsKind(SyntaxKind.IsExpression) && Heap(model.GetTypeInfo(n.Right).Type) && Heap(n.Left)) { Rule("is"); return Parse($"{R}Is<{Visit(n.Right)}>({V(n.Left)})", n); }
        if (n.IsKind(SyntaxKind.AsExpression) && Heap(model.GetTypeInfo(n.Right).Type)) { Rule("as"); return Parse($"{R}As<{Visit(n.Right)}>({V(n.Left)})", n); }
        if (n.IsKind(SyntaxKind.CoalesceExpression) && Heap(n.Left))
        {
            Rule("??");
            string t = Temp();
            return Parse($"({R}Has({V(n.Left)}, out var {t}) ? {t} : {V(n.Right)})", n);
        }
        return base.VisitBinaryExpression(n);
    }

    public override SyntaxNode? VisitAssignmentExpression(AssignmentExpressionSyntax n)
    {
        if (!n.IsKind(SyntaxKind.CoalesceAssignmentExpression) || !Heap(n.Left)) return base.VisitAssignmentExpression(n);
        if (n.Left is not (IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax or ThisExpressionSyntax })) Hazard(n, "??= evaluates its target twice");
        Rule("??=");
        string left = V(n.Left).ToString(), right = V(n.Right).ToString();
        return n.Parent is ExpressionStatementSyntax ? Parse($"{left} = {R}Has({left}, out var {Temp()}) ? {left} : {right}", n) : Parse($"({left} = {R}Has({left}, out var {Temp()}) ? {left} : {right})", n);
    }

    public override SyntaxNode? VisitConditionalAccessExpression(ConditionalAccessExpressionSyntax n)
    {
        if (!Heap(n.Expression)) return base.VisitConditionalAccessExpression(n);
        Rule("?.");
        string t = Temp(), target = V(n.Expression).ToString(), rest = Visit(n.WhenNotNull)!.ToString();
        ITypeSymbol? type = model.GetTypeInfo(n).Type;
        if (n.Parent is ExpressionStatementSyntax || type is null or { SpecialType: SpecialType.System_Void }) { Hazard(n, "?. as a statement"); return Parse($"{R}Has({target}, out var {t}) ? {t}{rest} : default", n); }
        string cast = type.IsValueType && !Heap(type) ? $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})" : "";
        return Parse($"({R}Has({target}, out var {t}) ? {cast}{t}{rest} : default)", n);
    }

    public override SyntaxNode? VisitCastExpression(CastExpressionSyntax n)
    {
        if (!Heap(model.GetTypeInfo(n.Type).Type) || n.Expression.IsKind(SyntaxKind.NullLiteralExpression) || model.GetTypeInfo(n.Expression).Type is not { } from || !Heap(from)) return base.VisitCastExpression(n);
        Rule("cast");
        return Parse($"{R}Cast<{Visit(n.Type)}>({V(n.Expression)})", n);
    }

    public override SyntaxNode? VisitIsPatternExpression(IsPatternExpressionSyntax n)
    {
        if (model.GetTypeInfo(n.Expression).Type is not { } type || !Heap(type)) return base.VisitIsPatternExpression(n);
        if (Pattern(V(n.Expression).ToString(), Skeleton.Name(type), n.Pattern) is { } s) { Rule("is pattern"); return Parse("(" + s + ")", n); }
        Hazard(n, "pattern on a heap reference: " + n.Pattern.Kind());
        return base.VisitIsPatternExpression(n);
    }

    /// <summary>A pattern on a heap reference as a condition; null when there is no rule.</summary>
    string? Pattern(string x, string type, PatternSyntax p)
    {
        switch (p)
        {
            case ParenthesizedPatternSyntax q: return Pattern(x, type, q.Pattern);
            case ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } }: return $"{R}IsNull({x})";
            case ConstantPatternSyntax c when model.GetSymbolInfo(c.Expression).Symbol is INamedTypeSymbol t: return $"{R}Is<{Skeleton.Name(t)}>({x})";
            case UnaryPatternSyntax { Pattern: var q }: return Pattern(x, type, q) is { } s ? $"!({s})" : null;
            case BinaryPatternSyntax b when !b.DescendantNodes().OfType<SingleVariableDesignationSyntax>().Any():
            {
                string t = Temp();
                return Pattern(t, type, b.Left) is { } l && Pattern(t, type, b.Right) is { } r ? $"{R}Let({x}, out var {t}) && ({l} {(b.IsKind(SyntaxKind.OrPattern) ? "||" : "&&")} {r})" : null;
            }
            case TypePatternSyntax t: return $"{R}Is<{Visit(t.Type)}>({x})";
            case DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax v } d: return $"{R}Is<{Visit(d.Type)}>({x}, out {Visit(d.Type)} {v.Identifier.Text})";
            case DeclarationPatternSyntax { Designation: DiscardDesignationSyntax } d: return $"{R}Is<{Visit(d.Type)}>({x})";
            case VarPatternSyntax { Designation: SingleVariableDesignationSyntax v }: return $"{R}Let({x}, out var {v.Identifier.Text})";
            case RecursivePatternSyntax { PositionalPatternClause: null } r:
            {
                string name = r.Designation is SingleVariableDesignationSyntax v ? v.Identifier.Text : Temp();
                string inner = r.Type is null ? $"{R}Has({x}, out var {name})" : $"{R}Is<{Visit(r.Type)}>({x}, out {Visit(r.Type)} {name})";
                foreach (SubpatternSyntax sub in r.PropertyPatternClause?.Subpatterns ?? [])
                {
                    if (sub.ExpressionColon is not { } colon) return null;
                    ExpressionSyntax last = colon.Expression;
                    ISymbol? member = model.GetSymbolInfo(last is MemberAccessExpressionSyntax a ? a.Name : last).Symbol;
                    ITypeSymbol? t = member switch { IPropertySymbol q => q.Type, IFieldSymbol q => q.Type, _ => null };
                    if (t is null) return null;
                    if (last is MemberAccessExpressionSyntax) return null;
                    string value = $"{name}.{last}";
                    if (!Heap(t)) inner += $" && {value} is {Visit(sub.Pattern)}";
                    else if (Pattern(value, Skeleton.Name(t), sub.Pattern) is { } q) inner += " && " + q;
                    else return null;
                }
                return inner;
            }
            default: return null;
        }
    }

    void SwitchOn(ExpressionSyntax governing, SyntaxNode n, IEnumerable<PatternSyntax> patterns)
    {
        if (Heap(governing) || patterns.Any(p => p.DescendantNodesAndSelf().OfType<TypeSyntax>().Any(t => Heap(model.GetTypeInfo(t).Type)))) Hazard(n, "switch on the type of a heap reference");
    }
    public override SyntaxNode? VisitSwitchExpression(SwitchExpressionSyntax n) { SwitchOn(n.GoverningExpression, n, n.Arms.Select(static a => a.Pattern)); return base.VisitSwitchExpression(n); }
    public override SyntaxNode? VisitSwitchStatement(SwitchStatementSyntax n) { SwitchOn(n.Expression, n, n.Sections.SelectMany(static s => s.Labels).OfType<CasePatternSwitchLabelSyntax>().Select(static l => l.Pattern)); return base.VisitSwitchStatement(n); }

    string Sink(ExpressionSyntax x) => x.Parent switch
    {
        ArgumentSyntax { Parent.Parent: { } call } => model.GetSymbolInfo(call).Symbol is { } m ? "argument of " + m.ContainingType.Name + "." + m.Name : "argument",
        InterpolationSyntax => "interpolated string",
        MemberAccessExpressionSyntax m => "call of ." + m.Name,
        BinaryExpressionSyntax b => "operand of " + b.OperatorToken.Text,
        { } p => p.Kind().ToString(),
        _ => "?",
    };

    /// <summary>Boxing: a struct stored as an object hides the reference from the collector and compares by box.</summary>
    public override SyntaxNode? Visit(SyntaxNode? n)
    {
        if (n is ExpressionSyntax x && x is not (PostfixUnaryExpressionSyntax or LiteralExpressionSyntax or ParenthesizedExpressionSyntax) && model.GetTypeInfo(x) is { Type: { } t, ConvertedType.SpecialType: SpecialType.System_Object } && Heap(t) &&
            !(x.Parent is MemberAccessExpressionSyntax of && of.Name == x) &&
            !(x.Parent is PostfixUnaryExpressionSyntax) && !(x.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression }) && // == has an operator now, or fails to compile
            !(x.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax i } && model.GetSymbolInfo(i).Symbol is { Name: "ReferenceEquals" or "As" })) Hazard(x, "heap reference stored as object: " + Sink(x));
        return base.Visit(n);
    }
}
