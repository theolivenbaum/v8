// The prototype dependencies of optimized property accesses
// (MaglevGraphBuilder.TryDependOnPrototypesUpToHolder).
namespace V8Sharp.Tests.Maglev;

public class MaglevPrototypeDependencyTest
{
    const string Setup = """
        class A { am() { return 'A.am'; } get ag() { return 'A.ag'; } set as(v) { this.log = 'A' + v; } }
        class B extends A { m() { return 'B.m'; } get g() { return 'B.g'; } set s(v) { this.log = 'B' + v; } }
        class C extends B { }
        B.prototype.f = 1;
        function m(o) { return o.m(); } function g(o) { return o.g; } function f(o) { return o.f; } function none(o) { return o.nope; }
        function s(o) { o.s = 5; return o.log; }
        var fs = [m, g, f, none, s]; for (var i = 0; i < 3; i++) s(new C);
        function opt() { for (var x of fs) { %PrepareFunctionForOptimization(x); for (var i = 0; i < 20; i++) x(new C); %OptimizeMaglevOnNextCall(x); x(new C); } }
        function live() { return fs.map(x => (%GetOptimizationStatus(x) & 16) ? 1 : 0).join(''); }
        function all() { return fs.map(x => String(x(new C))).join(); }
        opt(); var log = [live(), all()];
        """;

    /// <summary>A change behind the holder keeps the code of the found properties and not of the missing one.</summary>
    [Fact]
    public void ChangeBehindTheHolderKeepsTheCode()
    {
        Assert.Equal("11111|B.m,B.g,1,,B5|11101|B.m,B.g,1,,B5".Replace(",,", ",undefined,"), MaglevCompilerTest.Run("--maglev", Setup + """
            Object.defineProperty(A.prototype, 'other', { get() { return 1; }, configurable: true });
            log.push(live(), all()); log.join('|');
            """));
    }

    /// <summary>Changes at or before the holder, and of the chain itself, are seen by the optimized code.</summary>
    [Theory]
    [InlineData("C.prototype.m = () => 'C.m'; Object.defineProperty(C.prototype, 'g', { get() { return 'C.g'; } }); C.prototype.f = 2; C.prototype.nope = 3; Object.defineProperty(C.prototype, 's', { set(v) { this.log = 'C' + v; } });")]
    [InlineData("B.prototype.m = () => 'new'; Object.defineProperty(B.prototype, 'g', { get() { return 'new g'; } }); B.prototype.f = 7; Object.defineProperty(B.prototype, 's', { set(v) { this.log = 'new' + v; } });")]
    [InlineData("delete B.prototype.m; delete B.prototype.g; delete B.prototype.f; delete B.prototype.s; A.prototype.m = () => 'A.m';")]
    [InlineData("Object.setPrototypeOf(C.prototype, { m() { return 'X.m'; }, g: 'X.g', f: 'X.f', nope: 'X.nope', set s(v) { this.log = 'X' + v; } });")]
    [InlineData("Object.setPrototypeOf(B.prototype, { nope: 'Y' });")]
    [InlineData("Object.prototype.nope = 'root';")]
    [InlineData("Object.setPrototypeOf(C.prototype, new Proxy(B.prototype, { get(t, k) { return k === 'm' ? () => 'P.m' : 'P.' + String(k); } }));")]
    [InlineData("Object.defineProperty(B.prototype, 's', { set: undefined }); Object.freeze(B.prototype);")]
    [InlineData("B.prototype.f = 'one'; B.prototype.f = 'two';")]
    public void ChangesOfTheChainAreSeen(string change)
    {
        string source = Setup + change + " log.push(all()); opt(); log.push(all()); log.slice(1).join('|');";
        string expected = MaglevCompilerTest.Run("--no-maglev", source);
        Assert.Equal(expected, MaglevCompilerTest.Run("--maglev", source));
        Assert.Equal(expected, MaglevCompilerTest.Run("--maglev --no-maglev-native", source));
    }
}
