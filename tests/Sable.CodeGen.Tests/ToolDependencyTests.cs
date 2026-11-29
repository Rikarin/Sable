using Sable.Driver.Packages;

namespace Sable.CodeGen.Tests;

/// <summary>
///     Tool dependencies (#394, docs/05 §5.2, §5.6): a package's
///     <c>tools:</c> are packages whose executables its build runs, resolved
///     and locked with the rest, built for this machine into
///     <c>target/tools/</c>, run by <c>sable tool run</c> and by a build
///     script whose <c>allowExec</c> names one — as exactly that executable,
///     never a program found on <c>PATH</c>.
/// </summary>
public sealed class ToolDependencyTests {
    /// <summary>The tool: prints a module whose <c>answer()</c> is <paramref name="answer" />, or, given arguments, them.</summary>
    static (string, string) ToolMain(string answer) =>
        ("src/main.sb", $$"""
                          module Main

                          import Sable.IO

                          fn main() {
                              let arguments = Environment.arguments()
                              if arguments.count > 0 {
                                  print("args: \(arguments[0])")
                                  return
                              }
                              print("module Generated\n\npublic fn answer() -> Int {\n    return {{answer}}\n}\n")
                          }
                          """);

    const string Script = """
                          module Build

                          import Sable.IO
                          import Sable.Process

                          fn main() {
                              let outDir = Environment.variable("OUT_DIR")!
                              let made = try! Process.run("gen", [])
                              try! File.write(Path.join(outDir, "generated.sb"), made.output)
                          }
                          """;

    const string AppMain = "module Main\n\nimport Generated\n\nfn main() {\n    print(answer())\n}\n";

    /// <summary>A tool package <c>gen</c> at <paramref name="version" />, published to the fixture's registry.</summary>
    static void PublishTool(PackageFixture fixture, string version, string answer) {
        fixture.Package($"published/gen-{version}", "gen", version, "[[bin]]\nname = \"gen\"\npath = \"src/main.sb\"\n", ToolMain(answer));
        fixture.Publish($"published/gen-{version}");
    }

    /// <summary>The consumer, whose build script runs <c>gen</c> to write the module its program imports.</summary>
    static string WriteApp(PackageFixture fixture, string tool, string allowExec = "[\"gen\"]") =>
        fixture.Package("app", "app", "0.1.0", $"[build]\nscript = \"build.sb\"\nallow-exec = {allowExec}\n\n[tools]\ngen = {tool}\n",
            ("build.sb", Script), ("src/main.sb", AppMain));

    static string Generated(PackageFixture fixture) =>
        File.ReadAllText(Path.Combine(fixture.Root, "app", "target", "dev", "build", "app-0.1.0", "out", "generated.sb"));

    static int Count(StringWriter writer, string text) =>
        writer.ToString().Split('\n').Count(l => l.Contains(text, StringComparison.Ordinal));

    [Fact]
    public void ToolsAreReadFromTheManifestWithTheExecutablesTheyName() {
        var manifest = Manifest.Parse("""
                                      [package]
                                      name = "app"
                                      version = "0.1.0"

                                      [tools]
                                      raven = { version = "1.2", executables = ["ravenc"] }
                                      gen = { path = "../gen" }
                                      shade = "2"
                                      """, "sable.toml");
        var tools = manifest.Tools.ToDictionary(static t => t.Name);
        Assert.Equal(["ravenc"], tools["raven"].Executables);
        Assert.Equal("1.2", tools["raven"].Version?.Text);
        Assert.Equal("../gen", tools["gen"].Path);
        Assert.Empty(tools["gen"].Executables!);
        Assert.Empty(tools["shade"].Executables!);
        Assert.Empty(manifest.Dependencies);
        Assert.Empty(manifest.Warnings);

        // 'executables' is a tool's alone.
        var error = Assert.Throws<ManifestException>(() => Manifest.Parse("[package]\nname = \"a\"\nversion = \"1.0.0\"\n[dependencies]\nb = { version = \"1\", executables = [\"b\"] }\n"));
        Assert.Contains(error.Errors, static e => e.Key == "dependencies.b.executables");
    }

    [Fact]
    public void PackageSbDeclaresToolsAsDependencies() {
        using var fixture = new PackageFixture();
        fixture.Write("app/package.sb", """
                                        import Sable.Build

                                        let manifest = Package {
                                            name: "app",
                                            version: "0.1.0",
                                            tools: [
                                                .package(.registry("raven", "1.2"), executables: ["ravenc"]),
                                                .package(.path("gen", "../gen")),
                                            ],
                                        }
                                        """);
        var manifest = ManifestFiles.Load(Path.Combine(fixture.Root, "app"));
        var tools = manifest.Tools.ToDictionary(static t => t.Name);
        Assert.Equal(["ravenc"], tools["raven"].Executables);
        Assert.Equal("../gen", tools["gen"].Path);
        Assert.Empty(tools["gen"].Executables!);
    }

    [ToolFact]
    public void AToolIsLockedBuiltForThisMachineAndRunByTheBuildScript() {
        using var fixture = new PackageFixture();
        PublishTool(fixture, "1.0.0", "1");
        WriteApp(fixture, "{ version = \"1.0\" }");

        Assert.Equal(0, PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new()));
        Assert.Contains("return 1", Generated(fixture), StringComparison.Ordinal);

        // Locked with the rest: the tool and its checksum, as a dependency of the package.
        var graph = PackageGraph.Resolve(fixture.Load("app"), fixture.Environment);
        var locked = graph.Lock.Find("gen")!;
        Assert.Equal("registry", locked.Source);
        Assert.NotNull(locked.Checksum);
        Assert.Contains("gen 1.0.0", graph.Lock.Find("app")!.Dependencies);
        Assert.Equal(["gen"], graph.Packages["app"].Tools);
        Assert.DoesNotContain(graph.Closure("app"), static p => p.Name == "gen");

        // Built for this machine, into target/tools/.
        var executable = Path.Combine(fixture.Root, "app", "target", "tools", "gen-1.0.0", "gen" + NativeTarget.Host.ExecutableSuffix);
        Assert.True(File.Exists(executable));

        // 'sable tree' shows it.
        var tree = PackageOperations.Tree(fixture.Load("app"), fixture.Environment, null);
        Assert.Contains("[tools]\n└── gen v1.0.0", tree, StringComparison.Ordinal);

        var binary = Assert.Single(PackageBuilder.Build(fixture.Load("app"), fixture.Environment, new())!);
        Assert.Equal("1\n", PackageFixture.Execute(binary.Path).Output);
    }

    [ToolFact]
    public void TheScriptRunsAgainWhenTheToolsLockedVersionChangesAndOnlyThen() {
        using var fixture = new PackageFixture();
        PublishTool(fixture, "1.0.0", "1");
        WriteApp(fixture, "{ version = \"1.0\" }");
        var errors = new StringWriter();
        var environment = fixture.Environment with { Error = errors };
        (int Scripts, int Tools) Check() {
            errors.GetStringBuilder().Clear();
            Assert.Equal(0, PackageBuilder.Check(fixture.Load("app"), environment, new()));
            return (Count(errors, "Running build script of app"), Count(errors, "Built tool gen"));
        }

        Assert.Equal((1, 1), Check());

        // Nothing changed: the tool is not built again, nor the script run.
        Assert.Equal((0, 0), Check());

        // A newer version in the registry changes nothing while the lock holds the old one.
        PublishTool(fixture, "1.1.0", "2");
        Assert.Equal((0, 0), Check());
        Assert.Contains("return 1", Generated(fixture), StringComparison.Ordinal);

        // Updated, the lock holds the new one: built, and the script runs again with it.
        PackageOperations.Update(fixture.Load("app"), environment, ["gen"]);
        Assert.Equal(new SemVersion(1, 1, 0), LockFile.Load(Path.Combine(fixture.Root, "app", Workspace.LockName))!.Find("gen")!.Version);
        Assert.Equal((1, 1), Check());
        Assert.Contains("return 2", Generated(fixture), StringComparison.Ordinal);
        Assert.Equal((0, 0), Check());
    }

    [ToolFact]
    public void ToolRunAndListBuildOnFirstUseAndUseTheCacheAfter() {
        using var fixture = new PackageFixture();
        fixture.Package("gen", "gen", "0.3.0", "[[bin]]\nname = \"gen\"\npath = \"src/main.sb\"\n", ToolMain("3"));
        fixture.Package("app", "app", "0.1.0", "[tools]\ngen = { path = \"../gen\" }\n", ("src/main.sb", "module Main\n\nfn main() {}\n"));
        var app = Path.Combine(fixture.Root, "app");

        // No build has run: 'tool run' builds it.
        var first = SableProcess.Run(app, fixture.Home, "tool", "run", "gen", "hello");
        Assert.True(first.ExitCode == 0, first.Errors);
        Assert.Equal("args: hello\n", first.Output);
        Assert.Contains("Built tool gen (gen v0.3.0)", first.Errors, StringComparison.Ordinal);

        var again = SableProcess.Run(app, fixture.Home, "tool", "run", "gen", "again");
        Assert.Equal("args: again\n", again.Output);
        Assert.DoesNotContain("Built tool", again.Errors, StringComparison.Ordinal);

        var list = SableProcess.Run(app, fixture.Home, "tool", "list");
        Assert.True(list.ExitCode == 0, list.Errors);
        Assert.Matches(@"^gen\s+gen v0\.3\.0\s+.*target[/\\]tools[/\\]gen-0\.3\.0[/\\]gen", list.Output);
        Assert.DoesNotContain("Built tool", list.Errors, StringComparison.Ordinal);

        // What is not a tool is refused, naming those there are.
        var missing = SableProcess.Run(app, fixture.Home, "tool", "run", "echo");
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("app has no tool called 'echo': it has gen", missing.Errors, StringComparison.Ordinal);
        Assert.Equal("path+../gen", LockFile.Load(Path.Combine(app, Workspace.LockName))!.Find("gen")!.Source);
    }

    [ToolFact]
    public void AnExecutableTheToolDoesNotNameIsRefused() {
        using var fixture = new PackageFixture();
        fixture.Package("gen", "gen", "0.1.0", "[[bin]]\nname = \"gen\"\npath = \"src/main.sb\"\n[[bin]]\nname = \"other\"\npath = \"src/other.sb\"\n",
            ToolMain("1"), ("src/other.sb", "module Other\n\nfn main() {}\n"));
        WriteApp(fixture, "{ path = \"../gen\", executables = [\"other\"] }");

        // allowExec names 'gen', which the tool's package has but does not offer: not run, and not looked for on PATH either.
        var error = Assert.Throws<PackageException>(() => PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new()));
        Assert.Contains("may not run 'gen': it is an executable of one of its package's tools that the tool's 'executables' does not name", error.Message, StringComparison.Ordinal);

        // A name the tool's package does not have at all is the manifest's mistake.
        WriteApp(fixture, "{ path = \"../gen\", executables = [\"nothing\"] }");
        error = Assert.Throws<PackageException>(() => PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new()));
        Assert.Contains("has no executable 'nothing'; it has gen, other", error.Message, StringComparison.Ordinal);
    }

    [ToolFact]
    public void TheToolRunsAsTheExecutableBuiltNotOneOnPath() {
        using var fixture = new PackageFixture();
        fixture.Package("gen", "gen", "0.1.0", "[[bin]]\nname = \"gen\"\npath = \"src/main.sb\"\n", ToolMain("5"));
        WriteApp(fixture, "{ path = \"../gen\" }");

        // There is no 'gen' on PATH: the script ran the one built for it.
        Assert.Equal(0, PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new()));
        Assert.Contains("return 5", Generated(fixture), StringComparison.Ordinal);

        // A path tool is built from its source: changed, the tool is built
        // again and the script, whose key holds the executable's bytes, runs again.
        fixture.Package("gen", "gen", "0.1.0", "[[bin]]\nname = \"gen\"\npath = \"src/main.sb\"\n", ToolMain("6"));
        Assert.Equal(0, PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new()));
        Assert.Contains("return 6", Generated(fixture), StringComparison.Ordinal);
    }

    /// <summary>
    ///     <c>--target</c>: the tool is built for this machine — the graph it
    ///     is built from resolved for this machine — and the package for the
    ///     target. On macOS, whose SDK links for both of its architectures.
    /// </summary>
    [ToolFact]
    public void ACrossBuildBuildsTheToolForThisMachineAndThePackageForTheTarget() {
        using var fixture = new PackageFixture();
        fixture.Package("gen", "gen", "0.1.0", "[[bin]]\nname = \"gen\"\npath = \"src/main.sb\"\n", ToolMain("7"));
        WriteApp(fixture, "{ path = \"../gen\" }");
        var other = NativeTarget.Host.Triple.StartsWith("x86_64", StringComparison.Ordinal) ? "aarch64-apple-darwin" : "x86_64-apple-darwin";
        var target = NativeTarget.Parse(other, out _)!;

        // The plan: the build's graph is for the target, the tools' for this machine.
        var graph = PackageGraph.Resolve(fixture.Load("app"), fixture.Environment, new(Target: (target.Os, target.Arch)));
        var tools = new ToolBuilder(graph, Profile.Dev, fixture.Environment);
        Assert.False(ToolBuilder.IsForHost(graph));
        Assert.NotSame(graph, tools.HostGraph);
        Assert.True(ToolBuilder.IsForHost(tools.HostGraph));
        Assert.Same(tools.HostGraph, new ToolBuilder(tools.HostGraph, Profile.Dev, fixture.Environment).HostGraph);
        Assert.Equal(Path.Combine(fixture.Root, "app", "target", "tools", "gen-0.1.0"), Assert.Single(tools.ToolsOf("app").Values)!.Directory);

        if (!OperatingSystem.IsMacOS()) {
            return;
        }

        var built = Assert.Single(PackageBuilder.Build(fixture.Load("app"), fixture.Environment, new() { Target = target })!);
        Assert.Contains("return 7", Generated(fixture), StringComparison.Ordinal);
        Assert.Contains(other, built.Path, StringComparison.Ordinal);
        Assert.Equal(NativeTarget.Host.Triple.StartsWith("x86_64", StringComparison.Ordinal) ? "arm64" : "x86_64", Architecture(built.Path));
        Assert.Equal(NativeTarget.Host.Triple.StartsWith("x86_64", StringComparison.Ordinal) ? "x86_64" : "arm64",
            Architecture(Path.Combine(fixture.Root, "app", "target", "tools", "gen-0.1.0", "gen")));

        static string Architecture(string file) {
            var start = new System.Diagnostics.ProcessStartInfo("lipo", ["-archs", file]) { RedirectStandardOutput = true };
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return output;
        }
    }
}

/// <summary>A fact that builds a tool, which needs clang: skipped, with why, where there is none.</summary>
public sealed class ToolFactAttribute : FactAttribute {
    public ToolFactAttribute() {
        if (!Programs.CanBuild) {
            Skip = "no clang to build a tool with (set CC)";
        }
    }
}
