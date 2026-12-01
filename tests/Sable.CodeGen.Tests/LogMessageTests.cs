using Sable.Symbols;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>@logMessage(level, "template")</c> and <c>@sensitive</c> (#431): the
///     compiler writes a logging function's body from its template, checking
///     each placeholder against the parameters, and redacts what is said to
///     be sensitive; a <c>LogMessage</c> made by hand of a literal is checked
///     as the program is compiled (S3670).
/// </summary>
public sealed class LogMessageTests {
    const string Declarations = """
                                import Sable.Diagnostics

                                struct Customer {
                                    let id: Int
                                    @sensitive let email: String
                                }

                                struct Orders {}

                                @logMessage(.Info, "Order {id} for {customer.email} shipped in {elapsed:.1}ms")
                                fn orderShipped(_ log: Logger, id: Int, customer: Customer, elapsed: F64)

                                @logMessage(.Warning, "{user} failed with {token}")
                                fn failed<C>(_ log: Logger.Of<C>, user: Int, @sensitive token: String)

                                @logMessage(.Debug, "nothing to say")
                                fn quiet(_ log: Logger)
                                """;

    [Fact]
    public void ALogMessageFunctionLogsItsTemplateAndRedactsWhatIsSensitive() {
        var run = AssertAgree(Program(Declarations, """
                let log = Logger("orders")
                log.keepLines()
                orderShipped(log, id: 42, customer: Customer(id: 7, email: "a@b.example"), elapsed: 3.14)
                quiet(log)
                log.threshold = .Error
                orderShipped(log, id: 43, customer: Customer(id: 8, email: "c@d.example"), elapsed: 1.0)
                let app = Logger("app")
                let typed = Logger.Of<Orders>(app)
                typed.logger.keepLines()
                failed(typed, user: 3, token: "s3cret")
                for line in log.lines() {
                    print(line)
                }
                for line in typed.logger.lines() {
                    print(line)
                }
            """));
        Assert.Equal(
            "INFO orders: Order 42 for  shipped in 3.1ms id=42 customer.email=\"\" elapsed=3.1\n"
            + "WARN Test.Orders: 3 failed with  user=3 token=\"\"\n",
            run.Stdout
        );
    }

    [Fact]
    public void ALocalFunctionMayBeALogMessage() {
        var run = AssertAgree(Program("import Sable.Diagnostics", """
                @logMessage(.Info, "{a} and {b:>3}")
                fn both(_ log: Logger, a: String, @sensitive b: Int)

                let log = Logger("local")
                log.redactor = ReplacingRedactor("#")
                log.keepLines()
                both(log, a: "x", b: 7)
                print(log.lines()[0])
            """));
        Assert.Equal("INFO local: x and # a=x b=#\n", run.Stdout);
    }

    static List<Diagnostic> Errors(string declarations, string body = "") {
        var tree = SyntaxTree.Parse(new SourceText(Program("import Sable.Diagnostics\n" + declarations, body), "test.sb"));
        return Compilation.Create([tree, ..Library.For(tree)]).GetAllDiagnosticsByFile()
            .Where(d => d.Tree == tree).Select(static d => d.Diagnostic).Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
    }

    [Theory]
    [InlineData("@logMessage(.Info, \"Order {id} shipped to {place}\")\nfn shipped(_ log: Logger, id: Int)", "{place} names no parameter of 'shipped'")]
    [InlineData("@logMessage(.Info, \"Order {id}\")\nfn shipped(_ log: Logger, id: Int, place: String)", "the parameter 'place' is in no placeholder")]
    [InlineData("@logMessage(.Info, \"Order {id\")\nfn shipped(_ log: Logger, id: Int)", "a placeholder not closed")]
    [InlineData("@logMessage(.Info, \"Order } {id}\")\nfn shipped(_ log: Logger, id: Int)", "a '}' alone")]
    [InlineData("@logMessage(.Info, \"Order {id:zz}\")\nfn shipped(_ log: Logger, id: Int)", "the spec \"zz\" of {id}")]
    [InlineData("@logMessage(.Info, \"{a}{b}{c}{d}{e}\")\nfn many(_ log: Logger, a: Int, b: Int, c: Int, d: Int, e: Int)", "at most 4")]
    [InlineData("@logMessage(.Info, \"{n.size}\")\nfn sized(_ log: Logger, n: Int)", "'Int' has no property 'size'")]
    [InlineData("@logMessage(.Info, \"done\")\nfn done()", "takes the logger it logs to first")]
    [InlineData("@logMessage(.Info, \"done\")\nfn done(_ log: Logger) -> Int", "gives nothing back")]
    public void APlaceholderThatDoesNotMatchTheParametersIsAnError(string declarations, string message) {
        var error = Assert.Single(Errors(declarations));
        Assert.Equal("S3670", error.Id);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "let m = LogMessage(.Info, \"a {x}\")\n    m.log(Logger(\"l\"), 1, 2)", "has 1 placeholder, and this 'log' gives 2 values")]
    [InlineData("", "LogMessage(.Info, \"a {x} {y}\").log(Logger(\"l\"))", "has 2 placeholders, and this 'log' gives 0 values")]
    [InlineData("let kept = LogMessage(.Info, \"a {x} b {y}\")", "kept.log(Logger(\"l\"), 1)", "has 2 placeholders, and this 'log' gives 1 value")]
    [InlineData("", "_ = LogMessage(.Info, \"a {x\")", "a placeholder not closed")]
    public void ALiteralTemplateMadeByHandIsCheckedWhereItIsMadeAndLogged(string declarations, string body, string message) {
        var error = Assert.Single(Errors(declarations, body));
        Assert.Equal("S3670", error.Id);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATemplateThatIsNotALiteralIsLeftToTheRuntime() =>
        Assert.Empty(Errors("", "let text = \"a {x}\"\n    LogMessage(.Info, text).log(Logger(\"l\"), 1, 2)"));

    [Theory]
    [InlineData("@logMessage(.Info, \"done\")\nfn done(_ log: Logger) { }", "S3093", "written without one")]
    [InlineData("fn outer() {\n    @logMessage(.Info, \"done\")\n    fn done(_ log: Logger) { }\n}", "S3093", "written without one")]
    [InlineData("fn plain(@sensitive token: String) { }", "S3093", "this function is not one")]
    [InlineData("@sensitive\nstruct S { }", "S3093", "'@sensitive' applies to a property or a parameter")]
    [InlineData("@logMessage(.Info)\nfn done(_ log: Logger)", "S3094", "takes a level and a template")]
    [InlineData("struct S {\n    @sensitive(true) let x: Int\n}", "S3094", "'@sensitive' takes no arguments")]
    public void TheAttributesGoWhereTheyMeanSomething(string declarations, string code, string message) {
        var error = Assert.Single(Errors(declarations));
        Assert.Equal(code, error.Id);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }
}
