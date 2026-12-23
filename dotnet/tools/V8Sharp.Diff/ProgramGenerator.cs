// Port of the program generator of lumen's differential fuzzer,
// crates/lumen-difftest/src/main.rs (https://github.com/lucid-softworks/lumen,
// commit 94d5b174, MIT; the license is tests/V8Sharp.Lumen.Tests/corpus/LICENSE-LUMEN).
//
// A program is a pure function of its seed: seed N gives the same text as
// `lumen-difftest --dump N`. Every property access and coercion on the
// instrumented objects goes into a trace that is printed at the end, so
// reordered or dropped effects show.
using System.Text;

namespace V8Sharp.Diff;

public enum ProgramShape
{
    /// <summary>lumen-difftest's program: the statements are top-level code.</summary>
    TopLevel,

    /// <summary>
    /// Not in lumen: the same statements in a function that is called often enough
    /// to be optimized, so its variables are registers and context slots instead of globals.
    /// </summary>
    Function,
}

/// <param name="FirstLine">The first line the minimizer may remove.</param>
/// <param name="LastLine">The line after the last one it may remove.</param>
/// <param name="CallsItself">A function calls itself without end, so what the program does depends on the size of the stack.</param>
public sealed record GeneratedProgram(string Source, int FirstLine, int LastLine, bool CallsItself);

public sealed class ProgramGenerator
{
    const string Prelude = """
        var __t = [];
        function trace(x) { __t.push(String(x)); }
        function instrumented(name, o) {
          return new Proxy(o, {
            get(t, k, r) { trace('get ' + name + '.' + String(k)); return Reflect.get(t, k, r); },
            set(t, k, v, r) { trace('set ' + name + '.' + String(k)); return Reflect.set(t, k, v, r); },
            has(t, k) { trace('has ' + name + '.' + String(k)); return Reflect.has(t, k); },
            deleteProperty(t, k) { trace('del ' + name + '.' + String(k)); return Reflect.deleteProperty(t, k); },
          });
        }
        function coercer(name, v) {
          return {
            valueOf() { trace('valueOf ' + name); return v; },
            toString() { trace('toString ' + name); return 'S' + v; },
          };
        }
        function canon(v) {
          if (typeof v === 'number') {
            if (v !== v) return 'num:NaN';
            if (v === 0) return 1 / v < 0 ? 'num:-0' : 'num:0';
            return 'num:' + v;
          }
          if (typeof v === 'object' && v !== null) {
            var keys = [];
            for (var k in v) keys.push(k);
            return 'obj:{' + keys.join(',') + '}';
          }
          if (v === null) return 'null';
          return typeof v + ':' + String(v);
        }

        """;

    const string Epilogue = """
        print('TRACE ' + __t.join('|'));
        print('RESULT ' + canon(typeof __result === 'undefined' ? undefined : __result));
        var __g = [];
        for (var __k in globalThis) if (__k.startsWith('v')) __g.push(__k + '=' + canon(globalThis[__k]));
        print('GLOBALS ' + __g.join(';'));

        """;

    /// <summary>Calls of the function in <see cref="ProgramShape.Function"/>.</summary>
    const int Calls = 12;

    static readonly string[] s_numbers =
    [
        "0", "1", "2", "3", "7", "-1", "0.5", "-0", "1e9", "2147483647", "-2147483648", "4294967295", "0.1", "NaN", "Infinity",
        "1073741824",
    ];

    static readonly string[] s_operators =
        ["+", "-", "*", "/", "%", "&", "|", "^", "<<", ">>", ">>>", "<", ">", "<=", ">=", "==", "!=", "===", "!=="];

    static readonly string[] s_assignments = ["=", "+=", "-=", "*=", "|=", "^=", "<<="];

    // xorshift64*
    ulong _state;
    int _variables;
    int _functions;
    /// <summary>The function whose body is being generated, or -1.</summary>
    int _current = -1;
    bool _callsItself;
    readonly ProgramShape _shape;
    readonly StringBuilder _body = new();

    ProgramGenerator(ulong seed, ProgramShape shape)
    {
        _state = Math.Max(seed, 1);
        _shape = shape;
    }

    ulong Next()
    {
        ulong x = _state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _state = x;
        return unchecked(x * 0x2545F4914F6CDD1D);
    }

    int Below(int n) => (int)(Next() % (ulong)n);

    bool Chance(int percent) => Next() % 100 < (ulong)percent;

    public static GeneratedProgram Generate(ulong seed, ProgramShape shape = ProgramShape.TopLevel)
    {
        var g = new ProgramGenerator(seed, shape);
        // Lumen counts v0 and f0 of the preamble out, so a first `let` redeclares v0 and
        // the whole program is a SyntaxError; not repeated in the shape that is ours.
        if (shape == ProgramShape.Function) g._variables = g._functions = 1;
        int n = 4 + g.Below(14);
        for (int i = 0; i < n; i++) g.Statement();
        string result = g.Expression(2);
        string head = Prelude + "\n" +
            "var A = instrumented('A', [0,1,2,3,4,5,6,7,8,9,10,11]);\n" +
            "var O = instrumented('O', { p0: 1, p1: 's', p2: -0, p3: null });\n" +
            "var P = { q0: 0, q1: 0, q2: 0, q3: 0 };\n";
        const string declarations = "var v0 = 1;\nfunction f0(a, b) { return (a | 0) + (b | 0); }\n";
        string tail;
        if (shape == ProgramShape.TopLevel)
        {
            // Lumen's order, which the text of a seed depends on.
            head = Prelude + "\n" + declarations + head[(Prelude.Length + 1)..];
            tail = "\nvar __result = " + result + ";\n" + Epilogue;
        }
        else
        {
            head += "function main() {\n" + declarations;
            tail = "return " + result + ";\n}\n" +
                "for (var __i = 0; __i < " + Calls + "; __i++) {\n" +
                "  try { print('RETURN ' + canon(main())); } catch (e) { print('THROW ' + e.name + ': ' + e.message); }\n" +
                "  print('TRACE ' + __t.length + ' ' + __t.slice(0, 200).join('|')); __t.length = 0;\n" +
                "}\n" + Epilogue;
        }
        string source = head + g._body + tail;
        int first = head.Count(c => c == '\n');
        return new GeneratedProgram(source, first, first + g._body.ToString().Count(c => c == '\n'), g._callsItself);
    }

    string SmallNumber() => s_numbers[Below(s_numbers.Length)];

    // The preamble always declares v0.
    string ExistingVariable() => _variables == 0 ? "v0" : "v" + Below(_variables);

    string BinaryOperator() => s_operators[Below(s_operators.Length)];

    // Each call draws from the generator, so the order of evaluation below is part of the format.
    string Expression(int depth)
    {
        if (depth == 0)
        {
            return Below(3) switch { 0 => ExistingVariable(), 1 => SmallNumber(), _ => $"A[{Below(12)}]" };
        }
        switch (Below(10))
        {
            case <= 3:
            {
                string l = Expression(depth - 1), r = Expression(depth - 1), op = BinaryOperator();
                return $"({l} {op} {r})";
            }
            case 4: return $"(typeof {ExistingVariable()})";
            case 5: return $"(- {Expression(depth - 1)})";
            case 6: return $"O.p{Below(4)}";
            case 7: return $"P.q{Below(4)}";
            case 8:
            {
                string c = Expression(depth - 1), a = Expression(depth - 1), b = Expression(depth - 1);
                return $"({c} ? {a} : {b})";
            }
            default:
            {
                // Lumen lets a function call itself; Function calls earlier ones only.
                int callees = _shape == ProgramShape.Function && _current > 0 ? _current : _functions;
                int callee = callees == 0 ? 0 : Below(callees);
                if (callee == _current) _callsItself = true;
                string f = "f" + callee;
                string a = Expression(depth - 1), b = SmallNumber();
                return $"{f}({a}, {b})";
            }
        }
    }

    void Statement()
    {
        switch (Below(12))
        {
            case 0 or 1:
            {
                int v = _variables++;
                string kind = Below(2) == 0 ? "var" : "let";
                Line($"{kind} v{v} = {Expression(2)};");
                break;
            }
            case 2 or 3:
            {
                string t = ExistingVariable(), e = Expression(2);
                Line($"{t} {s_assignments[Below(7)]} {e};");
                break;
            }
            case 4:
            {
                // Hot loop with an accumulator and array traffic.
                int v = _variables++;
                string e = Expression(1), op = BinaryOperator();
                int n = 3 + Below(40);
                Line($"var v{v} = 0; for (let i = 0; i < {n}; i++) {{ v{v} = (v{v} {op} ({e})) | 0; A[i % 12] = v{v}; }}");
                break;
            }
            case 5:
            {
                int f = _functions++;
                _current = f;
                string e = Expression(2);
                _current = -1;
                // Sometimes the function contains a try.
                Line(Chance(30)
                    ? $"function f{f}(a, b) {{ try {{ return ({e}) + a - b; }} catch (e) {{ return 'caught:' + e.constructor.name; }} }}"
                    : $"function f{f}(a, b) {{ var t = a; for (let i = 0; i < 5; i++) t = t + b - ({e}) * 0; return t; }}");
                break;
            }
            case 6:
                Line($"trace('e:' + canon({Expression(2)}));");
                break;
            case 7:
            {
                int k = Below(4);
                Line($"O.p{k} = {Expression(1)};");
                break;
            }
            case 8:
            {
                int k = Below(4);
                Line($"P.q{k} = {Expression(1)};");
                break;
            }
            case 9:
            {
                // Type-unstable variable: number, then string.
                int v = _variables++;
                Line($"var v{v} = 1; for (let i = 0; i < 9; i++) {{ if (i === 5) v{v} = 's'; else v{v} = (v{v} | 0) + i; }}");
                break;
            }
            case 10:
                Line($"with (O) {{ trace('with:' + canon(p0)); P.q0 = {Expression(1)}; }}");
                break;
            default:
            {
                string a = Expression(1), b = Expression(1);
                Line($"try {{ if ({a} > 1e8) throw new RangeError('big'); }} catch (e) {{ trace('t:' + e.message); }} finally {{ trace('f:' + canon({b})); }}");
                break;
            }
        }
    }

    void Line(string text) => _body.Append(text).Append('\n');
}
