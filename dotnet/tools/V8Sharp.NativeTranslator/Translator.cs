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
    bool Heap(ITypeSymbol? t) => e.IsHeapType(t) || e.IsHeapArray(t) || t is ITypeParameterSymbol p && e.IsHeapLike(p);
    bool Heap(ExpressionSyntax x) => Heap(model.GetTypeInfo(x).Type);
    ExpressionSyntax V(ExpressionSyntax x) => ((ExpressionSyntax)Visit(x)!).WithoutTrivia();
    // `::` would start a format inside an interpolated string.
    static ExpressionSyntax Parse(string s, SyntaxNode like) => ParseExpression(like.Ancestors().Any(static a => a is InterpolationSyntax) ? "(" + s + ")" : s).WithTriviaFrom(like);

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
        if (model.GetDeclaredSymbol(n) is not { } t) return base.VisitClassDeclaration(n);
        if (!e.IsHeapType(t))
        {
            // The generated half of a nested heap type reopens its container.
            var k = (ClassDeclarationSyntax)base.VisitClassDeclaration(n)!;
            return n.Members.OfType<ClassDeclarationSyntax>().Any(x => e.IsHeapType(model.GetDeclaredSymbol(x))) && !n.Modifiers.Any(SyntaxKind.PartialKeyword)
                ? k.WithModifiers(k.Modifiers.Add(Token(SyntaxKind.PartialKeyword).WithTrailingTrivia(Space))) : k;
        }
        Rule("class to struct");
        var c = (ClassDeclarationSyntax)base.VisitClassDeclaration(n)!;
        var modifiers = c.Modifiers.Where(static m => !m.IsKind(SyntaxKind.AbstractKeyword) && !m.IsKind(SyntaxKind.SealedKeyword) && !m.IsKind(SyntaxKind.PartialKeyword) && !m.IsKind(SyntaxKind.PrivateKeyword)).Append(Token(SyntaxKind.PartialKeyword).WithTrailingTrivia(Space));
        if (t.DeclaredAccessibility == Accessibility.Private) modifiers = modifiers.Prepend(Token(SyntaxKind.InternalKeyword).WithTrailingTrivia(Space)); // the dispatch names it
        // `new T(...)` allocates, then calls __init: the field initializers (one __f per part of the class),
        // the base's __init, the body. A primary constructor's parameters are parameters of all of them.
        var members = c.Members;
        int part = t.DeclaringSyntaxReferences.ToList().FindIndex(r => r.SyntaxTree == n.SyntaxTree && r.Span == n.Span);
        IMethodSymbol? primary = Skeleton.Primary(t);
        var inits = new List<string>();
        foreach (MemberDeclarationSyntax x in n.Members)
        {
            if (x is FieldDeclarationSyntax f && !f.Modifiers.Any(SyntaxKind.StaticKeyword) && !f.Modifiers.Any(SyntaxKind.ConstKeyword))
                inits.AddRange(f.Declaration.Variables.Where(static v => v.Initializer is not null).Select(v => $"{v.Identifier.Text} = {Visit(v.Initializer!.Value)};"));
            if (x is PropertyDeclarationSyntax { Initializer: { } i } q && !q.Modifiers.Any(SyntaxKind.StaticKeyword)) inits.Add($"{q.Identifier.Text} = {Visit(i.Value)};");
        }
        members = members.Add(ParseMemberDeclaration($"\ninternal void __f{part}({(primary is null ? "" : Skeleton.Parameters(e, primary))}) {{ {string.Join("\n", inits)} }}\n")!);
        if (n.ParameterList is not null)
        {
            string up = e.IsHeapType(t.BaseType) ? $"(({Skeleton.Name(t.BaseType!)})this).__init{(n.BaseList?.Types.FirstOrDefault() is PrimaryConstructorBaseTypeSyntax b ? Visit(b.ArgumentList)!.ToString() : "()")};" : "";
            members = members.Add(ParseMemberDeclaration($"\ninternal void __init({Skeleton.Parameters(e, primary!)}) {{ {Skeleton.Initializers(t)} {up} }}\n")!);
        }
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
        if (n.Identifier.Text == "ToString" && n.ParameterList.Parameters.Count == 0) return m.WithModifiers(TokenList(Token(SyntaxKind.InternalKeyword).WithTrailingTrivia(Space))).WithIdentifier(Identifier("ToString__impl")).WithLeadingTrivia(n.GetLeadingTrivia());
        m = m.WithModifiers(Plain(m.Modifiers));
        if (Skeleton.IsVirtual(model.GetDeclaredSymbol(n)!)) m = m.WithIdentifier(Identifier(n.Identifier.Text + "__impl").WithTriviaFrom(n.Identifier));
        return m.Body is null && m.ExpressionBody is null && n.Modifiers.Any(SyntaxKind.AbstractKeyword) ? m.WithExpressionBody(Throw).WithSemicolonToken(Semicolon) : m;
    }

    public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax n)
    {
        var p = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration(n)!;
        if (!InHeapType(n) || n.Modifiers.Any(SyntaxKind.StaticKeyword)) return p;
        if (n.Modifiers.Any(SyntaxKind.VirtualKeyword) || n.Modifiers.Any(SyntaxKind.AbstractKeyword)) Hazard(n, "virtual property of a heap type needs a dispatch on the instance type");
        p = p.WithModifiers(Plain(p.Modifiers));
        bool automatic = p.AccessorList is { } l && l.Accessors.All(static a => a.Body is null && a.ExpressionBody is null);
        IPropertySymbol symbol = model.GetDeclaredSymbol(n)!;
        if (Skeleton.IsVirtual(symbol))
        {
            p = p.WithIdentifier(Identifier(n.Identifier.Text + "__impl").WithTriviaFrom(n.Identifier));
            if (symbol.IsAbstract) return ParseMemberDeclaration($"internal {p.Type} {p.Identifier.Text} => throw null!;")!.WithTriviaFrom(n);
        }
        if (!automatic) return p;
        Rule("field of a heap object");
        return ParseMemberDeclaration($"{string.Concat(p.Modifiers.Where(static t => !t.IsKind(SyntaxKind.RequiredKeyword)).Select(static t => t.Text + " "))}ref {p.Type.ToString()} {p.Identifier.Text} => {Place(symbol, p.Type.ToString())};")!.WithTriviaFrom(n);
    }

    string Place(ISymbol member, string type)
    {
        Engine.Slot s = e.SlotOf(member);
        return $"ref {R}{(!s.Managed ? "At" : (member is IFieldSymbol f ? f.Type : ((IPropertySymbol)member).Type).IsReferenceType ? "Managed" : "Boxed")}<{type}>(Ptr, {s.Offset})";
    }

    public override SyntaxNode? VisitFieldDeclaration(FieldDeclarationSyntax n)
    {
        var f = (FieldDeclarationSyntax)base.VisitFieldDeclaration(n)!;
        if (!InHeapType(n) || n.Modifiers.Any(SyntaxKind.StaticKeyword) || n.Modifiers.Any(SyntaxKind.ConstKeyword)) return f;
        Rule("field of a heap object");
        if (f.Declaration.Variables.Count > 1) Hazard(n, "several fields in one declaration");
        string modifiers = string.Concat(Plain(f.Modifiers).Where(static t => t.Kind() is not (SyntaxKind.ReadOnlyKeyword or SyntaxKind.VolatileKeyword)).Select(static t => t.Text + " "));
        return ParseMemberDeclaration($"{modifiers}ref {f.Declaration.Type} {f.Declaration.Variables[0].Identifier.Text} => {Place(model.GetDeclaredSymbol(n.Declaration.Variables[0])!, f.Declaration.Type.ToString())};")!.WithTriviaFrom(n);
    }

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax n)
    {
        var c = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(n)!;
        if (!InHeapType(n) || n.Modifiers.Any(SyntaxKind.StaticKeyword)) return c;
        INamedTypeSymbol t = model.GetDeclaredSymbol(n)!.ContainingType;
        bool same = n.Initializer.IsKind(SyntaxKind.ThisConstructorInitializer);
        string head = same ? $"__init{c.Initializer!.ArgumentList};" : Skeleton.Initializers(t) + (e.IsHeapType(t.BaseType) ? $" (({Skeleton.Name(t.BaseType!)})this).__init{c.Initializer?.ArgumentList.ToString() ?? "()"};" : "");
        string body = c.Body is { } b ? b.ToString() : $"{{ {c.ExpressionBody!.Expression}; }}";
        return ParseMemberDeclaration($"internal void __init({Skeleton.Parameters(e, model.GetDeclaredSymbol(n)!)}) {{ {head}\n{body} }}")!.WithTriviaFrom(n);
    }

    public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax n)
    {
        if (n.Parent is MemberAccessExpressionSyntax m && m.Name == n || n.Parent is QualifiedNameSyntax q && q.Right == n || model.GetSymbolInfo(n).Symbol is not { } s) return n;
        if (s is INamedTypeSymbol { ContainingType: { } c } t && e.IsHeapType(c)) { Rule("nested type of a base"); return ParseTypeName(Skeleton.Name(t)).WithTriviaFrom(n); }
        return n;
    }

    // ---- Arrays of values and references ----

    public override SyntaxNode? VisitArrayType(ArrayTypeSyntax n)
    {
        if (n.Parent is ArrayCreationExpressionSyntax or StackAllocArrayCreationExpressionSyntax || model.GetTypeInfo(n).Type is not { } t || Skeleton.Name(t) is var name && !name.Contains("HeapArray<")) return base.VisitArrayType(n);
        Rule("array type");
        return ParseTypeName(name).WithTriviaFrom(n);
    }

    SyntaxNode Elements(ITypeSymbol t, InitializerExpressionSyntax i, SyntaxNode n)
    {
        Rule("array literal");
        return Parse($"global::V8Sharp.Objects.HeapArray.Create<{Skeleton.Name(((IArrayTypeSymbol)t).ElementType)}>([{string.Join(", ", i.Expressions.Select(x => V(x).ToString()))}])", n);
    }
    public override SyntaxNode? VisitArrayCreationExpression(ArrayCreationExpressionSyntax n)
    {
        if (model.GetTypeInfo(n).Type is not { } t || !e.IsHeapArray(t)) return base.VisitArrayCreationExpression(n);
        if (n.Initializer is { } i) return Elements(t, i, n);
        Rule("new array");
        return Parse($"new {Skeleton.Name(t)}({V(n.Type.RankSpecifiers[0].Sizes[0])})", n);
    }
    public override SyntaxNode? VisitImplicitArrayCreationExpression(ImplicitArrayCreationExpressionSyntax n) =>
        model.GetTypeInfo(n).Type is { } t && e.IsHeapArray(t) ? Elements(t, n.Initializer, n) : base.VisitImplicitArrayCreationExpression(n);
    public override SyntaxNode? VisitInitializerExpression(InitializerExpressionSyntax n) =>
        n.IsKind(SyntaxKind.ArrayInitializerExpression) && n.Parent is EqualsValueClauseSyntax && model.GetTypeInfo(n).ConvertedType is { } t && e.IsHeapArray(t) ? Elements(t, n, n) : base.VisitInitializerExpression(n);

    /// <summary>A call of System.Array or the like with a heap array, or one that returns a new .NET array.</summary>
    SyntaxNode? ArrayCall(InvocationExpressionSyntax n, IMethodSymbol m)
    {
        const string A = "global::V8Sharp.Objects.HeapArray";
        var a = n.ArgumentList.Arguments;
        bool Is(ExpressionSyntax x) => e.IsHeapArray(model.GetTypeInfo(x).Type);
        if (m.ContainingType is { Name: "Array" or "GC" or "MemoryMarshal" or "NativeCode" } && m.IsStatic && m.Name != "GetArrayDataReference" | a.Any(x => Is(x.Expression)) && (a.Any(x => Is(x.Expression)) || e.IsHeapArray(m.ReturnType)))
        {
            Rule("array method");
            string type = m.Name is "Empty" or "AllocateArray" or "AllocateUninitializedArray" ? $"<{Skeleton.Name(m.TypeArguments[0])}>" : "";
            return Parse($"{A}.{m.Name}{type}{Visit(n.ArgumentList)}", n);
        }
        if (m is { Name: "Rent", ContainingType.Name: "ArrayPool" } && e.IsHeapArray(m.ReturnType)) { Rule("array method"); return Parse($"new {Skeleton.Name(m.ReturnType)}({V(a[0].Expression)})", n); }
        if (m is { Name: "Return", ContainingType.Name: "ArrayPool" } && Is(a[0].Expression)) { Rule("array method"); return Parse($"{A}.Clear({V(a[0].Expression)})", n); }
        if (m is { Name: "Rent" or "Return", ContainingType: { Name: "ArrayPool", TypeArguments: [var pooled] } } && (e.Holds(pooled) || pooled is ITypeParameterSymbol))
        {
            Rule("pooled array");
            return Parse($"{R}{m.Name}<{Skeleton.Name(pooled)}>({V(a[0].Expression)})", n);
        }
        if (m is { Name: "Resize", ContainingType.Name: "Array", TypeArguments: [var resized] } && (e.Holds(resized) || resized is ITypeParameterSymbol)) { Rule("resized array"); return Parse($"{R}Resize{Visit(n.ArgumentList)}", n); }
        if (e.IsHeapArray(m.ReturnType) && !m.ReturnsByRef && !SymbolEqualityComparer.Default.Equals(m.ContainingAssembly, e.Compilation.Assembly) && m.MethodKind != MethodKind.DelegateInvoke)
        {
            Rule("array from .NET");
            return Parse($"{A}.From({((ExpressionSyntax)base.VisitInvocationExpression(n)!).WithoutTrivia()})", n);
        }
        return null;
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
            // Forms that the interpreter uses on every call and bytecode (see the members they name).
            if (m is { Name: "GetArrayDataReference" } && a[0].Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Bytecodes", Expression: var code } && model.GetTypeInfo(code).Type?.Name == "BytecodeArray") { Rule("bytecode address"); return Parse($"global::V8Sharp.Objects.NativeValue.Bytes({V(code)}.CodeAddress)", n); }
            if (m is { Name: "As", ContainingType.Name: "Unsafe", TypeArguments: [{ Name: "BytecodeArray" }] } && Data(a[0].Expression) is { } data) { Rule("bytecode of a function"); return Parse($"{data}.NativeBytecode", n); }
            if (m is { Name: "AsBytecodeArray" } && n.Expression is MemberAccessExpressionSyntax { Expression: var boxed } && Data(boxed) is { } data2) { Rule("bytecode of a function"); return Parse($"{data2}.NativeBytecode", n); }
            if (m is { Name: "FrameFunction" or "FrameBytecode" or "FrameFeedbackVector" or "FrameContext", Parameters.Length: 1 } && n.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { Identifier.Text: "Loop" or "StartupLoop" })
            {
                Rule("frame slot in place");
                string slot = m.Name switch { "FrameFunction" => "kClosureOffset", "FrameBytecode" => "kBytecodeArrayOffset", "FrameFeedbackVector" => "kFeedbackVectorOffset", _ => "kContextOffset" };
                return Parse($"Unsafe.As<JSValue, {Skeleton.Name(m.ReturnType)}>({a[0].Expression.ToString().Insert(0, "ref Unsafe.Add(ref ").Replace("ref Unsafe.Add(ref ref", "ref Unsafe.Add(ref")}, InterpreterRuntime.{slot}))", n);
            }
            string? Data(ExpressionSyntax x) => x is PostfixUnaryExpressionSyntax p ? Data(p.Operand) : x is MemberAccessExpressionSyntax { Name.Identifier.Text: "FunctionData", Expression: var on } && model.GetTypeInfo(on).Type?.Name == "SharedFunctionInfo" ? V(on).ToString() : null;
            // RyuJIT stops inlining in the dispatch loop, so its operands are decoded in place.
            if (m is { IsGenericMethod: true, Name: "Unsigned" or "Signed" or "Reg" } && n.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { Identifier.Text: "Loop" or "StartupLoop" })
            {
                Rule("operand in place");
                const string One = "typeof(TS) == typeof(SingleScale) ? ";
                string at = $"Unsafe.Add(ref ip, {a[^1]})";
                return m.Name switch
                {
                    "Unsigned" => Parse($"({One}{at} : {n.WithoutTrivia()})", n),
                    "Signed" => Parse($"({One}(sbyte){at} : {n.WithoutTrivia()})", n),
                    _ => Parse($"Unsafe.Subtract(ref Unsafe.Subtract(ref {a[0].Expression.ToString()}, kRegBase), {One}(nint)(sbyte){at} : (nint)Signed<TS>(ref ip, {a[^1]}))", n),
                };
            }
            if (ArrayCall(n, m) is { } call) return call;
            if (m is { Name: "ReferenceEquals", ContainingType.SpecialType: SpecialType.System_Object } && a.Any(x => Heap(x.Expression)))
            {
                Rule("ReferenceEquals");
                if ((NumberTest(a[0].Expression, a[1].Expression) ?? WordTest(a[0].Expression, a[1].Expression)) is { } number) return Parse(number, n);
                return Parse($"{R}Same({V(a[0].Expression)}, {V(a[1].Expression)})", n);
            }
            if (m is { Name: "As", ContainingType.Name: "Unsafe", TypeArguments: [var to] } && Heap(to))
            {
                Rule("Unsafe.As");
                return Parse($"{R}Unchecked<{Skeleton.Name(to)}>({V(a[0].Expression)})", n);
            }
            if (m is { MethodKind: MethodKind.ReducedExtension, ContainingType.Name: "HeapObjectCasts", ReducedFrom: { Parameters: [{ Type.SpecialType: SpecialType.System_Object }] } } && n.Expression is MemberAccessExpressionSyntax { Expression: var cast } && Heap(cast))
            {
                Rule("exact cast");
                return Parse($"{R}AsExact<{Skeleton.Name(m.ReturnType)}>({V(cast)})", n);
            }
            if (m is { MethodKind: MethodKind.ReducedExtension, ReducedFrom: { } f } && n.Expression is MemberAccessExpressionSyntax { Expression: var self } && Heap(self) && !e.IsHeapArray(model.GetTypeInfo(self).Type) && !SymbolEqualityComparer.Default.Equals(f.Parameters[0].Type, model.GetTypeInfo(self).Type))
            {
                Rule("extension method");
                return Parse($"{Skeleton.Name(f.ContainingType)}.{((MemberAccessExpressionSyntax)n.Expression).Name}({string.Join(", ", a.Select(x => Visit(x)!.ToString()).Prepend(V(self).ToString()))})", n);
            }
            if (m is { Name: "MemberwiseClone", ContainingType.SpecialType: SpecialType.System_Object } && InHeap(n)) { Rule("clone"); return Parse($"{R}Clone(this)", n); }
            if (m is { Name: "GetHashCode", ContainingType.Name: "RuntimeHelpers" } && Heap(a[0].Expression)) { Rule("identity hash"); return Parse($"{R}Hash({V(a[0].Expression)})", n); }
            if (m is { Name: "GetType", ContainingType.SpecialType: SpecialType.System_Object } && n.Expression is MemberAccessExpressionSyntax { Expression: var typed } && Heap(typed)) { Rule("GetType"); return Parse($"{R}TypeOf({V(typed)})", n); }
            if (m is { Name: "GetType", ContainingType.SpecialType: SpecialType.System_Object } && n.Expression is MemberAccessExpressionSyntax { Expression: var on } && Heap(on)) Hazard(n, "GetType of a heap object");
        }
        return base.VisitInvocationExpression(n);
    }

    public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax n)
    {
        if (model.GetSymbolInfo(n).Symbol is IPropertySymbol { Name: "Instance", ContainingType.Name: "ReferenceEqualityComparer" } && model.GetTypeInfo(n).ConvertedType is INamedTypeSymbol { TypeArguments: [var of] } && Heap(of))
        {
            Rule("reference comparer");
            return Parse($"global::System.Collections.Generic.EqualityComparer<{Skeleton.Name(of)}>.Default", n);
        }
        // A type parameter has no members but those of its interface.
        if (model.GetTypeInfo(n.Expression).Type is ITypeParameterSymbol p && Heap(p) && model.GetSymbolInfo(n).Symbol is { ContainingType: { } owner } && e.IsHeapType(owner))
        {
            Rule("member of a type parameter");
            return Parse($"{R}Up<{p.Name}, {Skeleton.Name(owner)}>({V(n.Expression)}).{Visit(n.Name)}", n);
        }
        return base.VisitMemberAccessExpression(n);
    }

    bool InHeap(SyntaxNode n) => n.FirstAncestorOrSelf<ClassDeclarationSyntax>() is { } c && e.IsHeapType(model.GetDeclaredSymbol(c));

    /// <summary>A comparison with the tag of numbers: a value has its own test, an object is one if its type says so.</summary>
    string? NumberTest(ExpressionSyntax a, ExpressionSyntax b)
    {
        bool Tag(ExpressionSyntax x) => model.GetSymbolInfo(x).Symbol is IFieldSymbol { Name: "Instance", ContainingType.Name: "NumberTag" };
        if (Tag(a)) (a, b) = (b, a);
        if (!Tag(b)) return null;
        return a is MemberAccessExpressionSyntax { Name.Identifier.Text: "_obj", Expression: var v } && e.IsValue(model.GetTypeInfo(v).Type) ? $"{Visit(v)}.IsNumber"
            : a is IdentifierNameSyntax { Identifier.Text: "_obj" } ? "IsNumber" : $"global::V8Sharp.Objects.NativeValue.IsNumber({V(a)})";
    }

    /// <summary>
    /// The object of a value against null or another object: a comparison of words. (Two values' objects are
    /// not: the objects of two Smis are the same tag.)
    /// </summary>
    string? WordTest(ExpressionSyntax a, ExpressionSyntax b)
    {
        string? Word(ExpressionSyntax x) => x is MemberAccessExpressionSyntax { Name.Identifier.Text: "_obj", Expression: var v } && e.IsValue(model.GetTypeInfo(v).Type) ? V(v).ToString()
            : x is IdentifierNameSyntax { Identifier.Text: "_obj" } && model.GetSymbolInfo(x).Symbol is { ContainingType: { } t } && e.IsValue(t) ? "this" : null;
        if (Word(a) is null) (a, b) = (b, a);
        if (Word(a) is not { } word || Word(b) is not null) return null;
        Rule("word test");
        return b.IsKind(SyntaxKind.NullLiteralExpression) ? $"({word}._v == 0)" : $"({word}._v == ({V(b)}).Ptr)";
    }

    public override SyntaxNode? VisitBinaryExpression(BinaryExpressionSyntax n)
    {
        if (n.RawKind is (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression && (NumberTest(n.Left, n.Right) ?? WordTest(n.Left, n.Right)) is { } number)
        {
            Rule("number test");
            return Parse((n.IsKind(SyntaxKind.NotEqualsExpression) ? "!" : "") + number, n);
        }
        // x.GetType() == typeof(T)
        if (n.RawKind is (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression && n.Left is InvocationExpressionSyntax g && n.Right is TypeOfExpressionSyntax of &&
            model.GetSymbolInfo(g).Symbol is { Name: "GetType", ContainingType.SpecialType: SpecialType.System_Object } && Heap(model.GetTypeInfo(of.Type).Type) &&
            (g.Expression is MemberAccessExpressionSyntax { Expression: var x } ? V(x).ToString() : InHeap(n) ? "this" : null) is { } instance)
        {
            Rule("exact type");
            return Parse($"{(n.IsKind(SyntaxKind.NotEqualsExpression) ? "!" : "")}{R}Exact<{Visit(of.Type)}>({instance})", n);
        }
        if (n.IsKind(SyntaxKind.IsExpression) && Heap(model.GetTypeInfo(n.Right).Type)) { Rule("is"); return Parse($"{R}Is<{Visit(n.Right)}>({V(n.Left)})", n); }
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
        if (!Heap(n.Expression))
        {
            SyntaxNode plain = base.VisitConditionalAccessExpression(n)!;
            if (model.GetTypeInfo(n).Type is not { } result || !Heap(result) || n.Parent is ConditionalAccessExpressionSyntax) return plain;
            return Parse($"({plain.WithoutTrivia()} ?? default({Skeleton.Name(result)}))", n);
        }
        Rule("?.");
        string t = Temp(), target = V(n.Expression).ToString(), rest = Visit(n.WhenNotNull)!.ToString();
        ITypeSymbol? type = model.GetTypeInfo(n).Type;
        if (type is null or { SpecialType: SpecialType.System_Void }) { Hazard(n, "?. without a value"); return base.VisitConditionalAccessExpression(n); }
        string cast = type.IsValueType && !Heap(type) ? $"({type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})" : "";
        if (Heap(type) && n.WhenNotNull is ConditionalAccessExpressionSyntax { Expression: var second } && !Heap(second)) rest += $" ?? default({Skeleton.Name(type)})";
        return Parse($"({R}Has({target}, out var {t}) ? {cast}{t}{rest} : default)", n);
    }

    public override SyntaxNode? VisitCastExpression(CastExpressionSyntax n)
    {
        if (n.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "Clone", Expression: var cloned } } && e.IsHeapArray(model.GetTypeInfo(cloned).Type)) { Rule("array method"); return Parse($"{V(cloned)}.Copy()", n); }
        if (n.Expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "GetUninitializedObject" } } && Heap(model.GetTypeInfo(n.Type).Type)) return Parse($"{R}New<{Visit(n.Type)}>()", n);
        if (!Heap(model.GetTypeInfo(n.Type).Type) || n.Expression.IsKind(SyntaxKind.NullLiteralExpression) || model.GetTypeInfo(n.Expression).Type is not { } from || !Heap(from) && !MayBox(from)) return base.VisitCastExpression(n);
        Rule("cast");
        return Parse($"{R}Cast<{Visit(n.Type)}>({V(n.Expression)})", n);
    }

    /// <summary>Whether an expression may be a boxed heap reference: an object, or an interface.</summary>
    bool MayBox(ITypeSymbol? t) => t is { SpecialType: SpecialType.System_Object } or { TypeKind: TypeKind.Interface };
    bool NamesHeap(SyntaxNode p) => p.DescendantNodesAndSelf().Any(x => x is TypeSyntax t && (Heap(model.GetTypeInfo(t).Type) || model.GetSymbolInfo(t).Symbol is ITypeSymbol named && Heap(named)));

    public override SyntaxNode? VisitIsPatternExpression(IsPatternExpressionSyntax n)
    {
        if (model.GetTypeInfo(n.Expression).Type is not { } type || !Heap(type) && !(MayBox(type) && NamesHeap(n.Pattern))) return base.VisitIsPatternExpression(n);
        if (n.Pattern is ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } none } && WordTest(n.Expression, none) is { } isNull) return Parse(isNull, n);
        if (n.Pattern is UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } no } } && WordTest(n.Expression, no) is { } isNot) return Parse("(!" + isNot + ")", n);
        if (Pattern(V(n.Expression).ToString(), type, n.Pattern) is { } s) { Rule("is pattern"); return Parse("(" + s + ")", n); }
        Hazard(n, "pattern on a heap reference: " + n.Pattern.Kind());
        return base.VisitIsPatternExpression(n);
    }

    /// <summary>A pattern on a heap reference (or an object that may be one) as a condition; null when there is no rule.</summary>
    string? Pattern(string x, ITypeSymbol type, PatternSyntax p)
    {
        bool heap = Heap(type);
        ITypeSymbol? Named(TypeSyntax t) => model.GetTypeInfo(t).Type;
        switch (p)
        {
            case ParenthesizedPatternSyntax q: return Pattern(x, type, q.Pattern);
            case DiscardPatternSyntax: return "true";
            case ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } }: return heap ? $"{R}IsNull({x})" : $"{x} is null";
            case ConstantPatternSyntax c when model.GetSymbolInfo(c.Expression).Symbol is INamedTypeSymbol t: return Heap(t) ? $"{R}Is<{Skeleton.Name(t)}>({x})" : $"{x} is {Skeleton.Name(t)}";
            case UnaryPatternSyntax { Pattern: var q }: return Pattern(x, type, q) is { } s ? $"!({s})" : null;
            case BinaryPatternSyntax b:
            {
                string t = Temp();
                return Pattern(t, type, b.Left) is { } l && Pattern(t, type, b.Right) is { } r ? $"{R}Let({x}, out var {t}) && ({l} {(b.IsKind(SyntaxKind.OrPattern) ? "||" : "&&")} {r})" : null;
            }
            case TypePatternSyntax t when Heap(Named(t.Type)): return $"{R}Is<{Visit(t.Type)}>({x})";
            case DeclarationPatternSyntax { Designation: SingleVariableDesignationSyntax v } d when Heap(Named(d.Type)): return $"{R}Is<{Visit(d.Type)}>({x}, out {Visit(d.Type)} {v.Identifier.Text})";
            case DeclarationPatternSyntax { Designation: DiscardDesignationSyntax } d when Heap(Named(d.Type)): return $"{R}Is<{Visit(d.Type)}>({x})";
            case VarPatternSyntax { Designation: SingleVariableDesignationSyntax v }: return $"{R}Let({x}, out var {v.Identifier.Text})";
            case RecursivePatternSyntax { PositionalPatternClause: null } r when r.Type is null ? heap : Heap(Named(r.Type)):
            {
                string name = r.Designation is SingleVariableDesignationSyntax v ? v.Identifier.Text : Temp();
                string inner = r.Type is null ? $"{R}Has({x}, out var {name})" : $"{R}Is<{Visit(r.Type)}>({x}, out {Visit(r.Type)} {name})";
                foreach (SubpatternSyntax sub in r.PropertyPatternClause?.Subpatterns ?? [])
                {
                    if (sub.ExpressionColon is not { } colon) return null;
                    ExpressionSyntax last = colon.Expression;
                    ITypeSymbol? TypeOf(ExpressionSyntax y) => model.GetSymbolInfo(y is MemberAccessExpressionSyntax a ? a.Name : y).Symbol switch { IPropertySymbol q => q.Type, IFieldSymbol q => q.Type, _ => null };
                    if (TypeOf(last) is not { } t) return null;
                    string value = $"{name}.{last}";
                    // `A.B: p` also asks that A is not null.
                    for (var on = (last as MemberAccessExpressionSyntax)?.Expression; on is not null; on = (on as MemberAccessExpressionSyntax)?.Expression)
                    {
                        if (TypeOf(on) is not { } outer) return null;
                        if (Heap(outer)) inner += $" && !{R}IsNull({name}.{on})";
                        else if (outer.IsReferenceType) inner += $" && {name}.{on} is not null";
                    }
                    if (!Heap(t) && !(MayBox(t) && NamesHeap(sub.Pattern))) inner += $" && {value} is {Visit(sub.Pattern)}";
                    else if (Pattern(value, t, sub.Pattern) is { } q) inner += " && " + q;
                    else return null;
                }
                return inner;
            }
            default: return heap || NamesHeap(p) ? null : $"{x} is {Visit(p)}";
        }
    }

    /// <summary>A switch arm on a heap reference: the pattern becomes a condition.</summary>
    (PatternSyntax, WhenClauseSyntax)? Arm(ITypeSymbol type, PatternSyntax p, WhenClauseSyntax? when, SyntaxNode n)
    {
        if (p is DiscardPatternSyntax) return null;
        string t = Temp();
        if (Pattern(t, type, p) is not { } condition) { Hazard(n, "switch pattern on a heap reference: " + p.Kind()); return null; }
        Rule("switch on type");
        if (when is not null) condition = $"({condition}) && ({V(when.Condition)})";
        return (ParsePatternOf("var " + t), WhenClause(ParseExpression(" " + condition)).WithLeadingTrivia(Space).WithTrailingTrivia(Space));
    }
    static PatternSyntax ParsePatternOf(string p) => ((IsPatternExpressionSyntax)ParseExpression("x is " + p)).Pattern;

    public override SyntaxNode? VisitSwitchExpression(SwitchExpressionSyntax n)
    {
        if (model.GetTypeInfo(n.GoverningExpression).Type is not { } type || !Heap(type) && !(MayBox(type) && n.Arms.Any(a => NamesHeap(a.Pattern)))) return base.VisitSwitchExpression(n);
        var arms = n.Arms.Select(a => Arm(type, a.Pattern, a.WhenClause, a) is ({ } p, { } w)
            ? SwitchExpressionArm(p.WithLeadingTrivia(a.GetLeadingTrivia()), w, a.EqualsGreaterThanToken, (ExpressionSyntax)Visit(a.Expression)!) : (SwitchExpressionArmSyntax)Visit(a)!);
        return n.WithGoverningExpression((ExpressionSyntax)Visit(n.GoverningExpression)!).WithArms(SeparatedList(arms, n.Arms.GetSeparators()));
    }

    public override SyntaxNode? VisitSwitchStatement(SwitchStatementSyntax n)
    {
        if (model.GetTypeInfo(n.Expression).Type is not { } type || !Heap(type) && !(MayBox(type) && n.Sections.Any(x => x.Labels.Any(NamesHeap)))) return base.VisitSwitchStatement(n);
        var sections = n.Sections.Select(s => SwitchSection(List(s.Labels.Select(l =>
        {
            PatternSyntax? p = l switch { CasePatternSwitchLabelSyntax c => c.Pattern, CaseSwitchLabelSyntax c => ConstantPattern(c.Value), _ => null };
            if (l is CaseSwitchLabelSyntax { Value: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } })
            {
                string t = Temp();
                return CasePatternSwitchLabel(ParsePatternOf("var " + t).WithLeadingTrivia(Space), WhenClause(ParseExpression(Heap(type) ? $" {R}IsNull({t})" : $" {t} is null")).WithLeadingTrivia(Space), Token(SyntaxKind.ColonToken)).WithTriviaFrom(l);
            }
            if (l is CaseSwitchLabelSyntax { Value: var v } && model.GetSymbolInfo(v).Symbol is INamedTypeSymbol named)
            {
                string t = Temp();
                Rule("switch on type");
                return CasePatternSwitchLabel(ParsePatternOf("var " + t).WithLeadingTrivia(Space), WhenClause(ParseExpression(Heap(named) ? $" {R}Is<{Skeleton.Name(named)}>({t})" : $" {t} is {Skeleton.Name(named)}")).WithLeadingTrivia(Space), Token(SyntaxKind.ColonToken)).WithTriviaFrom(l);
            }
            return p is not null && l is CasePatternSwitchLabelSyntax c2 && Arm(type, p, c2.WhenClause, l) is ({ } q, { } w)
                ? CasePatternSwitchLabel(q.WithLeadingTrivia(Space), w, c2.ColonToken).WithTriviaFrom(l) : (SwitchLabelSyntax)Visit(l)!;
        })), List(s.Statements.Select(x => (StatementSyntax)Visit(x)!))));
        return n.WithExpression((ExpressionSyntax)Visit(n.Expression)!).WithSections(List(sections));
    }

    // ---- .NET types that need classes ----

    public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax n) =>
        n.Right is GenericNameSyntax g && VisitGenericName(g) is { } r and not SimpleNameSyntax ? r.WithTriviaFrom(n) : base.VisitQualifiedName(n);

    public override SyntaxNode? VisitGenericName(GenericNameSyntax n)
    {
        if (n.Identifier.Text is "WeakReference" or "ConditionalWeakTable" && n.TypeArgumentList.Arguments.Any(a => Heap(model.GetTypeInfo(a).Type)))
        {
            Rule("weak reference");
            return ParseTypeName($"global::V8Sharp.Objects.{(n.Identifier.Text == "WeakReference" ? "HeapWeakReference" : "EphemeronTable")}<{string.Join(", ", n.TypeArgumentList.Arguments.Select(a => Visit(a)!.ToString()))}>").WithTriviaFrom(n);
        }
        return base.VisitGenericName(n);
    }

    /// <summary>A setter cannot be called on a struct that is a value: the reference goes to a local first.</summary>
    public override SyntaxNode? VisitExpressionStatement(ExpressionStatementSyntax n)
    {
        if (n.Expression is ConditionalAccessExpressionSyntax { Expression: var maybe, WhenNotNull: var then } && Heap(maybe))
        {
            Rule("?. statement");
            string c = Temp();
            return ParseStatement($"if ({R}Has({V(maybe)}, out var {c})) {c}{Visit(then)};").WithTriviaFrom(n);
        }
        ExpressionSyntax? target = n.Expression switch { AssignmentExpressionSyntax a => a.Left, PostfixUnaryExpressionSyntax { RawKind: not (int)SyntaxKind.SuppressNullableWarningExpression } u => u.Operand, PrefixUnaryExpressionSyntax u => u.Operand, _ => null };
        ExpressionSyntax? on = target switch { MemberAccessExpressionSyntax m => m.Expression, ElementAccessExpressionSyntax m => m.Expression, _ => null };
        while (on is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } bang) on = bang.Operand;
        if (on is null || !Heap(on) || model.GetSymbolInfo(target!).Symbol is not IPropertySymbol { IsStatic: false } || on is ThisExpressionSyntax || model.GetSymbolInfo(on).Symbol is ILocalSymbol or IParameterSymbol { RefKind: not RefKind.In } ) return base.VisitExpressionStatement(n);
        Rule("set through a value");
        string t = Temp();
        string member = target is MemberAccessExpressionSyntax q ? "." + q.Name : Visit(((ElementAccessExpressionSyntax)target!).ArgumentList)!.ToString();
        string rest = n.Expression switch
        {
            AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceAssignmentExpression } a when Heap(a.Left) => $"{t}{member} = {R}IsNull({t}{member}) ? {V(a.Right)} : {t}{member}",
            AssignmentExpressionSyntax a => $"{t}{member} {a.OperatorToken.Text} {V(a.Right)}",
            PostfixUnaryExpressionSyntax u => $"{t}{member}{u.OperatorToken.Text}",
            PrefixUnaryExpressionSyntax u => $"{u.OperatorToken.Text}{t}{member}",
            _ => throw new InvalidOperationException(),
        };
        return ParseStatement($"{{ var {t} = {V(on)}; {rest}; }}").WithTriviaFrom(n);
    }

    /// <summary>
    /// A heap reference that becomes an object or an interface is boxed, null as null. Two boxes of one
    /// reference are Equal but not the same, so code that compares objects by identity is a hazard.
    /// </summary>
    public override SyntaxNode? Visit(SyntaxNode? n)
    {
        if (n is not ExpressionSyntax x) return base.Visit(n);
        if (x is IdentifierNameSyntax or MemberAccessExpressionSyntax && ManagedRead(x) is { } read) return read;
        if (Tracked(x) is { } held)
        {
            Rule("track");
                        return Parse($"{R}{(OnStackOnly(held) ? "TrackLocal" : "Track")}<{Held(held)}>({base.Visit(x)!.WithoutTrivia()})", x);
        }
        if (x is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } b && IsObject(b.Left) && IsObject(b.Right)) { Rule("object identity"); return Parse($"{(b.IsKind(SyntaxKind.NotEqualsExpression) ? "!" : "")}{R}SameObject({V(b.Left)}, {V(b.Right)})", b); }
        if (x is InvocationExpressionSyntax { ArgumentList.Arguments: [var l, var r] } c && model.GetSymbolInfo(c).Symbol is { Name: "ReferenceEquals", ContainingType.SpecialType: SpecialType.System_Object } && (IsObject(l.Expression) || IsObject(r.Expression))) { Rule("object identity"); return Parse($"{R}SameObject({V(l.Expression)}, {V(r.Expression)})", c); }
        if (x is MemberAccessExpressionSyntax m && model.GetSymbolInfo(m).Symbol is IPropertySymbol { Name: "Instance", ContainingType.Name: "ReferenceEqualityComparer" } && model.GetTypeInfo(m).ConvertedType is INamedTypeSymbol { TypeArguments: [{ SpecialType: SpecialType.System_Object }] }) { Rule("object identity"); return Parse($"{R}ByIdentity", m); }
        if (x is not (PostfixUnaryExpressionSyntax or LiteralExpressionSyntax or ParenthesizedExpressionSyntax or TypeSyntax { Parent: not (ArgumentSyntax or ExpressionSyntax or EqualsValueClauseSyntax or ArrowExpressionClauseSyntax or ReturnStatementSyntax or SwitchExpressionArmSyntax) }) &&
            model.GetTypeInfo(x) is { Type: { } t, ConvertedType: { } to } && !SymbolEqualityComparer.Default.Equals(t, to) && MayBox(to) && Heap(t) && model.GetSymbolInfo(x).Symbol is not ITypeSymbol &&
            !(x.Parent is MemberAccessExpressionSyntax of && of.Name == x) &&
            !(x.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax cast } && model.GetSymbolInfo(cast).Symbol is { ContainingType.Name: "HeapObjectCasts" }) &&
            !(x.Parent is PostfixUnaryExpressionSyntax) &&
            !(x.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } eq && Heap(eq.Left) && Heap(eq.Right)) &&
            !(x.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax i } && model.GetSymbolInfo(i).Symbol is { Name: "ReferenceEquals" or "As" or "GetHashCode" }))
        {
            Rule("box");
            string name = Skeleton.Name(to);
            return Parse(to.SpecialType == SpecialType.System_Object ? $"{R}Box({base.Visit(x)!.WithoutTrivia()})" : $"(({name}){R}Box({base.Visit(x)!.WithoutTrivia()})!)", x);
        }
        if (model.GetTypeInfo(x) is { Type: { } value, ConvertedType.SpecialType: SpecialType.System_Object } && e.IsValue(value) && x is not (ParenthesizedExpressionSyntax or LiteralExpressionSyntax) && x.Parent is not (MemberAccessExpressionSyntax or PostfixUnaryExpressionSyntax))
        {
            Rule("box value");
            return Parse($"{R}BoxValue({base.Visit(x)!.WithoutTrivia()})", x);
        }
        return base.Visit(n);
    }

    /// <summary>The value of a field of a .NET reference type: unlike a reference to the field, it needs no slot while the field is null.</summary>
    ExpressionSyntax? ManagedRead(ExpressionSyntax x)
    {
        if (x.Parent is MemberAccessExpressionSyntax of && of.Name == x || x.Parent is NameColonSyntax or NameEqualsSyntax or QualifiedNameSyntax or MemberBindingExpressionSyntax || InUntypedCode(x)) return null;
        if (model.GetSymbolInfo(x).Symbol is not { IsStatic: false } s || s is not (IFieldSymbol or IPropertySymbol) || s.ContainingType is not { } t || !e.IsHeapType(t)) return null;
        if (e.Fields(t).FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.Member, s.OriginalDefinition)) is not { Member: not null, Type.IsReferenceType: true } field || !e.SlotOf(field.Member).Managed) return null;
        if (s is IPropertySymbol && Skeleton.IsVirtual(s)) return null;
        SyntaxNode at = x;
        while (at.Parent is PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } or ParenthesizedExpressionSyntax) at = at.Parent;
        if (at.Parent is AssignmentExpressionSyntax a && a.Left == at || at.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not 0 } or RefExpressionSyntax) return null;
        string on;
        if (x is MemberAccessExpressionSyntax m)
        {
            if (m.Expression is BaseExpressionSyntax || model.GetTypeInfo(m.Expression).Type is ITypeParameterSymbol) return null;
            if (m.Expression.DescendantNodesAndSelf().Any(b => b is MemberBindingExpressionSyntax or ElementBindingExpressionSyntax && !b.Ancestors().TakeWhile(q => q != m).Any(static q => q is ConditionalAccessExpressionSyntax))) return null;
            on = $"({V(m.Expression)}).Ptr";
        }
        else if (x.Ancestors().TakeWhile(static n => n is not MemberDeclarationSyntax).Any(n => n is InitializerExpressionSyntax { RawKind: (int)SyntaxKind.ObjectInitializerExpression } i && i.Expressions.Any(q => q.Span.Contains(x.Span) && q is AssignmentExpressionSyntax b && b.Left == x))) return null;
        else on = "Ptr";
        Rule("read of a .NET field");
        return Parse($"{R}Read<{Held(field.Type)}>({on}, {e.SlotOf(field.Member).Offset})", x);
    }
    /// <summary>A .NET type's name with the weak containers of the native heap in it.</summary>
    string Held(ITypeSymbol t) => t is INamedTypeSymbol { IsGenericType: true } n && !e.Holds(t) ? Skeleton.Name(t)
        : Skeleton.Name(t).Replace("global::System.WeakReference<", "global::V8Sharp.Objects.HeapWeakReference<").Replace("global::System.Runtime.CompilerServices.ConditionalWeakTable<", "global::V8Sharp.Objects.EphemeronTable<");
    static bool InUntypedCode(SyntaxNode x) => x.Parent is ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } };

    /// <summary>
    /// Whether the expression makes a .NET object that holds references, which the collector has to know:
    /// a collection, an object with such a field, a closure. A weak table keeps its own values alive.
    /// </summary>
    ITypeSymbol? Tracked(ExpressionSyntax x)
    {
        var info = model.GetTypeInfo(x);
        switch (x)
        {
            case BaseObjectCreationExpressionSyntax or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax or CollectionExpressionSyntax or WithExpressionSyntax or InvocationExpressionSyntax:
                ITypeSymbol? t = info.Type ?? info.ConvertedType;
                if (x is InvocationExpressionSyntax i && (model.GetSymbolInfo(i).Symbol is not IMethodSymbol m || SymbolEqualityComparer.Default.Equals((m.ReducedFrom ?? m).ContainingAssembly, e.Compilation.Assembly) || m.MethodKind == MethodKind.DelegateInvoke || m.ReturnsByRef || !(m.Name.StartsWith("To") || m.ReturnType.TypeKind == TypeKind.Interface))) return null;
                if (t is not { IsReferenceType: true } || t.TypeKind == TypeKind.Delegate || Heap(t) || e.IsHeapArray(t)) return null;
                if (t.Name is "WeakReference" or "ConditionalWeakTable" || t.ContainingType?.Name == "JSWeakCollection" || t is { Name: "Entries", ContainingType.Name: "DependentCode" } or { Name: "SharedState" }) return null;
                if (e.Holds(t)) return t;
                for (ITypeSymbol? c = t; c is INamedTypeSymbol n && n.Locations.Any(static l => l.IsInSource); c = c.BaseType)
                    if (n.GetMembers().OfType<IFieldSymbol>().Any(f => !f.IsStatic && f.Type.IsValueType | Heap(f.Type) | e.IsHeapArray(f.Type) && (e.Holds(f.Type) || e.IsHeapArray(f.Type)))) return t;
                return null;
            case AnonymousFunctionExpressionSyntax f when info.ConvertedType is { TypeKind: TypeKind.Delegate } d && !f.Modifiers.Any(SyntaxKind.StaticKeyword):
                var flow = f.Body is BlockSyntax b ? model.AnalyzeDataFlow(b) : model.AnalyzeDataFlow((ExpressionSyntax)f.Body);
                return flow!.DataFlowsIn.Any(s => s switch { ILocalSymbol v => e.Holds(v.Type) || e.IsHeapArray(v.Type), IParameterSymbol p => e.Holds(p.Type) || e.IsHeapArray(p.Type), _ => false } && !f.Span.Contains(s.DeclaringSyntaxReferences[0].Span)) ? d : null;
            default: return null;
        }
    }

    /// <summary>Helpers that never outlive the method that makes them.</summary>
    static bool OnStackOnly(ITypeSymbol t)
    {
        for (ITypeSymbol? b = t; b is not null; b = b.BaseType) if (b.Name is "IC" or "FastKeyAccumulator" or "MapUpdater" && b.ContainingNamespace.ToString() is "V8Sharp.IC" or "V8Sharp.Objects") return true;
        return false;
    }

    bool IsObject(ExpressionSyntax x) => x is not LiteralExpressionSyntax && model.GetTypeInfo(x).Type is { SpecialType: SpecialType.System_Object };
}
