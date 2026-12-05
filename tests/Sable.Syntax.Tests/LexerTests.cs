using System.Text;

namespace Sable.Syntax.Tests;

public sealed class LexerTests {
    // ---- Identifiers and keywords -----------------------------------------

    [Theory]
    [InlineData("foo")]
    [InlineData("_private")]
    [InlineData("camelCase42")]
    [InlineData("ünïcödé")]
    [InlineData("日本語")]
    public void LexesIdentifiers(string text) {
        var token = TestHelpers.LexSingle(text);
        Assert.Equal(SyntaxKind.IdentifierToken, token.Kind);
        Assert.Equal(text, token.Text);
    }

    [Theory]
    [InlineData("fn", SyntaxKind.FnKeyword)]
    [InlineData("let", SyntaxKind.LetKeyword)]
    [InlineData("var", SyntaxKind.VarKeyword)]
    [InlineData("class", SyntaxKind.ClassKeyword)]
    [InlineData("struct", SyntaxKind.StructKeyword)]
    [InlineData("protocol", SyntaxKind.ProtocolKeyword)]
    [InlineData("union", SyntaxKind.UnionKeyword)]
    [InlineData("region", SyntaxKind.RegionKeyword)]
    [InlineData("some", SyntaxKind.SomeKeyword)]
    [InlineData("any", SyntaxKind.AnyKeyword)]
    [InlineData("inout", SyntaxKind.InoutKeyword)]
    [InlineData("consuming", SyntaxKind.ConsumingKeyword)]
    [InlineData("borrowing", SyntaxKind.BorrowingKeyword)]
    [InlineData("self", SyntaxKind.SelfKeyword)]
    [InlineData("Self", SyntaxKind.CapitalSelfKeyword)]
    [InlineData("none", SyntaxKind.NoneKeyword)]
    [InlineData("get", SyntaxKind.GetKeyword)]
    [InlineData("willSet", SyntaxKind.WillSetKeyword)]
    [InlineData("associatedtype", SyntaxKind.AssociatedtypeKeyword)]
    public void LexesKeywords(string text, SyntaxKind expected) {
        var token = TestHelpers.LexSingle(text);
        Assert.Equal(expected, token.Kind);
    }

    [Fact]
    public void BareUnderscoreIsTheWildcardTokenNotAnIdentifier() {
        Assert.Equal(SyntaxKind.UnderscoreToken, TestHelpers.LexSingle("_").Kind);
        Assert.Equal(SyntaxKind.IdentifierToken, TestHelpers.LexSingle("_x").Kind);
        Assert.Equal(SyntaxKind.IdentifierToken, TestHelpers.LexSingle("__").Kind);
    }

    [Fact]
    public void SelfAndCapitalSelfAreDistinct() {
        var kinds = TestHelpers.Kinds("self Self");
        Assert.Equal([SyntaxKind.SelfKeyword, SyntaxKind.CapitalSelfKeyword], kinds);
    }

    [Fact]
    public void ContextualKeywordsAreClassifiedSeparately() {
        Assert.True(SyntaxFacts.IsReservedKeyword(SyntaxKind.FnKeyword));
        Assert.False(SyntaxFacts.IsContextualKeyword(SyntaxKind.FnKeyword));
        Assert.True(SyntaxFacts.IsContextualKeyword(SyntaxKind.GetKeyword));
        Assert.False(SyntaxFacts.IsReservedKeyword(SyntaxKind.GetKeyword));
    }

    [Fact]
    public void BooleanKeywordsCarryTheirValue() {
        Assert.Equal(true, TestHelpers.LexSingle("true").Value);
        Assert.Equal(false, TestHelpers.LexSingle("false").Value);
    }

    [Fact]
    public void EscapedIdentifierIsAnIdentifier() {
        var token = TestHelpers.LexSingle("`class`");
        Assert.Equal(SyntaxKind.IdentifierToken, token.Kind);
        Assert.Equal("`class`", token.Text);
        Assert.Equal("class", token.Value);
    }

    [Fact]
    public void FutureReservedWordWarns() {
        var (_, diagnostics) = TestHelpers.LexWithDiagnostics("let trait = 1");
        Assert.Contains(diagnostics, static d => d.Severity == DiagnosticSeverity.Warning);
    }

    // ---- Punctuation and operators ----------------------------------------

    [Theory]
    [InlineData("+", SyntaxKind.PlusToken)]
    [InlineData("-", SyntaxKind.MinusToken)]
    [InlineData("->", SyntaxKind.ArrowToken)]
    [InlineData("=>", SyntaxKind.FatArrowToken)]
    [InlineData("=", SyntaxKind.EqualsToken)]
    [InlineData("==", SyntaxKind.EqualsEqualsToken)]
    [InlineData("===", SyntaxKind.EqualsEqualsEqualsToken)]
    [InlineData("!=", SyntaxKind.BangEqualsToken)]
    [InlineData("!==", SyntaxKind.BangEqualsEqualsToken)]
    [InlineData("<", SyntaxKind.LessToken)]
    [InlineData("<=", SyntaxKind.LessEqualsToken)]
    [InlineData("<<", SyntaxKind.LessLessToken)]
    [InlineData("<<=", SyntaxKind.LessLessEqualsToken)]
    [InlineData(">>", SyntaxKind.GreaterGreaterToken)]
    [InlineData(">>=", SyntaxKind.GreaterGreaterEqualsToken)]
    [InlineData("??", SyntaxKind.QuestionQuestionToken)]
    [InlineData("??=", SyntaxKind.QuestionQuestionEqualsToken)]
    [InlineData("&+", SyntaxKind.AmpersandPlusToken)]
    [InlineData("&-", SyntaxKind.AmpersandMinusToken)]
    [InlineData("&*", SyntaxKind.AmpersandStarToken)]
    [InlineData("&+=", SyntaxKind.AmpersandPlusEqualsToken)]
    [InlineData("&-=", SyntaxKind.AmpersandMinusEqualsToken)]
    [InlineData("&*=", SyntaxKind.AmpersandStarEqualsToken)]
    [InlineData("?.", SyntaxKind.QuestionDotToken)]
    [InlineData("?", SyntaxKind.QuestionToken)]
    [InlineData("..", SyntaxKind.DotDotToken)]
    [InlineData("..<", SyntaxKind.DotDotLessToken)]
    [InlineData("...", SyntaxKind.DotDotDotToken)]
    [InlineData(".", SyntaxKind.DotToken)]
    [InlineData("&&", SyntaxKind.AmpersandAmpersandToken)]
    [InlineData("&", SyntaxKind.AmpersandToken)]
    [InlineData("||", SyntaxKind.PipePipeToken)]
    [InlineData("@", SyntaxKind.AtToken)]
    [InlineData("#", SyntaxKind.HashToken)]
    [InlineData("~", SyntaxKind.TildeToken)]
    [InlineData("$", SyntaxKind.DollarToken)]
    public void LexesOperatorsWithLongestMatch(string text, SyntaxKind expected) {
        var token = TestHelpers.LexSingle(text);
        Assert.Equal(expected, token.Kind);
        Assert.Equal(text, token.Text);
    }

    [Fact]
    public void RangeOperatorsDoNotStealDigits() {
        // '1..<5' must not lex '1.' as a float.
        Assert.Equal(
            [SyntaxKind.IntegerLiteralToken, SyntaxKind.DotDotLessToken, SyntaxKind.IntegerLiteralToken],
            TestHelpers.Kinds("1..<5")
        );

        Assert.Equal(
            [SyntaxKind.IntegerLiteralToken, SyntaxKind.DotDotDotToken, SyntaxKind.IntegerLiteralToken],
            TestHelpers.Kinds("1...5")
        );
    }

    [Fact]
    public void TupleMemberAccessLexesAsDotThenInteger() {
        Assert.Equal(
            [SyntaxKind.IdentifierToken, SyntaxKind.DotToken, SyntaxKind.IntegerLiteralToken],
            TestHelpers.Kinds("pair.0")
        );
    }

    [Fact]
    public void EveryFixedTextTokenRoundTripsThroughSyntaxFacts() {
        foreach (SyntaxKind kind in Enum.GetValues<SyntaxKind>()) {
            var text = SyntaxFacts.GetText(kind);
            if (text is null) {
                continue;
            }

            var token = TestHelpers.LexSingle(text);
            Assert.True(
                token.Kind == kind,
                $"'{text}' lexed as {token.Kind} but SyntaxFacts.GetText says {kind}"
            );
        }
    }

    // ---- Trivia -----------------------------------------------------------

    [Fact]
    public void LeadingAndTrailingTriviaAttachAsRoslynDoes() {
        var tokens = TestHelpers.Lex("  let  \n  x");

        var let = tokens[0];
        Assert.Equal(SyntaxKind.LetKeyword, let.Kind);
        Assert.Equal(SyntaxKind.WhitespaceTrivia, Assert.Single(let.LeadingTrivia).Kind);

        // Trailing trivia ends at (and includes) the first line break.
        Assert.Equal(
            [SyntaxKind.WhitespaceTrivia, SyntaxKind.NewLineTrivia],
            let.TrailingTrivia.Select(static t => t.Kind)
        );

        var x = tokens[1];
        Assert.Equal(SyntaxKind.WhitespaceTrivia, Assert.Single(x.LeadingTrivia).Kind);
    }

    [Theory]
    [InlineData("// line", SyntaxKind.LineCommentTrivia)]
    [InlineData("/// doc", SyntaxKind.DocCommentTrivia)]
    [InlineData("//// not doc", SyntaxKind.LineCommentTrivia)]
    [InlineData("//! module doc", SyntaxKind.ModuleDocCommentTrivia)]
    [InlineData("/* block */", SyntaxKind.BlockCommentTrivia)]
    [InlineData("/** block doc */", SyntaxKind.DocCommentTrivia)]
    [InlineData("/**/", SyntaxKind.BlockCommentTrivia)]
    public void ClassifiesComments(string comment, SyntaxKind expected) {
        var tokens = TestHelpers.LexAll(comment + "\nx");
        var trivia = tokens[0].LeadingTrivia;
        Assert.Equal(expected, trivia[0].Kind);
    }

    [Fact]
    public void BlockCommentsNest() {
        var tokens = TestHelpers.LexAll("/* a /* b */ c */ x");
        var trivia = Assert.Single(tokens[0].LeadingTrivia, static t => t.IsComment);
        Assert.Equal("/* a /* b */ c */", trivia.Text);
        Assert.Equal(SyntaxKind.IdentifierToken, tokens[0].Kind);
    }

    [Fact]
    public void ShebangIsTriviaOnlyOnTheFirstLine() {
        var first = TestHelpers.LexAll("#!/usr/bin/env sable\nfn main() { }");
        Assert.Equal(SyntaxKind.ShebangTrivia, first[0].LeadingTrivia[0].Kind);

        // Not on line 1: '#' is an ordinary token.
        var later = TestHelpers.Lex("x\n#!foo");
        Assert.Contains(later, static t => t.Kind == SyntaxKind.HashToken);
    }

    [Theory]
    [InlineData("a\nb")]
    [InlineData("a\r\nb")]
    [InlineData("a\rb")]
    public void RecognisesAllLineTerminators(string source) {
        var tokens = TestHelpers.Lex(source);
        Assert.Equal(2, tokens.Length);
        Assert.Contains(tokens[0].TrailingTrivia, static t => t.Kind == SyntaxKind.NewLineTrivia);
    }

    // ---- Spans ------------------------------------------------------------

    [Fact]
    public void SpanCoversTokenTextAndFullSpanCoversTrivia() {
        var tokens = TestHelpers.Lex("  abc  ");
        var token = tokens[0];
        Assert.Equal(new(2, 3), token.Span);
        Assert.Equal(new(0, 7), token.FullSpan);
    }

    [Fact]
    public void EndOfFileTokenIsAlwaysLastAndEmpty() {
        var tokens = TestHelpers.LexAll("let x = 1\n");
        var eof = tokens[^1];
        Assert.Equal(SyntaxKind.EndOfFile, eof.Kind);
        Assert.Equal(string.Empty, eof.Text);
        Assert.Equal(0, eof.Width);
    }

    [Fact]
    public void ByteOrderMarkIsRejected() {
        var (_, diagnostics) = TestHelpers.LexWithDiagnostics("\uFEFFlet x = 1");
        Assert.Contains(diagnostics, static d => d.Code == ErrorCode.ERR_ByteOrderMarkNotAllowed);
    }

    /// <summary>
    ///     Found by the round-trip corpus (S0018's page): the mark was stepped
    ///     over, not kept, so the tree of a file with one gave back the file
    ///     without it.
    /// </summary>
    [Fact]
    public void AByteOrderMarkIsKeptInTheTree() {
        const string text = "\uFEFFmodule M\n\nfn one() -> Int { return 1 }\n";
        var tree = SyntaxTree.Parse(new SourceText(text));
        Assert.Equal(text, tree.ToFullString());
        Assert.Single(tree.Diagnostics, static d => d.Code == ErrorCode.ERR_ByteOrderMarkNotAllowed);
        Assert.Equal(SyntaxKind.SkippedTokensTrivia, tree.Root.GetFirstToken().LeadingTrivia[0].Kind);
    }

    [Fact]
    public void UnexpectedCharacterProducesBadTokenAndDiagnostic() {
        var (tokens, diagnostics) = TestHelpers.LexWithDiagnostics("let x = §");
        Assert.Contains(tokens, static t => t.Kind == SyntaxKind.BadToken);
        Assert.Contains(diagnostics, static d => d.Code == ErrorCode.ERR_UnexpectedCharacter);
    }

    // ---- Identifiers are UAX #31 (spec/lexical.md §3) -----------------------

    [Theory]
    [InlineData("café")] // e + COMBINING ACUTE ACCENT
    [InlineData("x̣̃")] // two combining marks
    [InlineData("\U0001D465")] // MATHEMATICAL ITALIC SMALL X, outside the BMP
    [InlineData("a\U0001D7D9")] // MATHEMATICAL DOUBLE-STRUCK DIGIT ONE continues
    [InlineData("\U00020000\U0002A6D6")] // CJK ideographs in plane 2
    [InlineData("क्ष")] // Devanagari, with a virama
    [InlineData("a‿⁀b")] // connector punctuation continues
    [InlineData("x·y")] // MIDDLE DOT is Other_ID_Continue
    [InlineData("℘")] // SCRIPT CAPITAL P is Other_ID_Start
    [InlineData("Ⅰ")] // ROMAN NUMERAL ONE is a letter number
    public void LexesUax31Identifiers(string text) {
        var (tokens, diagnostics) = TestHelpers.LexWithDiagnostics(text);
        Assert.Empty(diagnostics);
        var token = Assert.Single(tokens, static t => t.Kind != SyntaxKind.EndOfFile);
        Assert.Equal(SyntaxKind.IdentifierToken, token.Kind);
        Assert.Equal(text, token.Text);
    }

    [Fact]
    public void ADecomposedIdentifierCarriesItsNfcName() {
        var decomposed = TestHelpers.LexSingle("café");
        var precomposed = TestHelpers.LexSingle("café");

        Assert.Equal("café", decomposed.Text);
        Assert.Equal("café", decomposed.Value);
        Assert.Null(precomposed.Value);
        Assert.Equal(precomposed.Text, decomposed.Value);
    }

    [Theory]
    [InlineData("́x")] // a combining mark cannot begin a name
    [InlineData("٣")] // ARABIC-INDIC DIGIT THREE cannot begin one either
    [InlineData("ⸯ")] // VERTICAL TILDE is a letter, but Pattern_Syntax
    [InlineData("ͺ")] // GREEK YPOGEGRAMMENI: its NFKC form begins with a space
    [InlineData("ﱞ")] // an Arabic ligature whose NFKC form begins with a space
    public void RejectsWhatCannotBeginAnIdentifier(string text) {
        var (tokens, diagnostics) = TestHelpers.LexWithDiagnostics(text);
        Assert.Contains(diagnostics, static d => d.Code == ErrorCode.ERR_UnexpectedCharacter);
        Assert.Equal(SyntaxKind.BadToken, tokens[0].Kind);
    }

    [Theory]
    [InlineData("aͺb")]
    [InlineData("aﹰb")]
    [InlineData("a\U0001F600b")]
    public void StopsAnIdentifierAtWhatCannotContinueIt(string text) {
        var (tokens, diagnostics) = TestHelpers.LexWithDiagnostics(text);
        Assert.Single(diagnostics, static d => d.Code == ErrorCode.ERR_UnexpectedCharacter);
        Assert.Equal(
            [SyntaxKind.IdentifierToken, SyntaxKind.BadToken, SyntaxKind.IdentifierToken, SyntaxKind.EndOfFile],
            tokens.Select(static t => t.Kind)
        );
        Assert.Equal("a", tokens[0].Text);
    }

    [Fact]
    public void AnUnexpectedCharacterOutsideTheBmpIsReportedOnce() {
        var (tokens, diagnostics) = TestHelpers.LexWithDiagnostics("let x = \U0001F600");
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(ErrorCode.ERR_UnexpectedCharacter, diagnostic.Code);
        Assert.Equal("unexpected character '\U0001F600' (U+1F600)", diagnostic.Message);
        Assert.Equal(new TextSpan(8, 2), diagnostic.Span);
        Assert.Single(tokens, static t => t.Kind == SyntaxKind.BadToken);
    }

    [Fact]
    public void AnUnpairedSurrogateIsReportedByItsCodeUnit() {
        var (_, diagnostics) = TestHelpers.LexWithDiagnostics("let x = \uD835");
        Assert.Equal("unexpected unpaired surrogate U+D835", Assert.Single(diagnostics).Message);
    }

    [Fact]
    public void AnInvisibleUnexpectedCharacterIsNamedByCodePoint() {
        var (_, diagnostics) = TestHelpers.LexWithDiagnostics("let x​ = 1");
        Assert.Equal("unexpected character U+200B", Assert.Single(diagnostics).Message);
    }

    [Fact]
    public void DiagnosticFormatsWithCaret() {
        var source = new SourceText("let x = §\n", "test.sb");
        Lexer.Tokenize(source, out var diagnostics);
        var formatted = diagnostics[0].Format(source);
        Assert.Contains("S0001", formatted, StringComparison.Ordinal);
        Assert.Contains("test.sb:1:9", formatted, StringComparison.Ordinal);
        Assert.Contains("^", formatted, StringComparison.Ordinal);
    }

    // ---- A realistic declaration ------------------------------------------

    [Fact]
    public void LexesARepresentativeDeclaration() {
        const string source = "public fn add(_ a: Int, b: Int = 0) throws(MathError) -> Int => a + b";
        var kinds = TestHelpers.Kinds(source);

        Assert.Equal(
            [
                SyntaxKind.PublicKeyword, SyntaxKind.FnKeyword, SyntaxKind.IdentifierToken,
                SyntaxKind.OpenParenToken,
                SyntaxKind.UnderscoreToken, SyntaxKind.IdentifierToken, SyntaxKind.ColonToken,
                SyntaxKind.IdentifierToken, SyntaxKind.CommaToken,
                SyntaxKind.IdentifierToken, SyntaxKind.ColonToken, SyntaxKind.IdentifierToken,
                SyntaxKind.EqualsToken, SyntaxKind.IntegerLiteralToken,
                SyntaxKind.CloseParenToken,
                SyntaxKind.ThrowsKeyword, SyntaxKind.OpenParenToken, SyntaxKind.IdentifierToken,
                SyntaxKind.CloseParenToken,
                SyntaxKind.ArrowToken, SyntaxKind.IdentifierToken,
                SyntaxKind.FatArrowToken,
                SyntaxKind.IdentifierToken, SyntaxKind.PlusToken, SyntaxKind.IdentifierToken
            ],
            kinds
        );
    }

    [Fact]
    public void LexesRelativeReferenceType() {
        Assert.Equal(
            [
                SyntaxKind.IdentifierToken, SyntaxKind.AmpersandToken, SyntaxKind.LessToken,
                SyntaxKind.IdentifierToken, SyntaxKind.InKeyword, SyntaxKind.IdentifierToken,
                SyntaxKind.GreaterToken, SyntaxKind.QuestionToken
            ],
            TestHelpers.Kinds("Order&<u32 in pool>?")
        );
    }

    [Fact]
    public void LexesGrowOnlyArraySuffix() {
        Assert.Equal(
            [
                SyntaxKind.IdentifierToken, SyntaxKind.OpenBracketToken, SyntaxKind.GreaterToken,
                SyntaxKind.DotDotToken, SyntaxKind.CloseBracketToken
            ],
            TestHelpers.Kinds("Line[>..]")
        );
    }

    [Fact]
    public void LexesVariantSizedUnionHeader() {
        Assert.Equal(
            [
                SyntaxKind.UnionKeyword, SyntaxKind.IdentifierToken, SyntaxKind.DotDotToken,
                SyntaxKind.OpenBraceToken, SyntaxKind.CloseBraceToken
            ],
            TestHelpers.Kinds("union Node.. { }")
        );
    }

    [Fact]
    public void LexesLargeInputWithoutQuadraticBlowup() {
        var builder = new StringBuilder();
        for (var i = 0; i < 20_000; i++) {
            builder.Append("let x").Append(i).Append(" = ").Append(i).Append(" + 1\n");
        }

        var source = new SourceText(builder.ToString());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var tokens = Lexer.Tokenize(source, out var diagnostics);
        watch.Stop();

        Assert.Empty(diagnostics);
        Assert.True(tokens.Length > 100_000);
        Assert.True(
            watch.ElapsedMilliseconds < 3000,
            $"lexing 20k lines took {watch.ElapsedMilliseconds} ms"
        );
    }
}
