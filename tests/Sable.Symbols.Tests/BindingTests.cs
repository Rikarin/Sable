namespace Sable.Symbols.Tests;

public sealed class BindingTests {
    /// <summary>Binds a function body and reports the type of its last expression.</summary>
    static string TypeOfLast(string body, string extra = "") {
        var source = TestSource.Probe(body, extra);
        var compilation = Compilation.Create(source);
        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);

        var errors = compilation.GetAllDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.True(
            errors.Count == 0,
            string.Join("\n", errors.Select(static e => $"{e.Id}: {e.Message}"))
        );

        // The type of the last binding's initialiser, or of the last
        // expression statement.
        ExpressionSyntax? last = tree.Root.DescendantNodes()
            .OfType<LocalDeclarationStatementSyntax>()
            .LastOrDefault()
            ?.Declarator.Initializer?.Value;

        last ??= tree.Root.DescendantNodes()
            .OfType<ExpressionStatementSyntax>()
            .LastOrDefault()
            ?.Expression;

        Assert.NotNull(last);

        var type = model.GetTypeOf(last!);
        Assert.NotNull(type);
        return type!.ToDisplayString();
    }

    static IReadOnlyList<Diagnostic> ErrorsIn(string body, string extra = "") {
        var source = TestSource.Probe(body, extra);
        var compilation = Compilation.Create(source);
        return [
            ..compilation.GetAllDiagnostics()
                .Where(static d => d.Severity == DiagnosticSeverity.Error)
        ];
    }

    static void AssertClean(string body, string extra = "") {
        var errors = ErrorsIn(body, extra);
        Assert.True(
            errors.Count == 0,
            string.Join("\n", errors.Select(static e => $"{e.Id}: {e.Message} {e.Span}"))
        );
    }

    // ---- Literals and locals ----------------------------------------------

    [Theory]
    [InlineData("let x = 1", "Int")]
    [InlineData("let x = 1.5", "F64")]
    [InlineData("let x = true", "Bool")]
    [InlineData("let x = \"s\"", "String")]
    [InlineData("let x = 'c'", "Char")]
    [InlineData("let x: U8 = 1", "U8")]
    [InlineData("let x: F32 = 2", "F32")]
    public void BindsLiterals(string body, string expected) => Assert.Equal(expected, TypeOfLast(body));

    [Fact]
    public void ALocalKeepsItsType() {
        Assert.Equal("Int", TypeOfLast("let x = 1\nlet y = x"));
        Assert.Equal("Int", TypeOfLast("var x: Int = 1\nx"));
    }

    [Fact]
    public void AnUnknownNameIsReported() =>
        Assert.Contains(ErrorsIn("let x = nope"), static e => e.Code == ErrorCode.ERR_NameNotFound);

    [Fact]
    public void ALocalWithoutTypeOrValueIsReported() =>
        Assert.Contains(ErrorsIn("var x"), static e => e.Code == ErrorCode.ERR_CannotInferType);

    [Fact]
    public void ShadowingInTheSameScopeIsReported() =>
        Assert.Contains(
            ErrorsIn("let x = 1\nlet x = 2"),
            static e => e.Code == ErrorCode.ERR_DuplicateDeclaration
        );

    [Fact]
    public void ShadowingInANestedScopeIsAllowed() => AssertClean("let x = 1\nif true {\n    let x = 2\n}");

    // ---- Operators ---------------------------------------------------------

    [Theory]
    [InlineData("let v = 1 + 2", "Int")]
    [InlineData("let v = 1.0 * 2.0", "F64")]
    [InlineData("let v = 1 < 2", "Bool")]
    [InlineData("let v = 1 == 2", "Bool")]
    [InlineData("let v = true && false", "Bool")]
    [InlineData("let v = \"a\" + \"b\"", "String")]
    [InlineData("let v = 1 << 2", "Int")]
    [InlineData("let v = -1", "Int")]
    [InlineData("let v = !true", "Bool")]
    [InlineData("let v = ~1", "Int")]
    public void BindsOperators(string body, string expected) => Assert.Equal(expected, TypeOfLast(body));

    [Fact]
    public void ALiteralTakesTheOtherOperandsType() => Assert.Equal("U8", TypeOfLast("let a: U8 = 1\nlet v = a + 2"));

    [Theory]
    [InlineData("let v: U128 = 1 << 127", "U128")]
    [InlineData("let v: U64 = 1 + 2 * 3", "U64")]
    [InlineData("let v: F64 = 1 / 4", "F64")]
    [InlineData("let v: I8? = 3 & 5", "I8?")]
    [InlineData("let c = true\nlet v: U128 = c ? 1 << 100 : 0", "U128")]
    public void LiteralOperandsTakeTheTypeTheContextAsks(string body, string expected) =>
        Assert.Equal(expected, TypeOfLast(body));

    [Theory]
    [InlineData("let a: U128 = 5\nlet v = a & ~(1 << 127)", "U128")]
    [InlineData("let v: I8 = -(1 + 2)", "I8")]
    [InlineData("let v: U8 = ~0", "U8")]
    public void APrefixOperatorPassesTheContextsTypeToItsOperand(string body, string expected) =>
        Assert.Equal(expected, TypeOfLast(body));

    // ---- Literals as arguments -------------------------------------------------

    const string Takers = """
                          fn wide(_ x: U128) -> U128 { return x }
                          fn byte(_ x: U8) -> U8 { return x }
                          fn bytes(_ xs: U8[:]) -> Int { return xs.count }
                          fn twice(_ x: Int) -> Int { return x * 2 }
                          fn twice(_ x: U128) -> U128 { return x * 2 }
                          fn same<T>(_ x: T) -> T { return x }
                          """;

    [Theory]
    [InlineData("let v = wide(29 << 112)", "U128")]
    [InlineData("let v = wide((1 + 2) * 3 << 100)", "U128")]
    [InlineData("let v = byte((200 + 55))", "U8")]
    [InlineData("let v = U128(1 << 100)", "U128")]
    [InlineData("let v = twice(1 << 3)", "Int")]
    [InlineData("let v = same(1 << 3)", "Int")]
    public void LiteralsAloneInAnArgumentTakeTheParametersType(string body, string expected) =>
        Assert.Equal(expected, TypeOfLast(body, Takers));

    [Fact]
    public void ALiteralArgumentStillHasToFitTheParameter() =>
        Assert.Contains(ErrorsIn("let v = byte(300 + 1)", Takers), static e => e.Code == ErrorCode.ERR_IntegerDoesNotFit);

    [Fact]
    public void ALiteralArgumentThatFitsNoOverloadIsStillReported() =>
        Assert.NotEmpty(ErrorsIn("let v = byte(1.5 * 2)", Takers));

    [Theory]
    [InlineData("let version: U8 = 3\nlet v = bytes([0x54, 0x5A, version])", "Int")]
    [InlineData("let version: U8 = 3\nlet v = [0x54, 1 << 3, version]", "U8[]")]
    [InlineData("let version: U8 = 3\nlet v = [version, 0xFF]", "U8[]")]
    public void ArrayLiteralsElementsTakeTheTypeOfTheOthersOrTheParameter(string body, string expected) =>
        Assert.Equal(expected, TypeOfLast(body, Takers));

    [Fact]
    public void AnArrayLiteralsLiteralThatDoesNotFitItsElementTypeIsReported() =>
        Assert.NotEmpty(ErrorsIn("let version: U8 = 3\nlet v = [300, version]", Takers));

    [Fact]
    public void AnArrayOfUnrelatedElementsIsStillReported() =>
        Assert.Contains(
            ErrorsIn("let s = \"a\"\nlet v = [s, 1]", Takers),
            static e => e.Code == ErrorCode.ERR_InconsistentArrayElements
        );

    // ---- An argument's parts typed by the parameter's (#387, #388, #391) ----

    const string Parts = """
                         enum Rule { NonZero, EvenOdd }
                         enum Mode { Fast, Slow }
                         fn mark(_ t: (String, Rule)) -> Int { return 1 }
                         fn mark(_ t: (String, Mode)) -> String { return "mode" }
                         fn marks(_ ts: (String, Rule)[:]) -> Int { return ts.count }
                         fn byte(_ x: U8) -> U8 { return x }
                         fn twice(_ x: Int) -> Int { return x * 2 }
                         fn twice(_ x: U128) -> U128 { return x * 2 }
                         fn rows(_ xs: U8[>..][>..]) -> U8 { return xs[0][0] }
                         fn rows(_ xs: String[:][:]) -> String { return xs[0][0] }
                         fn cube(_ xs: U8[>..][>..][>..]) -> Int { return xs.count }
                         fn note(_ t: (String, String?, Int)) -> Int { return t.2 }
                         """;

    [Theory]
    // #387: an implicit member in a tuple takes its element's type.
    [InlineData("let name = \"a\"\nvar shapes: (String, Rule)[>..] = []\nshapes.append((name, .NonZero))\nlet v = shapes[0].1", "Rule")]
    [InlineData("let name = \"a\"\nlet v = mark((name, .EvenOdd))", "Int")]
    [InlineData("let name = \"a\"\nlet v = mark((name, .Slow))", "String")]
    [InlineData("let name = \"a\"\nlet v = marks([(name, .NonZero), (name, .EvenOdd)])", "Int")]
    // #388: a conditional of literals takes the type wanted.
    [InlineData("let c = 1\nvar bytes: U8[>..] = []\nbytes.append(contentsOf: [U8(c + 1), c == 0 ? 0x00 : 0x11])\nlet v = bytes", "U8[>..]")]
    [InlineData("let c = 1\nlet v = byte(c == 0 ? 7 : 9)", "U8")]
    [InlineData("let c = 1\nlet v = twice(c == 0 ? 7 : 9)", "Int")]
    [InlineData("let c = 1\nlet v: U8 = c == 0 ? 0xF0 : 0x0F", "U8")]
    [InlineData("let c = 1\nlet v: U8[>..] = [c == 0 ? 1 : 2, 3]", "U8[>..]")]
    // #391: an array literal of array literals, at every depth.
    [InlineData("let v = rows([[0x42, 0x43]])", "U8")]
    [InlineData("let v = rows([[\"a\"]])", "String")]
    [InlineData("let v = cube([[[1, 2], [3]], [[4]]])", "Int")]
    [InlineData("let v: U8[>..][>..] = [[1, 2], [3]]", "U8[>..][>..]")]
    [InlineData("let v: U8[>..][>..][>..] = [[[1]], [[2, 3]]]", "U8[>..][>..][>..]")]
    // 'none' in a tuple is the optional its element is.
    [InlineData("let v = note((\"a\", none, 1))", "Int")]
    [InlineData("var found: (String, String?, Int)[>..] = []\nfound.append((\"a\", none, 1))\nlet v = found[0].1", "String?")]
    public void AnArgumentsPartsTakeTheirTypesFromTheParameters(string body, string expected) =>
        Assert.Equal(expected, TypeOfLast(body, Parts));

    [Theory]
    [InlineData("let v = byte(true ? 1 : 300)")]
    [InlineData("let v = rows([[300]])")]
    [InlineData("let v = cube([[[1, 256]]])")]
    public void APartTypedByTheParameterStillHasToFitIt(string body) =>
        Assert.Contains(ErrorsIn(body, Parts), static e => e.Code == ErrorCode.ERR_IntegerDoesNotFit);

    [Theory]
    [InlineData("let x = 1\nlet v = byte(true ? x : 1)")]
    [InlineData("let x = 1\nlet v = rows([[x, 1]])")]
    [InlineData("let name = \"a\"\nlet v = marks([(name, .Fast)])")]
    [InlineData("let name = \"a\"\nlet v = mark((name, .Missing))")]
    [InlineData("let name = \"a\"\nlet v = mark((name, .NonZero, 1))")]
    [InlineData("let v = mark((\"a\", none))")]
    public void APartOfAnotherTypeIsStillRefused(string body) =>
        Assert.NotEmpty(ErrorsIn(body, Parts));

    [Fact]
    public void AComparisonsOperandsDoNotTakeItsContextsType() =>
        Assert.Equal("Bool", TypeOfLast("let v: Bool = 1 < 2"));

    [Fact]
    public void MixingNumericTypesIsReported() =>
        Assert.Contains(
            ErrorsIn("let a: U8 = 1\nlet b: I32 = 2\nlet v = a + b"),
            static e => e.Code == ErrorCode.ERR_OperatorNotDefined
        );

    [Fact]
    public void AnOperatorOnTheWrongTypeIsReported() =>
        Assert.Contains(
            ErrorsIn("let v = true + true"),
            static e => e.Code == ErrorCode.ERR_OperatorNotDefined
        );

    [Fact]
    public void BindsAUserDefinedOperator() {
        const string extra = """
                             struct Money {
                                 var cents: I64
                                 operator + (a: Money, b: Money) -> Money {
                                     return Money { cents: a.cents + b.cents }
                                 }
                             }
                             """;

        Assert.Equal("Money", TypeOfLast("let a: Money\nlet b: Money\nlet v = a + b", extra));
    }

    // ---- Optionals ---------------------------------------------------------

    [Fact]
    public void WrapsIntoAnOptional() => Assert.Equal("Int?", TypeOfLast("let x: Int? = 1"));

    [Fact]
    public void CoalesceUnwraps() => Assert.Equal("Int", TypeOfLast("let a: Int? = 1\nlet v = a ?? 0"));

    [Fact]
    public void CoalesceOnANonOptionalIsReported() =>
        Assert.Contains(
            ErrorsIn("let a = 1\nlet v = a ?? 0"),
            static e => e.Code == ErrorCode.ERR_NotOptional
        );

    [Fact]
    public void ForceUnwrapRemovesTheOptional() => Assert.Equal("Int", TypeOfLast("let a: Int? = 1\nlet v = a!"));

    [Fact]
    public void OptionalBindingUnwraps() => AssertClean("let a: Int? = 1\nif let b = a {\n    let c: Int = b\n}");

    // ---- Members and calls -------------------------------------------------

    [Fact]
    public void BindsFieldAccess() {
        const string extra = "struct Point { var x: Int\n var y: Int }";
        Assert.Equal("Int", TypeOfLast("let p: Point\nlet v = p.x", extra));
    }

    [Fact]
    public void AnUnknownMemberIsReported() {
        const string extra = "struct Point { var x: Int }";
        Assert.Contains(
            ErrorsIn("let p: Point\nlet v = p.nope", extra),
            static e => e.Code == ErrorCode.ERR_NameNotFound
        );
    }

    [Fact]
    public void BindsACall() {
        const string extra = "fn twice(_ n: Int) -> Int { return n }";
        Assert.Equal("Int", TypeOfLast("let v = twice(21)", extra));
    }

    [Fact]
    public void BindsAMethodCall() {
        const string extra = """
                             struct Counter {
                                 var n: Int
                                 fn next() -> Int { return n }
                             }
                             """;
        Assert.Equal("Int", TypeOfLast("let c: Counter\nlet v = c.next()", extra));
    }

    [Fact]
    public void ChoosesTheRightOverload() {
        const string extra = """
                             fn f(_ a: Int) -> Int { return a }
                             fn f(_ a: String) -> Bool { return true }
                             """;

        Assert.Equal("Int", TypeOfLast("let v = f(1)", extra));
        Assert.Equal("Bool", TypeOfLast("""let v = f("s")""", extra));
    }

    [Fact]
    public void NoMatchingOverloadIsReported() {
        const string extra = "fn f(_ a: Int) -> Int { return a }";
        Assert.Contains(
            ErrorsIn("let v = f(true)", extra),
            static e => e.Code == ErrorCode.ERR_NoMatchingOverload
        );
    }

    [Fact]
    public void WrongArgumentCountIsReported() {
        const string extra = "fn f(_ a: Int) -> Int { return a }";
        Assert.Contains(
            ErrorsIn("let v = f(1, 2)", extra),
            static e => e.Code == ErrorCode.ERR_NoMatchingOverload
        );
    }

    [Fact]
    public void ArgumentLabelsAreChecked() {
        const string extra = "fn relocate(from source: Int, to dest: Int) { }";
        AssertClean("relocate(from: 1, to: 2)", extra);

        Assert.Contains(
            ErrorsIn("relocate(wrong: 1, to: 2)", extra),
            static e => e.Code == ErrorCode.ERR_NoMatchingOverload
        );
    }

    /// <summary>The spec's 'fn build(in r: region)' is called 'build(in: a)'.</summary>
    [Fact]
    public void InIsAnArgumentLabel() {
        const string extra = "fn build(in r: region, _ n: Int) -> Int { return n }";
        AssertClean("region a {\n    let n = build(in: a, 1)\n}", extra);

        Assert.Contains(
            ErrorsIn("region a {\n    let n = build(r: a, 1)\n}", extra),
            static e => e.Code == ErrorCode.ERR_NoMatchingOverload
        );
    }

    [Fact]
    public void DefaultedParametersMayBeOmitted() {
        const string extra = "fn connect(host: String, port: Int = 443) { }";
        AssertClean("""connect(host: "a")""", extra);
    }

    /// <summary>An empty array argument takes its type from the parameter.</summary>
    [Fact]
    public void AnEmptyArrayArgumentTakesTheParametersType() =>
        AssertClean("let n = count([])", "fn count(_ items: String[>..]) -> Int { return items.count }");

    /// <summary>An empty dictionary argument takes its type from the parameter, as '[]' does (#352).</summary>
    [Fact]
    public void AnEmptyDictionaryArgumentTakesTheParametersType() {
        const string extra = "fn f(environment: [String: String]) -> Int { return environment.count }";
        AssertClean("let n = f(environment: [:])", extra);
        AssertClean("let n = f(environment: ([:]))", extra);
        Assert.Equal("Int", TypeOfLast("let n = f(environment: [:])", extra));
    }

    /// <summary>A generic dictionary parameter's key and value are inferred from other arguments, and '[:]' is of them.</summary>
    [Fact]
    public void AnEmptyDictionaryArgumentTakesAGenericParametersInferredType() =>
        Assert.Equal(
            "Dictionary<String, Int>",
            TypeOfLast(
                "let d = merged([:], \"a\", 1)",
                "fn merged<K: Hashable, V>(_ base: [K: V], _ key: K, _ value: V) -> [K: V] {\n    var d = base\n    d[key] = value\n    return d\n}"
            )
        );

    /// <summary>Inside interpolation too.</summary>
    [Fact]
    public void AnEmptyDictionaryArgumentInInterpolationTakesTheParametersType() =>
        AssertClean(
            "let s = \"n=\\(f(environment: [:]))\"",
            "fn f(environment: [String: String]) -> Int { return environment.count }"
        );

    /// <summary>Where no parameter takes a dictionary, '[:]' is still reported.</summary>
    [Fact]
    public void AnEmptyDictionaryWhereNoDictionaryGoesIsReported() =>
        Assert.NotEmpty(ErrorsIn("let n = f([:])", "fn f(_ xs: Int[]) -> Int { return xs.count }"));

    /// <summary>
    ///     An array literal bends to the parameter's element type if its
    ///     elements are literals: one with an Int variable in it stays an
    ///     array of Int, which was once passed on as bytes.
    /// </summary>
    [Fact]
    public void AnArrayLiteralOfTypedElementsKeepsTheirType() {
        const string extra = "fn bytes(_ items: U8[:]) -> Int { return items.count }";
        AssertClean("let n = bytes([1, 2 + 3, -0])", extra);
        AssertClean("let x: U8 = 1\nlet n = bytes([x, 2])", extra);
        // A conditional of literals is typed by the element, as a literal is (#388).
        AssertClean("let x = \"a\".count\nlet n = bytes([x > 2 ? 1 : 0])", extra);
        foreach (var literal in (string[])["[x]", "[x, 1]", "[1, x]", "[x > 2 ? x : 0]"]) {
            Assert.Contains(
                ErrorsIn($"let x = \"a\".count\nlet n = bytes({literal})", extra),
                static e => e.Code == ErrorCode.ERR_NoMatchingOverload
            );
        }
    }

    /// <summary>
    ///     An array literal in an arm of '?:' or of a 'match' is typed by the
    ///     fixed-size array wanted, as one alone is (#434); one of another
    ///     count is still refused.
    /// </summary>
    [Fact]
    public void AnArrayLiteralInAnArmIsTheFixedArrayWanted() {
        const string extra = """
            fn widths(_ wide: Bool) -> Int[4] {
                var made: Int[4] = [0, 0, 0, 0]
                made = wide ? [3, 1, 1, 1] : [2, 1, 1, 1]
                return wide ? made : [0, 0, 0, 0]
            }

            fn pick(_ n: U64) -> F64[4] {
                return match n {
                    case 0 => [1, 0, 0, 0]
                    case _ => [0, 0, 0, 1]
                }
            }
            """;
        AssertClean("let w = widths(true)\nlet p = pick(0)", extra);
        AssertClean("let x = \"a\".count\nlet w: Int[2] = x > 1 ? [1, 2] : x > 0 ? [3, 4] : [5, 6]");
        Assert.Contains(
            ErrorsIn("let x = \"a\".count\nlet w: Int[2] = x > 1 ? [1, 2] : [3]"),
            static e => e.Message.Contains("holds exactly 2 elements", StringComparison.Ordinal)
        );
        Assert.Contains(
            ErrorsIn("let x = \"a\".count\nlet w: Int[2] = match x {\n    case 0 => [1, 2]\n    case _ => [3, 4, 5]\n}"),
            static e => e.Message.Contains("holds exactly 2 elements", StringComparison.Ordinal)
        );
    }

    /// <summary>A label may pass over parameters with defaults, never over one without.</summary>
    [Fact]
    public void ALabelMayPassOverDefaultedParametersOnly() {
        const string extra = "fn connect(host: String, port: Int = 443, secure: Bool, timeout: Int = 30) { }";
        AssertClean("""connect(host: "a", secure: true)""", extra);
        AssertClean("""connect(host: "a", secure: true, timeout: 5)""", extra);
        AssertClean("""connect(host: "a", port: 80, secure: true, timeout: 5)""", extra);
        Assert.Contains(
            ErrorsIn("""connect(host: "a", timeout: 5)""", extra),
            static e => e.Code == ErrorCode.ERR_NoMatchingOverload
        );
    }

    /// <summary>A variadic parameter's label goes on its first element, and only there (SYNTAX.md §5).</summary>
    [Fact]
    public void ALabelledVariadicTakesItsLabelOnce() {
        const string extra = "fn sum(of values: Int...) -> Int { return 0 }\nfn join(_ sep: String, items: Int...) { }";
        AssertClean("let s = sum(of: 1, 2, 3)", extra);
        AssertClean("let s = sum(of: 1)", extra);
        AssertClean("let s = sum()", extra);
        AssertClean("""join(",", items: 1, 2)""", extra);
        Assert.Contains(
            ErrorsIn("let s = sum(of: 1, of: 2)", extra),
            static e => e.Code == ErrorCode.ERR_NoMatchingOverload && e.Message.Contains("another element of 'values'")
        );
        Assert.Contains(
            ErrorsIn("let s = sum(1, 2)", extra),
            static e => e.Code == ErrorCode.ERR_NoMatchingOverload && e.Message.Contains("needs the label 'of:'")
        );
    }

    /// <summary>A variadic parameter may have others after it: a label ends its elements, and nothing follows the last (#340).</summary>
    [Fact]
    public void AVariadicParameterMayHaveDefaultedOnesAfterIt() {
        const string extra = "fn f(_ xs: Int..., file: String = #file, line: Int = #line) -> Int { return 0 }";
        AssertClean("let a = f(1, 2, 3)", extra);
        AssertClean("let a = f()", extra);
        AssertClean("let a = f(1, line: 2)", extra);
        AssertClean("let a = f(file: \"x\")", extra);
        Assert.Contains(
            ErrorsIn("let a = g(1, file: \"x\", 2)", "fn g(_ xs: Int..., file: String = #file) { }"),
            static e => e.Code == ErrorCode.ERR_NoMatchingOverload && e.Message.Contains("it takes 2 arguments, and this passes 3")
        );
    }

    [Fact]
    public void CallingSomethingUncallableIsReported() =>
        Assert.Contains(
            ErrorsIn("let a = 1\nlet v = a()"),
            static e => e.Code == ErrorCode.ERR_NotCallable
        );

    // ---- Aggregates --------------------------------------------------------

    [Fact]
    public void BindsTuples() => Assert.Equal("(Int, String)", TypeOfLast("""let v = (1, "s")"""));

    [Fact]
    public void BindsNamedTuples() => Assert.Equal("(q: Int, r: Int)", TypeOfLast("let v = (q: 1, r: 2)"));

    [Fact]
    public void BindsArrays() => Assert.Equal("Int[]", TypeOfLast("let v = [1, 2, 3]"));

    [Fact]
    public void InconsistentArrayElementsAreReported() =>
        Assert.Contains(
            ErrorsIn("""let v = [1, "s"]"""),
            static e => e.Code == ErrorCode.ERR_InconsistentArrayElements
        );

    [Fact]
    public void IndexingAnArrayYieldsItsElement() => Assert.Equal("Int", TypeOfLast("let xs = [1, 2]\nlet v = xs[0]"));

    [Fact]
    public void IndexingADictionaryYieldsAnOptional() =>
        Assert.Equal("Int?", TypeOfLast("let d: [String: Int]\nlet v = d[\"a\"]"));

    [Fact]
    public void IndexingSomethingElseIsReported() =>
        Assert.Contains(
            ErrorsIn("let a = 1\nlet v = a[0]"),
            static e => e.Code == ErrorCode.ERR_NotIndexable
        );

    // ---- Statements --------------------------------------------------------

    [Fact]
    public void AConditionMustBeBoolean() =>
        Assert.Contains(ErrorsIn("if 1 { }"), static e => e.Code == ErrorCode.ERR_TypeMismatch);

    [Fact]
    public void BindsLoops() {
        AssertClean("while true { }");
        AssertClean("repeat { } while true");
        AssertClean("let xs = [1, 2]\nfor x in xs {\n    let y: Int = x\n}");
    }

    [Fact]
    public void BreakOutsideALoopIsReported() =>
        Assert.Contains(ErrorsIn("break"), static e => e.Code == ErrorCode.ERR_NoEnclosingLoop);

    [Fact]
    public void IteratingSomethingUniterableIsReported() =>
        Assert.Contains(ErrorsIn("for x in true { }"), static e => e.Code == ErrorCode.ERR_NotIterable);

    [Fact]
    public void AssignmentRequiresAMutableTarget() {
        AssertClean("var x = 1\nx = 2");
        Assert.Contains(
            ErrorsIn("let x = 1\nx = 2"),
            static e => e.Code == ErrorCode.ERR_NotAssignable
        );
    }

    const string Holders = """
                           class Box {
                               let size: Int
                               init(size: Int) { self.size = size }
                               fn grow() { self.size = size + 1 }
                           }

                           actor Keeper {
                               private let limit: Int
                               init(limit: Int) { self.limit = limit }
                           }
                           """;

    [Fact]
    public void AnInitialiserGivesALetFieldItsValue() {
        // The method's assignment is refused; the initialisers' are not.
        var refused = Assert.Single(ErrorsIn("", Holders));
        Assert.Equal(ErrorCode.ERR_NotAssignable, refused.Code);
        Assert.Equal(TestSource.Probe("", Holders).IndexOf("self.size = size + 1", StringComparison.Ordinal), refused.Span.Start);
    }

    [Fact]
    public void AnArrayOfLeadingDotsTakesItsTypeFromThePayload() =>
        AssertClean(
            "let g = Shape.Group(parts: [.Dot(size: 1), .Group(parts: [])])\nlet h: Shape = .Group(parts: [.Dot(size: 2)])",
            "union Shape {\n    Dot(size: Int)\n    Group(parts: Shape[>..])\n}"
        );

    [Fact]
    public void ADictionaryOfLeadingDotsTakesItsTypesFromTheParameter() =>
        AssertClean(
            "let a = fill([\"count\": .Integer(1), \"name\": .Text(\"x\")])\nlet b = fill(\"k\", [\"count\": .Integer(1)]) == \"k\"\nlet c = keyed([.North: 1])\nlet d = keyed(Box(n: 1))",
            """
            union Value {
                Integer(Int)
                Text(String)
            }
            @derive(Equatable, Hashable)
            enum Direction { North, South }
            struct Box { var n: Int }
            fn fill(_ values: [String: Value]) -> Int { return values.count }
            fn fill(_ key: String, _ values: [String: Value] = [:]) -> String? { return key }
            fn keyed(_ values: [Direction: Int]) -> Int { return values.count }
            fn keyed(_ box: Box) -> Int { return box.n }
            """
        );

    [Fact]
    public void ADictionaryArgumentsNestedLeadingDotsTakeTheirTypesFromTheParameter() =>
        AssertClean(
            "let a = use([\"a\": .Number(1)])\nlet b = nested([\"o\": [\"a\": .Number(1), \"b\": .Text(\"x\")]])\nlet c = listed([\"o\": [.Number(1), .Text(\"x\")]])\nlet d = optional([\"o\": .Number(1), \"p\": none])",
            """
            union Value {
                Number(F64)
                Text(String)
            }
            fn use(_ values: [String: Value]) -> Int { return values.count }
            fn nested(_ values: [String: [String: Value]]) -> Int { return values.count }
            fn listed(_ values: [String: Value[]]) -> Int { return values.count }
            fn optional(_ values: [String: Value?]) -> Int { return values.count }
            """
        );

    [Fact]
    public void AssignmentChecksTheType() =>
        Assert.Contains(
            ErrorsIn("var x = 1\nx = \"s\""),
            static e => e.Code == ErrorCode.ERR_TypeMismatch
        );

    [Fact]
    public void ReturnIsCheckedAgainstTheSignature() {
        var compilation = Compilation.Create(
            """
            module M
            fn a() -> Int { return "s" }
            fn b() -> Int { return }
            fn c() { return 1 }
            fn d() -> Int { return 1 }
            """
        );

        var errors = compilation.GetAllDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .ToList();

        Assert.Contains(errors, static e => e.Code == ErrorCode.ERR_TypeMismatch);
        Assert.Contains(errors, static e => e.Code == ErrorCode.ERR_ReturnValueRequired);
        Assert.Contains(errors, static e => e.Code == ErrorCode.ERR_ReturnValueNotAllowed);
        Assert.Equal(3, errors.Count);
    }

    [Fact]
    public void BindsAnExpressionBody() {
        var compilation = Compilation.Create("module M\nfn double(_ n: Int) -> Int => n * 2");
        Assert.DoesNotContain(
            compilation.GetAllDiagnostics(),
            static d => d.Severity == DiagnosticSeverity.Error
        );
    }

    [Fact]
    public void AnExpressionBodyIsCheckedAgainstTheReturnType() =>
        Assert.Contains(
            Compilation.Create("module M\nfn f() -> Int => \"s\"").GetAllDiagnostics(),
            static e => e.Code == ErrorCode.ERR_TypeMismatch
        );

    // ---- self and members --------------------------------------------------

    [Fact]
    public void BindsSelfAndImplicitMembers() {
        var compilation = Compilation.Create(
            """
            module M
            struct Counter {
                var n: Int
                mutating fn bump() -> Int {
                    n = n + 1
                    return self.n
                }
            }
            """
        );

        var errors = compilation.GetAllDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(static e => e.Message)));
    }

    [Fact]
    public void ImplicitMembersOfBothBranchesTakeTheParametersType() {
        var compilation = Compilation.Create(
            """
            module M
            enum Colour {
                Red
                Green
            }
            struct Pen {
                var colour: Colour
                init(_ width: Int, colour: Colour = .Red) {
                    self.colour = colour
                }
            }
            fn draw(_ colour: Colour) { }
            fn pick<T>(_ value: T) -> T { return value }
            fn probe(b: Bool, other: Colour) {
                draw(b ? .Red : .Green)
                draw(b ? (.Red) : b ? .Green : .Red)
                draw(b ? .Red : other)
                draw(b ? other : .Red)
                let _ = Pen(1, colour: b ? .Red : .Green)
                let _: Colour = pick(b ? .Red : other)
                let chosen = b ? .Red : other
                draw(chosen)
            }
            """
        );

        var errors = compilation.GetAllDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(static e => e.Message)));
        Assert.Contains(ErrorsIn("let v = true ? .Red : .Green"), static e => e.Code == ErrorCode.ERR_NoContextualType);
    }

    [Fact]
    public void SelfOutsideATypeIsReported() =>
        Assert.Contains(ErrorsIn("let v = self"), static e => e.Code == ErrorCode.ERR_SelfOutsideType);

    // ---- The semantic model ------------------------------------------------

    [Fact]
    public void ResolvesSymbolsForNames() {
        var compilation = Compilation.Create(
            """
            module M
            fn twice(_ n: Int) -> Int { return n }
            fn probe() {
                let a = 1
                let b = twice(a)
            }
            """
        );

        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);

        var call = tree.Root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();

        var function = Assert.IsType<FunctionSymbol>(model.GetSymbolOf(call));
        Assert.Equal("twice", function.Name);

        var argument = call.ArgumentList!.Arguments[0].Expression;
        var local = Assert.IsType<LocalSymbol>(model.GetSymbolOf(argument));
        Assert.Equal("a", local.Name);
    }

    [Fact]
    public void InterpolationHolesAreBound() {
        var compilation = Compilation.Create(
            """
            module M
            fn probe() {
                let n = 1
                let s = "value \(n + 1)"
            }
            """
        );

        var errors = compilation.GetAllDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
            .ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(static e => e.Message)));

        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);

        var hole = tree.Root.DescendantNodes()
            .OfType<InterpolationSyntax>()
            .Single();

        Assert.Equal("Int", model.GetTypeOf(hole.Expression)!.ToDisplayString());
    }

    // ---- Recovery ----------------------------------------------------------

    static IReadOnlyList<Diagnostic> AllErrorsIn(string source) => [
        ..Compilation.Create($"module M\n{source}").GetAllDiagnostics()
            .Where(static d => d.Severity == DiagnosticSeverity.Error)
    ];

    /// <summary>An argument that is already an error matches every overload silently.</summary>
    [Fact]
    public void AnErrorArgumentDoesNotMakeTheCallAmbiguous() {
        var errors = AllErrorsIn("fn main() { print(undefinedFn() + 1) }");
        Assert.Equal(ErrorCode.ERR_NameNotFound, Assert.Single(errors).Code);
    }

    /// <summary>A parse error is reported by the parser, not again by the binder over what is missing.</summary>
    [Theory]
    [InlineData("fn main() {\n    let x?\n}", ErrorCode.ERR_ExpectedStatementEnd)]
    [InlineData("fn main() -> Int {\n    return 1 + \n}", ErrorCode.ERR_ExpectedExpression)]
    [InlineData("struct P { var x: Int }\nfn main(_ p: P) {\n    let a = p.\n    let b = 2\n}", ErrorCode.ERR_ExpectedIdentifier)]
    public void AMissingNodeIsNotLookedUp(string source, ErrorCode code) {
        var errors = AllErrorsIn(source);
        Assert.DoesNotContain(errors, static e => e.Code == ErrorCode.ERR_NameNotFound);
        Assert.Contains(errors, e => e.Code == code);
    }

    /// <summary>'none' alone says nothing about what it is optional of.</summary>
    [Fact]
    public void NoneAloneGivesNoType() {
        var local = AllErrorsIn("fn main() { let r = none }");
        Assert.Equal(ErrorCode.ERR_CannotInferType, Assert.Single(local).Code);

        var call = AllErrorsIn("fn id<T>(_ x: T) -> T { return x }\nfn main() {\n    let q = id(none)\n    print(q)\n}");
        var error = Assert.Single(call);
        Assert.Equal(ErrorCode.ERR_CannotInferTypeArgument, error.Code);
        Assert.Contains("'none'", error.Message);
    }

    [Fact]
    public void NoneTakesItsTypeFromTheContext() {
        Assert.Empty(AllErrorsIn("fn id<T>(_ x: T) -> T { return x }\nfn main() {\n    let w: Int? = id(none)\n    let r: String? = none\n}"));
    }

    const string Givers = """
                          union Pay { Full(U8) }
                          fn maybe() -> Int? { return 3 }
                          fn wideOne() -> U128 { return 7 }
                          fn bytesOf() -> U8[>..] { return [1, 2] }
                          """;

    [Theory]
    [InlineData("let v = maybe() == none", "Bool")]
    [InlineData("let v = wideOne() & ~(1 << 127)", "U128")]
    [InlineData("let v = bytesOf() == [1, 2]", "Bool")]
    [InlineData("let f: (U128) -> U128 = { $0 }\nlet v = f(1 << 100)", "U128")]
    [InlineData("let v = Pay.Full(1 << 3)", "Pay")]
    public void ACallsTypeIsItsOwnAndEveryKindOfCallTypesItsLiterals(string body, string expected) =>
        Assert.Equal(expected, TypeOfLast(body, Givers));
}
