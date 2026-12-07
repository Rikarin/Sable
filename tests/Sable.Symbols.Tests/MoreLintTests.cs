namespace Sable.Symbols.Tests;

/// <summary>
///     The lints added for #204 — shadowed locals, self-assignment, unused
///     private declarations, constant arithmetic that traps — the fixes
///     lints carry, and plugins. (A 'catch' with nothing to catch needs no
///     lint: lowering already reports its body unreachable, S6005.)
/// </summary>
public sealed class MoreLintTests {
    static IReadOnlyList<Diagnostic> Lint(string source, LintConfiguration? configuration = null) {
        var compilation = Compilation.Create(source);
        Assert.DoesNotContain(compilation.GetAllDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error);
        return Lints.Run(compilation, configuration ?? LintConfiguration.Default);
    }

    static List<string> Messages(string source, ErrorCode code) =>
        [..Lint(source).Where(d => d.Code == code).Select(static d => d.Message)];

    /// <summary>The source with every fix the lints offer applied, as <c>sable fix</c> applies them.</summary>
    static string Fixed(string source) {
        var changes = Lint(source).SelectMany(static d => d.Fixes.Take(1)).SelectMany(static f => f.Changes).OrderByDescending(static c => c.Span.Start);
        foreach (var change in changes) {
            source = source[..change.Span.Start] + change.NewText + source[change.Span.End..];
        }

        return source;
    }

    [Fact]
    public void ALocalHidingOneFromAnOuterBlock() {
        const string source = """
            module M
            fn f(_ n: Int) -> Int {
                let x = n
                if x > 0 {
                    let x = 1
                    return x
                }
                for i in [1, 2] {
                    if i > 1 {
                        let i = 3
                        return i
                    }
                }
                return x
            }
            """;
        var found = Messages(source, ErrorCode.LNT_ShadowedLocal);
        Assert.Equal(2, found.Count);
        Assert.StartsWith("'x' hides the local of that name declared on line 3", found[0], StringComparison.Ordinal);
        Assert.StartsWith("'i' hides", found[1], StringComparison.Ordinal);
    }

    [Fact]
    public void RebindingInTheSameBlockOrInASiblingIsNotShadowing() {
        const string source = """
            module M
            fn f(_ n: Int?) -> Int {
                if true {
                    let y = 1
                    print(y)
                }
                let y = 2
                if let v = n {
                    print(v)
                }
                if true {
                    let v = 3
                    print(v)
                }
                return y
            }
            """;
        Assert.Empty(Messages(source, ErrorCode.LNT_ShadowedLocal));
    }

    /// <summary>
    ///     The names a <c>for (a, b) in</c> loop takes its element apart into
    ///     are the loop's, as a single loop variable is: a later sibling may
    ///     use them again, and one in the loop's body hides them.
    /// </summary>
    [Fact]
    public void ALoopsPatternNamesEndWithTheLoop() {
        const string source = """
            module M
            fn f(_ pairs: (Int, Int)[:]) -> Int {
                var total = 0
                for (a, b) in pairs {
                    total += a + b
                }
                for x in [1] {
                    let a = x
                    total += a
                }
                if total > 0 {
                    for (b, _) in pairs {
                        total += b
                    }
                }
                for (k, v) in pairs {
                    if k > 0 {
                        let v = k
                        total += v
                    }
                }
                return total
            }
            """;
        var found = Messages(source, ErrorCode.LNT_ShadowedLocal);
        Assert.StartsWith("'v' hides the local of that name declared on line 16", Assert.Single(found), StringComparison.Ordinal);
    }

    [Fact]
    public void AssigningAPlaceItsOwnValue() {
        const string source = """
            module M
            struct Counter {
                var count: Int
                mutating fn reset(_ count: Int) {
                    self.count = self.count
                    self.count = count
                }
            }
            fn f(_ n: Int) -> Int {
                var x = n
                x = x
                x = n
                return x
            }
            """;
        var found = Lint(source).Where(static d => d.Code == ErrorCode.LNT_SelfAssignment).ToList();
        Assert.Equal(["'self.count'", "'x'"], found.Select(static d => d.Message[..d.Message.IndexOf(" is", StringComparison.Ordinal)]));

        // The fix takes the line away.
        var fixedSource = Fixed(source);
        Assert.DoesNotContain("self.count = self.count", fixedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("x = x\n", fixedSource, StringComparison.Ordinal);
        Assert.Contains("        self.count = count\n", fixedSource, StringComparison.Ordinal);
    }

    [Fact]
    public void PrivateFunctionsAndTypesNothingUses() {
        const string source = """
            module M
            private fn helper() -> Int { return 1 }
            private fn unused() -> Int { return 2 }
            private fn recursive(_ n: Int) -> Int { return n == 0 ? 0 : recursive(n - 1) }
            private struct Hidden {
                var x: Int
            }
            private struct Shown {
                var x: Int
            }
            public struct Box {
                private fn twice() -> Int { return 2 }
                private fn spare() -> Int { return 3 }
                public fn value() -> Int { return twice() }
            }
            public fn run() -> Int {
                let s = Shown(x: 1)
                return helper() + s.x
            }
            """;
        var found = Messages(source, ErrorCode.LNT_UnusedPrivate);
        Assert.Equal(
            ["the private function 'unused' is never used [unused_private]",
                "the private function 'recursive' is never used [unused_private]",
                "the private type 'Hidden' is never used [unused_private]",
                "the private function 'spare' is never used [unused_private]"],
            found);
    }

    [Fact]
    public void APrivateFunctionUsedFromAnotherFileIsUsed() {
        var a = SyntaxTree.Parse(new SourceText("module M\npublic struct S {\n    private fn helper() -> Int { return 1 }\n}\n", "a.sb"));
        var b = SyntaxTree.Parse(new SourceText("module M\nextension S {\n    public fn run() -> Int { return helper() }\n}\n", "b.sb"));
        var compilation = Compilation.Create([a, b]);
        Assert.DoesNotContain(compilation.GetAllDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(Lints.Run(compilation, LintConfiguration.Default), static d => d.Code == ErrorCode.LNT_UnusedPrivate);
    }

    [Fact]
    public void ArithmeticThatTrapsWheneverItRuns() {
        const string source = """
            module M
            fn f(_ n: Int) -> Int {
                let b = n / 0
                let c = n % (2 - 2)
                let d = 9223372036854775807 + 1
                let fine = n / 2 + (3 * 4)
                return b + c + d + fine
            }
            """;
        var found = Messages(source, ErrorCode.LNT_ConstantArithmetic);
        Assert.Equal(3, found.Count);
        Assert.Contains("'n / 0' divides by zero", found[0], StringComparison.Ordinal);
        Assert.Contains("'n % (2 - 2)' divides by zero", found[1], StringComparison.Ordinal);
        Assert.Contains("is 9223372036854775808, which does not fit in 'Int'", found[2], StringComparison.Ordinal);
    }

    [Fact]
    public void TheFixesOfTheOlderLints() {
        const string source = """
            module M
            fn area(width: Int, _ height: Int) -> Int {
                let perimeter = 2
                var unchanged = 3
                twice(unchanged)
                return 4
            }
            fn twice(_ n: Int) -> Int { return n * 2 }
            """;
        var fixedSource = Fixed(source);
        Assert.Contains("fn area(width _width: Int, _ _height: Int)", fixedSource, StringComparison.Ordinal);
        Assert.Contains("let _perimeter = 2", fixedSource, StringComparison.Ordinal);
        Assert.Contains("let unchanged = 3", fixedSource, StringComparison.Ordinal);
        Assert.Contains("_ = twice(unchanged)", fixedSource, StringComparison.Ordinal);

        // Fixed, the file lints clean.
        Assert.Empty(Lint(fixedSource));
    }

    [Fact]
    public void AFixDoesNotMakeDiagnosticsUnequal() {
        var plain = Diagnostic.Warning(ErrorCode.LNT_UnusedLocal, new TextSpan(1, 2), "m");
        var withFix = plain with { Fixes = [LintContext.Fix("f", TextChange.Insert(1, "_"))] };
        Assert.Equal(plain, withFix);
        Assert.Equal(plain.GetHashCode(), withFix.GetHashCode());
    }
}
