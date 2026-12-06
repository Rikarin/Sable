using Sable.Driver.Commands;
using Sable.Driver.Packages;
using Sable.Symbols;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>sable check</c> runs the lint set (docs/05 §5.7) over the package's
///     own files, at the levels its <c>[lints]</c> table gives.
/// </summary>
public sealed class CheckLintTests {
    const string Library = "module Shapes\n\npublic fn area(_ side: Int) -> Int {\n    let unused = 3\n    return side * side\n}\n";

    [Fact]
    public void ALintIsAWarningByDefault() {
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "", ("src/lib.sb", Library));

        var code = PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest());

        Assert.Equal(0, code);
        Assert.Contains("S3300", fixture.Errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheLintsTableMakesItAnError() {
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "[lints]\nunused_local = \"error\"\n", ("src/lib.sb", Library));

        var code = PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest());

        Assert.Equal(1, code);
        Assert.Contains("S3300", fixture.Errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheLintsTableCanTurnItOff() {
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "[lints]\nunused_local = \"allow\"\n", ("src/lib.sb", Library));

        Assert.Equal(0, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        Assert.DoesNotContain("S3300", fixture.Errors.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    ///     The compiler's own warnings are reported by check and build, and
    ///     by check even beside an error, where the lints do not run.
    /// </summary>
    [Fact]
    public void TheCompilersWarningsAreReported() {
        const string unreachable = "module Shapes\n\npublic fn area(_ side: Int) -> Int {\n    return side * side\n    print(side)\n}\n";
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "", ("src/lib.sb", unreachable));

        Assert.Equal(0, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        Assert.Contains("warning[S6005]", fixture.Errors.ToString(), StringComparison.Ordinal);

        fixture.Errors.GetStringBuilder().Clear();
        Assert.Empty(PackageBuilder.Build(fixture.Load("shapes"), fixture.Environment, new BuildRequest())!);
        Assert.Contains("warning[S6005]", fixture.Errors.ToString(), StringComparison.Ordinal);

        fixture.Errors.GetStringBuilder().Clear();
        fixture.Write("shapes/src/lib.sb", unreachable + "\nfn broken() -> Int {\n    return true\n}\n");
        Assert.Equal(1, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        Assert.Contains("warning[S6005]", fixture.Errors.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    ///     A binary's build reports its warnings, separately compiled (dev) or
    ///     whole (release), and is built with DEBUG or RELEASE defined.
    /// </summary>
    [Fact]
    public void ABinarysBuildReportsItsWarnings() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Package("app", "app", "0.1.0", "",
            ("src/main.sb", "module Main\n\nfn main() {\n#warning(\"look here\")\n#if DEBUG\n    print(\"debug\")\n#elseif RELEASE\n    print(\"release\")\n#endif\n}\n"));

        foreach (var release in new[] { false, true }) {
            fixture.Errors.GetStringBuilder().Clear();
            var built = PackageBuilder.Build(fixture.Load("app"), fixture.Environment, new BuildRequest(Profile: release ? "release" : "dev"));
            var binary = Assert.Single(built!);
            Assert.Contains("warning[S0030]: look here", fixture.Errors.ToString(), StringComparison.Ordinal);
            Assert.Equal((release ? "release\n" : "debug\n", 0), PackageFixture.Execute(binary.Path));
        }
    }

    /// <summary>
    ///     <c>--deny-warnings</c> (#580): a package with a lint's warning
    ///     (S3300) and the compiler's (S0030, '#warning') is checked, built
    ///     and tested, each with exit status 0 without the option and 1 with
    ///     it, the tests not run. A build that reuses what it compiled, whole
    ///     or a unit, says the kept warnings again and fails on them. A lint
    ///     alone fails <c>check</c>, which runs the lints, not <c>build</c>.
    /// </summary>
    [Fact]
    public void DenyWarningsMakesAnyWarningFail() {
        if (!Programs.CanBuild) {
            return;
        }

        const string library = "module Shapes\n\npublic fn area(_ side: Int) -> Int {\n    let unused = 3\n#warning(\"look here\")\n    return side * side\n}\n";
        using var fixture = new PackageFixture();
        var directory = fixture.Package("shapes", "shapes", "0.1.0", "",
            ("src/lib.sb", library),
            ("src/main.sb", "module Main\n\nimport Shapes\n\nfn main() {\n#warning(\"in main\")\n    print(area(2))\n}\n"),
            ("tests/ShapesTests.sb", "module ShapesTests\n\nimport Shapes\nimport Sable.Testing\n\n@test\nfn areas() {\n    print(\"the test ran\")\n    assert(area(2) == 4)\n}\n"));
        SableProcess.Result Sable(params string[] arguments) => SableProcess.Run(directory, fixture.Home, arguments);

        foreach (var command in new[] { "check", "build", "test" }) {
            // A passing test's output is shown, to see whether it ran.
            string[] options = command == "test" ? ["--show-output"] : [];
            var allowed = Sable([command, ..options]);
            Assert.True(allowed.ExitCode == 0, $"{command}: {allowed.Output}{allowed.Errors}");
            Assert.Contains("warning[S0030]: look here", allowed.Errors, StringComparison.Ordinal);
            Assert.DoesNotContain("--deny-warnings", allowed.Errors, StringComparison.Ordinal);
            Assert.Equal(command == "test", allowed.Output.Contains("the test ran", StringComparison.Ordinal));

            var denied = Sable([command, ..options, "--deny-warnings"]);
            Assert.True(denied.ExitCode == 1, $"{command} --deny-warnings: {denied.Output}{denied.Errors}");
            Assert.Contains("warning[S0030]: look here", denied.Errors, StringComparison.Ordinal);
            Assert.Contains("--deny-warnings makes any warning an error", denied.Errors, StringComparison.Ordinal);
            Assert.Equal(command == "check", denied.Errors.Contains("warning[S3300]", StringComparison.Ordinal));
            Assert.DoesNotContain("the test ran", denied.Output, StringComparison.Ordinal);
        }

        // The binary's unit is reused, the library's compiled again: both
        // warnings are said, the kept one and the new.
        File.WriteAllText(Path.Combine(directory, "src", "lib.sb"), library.Replace("side * side", "side * side + 0", StringComparison.Ordinal));
        var rebuilt = Sable("build", "--deny-warnings");
        Assert.Equal(1, rebuilt.ExitCode);
        Assert.Contains("warning[S0030]: in main", rebuilt.Errors, StringComparison.Ordinal);
        Assert.Contains("warning[S0030]: look here", rebuilt.Errors, StringComparison.Ordinal);

        // A lint alone: check runs the lints and fails; build does not run them.
        File.WriteAllText(Path.Combine(directory, "src", "lib.sb"), library.Replace("#warning(\"look here\")\n", "", StringComparison.Ordinal));
        File.WriteAllText(Path.Combine(directory, "src", "main.sb"), "module Main\n\nimport Shapes\n\nfn main() {\n    print(area(2))\n}\n");
        var linted = Sable("check", "--deny-warnings");
        Assert.True(linted.ExitCode == 1, linted.Errors);
        Assert.Contains("warning[S3300]", linted.Errors, StringComparison.Ordinal);
        Assert.Equal(0, Sable("check").ExitCode);
        var built = Sable("build", "--deny-warnings");
        Assert.True(built.ExitCode == 0, built.Errors);

        // 'sable run' takes no such option: what follows is its program's.
        Assert.Equal(2, Sable("run", "--deny-warnings").ExitCode);
    }

    [Fact]
    public void ADependencysLintsAreNotReported() {
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "", ("src/lib.sb", Library));
        fixture.Package("app", "app", "0.1.0", "[dependencies]\nshapes = { path = \"../shapes\" }\n",
            ("src/main.sb", "module Main\n\nimport Shapes\n\nfn main() {\n    print(\"\\(area(2))\")\n}\n"));

        Assert.Equal(0, PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new BuildRequest()));
        Assert.DoesNotContain("S3300", fixture.Errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownLintInTheManifestIsAnError() {
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "[lints]\nno_such_lint = \"warn\"\n", ("src/lib.sb", Library));

        var failure = Assert.Throws<ManifestException>(() => fixture.Load("shapes"));
        Assert.Contains("no lint named 'no_such_lint'", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <c>sable check</c> keeps what it found under a key over the sources
    ///     and the lints: run again on the same, it reads the answer back
    ///     (here, one planted in the cache, to see that it is read); after an
    ///     edit, or with other lints, it checks again.
    /// </summary>
    [Fact]
    public void CheckingUnchangedSourcesAgainReadsTheAnswer() {
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "", ("src/lib.sb", Library));
        Assert.Equal(0, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        var first = fixture.Errors.ToString();
        Assert.Contains("S3300", first, StringComparison.Ordinal);

        var cached = Path.Combine(fixture.Root, "shapes", "target", "check", "shapes-lib.json");
        Assert.True(File.Exists(cached));
        File.WriteAllText(cached, File.ReadAllText(cached).Replace("S3300", "S3300 (from the cache)", StringComparison.Ordinal));
        fixture.Errors.GetStringBuilder().Clear();
        Assert.Equal(0, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        Assert.Contains("S3300 (from the cache)", fixture.Errors.ToString(), StringComparison.Ordinal);

        // An edit is checked again.
        fixture.Write("shapes/src/lib.sb", Library.Replace("let unused = 3", "let unused = 4", StringComparison.Ordinal));
        fixture.Errors.GetStringBuilder().Clear();
        Assert.Equal(0, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        Assert.Contains("S3300", fixture.Errors.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("from the cache", fixture.Errors.ToString(), StringComparison.Ordinal);

        // So are other lints.
        File.AppendAllText(Path.Combine(fixture.Root, "shapes", "sable.toml"), "[lints]\nunused_local = \"error\"\n");
        fixture.Errors.GetStringBuilder().Clear();
        Assert.Equal(1, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
    }

    /// <summary>
    ///     <c>sable check</c> checks the files under <c>tests/</c> and
    ///     <c>benches/</c> as <c>sable test</c> builds them (#404): a type
    ///     error in one fails it, reported against that file.
    /// </summary>
    [Fact]
    public void ATestsTypeErrorIsReported() {
        const string tests = "module ShapesTests\n\nimport Sable.Testing\nimport Shapes\n\n@test\nfn itSquares() {\n    expect(area(2) == 4)\n}\n";
        using var fixture = new PackageFixture();
        fixture.Package("shapes", "shapes", "0.1.0", "",
            ("src/lib.sb", "module Shapes\n\npublic fn area(_ side: Int) -> Int {\n    return side * side\n}\n"),
            ("tests/ShapesTests.sb", tests.Replace("area(2)", "area(\"two\")", StringComparison.Ordinal)));

        Assert.Equal(1, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        Assert.Contains("error[S", fixture.Errors.ToString(), StringComparison.Ordinal);
        Assert.Contains("tests/ShapesTests.sb:8:", fixture.Errors.ToString().Replace('\\', '/'), StringComparison.Ordinal);

        // Mended, the tests are clean; a bench that is not fails it.
        fixture.Write("shapes/tests/ShapesTests.sb", tests);
        fixture.Write("shapes/benches/ShapesBenches.sb", "module ShapesBenches\n\nimport Shapes\n\nfn broken() -> Int {\n    return true\n}\n");
        fixture.Errors.GetStringBuilder().Clear();
        Assert.Equal(1, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        Assert.Contains("benches/ShapesBenches.sb:6:", fixture.Errors.ToString().Replace('\\', '/'), StringComparison.Ordinal);

        File.Delete(Path.Combine(fixture.Root, "shapes", "benches", "ShapesBenches.sb"));
        fixture.Errors.GetStringBuilder().Clear();
        Assert.Equal(0, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
    }

    /// <summary>
    ///     The tests are checked with the dev-dependencies, which only they
    ///     may import; what the library's files say is said once, not again
    ///     with the tests; and the lints are not run over the tests.
    /// </summary>
    [Fact]
    public void TheTestsAreCheckedWithTheDevDependencies() {
        using var fixture = new PackageFixture();
        fixture.Package("helper", "helper", "0.1.0", "", ("src/lib.sb", "module Helper\n\npublic fn two() -> Int {\n    return 2\n}\n"));
        fixture.Package("shapes", "shapes", "0.1.0", "[dev-dependencies]\nhelper = { path = \"../helper\" }\n",
            ("src/lib.sb", Library),
            ("tests/ShapesTests.sb", "module ShapesTests\n\nimport Sable.Testing\nimport Helper\nimport Shapes\n\n@test\nfn itSquares() {\n    let unused = 5\n    expect(area(two()) == 4)\n}\n"));

        Assert.Equal(0, PackageBuilder.Check(fixture.Load("shapes"), fixture.Environment, new BuildRequest()));
        var said = fixture.Errors.ToString().Replace('\\', '/');
        Assert.Single(said.Split("warning[S3300]").Skip(1));
        Assert.Contains("src/lib.sb", said, StringComparison.Ordinal);
        Assert.DoesNotContain("tests/ShapesTests.sb", said, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A warning in a library's body (#460) is the library's own check's
    ///     to report — <c>sable check lib/&lt;Module&gt;</c>, in the library's
    ///     file — and not a program's that is compiled with it.
    /// </summary>
    [Fact]
    public void ALibrarysWarningIsReportedByItsOwnCheckAndNotByAProgram() {
        const string fixture = "module Sable.Fixture\n\nfn quiet() -> Int { return 1 }\n\nfn helper() -> Int {\n    let padding = 0\n    return try quiet() + padding\n}\n";
        var directory = Directory.CreateTempSubdirectory("sable-check-");
        try {
            var module = Directory.CreateDirectory(Path.Combine(directory.FullName, "lib", "Sable.Fixture"));
            File.WriteAllText(Path.Combine(module.FullName, "Fixture.sb"), fixture);

            var (errors, warnings) = CheckCommand.CheckDirectory(module.FullName);
            Assert.Empty(errors);
            var warning = Assert.Single(warnings);
            Assert.StartsWith("warning[S3036]", warning, StringComparison.Ordinal);
            Assert.Contains("Fixture.sb:7:12", warning, StringComparison.Ordinal);
        } finally {
            directory.Delete(recursive: true);
        }

        var program = SyntaxTree.Parse(new SourceText("module M\n@main\nfn main() { }\n", "main.sb"));
        var library = SyntaxTree.Parse(new SourceText(fixture, "lib/Sable.Fixture/Fixture.sb"));
        Assert.Empty(Pipeline.Warnings(Compilation.Create([program, library]), [program]));
    }

    /// <summary>
    ///     The standard library checks clean: no error and no warning in any
    ///     of its files (#460), read from disk as <c>sable check lib</c> reads them.
    /// </summary>
    [Fact]
    public void TheStandardLibraryHasNoWarnings() {
        var (errors, warnings) = CheckCommand.CheckDirectory(Path.Combine(DocExampleTests.RepositoryRoot, "lib"));
        Assert.True(errors.Count == 0 && warnings.Count == 0, string.Join("\n", errors.Concat(warnings)));
    }
}
