// Entries for compiled code into the engine's static helper methods: one [UnmanagedCallersOnly] method for
// each, which converts the words of registers to the engine's types and keeps exceptions out of the code
// (V8's CEntry and builtin call stubs).
using System.Text;
using Microsoft.CodeAnalysis;

namespace V8Sharp.NativeTranslator;

static class HelperStubs
{
    static readonly string[] s_classes =
    [
        "V8Sharp.Maglev.MaglevBuiltins", "V8Sharp.Maglev.MaglevCalls", "V8Sharp.Maglev.MaglevReducedBuiltins",
        "V8Sharp.Baseline.BaselineBuiltins",
    ];

    public static string Generate(Engine e)
    {
        var find = new StringBuilder();
        var b = new StringBuilder("#nullable disable\nusing System.Runtime.InteropServices;\nusing System.Runtime.CompilerServices;\nnamespace V8Sharp.Machine;\nstatic unsafe partial class Helpers\n{\n");
        int n = 0;
        foreach (string c in s_classes)
        {
            INamedTypeSymbol type = e.Compilation.GetTypeByMetadataName(c) ?? throw new InvalidOperationException("no class " + c);
            foreach (IMethodSymbol m in type.GetMembers().OfType<IMethodSymbol>())
            {
                if (!m.IsStatic || m.MethodKind != MethodKind.Ordinary || m.IsGenericMethod || m.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)) continue;
                if (m.ReturnsByRef || Word(e, m.ReturnType) is not { } result || result.Kind is 'I' or 'o') continue;
                var words = m.Parameters.Select(p => (P: p, W: p.RefKind == RefKind.None ? Word(e, p.Type) : Pointer(e, p))).ToList();
                if (words.Exists(static w => w.W is null)) continue;
                string parameters = string.Concat(words.Where(static w => w.W!.Value.Kind != 'I').Select(static (w, i) => $", {w.W!.Value.Native} a{i}"));
                int k = 0;
                string arguments = string.Join(", ", words.Select(w => w.W!.Value.Kind == 'I' ? "Machine.Enter(m)" : string.Format(w.W.Value.From, $"a{k++}")));
                string call = $"{Skeleton.Name(type)}.{m.Name}({arguments})", native = result.Native;
                string body = result.Kind == 'v' ? $"try {{ {call}; }} catch (global::System.Exception e) {{ Machine.Catch(m, e); }}"
                    : $"try {{ return {string.Format(result.To, call)}; }} catch (global::System.Exception e) {{ Machine.Catch(m, e); return default; }}";
                b.Append($"[UnmanagedCallersOnly] static {native} S{n}(MachineIsolate* m{parameters}) {{ {body} }}\n");
                string types = string.Concat(words.Where(static w => w.W!.Value.Kind != 'I').Select(static w => w.W!.Value.Native + ", "));
                string signature = result.Kind + string.Concat(words.Select(static w => w.W!.Value.Kind));
                find.Append($"case \"{type.Name}.{m.Name}({string.Join(",", m.Parameters.Select(static p => p.Type is IArrayTypeSymbol a ? a.ElementType.MetadataName + "[]" : p.Type.MetadataName))})\": return new((nint)(delegate* unmanaged<MachineIsolate*, {types}{native}>)&S{n}, \"{signature}\");\n");
                n++;
            }
        }
        return b.Append("static HelperStub Lookup(string key)\n{\nswitch (key)\n{\n").Append(find).Append("default: return default;\n}\n}\n}\n").ToString();
    }

    /// <summary>How a type is passed: its letter, its native type, and the conversions.</summary>
    static (char Kind, string Native, string From, string To)? Word(Engine e, ITypeSymbol t)
    {
        string name = Skeleton.Name(t);
        switch (t.SpecialType)
        {
            case SpecialType.System_Void: return ('v', "void", "", "");
            case SpecialType.System_Boolean: return ('b', "int", "{0} != 0", "{0} ? 1 : 0");
            case SpecialType.System_Int32: return ('i', "int", "{0}", "{0}");
            case SpecialType.System_UInt32: return ('i', "int", "(uint){0}", "(int){0}");
            case SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char: return ('i', "int", $"({name}){{0}}", "(int){0}");
            case SpecialType.System_Int64: return ('l', "long", "{0}", "{0}");
            case SpecialType.System_Double: return ('d', "double", "{0}", "{0}");
        }
        if (t.TypeKind == TypeKind.Enum) return ('i', "int", $"({name}){{0}}", "(int){0}");
        if (t.ToDisplayString().TrimEnd('?') == "V8Sharp.Isolate") return ('I', "", "", "");
        if (e.IsHeapType(t) || e.IsHeapArray(t) || e.IsValue(t)) return ('t', "uint", $"Unsafe.BitCast<uint, {name}>({{0}})", $"Unsafe.BitCast<{name}, uint>({{0}})");
        if (t.IsReferenceType && t.TypeKind is TypeKind.Class or TypeKind.Array or TypeKind.Delegate) return ('o', "int", $"({name})Machine.Object({{0}})", "");
        return null;
    }

    static (char Kind, string Native, string From, string To)? Pointer(Engine e, IParameterSymbol p)
    {
        if (p.RefKind is not (RefKind.Ref or RefKind.In or RefKind.Out)) return null;
        if (p.Type is not ({ Name: "JSValue", IsValueType: true } or { SpecialType: SpecialType.System_Byte or SpecialType.System_Int32 })) return null;
        string name = Skeleton.Name(p.Type);
        return ('p', "void*", $"{(p.RefKind == RefKind.Out ? "out" : p.RefKind == RefKind.In ? "in" : "ref")} Unsafe.AsRef<{name}>({{0}})", "");
    }
}
