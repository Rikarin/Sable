namespace Sable.Symbols.Tests;

/// <summary>
///     <c>@available</c> versions and <c>#available</c> (spec/SYNTAX.md §22,
///     docs/05 §5.2.12): a declaration that is on a system only from a version
///     later than the build's minimum is used only where that version is
///     known — under <c>if</c>, <c>while</c> or <c>guard #available</c>, or
///     in code itself marked so (S3668). Each case builds for macOS, whatever
///     machine runs it, from 13 unless it says otherwise.
/// </summary>
public sealed class AvailabilityTests {
    static IReadOnlyList<Diagnostic> Errors(string source, string? minimum = null, string os = "macos") {
        var options = ParseOptions.Default.ForTarget(os, "arm64", minimum is null ? null : OsVersions.Parse(minimum));
        var tree = SyntaxTree.Parse(new SourceText(source, "file0.sb"), options);
        return [..Compilation.Create([tree], options).GetAllDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error)];
    }

    static void AssertClean(string source, string? minimum = null, string os = "macos") {
        var found = Errors(source, minimum, os);
        Assert.True(found.Count == 0, string.Join("\n", found.Select(static e => $"{e.Id}: {e.Message}")));
    }

    const string Newer = """
                         module M
                         @available(macos: "14", *)
                         fn newer() -> Int { return 14 }

                         """;

    [Fact]
    public void ALaterVersionThanTheMinimumIsAnError() {
        var error = Assert.Single(Errors(Newer + "fn f() -> Int { return newer() }"));
        Assert.Equal(ErrorCode.ERR_AvailableFromLaterVersion, error.Code);
        Assert.Equal(
            "'newer' is available on macos from 14, and this builds for macos 13 and later: check with 'if #available(macos: \"14\", *)', or mark what uses it '@available(macos: \"14\", *)'",
            error.Message);
    }

    [Theory]
    [InlineData("14")]
    [InlineData("14.0.0")]
    [InlineData("15.2")]
    public void AMinimumAsLateIsEnough(string minimum) =>
        AssertClean(Newer + "fn f() -> Int { return newer() }", minimum);

    [Fact]
    public void AnOlderMinimumThanTheVersionIsNot() =>
        Assert.Equal(ErrorCode.ERR_AvailableFromLaterVersion, Assert.Single(Errors(Newer + "fn f() -> Int { return newer() }", "13.9")).Code);

    /// <summary>'*' says every other platform has it, from any version.</summary>
    [Theory]
    [InlineData("linux")]
    [InlineData("windows")]
    public void OtherPlatformsHaveWhatStarSays(string os) =>
        AssertClean(Newer + "fn f() -> Int { return newer() }", os: os);

    /// <summary>Without '*', the platforms named are the only ones, as before.</summary>
    [Fact]
    public void WithoutStarOnlyThePlatformsNamedHaveIt() {
        const string source = """
                              module M
                              @available(macos: "14")
                              fn newer() -> Int { return 14 }
                              fn f() -> Int { return newer() }
                              """;
        Assert.Equal(ErrorCode.ERR_NotAvailable, Assert.Single(Errors(source, os: "linux")).Code);
        AssertClean(source, "14");
    }

    [Theory]
    [InlineData("""if #available(macos: "14", *) { _ = newer() }""")]
    [InlineData("""if #available(macos: "15", *) { _ = newer() }""")]
    [InlineData("""if true, #available(macos: "14", *) { _ = newer() }""")]
    [InlineData("""while #available(macos: "14", *) { _ = newer(); break }""")]
    [InlineData("""guard #available(macos: "14", *) else { return }; _ = newer()""")]
    [InlineData("""if #available(macos: "14", *) { if true { let g = { () -> Int in newer() }; _ = g() } }""")]
    public void ACheckForTheVersionAllowsTheUse(string body) =>
        AssertClean(Newer + $"fn f() {{\n{body.Replace("; ", "\n")}\n}}");

    [Theory]
    [InlineData("""if #available(macos: "13.5", *) { _ = newer() }""")]
    [InlineData("""if #available(macos: "14", *) { } else { _ = newer() }""")]
    [InlineData("""if #available(windows: "11", *) { _ = newer() }""")]
    [InlineData("""_ = newer(); guard #available(macos: "14", *) else { return }""")]
    [InlineData("""guard #available(macos: "14", *) else { _ = newer(); return }""")]
    [InlineData("""if !#available(macos: "14", *) { _ = newer() }""")]
    public void AnythingElseDoesNot(string body) =>
        Assert.Equal(ErrorCode.ERR_AvailableFromLaterVersion, Assert.Single(Errors(Newer + $"fn f() {{\n{body.Replace("; ", "\n")}\n}}")).Code);

    /// <summary>Code itself marked available from a version may use what that version has: a function, a type's members, a nested type.</summary>
    [Fact]
    public void CodeMarkedAvailableFromTheVersionMayUseIt() =>
        AssertClean(Newer + """
                            @available(macos: "14", *)
                            fn f() -> Int { return newer() }

                            @available(macos: "14.1", *)
                            struct S {
                                var x: Int = newer()
                                fn g() -> Int { return newer() }
                                struct Inner {
                                    fn h() -> Int { return newer() }
                                }
                            }
                            """);

    [Fact]
    public void ATypeIsCheckedWhereverItIsNamed() {
        const string source = """
                              module M
                              @available(macos: "14", *)
                              struct New { }
                              fn f(_ n: New) { }
                              fn g() {
                                  if #available(macos: "14", *) {
                                      let n: New = New()
                                      f(n)
                                  }
                              }
                              """;
        // The parameter's type is named outside any check: only it is reported.
        var error = Assert.Single(Errors(source));
        Assert.Equal(ErrorCode.ERR_AvailableFromLaterVersion, error.Code);
        Assert.Equal(source.IndexOf("New)", StringComparison.Ordinal), error.Span.Start);
    }

    [Theory]
    [InlineData("@available(linux: \"5\")\nfn f() { }")]
    [InlineData("@available(macos: \"14.x\", *)\nfn f() { }")]
    [InlineData("@available(macos: \"1.2.3.4\", *)\nfn f() { }")]
    [InlineData("@available(macos, macos: \"14\")\nfn f() { }")]
    [InlineData("@available(ios: \"17\", *)\nfn f() { }")]
    [InlineData("@available(macos: 14, *)\nfn f() { }")]
    public void AVersionIsAStringOfAPlatformThatHasThem(string source) =>
        Assert.Equal(ErrorCode.ERR_MalformedAttribute, Assert.Single(Errors($"module M\n{source}")).Code);

    [Theory]
    [InlineData("#available")]
    [InlineData("#available()")]
    [InlineData("#available(macos: \"x\", *)")]
    public void AMalformedCheckIsAnError(string check) =>
        Assert.Equal(ErrorCode.ERR_MalformedBuiltin, Assert.Single(Errors($"module M\nfn f() -> Bool {{ return {check} }}")).Code);

    /// <summary>What the minimum settles is a constant; what it does not is asked of the system when the program runs.</summary>
    [Theory]
    [InlineData("#available(macos: \"13\", *)", "13", true)]
    [InlineData("#available(macos: \"14\", *)", "14.2", true)]
    [InlineData("#available(windows: \"11\", *)", "13", true)]
    [InlineData("#available(windows: \"11\")", "13", false)]
    [InlineData("#available(macos)", "13", true)]
    [InlineData("#available(macos: \"14\", *)", "13", null)]
    public void ACheckFoldsWhereTheMinimumSettlesIt(string check, string minimum, bool? folded) {
        var options = ParseOptions.Default.ForTarget("macos", "arm64", OsVersions.Parse(minimum));
        var tree = SyntaxTree.Parse(new SourceText($"module M\nfn f() -> Bool {{ return {check} }}", "file0.sb"), options);
        var compilation = Compilation.Create([tree], options);
        Assert.DoesNotContain(compilation.GetAllDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error);
        var body = compilation.GetSemanticModel(tree).GetBoundBody(tree.Root.DescendantNodes().OfType<FunctionDeclarationSyntax>().Single())!;
        var value = Descendants(body).OfType<BoundReturn>().Single().Value;
        if (folded is { } constant) {
            Assert.Equal(constant, Assert.IsType<BoundLiteral>(value).Value);
        } else {
            Assert.Equal(new Version(14, 0, 0), Assert.IsType<BoundBuiltin>(value).Version);
        }

        static IEnumerable<BoundNode> Descendants(BoundNode node) {
            foreach (var child in node.Children) {
                yield return child;
                foreach (var nested in Descendants(child)) {
                    yield return nested;
                }
            }
        }
    }
}
