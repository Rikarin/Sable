namespace Sable.Syntax.Tests;

/// <summary>
///     <see cref="SyntaxDump" />: the text the compiler written in Sable is
///     held to (#496). What it writes is a format both compilers keep, so
///     these pin it down.
/// </summary>
public sealed class SyntaxDumpTests {
    [Fact]
    public void ANodeIsItsKindAndFullSpanAndItsSlotsFollowIndented() {
        var dump = SyntaxDump.Of(SyntaxTree.Parse("let x = 1\n"));
        Assert.Equal(
            """
            CompilationUnit 0..10
              -
              List 0..0
              List 0..10
                FieldDeclaration 0..10
            """,
            string.Join("\n", dump.Split('\n').Take(5)));
        Assert.Contains("""IdentifierToken 4..5 "x" trailing=[WhitespaceTrivia 5..6 " "]""", dump);
        Assert.Contains("""IntegerLiteralToken 8..9 "1" terminates value=integer 1 trailing=[NewLineTrivia 9..10 "\n"]""", dump);
    }

    [Fact]
    public void OffsetsAreUtf8Bytes() {
        // 'é' is one UTF-16 unit and two UTF-8 bytes; '𝔸' two units and four bytes.
        var dump = SyntaxDump.Of(SyntaxTree.Parse("let é = \"𝔸\"\n"));
        Assert.Contains("""IdentifierToken 4..6 "é" """, dump);
        Assert.Contains("""StringLiteralToken 9..15 "\"𝔸\"" terminates value="𝔸" """, dump);
    }

    [Fact]
    public void AFloatingPointValueIsItsBits() {
        var dump = SyntaxDump.Of(SyntaxTree.Parse("let x = 1.5\n"));
        Assert.Contains("value=double 0x3ff8000000000000", dump);
    }

    [Fact]
    public void AnInterpolatedStringIsANodeOfItsPieces() {
        var dump = SyntaxDump.Of(SyntaxTree.Parse("let s = \"a\\(b)c\"\n"));
        Assert.Contains("InterpolatedStringExpression 8..17", dump);
        Assert.Contains("InterpolatedStringStartToken 8..9 \"\\\"\"\n", dump);
    }

    [Fact]
    public void TokensAreTheLexersALineEachThenItsDiagnostics() {
        var dump = SyntaxDump.Tokens(new SourceText("let x = >>\"a\n"), ParseOptions.Default);
        var lines = dump.TrimEnd('\n').Split('\n');
        Assert.Equal("""LetKeyword 0..3 "let" trailing=[WhitespaceTrivia 3..4 " "]""", lines[0]);
        // '>>' is one token until the parser splits it.
        Assert.Equal("""GreaterGreaterToken 8..10 ">>" """.TrimEnd(), lines[3]);
        Assert.StartsWith("StringLiteralToken 10..", lines[4]);
        Assert.Matches("""^error S\d{4} 10\.\.\d+ ".+"$""", lines[^1]);
    }

    [Fact]
    public void ControlCharactersAreEscaped() {
        var builder = new System.Text.StringBuilder();
        SyntaxDump.Quote(builder, "a\tb\u0001\"\\");
        Assert.Equal("\"a\\tb\\u{1}\\\"\\\\\"", builder.ToString());
    }

    [Fact]
    public void DiagnosticsFollowTheTreeOnALineEach() {
        var dump = SyntaxDump.Of(SyntaxTree.Parse("let = 1\n"));
        var last = dump.TrimEnd('\n').Split('\n')[^1];
        Assert.StartsWith("error S", last);
        Assert.Matches("""^error S\d{4} \d+\.\.\d+ ".+"$""", last);
    }

    [Fact]
    public void ARelatedPlaceInAnotherFileIsInThatFilesBytes() {
        // 'é' is one UTF-16 unit and two UTF-8 bytes, so 'b' is at 9 in the
        // other file's units and 10 in its bytes; the main file is ASCII.
        var main = SyntaxTree.Parse("let a = 1\n");
        var other = SyntaxTree.Parse("// é\nlet b = 2\n");
        var anchor = other.Root.DescendantNodes().First(static n => n.Span.Start == 9);
        var diagnostic = new Diagnostic(ErrorCode.ERR_DuplicateDeclaration, DiagnosticSeverity.Error, new TextSpan(4, 1), "m")
            .WithRelated(new DiagnosticLocation(anchor, new TextSpan(9, 1), "there"));

        Assert.Equal($"error {diagnostic.Id} 4..5 \"m\"\n  related 10..11 \"there\"",
            SyntaxDump.Diagnostic(diagnostic, main.Text.Text, root => ReferenceEquals(root, other.Root) ? other.Text.Text : null));
        // Without the other file's text, the place is read as the main file's.
        Assert.Contains("related 9..10", SyntaxDump.Diagnostic(diagnostic, main.Text.Text));
    }

    [Fact]
    public void AMissingTokenSaysSo() {
        var dump = SyntaxDump.Of(SyntaxTree.Parse("let = 1\n"));
        Assert.Contains("IdentifierToken 4..4 \"\" missing", dump);
    }
}
