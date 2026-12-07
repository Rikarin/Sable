using System.Diagnostics;
using System.Text.Json;
using Sable.Driver.Build;
using Sable.Driver.Commands;
using Sable.Driver.Packages;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>sable test --affected &lt;base&gt;</c> (docs/05 §5.2.17): which tests a
///     change since the base reaches, in a package kept in a git repository of
///     its own, and what is said of it.
/// </summary>
public sealed class AffectedTestsTests {
    // Lexer <- Parser <- Checker, and Format alone; a test module of each.
    // ParserTests reads tests/grammars/; ci/ is an input of every test.
    static PackageFixture Repository() {
        var fixture = new PackageFixture();
        fixture.Package("app", "app", "0.1.0", "\n[tests]\ninputs = [\"ci/\"]\n\n[tests.data]\nParserTests = [\"tests/grammars/\"]\n",
            ("src/lexer.sb", "module Lexer\n\npublic fn lex() -> Int {\n    return 1\n}\n"),
            ("src/parser.sb", "module Parser\n\nimport Lexer\n\npublic fn parse() -> Int {\n    return lex() + 1\n}\n"),
            ("src/checker.sb", "module Checker\n\nimport Parser\n\npublic fn check() -> Int {\n    return parse() + 1\n}\n"),
            ("src/format.sb", "module Format\n\npublic fn format() -> Int {\n    return 0\n}\n"),
            ("tests/LexerTests.sb", Test("Lexer", "lex() == 1")),
            ("tests/ParserTests.sb", Test("Parser", "parse() == 2")),
            ("tests/CheckerTests.sb", Test("Checker", "check() == 3")),
            ("tests/FormatTests.sb", Test("Format", "format() == 0")),
            ("tests/grammars/simple.txt", "a b c\n"),
            ("ci/build.sh", "sable test\n"));
        var app = Path.Combine(fixture.Root, "app");
        Git(app, "init", "-q", "-b", "main");
        Git(app, "add", ".");
        Git(app, "commit", "-q", "-m", "base");
        return fixture;
    }

    static string Test(string module, string condition) =>
        $"module {module}Tests\n\nimport {module}\nimport Sable.Testing\n\n@test\nfn holds() {{\n    expect({condition})\n}}\n";

    static string Git(string directory, params string[] arguments) {
        var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = directory };
        foreach (var argument in (string[])["-c", "user.name=Test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", ..arguments]) {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {error.Result}");
        return output.Trim();
    }

    static AffectedSelection Select(PackageFixture fixture, string since = "main") {
        var workspace = fixture.Load("app");
        var root = AffectedScopes.Root(workspace.Root)!;
        var changes = AffectedScopes.Changes(root, since, out var problem) ?? [];
        return AffectedTests.Select(AffectedScopes.Of(root, workspace.Root, workspace.Members), changes, problem);
    }

    static string[] Tests(AffectedSelection selection) =>
        [..selection.Tests(doc: false).Select(static e => e.Unit.Name).Order(StringComparer.Ordinal)];

    static void Edit(PackageFixture fixture, string file, string from, string to) {
        var path = Path.Combine(fixture.Root, "app", file);
        File.WriteAllText(path, File.ReadAllText(path).Replace(from, to, StringComparison.Ordinal));
    }

    [Fact]
    public void NothingChangedSelectsNothing() {
        using var fixture = Repository();
        var selection = Select(fixture);
        Assert.Empty(Tests(selection));
        Assert.Null(selection.Everything);
        Assert.Empty(selection.Unmapped);
    }

    /// <summary>A body changed, not the interface: what depends on the module is selected all the same, two imports away too.</summary>
    [Fact]
    public void ABodyChangeSelectsItsDependentsThroughEveryImport() {
        using var fixture = Repository();
        Edit(fixture, "src/lexer.sb", "return 1", "return 2 - 1");
        var selection = Select(fixture);
        Assert.Equal(["CheckerTests", "LexerTests", "ParserTests"], Tests(selection));
        var checker = selection.Units.Single(static e => e.Unit.Name == "CheckerTests");
        Assert.Equal("src/lexer.sb", checker.Reason);
        Assert.DoesNotContain(selection.Units, static e => e.Unit.Name is "Format" or "FormatTests");
    }

    [Fact]
    public void AnInterfaceChangeSelectsWhatUsesTheModule() {
        using var fixture = Repository();
        Edit(fixture, "src/format.sb", "public fn format", "public fn indent() -> Int {\n    return 4\n}\n\npublic fn format");
        Assert.Equal(["FormatTests"], Tests(Select(fixture)));
    }

    /// <summary>The change is the commits since the merge base as well as the working tree's.</summary>
    [Fact]
    public void CommittedChangesOnABranchCount() {
        using var fixture = Repository();
        var app = Path.Combine(fixture.Root, "app");
        Git(app, "checkout", "-q", "-b", "work");
        Edit(fixture, "src/parser.sb", "lex() + 1", "lex() + 2 - 1");
        Git(app, "commit", "-q", "-am", "parser");
        Assert.Equal(["CheckerTests", "ParserTests"], Tests(Select(fixture)));
    }

    [Fact]
    public void AGlobalInputSelectsEveryTest() {
        using var fixture = Repository();
        Edit(fixture, "ci/build.sh", "sable test", "sable test --doc");
        var selection = Select(fixture);
        Assert.Equal(["CheckerTests", "FormatTests", "LexerTests", "ParserTests"], Tests(selection));
        Assert.Contains("ci/build.sh", selection.Everything, StringComparison.Ordinal);
    }

    [Fact]
    public void TheManifestIsAGlobalInput() {
        using var fixture = Repository();
        Edit(fixture, "sable.toml", "version = \"0.1.0\"", "version = \"0.2.0\"");
        Assert.Equal(["CheckerTests", "FormatTests", "LexerTests", "ParserTests"], Tests(Select(fixture)));
    }

    [Fact]
    public void ADeclaredDataFileSelectsItsTestModuleAlone() {
        using var fixture = Repository();
        Edit(fixture, "tests/grammars/simple.txt", "a b c", "a b c d");
        var selection = Select(fixture);
        Assert.Equal(["ParserTests"], Tests(selection));
        Assert.Empty(selection.Unmapped);
    }

    [Fact]
    public void AnUndeclaredFileIsUnmappedNotPassedOver() {
        using var fixture = Repository();
        fixture.Write("app/tests/expected.txt", "42\n");
        var selection = Select(fixture);
        Assert.Empty(Tests(selection));
        Assert.Contains(selection.Unmapped, static u => u.StartsWith("tests/expected.txt", StringComparison.Ordinal));
    }

    /// <summary>
    ///     A bench or a script under the package that no unit has is
    ///     unmapped when it changes: it is there, so it is not a deleted
    ///     source file whose module is unknown, and it selects nothing.
    /// </summary>
    [Fact]
    public void ASourceFileNoUnitHasIsUnmappedNotGone() {
        using var fixture = Repository();
        var app = Path.Combine(fixture.Root, "app");
        fixture.Write("app/benches/lexing/lexing.sb", "module LexingBench\n\nimport Lexer\n");
        Git(app, "add", ".");
        Git(app, "commit", "-q", "-m", "bench");
        Edit(fixture, "benches/lexing/lexing.sb", "import Lexer", "import Lexer\nimport Parser");
        var selection = Select(fixture);
        Assert.Empty(Tests(selection));
        Assert.Null(selection.Everything);
        Assert.Contains(selection.Unmapped, static u => u.StartsWith("benches/lexing/lexing.sb", StringComparison.Ordinal));
    }

    /// <summary>
    ///     A package that lists its modules keeps each in the directory of
    ///     its name (the standard library's) or under src/ by the module its
    ///     files declare (src/Lexing/ holding Lexer): either is the
    ///     module's, and a change to it selects what depends on it.
    /// </summary>
    [Fact]
    public void AListedModuleIsItsDirectoryOrItsFilesUnderSrc() {
        using var fixture = new PackageFixture();
        fixture.Package("app", "app", "0.1.0", "\n[modules]\nLexer = \"core\"\nParser = \"core\"\nFormat = \"extension\"\n",
            ("src/Lexing/lexer.sb", "module Lexer\n\npublic fn lex() -> Int {\n    return 1\n}\n"),
            ("src/Lexing/tokens.sb", "module Lexer\n\npublic fn tokens() -> Int {\n    return 2\n}\n"),
            ("src/Parsing/parser.sb", "module Parser\n\nimport Lexer\n\npublic fn parse() -> Int {\n    return lex() + 1\n}\n"),
            ("Format/format.sb", "module Format\n\npublic fn format() -> Int {\n    return 0\n}\n"),
            ("tests/LexerTests.sb", Test("Lexer", "lex() == 1")),
            ("tests/ParserTests.sb", Test("Parser", "parse() == 2")),
            ("tests/FormatTests.sb", Test("Format", "format() == 0")));
        var app = Path.Combine(fixture.Root, "app");
        Git(app, "init", "-q", "-b", "main");
        Git(app, "add", ".");
        Git(app, "commit", "-q", "-m", "base");

        Edit(fixture, "src/Lexing/tokens.sb", "return 2", "return 3 - 1");
        var lexer = Select(fixture);
        Assert.Null(lexer.Everything);
        Assert.Equal(["LexerTests", "ParserTests"], Tests(lexer));
        Git(app, "checkout", "-q", "--", ".");

        Edit(fixture, "Format/format.sb", "return 0", "return 1 - 1");
        Assert.Equal(["FormatTests"], Tests(Select(fixture)));
    }

    /// <summary>
    ///     A test that imports App is not reached by a change to App.Geo,
    ///     which 'import App' does not bring in scope; one that names
    ///     App.Geo in full, or through an alias of App, is.
    /// </summary>
    [Fact]
    public void AModuleUnderAnImportedOneIsReachedOnlyByNameOrAlias() {
        using var fixture = new PackageFixture();
        fixture.Package("app", "app", "0.1.0", "",
            ("src/app.sb", "module App\n\npublic fn app() -> Int {\n    return 1\n}\n"),
            ("src/geo.sb", "module App.Geo\n\npublic fn geo() -> Int {\n    return 2\n}\n"),
            ("tests/AppTests.sb", Test("App", "app() == 1")),
            ("tests/FullNameTests.sb", "module FullNameTests\n\nimport App\nimport Sable.Testing\n\n@test\nfn holds() {\n    expect(App.Geo.geo() == 2)\n}\n"),
            ("tests/AliasTests.sb", "module AliasTests\n\nimport App as A\nimport Sable.Testing\n\n@test\nfn holds() {\n    expect(A.Geo.geo() == 2)\n}\n"));
        var app = Path.Combine(fixture.Root, "app");
        Git(app, "init", "-q", "-b", "main");
        Git(app, "add", ".");
        Git(app, "commit", "-q", "-m", "base");
        Edit(fixture, "src/geo.sb", "return 2", "return 3 - 1");
        Assert.Equal(["AliasTests", "FullNameTests"], Tests(Select(fixture)));
    }

    /// <summary>A rename is both of its paths: the new is the module's file, the old the module that was there.</summary>
    [Fact]
    public void ARenameSelectsTheModuleByBothPaths() {
        using var fixture = Repository();
        var app = Path.Combine(fixture.Root, "app");
        Git(app, "checkout", "-q", "-b", "work");
        Git(app, "mv", "src/format.sb", "src/formatting.sb");
        Git(app, "commit", "-q", "-m", "rename");
        var selection = Select(fixture);
        Assert.Equal(["FormatTests"], Tests(selection));
        Assert.Empty(selection.Unmapped);
    }

    /// <summary>A module deleted: the tests that import it are selected, to fail where it is gone.</summary>
    [Fact]
    public void ADeletedFileSelectsWhatUsedItsModule() {
        using var fixture = Repository();
        File.Delete(Path.Combine(fixture.Root, "app/src/checker.sb"));
        var selection = Select(fixture);
        Assert.Equal(["CheckerTests"], Tests(selection));
        Assert.Null(selection.Everything);
    }

    [Fact]
    public void WithoutAMergeBaseEveryTestIsSelectedAndSaysWhy() {
        using var fixture = Repository();
        var selection = Select(fixture, since: "no-such-branch");
        Assert.Equal(["CheckerTests", "FormatTests", "LexerTests", "ParserTests"], Tests(selection));
        Assert.Contains("no merge base", selection.Everything, StringComparison.Ordinal);
    }

    /// <summary>A file built for one system alone selects its tests on that system alone.</summary>
    [Fact]
    public void AFileForOneSystemSelectsOnThatSystem() {
        using var fixture = Repository();
        fixture.Write("app/src/format.sb", "module Format\n\n#if os(linux) || os(android)\npublic fn format() -> Int {\n    return 1\n}\n#endif\n");
        var entry = Select(fixture).Units.Single(static e => e.Unit.Name == "FormatTests");
        Assert.Equal(["android", "linux"], entry.Platforms);
    }

    [Theory]
    [InlineData("module A\n\npublic fn f() {}\n", "")]
    [InlineData("module A\n\nimport B\n\n// Windows' alone.\n#if os(windows)\nfn f() {}\n#endif\n", "windows")]
    [InlineData("module A\n\n#if os(macos) || os(ios)\nfn f() {}\n#if arch(arm64)\nfn g() {}\n#endif\n#endif\n", "ios macos")]
    [InlineData("module A\n\n#if os(windows)\nfn f() {}\n#else\nfn f() {}\n#endif\n", "")]
    [InlineData("module A\n\n#if os(windows)\nfn f() {}\n#endif\n\nfn g() {}\n", "")]
    [InlineData("module A\n\n#if arch(arm64)\nfn f() {}\n#endif\n", "")]
    public void ASystemIsReadFromAFileWhollyUnderOneCondition(string text, string systems) =>
        Assert.Equal(systems, string.Join(' ', AffectedTests.Platforms(text)));

    [Theory]
    [InlineData("lib", "tests/lib/A/x.sb", "../tests/lib/A/x.sb")]
    [InlineData("lib", "lib/A/x.sb", "A/x.sb")]
    [InlineData("", "lib/A/x.sb", "lib/A/x.sb")]
    [InlineData("a/b", "a/c/d.sb", "../c/d.sb")]
    public void PathsAreRelativeToAPackageWithSlashes(string directory, string path, string expected) =>
        Assert.Equal(expected, AffectedTests.Relative(directory, path));

    /// <summary>Test programs of their own: each directory a unit, any file under it its, and each seeing the library but not the others.</summary>
    [Fact]
    public void AProgramIsSelectedByItsFilesAndTheLibraryItImports() {
        using var fixture = new PackageFixture();
        fixture.Package("app", "app", "0.1.0", "\n[tests]\nprograms = [\"../programs/*\"]\n",
            ("src/lexer.sb", "module Lexer\n\npublic fn lex() -> Int {\n    return 1\n}\n"),
            ("src/format.sb", "module Format\n\npublic fn format() -> Int {\n    return 0\n}\n"));
        fixture.Write("programs/Lexer/LexerTests.sb", Test("Lexer", "lex() == 1"));
        fixture.Write("programs/Lexer/Support.sb", "module Support\n");
        fixture.Write("programs/Format/FormatTests.sb", Test("Format", "format() == 0"));
        fixture.Write("programs/Format/Support.sb", "module Support\n");
        Git(fixture.Root, "init", "-q", "-b", "main");
        Git(fixture.Root, "add", ".");
        Git(fixture.Root, "commit", "-q", "-m", "base");

        File.AppendAllText(Path.Combine(fixture.Root, "app/src/lexer.sb"), "\nfn more() {}\n");
        fixture.Write("programs/Format/data.txt", "x\n");
        var workspace = fixture.Load("app");
        var root = AffectedScopes.Root(workspace.Root)!;
        var selection = AffectedTests.Select(AffectedScopes.Of(root, workspace.Root, workspace.Members), AffectedScopes.Changes(root, "main", out _)!);
        Assert.Equal(["programs/Format", "programs/Lexer"], Tests(selection));
        Assert.Equal("programs/Format/data.txt", selection.Units.Single(static e => e.Unit.Name == "programs/Format").Reason);
        Assert.Equal("app/src/lexer.sb", selection.Units.Single(static e => e.Unit.Name == "programs/Lexer").Reason);
    }

    [Fact]
    public void AnInputPatternMayGoUpOutOfThePackageButNotAfterANameOrWithBackslashes() {
        Assert.Null(TestSettings.Problem("../tests/lib/*"));
        Assert.Null(TestSettings.Problem("ci/"));
        Assert.NotNull(TestSettings.Problem("ci/../x"));
        Assert.NotNull(TestSettings.Problem("ci\\x"));
        Assert.NotNull(TestSettings.Problem("../"));

        using var fixture = new PackageFixture();
        fixture.Package("app", "app", "0.1.0", "\n[tests]\ninputs = [\"ci\\\\x\"]\nunknown = 1\n");
        var error = Assert.Throws<ManifestException>(() => fixture.Load("app"));
        Assert.Contains(error.Errors, static e => e.Key == "tests.inputs");
    }

    static (string Output, string Errors, int ExitCode) Sable(PackageFixture fixture, string directory, params string[] arguments) {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true }.Utf8();
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "sable.dll"));
        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        start.Environment["SABLE_HOME"] = fixture.Home;
        start.Environment.Remove("SABLE_REGISTRY");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (output.Result, errors, process.ExitCode);
    }

    [Fact]
    public void TheListSaysWhatReachedEachTest() {
        using var fixture = Repository();
        Edit(fixture, "src/parser.sb", "lex() + 1", "lex() + 2 - 1");
        fixture.Write("app/notes.txt", "x\n");
        var (output, errors, code) = Sable(fixture, Path.Combine(fixture.Root, "app"), "test", "--affected", "main", "--list");
        Assert.True(code == 0, output + errors);
        Assert.Contains("2 test units selected", output, StringComparison.Ordinal);
        Assert.Matches(@"CheckerTests\s+test module\s+<- src/parser\.sb", output);
        Assert.DoesNotContain("LexerTests", output, StringComparison.Ordinal);
        Assert.Contains("notes.txt: no unit has it", output, StringComparison.Ordinal);
    }

    [Fact]
    public void TheListAsJsonIsWhatCIBuildsItsJobsFrom() {
        using var fixture = Repository();
        fixture.Write("app/src/format.sb", "module Format\n\n#if os(windows)\npublic fn format() -> Int {\n    return 0\n}\n#endif\n");
        var (output, errors, code) = Sable(fixture, Path.Combine(fixture.Root, "app"), "test", "--affected", "main", "--list", "--json");
        Assert.True(code == 0, output + errors);
        using var json = JsonDocument.Parse(output);
        var root = json.RootElement;
        Assert.Equal("main", root.GetProperty("base").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("everything").ValueKind);
        Assert.Equal(1, root.GetProperty("count").GetInt32());
        Assert.Equal(["windows"], root.GetProperty("platforms").EnumerateArray().Select(static p => p.GetString()));
        var test = Assert.Single(root.GetProperty("tests").EnumerateArray());
        Assert.Equal("FormatTests", test.GetProperty("name").GetString());
        Assert.Equal("tests", test.GetProperty("kind").GetString());
        Assert.Equal("src/format.sb", test.GetProperty("reason").GetString());
        Assert.Equal(["src/format.sb"], root.GetProperty("changed").EnumerateArray().Select(static p => p.GetString()));
    }

    [Fact]
    public void AnEmptySelectionIsASuccessThatSaysSo() {
        using var fixture = Repository();
        var (output, errors, code) = Sable(fixture, Path.Combine(fixture.Root, "app"), "test", "--affected", "main");
        Assert.True(code == 0, output + errors);
        Assert.Contains("nothing to test", output, StringComparison.Ordinal);
    }

    [Fact]
    public void FilesNamedAreRefused() {
        using var fixture = Repository();
        var (_, errors, code) = Sable(fixture, Path.Combine(fixture.Root, "app"), "test", "--affected", "main", "tests/LexerTests.sb");
        Assert.Equal(2, code);
        Assert.Contains("not from files named", errors, StringComparison.Ordinal);
    }

    // The harness runs the selection makes, from every test of the scope and
    // those the change selects.
    static List<TestCommand.AffectedRun> Runs(PackageFixture fixture, AffectedSelection selection, string? filter = null, int budget = TestCommand.AffectedFilterBudget) {
        var workspace = fixture.Load("app");
        var root = AffectedScopes.Root(workspace.Root)!;
        var every = AffectedTests.Select(AffectedScopes.Of(root, workspace.Root, workspace.Members), [], "every test");
        return TestCommand.AffectedRuns(root, workspace.Members, [..every.Tests(false)], [..selection.Tests(false)], false, filter, ["--seed", "1"], budget);
    }

    /// <summary>Every test selected (#656): the harness runs with no filter of files, only the one given.</summary>
    [Fact]
    public void EveryTestSelectedRunsTheHarnessUnfiltered() {
        using var fixture = Repository();
        Edit(fixture, "ci/build.sh", "sable test", "sable test --doc");
        var selection = Select(fixture);
        Assert.NotNull(selection.Everything);
        var run = Assert.Single(Runs(fixture, selection));
        Assert.Equal(["-p", "app", "--seed", "1"], run.Arguments);
        run = Assert.Single(Runs(fixture, selection, "tag:fast"));
        Assert.Equal(["-p", "app", "--filter", "tag:fast", "--seed", "1"], run.Arguments);
    }

    /// <summary>Every test of the harness reached by a change, though not as a global input: no filter either.</summary>
    [Fact]
    public void EveryHarnessUnitReachedRunsTheHarnessUnfiltered() {
        using var fixture = Repository();
        Edit(fixture, "src/lexer.sb", "return 1", "return 2 - 1");
        Edit(fixture, "src/format.sb", "return 0", "return 1 - 1");
        var selection = Select(fixture);
        Assert.Null(selection.Everything);
        var run = Assert.Single(Runs(fixture, selection));
        Assert.DoesNotContain("--filter", run.Arguments);
    }

    /// <summary>Few selected: their files are named; most selected: those not are excluded, the shorter.</summary>
    [Fact]
    public void TheFilterIsTheShorterOfTheSelectedAndTheRest() {
        using var fixture = Repository();
        Edit(fixture, "src/format.sb", "return 0", "return 1 - 1");
        var run = Assert.Single(Runs(fixture, Select(fixture)));
        Assert.Equal(["-p", "app", "--filter", "file:\"tests/FormatTests.sb*\"", "--seed", "1"], run.Arguments);

        Edit(fixture, "src/format.sb", "return 1 - 1", "return 0");
        Edit(fixture, "src/lexer.sb", "return 1", "return 2 - 1");
        run = Assert.Single(Runs(fixture, Select(fixture), "tag:fast"));
        Assert.Equal(["-p", "app", "--filter", "(tag:fast) & (!(file:\"tests/FormatTests.sb*\"))", "--seed", "1"], run.Arguments);
    }

    /// <summary>A filter past the budget gives way to the whole harness: more than selected, never a command line too long.</summary>
    [Fact]
    public void AFilterTooLongRunsTheWholeHarness() {
        using var fixture = Repository();
        Edit(fixture, "src/lexer.sb", "return 1", "return 2 - 1");
        var run = Assert.Single(Runs(fixture, Select(fixture), budget: 10));
        Assert.Equal(["-p", "app", "--seed", "1"], run.Arguments);
        Assert.Contains("every test run", run.Label, StringComparison.Ordinal);
    }

    /// <summary>The selection run: only the selected test modules' tests, in the package's harness.</summary>
    [Fact]
    public void TheSelectionRunsAlone() {
        if (!NativeBuild.IsAvailable()) {
            return;
        }

        using var fixture = Repository();
        Edit(fixture, "src/format.sb", "return 0", "return 1");
        var (output, errors, code) = Sable(fixture, Path.Combine(fixture.Root, "app"), "test", "--affected", "main");
        // FormatTests fails, and nothing else is run.
        Assert.Equal(1, code);
        Assert.Contains("FormatTests.holds", output + errors, StringComparison.Ordinal);
        Assert.DoesNotContain("LexerTests.holds", output + errors, StringComparison.Ordinal);
    }

    /// <summary>Most of the harness selected: the rest excluded by the filter, and the harness takes it.</summary>
    [Fact]
    public void TheRestExcludedRunsTheSelectionAlone() {
        if (!NativeBuild.IsAvailable()) {
            return;
        }

        using var fixture = Repository();
        Edit(fixture, "src/lexer.sb", "return 1", "return 2 - 1");
        var (output, errors, code) = Sable(fixture, Path.Combine(fixture.Root, "app"), "test", "--affected", "main", "--", "--list");
        Assert.True(code == 0, output + errors);
        Assert.Contains("LexerTests.holds", output, StringComparison.Ordinal);
        Assert.Contains("CheckerTests.holds", output, StringComparison.Ordinal);
        Assert.DoesNotContain("FormatTests.holds", output, StringComparison.Ordinal);
    }
}
