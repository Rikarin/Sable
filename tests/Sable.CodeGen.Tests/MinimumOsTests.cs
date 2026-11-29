using Sable.Driver;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The oldest version of the target's system a build is for (docs/05
///     §5.2.12): in the triple, in each object's and the executable's build
///     version (<c>LC_BUILD_VERSION</c> on Mach-O), and in what
///     <c>#available</c> folds — and what it asks of the running system
///     where it does not, natively as the interpreter does.
/// </summary>
[Native]
public sealed class MinimumOsTests {
    static readonly bool CanBuild = NativeBuild.IsAvailable();

    // ---- The triple --------------------------------------------------------

    [Theory]
    [InlineData("arm64-apple-darwin", null, "arm64-apple-macosx13.0", "13.0.0")]
    [InlineData("x86_64-apple-darwin23.1.0", null, "x86_64-apple-macosx13.0", "13.0.0")]
    [InlineData("x86_64-apple-macosx14.0", null, "x86_64-apple-macosx14.0", "14.0.0")]
    [InlineData("arm64-apple-macos15", null, "arm64-apple-macosx15.0", "15.0.0")]
    [InlineData("arm64-apple-darwin", "15.1", "arm64-apple-macosx15.1", "15.1.0")]
    [InlineData("arm64-apple-macosx14.0", "15.0.2", "arm64-apple-macosx15.0.2", "15.0.2")]
    [InlineData("x86_64-pc-windows-msvc", null, "x86_64-pc-windows-msvc", "10.0.0")]
    [InlineData("x86_64-pc-windows-msvc", "10.0.19041", "x86_64-pc-windows-msvc", "10.0.19041")]
    [InlineData("aarch64-unknown-linux-gnu", null, "aarch64-unknown-linux-gnu", null)]
    [InlineData("wasm32-wasi", null, "wasm32-wasi", null)]
    public void TheTripleSaysTheOldestVersion(string triple, string? minimum, string expected, string? version) {
        var target = NativeTarget.Of(triple);
        if (minimum is not null) {
            target = target.WithMinimumOs(OsVersions.Parse(minimum));
        }

        Assert.Equal(expected, target.Triple);
        Assert.Equal(version is null ? null : Version.Parse(version), target.MinimumOs);
        Assert.Equal(target.MinimumOs, Pipeline.ParseOptionsFor(false, target).MinimumOsVersion);
    }

    /// <summary>On macOS the triple carries the version, so clang is given it for this machine too.</summary>
    [Fact]
    public void AMacOSBuildIsGivenItsTriple() {
        Assert.Equal(["--target=arm64-apple-macosx13.0"], NativeTarget.Of("arm64-apple-darwin").ClangFlags);
        if (NativeTarget.Host.Platform == NativePlatform.MacOS) {
            Assert.Equal([$"--target={NativeTarget.Host.Triple}"], NativeTarget.Host.ClangFlags);
            Assert.EndsWith("-apple-macosx13.0", NativeTarget.Host.Triple, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("macos", "12", "the standard library is for macos 13 and later")]
    [InlineData("macos", "14.x", "a version of one to three numbers")]
    [InlineData("linux", "6", "for a system with versions")]
    public void AMinimumIsAVersionTheSystemHasAndTheLibraryIsFor(string os, string written, string why) {
        var error = MinimumOs.Check(os, written, "--min-os", out _);
        Assert.NotNull(error);
        Assert.Contains(why, error, StringComparison.Ordinal);
        Assert.Null(MinimumOs.Check("macos", "14.2", "--min-os", out var version));
        Assert.Equal(new Version(14, 2, 0), version);
    }

    [Fact]
    public void TheMinimumIsPartOfTheTargetsKey() {
        var macos13 = ParseOptions.Default.ForTarget("macos", "arm64");
        var macos14 = ParseOptions.Default.ForTarget("macos", "arm64", new Version(14, 0, 0));
        Assert.Equal("macos13-arm64", macos13.TargetKey);
        Assert.Equal("macos14-arm64", macos14.TargetKey);
        Assert.False(macos13.SameTarget(macos14));
        Assert.Equal("linux-x86_64", ParseOptions.Default.ForTarget("linux", "x86_64", new Version(14, 0, 0)).TargetKey);
        Assert.NotEqual(LibraryInterface.SettingsOf(macos13, false), LibraryInterface.SettingsOf(macos14, false));
    }

    // ---- The objects' build version ----------------------------------------

    const string Program = """
        module Main

        fn main() {
            print("\(#available(macos: "13", *)) \(#available(macos: "14", *)) \(#available(macos: "999", *)) \(#available(windows: "10.0.10240", *)) \(#available(linux))")
        }
        """;

    static CompileResult Compile(NativeTarget target) {
        var tree = SyntaxTree.Parse(new SourceText(Program, "main.sb"), Pipeline.ParseOptionsFor(true, target));
        var result = Pipeline.Compile([tree], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        return result;
    }

    [Theory]
    [InlineData("x86_64-apple-darwin", "13.0")]
    [InlineData("arm64-apple-macosx14.0", "14.0")]
    [InlineData("arm64-apple-macosx15.2", "15.2")]
    public void AnObjectSaysTheOldestVersionItIsFor(string triple, string minos) {
        if (!CanBuild) {
            return;
        }

        var target = NativeTarget.Of(triple);
        var ir = NativeBuild.ForTarget(Compile(target).LlvmIr!, target);
        Assert.Contains($"\ntarget triple = \"{triple.Split('-')[0]}-apple-macosx{minos}", ir, StringComparison.Ordinal);

        var directory = Directory.CreateTempSubdirectory("sable-minos-");
        try {
            var path = Path.Combine(directory.FullName, "program.o");
            var compiled = NativeObjects.CompileIr(Compile(target).LlvmIr!, path, NativeOptions.Of(true, false) with { Target = target, Lto = LtoMode.Off });
            Assert.True(compiled.Succeeded, compiled.Output);
            Assert.Equal(minos, BuildVersionOf(File.ReadAllBytes(path)));
        } finally {
            directory.Delete(true);
        }
    }

    [Theory]
    [InlineData(null, "13.0")]
    [InlineData("14", "14.0")]
    public void AnExecutableSaysTheOldestVersionItIsFor(string? minimum, string minos) {
        if (!CanBuild || NativeTarget.Host.Platform != NativePlatform.MacOS) {
            return;
        }

        var target = minimum is null ? NativeTarget.Host : NativeTarget.Host.WithMinimumOs(OsVersions.Parse(minimum));
        var executable = Path.Combine(Path.GetTempPath(), $"sable-minos-{Guid.NewGuid():N}");
        try {
            var build = NativeBuild.Build(Compile(target).LlvmIr!, executable, NativeOptions.Of(true, false) with { Target = target });
            Assert.True(build.Succeeded, build.Output);
            Assert.Equal(minos, BuildVersionOf(File.ReadAllBytes(executable)));
            Assert.Equal(0, PackageFixture.Execute(executable).ExitCode);
        } finally {
            File.Delete(executable);
        }
    }

    /// <summary>The <c>minos</c> of a 64-bit Mach-O file's <c>LC_BUILD_VERSION</c>, as <c>otool -l</c> writes it.</summary>
    static string BuildVersionOf(byte[] file) {
        Assert.Equal(0xfeedfacfu, BitConverter.ToUInt32(file, 0));
        var commands = BitConverter.ToUInt32(file, 16);
        var at = 32;
        for (var i = 0; i < commands; i++) {
            var command = BitConverter.ToUInt32(file, at);
            if (command == 0x32) {
                var minos = BitConverter.ToUInt32(file, at + 12);
                var patch = minos & 0xff;
                return $"{minos >> 16}.{(minos >> 8) & 0xff}{(patch > 0 ? $".{patch}" : "")}";
            }

            at += (int)BitConverter.ToUInt32(file, at + 4);
        }

        throw new Xunit.Sdk.XunitException("no LC_BUILD_VERSION");
    }

    // ---- #available ---------------------------------------------------------

    /// <summary>
    ///     What the minimum settles is a constant; the rest is asked of this
    ///     machine, natively as interpreted. CI's macOS runners are 14 or
    ///     later and its Windows ones Windows 10 or later.
    /// </summary>
    [Fact]
    public void AvailableIsAskedOfTheSystemWhereTheMinimumDoesNotSettleIt() {
        var expected = ParseOptions.HostOs switch {
            "macos" => "true true false true false\n",
            "windows" => "true true true true false\n",
            _ => "true true true true true\n",
        };
        Assert.Equal(expected, Programs.AssertAgree(Program).Stdout);
    }

    [Fact]
    public void TheMinimumFoldsWhatItSettles() {
        var thirteen = Compile(NativeTarget.Of("arm64-apple-darwin")).LlvmIr!;
        Assert.Contains("@sable_os_version_at_least(i64 14, i64 0, i64 0)", thirteen, StringComparison.Ordinal);
        Assert.Contains("@sable_os_version_at_least(i64 999, i64 0, i64 0)", thirteen, StringComparison.Ordinal);
        Assert.DoesNotContain("@sable_os_version_at_least(i64 13,", thirteen, StringComparison.Ordinal);

        var fourteen = Compile(NativeTarget.Of("arm64-apple-macosx14.0")).LlvmIr!;
        Assert.DoesNotContain("@sable_os_version_at_least(i64 14,", fourteen, StringComparison.Ordinal);
        Assert.Contains("@sable_os_version_at_least(i64 999, i64 0, i64 0)", fourteen, StringComparison.Ordinal);

        // Linux has no versions: every check is a constant.
        Assert.DoesNotContain("call zeroext i1 @sable_os_version_at_least", Compile(NativeTarget.Of("aarch64-unknown-linux-gnu")).LlvmIr!, StringComparison.Ordinal);
    }

    // ---- A package's platforms ------------------------------------------------

    [Fact]
    public void APackagesPlatformsAreEvaluatedToTheManifest() {
        using var fixture = new PackageFixture();
        fixture.Write("p/package.sb", """
                                      import Sable.Build

                                      let manifest = Package {
                                          name: "p",
                                          version: "0.1.0",
                                          platforms: [.macos("14"), .windows("10.0.19041")],
                                          targetSettings: [.target("x86_64-apple-darwin", minimumOs: "15")],
                                      }
                                      """);
        fixture.Write("p/src/lib.sb", "module P\n");
        var manifest = Sable.Driver.Packages.ManifestFiles.Load(Path.Combine(fixture.Root, "p"));
        Assert.Equal(new Version(14, 0, 0), manifest.Platforms["macos"]);
        Assert.Equal(new Version(10, 0, 19041), manifest.Platforms["windows"]);
        Assert.Equal(2, manifest.Platforms.Count);
        Assert.Equal("15", manifest.TargetSettingsFor(NativeTarget.Of("x86_64-apple-darwin"))!.MinimumOs);
    }

    /// <summary>The standard library is for the compiler's defaults: the oldest a build may be for.</summary>
    [Fact]
    public void TheLibrarysPlatformsAreTheDefaults() {
        var manifest = Sable.Driver.Packages.ManifestFiles.Load(Path.Combine(DocExampleTests.RepositoryRoot, "lib"));
        Assert.Equal(new Dictionary<string, Version> {
            ["macos"] = OsVersions.DefaultMinimum("macos")!, ["windows"] = OsVersions.DefaultMinimum("windows")!,
            ["ios"] = OsVersions.DefaultMinimum("ios")!, ["android"] = OsVersions.DefaultMinimum("android")!,
        }, manifest.Platforms);
    }

    [Theory]
    [InlineData("[platforms]\nlinux = \"6\"\n", "platforms.linux", "no versions")]
    [InlineData("[platforms]\nmacos = \"12\"\n", "platforms.macos", "macos 13 and later")]
    [InlineData("[platforms]\nmacos = \"x\"\n", "platforms.macos", "one to three numbers")]
    [InlineData("[targets.x86_64-apple-darwin]\nmin-os = 14\n", "targets.x86_64-apple-darwin.min-os", "as a string")]
    [InlineData("[targets.x86_64-unknown-linux-gnu]\nmin-os = \"6\"\n", "targets.x86_64-unknown-linux-gnu.min-os", "a system with versions")]
    public void AManifestsMinimumIsAVersionOfASystemThatHasThem(string table, string key, string why) {
        var error = Assert.Throws<Sable.Driver.Packages.ManifestException>(() =>
            Sable.Driver.Packages.Manifest.Parse("[package]\nname = \"a\"\nversion = \"1.0.0\"\n" + table, "pkg/sable.toml"));
        Assert.Contains(error.Errors, e => e.Key == key && e.Message.Contains(why, StringComparison.Ordinal));
    }

    const string UsesNewer = """
                             module App

                             @available(macos: "14", *)
                             fn newer() -> Int { return 14 }

                             fn main() {
                                 print(newer())
                             }
                             """;

    /// <summary>
    ///     The root package's platforms are the build's minimum, which
    ///     <c>--min-os</c> overrides; a minimum older than a package of the
    ///     graph is for is refused.
    /// </summary>
    [Fact]
    public void APackagesPlatformsAreTheBuildsMinimum() {
        if (NativeTarget.Host.Platform != NativePlatform.MacOS) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Package("plain", "plain", "0.1.0", "", ("src/main.sb", UsesNewer));
        Assert.Equal(1, Sable.Driver.Packages.PackageBuilder.Check(fixture.Load("plain"), fixture.Environment, new()));
        Assert.Contains("S3668", fixture.Errors.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, Sable.Driver.Packages.PackageBuilder.Check(fixture.Load("plain"), fixture.Environment, new() { MinimumOs = "14" }));

        fixture.Package("app", "app", "0.1.0", "[platforms]\nmacos = \"14\"\n", ("src/main.sb", UsesNewer));
        Assert.Equal(0, Sable.Driver.Packages.PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new()));
        var refused = Assert.Throws<Sable.Driver.Packages.PackageException>(() =>
            Sable.Driver.Packages.PackageBuilder.Check(fixture.Load("app"), fixture.Environment, new() { MinimumOs = "13" }));
        Assert.Contains("app is for macos 14 and later, and this builds for macos 13", refused.Message, StringComparison.Ordinal);

        if (!CanBuild) {
            return;
        }

        var built = Sable.Driver.Packages.PackageBuilder.Build(fixture.Load("app"), fixture.Environment, new());
        Assert.True(built is [_], fixture.Errors.ToString());
        Assert.Equal(Path.Combine(fixture.Root, "app", "target", "dev", "app"), built[0].Path);
        Assert.Equal("14.0", BuildVersionOf(File.ReadAllBytes(built[0].Path)));
        Assert.Equal(("14\n", 0), PackageFixture.Execute(built[0].Path));
    }
}
