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

    public static Engine Engine = null!;
    public static string Name(ITypeSymbol t) => t switch
    {
        IArrayTypeSymbol a when Engine.IsHeapArray(a) => "global::V8Sharp.Objects.HeapArray<" + Name(a.ElementType) + ">",
        IArrayTypeSymbol { Rank: 1 } a when HasHeapArray(a) => Name(a.ElementType) + "[]",
        INamedTypeSymbol { IsTupleType: true } n when HasHeapArray(n) => "(" + string.Join(", ", n.TupleElements.Select(static x => Name(x.Type) + " " + x.Name)) + ")",
        INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: > 0 } n when HasHeapArray(n) =>
            (n.ContainingType is { } c ? Name(c) + "." : n.ContainingNamespace is { IsGlobalNamespace: false } ns ? "global::" + ns.ToDisplayString() + "." : "global::") + n.Name + "<" + string.Join(", ", n.TypeArguments.Select(Name)) + ">",
        _ => t.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(Full),
    };
    static bool HasHeapArray(ITypeSymbol t) => t is IArrayTypeSymbol a ? Engine.IsHeapArray(a) || HasHeapArray(a.ElementType) : t is INamedTypeSymbol n && n.TypeArguments.Any(HasHeapArray);
    /// <summary>A type as the translated engine spells it: no annotation on heap types.</summary>
    static string Spell(Engine e, ITypeSymbol t) => t switch
    {
        IArrayTypeSymbol a when e.IsHeapArray(a) => Name(a),
        IArrayTypeSymbol a => Spell(e, a.ElementType) + "[]" + Mark(e, t),
        ITypeParameterSymbol p => p.Name + (t.NullableAnnotation == NullableAnnotation.Annotated && !e.IsHeapLike(p) ? "?" : ""),
        INamedTypeSymbol { IsTupleType: true } n => "(" + string.Join(", ", n.TupleElements.Select(x => Spell(e, x.Type) + " " + x.Name)) + ")",
        INamedTypeSymbol { Name: "WeakReference" or "ConditionalWeakTable", IsGenericType: true } n when n.TypeArguments.Any(a => e.IsHeapType(a)) =>
            (n.Name == "WeakReference" ? "global::V8Sharp.Objects.HeapWeakReference<" : "global::V8Sharp.Objects.EphemeronTable<") + string.Join(", ", n.TypeArguments.Select(a => Spell(e, a))) + ">" + Mark(e, t),
        INamedTypeSymbol { IsGenericType: true } n when n.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T =>
            (n.ContainingType is { } c ? Spell(e, c) + "." : n.ContainingNamespace is { IsGlobalNamespace: false } ns ? "global::" + ns.ToDisplayString() + "." : "global::") + n.Name + "<" + string.Join(", ", n.TypeArguments.Select(a => Spell(e, a))) + ">" + Mark(e, t),
        _ => Name(t) + Mark(e, t),
    };
    static string Mark(Engine e, ITypeSymbol t) => t.NullableAnnotation == NullableAnnotation.Annotated && t.IsReferenceType && !e.IsHeapType(t) ? "?" : "";

    public static IMethodSymbol? Primary(INamedTypeSymbol t) => t.InstanceConstructors.FirstOrDefault(static c => c.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is ClassDeclarationSyntax));
    static string Kind(RefKind k) => k switch { RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In or RefKind.RefReadOnlyParameter => "in ", _ => "" };
    static string Default(Engine e, IParameterSymbol p) => !p.HasExplicitDefaultValue ? "" : " = " + (p.ExplicitDefaultValue switch { null => "default", bool v => v ? "true" : "false", string v => SymbolDisplay.FormatLiteral(v, true), char v => SymbolDisplay.FormatLiteral(v, true), var v => $"({Spell(e, p.Type)})({SymbolDisplay.FormatPrimitive(v, false, false)})" });
    public static string Parameters(Engine e, IMethodSymbol m) => string.Join(", ", m.Parameters.Select(p => (p.IsParams ? "params " : "") + Kind(p.RefKind) + Spell(e, p.Type) + " " + Id(p.Name) + Default(e, p)));
    public static string Arguments(IMethodSymbol m) => string.Join(", ", m.Parameters.Select(static p => Kind(p.RefKind) + Id(p.Name)));
    /// <summary>The calls that run the field initializers of every part of a class.</summary>
    public static string Initializers(INamedTypeSymbol t) => string.Concat(t.DeclaringSyntaxReferences.Select((_, i) => $"__f{i}({(Primary(t) is { } p ? Arguments(p) : "")}); "));
    /// <summary>A member called through a dispatch on the object's type: its bodies are named M__impl.</summary>
    public static bool IsVirtual(ISymbol m) => !m.IsStatic && (m.IsVirtual || m.IsAbstract || m.IsOverride);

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
            var (first, last) = e.NumberOf(t);
            b.Append($"public uint Ptr; uint global::V8Sharp.Objects.IHeapRef.Address => Ptr; uint global::V8Sharp.Objects.IHeapRef<{self}>.Ptr => Ptr;\n");
            b.Append($"static uint global::V8Sharp.Objects.IHeapRef<{self}>.First => {first}; static uint global::V8Sharp.Objects.IHeapRef<{self}>.Count => {last - first}; static int global::V8Sharp.Objects.IHeapRef<{self}>.Size => {e.SizeOf(t)};\n");
            foreach (IMethodSymbol k in t.InstanceConstructors)
            {
                b.Append($"public {self}({Parameters(e, k)}) {{ Ptr = global::V8Sharp.Objects.Ref.Allocate({first}, {e.SizeOf(t)}); __init({Arguments(k)}); }}\n");
                // For a struct, `new T()` would be a null reference, not a call with the default arguments.
                if (k.Parameters.Length > 0 && k.Parameters.All(static p => p.HasExplicitDefaultValue || p.IsParams) && t.InstanceConstructors.All(static o => o.Parameters.Length > 0))
                    b.Append($"public {self}() {{ Ptr = global::V8Sharp.Objects.Ref.Allocate({first}, {e.SizeOf(t)}); __init(); }}\n");
                if (k.IsImplicitlyDeclared) b.Append($"internal void __init() {{ {Initializers(t)}{(bases.Count > 0 ? $"(({Name(bases[0])})this).__init();" : "")} }}\n");
            }
            b.Append("public override string ToString() => global::V8Sharp.Objects.Dispatch.ToString(global::V8Sharp.Objects.Ref.Up<" + self + ", global::V8Sharp.Objects.HeapObject>(this));\n");
            foreach (ISymbol m in t.GetMembers().Where(static m => m is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol && !m.IsStatic && (m.IsVirtual || m.IsAbstract))) Dispatcher(e, b, t, m);
            b.Append($"public static bool operator ==({self} a, {self} b) => a.Ptr == b.Ptr; public static bool operator !=({self} a, {self} b) => a.Ptr != b.Ptr;\n");
            b.Append($"public override bool Equals(object? o) => o is global::V8Sharp.Objects.IHeapRef x && x.Address == Ptr; public override int GetHashCode() => (int)Ptr;\n");
            if (bases.Count > 0) b.Append($"public static implicit operator global::V8Sharp.Objects.JSValue({self} x) => (global::V8Sharp.Objects.JSValue)global::V8Sharp.Objects.Ref.Up<{self}, global::V8Sharp.Objects.HeapObject>(x);\n");
            foreach (var x in bases)
                b.Append($"public static implicit operator {Name(x)}({self} x) => global::V8Sharp.Objects.Ref.Up<{self}, {Name(x)}>(x); public static explicit operator {self}({Name(x)} x) => global::V8Sharp.Objects.Ref.Up<{Name(x)}, {self}>(x);\n");
            var seen = new HashSet<string>(t.GetMembers().Where(static m => !m.IsOverride).Select(Signature));
            foreach (var x in bases)
                foreach (ISymbol m in x.GetMembers())
                {
                    if (m.IsImplicitlyDeclared || m.IsOverride || m is IMethodSymbol { MethodKind: not MethodKind.Ordinary } || m is INamedTypeSymbol || m.DeclaredAccessibility == Accessibility.Private || m.Name is "ToString" or "Equals" or "GetHashCode" || !seen.Add(Signature(m)) || m.Name == t.Name) continue;
                    // C# prefers an applicable method of the derived class, whatever the base declares.
                    if (m is IMethodSymbol { IsStatic: true } s && t.GetMembers(m.Name).Any(o => o is IMethodSymbol { IsStatic: true } q && q.Parameters.Length == s.Parameters.Length)) continue;
                    Forward(e, b, x, m);
                }
            b.Append("}\n"); foreach (var _ in outer) b.Append("}\n"); b.Append("}\n");
        }
        Shared(e, b);
        return b.ToString();
    }

    /// <summary>A virtual member: the most derived body for the object's type number.</summary>
    static void Dispatcher(Engine e, StringBuilder b, INamedTypeSymbol t, ISymbol m)
    {
        var bodies = e.Types().Where(x => e.IsHeapType(x)).SelectMany(x => x.GetMembers(m.Name).Where(o => o.IsOverride && Signature(o) == Signature(m) && Under(x, t)).Select(o => x)).OrderByDescending(Depth).ToList();
        string args = m is IMethodSymbol f ? "(" + Arguments(f) + ")" : "", to = "global::V8Sharp.Objects.Ref.";
        string body = string.Concat(bodies.Select(x => $"if ({to}Is<{Name(x)}>(this)) return {to}Up<{Name(t)}, {Name(x)}>(this).{m.Name}__impl{args}; "));
        if (m is IMethodSymbol g)
        {
            if (g.ReturnsVoid) body = body.Replace("return ", "{ ").Replace("; ", "; return; } ");
            b.Append($"internal {(g.ReturnsVoid ? "void" : Spell(e, g.ReturnType))} {m.Name}({Parameters(e, g)}) {{ {body}{(g.ReturnsVoid ? "" : "return ")}{m.Name}__impl{args}; }}\n");
        }
        else b.Append($"internal {Spell(e, ((IPropertySymbol)m).Type)} {m.Name} {{ get {{ {body}return {m.Name}__impl; }} }}\n");
    }
    static bool Under(INamedTypeSymbol x, INamedTypeSymbol t) { for (INamedTypeSymbol? y = x; y is not null; y = y.BaseType) if (SymbolEqualityComparer.Default.Equals(y, t)) return true; return false; }
    static int Depth(INamedTypeSymbol x) { int n = 0; for (INamedTypeSymbol? y = x; y is not null; y = y.BaseType) n++; return n; }

    static void Shared(Engine e, StringBuilder b)
    {
        var heap = e.Types().Where(e.IsHeapType).ToList();
        b.Append("namespace V8Sharp.Objects { static class Dispatch {\npublic static string ToString(HeapObject x) { if (x.Ptr == 0) return \"null\"; ");
        foreach (var x in heap.Where(static x => x.GetMembers("ToString").Any(static m => m.IsOverride)).OrderByDescending(Depth)) b.Append($"if (Ref.Is<{Name(x)}>(x)) return Ref.Up<HeapObject, {Name(x)}>(x).ToString__impl(); ");
        b.Append("return \"?\"; }\n");
        b.Append($"public const uint ArrayType = {heap.Count + 1};\npublic static readonly global::System.Type[] Types = new global::System.Type[" + (heap.Count + 4) + "];\npublic static readonly int[] Sizes = new int[" + (heap.Count + 4) + "];\n");
        b.Append("/// <summary>Offsets of the fields that live in the table of managed references: negative for the boxed ones.</summary>\npublic static readonly int[][] Managed = new int[" + (heap.Count + 4) + "][];\n");
        b.Append("/// <summary>Offsets of references, negative where the word may be something else.</summary>\npublic static readonly short[][] Pointers = new short[" + (heap.Count + 4) + "][];\n");
        b.Append("/// <summary>Offsets of slots whose .NET object can hold references.</summary>\npublic static readonly short[][] Traced = new short[" + (heap.Count + 4) + "][];\n");
        b.Append("static void Check<T>(int n) { int size = global::System.Runtime.CompilerServices.Unsafe.SizeOf<T>(); if (size != n) throw new global::System.InvalidOperationException($\"layout: {typeof(T)} has {size} bytes, not {n}\"); }\n");
        b.Append("static Dispatch() {\nTypes[ArrayType] = typeof(HeapArray<>); Managed[ArrayType] = []; Types[ArrayType + 1] = typeof(HeapArray<double>); Managed[ArrayType + 1] = []; Pointers[ArrayType + 1] = []; Traced[ArrayType + 1] = []; Types[ArrayType + 2] = typeof(HeapArray<PropertyDetails>); Managed[ArrayType + 2] = []; Pointers[ArrayType + 2] = []; Traced[ArrayType + 2] = []; Check<PropertyDetails>(4); Check<CharPair>(4);\n");
        foreach (var (name, n) in e.Assumed) b.Append($"Check<{name}>({n});\n");
        foreach (var x in heap)
        {
            int k = e.NumberOf(x).First;
            b.Append($"Types[{k}] = typeof({Name(x)}); Sizes[{k}] = {e.SizeOf(x)}; Managed[{k}] = [");
            for (INamedTypeSymbol? y = x; y is not null && e.IsHeapType(y); y = y.BaseType)
                foreach (var (m, type) in e.Fields(y)) if (e.SlotOf(m) is { Managed: true } s) b.Append((type.IsReferenceType ? s.Offset : -s.Offset) + ", ");
            b.Append("];\n");
            var fields = new List<(ITypeSymbol Type, Engine.Slot Slot)>();
            for (INamedTypeSymbol? y = x; y is not null && e.IsHeapType(y); y = y.BaseType) foreach (var (m, type) in e.Fields(y)) fields.Add((type, e.SlotOf(m)));
            bool MayHold(ITypeSymbol t) => e.Holds(t) || t.SpecialType == SpecialType.System_Object || t is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Object };
            b.Append($"Pointers[{k}] = [{string.Join(", ", fields.SelectMany(f => e.Pointers(f.Type, f.Slot)))}]; Traced[{k}] = [{string.Join(", ", fields.Where(f => f.Slot.Managed && MayHold(f.Type)).Select(static f => f.Slot.Offset))}];\n");
        }
        b.Append("} }\n");
        // What machine code needs to know: type numbers, sizes and field offsets, as Class_Field (a slot number for a .NET reference).
        b.Append("/// <summary>The layout of the heap classes, for the code generators. A field that holds a .NET object is a _handle (Ref.SlotOf), not an address.</summary>\npublic static class Layout {\n");
        static string Flat(INamedTypeSymbol t) => (t.ContainingType is { } c ? Flat(c) + "_" : "") + t.Name;
        foreach (var x in heap)
        {
            string name = Flat(x);
            var (first, last) = e.NumberOf(x);
            b.Append($"public const int {name}__Type = {first}, {name}__Last = {last}, {name}__Size = {e.SizeOf(x)};\n");
            for (INamedTypeSymbol? y = x; y is not null && e.IsHeapType(y); y = y.BaseType)
                foreach (var (m, _) in e.Fields(y))
                    if (SymbolEqualityComparer.Default.Equals(y, x) || !x.GetMembers(m.Name).Any()) b.Append($"public const int {name}_{m.Name}{(e.SlotOf(m).Managed ? "_handle" : "")} = {e.SlotOf(m).Offset};\n");
        }
        b.Append("} }\n");
    }

    static void Forward(Engine e, StringBuilder b, INamedTypeSymbol from, ISymbol m)
    {
        string target = m.IsStatic ? Name(from) : $"(({Name(from)})this)", access = "internal " + (m.IsStatic ? "static " : "");
        switch (m)
        {
            case IFieldSymbol { IsConst: true } f: b.Append($"internal const {Spell(e, f.Type)} {Id(f.Name)} = {Name(from)}.{Id(f.Name)};\n"); break;
            case IFieldSymbol f when f.IsStatic: b.Append($"{access}{Spell(e, f.Type)} {Id(f.Name)} => {target}.{Id(f.Name)};\n"); break;
            case IFieldSymbol or IPropertySymbol when !m.IsStatic && e.Fields(from).Any(f => SymbolEqualityComparer.Default.Equals(f.Member, m)):
                // A field of the base straight from this reference: fewer calls and locals for the JIT than through the base.
                var (offset, managed, _) = e.SlotOf(m);
                ITypeSymbol type0 = m is IFieldSymbol f0 ? f0.Type : ((IPropertySymbol)m).Type;
                string at = $"global::V8Sharp.Objects.Ref.{(!managed ? "At" : type0.IsReferenceType ? "Managed" : "Boxed")}<{Spell(e, type0)}>(Ptr, {offset})";
                b.Append(m is IFieldSymbol ? $"{access}ref {Spell(e, type0)} {Id(m.Name)} => ref {at};\n" : $"{access}{Spell(e, type0)} {Id(m.Name)} {{ get => {at}; {(((IPropertySymbol)m).SetMethod is { IsInitOnly: false } ? $"set => {at} = value; " : "")}}}\n");
                break;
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
                string type = f.TypeParameters.Length == 0 ? "" : "<" + string.Join(", ", f.TypeParameters.Select(static x => x.Name)) + ">";
                string where = string.Concat(f.TypeParameters.Select(x => e.IsHeapLike(x) ? $" where {x.Name} : struct, global::V8Sharp.Objects.IHeapRef<{x.Name}>" : x.HasReferenceTypeConstraint ? $" where {x.Name} : class" : ""));
                b.Append($"{access}{(f.ReturnsByRef ? "ref " : "")}{(f.ReturnsVoid ? "void" : Spell(e, f.ReturnType))} {Id(f.Name)}{type}({string.Join(", ", f.Parameters.Select(p => (p.IsParams ? "params " : "") + Kind(p.RefKind) + Spell(e, p.Type) + " " + Id(p.Name) + Default(e, p)))}){where} => {(f.ReturnsByRef ? "ref " : "")}{target}.{Id(f.Name)}{type}({string.Join(", ", f.Parameters.Select(p => Kind(p.RefKind) + Id(p.Name)))});\n");
                break;
        }
    }
}
