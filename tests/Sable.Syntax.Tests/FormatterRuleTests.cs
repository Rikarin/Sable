namespace Sable.Syntax.Tests;

/// <summary>
///     The layout rules added when the formatter first ran over the whole
///     repository, each with the input that showed it was missing.
/// </summary>
public sealed class FormatterRuleTests {
    static void AssertFormats(string source, string expected) {
        var formatted = SyntaxFormatter.Format(source);
        Assert.Equal(expected, formatted);
        Assert.Equal(formatted, SyntaxFormatter.Format(formatted));
    }

    // #448: a call to a method named 'move' stays a call; 'move (x, to: i)'
    // was the operator on a tuple.
    [Fact]
    public void ACallToAMethodNamedMoveStaysACall() =>
        AssertFormats(
            "fn f() {\n    move(child, to: target)\n}\n",
            "fn f() {\n    move(child, to: target)\n}\n");

    [Fact]
    public void ElseIfStaysOnTheLineOfTheBrace() =>
        AssertFormats(
            "fn f() {\n    if a {\n        x()\n    } else if b {\n        y()\n    }\n}\n",
            "fn f() {\n    if a {\n        x()\n    } else if b {\n        y()\n    }\n}\n");

    [Theory]
    [InlineData("let s = if x > 3 { \"big\" } else { \"small\" }")]
    [InlineData("let p = f(if a { 1 } else if b { 2 } else { 3 })")]
    [InlineData("let n = both { 1 } onFail: { 2 }")]
    [InlineData("let a = match o {\n    case let v? => v\n    default     => 0\n}")]
    public void AnIfThatGivesAValueStaysWhereTheValueGoes(string statement) => AssertFormats(statement, statement + "\n");

    [Fact]
    public void AnIfValueWrittenOnSeveralLinesKeepsThem() =>
        AssertFormats(
            "let s = if x > 3 {\n    let y = x\n    y\n} else {\n    0\n}\n",
            "let s = if x > 3 {\n    let y = x\n    y\n} else {\n    0\n}\n");

    // #542: an 'unsafe' block that gives a value stays where the value goes.
    [Theory]
    [InlineData("let z = unsafe { 3 }\n")]
    [InlineData("let p = f(unsafe { g() }) + 1\n")]
    [InlineData("let s = unsafe {\n    let y = g()\n    y + 1\n}\n")]
    [InlineData("fn f() -> Int {\n    return unsafe {\n        g()\n    }\n}\n")]
    public void AnUnsafeThatGivesAValueStaysWhereTheValueGoes(string text) => AssertFormats(text, text);

    [Fact]
    public void TheUnsafeStatementTakesItsOwnLinesAsBefore() =>
        AssertFormats("fn f() {\n    unsafe { g() }\n}\n", "fn f() {\n    unsafe {\n        g()\n    }\n}\n");

    // A colon-form case's statements are indented from its 'case', as a
    // block's are from its '{'; they were left at the case's own level.
    [Theory]
    [InlineData("match")]
    [InlineData("switch")]
    public void AColonCaseIndentsItsStatements(string keyword) =>
        AssertFormats(
            $"fn f(_ n: Int) -> Int {{\n    {keyword} n {{\n        case 0:\n        return 0\n        case 1: // one\n        let m = n\n"
            + $"        return m\n        // the rest\n        default:\n        if n < 0 {{\n        return -1\n        }}\n        return 2\n    }}\n}}\n",
            $"fn f(_ n: Int) -> Int {{\n    {keyword} n {{\n        case 0:\n            return 0\n        case 1: // one\n            let m = n\n"
            + $"            return m\n        // the rest\n        default:\n            if n < 0 {{\n                return -1\n            }}\n\n"
            + $"            return 2\n    }}\n}}\n");

    [Fact]
    public void AOneStatementCaseWrittenOnItsLineStaysThere() =>
        AssertFormats(
            "fn f(_ s: Int) {\n    switch s {\n        case 200, 201: handleOk()\n        case 404:\n        missing()\n        default: break\n    }\n}\n",
            "fn f(_ s: Int) {\n    switch s {\n        case 200, 201: handleOk()\n        case 404:\n            missing()\n        default: break\n    }\n}\n");

    [Fact]
    public void ALabelStaysWithItsLoop() =>
        AssertFormats("fn f() {\n    outer: for r in rows {\n        break outer\n    }\n}\n",
            "fn f() {\n    outer: for r in rows {\n        break outer\n    }\n}\n");

    [Theory]
    [InlineData("let a = try? read(p)")]
    [InlineData("let a = x as? Int")]
    [InlineData("let a = f(x)?.y")]
    [InlineData("let a = xs[0]?.y")]
    public void QuestionMarksSpaceAsTheyRead(string statement) => AssertFormats(statement, statement + "\n");

    [Theory]
    [InlineData("struct Box<T: ~Copyable> { }\n")]
    [InlineData("fn f<T>(_ x: T) where T: Named & ~Copyable { }\n")]
    [InlineData("struct Buf<T, N> where N > 0, N % 2 == 0 { }\n")]
    public void ConstraintsKeepTheirShape(string source) => AssertFormats(source, source);

    [Fact]
    public void ANegativeLiteralPatternKeepsItsSign() =>
        AssertFormats("fn f(_ n: Int) -> Int {\n    return match n {\n        case -1 => 0\n        default => n\n    }\n}\n",
            "fn f(_ n: Int) -> Int {\n    return match n {\n        case -1 => 0\n        default => n\n    }\n}\n");

    [Fact]
    public void AnOperatorNameStandsApartFromItsParameters() =>
        AssertFormats("struct S {\n    public operator ==(lhs: S, rhs: S) -> Bool { return true }\n}\n",
            "struct S {\n    public operator == (lhs: S, rhs: S) -> Bool { return true }\n}\n");

    [Theory]
    // A declaration's one-statement body written on one line stays there…
    [InlineData("struct S {\n    fn hash() -> Int { return 1 }\n}\n", "struct S {\n    fn hash() -> Int { return 1 }\n}\n")]
    [InlineData("struct S {\n    var n: Int { get { return 1 } }\n}\n", "struct S {\n    var n: Int { get { return 1 } }\n}\n")]
    [InlineData("fn f() {\n    guard let x = y else { return }\n}\n", "fn f() {\n    guard let x = y else { return }\n}\n")]
    [InlineData("fn f() -> String {\n    return try read(p) catch { \"\" }\n}\n", "fn f() -> String {\n    return try read(p) catch { \"\" }\n}\n")]
    // …and so does an 'if'/'else' chain of such bodies, written on one line (#203)…
    [InlineData("fn f() {\n    if a { return }\n}\n", "fn f() {\n    if a { return }\n}\n")]
    [InlineData("fn f() {\n    if a { return 1 } else if b { return 2 } else { return 3 }\n}\n",
        "fn f() {\n    if a { return 1 } else if b { return 2 } else { return 3 }\n}\n")]
    // …but a loop's block takes its own lines, and so does a body written over several,
    // a chain only part of which is on one line, and a body that holds an 'if'.
    [InlineData("fn f() {\n    while a { g() }\n}\n", "fn f() {\n    while a {\n        g()\n    }\n}\n")]
    [InlineData("fn f() {\n    return\n}\n", "fn f() {\n    return\n}\n")]
    [InlineData("fn f() {\n    if a { g() } else {\n        h()\n    }\n}\n", "fn f() {\n    if a {\n        g()\n    } else {\n        h()\n    }\n}\n")]
    [InlineData("fn f() { if a { return } }\n", "fn f() {\n    if a { return }\n}\n")]
    public void OneLineBodies(string source, string expected) => AssertFormats(source, expected);

    [Theory]
    // A type's body written on one line, of members without bodies of their own, stays there (#203)…
    [InlineData("struct P { var x: Int }\n", "struct P { var x: Int }\n")]
    [InlineData("struct Q {var x: Int;var y: Int}\n", "struct Q { var x: Int; var y: Int }\n")]
    [InlineData("enum Dir { north, south }\n", "enum Dir { north, south }\n")]
    [InlineData("union U { A, B(x: Int) }\n", "union U { A, B(x: Int) }\n")]
    [InlineData("protocol Shape { fn area() -> F64 }\n", "protocol Shape { fn area() -> F64 }\n")]
    [InlineData("extension P { fn g() -> Int { return x } }\n", "extension P { fn g() -> Int { return x } }\n")]
    [InlineData("/// A point.\n@derive(Eq)\npublic struct P { var x: Int }\n", "/// A point.\n@derive(Eq)\npublic struct P { var x: Int }\n")]
    // …and one written over several lines, or with a member that has a body, does not.
    [InlineData("enum Dir {\n    north, south\n}\n", "enum Dir {\n    north,\n    south\n}\n")]
    [InlineData("struct S { fn f() {\n    g()\n} }\n", "struct S {\n    fn f() {\n        g()\n    }\n}\n")]
    [InlineData("struct S { struct T { var x: Int } }\n", "struct S {\n    struct T { var x: Int }\n}\n")]
    public void OneLineTypes(string source, string expected) => AssertFormats(source, expected);

    [Theory]
    // A closure with a header around one expression, written on one line, stays there (#203).
    [InlineData("fn f() {\n    let ys = xs.map { x in x * 2 }\n}\n", "fn f() {\n    let ys = xs.map { x in x * 2 }\n}\n")]
    [InlineData("fn f() {\n    let ys = xs.map { (x: Int) -> Int in x * 2 }\n}\n", "fn f() {\n    let ys = xs.map { (x: Int) -> Int in x * 2 }\n}\n")]
    [InlineData("fn f() {\n    let ys = xs.map { x in\n        x * 2 }\n}\n", "fn f() {\n    let ys = xs.map { x in\n        x * 2\n    }\n}\n")]
    [InlineData("fn f() {\n    let ys = xs.map { x in return x * 2 }\n}\n", "fn f() {\n    let ys = xs.map { x in\n        return x * 2\n    }\n}\n")]
    public void OneLineClosures(string source, string expected) => AssertFormats(source, expected);

    [Fact]
    public void LinesUpTheArrowsOfARunOfArms() =>
        AssertFormats("""
                      fn f() -> Int {
                          return match d {
                              case .North => 1
                              case .East => 2
                              case .Nowhere(let reason) =>
                                  3
                              case .Up => 4
                              case .Down => 5

                              // after a blank line, a new run
                              case .Sideways => 6
                              default => 7
                          }
                      }

                      """, """
                           fn f() -> Int {
                               return match d {
                                   case .North => 1
                                   case .East  => 2
                                   case .Nowhere(let reason) =>
                                       3
                                   case .Up   => 4
                                   case .Down => 5

                                   // after a blank line, a new run
                                   case .Sideways => 6
                                   default        => 7
                               }
                           }

                           """);

    [Fact]
    public void LinesUpANestedMatchOnItsOwn() =>
        AssertFormats("""
                      fn f() -> Int {
                          return match a {
                              case 1 => match b {
                                  case 10 => 1
                                  case 2 => 2
                              }
                              case 100 => 3
                              default => 4
                          }
                      }

                      """, """
                           fn f() -> Int {
                               return match a {
                                   case 1 => match b {
                                       case 10 => 1
                                       case 2  => 2
                                   }
                                   case 100 => 3
                                   default  => 4
                               }
                           }

                           """);

    [Fact]
    public void AClosureHeaderStaysOnTheBracesLine() =>
        AssertFormats("fn f() {\n    let n = reduced(xs, 0) { total, x in\n        total + x\n    }\n}\n",
            "fn f() {\n    let n = reduced(xs, 0) { total, x in\n        total + x\n    }\n}\n");

    [Fact]
    public void KeepsTheAuthorsBreaksInAStructLiteral() {
        const string source = "fn f() -> P {\n    return P {\n        x: 1,\n        y: 2,\n    }\n}\n";
        AssertFormats(source, source);
    }

    [Fact]
    public void KeepsTheAuthorsBreaksInAnArgumentList() {
        const string source = "fn f() {\n    g(\n        1,\n        2\n    )\n}\n";
        AssertFormats(source, source);
    }

    [Fact]
    public void IndentsAContinuationOnce() =>
        AssertFormats("fn f() {\n    let s = cond\n    ? a\n            : b\n    h()\n}\n",
            "fn f() {\n    let s = cond\n        ? a\n        : b\n    h()\n}\n");

    [Fact]
    public void AContinuedConditionDoesNotIndentTheBody() =>
        AssertFormats("fn f() {\n    if a &&\n        b {\n        g()\n    }\n}\n",
            "fn f() {\n    if a &&\n        b {\n        g()\n    }\n}\n");

    [Fact]
    public void AnInoutArgumentIsSpacedLikeAnyOther() =>
        AssertFormats("fn f() {\n    g(&a,&b, into:&c)\n}\n", "fn f() {\n    g(&a, &b, into: &c)\n}\n");

    [Fact]
    public void KeepsABlankLineAfterAComment() =>
        AssertFormats("module M\n\n// note\n\nfn f() { }\n", "module M\n\n// note\n\nfn f() { }\n");

    /// <summary>A closure that is another's only statement is indented from its own line (#336).</summary>
    [Theory]
    [InlineData("each { x in\n    print(x)\n    print(x)\n}")]
    [InlineData("each {\n    print(1)\n    print(2)\n}")]
    [InlineData("each { x in\n    if x > 1 {\n        print(x)\n    }\n}")]
    [InlineData("run {\n    each { x in\n        print(x)\n        print(x)\n    }\n}")]
    [InlineData("try first\n    .second")]
    public void AClosuresOnlyStatementIsIndentedFromItsLine(string statement) {
        var inner = statement.Replace("\n", "\n        ", StringComparison.Ordinal);
        var source = $"module M\n\nfn f() {{\n    run {{\n        {inner}\n    }}\n}}\n";
        AssertFormats(source, source);

        // Wherever it was written.
        var flat = string.Join("\n", source.Split('\n').Select(static l => l.TrimStart()));
        AssertFormats(flat, source);
    }

    // ---- Blank lines around a body -----------------------------------------

    /// <summary>
    ///     A statement that closed an indented body is followed by a blank line,
    ///     whether or not the author left one.
    /// </summary>
    [Theory]
    [InlineData("if a {\n        g()\n    }")]
    [InlineData("for x in xs {\n        g(x)\n    }")]
    [InlineData("while a {\n        g()\n    }")]
    [InlineData("repeat {\n        g()\n    } while a")]
    [InlineData("defer {\n        g()\n    }")]
    [InlineData("if a {\n        g()\n    } else {\n        h()\n    }")]
    [InlineData("each { x in\n        g(x)\n    }")]
    [InlineData("match a {\n        case 0 => g()\n        case _ => h()\n    }")]
    public void AStatementThatClosesABodyIsFollowedByABlankLine(string statement) {
        AssertFormats($"fn f() {{\n    {statement}\n    done()\n}}\n", $"fn f() {{\n    {statement}\n\n    done()\n}}\n");

        // One blank line, not the two the author left.
        AssertFormats($"fn f() {{\n    {statement}\n\n\n    done()\n}}\n", $"fn f() {{\n    {statement}\n\n    done()\n}}\n");
    }

    /// <summary>
    ///     Nothing is required after a statement whose braces stayed on one
    ///     line: there is no body for the blank line to be after.
    /// </summary>
    [Theory]
    [InlineData("if a { return }")]
    [InlineData("let ys = xs.map { $0 * 2 }")]
    [InlineData("guard let x = y else { return }")]
    public void AStatementThatKeepsItsBracesOnOneLineRequiresNothing(string statement) {
        var source = $"fn f() {{\n    {statement}\n    done()\n}}\n";
        AssertFormats(source, source);
    }

    /// <summary>
    ///     The requirement is the following statement's, so a brace that nothing
    ///     follows pays it: a body's own '}' and a 'case' label take no blank
    ///     line above them.
    /// </summary>
    [Fact]
    public void NothingIsRequiredBeforeABraceOrACase() {
        const string body = "fn f() {\n    if a {\n        g()\n    }\n}\n";
        AssertFormats(body, body);

        const string cases = "fn f() {\n    match a {\n        case 0 => {\n            g()\n        }\n        case _ => h()\n    }\n}\n";
        AssertFormats(cases, cases);
    }

    /// <summary>The blank line goes above a comment that hangs from the statement below it.</summary>
    [Fact]
    public void TheRequiredBlankLineGoesAboveAComment() =>
        AssertFormats("fn f() {\n    if a {\n        g()\n    }\n    // why\n    done()\n}\n",
            "fn f() {\n    if a {\n        g()\n    }\n\n    // why\n    done()\n}\n");

    /// <summary>
    ///     A body does not open on a blank line, whatever the author left after
    ///     the brace; the gap before its '}' was never kept.
    /// </summary>
    [Theory]
    [InlineData("fn f() {\n\n    g()\n\n}\n", "fn f() {\n    g()\n}\n")]
    [InlineData("fn f() {\n\n\n    g()\n}\n", "fn f() {\n    g()\n}\n")]
    [InlineData("struct S {\n\n    var a: Int\n}\n", "struct S {\n    var a: Int\n}\n")]
    [InlineData("fn f() {\n    each { x in\n\n        g(x)\n    }\n}\n", "fn f() {\n    each { x in\n        g(x)\n    }\n}\n")]
    public void ABodyDoesNotOpenOrCloseOnABlankLine(string source, string expected) => AssertFormats(source, expected);

    /// <summary>A comment is the first thing in a body like any other, and takes no blank line above it.</summary>
    [Fact]
    public void ABodyDoesNotOpenOnABlankLineAboveAComment() =>
        AssertFormats("fn f() {\n\n    // first\n    g()\n}\n", "fn f() {\n    // first\n    g()\n}\n");

    // ---- Blank lines around a member ---------------------------------------

    /// <summary>A member that reads as a paragraph of its own is separated from its neighbours.</summary>
    [Theory]
    [InlineData("fn m() -> Int {\n        return 1\n    }")]
    [InlineData("var total: Int {\n        get {\n            return 1\n        }\n    }")]
    [InlineData("let table = [\n        1,\n        2,\n    ]")]
    [InlineData("struct Inner { var x: Int }")]
    [InlineData("enum Dir { north, south }")]
    public void AMemberThatIsAParagraphIsSeparated(string member) {
        AssertFormats($"struct S {{\n    var a: Int\n    {member}\n    var b: Int\n}}\n",
            $"struct S {{\n    var a: Int\n\n    {member}\n\n    var b: Int\n}}\n");

        // One blank line, not the three the author left.
        AssertFormats($"struct S {{\n    var a: Int\n\n\n\n    {member}\n\n\n\n    var b: Int\n}}\n",
            $"struct S {{\n    var a: Int\n\n    {member}\n\n    var b: Int\n}}\n");
    }

    /// <summary>
    ///     Members that each came out on one line stay as tight as they were
    ///     written, whether or not they have braces.
    /// </summary>
    [Fact]
    public void OneLineMembersStayTight() {
        const string source = "struct S {\n    var a: Int\n    let b = 1\n    var c: Int { get }\n"
                              + "    var d: Bool => self.a == 0\n    fn e() -> Int { return a }\n    fn f() { }\n}\n";
        AssertFormats(source, source);

        // And are not pushed apart when the author wrote them apart either.
        AssertFormats("struct S {\n    var a: Int\n\n    let b = 1\n}\n", "struct S {\n    var a: Int\n\n    let b = 1\n}\n");
    }

    /// <summary>
    ///     A one-line member's own documentation takes the blank line above it,
    ///     and the blank goes above the comment rather than under it. The member
    ///     below such a one is still tight against it.
    /// </summary>
    [Fact]
    public void DocumentationTakesTheBlankLineAboveAMember() =>
        AssertFormats("struct S {\n    var a: Int\n    /// How many.\n    var count: Int\n    var b: Int\n}\n",
            "struct S {\n    var a: Int\n\n    /// How many.\n    var count: Int\n    var b: Int\n}\n");

    /// <summary>An attribute belongs to its member, so the blank line goes above the attribute.</summary>
    [Fact]
    public void TheBlankLineGoesAboveAnAttribute() =>
        AssertFormats("struct S {\n    var a: Int\n    @inline\n    fn m() -> Int {\n        return a\n    }\n}\n",
            "struct S {\n    var a: Int\n\n    @inline\n    fn m() -> Int {\n        return a\n    }\n}\n");

    /// <summary>The module header and the import list are boundaries; within the list nothing is required.</summary>
    [Fact]
    public void TheModuleHeaderAndTheImportListAreBoundaries() =>
        AssertFormats("module M\nimport A\nimport B\nfn f() { }\n", "module M\n\nimport A\nimport B\n\nfn f() { }\n");

    /// <summary>A member's rule does not reach into a body: statements have their own.</summary>
    [Fact]
    public void AMembersRuleDoesNotReachItsFirstStatement() =>
        AssertFormats("fn f() {\n    let a = 1\n    let b = 2\n}\n", "fn f() {\n    let a = 1\n    let b = 2\n}\n");

    /// <summary>
    ///     Every branch of an '#if' is formatted alike whichever is active, so
    ///     the text does not depend on the host 'sable fmt' runs on (#416): the
    ///     inactive ones are written verbatim, a directive inside one among
    ///     them, and no blank line is asked for across a directive.
    /// </summary>
    [Fact]
    public void EveryBranchOfAnIfIsFormattedAlikeWhicheverIsActive() {
        const string source = """
            struct Platform {
                /// The operating system.
                #if os(macos)
                public const os: String = "macos"
                #elseif os(linux)
                public const os: String = "linux"

                #elseif os(windows)
                public const os: String = "windows"
                #else
                public const os: String = "unknown"
                #endif
                /// The architecture.
                #if arch(arm64)
                public const arch: String = "arm64"
                #elseif arch(x86_64)
                fn arch() -> String {
                    return "x86_64"
                }
                #endif
                var tail: Int
            }

            fn f() {
                #if os(macos)
                if c {
                    g()
                }
                #elseif os(windows)
                g()
                #endif
                h()
                #if arch(arm64)
                h()
                #else
                if c {
                    g()
                }
                #endif
                g()
            }

            #if os(macos) || os(linux)
            fn nested() {
                #if os(linux)
                g()
                #elseif arch(arm64)
                if c {
                    g()
                }
                #else
                h()
                #endif
            }
            #endif

            """;

        var outputs = new List<string>();
        foreach (var os in new[] { "macos", "windows", "linux" }) {
            foreach (var arch in new[] { "arm64", "x86_64" }) {
                var options = ParseOptions.Default with { TargetOs = os, TargetArch = arch };
                var formatted = SyntaxFormatter.Format(source, options);
                Assert.Equal(formatted, SyntaxFormatter.Format(formatted, options));
                outputs.Add(formatted);
            }
        }

        Assert.All(outputs, output => Assert.Equal(source, output));
    }
}
