using Sable.Driver;
using Sable.Driver.Generators;
using Sable.Syntax;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Sable.Web's <c>@controller</c> generator: what it says of a type or an
///     action it cannot make endpoints of, and what it writes for one it can.
///     What the actions do is tests/lib/Sable.Web/ControllerTests.sb's to
///     test.
/// </summary>
public sealed class ControllerTests {
    const string Prelude = "module App\n\nimport Sable.Net.Http\nimport Sable.Web\n\n";

    /// <summary>The errors of one file with the library's generators' output, the first line of each with its place: <c>7:10 …</c>.</summary>
    static string Errors(string source) {
        var errors = Pipeline.Check([SyntaxTree.Parse(new SourceText(Prelude + source, "app.sb"))]);
        return string.Join("\n", errors.Select(static e => {
            var lines = e.Split('\n');
            var place = lines[1].Trim().Replace("--> app.sb:", "", StringComparison.Ordinal);
            return $"{place} {lines[0][(lines[0].IndexOf(": ", StringComparison.Ordinal) + 2)..]}";
        }));
    }

    [Fact]
    public void AControllersActionsAreEndpoints() =>
        Assert.Equal("", Errors("""
            struct Audit: ActionFilter { }

            @controller("api/[controller]", versions: ["1.0", "2"], authorize: "read", filters: [Audit()], produces: ["application/json"], consumes: ["application/json"])
            public final class ThingsController {
                public init() { }

                @get("{id:int}", name: "thing")
                @apiVersion("2.0")
                @filter(Audit())
                public async fn get(id: Int, @query("q") search: String?, @header("X-N") n: Int = 1) throws -> String { return "\(id)" }

                @delete("{id:int}")
                @allowAnonymous
                fn remove(@route id: Int) { }

                fn helper() -> Int { return 1 }
            }

            fn map(_ app: WebApplication) throws {
                try app.mapControllers()
                try app.mapActions(ThingsController.actions())
            }
            """));

    [Fact]
    public void TheEditorHasWhatIsWrittenForAController() {
        var tree = SyntaxTree.Parse(new SourceText(Prelude + "@controller\nstruct PingController { @get fn ping() -> String { return \"pong\" } }\n", "app.sb"));
        var generated = LibraryGenerators.ForEditor([tree]);
        Assert.Contains(generated.Trees, static t => t.Text.Text.Contains("extension PingController: Controller", StringComparison.Ordinal));
        Assert.Contains(generated.Trees, static t => t.Text.Text.Contains("fn mapControllers(", StringComparison.Ordinal));
        Assert.Empty(generated.Diagnostics);
    }

    [Fact]
    public void AControllerOfNoActionsIsAWarning() {
        var tree = SyntaxTree.Parse(new SourceText(Prelude + "@controller\nstruct EmptyController { fn ping() -> String { return \"pong\" } }\n", "app.sb"));
        var (diagnostic, _) = Assert.Single(LibraryGenerators.ForEditor([tree]).Diagnostics);
        Assert.Contains("'EmptyController' has no actions", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("@controller\nenum E { A }", "'@controller' is put on a class or a struct, whose methods are actions; 'E' is an enum")]
    [InlineData("@controller\nstruct G<T> { }", "'@controller' is put on a type that is not generic; 'G' has generic parameters")]
    [InlineData("let base = \"x\"\n@controller(base)\nstruct C { }", "'@controller' takes its route as a string literal")]
    [InlineData("@controller(\"x\", area: \"y\")\nstruct C { }", "'@controller' takes a route, 'versions:', 'authorize:', 'filters:', 'produces:' and 'consumes:', not 'area:'")]
    [InlineData("@controller(\"x\", versions: [\"one\"])\nstruct C { }", "'one' is not an API version: a major and a minor number, as \"1.0\"")]
    [InlineData("@controller\nstruct C { @get @apiVersion(\"1.x\") fn f() -> String { return \"\" } }", "'1.x' is not an API version")]
    [InlineData("@controller\nstruct C { @get(5) fn f() -> String { return \"\" } }", "'@get' takes the action's route and 'name:', each a string literal")]
    [InlineData("@controller\nstruct C { @get static fn f() -> String { return \"\" } }", "an action is a method of the controller's values; 'f' is not one")]
    [InlineData("@controller\nstruct C { @post fn f(b: HttpMethod, c: HttpMethod) -> String { return \"\" } }", "'f' reads the body into 2 parameters; one is the body")]
    [InlineData("@controller\nstruct C { @get fn f(@query @header x: Int) -> String { return \"\" } }", "'x' is bound from one place; it has 2 attributes that say where")]
    [InlineData("@controller\nstruct C { @get fn f() -> HttpMethod { return .get } }", "'f' returns 'HttpMethod', which is no response")]
    public void WhatCannotBeAControllerIsSaid(string source, string message) => Assert.Contains(message, Errors(source));
}
