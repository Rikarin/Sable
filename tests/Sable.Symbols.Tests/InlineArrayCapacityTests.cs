namespace Sable.Symbols.Tests;

/// <summary>
///     The <c>k</c> of <c>T[k]</c> and <c>T[..k]</c> (#384, docs/03 §3.4): a
///     literal, a constant worked out while types are read, or a value
///     parameter, and nothing else (S3422), never a quiet <c>T[]</c> or
///     <c>T[..]</c>.
/// </summary>
public sealed class InlineArrayCapacityTests {
    static IReadOnlyList<Diagnostic> ErrorsIn(string source) => [
        ..Compilation.Create($"module M\n{source}")
            .GetAllDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
    ];

    static ArrayTypeSymbol ParameterType(string source) {
        var compilation = Compilation.Create($"module M\n{source}");
        var errors = compilation.GetAllDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(static e => $"{e.Id}: {e.Message}")));
        var probe = compilation.GetModule("M")!.Members.OfType<FunctionSymbol>().Single(static f => f.Name == "probe");
        return Assert.IsType<ArrayTypeSymbol>(probe.Parameters[0].Type);
    }

    [Theory]
    [InlineData("const depth = 64\nfn probe(_ xs: Int[..depth]) { }", ArrayKind.Inline, 64)]
    [InlineData("const depth = 8 * 8\nfn probe(_ xs: Int[..depth]) { }", ArrayKind.Inline, 64)]
    [InlineData("struct Limits { const depth = 16 }\nfn probe(_ xs: Int[..Limits.depth]) { }", ArrayKind.Inline, 16)]
    [InlineData("const side = 4\nfn probe(_ xs: Int[side]) { }", ArrayKind.Fixed, 4)]
    [InlineData("const side = 4\nfn probe(_ xs: Int[side * 2 + 1]) { }", ArrayKind.Fixed, 9)]
    [InlineData("fn probe(_ xs: Int[..64]) { }", ArrayKind.Inline, 64)]
    public void AConstantSizesAnArrayAsItsLiteralDoes(string source, ArrayKind kind, int capacity) {
        var array = ParameterType(source);
        Assert.Equal(kind, array.ArrayKind);
        Assert.Equal(capacity, array.Capacity);
    }

    [Theory]
    [InlineData("let depth = 64\nfn probe(_ xs: Int[..depth]) { }", "'depth' is not")]
    [InlineData("var depth = 64\nfn probe(_ xs: Int[depth]) { }", "'depth' is not")]
    [InlineData("const fn four() -> Int { return 4 }\nconst depth = four()\nfn probe(_ xs: Int[..depth]) { }", "'depth' is not")]
    [InlineData("fn probe(_ xs: Int[..0]) { }", "above zero")]
    [InlineData("const empty = 2 - 2\nfn probe(_ xs: Int[empty]) { }", "above zero")]
    public void ACapacityNotKnownWhileTypesAreReadIsAnError(string source, string message) {
        var error = Assert.Single(ErrorsIn(source));
        Assert.Equal(ErrorCode.ERR_ArrayCapacity, error.Code);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AValueParameterStillSizesAnArray() =>
        Assert.Empty(ErrorsIn("struct Buf<T, N: Int> {\n    var items: T[N]\n    var room: T[..N]\n}"));
}
