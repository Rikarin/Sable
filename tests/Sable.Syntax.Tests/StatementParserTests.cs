namespace Sable.Syntax.Tests;

public sealed class StatementParserTests {
    static string Parse(string source) {
        var tree = SyntaxTree.ParseStatement(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(source, tree.ToFullString());
        return TreeDump.Dump(tree);
    }

    static SyntaxNode ParseRoot(string source) {
        var tree = SyntaxTree.ParseStatement(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(source, tree.ToFullString());
        return tree.Root;
    }

    // ---- Declarations and simple statements -------------------------------

    // #439: a word that never begins an expression is a name where one is
    // wanted: 'set(0)' calls a method named 'set'.
    [Theory]
    [InlineData("set(0)", "(ExpressionStatement (Invocation (IdentifierName set) (ArgumentList (Argument (Literal 0)))))")]
    [InlineData("get(key)", "(ExpressionStatement (Invocation (IdentifierName get) (ArgumentList (Argument (IdentifierName key)))))")]
    [InlineData("any(x)", "(ExpressionStatement (Invocation (IdentifierName any) (ArgumentList (Argument (IdentifierName x)))))")]
    [InlineData("let q = open + 1", "(LocalDeclarationStatement let (VariableDeclarator (BindingPattern q) (EqualsValueClause = (Binary (IdentifierName open) + (Literal 1)))))")]
    [InlineData("items.forEach { set($0) }", "(ExpressionStatement (Invocation (MemberAccess (IdentifierName items) . (IdentifierName forEach)) (BraceClosure (ExpressionStatement (Invocation (IdentifierName set) (ArgumentList (Argument (ImplicitParameter $ 0))))))))")]
    // #503: a trailing closure that reads 'set' is not an accessor block.
    [InlineData("run { set }", "(ExpressionStatement (Invocation (IdentifierName run) (BraceClosure (ExpressionStatement (IdentifierName set)))))")]
    [InlineData("items.map { get }", "(ExpressionStatement (Invocation (MemberAccess (IdentifierName items) . (IdentifierName map)) (BraceClosure (ExpressionStatement (IdentifierName get)))))")]
    [InlineData("run { set(value) }", "(ExpressionStatement (Invocation (IdentifierName run) (BraceClosure (ExpressionStatement (Invocation (IdentifierName set) (ArgumentList (Argument (IdentifierName value))))))))")]
    public void AWordThatBeginsNoExpressionIsAName(string source, string expected) =>
        Assert.Equal(expected, Parse(source));

    // #544: so are 'convenience', 'associatedtype', 'unchecked', and
    // 'comptime' where no brace follows it.
    [Theory]
    [InlineData("convenience")]
    [InlineData("associatedtype")]
    [InlineData("unchecked")]
    [InlineData("comptime")]
    public void AContextualKeywordIsANameInAnExpression(string word) {
        Assert.Equal(
            $"(LocalDeclarationStatement let (VariableDeclarator (BindingPattern n) (EqualsValueClause = (Binary (IdentifierName {word}) + (Literal 1)))))",
            Parse($"let n = {word} + 1")
        );
        Assert.Equal(
            $"(ExpressionStatement (Invocation (IdentifierName f) (ArgumentList (Argument (IdentifierName {word})))))",
            Parse($"f({word})")
        );
        Assert.Equal(
            $"(ExpressionStatement (Assignment (IdentifierName {word}) = (Literal 2)))",
            Parse($"{word} = 2")
        );
    }

    // #582: and wherever a pattern or a closure binds a name: a contextual
    // keyword there parses as the same tree an identifier does.
    public static TheoryData<string, string> ContextualKeywordBindings() {
        string[] words = ["set", "get", "willSet", "didSet", "convenience", "associatedtype", "unchecked", "comptime"];
        string[] forms = [
            "for (_, NAME) in pairs { print(NAME) }",
            "for (_, (_, NAME)) in nested { }",
            "for (NAME, other) in pairs { }",
            "if case let NAME? = value { }",
            "if case (NAME, _) = pair { }",
            "if case .Some(let NAME) = value { }",
            "if case [_, ...let NAME] = items { }",
            "if case Point { x: NAME } = p { }",
            "match value { case (_, NAME) => NAME }",
            "match value { case .Some(let NAME) => NAME }",
            "do { } catch Failure.bad(let NAME) { }",
            "let f = { NAME in NAME + 1 }",
            "let f = { (NAME: Int) in NAME + 1 }",
            "let f = (NAME: Int) => NAME + 1",
            "let f = NAME => NAME + 1",
        ];

        var data = new TheoryData<string, string>();
        foreach (var word in words) {
            foreach (var form in forms) {
                data.Add(word, form);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ContextualKeywordBindings))]
    public void AContextualKeywordIsANameInABindingPosition(string word, string form) =>
        Assert.Equal(
            Parse(form.Replace("NAME", "zz", StringComparison.Ordinal)).Replace("zz", word, StringComparison.Ordinal),
            Parse(form.Replace("NAME", word, StringComparison.Ordinal))
        );

    [Fact]
    public void SetIsBoundInAForLoopsTuplePattern() =>
        Assert.Equal(
            "(ForStatement for (TuplePattern (WildcardPattern _) (BindingPattern set)) in (IdentifierName pairs) "
            + "(Block (ExpressionStatement (Invocation (IdentifierName print) (ArgumentList (Argument (IdentifierName set)))))))",
            Parse("for (_, set) in pairs { print(set) }")
        );

    [Fact]
    public void ComptimeBeforeABraceIsStillABlock() {
        Assert.StartsWith("(ComptimeStatement comptime (Block", Parse("comptime { let x = 1 }"), StringComparison.Ordinal);
        Assert.Contains("(Cast (IdentifierName x) unchecked as", Parse("let y = x unchecked as U8"), StringComparison.Ordinal);
    }

    [Fact]
    public void ParsesLocalBinding() =>
        Assert.Equal(
            "(LocalDeclarationStatement let (VariableDeclarator (BindingPattern x) "
            + "(EqualsValueClause = (Literal 1))))",
            Parse("let x = 1")
        );

    [Fact]
    public void ParsesLocalBindingWithTypeAnnotation() =>
        Assert.Equal(
            "(LocalDeclarationStatement var (VariableDeclarator (BindingPattern total) "
            + "(TypeAnnotation (SimpleNameType I64))))",
            Parse("var total: I64")
        );

    [Fact]
    public void ParsesTupleDestructuring() =>
        Assert.Equal(
            "(LocalDeclarationStatement let (VariableDeclarator "
            + "(TuplePattern (BindingPattern a) (BindingPattern b)) "
            + "(EqualsValueClause = (IdentifierName pair))))",
            Parse("let (a, b) = pair")
        );

    [Fact]
    public void ParsesRecordDestructuringWithoutATypeName() =>
        Assert.Equal(
            "(LocalDeclarationStatement let (VariableDeclarator "
            + "(RecordPattern (FieldPattern name) (FieldPattern age)) "
            + "(EqualsValueClause = (IdentifierName person))))",
            Parse("let { name, age } = person")
        );

    [Fact]
    public void ParsesUsingBinding() =>
        Assert.Equal(
            "(LocalDeclarationStatement using let (VariableDeclarator (BindingPattern f) "
            + "(EqualsValueClause = (Invocation (MemberAccess (IdentifierName File) . "
            + "(IdentifierName open)) (ArgumentList (Argument (IdentifierName path)))))))",
            Parse("using let f = File.open(path)")
        );

    [Theory]
    [InlineData("return", SyntaxKind.ReturnStatement)]
    [InlineData("return x", SyntaxKind.ReturnStatement)]
    [InlineData("throw .NotFound(id)", SyntaxKind.ThrowStatement)]
    [InlineData("yield i * i", SyntaxKind.YieldStatement)]
    [InlineData("break", SyntaxKind.BreakStatement)]
    [InlineData("break outer", SyntaxKind.BreakStatement)]
    [InlineData("continue outer", SyntaxKind.ContinueStatement)]
    [InlineData("fallthrough", SyntaxKind.FallthroughStatement)]
    [InlineData(";", SyntaxKind.EmptyStatement)]
    [InlineData("{ }", SyntaxKind.Block)]
    [InlineData("defer { close() }", SyntaxKind.DeferStatement)]
    [InlineData("unsafe { p.store(0) }", SyntaxKind.UnsafeStatement)]
    [InlineData("unsafe fn peek() -> Int { return 0 }", SyntaxKind.DeclarationStatement)]
    [InlineData("comptime { check() }", SyntaxKind.ComptimeStatement)]
    [InlineData("f(1)", SyntaxKind.ExpressionStatement)]
    public void ParsesSimpleStatements(string source, SyntaxKind expected) =>
        Assert.Equal(expected, ParseRoot(source).Kind);

    [Fact]
    public void BareReturnDoesNotSwallowTheNextLine() {
        var tree = SyntaxTree.ParseStatement("{\n    return\n    f()\n}");
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());

        var block = Assert.IsType<BlockSyntax>(tree.Root);
        Assert.Equal(2, block.Statements.Count);
        Assert.Equal(SyntaxKind.ReturnStatement, block.Statements[0].Kind);
        Assert.Null(Assert.IsType<ReturnStatementSyntax>(block.Statements[0]).Expression);
    }

    [Fact]
    public void YieldTakesTheExpressionAfterIt() {
        var tree = SyntaxTree.ParseStatement("{\n    yield a + b\n    f()\n}");
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());

        var block = Assert.IsType<BlockSyntax>(tree.Root);
        Assert.Equal(2, block.Statements.Count);
        Assert.IsType<BinaryExpressionSyntax>(Assert.IsType<YieldStatementSyntax>(block.Statements[0]).Expression);
    }

    [Fact]
    public void YieldIsAKeywordButStillAMemberName() {
        var tree = SyntaxTree.ParseStatement("await Task.yield()");
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(SyntaxKind.YieldKeyword, SyntaxFacts.KeywordKind("yield"));
    }

    [Theory]
    [InlineData("return ..<n")]
    [InlineData("return ...n")]
    public void ReturnTakesARangeOpenAtTheStart(string source) {
        var tree = SyntaxTree.ParseStatement(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        var range = Assert.IsType<RangeExpressionSyntax>(Assert.IsType<ReturnStatementSyntax>(tree.Root).Expression);
        Assert.Null(range.Left);
    }

    // ---- Control flow -----------------------------------------------------

    [Fact]
    public void ParsesIfElseChain() {
        var root = ParseRoot("if x > 0 { a() } else if x < 0 { b() } else { c() }");
        var ifStatement = Assert.IsType<IfStatementSyntax>(root);
        var elseClause = Assert.IsType<ElseClauseSyntax>(ifStatement.ElseClause);
        Assert.Equal(SyntaxKind.IfStatement, elseClause.Body.Kind);
    }

    [Fact]
    public void ParsesOptionalBindingCondition() =>
        Assert.Equal(
            "(IfStatement if (OptionalBindingCondition let (VariableDeclarator "
            + "(BindingPattern user) (EqualsValueClause = (Invocation (IdentifierName find) "
            + "(ArgumentList (Argument (IdentifierName id))))))) (Block))",
            Parse("if let user = find(id) { }")
        );

    [Fact]
    public void ParsesMultipleConditions() {
        var root = ParseRoot("if let a = p, let b = q, a.id == b.id { }");
        var ifStatement = Assert.IsType<IfStatementSyntax>(root);
        Assert.Equal(3, ifStatement.Conditions.Count);
        Assert.Equal(SyntaxKind.OptionalBindingCondition, ifStatement.Conditions[0].Kind);
        Assert.Equal(SyntaxKind.ExpressionCondition, ifStatement.Conditions[2].Kind);
    }

    [Fact]
    public void ParsesCasePatternCondition() =>
        Assert.Equal(
            "(IfStatement if (CasePatternCondition case (UnionCasePattern . Circle "
            + "(PatternArgumentList (SubPattern (BindingPattern let r)))) = (IdentifierName shape)) "
            + "(Block))",
            Parse("if case .Circle(let r) = shape { }")
        );

    // An array of names before the body's brace looked like a closure's
    // capture list, and the body went with it as the closure.
    [Theory]
    [InlineData("if case [let first, ...] = [bob, ann] { print(first) }")]
    [InlineData("while case [let a, ...] = [x] { }")]
    [InlineData("match [a, b] { case _ => 0 }")]
    public void ArrayOfNamesBeforeBodyBraceIsAnArray(string source) {
        var tree = SyntaxTree.ParseStatement(source);
        Assert.Empty(tree.Diagnostics);
        Assert.DoesNotContain(tree.Root.DescendantNodes(), n => n.Kind == SyntaxKind.ClosureExpression);
        Assert.Contains(tree.Root.DescendantNodes(), n => n.Kind == SyntaxKind.ArrayExpression);
    }

    [Fact]
    public void ParsesGuardWithSelfShorthand() {
        var root = ParseRoot("guard let self else { return 0 }");
        Assert.Equal(SyntaxKind.GuardStatement, root.Kind);
    }

    [Theory]
    [InlineData("while i < 10 { i += 1 }", SyntaxKind.WhileStatement)]
    [InlineData("repeat { f() } while x", SyntaxKind.RepeatStatement)]
    [InlineData("for i in 0..<10 { }", SyntaxKind.ForStatement)]
    [InlineData("for (k, v) in dict { }", SyntaxKind.ForStatement)]
    [InlineData("for item in xs where item.isActive { }", SyntaxKind.ForStatement)]
    [InlineData("for await r in group { }", SyntaxKind.ForStatement)]
    [InlineData("outer: for i in rows { }", SyntaxKind.LabeledStatement)]
    public void ParsesLoops(string source, SyntaxKind expected) => Assert.Equal(expected, ParseRoot(source).Kind);

    [Fact]
    public void ParsesForWithWhereClause() {
        var root = ParseRoot("for item in xs where item.isActive { }");
        var forStatement = Assert.IsType<ForStatementSyntax>(root);
        Assert.NotNull(forStatement.WhereClause);
        Assert.True(forStatement.AwaitKeyword.IsNone);
        Assert.True(forStatement.TryKeyword.IsNone);
    }

    [Theory]
    [InlineData("for try line in lines() { }", false)]
    [InlineData("for try await t in ticks { }", true)]
    public void ParsesForTry(string source, bool isAwait) {
        var forStatement = Assert.IsType<ForStatementSyntax>(ParseRoot(source));
        Assert.Equal(SyntaxKind.TryKeyword, forStatement.TryKeyword.Kind);
        Assert.Equal(isAwait, !forStatement.AwaitKeyword.IsNone);
    }

    [Fact]
    public void ParsesRethrowsWithAnErrorType() {
        var tree = SyntaxTree.Parse("module M\nfn map<T>(_ f: (Int) throws -> T) rethrows(Failure) -> T[] { }");
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        var function = tree.Root.DescendantNodes().OfType<FunctionDeclarationSyntax>().Single();
        Assert.Equal(SyntaxKind.RethrowsKeyword, function.ThrowsSpec!.ThrowsKeyword.Kind);
        Assert.Equal("Failure", function.ThrowsSpec.ErrorType!.ToString().Trim());
    }

    [Fact]
    public void ParsesDoCatch() {
        var root = ParseRoot("do { try f() } catch .NotFound(let p) { log(p) } catch { fail() }");
        var doStatement = Assert.IsType<DoStatementSyntax>(root);
        Assert.Equal(2, doStatement.Catches.Count);
        Assert.NotNull(doStatement.Catches[0].Pattern);
        Assert.Null(doStatement.Catches[1].Pattern);
    }

    // #543: the brace after 'catch e' or 'catch E.Case' is the catch's body;
    // a record pattern there, or where a brace opens a body elsewhere, is
    // known by what follows its closing brace.
    [Theory]
    [InlineData(
        "do { } catch e { print(e) }",
        "(BindingPattern e)"
    )]
    [InlineData(
        "do { } catch Bad.Oops { }",
        "(UnionCasePattern (SimpleNameType Bad) . Oops)"
    )]
    [InlineData(
        "do { } catch e {\n    print(e)\n} catch Bad.Oops where x { }",
        "(BindingPattern e)"
    )]
    [InlineData(
        "do { } catch Bad { code } { print(code) }",
        "(RecordPattern (SimpleNameType Bad) (FieldPattern code))"
    )]
    [InlineData(
        "do { } catch Bad { code } where code > 1 { }",
        "(RecordPattern (SimpleNameType Bad) (FieldPattern code))"
    )]
    public void ABraceAfterACatchPatternIsTheBody(string source, string pattern) {
        var doStatement = Assert.IsType<DoStatementSyntax>(ParseRoot(source));
        Assert.Equal(pattern, TreeDump.Dump(doStatement.Catches[0].Pattern!));
        Assert.NotNull(doStatement.Catches[0].Body);
    }

    [Theory]
    [InlineData("if case Point { x: 0 } = p { }", "(RecordPattern (SimpleNameType Point) (FieldPattern x (LiteralPattern 0)))")]
    [InlineData("while case Point { x } = next() { }", "(RecordPattern (SimpleNameType Point) (FieldPattern x))")]
    [InlineData("let n = match p { case Point { x } => x\n default => 0 }", "(RecordPattern (SimpleNameType Point) (FieldPattern x))")]
    public void ARecordPatternBeforeABodyIsStillOne(string source, string pattern) =>
        Assert.Contains(pattern, Parse(source), StringComparison.Ordinal);

    [Fact]
    public void ParsesSwitchWithFallthrough() {
        var root = ParseRoot("switch code { case 200, 201: ok(); case 301: fallthrough; default: fail() }");
        var switchStatement = Assert.IsType<SwitchStatementSyntax>(root);
        Assert.Equal(3, switchStatement.Cases.Count);
        Assert.Equal(2, switchStatement.Cases[0].Values.Count);
    }

    [Fact]
    public void ParsesRegionStatements() {
        Assert.Equal(SyntaxKind.RegionStatement, ParseRoot("region arena { f() }").Kind);

        var scoped = Assert.IsType<RegionStatementSyntax>(ParseRoot("region frame = frameArena { f() }"));
        Assert.NotNull(scoped.Source);
    }

    // ---- match ------------------------------------------------------------

    [Fact]
    public void ParsesMatchWithArrowArms() {
        var root = ParseRoot("match shape { case .Circle(let r) => area(r) case .Empty => 0 default => 1 }");
        var statement = Assert.IsType<ExpressionStatementSyntax>(root);
        var match = Assert.IsType<MatchExpressionSyntax>(statement.Expression);
        Assert.Equal(3, match.Arms.Count);
    }

    [Fact]
    public void ParsesMatchArmWithGuard() {
        var root = ParseRoot("match s { case .Poly(let p) where p.count < 3 => 0 }");
        var match = (MatchExpressionSyntax)((ExpressionStatementSyntax)root).Expression;
        var arm = Assert.IsType<MatchArmSyntax>(match.Arms[0]);
        Assert.NotNull(arm.WhereClause);
    }

    [Fact]
    public void ParsesMatchArmWithBlockBody() {
        var root = ParseRoot("match x { case 1 => { f(); g() } }");
        var match = (MatchExpressionSyntax)((ExpressionStatementSyntax)root).Expression;
        var arm = Assert.IsType<MatchArmSyntax>(match.Arms[0]);
        Assert.Equal(SyntaxKind.Block, arm.Body.Kind);
    }

    [Fact]
    public void ParsesMatchColonForm() {
        var root = ParseRoot("match x { case 1: f(); default: g() }");
        var match = (MatchExpressionSyntax)((ExpressionStatementSyntax)root).Expression;
        Assert.All(match.Arms, static arm => Assert.Equal(SyntaxKind.MatchCaseBlock, arm.Kind));
    }

    [Fact]
    public void ParsesMatchAsAnInitialiser() {
        var root = ParseRoot("let area = match shape { case .Rect(let w, let h) => w * h }");
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(root);
        Assert.Equal(
            SyntaxKind.MatchExpression,
            declaration.Declarator.Initializer!.Value.Kind
        );
    }

    // ---- Patterns ---------------------------------------------------------

    static string ParsePattern(string pattern) {
        var source = $"match x {{ case {pattern} => 0 }}";
        var tree = SyntaxTree.ParseStatement(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(source, tree.ToFullString());

        var match = (MatchExpressionSyntax)((ExpressionStatementSyntax)tree.Root).Expression;
        var arm = (MatchArmSyntax)match.Arms[0];
        return TreeDump.Dump(arm.Patterns[0]);
    }

    [Theory]
    [InlineData("_", "(WildcardPattern _)")]
    [InlineData("42", "(LiteralPattern 42)")]
    [InlineData("-1", "(LiteralPattern - 1)")]
    [InlineData("\"a\"", """(LiteralPattern "a")""")]
    [InlineData("none", "(LiteralPattern none)")]
    [InlineData("let v", "(BindingPattern let v)")]
    [InlineData("let v?", "(OptionalPattern (BindingPattern let v) ?)")]
    [InlineData(
        ".Ok(let v)?",
        "(OptionalPattern (UnionCasePattern . Ok (PatternArgumentList (SubPattern (BindingPattern let v)))) ?)"
    )]
    [InlineData("1...9", "(RangePattern (LiteralPattern 1) ... (LiteralPattern 9))")]
    [InlineData("..<10", "(RangePattern ..< (LiteralPattern 10))")]
    [InlineData("5...", "(RangePattern (LiteralPattern 5) ...)")]
    [InlineData("is Drawable", "(TypeTestPattern is (SimpleNameType Drawable))")]
    [InlineData(
        "let s as String",
        "(BindingTypeTestPattern let s as (SimpleNameType String))"
    )]
    [InlineData(
        "(let a, let b)",
        "(TuplePattern (BindingPattern let a) (BindingPattern let b))"
    )]
    [InlineData("(0, _)", "(TuplePattern (LiteralPattern 0) (WildcardPattern _))")]
    [InlineData(
        ".Circle(let r)",
        "(UnionCasePattern . Circle (PatternArgumentList (SubPattern (BindingPattern let r))))"
    )]
    [InlineData(
        ".Rect(width: let w, _)",
        "(UnionCasePattern . Rect (PatternArgumentList (SubPattern width (BindingPattern let w)) "
        + "(SubPattern (WildcardPattern _))))"
    )]
    [InlineData(
        "Shape.Empty",
        "(UnionCasePattern (SimpleNameType Shape) . Empty)"
    )]
    [InlineData(
        "Point { x: 0, y: let y }",
        "(RecordPattern (SimpleNameType Point) (FieldPattern x (LiteralPattern 0)) "
        + "(FieldPattern y (BindingPattern let y)))"
    )]
    [InlineData(
        "[first, _, last]",
        "(ArrayPattern (BindingPattern first) (WildcardPattern _) (BindingPattern last))"
    )]
    [InlineData(
        "[let head, ...let tail]",
        "(ArrayPattern (BindingPattern let head) (RestPattern ... let tail))"
    )]
    [InlineData(
        ".Some(.Ok(let v))",
        "(UnionCasePattern . Some (PatternArgumentList (SubPattern (UnionCasePattern . Ok "
        + "(PatternArgumentList (SubPattern (BindingPattern let v)))))))"
    )]
    public void ParsesPatternForms(string pattern, string expected) => Assert.Equal(expected, ParsePattern(pattern));

    [Fact]
    public void AnIfLetWithAnOptionalPatternIsOneError() {
        // 'if let' unwraps already; the '?' is said once, not as a cascade.
        var tree = SyntaxTree.ParseStatement("if let x? = o { use(x) }");
        Assert.Single(tree.Diagnostics);
        Assert.Equal("if let x? = o { use(x) }", tree.ToFullString());
    }

    [Fact]
    public void AHalfOpenRangeNeedsAnUpperBound() {
        var tree = SyntaxTree.ParseStatement("match n { case 5..< => true }");
        Assert.Contains(tree.Diagnostics, static d => d.Code == ErrorCode.ERR_ExpectedPattern);
    }

    [Fact]
    public void ParsesOrPatterns() =>
        Assert.Equal(
            """(OrPattern (OrPattern (LiteralPattern "a") | (LiteralPattern "b")) """
            + """| (LiteralPattern "c"))""",
            ParsePattern("\"a\" | \"b\" | \"c\"")
        );

    [Fact]
    public void ParsesAlternativePatternsSeparatedByCommas() {
        var source = "match n { case 1, 2, 3 => true }";
        var tree = SyntaxTree.ParseStatement(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());

        var match = (MatchExpressionSyntax)((ExpressionStatementSyntax)tree.Root).Expression;
        Assert.Equal(3, ((MatchArmSyntax)match.Arms[0]).Patterns.Count);
    }

    // ---- Closures ---------------------------------------------------------

    [Fact]
    public void ParsesArrowClosureWithOneParameter() =>
        Assert.Equal(
            "(ExpressionStatement (Invocation (MemberAccess (IdentifierName xs) . "
            + "(IdentifierName map)) (ArgumentList (Argument (Closure (ClosureSignature "
            + "(ClosureParameter x)) => (Binary (IdentifierName x) * (Literal 2)))))))",
            Parse("xs.map(x => x * 2)")
        );

    [Fact]
    public void ParsesArrowClosureWithParenthesizedParameters() {
        var root = ParseRoot("let add = (a: Int, b: Int) => a + b");
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(root);
        var closure = Assert.IsType<ClosureExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        Assert.Equal(2, closure.Signature.Parameters.Count);
    }

    [Fact]
    public void ParsesArrowClosureWithBlockBody() {
        var root = ParseRoot("let noop = () => { }");
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(root);
        var closure = Assert.IsType<ClosureExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        Assert.Equal(SyntaxKind.Block, closure.Body.Kind);
    }

    [Fact]
    public void ParsesTrailingClosureWithImplicitParameter() {
        var root = ParseRoot("xs.filter { $0.isActive }");
        var invocation = Assert.IsType<InvocationExpressionSyntax>(
            Assert.IsType<ExpressionStatementSyntax>(root).Expression
        );
        Assert.Null(invocation.ArgumentList);
        Assert.NotNull(invocation.TrailingClosure);
    }

    [Fact]
    public void ParsesTrailingClosureWithNamedParameters() {
        var root = ParseRoot("xs.sorted { a, b in a.score > b.score }");
        var invocation = Assert.IsType<InvocationExpressionSyntax>(
            Assert.IsType<ExpressionStatementSyntax>(root).Expression
        );
        var closure = Assert.IsType<BraceClosureExpressionSyntax>(invocation.TrailingClosure);
        Assert.NotNull(closure.Header);
        Assert.Equal(2, closure.Header!.Parameters.Count);
    }

    [Fact]
    public void ParsesTrailingClosureAfterAnArgumentList() {
        var root = ParseRoot("withLock(mutex) { counter += 1 }");
        var invocation = Assert.IsType<InvocationExpressionSyntax>(
            Assert.IsType<ExpressionStatementSyntax>(root).Expression
        );
        Assert.NotNull(invocation.ArgumentList);
        Assert.NotNull(invocation.TrailingClosure);
    }

    [Fact]
    public void AnIfWhereAValueIsWantedIsAnExpression() {
        var root = ParseRoot("let s = if x > 3 { \"big\" } else if x > 1 { \"some\" } else { \"small\" }");
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(root);
        var ifExpression = Assert.IsType<IfExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        Assert.IsType<IfStatementSyntax>(ifExpression.Statement.ElseClause!.Body);
    }

    // #542: grammar.ebnf's PrimaryExpr has '"unsafe" Block'.
    [Fact]
    public void AnUnsafeBlockWhereAValueIsWantedIsAnExpression() {
        var root = ParseRoot("let z = unsafe { 3 }");
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(root);
        var unsafeExpression = Assert.IsType<UnsafeExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        Assert.Equal(SyntaxKind.UnsafeKeyword, unsafeExpression.Statement.UnsafeKeyword.Kind);
        Assert.Single(unsafeExpression.Statement.Body.Statements);

        var returned = Assert.IsType<ReturnStatementSyntax>(ParseRoot("return unsafe { f() } + 1"));
        Assert.IsType<UnsafeExpressionSyntax>(Assert.IsType<BinaryExpressionSyntax>(returned.Expression).Left);
    }

    [Fact]
    public void AnUnsafeBlockAtAStatementsStartIsTheStatement() =>
        Assert.IsType<UnsafeStatementSyntax>(ParseRoot("unsafe { f() }"));

    [Fact]
    public void AThrowWhereAValueIsWantedIsAnExpressionTakingAllAfterIt() {
        var root = ParseRoot("let n = o ?? throw Failure.Missing(a + b)");
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(root);
        var coalesce = Assert.IsType<BinaryExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        var thrown = Assert.IsType<ThrowExpressionSyntax>(coalesce.Right);
        Assert.IsType<InvocationExpressionSyntax>(thrown.Expression);
    }

    [Fact]
    public void AThrowIsAMatchArmsBody() {
        var root = ParseRoot("match f {\n    case .Gap(_, _) => throw E.Skipped\n    case _ => 1\n}");
        var match = Assert.IsType<MatchExpressionSyntax>(Assert.IsType<ExpressionStatementSyntax>(root).Expression);
        Assert.IsType<ThrowExpressionSyntax>(Assert.IsType<MatchArmSyntax>(match.Arms[0]).Body);
    }

    /// <summary>'=> return r', '=> break' and '=> continue': a statement that leaves is an arm's body, a block of it alone, kept on the arm's line.</summary>
    [Theory]
    [InlineData("return r", SyntaxKind.ReturnStatement)]
    [InlineData("break", SyntaxKind.BreakStatement)]
    [InlineData("continue", SyntaxKind.ContinueStatement)]
    public void AStatementThatLeavesIsAMatchArmsBody(string statement, SyntaxKind kind) {
        var source = $"match f {{\n    case .Some(let r) => {statement}\n    case _ => 1\n}}";
        var root = ParseRoot(source);
        var match = Assert.IsType<MatchExpressionSyntax>(Assert.IsType<ExpressionStatementSyntax>(root).Expression);
        var body = Assert.IsType<BlockSyntax>(Assert.IsType<MatchArmSyntax>(match.Arms[0]).Body);
        Assert.True(body.OpenBraceToken.IsMissing && body.CloseBraceToken.IsMissing);
        Assert.Equal(kind, Assert.Single(body.Statements).Kind);
    }

    [Fact]
    public void AStatementArmStaysOnItsLine() {
        const string source = "fn f(_ x: Int?) -> Int {\n    match x {\n        case .Some(let r) => return r\n        case .None        => return 0\n    }\n}\n";
        Assert.Equal(source, SyntaxFormatter.Format(source));
    }

    [Fact]
    public void AThrowAtTheStartOfAStatementIsTheStatement() =>
        Assert.IsType<ThrowStatementSyntax>(ParseRoot("throw E.Skipped"));

    [Fact]
    public void AnIfAtTheStartOfAStatementIsTheStatement() =>
        Assert.IsType<IfStatementSyntax>(ParseRoot("if x > 3 { f() } else { g() }"));

    [Fact]
    public void ParsesLabelledTrailingClosuresAfterTheFirst() {
        var root = ParseRoot("both { 1 } onFail: { 2 } onDone: { 3 }");
        var invocation = Assert.IsType<InvocationExpressionSyntax>(
            Assert.IsType<ExpressionStatementSyntax>(root).Expression
        );
        Assert.NotNull(invocation.TrailingClosure);
        Assert.Equal(["onFail", "onDone"], invocation.LabeledClosures.Select(static c => c.NameToken.Text));
    }

    [Fact]
    public void ALabelledClosureOnTheNextLineIsAStatementOfItsOwn() {
        // A new line ends the call, as it does before a lone brace.
        var tree = SyntaxTree.ParseStatement("{\n    both { 1 }\n    onFail: { 2 }\n}");
        var block = Assert.IsType<BlockSyntax>(tree.Root);
        var invocation = Assert.IsType<InvocationExpressionSyntax>(
            Assert.IsType<ExpressionStatementSyntax>(block.Statements[0]).Expression
        );
        Assert.Empty(invocation.LabeledClosures);
    }

    [Fact]
    public void ParsesCaptureList() {
        var root = ParseRoot("let c = [weak self, count = localCount] (x: Int) => x");
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(root);
        var closure = Assert.IsType<ClosureExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        Assert.Equal(2, closure.CaptureList!.Items.Count);
        Assert.Equal("weak", closure.CaptureList.Items[0].SpecifierToken.Text);
    }

    [Fact]
    public void ParsesClosureHeaderWithReturnType() {
        var root = ParseRoot("let f = { a: Int -> Int in a }");
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(root);
        var closure = Assert.IsType<BraceClosureExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        Assert.NotNull(closure.Header!.ReturnType);
    }

    /// <summary>A closure says what it throws as a function does (#273).</summary>
    [Theory]
    [InlineData("let f = { (s: String) throws(ParseError) -> Int in s.count }", "ParseError")]
    [InlineData("let f = { s: String throws -> Int in s.count }", null)]
    [InlineData("let f = { (s: String) throws in print(s) }", null)]
    public void ParsesClosureHeaderWithThrows(string source, string? error) {
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(ParseRoot(source));
        var closure = Assert.IsType<BraceClosureExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        var spec = closure.Header!.ThrowsSpec!;
        Assert.Equal(SyntaxKind.ThrowsKeyword, spec.ThrowsKeyword.Kind);
        Assert.Equal(error, spec.ErrorType?.ToString());
    }

    [Theory]
    [InlineData("let f = (s: String) throws(ParseError) -> Int => s.count")]
    [InlineData("let f = (s: String) throws => print(s)")]
    public void ParsesArrowClosureWithThrows(string source) {
        var declaration = Assert.IsType<LocalDeclarationStatementSyntax>(ParseRoot(source));
        var closure = Assert.IsType<ClosureExpressionSyntax>(declaration.Declarator.Initializer!.Value);
        Assert.Equal(SyntaxKind.ThrowsKeyword, closure.Signature.ThrowsSpec!.ThrowsKeyword.Kind);
    }

    // ---- The brace ambiguity ----------------------------------------------

    [Fact]
    public void AConditionsBraceOpensTheBodyNotAClosure() {
        var root = ParseRoot("if x { f() }");
        var ifStatement = Assert.IsType<IfStatementSyntax>(root);
        Assert.Single(ifStatement.Conditions);
        Assert.Equal(SyntaxKind.ExpressionCondition, ifStatement.Conditions[0].Kind);
    }

    [Fact]
    public void AForSequencesBraceOpensTheBody() {
        var root = ParseRoot("for x in xs { f(x) }");
        var forStatement = Assert.IsType<ForStatementSyntax>(root);
        Assert.Equal(SyntaxKind.IdentifierName, forStatement.Sequence.Kind);
    }

    /// <summary>
    ///     A range with no upper bound ends at the body's brace: the brace is
    ///     not a closure taken for the bound.
    /// </summary>
    [Theory]
    [InlineData("for i in 3... { print(i) }")]
    [InlineData("for i in a + 1... where i > 4 { print(i) }")]
    [InlineData("for i in 0... { }")]
    public void AnOpenRangesBraceOpensTheBody(string source) {
        var root = ParseRoot(source);
        var range = root.DescendantNodes().OfType<RangeExpressionSyntax>().Single();
        Assert.NotNull(range.Left);
        Assert.Null(range.Right);
        Assert.DoesNotContain(root.DescendantNodes(), static n => n.Kind is SyntaxKind.ClosureExpression or SyntaxKind.BraceClosureExpression);
    }

    [Fact]
    public void BracesAreAllowedAgainInsideParentheses() {
        var root = ParseRoot("if f(Point { x: 1 }) { }");
        var ifStatement = Assert.IsType<IfStatementSyntax>(root);
        var condition = Assert.IsType<ExpressionConditionSyntax>(ifStatement.Conditions[0]);
        var invocation = Assert.IsType<InvocationExpressionSyntax>(condition.Expression);
        Assert.Equal(
            SyntaxKind.RecordExpression,
            invocation.ArgumentList!.Arguments[0].Expression.Kind
        );
    }

    [Fact]
    public void ARecordLiteralIsDistinguishedFromATrailingClosureByItsContents() {
        Assert.Equal(
            SyntaxKind.RecordExpression,
            Assert.IsType<ExpressionStatementSyntax>(ParseRoot("Point { x: 1 }")).Expression.Kind
        );

        Assert.Equal(
            SyntaxKind.InvocationExpression,
            Assert.IsType<ExpressionStatementSyntax>(ParseRoot("Point { f() }")).Expression.Kind
        );

        // An empty brace after a bare name is an empty record literal.
        Assert.Equal(
            SyntaxKind.RecordExpression,
            Assert.IsType<ExpressionStatementSyntax>(ParseRoot("Point { }")).Expression.Kind
        );
    }

    [Fact]
    public void AForInsideAClosureIsNotMistakenForAClosureHeader() {
        var root = ParseRoot("run { for x in xs { f(x) } }");
        var invocation = Assert.IsType<InvocationExpressionSyntax>(
            Assert.IsType<ExpressionStatementSyntax>(root).Expression
        );
        var closure = Assert.IsType<BraceClosureExpressionSyntax>(invocation.TrailingClosure);
        Assert.Null(closure.Header);
        Assert.Equal(SyntaxKind.ForStatement, closure.Statements[0].Kind);
    }

    // ---- A realistic body ---------------------------------------------------

    [Fact]
    public void ParsesARealisticFunctionBody() {
        const string source = """
                              {
                                  frameArena.reset()
                                  region frame = frameArena {
                                      let visible: Document&[>..] = frame.alloc()
                                      for d in documents where d.isVisible {
                                          visible.append(&d)
                                      }
                                      for d in visible {
                                          d.draw(dt)
                                      }
                                  }

                                  guard let owner = self.owner else { return }

                                  match owner.state {
                                      case .Idle => owner.wake()
                                      case .Busy(let since) where since > limit => owner.defer()
                                      default => { }
                                  }

                                  defer { frameArena.reset() }
                              }
                              """;

        var tree = SyntaxTree.ParseStatement(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        Assert.Equal(source, tree.ToFullString());

        var block = Assert.IsType<BlockSyntax>(tree.Root);
        Assert.Equal(5, block.Statements.Count);
    }

    [Theory]
    [InlineData("let h = [weak c] () => 1")]
    [InlineData("let h = [weak c] { 1 }")]
    [InlineData("let h = [weak c] x => x")]
    [InlineData("let h = run([weak c, unowned d] () => 3)")]
    [InlineData("let h = [weak c = other.c] () => 1")]
    public void ParsesAWeakCaptureOfAName(string source) {
        var tree = SyntaxTree.ParseStatement(source);
        Assert.False(tree.HasErrors, tree.FormatDiagnostics());
        var item = tree.Root.DescendantNodes().OfType<CaptureItemSyntax>().First();
        Assert.Equal("c", item.Identifier.Text);
        Assert.Equal("weak", item.SpecifierToken.Text);
    }
}
