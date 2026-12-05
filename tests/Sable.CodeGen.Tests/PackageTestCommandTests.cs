using System.Diagnostics;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>sable test</c> with no file named: the package's library, with its
///     <c>tests/</c> files (which an ordinary build leaves out) and its path
///     dependencies, run under the harness.
/// </summary>
public sealed class PackageTestCommandTests {
    static readonly bool CanBuild = NativeBuild.IsAvailable();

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
    public void TestsAPackageWithItsTestsDirectoryAndAPathDependency() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Package("base", "base", "0.1.0", "",
            ("src/lib.sb", "module Base\n\npublic fn twice(_ n: Int) -> Int {\n    return n * 2\n}\n"));
        var app = fixture.Package("app", "app", "0.1.0", "[dependencies]\nbase = { path = \"../base\" }\n",
            ("src/lib.sb", "module App\n\nimport Base\n\nfn quadruple(_ n: Int) -> Int {\n    return twice(twice(n))\n}\n"),
            ("src/main.sb", "module Main\n\nimport App\n\nfn main() {\n    print(\"main\")\n}\n"),
            ("tests/quadruple.sb", """
                module App

                import Sable.Testing

                @test
                fn quadruplesSmallNumbers() {
                    assertEqual(quadruple(3), 12)
                }

                @test
                fn quadruplesZero() {
                    assertEqual(quadruple(0), 1)
                }
                """));

        var run = Sable(fixture, app, "test");
        Assert.Equal(1, run.ExitCode);
        Assert.Contains("quadruplesSmallNumbers", run.Output + run.Errors, StringComparison.Ordinal);
        Assert.Contains("quadruplesZero", run.Output + run.Errors, StringComparison.Ordinal);

        var filtered = Sable(fixture, app, "test", "SmallNumbers");
        Assert.True(filtered.ExitCode == 0, filtered.Output + filtered.Errors);

        // The tests/ files are not part of an ordinary build.
        var built = Sable(fixture, app, "build");
        Assert.True(built.ExitCode == 0, built.Errors);
    }

    /// <summary>
    ///     A dev-dependency is compiled into the test build, with what it
    ///     depends on — and kept out of an ordinary one, where using it is an error.
    /// </summary>
    [Fact]
    public void ATestBuildHasTheDevDependencies() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Package("digits", "digits", "0.1.0", "",
            ("src/lib.sb", "module Digits\n\npublic fn seven() -> Int {\n    return 7\n}\n"));
        fixture.Package("helper", "helper", "0.1.0", "[dependencies]\ndigits = { path = \"../digits\" }\n",
            ("src/lib.sb", "module Helper\n\nimport Digits\n\npublic fn expected() -> Int {\n    return seven() * 2\n}\n"));
        var app = fixture.Package("app", "app", "0.1.0", "[dev-dependencies]\nhelper = { path = \"../helper\" }\n",
            ("src/lib.sb", "module App\n\npublic fn fourteen() -> Int {\n    return 14\n}\n"),
            ("src/main.sb", "module Main\n\nimport App\n\nfn main() {\n    print(fourteen())\n}\n"),
            ("tests/fourteen.sb", """
                module App

                import Helper
                import Sable.Testing

                @test
                fn fourteenIsTwiceSeven() {
                    assertEqual(fourteen(), expected())
                }
                """));

        var run = Sable(fixture, app, "test");
        Assert.True(run.ExitCode == 0, run.Output + run.Errors);
        Assert.Contains("fourteenIsTwiceSeven", run.Output + run.Errors, StringComparison.Ordinal);

        var built = Sable(fixture, app, "build");
        Assert.True(built.ExitCode == 0, built.Errors);

        // The library itself may not use a dev-dependency.
        File.WriteAllText(Path.Combine(app, "src/lib.sb"), "module App\n\nimport Helper\n\npublic fn fourteen() -> Int {\n    return expected()\n}\n");
        var refused = Sable(fixture, app, "build");
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("Helper", refused.Errors, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A package's harness is kept in <c>target/harness/</c>: running the
    ///     tests again on unchanged sources runs the harness built last, and
    ///     an edit builds it again.
    /// </summary>
    [Fact]
    public void AnUnchangedPackagesTestsAreNotCompiledAgain() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var app = fixture.Package("app", "app", "0.1.0", "",
            ("src/lib.sb", "module App\n\nfn twice(_ n: Int) -> Int {\n    return n * 2\n}\n"),
            ("tests/twice.sb", "module App\n\nimport Sable.Testing\n\n@test\nfn twicesThree() {\n    assertEqual(twice(3), 6)\n}\n"));

        var first = Sable(fixture, app, "test");
        Assert.True(first.ExitCode == 0, first.Output + first.Errors);
        var harness = Path.Combine(app, "target", "harness", "app", "test");
        Assert.True(File.Exists(harness));
        // A package without executables builds none.
        Assert.False(Directory.Exists(Path.Combine(app, "target", "dev")));
        var built = File.GetLastWriteTimeUtc(harness);

        var again = Sable(fixture, app, "test");
        Assert.True(again.ExitCode == 0, again.Output + again.Errors);
        Assert.Contains("twicesThree ... ok", again.Output, StringComparison.Ordinal);
        Assert.Equal(built, File.GetLastWriteTimeUtc(harness));

        fixture.Write("app/src/lib.sb", "module App\n\nfn twice(_ n: Int) -> Int {\n    return n * 3\n}\n");
        var edited = Sable(fixture, app, "test");
        Assert.Equal(1, edited.ExitCode);
        Assert.NotEqual(built, File.GetLastWriteTimeUtc(harness));
    }

    static string Greeter(string greeting) => $$"""
        module Greeter

        public fn greeting(_ name: String) -> String {
            return "{{greeting}}, \(name)"
        }

        """;

    static string GreeterTest(string expected) => $$"""
        module Greeter

        import Sable.Process
        import Sable.Testing

        @test
        async fn theBuiltExecutableRunsTheCommand() {
            let greeter = require(TestContext.executable("greeter"))
            let done = try! await Command(greeter).argument("world").output()
            expect(done.status.code == 3)
            expect(done.output == "{{expected}}\n")
            expect(TestContext.executable("other") == none)
        }

        """;

    /// <summary>
    ///     <c>sable test</c> builds the package's executables first, in the
    ///     profile it tests, and a test finds one by name to run it as a user
    ///     would; built again only when something changed.
    /// </summary>
    [Fact]
    public void ATestRunsThePackagesOwnExecutable() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var app = fixture.Package("greeter", "greeter", "0.1.0", "",
            ("src/lib.sb", Greeter("hello")),
            ("src/main.sb", "module Main\n\nimport Greeter\nimport Sable.IO\n\nfn main() {\n    print(greeting(Environment.arguments()[0]))\n    Runtime.exit(3)\n}\n"),
            ("tests/cli.sb", GreeterTest("hello, world")));

        var first = Sable(fixture, app, "test");
        Assert.True(first.ExitCode == 0, first.Output + first.Errors);
        Assert.Contains("theBuiltExecutableRunsTheCommand ... ok", first.Output, StringComparison.Ordinal);
        var executable = Path.Combine(app, "target", "dev", "greeter" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        Assert.True(File.Exists(executable));
        var built = File.GetLastWriteTimeUtc(executable);

        // Unchanged, it is not built again.
        var again = Sable(fixture, app, "test");
        Assert.True(again.ExitCode == 0, again.Output + again.Errors);
        Assert.Equal(built, File.GetLastWriteTimeUtc(executable));

        // Listing the tests builds nothing.
        Assert.Equal(0, Sable(fixture, app, "test", "--list").ExitCode);

        // A change to what it is built from is in the executable the test runs.
        fixture.Write("greeter/src/lib.sb", Greeter("hi"));
        fixture.Write("greeter/tests/cli.sb", GreeterTest("hi, world"));
        var changed = Sable(fixture, app, "test");
        Assert.True(changed.ExitCode == 0, changed.Output + changed.Errors);
        Assert.NotEqual(built, File.GetLastWriteTimeUtc(executable));

        // With --release, the release profile's.
        var release = Sable(fixture, app, "test", "--release");
        Assert.True(release.ExitCode == 0, release.Output + release.Errors);
        Assert.True(File.Exists(Path.Combine(app, "target", "release", "greeter" + (OperatingSystem.IsWindows() ? ".exe" : ""))));
    }

    /// <summary>
    ///     At a workspace's root, <c>sable test</c> tests every member in turn
    ///     — not the first alone — and says how each did; one with nothing to
    ///     test is passed over, and <c>-p</c> names one (#488).
    /// </summary>
    [Fact]
    public void AtAWorkspacesRootEveryMemberIsTested() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Write("sable.toml", "[workspace]\nmembers = [\"packages/*\"]\n");
        fixture.Package("packages/a", "a", "0.1.0", "",
            ("src/lib.sb", "module A\n\npublic fn one() -> Int {\n    return 1\n}\n"),
            ("tests/OneTests.sb", """
                module A

                import Sable.Testing

                @test
                fn oneIsOne() {
                    expect(one() == 1)
                }
                """));
        fixture.Package("packages/b", "b", "0.1.0", "",
            ("src/lib.sb", "module B\n\npublic fn two() -> Int {\n    return 2\n}\n"),
            ("tests/TwoTests.sb", """
                module B

                import Sable.Testing

                @test
                fn twoIsTwo() {
                    expect(two() == 2)
                }

                @test
                fn twoIsOne() {
                    expect(two() == 1)
                }
                """));
        fixture.Package("packages/c", "c", "0.1.0", "",
            ("src/main.sb", "module Main\n\nfn main() {\n    print(\"c\")\n}\n"));

        var listed = Sable(fixture, fixture.Root, "test", "--list");
        Assert.True(listed.ExitCode == 0, listed.Output + listed.Errors);
        Assert.Contains("A.oneIsOne", listed.Output, StringComparison.Ordinal);
        Assert.Contains("B.twoIsOne", listed.Output, StringComparison.Ordinal);

        var run = Sable(fixture, fixture.Root, "test");
        Assert.True(run.ExitCode == 1, run.Output + run.Errors);
        Assert.Contains("A.oneIsOne ... ok", run.Output, StringComparison.Ordinal);
        Assert.Contains("B.twoIsOne ... FAILED", run.Output, StringComparison.Ordinal);
        Assert.Contains("workspace: 2 of 3 members tested", run.Output, StringComparison.Ordinal);
        Assert.Contains("  a: ok. 1 passed; 0 failed", run.Output, StringComparison.Ordinal);
        Assert.Contains("  b: FAILED. 1 passed; 1 failed", run.Output, StringComparison.Ordinal);
        Assert.Contains("  c: nothing to test", run.Output, StringComparison.Ordinal);

        // One member, named.
        var one = Sable(fixture, fixture.Root, "test", "-p", "a");
        Assert.True(one.ExitCode == 0, one.Output + one.Errors);
        Assert.DoesNotContain("B.", one.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("workspace:", one.Output, StringComparison.Ordinal);

        // A benchmark is of one package: at the root, it says which there are.
        var bench = Sable(fixture, fixture.Root, "bench");
        Assert.Equal(1, bench.ExitCode);
        Assert.Contains("several packages (a, b, c): say which with -p", bench.Errors, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <c>sable test --doc</c> runs the package's own doc examples, not its
    ///     dependencies': theirs are run by testing them, from their own
    ///     directory, where those that read their own files find them (#500).
    /// </summary>
    [Fact]
    public void DocExamplesAreThePackagesOwnNotItsDependencies() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var lib = fixture.Package("base", "base", "0.1.0", "",
            ("src/lib.sb", """
                module Base

                import Sable.IO

                /// ```sable
                /// assert(twice(2) == 4)
                /// ```
                public fn twice(_ n: Int) -> Int {
                    return n * 2
                }

                /// Reads a file of its own repository, as a dependency's example may.
                ///
                /// ```sable
                /// assert(File.exists("fixtures/base.txt"))
                /// ```
                public fn fixture() -> Bool {
                    return File.exists("fixtures/base.txt")
                }
                """),
            ("fixtures/base.txt", "base"));
        var app = fixture.Package("app", "app", "0.1.0", "[dependencies]\nbase = { path = \"../base\" }\n",
            ("src/lib.sb", """
                module App

                import Base

                /// ```sable
                /// assert(quadruple(1) == 4)
                /// ```
                public fn quadruple(_ n: Int) -> Int {
                    return twice(twice(n))
                }
                """));

        var run = Sable(fixture, app, "test", "--doc");
        Assert.True(run.ExitCode == 0, run.Output + run.Errors);
        Assert.Contains("App.doc_quadruple_1 ... ok", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Base.doc_", run.Output, StringComparison.Ordinal);

        // Tested itself, the dependency runs them, from its own directory.
        var own = Sable(fixture, lib, "test", "--doc");
        Assert.True(own.ExitCode == 0, own.Output + own.Errors);
        Assert.Contains("Base.doc_twice_1 ... ok", own.Output, StringComparison.Ordinal);
        Assert.Contains("Base.doc_fixture_1 ... ok", own.Output, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A malformed <c>sable.toml</c> or a dependency that cannot be resolved
    ///     is reported by <c>sable test</c> and <c>sable bench</c> as by
    ///     <c>sable build</c>: the message, and exit code 1, not a crash (#532).
    /// </summary>
    [Theory]
    [InlineData("test")]
    [InlineData("bench")]
    public void ABadManifestOrAnUnresolvableDependencyIsReportedNotThrown(string command) {
        using var fixture = new PackageFixture();
        var malformed = fixture.Package("malformed", "malformed", "0.1.0", "bogus = = 3\n",
            ("src/lib.sb", "module Malformed\n"));
        var unresolvable = fixture.Package("unresolvable", "unresolvable", "0.1.0", "[dependencies]\nnosuchpkg = \"1.0\"\n",
            ("src/lib.sb", "module Unresolvable\n"));

        var bad = Sable(fixture, malformed, command);
        Assert.True(bad.ExitCode == 1, bad.Output + bad.Errors);
        Assert.Contains("sable.toml:4: (syntax):", bad.Errors, StringComparison.Ordinal);
        Assert.StartsWith("error: ", bad.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("error: error:", bad.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", bad.Errors, StringComparison.Ordinal);

        var missing = Sable(fixture, unresolvable, command);
        Assert.True(missing.ExitCode == 1, missing.Output + missing.Errors);
        Assert.Contains("cannot resolve dependencies", missing.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", missing.Errors, StringComparison.Ordinal);
    }
}
