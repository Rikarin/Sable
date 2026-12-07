using System.Text.Json.Nodes;
using Sable.Driver.Commands;
using Sable.Driver.Packages;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The <c>sable</c> binary's own surface (docs/05 §5.1): <c>--version</c>,
///     <c>help</c>, completions, the options every command takes, toolchains
///     and <c>bindgen</c>.
/// </summary>
public sealed class CliTests {
    [Fact]
    public void VersionAndHelpForACommand() {
        using var fixture = new PackageFixture();
        var version = SableProcess.Run(fixture.Root, fixture.Home, "--version");
        Assert.Equal(0, version.ExitCode);
        Assert.StartsWith($"sable {Toolchains.RunningVersion} (", version.Output, StringComparison.Ordinal);
        Assert.Equal(version.Output, SableProcess.Run(fixture.Root, fixture.Home, "-V").Output);

        var help = SableProcess.Run(fixture.Root, fixture.Home, "help", "build");
        Assert.Equal(0, help.ExitCode);
        Assert.Equal(SableProcess.Run(fixture.Root, fixture.Home, "build", "--help").Output, help.Output);
        Assert.Contains("--release", help.Output, StringComparison.Ordinal);

        var general = SableProcess.Run(fixture.Root, fixture.Home, "--help");
        Assert.Contains("--message-format", general.Output, StringComparison.Ordinal);
        Assert.Contains("toolchain", general.Output, StringComparison.Ordinal);
        Assert.Equal(2, SableProcess.Run(fixture.Root, fixture.Home, "help", "nothing").ExitCode);
    }

    /// <summary>
    ///     An empty <c>name[@version]</c> is a usage error for <c>yank</c>,
    ///     and not a package name for <c>add</c> and <c>install</c>, not a
    ///     crash (#538).
    /// </summary>
    [Fact]
    public void AnEmptyPackageSpecificationIsRefused() {
        using var fixture = new PackageFixture();
        var yank = SableProcess.Run(fixture.Root, fixture.Home, "yank", "");
        Assert.True(yank.ExitCode == 2, yank.Output + yank.Errors);
        Assert.Contains("usage: sable yank", yank.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", yank.Errors, StringComparison.Ordinal);

        var package = fixture.Package("app", "app", "0.1.0", "", ("src/main.sb", "module Main\n\nfn main() {\n}\n"));
        var add = SableProcess.Run(package, fixture.Home, "add", "");
        Assert.True(add.ExitCode == 1, add.Output + add.Errors);
        Assert.Contains("'' is not a package name", add.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", add.Errors, StringComparison.Ordinal);

        var install = SableProcess.Run(fixture.Root, fixture.Home, "install", "");
        Assert.True(install.ExitCode == 1, install.Output + install.Errors);
        Assert.Contains("'' is not a package name", install.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("Unhandled exception", install.Errors, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", "", null)]
    [InlineData("mathx", "mathx", null)]
    [InlineData("mathx@1.2", "mathx", "1.2")]
    [InlineData("alice/mathx@", "alice/mathx", "")]
    [InlineData("@x", "@x", null)]
    [InlineData("a@b@c", "a", "b@c")]
    public void APackageSpecificationIsSplitAtItsAt(string specification, string name, string? version) =>
        Assert.Equal((name, version), Manifest.SplitSpecification(specification));

    [Fact]
    public void TestAndBenchSayAFileIsOptional() {
        Assert.Contains("usage: sable test [<file.sb>|<directory>...]", new TestCommand().Usage, StringComparison.Ordinal);
        Assert.Contains("usage: sable bench [<file.sb>|<directory>...]", new BenchCommand().Usage, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalOptionsAreTakenFromAnywhereBeforeTheProgramsArguments() {
        var (options, rest) = GlobalOptions.Parse(["-q", "build", "--release", "-j4", "--offline", "--color=never", "--", "-v"], out _)!.Value;
        Assert.Equal(Verbosity.Quiet, options.Verbosity);
        Assert.Equal(4, options.Jobs);
        Assert.True(options.Offline);
        Assert.Equal(ColorChoice.Never, options.Color);
        Assert.Equal(["build", "--release", "--", "-v"], rest);

        (options, rest) = GlobalOptions.Parse(["check", "--message-format", "json", "-j", "2", "-v"], out _)!.Value;
        Assert.Equal(MessageFormat.Json, options.MessageFormat);
        Assert.Equal(2, options.Jobs);
        Assert.Equal(Verbosity.Verbose, options.Verbosity);
        Assert.Equal(["check"], rest);

        Assert.Null(GlobalOptions.Parse(["-j", "none"], out var error));
        Assert.Contains("-j takes a number", error, StringComparison.Ordinal);
        Assert.Null(GlobalOptions.Parse(["--color=sometimes"], out error));
        Assert.Contains("auto, always or never", error, StringComparison.Ordinal);
        Assert.Null(GlobalOptions.Parse(["--message-format=xml"], out _));
    }

    [Fact]
    public void JsonMessagesCarryEachDiagnosticsFields() {
        using var fixture = new PackageFixture();
        fixture.Write("bad.sb", "module M\n\nfn main() {\n    let x: Int = \"a\"\n}\n");
        var result = SableProcess.Run(fixture.Root, fixture.Home, "check", "bad.sb", "--message-format=json");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("", result.Errors);

        var messages = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static l => JsonNode.Parse(l)!.AsObject()).ToList();
        var diagnostic = Assert.Single(messages, static m => m["type"]!.GetValue<string>() == "diagnostic");
        Assert.Equal("error", diagnostic["severity"]!.GetValue<string>());
        Assert.Equal("S3004", diagnostic["code"]!.GetValue<string>());
        Assert.Equal("bad.sb", diagnostic["file"]!.GetValue<string>());
        Assert.Equal(4, diagnostic["line"]!.GetValue<int>());
        Assert.Equal(18, diagnostic["column"]!.GetValue<int>());
        Assert.Contains("expected 'Int'", diagnostic["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("^^^", diagnostic["rendered"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void JsonMessagesForAManifestsErrorsAndStatusLines() {
        var output = new StringWriter();
        using (var writer = new JsonMessageWriter(output)) {
            writer.WriteLine("   Compiling app v1.0.0");
            writer.WriteLine("error: /p/sable.toml:3: package.version: '1.x' is not a version");
            writer.WriteLine();
        }

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("message", lines[0]["type"]!.GetValue<string>());
        Assert.Equal("   Compiling app v1.0.0", lines[0]["text"]!.GetValue<string>());
        Assert.Equal("/p/sable.toml", lines[1]["file"]!.GetValue<string>());
        Assert.Equal(3, lines[1]["line"]!.GetValue<int>());
        Assert.Equal("package.version: '1.x' is not a version", lines[1]["message"]!.GetValue<string>());
    }

    [Fact]
    public void ColourIsAskedForOrLeftOut() {
        Assert.Equal("\e[1;31merror[S3004]:\e[0m bad", ColorWriter.Colour("error[S3004]: bad"));
        Assert.Equal("\e[1;33mwarning:\e[0m odd", ColorWriter.Colour("warning: odd"));
        Assert.Equal("\e[1;32m   Compiling\e[0m app v1.0.0", ColorWriter.Colour("   Compiling app v1.0.0"));
        Assert.Equal("plain text", ColorWriter.Colour("plain text"));

        using var fixture = new PackageFixture();
        fixture.Write("bad.sb", "module M\n\nfn main() {\n    let x: Int = \"a\"\n}\n");
        Assert.Contains("\e[1;31merror", SableProcess.Run(fixture.Root, fixture.Home, "--color=always", "check", "bad.sb").Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("\e[", SableProcess.Run(fixture.Root, fixture.Home, "check", "bad.sb").Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("\e[", SableProcess.Run(fixture.Root, fixture.Home, new Dictionary<string, string?> { ["NO_COLOR"] = "1" }, "--color=auto", "check", "bad.sb").Errors, StringComparison.Ordinal);
    }

    [Fact]
    public void QuietLeavesOutTheStatusLines() {
        using var fixture = new PackageFixture();
        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "new", "app", "--lib").ExitCode);
        var app = Path.Combine(fixture.Root, "app");
        Assert.Contains("Checking app", SableProcess.Run(app, fixture.Home, "check").Errors, StringComparison.Ordinal);
        var quiet = SableProcess.Run(app, fixture.Home, "check", "-q");
        Assert.Equal(0, quiet.ExitCode);
        Assert.Equal("", quiet.Errors);
    }

    [Fact]
    public void OfflineResolvesFromTheCacheOnly() {
        using var fixture = new PackageFixture();
        fixture.PublishLibrary("numbers", "1.0.0", value: "10");
        fixture.Package("app", "app", "1.0.0", "[dependencies]\nnumbers = \"1\"\n", ("src/lib.sb", "module App\n"));
        var offline = fixture.Environment with { Offline = true };

        var error = Assert.ThrowsAny<Exception>(() => PackageGraph.Resolve(fixture.Load("app"), offline));
        Assert.Contains("--offline", error.Message, StringComparison.Ordinal);

        // Once it is in the cache, offline is enough.
        PackageGraph.Resolve(fixture.Load("app"), fixture.Environment);
        Assert.Equal("numbers", PackageGraph.Resolve(fixture.Load("app"), offline).Packages["numbers"].Name);

        var adding = Assert.Throws<PackageException>(() => PackageOperations.Add(fixture.Load("app"), offline, fixture.Load("app").Members[0], "other", false, null));
        Assert.Contains("--offline", adding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbedPutsFilesInTheProgramAndTheirChangesInTheBuild() {
        // spec/SYNTAX.md §21.1 (#496): a file's text, and a directory's files by path.
        using var fixture = new PackageFixture();
        fixture.Write("res/a.txt", "héllo");
        fixture.Write("res/sub/b.txt", "two");
        fixture.Write("res/c.md", "not taken");
        fixture.Write("main.sb", """
            module Main

            let greeting = #embed("res/a.txt")

            fn main() {
                print(greeting)
                for file in #embed(directory: "res", matching: "**/*.txt") {
                    print("\(file.path) \(file.text)")
                }
                print(#embed(directory: "res").count)
            }

            """);
        var ran = SableProcess.Run(fixture.Root, fixture.Home, "run", "main.sb");
        Assert.True(ran.ExitCode == 0, ran.Errors);
        // The fixture ends each file with a line feed, which is part of its text.
        Assert.Equal("héllo\n\na.txt héllo\n\nsub/b.txt two\n\n3\n", ran.Output.ReplaceLineEndings("\n"));

        // What is embedded is part of the build.
        fixture.Write("res/a.txt", "changed");
        Assert.StartsWith("changed\n", SableProcess.Run(fixture.Root, fixture.Home, "run", "main.sb").Output.ReplaceLineEndings("\n"), StringComparison.Ordinal);

        fixture.Write("bad.sb", "module Main\n\nfn main() {\n    print(#embed(\"missing.txt\"))\n}\n");
        var bad = SableProcess.Run(fixture.Root, fixture.Home, "check", "bad.sb");
        Assert.Equal(1, bad.ExitCode);
        Assert.Contains("error[S3690]: there is no file 'missing.txt' to embed", bad.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public void APackagesEmbedsAreFoundWhenItIsCheckedAsWhenItIsBuilt() {
        // 'sable check' of a package parsed its files with no directory, so
        // every '#embed' in it was S3690 where 'sable run' read the file (#496).
        using var fixture = new PackageFixture();
        var package = fixture.Package("app", "app", "0.1.0", "",
            ("src/res/a.txt", "embedded"),
            ("src/main.sb", "module Main\n\nlet text: String = #embed(\"res/a.txt\")\n\nfn main() {\n    print(text)\n}\n"));

        var checkedPackage = SableProcess.Run(package, fixture.Home, "check");
        Assert.True(checkedPackage.ExitCode == 0, checkedPackage.Errors);
        Assert.DoesNotContain("S3690", checkedPackage.Errors, StringComparison.Ordinal);

        var ran = SableProcess.Run(package, fixture.Home, "run");
        Assert.True(ran.ExitCode == 0, ran.Errors);
        Assert.StartsWith("embedded\n", ran.Output.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public void DumpIsTheSameWhateverTheCacheHeld() {
        // The first build in a cache checks and lowers the standard library
        // whole; 'sable dump' is the same from a cold cache as from a warm one (#496).
        using var fixture = new PackageFixture();
        fixture.Write("main.sb", """
            module Main

            fn main() {
                let words = ["b", "a"].sorted()
                print(words.joined(separator: ", "))
            }

            """);
        var cold = SableProcess.Run(fixture.Root, fixture.Home, "dump", "ir", "main.sb", "-O2");
        var warm = SableProcess.Run(fixture.Root, fixture.Home, "dump", "ir", "main.sb", "-O2");
        Assert.True(cold.ExitCode == 0, cold.Errors);
        Assert.Contains("define", cold.Output, StringComparison.Ordinal);
        Assert.Equal(cold.Output, warm.Output);

        var passes = SableProcess.Run(fixture.Root, fixture.Home, "dump", "sil", "main.sb", "--each-pass");
        Assert.StartsWith("// after lowering\n", passes.Output, StringComparison.Ordinal);
        Assert.Contains("// after promote-slots\n", passes.Output, StringComparison.Ordinal);

        var tree = SableProcess.Run(fixture.Root, fixture.Home, "dump", "tree", "main.sb", "main.sb");
        Assert.StartsWith("=== main.sb\nCompilationUnit 0..", tree.Output, StringComparison.Ordinal);
        var symbols = SableProcess.Run(fixture.Root, fixture.Home, "dump", "symbols", "main.sb");
        Assert.True(symbols.ExitCode == 0, symbols.Errors);
        Assert.StartsWith("#0 ", symbols.Output, StringComparison.Ordinal);
        var bound = SableProcess.Run(fixture.Root, fixture.Home, "dump", "bound", "main.sb");
        Assert.True(bound.ExitCode == 0, bound.Errors);
        Assert.StartsWith("body FunctionDeclaration ", bound.Output, StringComparison.Ordinal);
        Assert.Equal(2, SableProcess.Run(fixture.Root, fixture.Home, "dump", "bytecode", "main.sb").ExitCode);
    }

    [Fact]
    public void CompletionsNameEveryCommandAndItsOptions() {
        using var fixture = new PackageFixture();
        foreach (var shell in (string[])["bash", "zsh", "fish"]) {
            var script = SableProcess.Run(fixture.Root, fixture.Home, "completions", shell);
            Assert.Equal(0, script.ExitCode);
            foreach (var command in Command.All) {
                Assert.Contains(command.Name, script.Output, StringComparison.Ordinal);
            }

            // fish names a long option without its dashes.
            Assert.Contains(shell == "fish" ? "-l 'release'" : "--release", script.Output, StringComparison.Ordinal);
            Assert.Contains(shell == "fish" ? "-l 'offline'" : "--offline", script.Output, StringComparison.Ordinal);
        }

        Assert.Equal(2, SableProcess.Run(fixture.Root, fixture.Home, "completions", "powershell").ExitCode);

        // bash can read what it is given.
        if (File.Exists("/bin/bash")) {
            var path = fixture.Write("sable.bash", SableProcess.Run(fixture.Root, fixture.Home, "completions", "bash").Output);
            using var bash = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/bash", ["-n", path]) { RedirectStandardError = true })!;
            var errors = bash.StandardError.ReadToEnd();
            bash.WaitForExit();
            Assert.True(bash.ExitCode == 0, errors);
        }
    }

    [Fact]
    public void ToolchainsInstallListAndPin() {
        if (OperatingSystem.IsWindows()) {
            return;
        }

        using var fixture = new PackageFixture();

        // A stand-in toolchain: a 'sable' that says who it is and what it was asked.
        var build = Path.Combine(fixture.Root, "build-9.9.9");
        var fake = fixture.Write("build-9.9.9/sable", "#!/bin/sh\necho \"toolchain 9.9.9: $*\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var installed = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "install", "9.9.9", "--from", build);
        Assert.True(installed.ExitCode == 0, installed.Errors);
        Assert.True(File.Exists(Path.Combine(fixture.Home, "toolchains", "9.9.9", "sable")));
        Assert.Equal(1, SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "install", "9.9.9", "--from", build).ExitCode);
        // A release that is not there, from a release server that is a directory: never the network.
        var noReleases = new Dictionary<string, string?> { [Toolchains.ReleasesVariable] = Directory.CreateDirectory(Path.Combine(fixture.Root, "no-releases")).FullName };
        var absent = SableProcess.Run(fixture.Root, fixture.Home, noReleases, "toolchain", "install", "1.2.3");
        Assert.Equal(1, absent.ExitCode);
        Assert.Contains("there is no toolchain 1.2.3", absent.Errors, StringComparison.Ordinal);

        var list = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "list");
        Assert.Contains($"{Toolchains.RunningVersion} (this one)", list.Output, StringComparison.Ordinal);
        Assert.Contains("9.9.9", list.Output, StringComparison.Ordinal);

        // A pinned package is built by its toolchain.
        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "new", "app").ExitCode);
        var app = Path.Combine(fixture.Root, "app");
        Assert.Equal(0, SableProcess.Run(Path.Combine(app, "src"), fixture.Home, "toolchain", "pin", "9.9.9").ExitCode);
        Assert.Equal("9.9.9\n", File.ReadAllText(Path.Combine(app, Toolchains.PinFile)));
        var redirected = SableProcess.Run(app, fixture.Home, "build", "--release");
        Assert.Equal(0, redirected.ExitCode);
        Assert.Equal("toolchain 9.9.9: build --release\n", redirected.Output);
        Assert.Contains("9.9.9 (pinned here)", SableProcess.Run(app, fixture.Home, "toolchain", "list").Output, StringComparison.Ordinal);

        // A pin on a toolchain that is not there stops the build, and says how to get it.
        Assert.Equal(0, SableProcess.Run(app, fixture.Home, "toolchain", "uninstall", "9.9.9").ExitCode);
        var missing = SableProcess.Run(app, fixture.Home, "check");
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("pins toolchain 9.9.9, which is not installed", missing.Errors, StringComparison.Ordinal);

        Assert.Equal(0, SableProcess.Run(app, fixture.Home, "toolchain", "pin", Toolchains.RunningVersion).ExitCode);
        Assert.Equal(0, SableProcess.Run(app, fixture.Home, "check").ExitCode);
    }

    /// <summary>
    ///     <c>sable toolchain default</c>: which toolchain <c>$SABLE_HOME/bin/sable</c>
    ///     runs — a link on macOS and Linux, <c>bin\sable.cmd</c> reading
    ///     <c>default-toolchain</c> on Windows — set, printed, marked in the
    ///     list, and kept from being uninstalled.
    /// </summary>
    [Fact]
    public void ToolchainsDefault() {
        using var fixture = new PackageFixture();
        var entry = Toolchains.DefaultEntry(fixture.Home);

        // Stand-in toolchains: on Windows a copy of cmd.exe, which runs what it is given after /c.
        foreach (var version in (string[])["9.9.7", "9.9.9"]) {
            if (OperatingSystem.IsWindows()) {
                Directory.CreateDirectory(Path.Combine(fixture.Root, $"build-{version}"));
                File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(fixture.Root, $"build-{version}", "sable.exe"));
            } else {
                var fake = fixture.Write($"build-{version}/sable", $"#!/bin/sh\necho \"toolchain {version}: $*\"\n");
                File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var none = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default");
        Assert.Equal(1, none.ExitCode);
        Assert.Contains("there is no default toolchain", none.Errors, StringComparison.Ordinal);
        var absent = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default", "9.9.9");
        Assert.Equal(1, absent.ExitCode);
        Assert.Contains("toolchain 9.9.9 is not installed: 'sable toolchain install 9.9.9' installs it", absent.Errors, StringComparison.Ordinal);
        Assert.False(File.Exists(entry));

        foreach (var version in (string[])["9.9.7", "9.9.9"]) {
            var installed = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "install", version, "--from", Path.Combine(fixture.Root, $"build-{version}"));
            Assert.True(installed.ExitCode == 0, installed.Errors);
        }

        var set = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default", "9.9.9");
        Assert.True(set.ExitCode == 0, set.Errors);
        Assert.Equal("9.9.9", SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default").Output.TrimEnd());
        Assert.Equal(OperatingSystem.IsWindows() ? "hello" : "toolchain 9.9.9: hello", RunDefault("hello").Stdout.Trim());
        var list = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "list").Output;
        Assert.Contains("9.9.9 (default)", list, StringComparison.Ordinal);
        Assert.DoesNotContain("9.9.7 (default)", list, StringComparison.Ordinal);

        // The default is not uninstalled: bin/sable would run nothing.
        var refused = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "uninstall", "9.9.9");
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("toolchain 9.9.9 is the default", refused.Errors, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(fixture.Home, "toolchains", "9.9.9")));

        // Switched, and replaced whole: nothing is left beside it.
        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default", "9.9.7").ExitCode);
        Assert.Equal("9.9.7", SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default").Output.TrimEnd());
        Assert.Equal(["sable" + (OperatingSystem.IsWindows() ? ".cmd" : "")], Directory.GetFileSystemEntries(Path.GetDirectoryName(entry)!).Select(Path.GetFileName));
        if (OperatingSystem.IsWindows()) {
            Assert.Equal("9.9.7\r\n", File.ReadAllText(Path.Combine(fixture.Home, Toolchains.DefaultFile)));
            Assert.Equal(7, RunDefault("exit 7").ExitCode);
        } else {
            // The link install.sh writes.
            Assert.Equal("../toolchains/9.9.7/sable", new FileInfo(entry).LinkTarget);
            Assert.Equal("toolchain 9.9.7: hello", RunDefault("hello").Stdout.Trim());
        }

        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "uninstall", "9.9.9").ExitCode);

        // A sable that is not a toolchain's (a build published into bin) is left as it is.
        var published = OperatingSystem.IsWindows() ? Path.Combine(fixture.Home, "bin", "sable.exe") : entry;
        File.Delete(published);
        File.WriteAllText(published, "a build");
        var kept = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default", "9.9.7");
        Assert.Equal(1, kept.ExitCode);
        Assert.Contains("move it away", kept.Errors, StringComparison.Ordinal);
        Assert.Equal("a build", File.ReadAllText(published));

        // bin/sable run as the shell runs it: with "hello", the stand-in says it; on Windows cmd.exe is given /c.
        ChildProcess.Result RunDefault(string command) {
            var start = OperatingSystem.IsWindows()
                ? new System.Diagnostics.ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", entry, "/c" } }
                : new System.Diagnostics.ProcessStartInfo(entry);
            foreach (var word in (OperatingSystem.IsWindows() && command == "hello" ? "echo hello" : command).Split(' ')) {
                start.ArgumentList.Add(word);
            }

            start.RedirectStandardOutput = start.RedirectStandardError = start.RedirectStandardInput = true;
            return ChildProcess.Run(start, ChildProcess.ProgramLimit);
        }
    }

    /// <summary>
    ///     <c>tools/release/install.sh</c> and <c>sable toolchain default</c> keep
    ///     the default in one place: each reads what the other wrote.
    /// </summary>
    [Fact]
    public void InstallScriptAndToolchainDefaultAgree() {
        if (OperatingSystem.IsWindows() || Toolchains.ReleasePlatform is not { } platform || !File.Exists("/bin/sh")) {
            return;
        }

        using var fixture = new PackageFixture();
        var name = $"sable-9.9.6-{platform}";
        var fake = fixture.Write($"staging/{name}/sable", "#!/bin/sh\necho \"toolchain 9.9.6: $*\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var archive = Path.Combine(fixture.Root, name + ".tar.gz");
        using (var file = File.Create(archive))
        using (var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest)) {
            System.Formats.Tar.TarFile.CreateFromDirectory(Path.Combine(fixture.Root, "staging"), gzip, includeBaseDirectory: false);
        }

        ChildProcess.Result Install() {
            var start = new System.Diagnostics.ProcessStartInfo("/bin/sh") {
                ArgumentList = { Path.Combine(DocExampleTests.RepositoryRoot, "tools", "release", "install.sh"), "--archive", archive },
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            };
            start.Environment["SABLE_HOME"] = fixture.Home;
            return ChildProcess.Run(start, ChildProcess.ProgramLimit);
        }

        var script = Install();
        Assert.True(script.ExitCode == 0, script.Stderr);
        Assert.Equal("9.9.6", SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default").Output.TrimEnd());

        var build = fixture.Write("build-9.9.5/sable", "#!/bin/sh\necho \"toolchain 9.9.5: $*\"\n");
        File.SetUnixFileMode(build, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "install", "9.9.5", "--from", Path.GetDirectoryName(build)!).ExitCode);
        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default", "9.9.5").ExitCode);
        var link = Toolchains.DefaultEntry(fixture.Home);
        Assert.Equal("../toolchains/9.9.5/sable", new FileInfo(link).LinkTarget);

        // Run again for a version already installed, the script makes it the default again.
        script = Install();
        Assert.True(script.ExitCode == 0, script.Stderr);
        Assert.Contains("is now toolchain 9.9.6: --version", script.Stderr, StringComparison.Ordinal);
        Assert.Equal("9.9.6", SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "default").Output.TrimEnd());
    }

    /// <summary>
    ///     <c>sable toolchain install &lt;version&gt;</c> from a release server —
    ///     here a directory laid out as GitHub's releases are, as
    ///     release.yml publishes them — checked against its SHA256SUMS.
    /// </summary>
    [Fact]
    public void ToolchainsInstallFromARelease() {
        // No toolchain is released for Windows on Arm or Intel Macs.
        if (Toolchains.ReleasePlatform is not { } platform) {
            return;
        }

        using var fixture = new PackageFixture();
        var name = $"sable-9.9.8-{platform}";
        // Installing runs nothing: a toolchain is a directory with its sable (sable.exe on Windows) in it.
        var executable = OperatingSystem.IsWindows() ? "sable.exe" : "sable";
        var fake = fixture.Write($"staging/{name}/{executable}", "#!/bin/sh\necho \"toolchain 9.9.8: $*\"\n");
        if (!OperatingSystem.IsWindows()) {
            File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var releases = Path.Combine(fixture.Root, "releases");
        var release = Directory.CreateDirectory(Path.Combine(releases, "v9.9.8")).FullName;
        var archive = Path.Combine(release, name + ".tar.gz");
        using (var file = File.Create(archive))
        using (var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest)) {
            System.Formats.Tar.TarFile.CreateFromDirectory(Path.Combine(fixture.Root, "staging"), gzip, includeBaseDirectory: false);
        }

        var sum = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(archive)));
        var environment = new Dictionary<string, string?> { [Toolchains.ReleasesVariable] = releases };

        // A checksum that does not match installs nothing.
        File.WriteAllText(Path.Combine(release, "SHA256SUMS"), $"{new string('0', 64)}  {name}.tar.gz\n");
        var tampered = SableProcess.Run(fixture.Root, fixture.Home, environment, "toolchain", "install", "9.9.8");
        Assert.Equal(1, tampered.ExitCode);
        Assert.Contains("does not match its checksum", tampered.Errors, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(fixture.Home, "toolchains", "9.9.8")));

        File.WriteAllText(Path.Combine(release, "SHA256SUMS"), $"{new string('1', 64)}  other.tar.gz\n{sum}  {name}.tar.gz\n");
        var installed = SableProcess.Run(fixture.Root, fixture.Home, environment, "toolchain", "install", "9.9.8");
        Assert.True(installed.ExitCode == 0, installed.Errors);
        Assert.True(File.Exists(Path.Combine(fixture.Home, "toolchains", "9.9.8", executable)));
        Assert.Contains("9.9.8", SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "list").Output, StringComparison.Ordinal);

        var again = SableProcess.Run(fixture.Root, fixture.Home, environment, "toolchain", "install", "9.9.8");
        Assert.Equal(1, again.ExitCode);
        Assert.Contains("already installed", again.Errors, StringComparison.Ordinal);
    }

    const string Header = """
                          #include <stdint.h>
                          #include <stddef.h>
                          #define SCALE 3
                          #define MASK 0x10
                          typedef struct { int32_t x, y; } Point;
                          struct Size { double w; double h; };
                          enum Colour { RED, GREEN = 5, BLUE };
                          typedef struct { int *items; } Holder;
                          int add(int a, int b);
                          double area(struct Size s);
                          Point scale_point(Point p, int64_t by);
                          size_t length(void);
                          const char *name(int id);
                          int sum(int count, ...);
                          int hold(Holder h);
                          _Bool is_red(enum Colour c);
                          int match(int in);
                          struct sealed;
                          typedef struct Size Extent;
                          double wide(Extent e);
                          void (*(*finder)(int))(void);
                          void *find(void (*(*finder)(int))(void));
                          struct Bits { int low : 4; };
                          typedef struct Node { struct Node *next; long value; } Node;
                          typedef int visit(void *context, const Node *node);
                          struct sealed *open_sealed(const char *path, unsigned long flags);
                          int walk(const Node *first, visit *each, void *context);
                          void each(int (*call)(int, void *), void *context);
                          void blank(struct Bits *bits);
                          union Either { int i; float f; };
                          int either(union Either e);
                          static inline int helper(int x) { return x; }
                          typedef unsigned int TFlags;
                          typedef enum TFlagBits { T_A = 1, T_B = 2, T_C = 4 } TFlagBits;
                          TFlags flip(TFlags f);
                          typedef struct Quad { float q[4]; } Quad;
                          Quad doubled(Quad q);
                          typedef struct Rgba { float c[4]; int n; } Rgba;
                          void brighten(Rgba *c);
                          struct Packed2 { unsigned lo : 3; int hi : 5; unsigned rest : 24; };
                          int packed_sum(struct Packed2 p);
                          #define T_DEFINE_HANDLE(object) typedef struct object##_T *object;
                          T_DEFINE_HANDLE(Box)
                          Box make_box(int v);
                          int box_value(Box b);
                          int box_twice(Box b);
                          typedef void (*TVoidFunction)(void);
                          TVoidFunction tGetBoxProcAddr(Box b, const char *name);
                          typedef enum TStructureType { T_STRUCTURE_TYPE_LINK_INFO = 7 } TStructureType;
                          typedef struct TLinkInfo { TStructureType sType; const void *pNext; int value; } TLinkInfo;
                          int link_sum(const TLinkInfo *first);
                          """;

    const string Implementation = """
                                  #include "shapes.h"
                                  int add(int a, int b) { return a + b; }
                                  double area(struct Size s) { return s.w * s.h; }
                                  Point scale_point(Point p, int64_t by) { Point r = { p.x * (int32_t)by, p.y * (int32_t)by }; return r; }
                                  size_t length(void) { return 7; }
                                  const char *name(int id) { return "x"; }
                                  int sum(int count, ...) { return 0; }
                                  int hold(Holder h) { return 0; }
                                  _Bool is_red(enum Colour c) { return c == RED; }
                                  int match(int in) { return in * 2; }
                                  struct sealed *open_sealed(const char *path, unsigned long flags) { return 0; }
                                  int walk(const Node *first, visit *each, void *context) {
                                      int total = 0;
                                      for (; first; first = first->next) { total += each(context, first); }
                                      return total;
                                  }
                                  void each(int (*call)(int, void *), void *context) { call(1, context); call(2, context); }
                                  double wide(Extent e) { return e.w; }
                                  void *find(void (*(*finder)(int))(void)) { return 0; }
                                  void blank(struct Bits *bits) { }
                                  int either(union Either e) { return e.i; }
                                  #include <string.h>
                                  TFlags flip(TFlags f) { return f ^ (T_A | T_C); }
                                  Quad doubled(Quad q) { for (int i = 0; i < 4; i++) q.q[i] *= 2; return q; }
                                  void brighten(Rgba *c) { for (int i = 0; i < 4; i++) c->c[i] *= 2; c->n += 1; }
                                  int packed_sum(struct Packed2 p) { return (int)p.lo + p.hi + (int)p.rest; }
                                  struct Box_T { int v; };
                                  static struct Box_T box;
                                  Box make_box(int v) { box.v = v; return &box; }
                                  int box_value(Box b) { return b->v; }
                                  int box_twice(Box b) { return 2 * b->v; }
                                  TVoidFunction tGetBoxProcAddr(Box b, const char *name) { return strcmp(name, "box_twice") == 0 ? (TVoidFunction)box_twice : 0; }
                                  int link_sum(const TLinkInfo *first) {
                                      int total = 0;
                                      for (; first; first = first->pNext) { total += first->sType == T_STRUCTURE_TYPE_LINK_INFO ? first->value : 1000; }
                                      return total;
                                  }
                                  """;

    [Fact]
    public void BindgenBindsWhatCanCrossAndSaysWhatCannot() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var header = fixture.Write("shapes.h", Header);
        var bound = Bindgen.Generate(header, Bindgen.ModuleNameFor(header), []);

        Assert.Contains("module Shapes", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Point {\n    public var x: I32 = 0\n    public var y: I32 = 0\n}", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Size {", bound, StringComparison.Ordinal);
        // A C enum is a struct of its integer, which may be any; its constants are static members.
        Assert.Contains("public struct Colour: Equatable {\n    public var rawValue: CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public static var GREEN: Colour => Colour(rawValue: 5)\n    public static var BLUE: Colour => Colour(rawValue: 6)", bound, StringComparison.Ordinal);
        Assert.Contains("public let SCALE: Int = 3", bound, StringComparison.Ordinal);
        Assert.Contains("public let MASK: Int = 16", bound, StringComparison.Ordinal);
        Assert.Contains("@extern(\"c\")\npublic fn add(_ a: CInt, _ b: CInt) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public fn scale_point(_ p: Point, _ by: I64) -> Point", bound, StringComparison.Ordinal);
        Assert.Contains("public fn length() -> CSize", bound, StringComparison.Ordinal);
        Assert.Contains("public fn is_red(_ c: Colour) -> Bool", bound, StringComparison.Ordinal);
        // A Sable keyword as a C name is renamed, and the C name kept.
        Assert.Contains("@extern(\"c\", \"match\")\npublic fn match_(_ in_: CInt) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("import Sable.Interop", bound, StringComparison.Ordinal);
        Assert.Contains("public fn name(_ id: CInt) -> RawPtr<CChar>", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn sum(_ count: CInt, _ rest: CVarArg...) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Holder {\n    public var items: RawPtr<CInt> = RawPtr<CInt>.null\n}", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn hold(_ h: Holder) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Node {\n    public var next: RawPtr<Node> = RawPtr<Node>.null\n    public var value: CLong = 0\n}", bound, StringComparison.Ordinal);
        Assert.Contains("public enum sealed_ { }", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn open_sealed(_ path: RawPtr<CChar>, _ flags: CUnsignedLong) -> RawPtr<sealed_>", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn walk(_ first: RawPtr<Node>, _ each: CFunction<(RawPtr<Opaque>, RawPtr<Node>) -> CInt>, _ context: RawPtr<Opaque>) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn each(_ call: CFunction<(CInt, RawPtr<Opaque>) -> CInt>, _ context: RawPtr<Opaque>)", bound, StringComparison.Ordinal);
        Assert.Contains("public alias Extent = Size", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn find(_ finder: RawPtr<Opaque>) -> RawPtr<Opaque>", bound, StringComparison.Ordinal);
        // Bit-fields are the unit C packs them in, and a property each; a union its storage, and a property each.
        Assert.Contains("public struct Bits {\n    public var bits0: U32 = 0\n", bound, StringComparison.Ordinal);
        Assert.Contains("public var low: CInt {", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Either {\n    public var storage: U32[1]", bound, StringComparison.Ordinal);
        // A union, and a struct with an array in it, cross by value as C's (#398).
        Assert.Contains("public fn either(_ e: Either) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public fn doubled(_ q: Quad) -> Quad", bound, StringComparison.Ordinal);
        // Flags, arrays, handles, chains and a dispatch table.
        Assert.Contains("@flags\npublic enum TFlagBits: U32 {", bound, StringComparison.Ordinal);
        Assert.Contains("public alias TFlags = TFlagBits", bound, StringComparison.Ordinal);
        Assert.Contains("public fn flip(_ f: TFlags) -> TFlags", bound, StringComparison.Ordinal);
        Assert.Contains("public var q: CFloat[4] = [0.0, 0.0, 0.0, 0.0]", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Box: Equatable {\n    public var raw: RawPtr<Opaque>", bound, StringComparison.Ordinal);
        Assert.Contains("public alias TVoidFunction = CFunction<() -> ()>", bound, StringComparison.Ordinal);
        Assert.Contains("public struct TLinkInfo: Chainable {\n    public var sType: TStructureType = .T_STRUCTURE_TYPE_LINK_INFO", bound, StringComparison.Ordinal);
        Assert.Contains("public struct BoxDispatch {", bound, StringComparison.Ordinal);
        Assert.Contains("public var PFN_box_twice: ((Box) -> CInt)?", bound, StringComparison.Ordinal);

        Assert.DoesNotContain("helper", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("int8_t", bound, StringComparison.Ordinal);

        // What it wrote compiles, and calls the C it describes.
        fixture.Write("shapes.c", Implementation);
        var program = $$"""
                        module Main

                        import Sable.Interop
                        import Shapes

                        fn main() {
                            print(add(2, 3))
                            print(area(Size(w: 2.0, h: 4.5)))
                            let p = scale_point(Point(x: 2, y: -3), I64(SCALE))
                            print("\(p.x) \(p.y)")
                            print(length())
                            print(is_red(.RED))
                            print(flip([.T_A, .T_B]) == [.T_B, .T_C])
                            var rgba = Rgba(c: [0.5, 1.0, 1.5, 2.0], n: 1)
                            let brightened = Memory.withPointer(to: &rgba) { (p: RawPtr<Rgba>) -> Rgba in
                                unsafe {
                                    brighten(p)
                                    return p.load()
                                }
                            }
                            print("\(brightened.c[3]) \(brightened.n)")
                            var packed = Packed2()
                            packed.lo = 5
                            packed.hi = -3
                            packed.rest = 1000
                            print("\(packed_sum(packed)) \(packed.hi) \(packed.lo)")
                            print(either(Either(i: 9)))
                            print(doubled(Quad(q: [1.0, 2.0, 3.0, 4.0])).q[3])
                            var either = Either(i: 7)
                            print("\(either.i) \(either.f > 0.0)")
                            either.f = 1.0
                            print(either.storage[0])
                            print(match_(21))
                            unsafe {
                                print(CStr.viewing(name(1)).string)
                                var seen = 0
                                withCallback({ (n: CInt, context: RawPtr<Opaque>) -> CInt in
                                    seen += Int(n)
                                    return n
                                }) { call, context in
                                    unsafe { each(call, context) }
                                }
                                print(seen)
                                var node = Node(next: RawPtr<Node>.null, value: 5)
                                let walked = Memory.withPointer(to: &node) { (first: RawPtr<Node>) -> CInt in
                                    unsafe {
                                        return walk(first, cFunction { (context: RawPtr<Opaque>, node: RawPtr<Node>) -> CInt in
                                            unsafe { return CInt(node.load().value * 2) }
                                        }, RawPtr<Opaque>.null)
                                    }
                                }
                                print(walked)
                                let box = make_box(21)
                                print(box_value(box))
                                let table = BoxDispatch(box, tGetBoxProcAddr)
                                print("\(table.box_twice(box)) \(table.PFN_box_value == none)")
                                var second = TLinkInfo(value: 2)
                                let linked = Memory.withPointer(to: &second) { (next: RawPtr<TLinkInfo>) -> CInt in
                                    var head = TLinkInfo(value: 1)
                                    head.chain(next)
                                    return Memory.withPointer(to: &head) { (first: RawPtr<TLinkInfo>) -> CInt in
                                        unsafe { return link_sum(first) }
                                    }
                                }
                                print(linked)
                            }
                        }
                        """;
        Assert.Equal("5\n9.0\n6 -9\n7\ntrue\ntrue\n4.0 2\n1002 -3 5\n9\n8.0\n7 true\n1065353216\n42\nx\n3\n10\n21\n42 true\n3\n", RunWithC(fixture, program, bound, "shapes"));
    }

    /// <summary>What <paramref name="program" /> prints, built with the binding <paramref name="bound" /> and the C of '<paramref name="name" />.c'.</summary>
    internal static string RunWithC(PackageFixture fixture, string program, string bound, string name, params string[] link) =>
        RunWithC(fixture, program, [bound], name, link);

    /// <summary>As above, with several bindings: one module importing another's types.</summary>
    internal static string RunWithC(PackageFixture fixture, string program, string[] bound, string name, params string[] link) {
        var result = Pipeline.Compile(
            [SyntaxTree.Parse(new SourceText(program, "main.sb")), ..bound.Select((b, i) => SyntaxTree.Parse(new SourceText(b, $"{name}{i}.sb")))], null, false);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));

        var directory = fixture.Root;
        var cObject = Path.Combine(directory, name + ".o");
        using (var compile = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(NativeBuild.CompilerPath, ["-c", Path.Combine(directory, name + ".c"), "-o", cObject]) { RedirectStandardError = true })!) {
            var errors = compile.StandardError.ReadToEnd();
            compile.WaitForExit();
            Assert.True(compile.ExitCode == 0, errors);
        }

        var objectFile = Path.Combine(directory, "main.o");
        Assert.True(NativeObjects.CompileIr(result.LlvmIr!, objectFile, false, false).Succeeded);
        var runtime = Path.Combine(directory, "runtime.o");
        Assert.True(NativeObjects.CompileRuntime(runtime, false, false).Succeeded);
        var executable = Path.Combine(directory, "main");
        var linked = NativeObjects.Link([objectFile, runtime, cObject, ..link], executable);
        Assert.True(linked.Succeeded, linked.Output);
        return PackageFixture.Execute(executable).Output;
    }

    /// <summary>The shapes of webgpu.h and jni.h, trimmed: flags of 'static const' values, chains by 'nextInChain', typedefs of handles.</summary>
    const string GpuHeader = """
                             #include <stdint.h>
                             #include <stddef.h>
                             typedef uint64_t WGPUFlags;
                             typedef uint32_t TFlags;
                             typedef struct WGPUStringView { char const * data; size_t length; } WGPUStringView;
                             typedef enum WGPUSType { WGPUSType_ShaderSourceSPIRV = 1, WGPUSType_ShaderSourceWGSL = 2, WGPUSType_Force32 = 0x7FFFFFFF } WGPUSType;
                             typedef struct WGPUChainedStruct { struct WGPUChainedStruct const * next; WGPUSType sType; } WGPUChainedStruct;
                             typedef WGPUFlags WGPUBufferUsage;
                             static const WGPUBufferUsage WGPUBufferUsage_None = 0x0000000000000000;
                             static const WGPUBufferUsage WGPUBufferUsage_MapRead = 0x0000000000000001;
                             static const WGPUBufferUsage WGPUBufferUsage_Vertex = 0x0000000000000020;
                             static const WGPUBufferUsage WGPUBufferUsage_Huge = 0x8000000000000000;
                             typedef TFlags TMode;
                             static const TMode TMode_Read = 1;
                             static const TMode TMode_Write = 4;
                             static const int not_flags = 3;
                             typedef struct WGPUShaderSourceWGSL { WGPUChainedStruct chain; WGPUStringView code; } WGPUShaderSourceWGSL;
                             typedef struct WGPUShaderSourceSPIRV { WGPUChainedStruct chain; uint32_t codeSize; } WGPUShaderSourceSPIRV;
                             typedef struct WGPUBufferDescriptor { WGPUChainedStruct const * nextInChain; WGPUBufferUsage usage; TMode mode; } WGPUBufferDescriptor;
                             uint64_t describe(WGPUBufferDescriptor const * descriptor);

                             typedef int32_t jint;
                             typedef struct _jobject* jobject;
                             typedef jobject jclass;
                             typedef jclass jthrowable;
                             struct JNINativeInterface_;
                             typedef const struct JNINativeInterface_ *JNIEnv;
                             struct JNINativeInterface_ {
                                 void *reserved0;
                                 jint (*GetVersion)(JNIEnv *env);
                                 jclass (*FindClass)(JNIEnv *env, const char *name);
                             };
                             JNIEnv *make_env(void);
                             jobject make_object(void);
                             int same(jobject object, jthrowable thrown);
                             """;

    const string GpuImplementation = """
                                     #include "gpu.h"
                                     #include <string.h>
                                     uint64_t describe(WGPUBufferDescriptor const * descriptor) {
                                         uint64_t total = descriptor->usage * 1000 + descriptor->mode * 100;
                                         for (const WGPUChainedStruct *link = descriptor->nextInChain; link; link = link->next) {
                                             total += link->sType == WGPUSType_ShaderSourceWGSL ? ((const WGPUShaderSourceWGSL *)link)->code.length
                                                    : link->sType == WGPUSType_ShaderSourceSPIRV ? ((const WGPUShaderSourceSPIRV *)link)->codeSize * 10 : 90000;
                                         }
                                         return total;
                                     }
                                     static struct _jobject { int v; } object;
                                     static jint get_version(JNIEnv *env) { return 0x00150000; }
                                     static jclass find_class(JNIEnv *env, const char *name) { return strcmp(name, "java/lang/Object") == 0 ? &object : 0; }
                                     static const struct JNINativeInterface_ table = { 0, get_version, find_class };
                                     static JNIEnv env = &table;
                                     JNIEnv *make_env(void) { return &env; }
                                     jobject make_object(void) { return &object; }
                                     int same(jobject object, jthrowable thrown) { return object == thrown; }
                                     """;

    [Fact]
    public void BindgenBindsWebGpuFlagsAndChainsAndJniHandles() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var header = fixture.Write("gpu.h", GpuHeader);
        var bound = Bindgen.Generate(header, Bindgen.ModuleNameFor(header), []);

        // 'static const' values of a typedef of the header's '…Flags' integer are flags, as wide as it.
        Assert.Contains("@flags\npublic enum WGPUBufferUsage: U64 {\n    WGPUBufferUsage_None = 0\n", bound, StringComparison.Ordinal);
        Assert.Contains("    WGPUBufferUsage_Huge = 9223372036854775808\n", bound, StringComparison.Ordinal);
        Assert.Contains("@flags\npublic enum TMode: U32 {\n    TMode_Read = 1\n    TMode_Write = 4\n}", bound, StringComparison.Ordinal);
        // Another 'static const' value is a constant of its type.
        Assert.Contains("public let not_flags: CInt = 3\n", bound, StringComparison.Ordinal);
        Assert.Contains("public var usage: WGPUBufferUsage = []", bound, StringComparison.Ordinal);
        // A struct starting with the chain's header is held by a chain, its 'sType' the one its name says.
        Assert.Contains("public struct WGPUShaderSourceWGSL: Chainable {\n    public var chain: WGPUChainedStruct = WGPUChainedStruct(sType: .WGPUSType_ShaderSourceWGSL)", bound, StringComparison.Ordinal);
        Assert.Contains("public struct WGPUShaderSourceSPIRV: Chainable {\n    public var chain: WGPUChainedStruct = WGPUChainedStruct(sType: .WGPUSType_ShaderSourceSPIRV)", bound, StringComparison.Ordinal);
        Assert.Contains("public struct WGPUChainedStruct {", bound, StringComparison.Ordinal);
        Assert.Contains("public struct WGPUBufferDescriptor {", bound, StringComparison.Ordinal);
        Assert.Contains("nextInChain = next.cast(to: WGPUChainedStruct.self)", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("pNext =", bound, StringComparison.Ordinal);
        // A typedef of a handle is the handle, under its other name.
        Assert.Contains("public alias jclass = jobject", bound, StringComparison.Ordinal);
        Assert.Contains("public alias jthrowable = jclass", bound, StringComparison.Ordinal);
        Assert.Contains("RawPtr<CChar>) -> jclass>", bound, StringComparison.Ordinal);
        // JNIEnv * is the interface, a method of each function of its table.
        Assert.Contains("public struct JNIEnv: Equatable {", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn FindClass(_ name: RawPtr<CChar>) -> jclass {", bound, StringComparison.Ordinal);
        Assert.Contains("public fn make_env() -> JNIEnv\n", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("_jobject", bound, StringComparison.Ordinal);

        fixture.Write("gpu.c", GpuImplementation);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Gpu

                               fn main() {
                                   var wgsl = WGPUShaderSourceWGSL(code: WGPUStringView(data: RawPtr<CChar>.null, length: 7))
                                   var spirv = WGPUShaderSourceSPIRV(codeSize: 5)
                                   let described = Memory.withPointer(to: &spirv) { (second: RawPtr<WGPUShaderSourceSPIRV>) -> U64 in
                                       wgsl.chain.next = second.cast(to: WGPUChainedStruct.self)
                                       return Memory.withPointer(to: &wgsl) { (first: RawPtr<WGPUShaderSourceWGSL>) -> U64 in
                                           var descriptor = WGPUBufferDescriptor(usage: [.WGPUBufferUsage_MapRead, .WGPUBufferUsage_Vertex], mode: [.TMode_Write])
                                           descriptor.chain(first)
                                           return Memory.withPointer(to: &descriptor) { (d: RawPtr<WGPUBufferDescriptor>) -> U64 in
                                               unsafe { return describe(d) }
                                           }
                                       }
                                   }
                                   print(described)
                                   print(WGPUBufferDescriptor().usage == [])
                                   unsafe {
                                       let env = make_env()
                                       print(env.GetVersion())
                                       let found = "java/lang/Object".withCString { (name: CStr) -> jclass in
                                           unsafe { return env.FindClass(name.pointer) }
                                       }
                                       print("\(found == make_object()) \(same(make_object(), found)) \(jthrowable.null.isNull)")
                                   }
                               }
                               """;
        Assert.Equal("33457\ntrue\n1376256\ntrue 1 true\n", RunWithC(fixture, program, bound, "gpu"));
    }

    /// <summary>jni.h trimmed: its two interfaces, a method by its place, one variadic, an array of arguments.</summary>
    const string JniHeader = """
                             #pragma once
                             #include <stdint.h>
                             #define JNICALL
                             typedef int32_t jint;
                             typedef float jfloat;
                             typedef struct _jobject *jobject;
                             typedef jobject jclass;
                             typedef struct _jmethodID *jmethodID;
                             typedef union jvalue { jint i; jfloat f; jobject l; } jvalue;
                             struct JNINativeInterface_;
                             struct JNIInvokeInterface_;
                             typedef const struct JNINativeInterface_ *JNIEnv;
                             typedef const struct JNIInvokeInterface_ *JavaVM;
                             struct JNINativeInterface_ {
                                 void *reserved0;
                                 jint (JNICALL *GetVersion)(JNIEnv *env);
                                 jclass (JNICALL *FindClass)(JNIEnv *env, const char *name);
                                 jclass (JNICALL *GetObjectClass)(JNIEnv *env, jobject obj);
                                 jmethodID (JNICALL *GetMethodID)(JNIEnv *env, jclass clazz, const char *name, const char *sig);
                                 jfloat (JNICALL *CallFloatMethod)(JNIEnv *env, jobject obj, jmethodID methodID, ...);
                                 jfloat (JNICALL *CallFloatMethodA)(JNIEnv *env, jobject obj, jmethodID methodID, const jvalue *args);
                                 jint (JNICALL *GetJavaVM)(JNIEnv *env, JavaVM **vm);
                             };
                             struct JNIInvokeInterface_ {
                                 void *reserved0;
                                 jint (JNICALL *GetEnv)(JavaVM *vm, void **penv, jint version);
                             };
                             """;

    /// <summary>The NDK's android/native_window_jni.h trimmed, which uses jni.h's types, and what the test's Java would give.</summary>
    const string WindowHeader = """
                                #include "jni.h"
                                typedef struct ANativeWindow ANativeWindow;
                                ANativeWindow *ANativeWindow_fromSurface(JNIEnv *env, jobject surface);
                                int32_t ANativeWindow_getWidth(ANativeWindow *window);
                                void ANativeWindow_release(ANativeWindow *window);
                                JavaVM *test_vm(void);
                                jobject test_surface(void);
                                jobject test_motion_event(void);
                                int32_t __attribute__((stdcall)) windows_convention(int32_t x);
                                """;

    const string AndroidImplementation = """
                                         #include "window.h"
                                         #include <string.h>
                                         struct _jobject { float x; };
                                         struct _jmethodID { int which; };
                                         struct ANativeWindow { int32_t width; };
                                         static struct _jobject motion_class, event = { 12.5f }, surface;
                                         static struct _jmethodID get_x;
                                         static struct ANativeWindow window = { 1080 };
                                         static JavaVM vm;
                                         static jint get_version(JNIEnv *env) { return 0x00060000; }
                                         static jclass find_class(JNIEnv *env, const char *name) { return strcmp(name, "android/view/MotionEvent") == 0 ? &motion_class : 0; }
                                         static jclass get_object_class(JNIEnv *env, jobject obj) { return obj == &event ? &motion_class : 0; }
                                         static jmethodID get_method_id(JNIEnv *env, jclass clazz, const char *name, const char *sig) {
                                             return clazz == &motion_class && strcmp(name, "getX") == 0 && strcmp(sig, "(I)F") == 0 ? &get_x : 0;
                                         }
                                         static jfloat call_float_a(JNIEnv *env, jobject obj, jmethodID method, const jvalue *args) { return method == &get_x ? obj->x + args[0].i : -1; }
                                         static jint get_java_vm(JNIEnv *env, JavaVM **out) { *out = &vm; return 0; }
                                         static const struct JNINativeInterface_ table = { 0, get_version, find_class, get_object_class, get_method_id, 0, call_float_a, get_java_vm };
                                         static JNIEnv env = &table;
                                         static jint get_env(JavaVM *v, void **penv, jint version) { *penv = &env; return version == 0x00060000 ? 0 : -3; }
                                         static const struct JNIInvokeInterface_ invoke = { 0, get_env };
                                         static JavaVM vm = &invoke;
                                         ANativeWindow *ANativeWindow_fromSurface(JNIEnv *e, jobject s) { return *e == &table && s == &surface ? &window : 0; }
                                         int32_t ANativeWindow_getWidth(ANativeWindow *w) { return w->width; }
                                         void ANativeWindow_release(ANativeWindow *w) { w->width = 0; }
                                         JavaVM *test_vm(void) { return &vm; }
                                         jobject test_surface(void) { return &surface; }
                                         jobject test_motion_event(void) { return &event; }
                                         int32_t __attribute__((stdcall)) windows_convention(int32_t x) { return x * 3; }
                                         """;

    [Fact]
    public void BindgenBindsJniInterfacesAsMethodsWithAnAndroidWindowAndInput() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Write("jni.h", JniHeader);
        fixture.Write("window.h", WindowHeader);
        var result = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "jni.h", "window.h", "--module", "Android", "-o", "android.sb");
        Assert.True(result.ExitCode == 0, result.Errors);
        var bound = File.ReadAllText(Path.Combine(fixture.Root, "android.sb"));

        // Both headers' declarations, in one module, jni.h's types shared.
        Assert.Contains("public unsafe fn ANativeWindow_fromSurface(_ env: JNIEnv, _ surface: jobject) -> RawPtr<ANativeWindow>", bound, StringComparison.Ordinal);
        Assert.Contains("public struct JavaVM: Equatable {", bound, StringComparison.Ordinal);
        // Each function of a table a method of its interface, its parameters named as the header names them.
        Assert.Contains("public unsafe fn GetMethodID(_ clazz: jclass, _ name: RawPtr<CChar>, _ sig: RawPtr<CChar>) -> jmethodID {", bound, StringComparison.Ordinal);
        Assert.Contains("let call: (JNIEnv, jobject, jmethodID, RawPtr<jvalue>) -> jfloat = slot(6)", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn GetJavaVM(_ vm: RawPtr<JavaVM>) -> jint {", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn GetEnv(_ penv: RawPtr<RawPtr<Opaque>>, _ version: jint) -> jint {", bound, StringComparison.Ordinal);
        Assert.Contains("//   JNIEnv.CallFloatMethod: it takes variable arguments (...)", bound, StringComparison.Ordinal);
        // jni.h's typedefs of a number keep their names.
        Assert.Contains("\npublic alias jint = I32\n", bound, StringComparison.Ordinal);
        Assert.Contains("\npublic alias jfloat = CFloat\n", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("int32_t", bound, StringComparison.Ordinal);
        // __stdcall, which Windows' clang spells after the type and x64 does not have, is no convention of its own.
        Assert.Contains("public fn windows_convention(_ x: I32) -> I32\n", bound, StringComparison.Ordinal);

        File.WriteAllText(Path.Combine(fixture.Root, "android.c"), AndroidImplementation);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Android

                               fn main() {
                                   unsafe {
                                       // The thread's JNIEnv, as JNI_OnLoad would have it from the JavaVM.
                                       let vm = test_vm()
                                       var env = JNIEnv.null
                                       let got = Memory.withPointer(to: &env) { (p: RawPtr<JNIEnv>) -> CInt in
                                           unsafe { return vm.GetEnv(p.cast(to: RawPtr<Opaque>.self), 0x00060000) }
                                       }
                                       print("\(got) \(env.GetVersion())")

                                       // The window of the Surface Java gives.
                                       let window = ANativeWindow_fromSurface(env, test_surface())
                                       print(ANativeWindow_getWidth(window))

                                       // Input: a MotionEvent's getX(2), called through JNI.
                                       let event = test_motion_event()
                                       let motion = env.GetObjectClass(event)
                                       let getX = "getX".withCString { (name: CStr) -> jmethodID in
                                           "(I)F".withCString { (sig: CStr) -> jmethodID in unsafe { return env.GetMethodID(motion, name.pointer, sig.pointer) } }
                                       }
                                       var arguments = jvalue(i: 2)
                                       let x = Memory.withPointer(to: &arguments) { (p: RawPtr<jvalue>) -> CFloat in unsafe { return env.CallFloatMethodA(event, getX, p) } }
                                       print(x)

                                       var back = JavaVM.null
                                       _ = Memory.withPointer(to: &back) { (p: RawPtr<JavaVM>) -> CInt in unsafe { return env.GetJavaVM(p) } }
                                       print(back == vm)
                                       ANativeWindow_release(window)
                                       print(ANativeWindow_getWidth(window))
                                   }
                                   print(windows_convention(14))
                               }
                               """;
        Assert.Equal("0 393216\n1080\n14.5\ntrue\n0\n42\n", RunWithC(fixture, program, bound, "android"));
    }

    /// <summary>Objective-C's shapes: a root class, a subclass with a protocol and a category, properties, a struct returned in memory, a block.</summary>
    const string ObjCHeader = """
                              typedef struct Size2 { double width; double height; } Size2;
                              typedef struct Box { double x; double y; double z; } Box;
                              @class Counter;
                              @protocol Shape
                              - (double)area;
                              @end
                              @interface NSObject
                              + (instancetype)alloc;
                              - (instancetype)init;
                              @end
                              @interface Counter : NSObject <Shape>
                              + (instancetype)counterWithStart:(int)start;
                              - (int)add:(int)a to:(int)b;
                              - (void)each:(void (^)(int))block;
                              @property (nonatomic) int count;
                              @property (nonatomic, readonly) Size2 size;
                              @property (nonatomic, readonly) Box box;
                              @end
                              @interface Counter (Extra)
                              - (Counter *)twin;
                              - (id<Shape>)shape;
                              - (void)reset_all;
                              @end
                              void make_classes(void);
                              """;

    /// <summary>The classes, made with the runtime's C functions (as no Objective-C compiler is assumed).</summary>
    const string ObjCImplementation = """
                                      #include <objc/runtime.h>
                                      #include <objc/message.h>
                                      typedef struct Size2 { double width; double height; } Size2;
                                      typedef struct Box { double x; double y; double z; } Box;
                                      static int count;
                                      static id counter_with_start(id cls, SEL _cmd, int start) {
                                          count = start;
                                          id made = ((id (*)(id, SEL))objc_msgSend)(cls, sel_registerName("alloc"));
                                          return ((id (*)(id, SEL))objc_msgSend)(made, sel_registerName("init"));
                                      }
                                      static int add_to(id self, SEL _cmd, int a, int b) { return a + b + count; }
                                      static int get_count(id self, SEL _cmd) { return count; }
                                      static void set_count(id self, SEL _cmd, int value) { count = value; }
                                      static Size2 size(id self, SEL _cmd) { Size2 s = { 2.5, count }; return s; }
                                      static Box box(id self, SEL _cmd) { Box b = { 1, 2, count }; return b; }
                                      static double area(id self, SEL _cmd) { return 6.25; }
                                      static id twin(id self, SEL _cmd) { return self; }
                                      static void reset_all(id self, SEL _cmd) { count = 0; }
                                      void make_classes(void) {
                                          Class counter = objc_allocateClassPair(objc_getClass("NSObject"), "Counter", 0);
                                          class_addMethod(object_getClass((id)counter), sel_registerName("counterWithStart:"), (IMP)counter_with_start, "@@:i");
                                          class_addMethod(counter, sel_registerName("add:to:"), (IMP)add_to, "i@:ii");
                                          class_addMethod(counter, sel_registerName("count"), (IMP)get_count, "i@:");
                                          class_addMethod(counter, sel_registerName("setCount:"), (IMP)set_count, "v@:i");
                                          class_addMethod(counter, sel_registerName("size"), (IMP)size, "{Size2=dd}@:");
                                          class_addMethod(counter, sel_registerName("box"), (IMP)box, "{Box=ddd}@:");
                                          class_addMethod(counter, sel_registerName("area"), (IMP)area, "d@:");
                                          class_addMethod(counter, sel_registerName("twin"), (IMP)twin, "@@:");
                                          class_addMethod(counter, sel_registerName("shape"), (IMP)twin, "@@:");
                                          class_addMethod(counter, sel_registerName("reset_all"), (IMP)reset_all, "v@:");
                                          objc_registerClassPair(counter);
                                      }
                                      """;

    [Fact]
    public void BindgenSendsObjectiveCMessagesTypedBySelector() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var header = fixture.Write("counter.h", ObjCHeader);
        var bound = Bindgen.Generate([header], "Objects", [], objc: true);

        // A struct of each class and protocol, each message a method: labelled by the selector's parts,
        // static for a class's own, those of its superclass, protocols and categories too.
        Assert.Contains("public struct Counter: Equatable {", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Shape: Equatable {", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn add(_ a: CInt, to b: CInt) -> CInt {", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe static fn counterWithStart(_ start: CInt) -> Counter {", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe static fn alloc() -> Counter {", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn setCount(_ count: CInt) {", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn shape() -> Shape {", bound, StringComparison.Ordinal);
        Assert.Contains("public var asShape: Shape => Shape(raw: raw)", bound, StringComparison.Ordinal);
        Assert.Contains("public var asNSObject: NSObject => NSObject(raw: raw)", bound, StringComparison.Ordinal);
        // objc_msgSend of each C type; a struct returned in memory through objc_msgSend_stret on x86-64.
        Assert.Contains("@extern(\"c\", \"objc_msgSend\")\nunsafe fn objcSend1(_ receiver: RawPtr<Opaque>, _ selector: RawPtr<Opaque>, _ p0: CInt, _ p1: CInt) -> CInt\n", bound, StringComparison.Ordinal);
        Assert.Contains("#if arch(x86_64)\n@extern(\"c\", \"objc_msgSend_stret\")\n", bound, StringComparison.Ordinal);
        Assert.Contains("let objcSelector_add_to_: RawPtr<Opaque> = objcSelector(\"add:to:\")", bound, StringComparison.Ordinal);
        Assert.Contains("let objcSelector_reset__all: RawPtr<Opaque> = objcSelector(\"reset_all\")", bound, StringComparison.Ordinal);
        Assert.Contains("//   -[Counter each:]: its parameter 'block' is a block (void (^)(int))", bound, StringComparison.Ordinal);

        const string program = """
                               module Main

                               import Sable.Interop
                               import Objects

                               fn main() {
                                   make_classes()
                                   unsafe {
                                       let counter = Counter.counterWithStart(3)
                                       print(counter.add(1, to: 2))
                                       counter.setCount(10)
                                       print(counter.count())
                                       let size = counter.size()
                                       let box = counter.box()
                                       print("\(size.width) \(size.height) \(box.z)")
                                       print("\(counter.twin() == counter) \(counter.shape().area()) \(counter.asShape.area())")
                                       counter.reset_all()
                                       print(counter.count())
                                   }
                               }
                               """;

        // The binding compiles anywhere; it runs where there is Objective-C's runtime.
        var compiled = Pipeline.Compile(
            [SyntaxTree.Parse(new SourceText(program, "main.sb")), SyntaxTree.Parse(new SourceText(bound, "objects.sb"))], null, false);
        Assert.True(compiled.Succeeded, string.Join("\n", compiled.Errors));
        if (!OperatingSystem.IsMacOS()) {
            return;
        }

        fixture.Write("objects.c", ObjCImplementation);
        // 1 + 2 and the count it started with, 3; Box, three doubles, comes back in d0-d2 on arm64.
        Assert.Equal("6\n10\n2.5 10.0 10.0\ntrue 6.25 6.25\n0\n", RunWithC(fixture, program, bound, "objects", "-lobjc"));
    }

    [Fact]
    public void BindgenOnTheCommandLine() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Write("include/limits_here.h", "#define TOP 9\nint top(void);\n");
        fixture.Write("app.h", "#include \"limits_here.h\"\nint twice(int x);\n");
        var result = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "app.h", "--module", "AppC", "-o", "app.sb", "--", "-I", "include");
        Assert.True(result.ExitCode == 0, result.Errors);
        var bound = File.ReadAllText(Path.Combine(fixture.Root, "app.sb"));
        Assert.Contains("module AppC", bound, StringComparison.Ordinal);
        Assert.Contains("public fn twice(_ x: CInt) -> CInt", bound, StringComparison.Ordinal);
        // The included header's declarations are its own to bind.
        Assert.DoesNotContain("top", bound, StringComparison.Ordinal);

        var missing = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "app.h");
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("clang could not read", missing.Errors, StringComparison.Ordinal);
    }
}
