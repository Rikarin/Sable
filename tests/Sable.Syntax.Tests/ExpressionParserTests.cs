namespace Sable.Syntax.Tests;

public sealed class ExpressionParserTests {
    static string Parse(string source) {
        var tree = SyntaxTree.ParseExpression(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(source, tree.ToFullString());
        return TreeDump.Dump(tree);
    }

    // ---- Precedence, per spec/SYNTAX.md §16 -------------------------------

    [Theory]
    [InlineData("1 + 2 * 3", "(Binary (Literal 1) + (Binary (Literal 2) * (Literal 3)))")]
    [InlineData("1 * 2 + 3", "(Binary (Binary (Literal 1) * (Literal 2)) + (Literal 3))")]
    [InlineData("1 - 2 - 3", "(Binary (Binary (Literal 1) - (Literal 2)) - (Literal 3))")]
    [InlineData("a << 1 + 2", "(Binary (IdentifierName a) << (Binary (Literal 1) + (Literal 2)))")]
    [InlineData("a < b == c", "(Binary (Binary (IdentifierName a) < (IdentifierName b)) == (IdentifierName c))")]
    [InlineData("a & b == c", "(Binary (IdentifierName a) & (Binary (IdentifierName b) == (IdentifierName c)))")]
    [InlineData("a | b ^ c", "(Binary (IdentifierName a) | (Binary (IdentifierName b) ^ (IdentifierName c)))")]
    [InlineData("a && b | c", "(Binary (IdentifierName a) && (Binary (IdentifierName b) | (IdentifierName c)))")]
    [InlineData("a || b && c", "(Binary (IdentifierName a) || (Binary (IdentifierName b) && (IdentifierName c)))")]
    [InlineData("a &+ b &* c", "(Binary (IdentifierName a) &+ (Binary (IdentifierName b) &* (IdentifierName c)))")]
    [InlineData("a &- b + c", "(Binary (Binary (IdentifierName a) &- (IdentifierName b)) + (IdentifierName c))")]
    [InlineData("a & -b", "(Binary (IdentifierName a) & (PrefixUnary - (IdentifierName b)))")]
    public void BindsOperatorsByPrecedence(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Fact]
    public void CoalesceIsRightAssociative() =>
        Assert.Equal(
            "(Binary (IdentifierName a) ?? (Binary (IdentifierName b) ?? (IdentifierName c)))",
            Parse("a ?? b ?? c")
        );

    [Fact]
    public void AssignmentIsRightAssociative() =>
        Assert.Equal(
            "(Assignment (IdentifierName a) = (Assignment (IdentifierName b) = (IdentifierName c)))",
            Parse("a = b = c")
        );

    [Fact]
    public void AssignmentIsLooserThanEverythingElse() =>
        Assert.Equal(
            "(Assignment (IdentifierName a) += (Binary (IdentifierName b) + (IdentifierName c)))",
            Parse("a += b + c")
        );

    [Fact]
    public void ConditionalBindsLooserThanCoalesce() =>
        Assert.Equal(
            "(Conditional (Binary (IdentifierName a) ?? (IdentifierName b)) ? (IdentifierName c) (IdentifierName d))",
            Parse("a ?? b ? c : d")
        );

    [Theory]
    [InlineData("n > 1 ? [1] : [2]")]
    [InlineData("n > 1 ? (a) : b")]
    [InlineData("flag ? [x] : []")]
    [InlineData("a.count ? (b + c) : d")]
    public void AQuestionMarkWithSpaceBeforeItIsTheConditional(string source) =>
        Assert.StartsWith("(Conditional", Parse(source));

    [Theory]
    [InlineData("a?[0]", "ElementAccess")]
    [InlineData("f?()", "Invocation")]
    [InlineData("a.items?[i] ?? 0", "ElementAccess")]
    public void AQuestionMarkAgainstWhatItChainsFromIndexesOrCalls(string source, string node) {
        var dump = Parse(source);
        Assert.DoesNotContain("Conditional", dump);
        Assert.Contains(node, dump);
    }

    [Fact]
    public void ConditionalIsRightAssociative() =>
        Assert.Equal(
            "(Conditional (IdentifierName a) ? (IdentifierName b) "
            + "(Conditional (IdentifierName c) ? (IdentifierName d) (IdentifierName e)))",
            Parse("a ? b : c ? d : e")
        );

    // ---- Unary and postfix ------------------------------------------------

    [Theory]
    [InlineData("-a * b", "(Binary (PrefixUnary - (IdentifierName a)) * (IdentifierName b))")]
    [InlineData("!a && b", "(Binary (PrefixUnary ! (IdentifierName a)) && (IdentifierName b))")]
    [InlineData("~a", "(PrefixUnary ~ (IdentifierName a))")]
    [InlineData("^1", "(PrefixUnary ^ (Literal 1))")]
    [InlineData("a ^ ^b", "(Binary (IdentifierName a) ^ (PrefixUnary ^ (IdentifierName b)))")]
    [InlineData("^n - 1", "(Binary (PrefixUnary ^ (IdentifierName n)) - (Literal 1))")]
    [InlineData("&a", "(PrefixUnary & (IdentifierName a))")]
    [InlineData("await f()", "(PrefixUnary await (Invocation (IdentifierName f) (ArgumentList)))")]
    [InlineData("move b", "(PrefixUnary move (IdentifierName b))")]
    [InlineData("--a", "(PrefixUnary - (PrefixUnary - (IdentifierName a)))")]
    public void ParsesPrefixOperators(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Fact]
    public void ForceUnwrapIsPostfix() => Assert.Equal("(PostfixUnary (IdentifierName a) !)", Parse("a!"));

    [Fact]
    public void ForceUnwrapChainsWithMemberAccess() =>
        Assert.Equal(
            "(MemberAccess (PostfixUnary (IdentifierName a) !) . (IdentifierName b))",
            Parse("a!.b")
        );

    [Fact]
    public void NotEqualsIsNotAForceUnwrap() =>
        Assert.Equal(
            "(Binary (IdentifierName a) != (IdentifierName b))",
            Parse("a != b")
        );

    // ---- Member access, calls, indexing -----------------------------------

    [Theory]
    [InlineData(
        "a.b.c",
        "(MemberAccess (MemberAccess (IdentifierName a) . (IdentifierName b)) . (IdentifierName c))"
    )]
    [InlineData(
        "a?.b",
        "(MemberAccess (IdentifierName a) ?. (IdentifierName b))"
    )]
    [InlineData(
        ".Circle",
        "(ImplicitMemberAccess . (IdentifierName Circle))"
    )]
    [InlineData(
        "a[1]",
        "(ElementAccess (IdentifierName a) (ArgumentList (Argument (Literal 1))))"
    )]
    [InlineData(
        "a?[1]",
        "(ElementAccess (IdentifierName a) ? (ArgumentList (Argument (Literal 1))))"
    )]
    [InlineData(
        "f?(x)",
        "(Invocation (IdentifierName f) ? (ArgumentList (Argument (IdentifierName x))))"
    )]
    public void ParsesPostfixChains(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Fact]
    public void ParsesLabelledAndModifiedArguments() =>
        Assert.Equal(
            "(Invocation (IdentifierName relocate) (ArgumentList "
            + "(Argument from (IdentifierName a)) "
            + "(Argument to & (IdentifierName b)) "
            + "(Argument out (IdentifierName c))))",
            Parse("relocate(from: a, to: &b, out c)")
        );

    // #448, #511: written against the 'move', a group is a call to a
    // function named so; the binder makes 'move(x)' the operator only where
    // none is in scope. Spaced, or with no parentheses, it is the operator.
    [Theory]
    [InlineData("move(x)", "(Invocation (IdentifierName move) (ArgumentList (Argument (IdentifierName x))))")]
    [InlineData("move (x)", "(PrefixUnary move (Parenthesized (IdentifierName x)))")]
    [InlineData("move x", "(PrefixUnary move (IdentifierName x))")]
    [InlineData("move(child, to: i)", "(Invocation (IdentifierName move) (ArgumentList (Argument (IdentifierName child)) (Argument to (IdentifierName i))))")]
    [InlineData("move(a, b)", "(Invocation (IdentifierName move) (ArgumentList (Argument (IdentifierName a)) (Argument (IdentifierName b))))")]
    [InlineData("move()", "(Invocation (IdentifierName move) (ArgumentList))")]
    [InlineData("f(move(a, b))", "(Invocation (IdentifierName f) (ArgumentList (Argument (Invocation (IdentifierName move) (ArgumentList (Argument (IdentifierName a)) (Argument (IdentifierName b)))))))")]
    [InlineData("move (a, b)", "(PrefixUnary move (Tuple (TupleElement (IdentifierName a)) (TupleElement (IdentifierName b))))")]
    public void MoveAgainstALabelledOrSeveralElementGroupIsACall(string source, string expected) =>
        Assert.Equal(expected, Parse(source));

    [Fact]
    public void ParsesTrailingCommaInArgumentList() =>
        Assert.Equal(
            "(Invocation (IdentifierName f) (ArgumentList (Argument (Literal 1)) (Argument (Literal 2))))",
            Parse("f(1, 2,)")
        );

    [Fact]
    public void ParsesImplicitMemberCall() =>
        Assert.Equal(
            "(Invocation (ImplicitMemberAccess . (IdentifierName Circle)) "
            + "(ArgumentList (Argument radius (Literal 1))))",
            Parse(".Circle(radius: 1)")
        );

    // ---- Casts and type tests ---------------------------------------------

    [Theory]
    [InlineData("x as Int", "(Cast (IdentifierName x) as (SimpleNameType Int))")]
    [InlineData("x as? Widget", "(Cast (IdentifierName x) as ? (SimpleNameType Widget))")]
    [InlineData("x as! Widget", "(Cast (IdentifierName x) as ! (SimpleNameType Widget))")]
    [InlineData("x unchecked as I32", "(Cast (IdentifierName x) unchecked as (SimpleNameType I32))")]
    [InlineData("x is Drawable", "(TypeTest (IdentifierName x) is (SimpleNameType Drawable))")]
    public void ParsesCastsAndTests(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Fact]
    public void CastBindsTighterThanMultiplication() =>
        Assert.Equal(
            "(Binary (Cast (IdentifierName a) as (SimpleNameType F64)) * (IdentifierName b))",
            Parse("a as F64 * b")
        );

    // ---- Ranges -----------------------------------------------------------

    [Theory]
    [InlineData("0..<10", "(Range (Literal 0) ..< (Literal 10))")]
    [InlineData("0...10", "(Range (Literal 0) ... (Literal 10))")]
    [InlineData("..<10", "(Range ..< (Literal 10))")]
    [InlineData("5...", "(Range (Literal 5) ...)")]
    [InlineData("a + 1 ..< b", "(Range (Binary (IdentifierName a) + (Literal 1)) ..< (IdentifierName b))")]
    [InlineData("1..<^1", "(Range (Literal 1) ..< (PrefixUnary ^ (Literal 1)))")]
    [InlineData("^3...", "(Range (PrefixUnary ^ (Literal 3)) ...)")]
    [InlineData("^2...^1", "(Range (PrefixUnary ^ (Literal 2)) ... (PrefixUnary ^ (Literal 1)))")]
    [InlineData("..<^n", "(Range ..< (PrefixUnary ^ (IdentifierName n)))")]
    public void ParsesRanges(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Fact]
    public void RangeIsTighterThanComparison() =>
        Assert.Equal(
            "(Binary (Range (Literal 0) ..< (Literal 5)) < (IdentifierName n))",
            Parse("0..<5 < n")
        );

    // ---- Collection and tuple literals ------------------------------------

    [Theory]
    [InlineData("[1, 2, 3]", "(Array (Literal 1) (Literal 2) (Literal 3))")]
    [InlineData("[]", "(Array)")]
    [InlineData("[:]", "(Dictionary)")]
    [InlineData("""["a": 1]""", """(Dictionary (KeyValuePair (Literal "a") (Literal 1)))""")]
    [InlineData("(1, 2)", "(Tuple (TupleElement (Literal 1)) (TupleElement (Literal 2)))")]
    [InlineData("(q: 1, r: 2)", "(Tuple (TupleElement q (Literal 1)) (TupleElement r (Literal 2)))")]
    [InlineData("(a)", "(Parenthesized (IdentifierName a))")]
    [InlineData("()", "(Tuple)")]
    public void ParsesLiteralsAndGroups(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Fact]
    public void ParenthesesOverridePrecedence() =>
        Assert.Equal(
            "(Binary (Parenthesized (Binary (Literal 1) + (Literal 2))) * (Literal 3))",
            Parse("(1 + 2) * 3")
        );

    [Fact]
    public void ParsesRecordLiteral() =>
        Assert.Equal(
            "(Record (SimpleNameType Point) (FieldInitializer x (Literal 1)) "
            + "(FieldInitializer y (Literal 2)))",
            Parse("Point { x: 1, y: 2 }")
        );

    [Fact]
    public void RecordLiteralsHaveNoFieldShorthand() {
        // 'Point { x }' would be indistinguishable from a closure returning x,
        // so a record field always carries its value. See the brace rule in
        // Parser.LooksLikeRecordLiteral.
        var tree = SyntaxTree.ParseExpression("Point { x, y }");
        Assert.True(tree.HasErrors);
        Assert.Equal("Point { x, y }", tree.ToFullString());
    }

    [Fact]
    public void ParsesQualifiedRecordLiteral() =>
        Assert.Equal(
            "(Record (QualifiedName (SimpleNameType Geo) . (SimpleNameType Point)) "
            + "(FieldInitializer x (Literal 1)))",
            Parse("Geo.Point { x: 1 }")
        );

    [Fact]
    public void AnIdentifierNotFollowedByABraceIsJustAName() => Assert.Equal("(IdentifierName Point)", Parse("Point"));

    // ---- try, generics, builtins ------------------------------------------

    [Theory]
    [InlineData("try f()", "(Try try (Invocation (IdentifierName f) (ArgumentList)))")]
    [InlineData("try? f()", "(Try try ? (Invocation (IdentifierName f) (ArgumentList)))")]
    [InlineData("try! f()", "(Try try ! (Invocation (IdentifierName f) (ArgumentList)))")]
    [InlineData("try !f()", "(Try try (PrefixUnary ! (Invocation (IdentifierName f) (ArgumentList))))")]
    public void ParsesTryForms(string source, string expected) => Assert.Equal(expected, Parse(source));

    [Fact]
    public void ParsesExplicitGenericArguments() =>
        Assert.Equal(
            "(Invocation (GenericName max (TypeArgumentList < (SimpleNameType Int) >)) "
            + "(ArgumentList (Argument (IdentifierName a)) (Argument (IdentifierName b))))",
            Parse("max<Int>(a, b)")
        );

    /// <summary>The '>' of an array kind, '[>..]', closes no type argument list.</summary>
    [Theory]
    [InlineData("Map<String, String[>..]>()")]
    [InlineData("Map<Int[..64], Int[>..<]>()")]
    public void ArrayKindsInsideTypeArgumentsStayGeneric(string source) =>
        Assert.StartsWith("(Invocation (GenericName Map (TypeArgumentList <", Parse(source), StringComparison.Ordinal);

    [Theory]
    [InlineData("Box<(Int) -> Bool>.empty")]
    [InlineData("Box<(Int, Pair<Int, String>) -> (Int) -> Bool>(f)")]
    [InlineData("Box<() -> ()>(f)")]
    public void AFunctionTypeIsATypeArgument(string source) =>
        Assert.Contains("(GenericName Box (TypeArgumentList < (FunctionType", Parse(source), StringComparison.Ordinal);

    /// <summary>A tuple is one too, and a block after the list is the call's closure (#333).</summary>
    [Theory]
    [InlineData("f(Gen<(Int, Int)>(g))", "(GenericName Gen (TypeArgumentList < (TupleType")]
    [InlineData("Gen<(a: A, b: B)>()", "(GenericName Gen (TypeArgumentList < (TupleType")]
    [InlineData("Gen<Map<A, (B, C)>>.empty", "(GenericName Gen (TypeArgumentList < (SimpleNameType Map (TypeArgumentList <")]
    [InlineData("Gen<((Int) -> Bool)?>()", "(GenericName Gen (TypeArgumentList < (OptionalType")]
    [InlineData("Gen<(Buf<Int, 4>, Int)>()", "(GenericName Gen (TypeArgumentList < (TupleType")]
    [InlineData("Gen<(any Error)?>()", "(GenericName Gen (TypeArgumentList < (OptionalType")]
    [InlineData("Gen<((A, B)) -> C>()", "(GenericName Gen (TypeArgumentList < (FunctionType")]
    [InlineData("Gen<Int> { 3 }", "(Invocation (GenericName Gen (TypeArgumentList < (SimpleNameType Int) >)) (BraceClosure")]
    [InlineData("f(Gen<Int> { 3 }, 4)", "(Invocation (GenericName Gen (TypeArgumentList < (SimpleNameType Int) >)) (BraceClosure")]
    public void ATupleIsATypeArgumentAndAClosureMayFollow(string source, string expected) =>
        Assert.Contains(expected, Parse(source), StringComparison.Ordinal);

    [Theory]
    [InlineData("f { (p: RawPtr<U64[16]>) in p }")]
    [InlineData("f { (p: U8[..4], q: Buf<Int, 4>) -> U8[2] in p }")]
    public void AClosuresParameterMayBeOfALength(string source) =>
        Assert.Contains("(ClosureHeader", Parse(source), StringComparison.Ordinal);

    /// <summary>'??', '..&lt;' and 'async' may be in a closure parameter's type (#547).</summary>
    [Theory]
    [InlineData("{ (x: Int??) -> Int in\n    x ?? 0 ?? 0\n}")]
    [InlineData("{ (xs: Int[>..<]) -> Int in xs.count }")]
    [InlineData("{ (g: async (Int) -> Int) -> Int in 1 }")]
    public void AClosuresParameterTypeMayHoldMoreOperators(string source) =>
        Assert.Contains("(ClosureHeader", Parse(source), StringComparison.Ordinal);

    [Theory]
    [InlineData("{ a ?? b }")]
    [InlineData("{ for x in xs { } }")]
    [InlineData("{ a..<b }")]
    public void AClosureBodyWithTheseOperatorsHasNoHeader(string source) =>
        Assert.DoesNotContain("(ClosureHeader", Parse(source), StringComparison.Ordinal);

    /// <summary>'Int??' and a throwing or async function type are type arguments (#546).</summary>
    [Theory]
    [InlineData("f<Int??>(none)", "(GenericName f (TypeArgumentList < (OptionalType (OptionalType")]
    [InlineData("Gen<Int??, String?>()", "(GenericName Gen (TypeArgumentList < (OptionalType (OptionalType")]
    [InlineData("make<(Int) throws -> Int>(h)", "(GenericName make (TypeArgumentList < (FunctionType")]
    [InlineData("make<(Int) rethrows -> Int>(h)", "(GenericName make (TypeArgumentList < (FunctionType")]
    [InlineData("make<(Int) throws(E) -> Int>(h)", "(GenericName make (TypeArgumentList < (FunctionType")]
    [InlineData("Box<async (Int) -> Int>(v: 1)", "(GenericName Box (TypeArgumentList < (FunctionType")]
    [InlineData("Box<(async (Int) throws -> Int)?>()", "(GenericName Box (TypeArgumentList < (OptionalType")]
    public void ThrowingAndDoublyOptionalTypesAreTypeArguments(string source, string expected) =>
        Assert.Contains(expected, Parse(source), StringComparison.Ordinal);

    [Theory]
    [InlineData("a < b ?? c > (d)")]
    [InlineData("f(a < b ?? c, d > (e))")]
    [InlineData("a < b??c > (d)")]
    public void ACoalescingAfterLessThanIsAnOperand(string source) =>
        Assert.DoesNotContain("TypeArgumentList", Parse(source), StringComparison.Ordinal);

    [Theory]
    [InlineData("a < (b)")]
    [InlineData("f(a < (b), c > (d))")]
    [InlineData("a < (b + 1) && c > d")]
    [InlineData("f(a < (b), c > (d, e))")]
    [InlineData("f(a < (b, 1), c > (d))")]
    [InlineData("f((a < (b)), { c > d })")]
    public void AParenthesisAfterLessThanIsAnOperand(string source) =>
        Assert.DoesNotContain("TypeArgumentList", Parse(source), StringComparison.Ordinal);

    [Fact]
    public void LessThanIsComparisonWhenItIsNotATypeArgumentList() =>
        Assert.Equal(
            "(Binary (Binary (IdentifierName a) < (IdentifierName b)) > (IdentifierName c))",
            Parse("a < b > c")
        );

    [Fact]
    public void ParsesCompilerBuiltins() => Assert.Equal("(Builtin # file)", Parse("#file"));

    [Fact]
    public void ANestedTupleIndexIsTakenApart() {
        // '0.1' lexes as a float literal, because by spec/lexical.md §6 that
        // is what it is; after a '.' it is two indices.
        Assert.Equal(
            "(MemberAccess (MemberAccess (IdentifierName p) . (IdentifierName 0)) "
            + ". (IdentifierName 1))",
            Parse("p.0.1")
        );
    }

    [Fact]
    public void ANestedTupleIndexRoundTrips() {
        var tree = SyntaxTree.ParseExpression("p . 0.1 ");
        Assert.Equal("p . 0.1 ", tree.Root.ToFullString());
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
    }

    [Fact]
    public void AShorthandParametersTupleElementIsTakenApart() {
        var tree = SyntaxTree.ParseExpression("$0.1.2 ");
        Assert.Equal("$0.1.2 ", tree.Root.ToFullString());
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        var outer = Assert.IsType<MemberAccessExpressionSyntax>(tree.Root);
        var inner = Assert.IsType<MemberAccessExpressionSyntax>(outer.Expression);
        Assert.IsType<ImplicitParameterExpressionSyntax>(inner.Expression);
    }

    [Fact]
    public void AFloatLiteralIsStillAFloatLiteral() => Assert.Equal("(Literal 0.1)", Parse("0.1"));

    [Fact]
    public void ParsesSelfAndSuper() {
        Assert.Equal("(MemberAccess (Self self) . (IdentifierName x))", Parse("self.x"));
        Assert.Equal("(MemberAccess (Super super) . (IdentifierName init))", Parse("super.init"));
    }

    [Fact]
    public void InterpolatedStringHolesAreRealExpressions() {
        var tree = SyntaxTree.ParseExpression("\"a \\(x + 1) b\"");
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());

        var interpolated = Assert.IsType<InterpolatedStringExpressionSyntax>(tree.Root);
        Assert.Equal(3, interpolated.Contents.Count);

        Assert.Equal("a ", Assert.IsType<InterpolatedTextSyntax>(interpolated.Contents[0]).TextToken.Text);

        var hole = Assert.IsType<InterpolationSyntax>(interpolated.Contents[1]);
        Assert.Equal(
            "(Binary (IdentifierName x) + (Literal 1))",
            TreeDump.Dump(hole.Expression)
        );

        Assert.Equal("\"a \\(x + 1) b\"", tree.ToFullString());
    }

    [Fact]
    public void AStringWithoutHolesStaysALiteral() {
        var tree = SyntaxTree.ParseExpression("\"plain\"");
        Assert.IsType<LiteralExpressionSyntax>(tree.Root);
    }

    // ---- A dense, realistic expression ------------------------------------

    [Fact]
    public void ParsesADenseExpression() {
        const string source = "user?.address?.city ?? config.defaults[\"city\"] as? String ?? \"unknown\"";
        var tree = SyntaxTree.ParseExpression(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(source, tree.ToFullString());
        Assert.Equal(SyntaxKind.BinaryExpression, tree.Root.Kind);
    }

    // ---- Metatypes, per spec/SYNTAX.md §4 ---------------------------------

    /// <remarks>
    ///     A compound type in expression position is only ever followed by
    ///     <c>.self</c>, which is what tells the parser to read a type there at
    ///     all. Everything else with the same shape stays what it was.
    /// </remarks>
    [Theory]
    [InlineData(
        "Point.self",
        "(MemberAccess (IdentifierName Point) . (IdentifierName self))"
    )]
    [InlineData(
        "Point?.self",
        "(MemberAccess (Type (OptionalType (SimpleNameType Point) ?)) . (IdentifierName self))"
    )]
    [InlineData(
        "Point[].self",
        "(MemberAccess (Type (FixedSizeArrayType (SimpleNameType Point))) . (IdentifierName self))"
    )]
    [InlineData(
        "Token[>..].self",
        "(MemberAccess (Type (GrowArrayType (SimpleNameType Token) > ..)) "
        + ". (IdentifierName self))"
    )]
    [InlineData(
        "(Int, String).self",
        "(MemberAccess (Type (TupleType (TupleTypeElement (SimpleNameType Int)) "
        + "(TupleTypeElement (SimpleNameType String)))) . (IdentifierName self))"
    )]
    public void ParsesMetatypes(string source, string expected) => Assert.Equal(expected, Parse(source));

    // ---- A collection type called, for its initialiser (#272) -------------

    [Theory]
    [InlineData("[String: Int]()", "DictionaryType")]
    [InlineData("Int[>..]()", "GrowArrayType")]
    [InlineData("Int[>..<]()", "GrowArrayType")]
    [InlineData("[Int: Point[>..]]()", "DictionaryType")]
    public void ACollectionTypeIsCalledForItsInitialiser(string source, string type) {
        var tree = SyntaxTree.ParseExpression(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(source, tree.ToFullString());
        Assert.StartsWith($"(Invocation (Type ({type} ", Parse(source), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("xs[0]")]
    [InlineData("p?.x")]
    [InlineData("n > 0 ? n : 0")]
    [InlineData("a.b.c")]
    [InlineData("f(x).y")]
    [InlineData("xs[0] ?? 1")]
    [InlineData("xs[8]()")]
    [InlineData("[f][0]()")]
    [InlineData("[a: b][a]")]
    [InlineData("[\"k\": 1](x)")]
    [InlineData("[weak self] (x: Int) => x")]
    public void TheMetatypeLookaheadLeavesEverythingElseAlone(string source) {
        var tree = SyntaxTree.ParseExpression(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(source, tree.ToFullString());
        Assert.DoesNotContain("(Type ", TreeDump.Dump(tree), StringComparison.Ordinal);
    }
}
