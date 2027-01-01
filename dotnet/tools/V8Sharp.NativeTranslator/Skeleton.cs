// Turns the declarations of the heap classes into structs over a tagged word. Bodies are kept; what a
// struct cannot express (inheritance, null, fields in the heap) is generated.
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace V8Sharp.NativeTranslator;

static class Skeleton
{
    static readonly SymbolDisplayFormat Full = SymbolDisplayFormat.FullyQualifiedFormat;

    public static string Name(ITypeSymbol t) => t.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(Full);
    /// <summary>A type as the translated engine spells it: no annotation on heap types.</summary>
    static string Spell(Engine e, ITypeSymbol t) => t switch
    {
        IArrayTypeSymbol a => Spell(e, a.ElementType) + "[]",
        ITypeParameterSymbol p => p.Name + (t.NullableAnnotation == NullableAnnotation.Annotated && !e.IsHeapLike(p) ? "?" : ""),
        INamedTypeSymbol { IsTupleType: true } n => "(" + string.Join(", ", n.TupleElements.Select(x => Spell(e, x.Type) + " " + x.Name)) + ")",
        INamedTypeSymbol { Name: "WeakReference" or "ConditionalWeakTable", IsGenericType: true } n when n.TypeArguments.Any(a => e.IsHeapType(a)) =>
            (n.Name == "WeakReference" ? "global::V8Sharp.Objects.HeapWeakReference<" : "global::V8Sharp.Objects.EphemeronTable<") + string.Join(", ", n.TypeArguments.Select(a => Spell(e, a))) + ">" + Mark(e, t),
        INamedTypeSymbol { IsGenericType: true } n when n.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T =>
            (n.ContainingType is { } c ? Spell(e, c) + "." : n.ContainingNamespace is { IsGlobalNamespace: false } ns ? "global::" + ns.ToDisplayString() + "." : "global::") + n.Name + "<" + string.Join(", ", n.TypeArguments.Select(a => Spell(e, a))) + ">" + Mark(e, t),
        _ => Name(t) + Mark(e, t),
    };
    static string Mark(Engine e, ITypeSymbol t) => t.NullableAnnotation == NullableAnnotation.Annotated && t.IsReferenceType && !e.IsHeapType(t) ? "?" : "";

    static string Id(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    static string Signature(ISymbol s) => s switch
    {
        IMethodSymbol m => m.Name + "`" + m.Arity + "(" + string.Join(",", m.Parameters.Select(static p => p.RefKind + Name(p.Type))) + ")",
        IPropertySymbol { IsIndexer: true } p => "this(" + string.Join(",", p.Parameters.Select(static q => Name(q.Type))) + ")",
        _ => s.Name,
    };

    /// <summary>The generated half of every heap struct.</summary>
    public static string Generate(Engine e)
    {
        var b = new StringBuilder("#nullable enable annotations\n#pragma warning disable\n");
        foreach (INamedTypeSymbol t in e.Types().Where(e.IsHeapType))
        {
            var bases = new List<INamedTypeSymbol>();
            for (var x = t.BaseType; x is not null && e.IsHeapType(x); x = x.BaseType) bases.Add(x);
            b.Append("namespace ").Append(t.ContainingNamespace.ToDisplayString()).Append(" {\n");
            var outer = new Stack<INamedTypeSymbol>();
            for (var c = t.ContainingType; c is not null; c = c.ContainingType) outer.Push(c);
            foreach (var c in outer) b.Append(c.IsStatic ? "static " : "").Append(c.IsValueType && c.IsReadOnly ? "readonly " : "").Append("partial ").Append(e.IsHeapType(c) || c.IsValueType ? "struct " : "class ").Append(c.Name).Append(" {\n");
            string self = Id(t.Name);
            b.Append($"partial struct {self} : global::V8Sharp.Objects.IHeapRef<{self}> {{\n");
            b.Append($"public uint Ptr; public bool IsNull => Ptr == 0; uint global::V8Sharp.Objects.IHeapRef<{self}>.Ptr {{ get => Ptr; set => Ptr = value; }}\n");
            b.Append($"public static bool operator ==({self} a, {self} b) => a.Ptr == b.Ptr; public static bool operator !=({self} a, {self} b) => a.Ptr != b.Ptr;\n");
            b.Append($"public override bool Equals(object? o) => o is {self} x && x.Ptr == Ptr; public override int GetHashCode() => (int)Ptr;\n");
            if (bases.Count > 0) b.Append($"public static implicit operator global::V8Sharp.Objects.JSValue({self} x) => throw null!;\n");
            foreach (var x in bases)
                b.Append($"public static implicit operator {Name(x)}({self} x) => new() {{ Ptr = x.Ptr }}; public static explicit operator {self}({Name(x)} x) => new() {{ Ptr = x.Ptr }};\n");
            var seen = new HashSet<string>(t.GetMembers().Select(Signature));
            foreach (var x in bases)
                foreach (ISymbol m in x.GetMembers())
                {
                    if (m.IsImplicitlyDeclared || m is IMethodSymbol { MethodKind: not MethodKind.Ordinary } || m is INamedTypeSymbol || m.DeclaredAccessibility == Accessibility.Private || m.Name is "ToString" or "Equals" or "GetHashCode" || !seen.Add(Signature(m)) || m.Name == t.Name) continue;
                    // C# prefers an applicable method of the derived class, whatever the base declares.
                    if (m is IMethodSymbol { IsStatic: true } s && t.GetMembers(m.Name).Any(o => o is IMethodSymbol { IsStatic: true } q && q.Parameters.Length == s.Parameters.Length)) continue;
                    Forward(e, b, x, m);
                }
            b.Append("}\n"); foreach (var _ in outer) b.Append("}\n"); b.Append("}\n");
        }
        return b.ToString();
    }

    static void Forward(Engine e, StringBuilder b, INamedTypeSymbol from, ISymbol m)
    {
        string target = m.IsStatic ? Name(from) : $"(({Name(from)})this)", access = "internal " + (m.IsStatic ? "static " : "");
        switch (m)
        {
            case IFieldSymbol { IsConst: true } f: b.Append($"internal const {Spell(e, f.Type)} {Id(f.Name)} = {Name(from)}.{Id(f.Name)};\n"); break;
            case IFieldSymbol f when f.IsStatic: b.Append($"{access}{Spell(e, f.Type)} {Id(f.Name)} => {target}.{Id(f.Name)};\n"); break;
            case IFieldSymbol f: b.Append($"{access}ref {Spell(e, f.Type)} {Id(f.Name)} => ref {target}.{Id(f.Name)};\n"); break;
            case IPropertySymbol { IsIndexer: false } p:
                if (p.ReturnsByRef) { b.Append($"{access}ref {Spell(e, p.Type)} {Id(p.Name)} => ref {target}.{Id(p.Name)};\n"); break; }
                b.Append($"{access}{Spell(e, p.Type)} {Id(p.Name)} {{ ");
                if (p.GetMethod is not null) b.Append($"get => {target}.{Id(p.Name)}; ");
                if (p.SetMethod is { IsInitOnly: false }) b.Append($"set {{ var x = {target}; x.{Id(p.Name)} = value; }} ");
                b.Append("}\n"); break;
            case IPropertySymbol p:
                string index = string.Join(", ", p.Parameters.Select(static q => Id(q.Name)));
                b.Append($"{access}{Spell(e, p.Type)} this[{string.Join(", ", p.Parameters.Select(q => Spell(e, q.Type) + " " + Id(q.Name)))}] {{ get => {target}[{index}]; ");
                if (p.SetMethod is not null) b.Append($"set {{ var x = {target}; x[{index}] = value; }} ");
                b.Append("}\n"); break;
            case IMethodSymbol f:
                static string Kind(RefKind k) => k switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In or RefKind.RefReadOnlyParameter => "in ", _ => "" };
                string type = f.TypeParameters.Length == 0 ? "" : "<" + string.Join(", ", f.TypeParameters.Select(static x => x.Name)) + ">";
                string where = string.Concat(f.TypeParameters.Select(x => e.IsHeapLike(x) ? $" where {x.Name} : struct, global::V8Sharp.Objects.IHeapRef<{x.Name}>" : x.HasReferenceTypeConstraint ? $" where {x.Name} : class" : ""));
                string Default(IParameterSymbol p) => !p.HasExplicitDefaultValue ? "" : " = " + (p.ExplicitDefaultValue switch { null => "default", bool v => v ? "true" : "false", string v => SymbolDisplay.FormatLiteral(v, true), char v => SymbolDisplay.FormatLiteral(v, true), var v => $"({Spell(e, p.Type)})({SymbolDisplay.FormatPrimitive(v, false, false)})" });
                b.Append($"{access}{(f.ReturnsByRef ? "ref " : "")}{(f.ReturnsVoid ? "void" : Spell(e, f.ReturnType))} {Id(f.Name)}{type}({string.Join(", ", f.Parameters.Select(p => (p.IsParams ? "params " : "") + Kind(p.RefKind) + Spell(e, p.Type) + " " + Id(p.Name) + Default(p)))}){where} => {(f.ReturnsByRef ? "ref " : "")}{target}.{Id(f.Name)}{type}({string.Join(", ", f.Parameters.Select(p => Kind(p.RefKind) + Id(p.Name)))});\n");
                break;
        }
    }

    public const string Support = """
        #pragma warning disable
        namespace V8Sharp.Objects {
        public interface IHeapRef<T> where T : struct, IHeapRef<T> { uint Ptr { get; set; } }
        /// <summary>What C# has operators for when references are classes.</summary>
        static class Ref {
            public static ref T Field<T>() => throw null!;
            public static bool Same(HeapObject a, HeapObject b) => a.Ptr == b.Ptr;
            public static bool IsNull<T>(T x) where T : struct, IHeapRef<T> => x.Ptr == 0;
            public static bool Has<T>(T x, out T y) where T : struct, IHeapRef<T> { y = x; return x.Ptr != 0; }
            public static bool Let<T>(T x, out T y) { y = x; return true; }
            public static bool Is<T>(HeapObject x) where T : struct, IHeapRef<T> => throw null!;
            public static bool Is<T>(HeapObject x, out T y) where T : struct, IHeapRef<T> => throw null!;
            public static T As<T>(HeapObject x) where T : struct, IHeapRef<T> => throw null!;
            public static B Up<T, B>(T x) where T : struct, IHeapRef<T> where B : struct, IHeapRef<B> => new() { Ptr = x.Ptr };
            // A reference kept as an object by code that knows no heap types (the parser's AST).
            public static bool Is<T>(object x) where T : struct, IHeapRef<T> => throw null!;
            public static bool Is<T>(object x, out T y) where T : struct, IHeapRef<T> => throw null!;
            public static T As<T>(object x) where T : struct, IHeapRef<T> => throw null!;
            public static T Unchecked<T>(object x) where T : struct, IHeapRef<T> => throw null!;
            public static T Cast<T>(HeapObject x) where T : struct, IHeapRef<T> => throw null!;
            public static T Unchecked<T>(HeapObject x) where T : struct, IHeapRef<T> => throw null!;
        }
        public sealed class HeapWeakReference<T>(T target) where T : struct, IHeapRef<T> {
            public bool TryGetTarget(out T t) => throw null!; public void SetTarget(T t) => throw null!; }
        public sealed class EphemeronTable<K, V> : global::System.Collections.Generic.IEnumerable<global::System.Collections.Generic.KeyValuePair<K, V>> {
            public bool TryGetValue(K k, out V v) => throw null!; public void Add(K k, V v) => throw null!; public bool TryAdd(K k, V v) => throw null!; public void AddOrUpdate(K k, V v) => throw null!; public bool Remove(K k) => throw null!; public bool Remove(K k, out V v) => throw null!; public void Clear() => throw null!;
            public V GetValue(K k, global::System.Func<K, V> f) => throw null!; public V GetOrAdd(K k, global::System.Func<K, V> f) => throw null!; public V GetOrAdd(K k, V v) => throw null!; public V GetOrCreateValue(K k) => throw null!;
            public global::System.Collections.Generic.IEnumerator<global::System.Collections.Generic.KeyValuePair<K, V>> GetEnumerator() => throw null!; global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator() => throw null!; }
        }
        """;
}
