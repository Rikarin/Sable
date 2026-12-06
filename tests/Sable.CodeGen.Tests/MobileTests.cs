namespace Sable.CodeGen.Tests;

/// <summary>
///     The phones' targets (#316): iOS, its simulator, and Android — what the
///     triples are and how each builds (docs/05 §5.2.13), and a program built
///     for each, run where it runs (<see cref="DeviceRun" />): on a booted iOS
///     simulator, installed as an app, and on the Android device or emulator
///     adb lists.
/// </summary>
/// <remarks>
///     The runs need what a runner may lack — Xcode with a booted simulator,
///     the NDK with a device — and are skipped, saying so, without it. CI's
///     iOS and Android jobs set <c>SABLE_MOBILE_TESTS=ios</c> or
///     <c>android</c>, so that a run cannot pass vacuously there.
/// </remarks>
public sealed class MobileTests {
    static readonly NativeTarget Simulator = NativeTarget.Of("arm64-apple-ios-simulator");
    static readonly NativeTarget Android = NativeTarget.Of("aarch64-linux-android");

    const string Program = """
        module Main

        import Sable.IO
        import Sable.Process

        class Box {
            var value: Int
            init(_ value: Int) { self.value = value }
        }

        @main
        fn main() async {
            var numbers: Int[>..] = [3, 1, 4]
            numbers.append(1)
            let box = Box(numbers[0] + numbers.count)
            let words = ["pear", "plum"]
            let slow = Task.spawn { () -> Int in
                try? await Task.sleep(nanoseconds: 5_000_000)
                return 2
            }
            print("\(box.value) \(words[1] == "plum") \(Platform.os) \(Platform.operatingSystem.name) \(Platform.arch) \(await slow.value)")
            #if os(ios)
            // An app starts no other program.
            do {
                _ = try Command("/bin/sh").spawn()
                print("started")
            } catch {
                print("\(error)")
            }
            #endif
            let arguments = Environment.arguments()
            if !arguments.isEmpty {
                Process.exit(arguments[0].toInt()!)
            }
        }
        """;

    // ---- Triples ---------------------------------------------------------------

    [Theory]
    [InlineData("arm64-apple-ios-simulator", "ios", "arm64", true, "arm64-apple-ios17.0-simulator", NativePlatform.MacOS)]
    [InlineData("arm64-apple-ios16.4-simulator", "ios", "arm64", true, "arm64-apple-ios16.4-simulator", NativePlatform.MacOS)]
    [InlineData("aarch64-apple-ios", "ios", "arm64", false, "aarch64-apple-ios17.0", NativePlatform.MacOS)]
    [InlineData("aarch64-apple-ios18.0", "ios", "arm64", false, "aarch64-apple-ios18.0", NativePlatform.MacOS)]
    [InlineData("aarch64-linux-android", "android", "arm64", false, "aarch64-linux-android28", NativePlatform.Linux)]
    [InlineData("aarch64-unknown-linux-android34", "android", "arm64", false, "aarch64-unknown-linux-android34", NativePlatform.Linux)]
    [InlineData("x86_64-linux-android", "android", "x86_64", false, "x86_64-linux-android28", NativePlatform.Linux)]
    [InlineData("x86_64-linux-android35", "android", "x86_64", false, "x86_64-linux-android35", NativePlatform.Linux)]
    public void APhonesTripleNamesItsSystemAndVersion(string triple, string os, string arch, bool simulator, string versioned, NativePlatform family) {
        var target = NativeTarget.Parse(triple, out var error);
        Assert.True(target is not null, error);
        Assert.Equal(os, target.Os);
        Assert.Equal(arch, target.Arch);
        Assert.Equal(simulator, target.IsSimulator);
        Assert.Equal(versioned, target.Triple);
        Assert.Equal(family, target.Family);
        Assert.True(target.HasRuntime);
        Assert.True(target.RunsOnDevice);
        Assert.Equal("", target.ExecutableSuffix);
        Assert.Equal(target.MinimumOs, Pipeline.ParseOptionsFor(false, target).MinimumOsVersion);
    }

    /// <summary>iOS is built for arm64 alone; Android for x86_64 too, its emulator's on an x86-64 host.</summary>
    [Fact]
    public void AnIphoneIsBuiltForOnArm64Alone() {
        Assert.Null(NativeTarget.Parse("x86_64-apple-ios-simulator", out var error));
        Assert.Contains("on arm64 (aarch64) alone", error, StringComparison.Ordinal);
        Assert.Null(NativeTarget.Parse("wasm32-linux-android", out error));
        Assert.Contains("pairs wasm32 with android", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TheMinimumIsIos17AndApi28ByDefault() {
        Assert.Equal(new Version(17, 0, 0), OsVersions.DefaultMinimum("ios"));
        Assert.Equal(new Version(28, 0, 0), OsVersions.DefaultMinimum("android"));
        Assert.Equal("aarch64-linux-android33", Android.WithMinimumOs(new(33, 0, 0)).Triple);
        Assert.Equal("arm64-apple-ios17.4-simulator", Simulator.WithMinimumOs(new(17, 4, 0)).Triple);
        Assert.Contains("the standard library is for android 28 and later", MinimumOs.Check("android", "26", "--min-os", out _), StringComparison.Ordinal);
    }

    /// <summary>iOS links as macOS does (Apple's linker, frame pointers), Android as Linux does (lld, unwind tables, sections).</summary>
    [Fact]
    public void EachBuildsAsItsFamilyDoes() {
        Assert.Contains("-fno-global-isel", Simulator.IrFlags);
        Assert.Equal(NativeBuild.PlatformAttributesFor(NativeTarget.Of("arm64-apple-darwin")), NativeBuild.PlatformAttributesFor(Simulator));
        Assert.Equal("uwtable", NativeBuild.PlatformAttributesFor(Android));
        Assert.Equal(["-ffunction-sections", "-fdata-sections"], NativeBuild.SectionFlags(Android));
        Assert.Contains("-Wl,-dead_strip", NativeBuild.LinkFlags(NativeOptions.Of(true, false), NativePlatform.IOS));
        Assert.Contains("-Wl,--gc-sections", NativeBuild.LinkFlags(NativeOptions.Of(true, false), NativePlatform.Android));
        Assert.Equal("libcounter.dylib", NativeBuild.LibraryFileName("counter", LibraryKind.Dynamic, Simulator));
        Assert.Equal("libcounter.so", NativeBuild.LibraryFileName("counter", LibraryKind.Dynamic, Android));
    }

    /// <summary>
    ///     iOS's SDK is given with <c>-isysroot</c>; an NDK's sysroot brings
    ///     its toolchain: the clang resource directory, and its lld for the link.
    /// </summary>
    [Fact]
    public void ASysrootBringsWhatItsPlatformLinksWith() {
        var sdk = Directory.CreateTempSubdirectory("sable-sdk-");
        var ndk = Directory.CreateTempSubdirectory("sable-ndk-");
        try {
            Assert.Equal(["-isysroot", sdk.FullName], NativeBuild.SysrootFlags(NativeOptions.Of(true, false) with { Target = Simulator, Sysroot = sdk.FullName }));

            var sysroot = Path.Combine(ndk.FullName, "sysroot");
            Directory.CreateDirectory(sysroot);
            Directory.CreateDirectory(Path.Combine(ndk.FullName, "bin"));
            Directory.CreateDirectory(Path.Combine(ndk.FullName, "lib", "clang", "21"));
            var lld = Path.Combine(ndk.FullName, "bin", OperatingSystem.IsWindows() ? "ld.lld.exe" : "ld.lld");
            File.WriteAllText(lld, "");
            var options = NativeOptions.Of(true, false) with { Target = Android, Sysroot = sysroot };
            Assert.Equal(["--sysroot=" + sysroot, "-resource-dir=" + Path.Combine(ndk.FullName, "lib", "clang", "21")], NativeBuild.SysrootFlags(options));
            Assert.Equal(["-fuse-ld=lld", "--ld-path=" + lld], NativeBuild.CrossLinkFlags(Android, options));
        } finally {
            sdk.Delete(true);
            ndk.Delete(true);
        }
    }

    [Fact]
    public void AnAppSaysWhatItIsAndWhereItRuns() {
        Assert.Equal("dev.sable.my-tool", DeviceRun.BundleIdentifier("/tmp/my_tool"));
        var plist = DeviceRun.InfoPlist("tool", "dev.sable.tool", Simulator);
        Assert.Contains("<key>CFBundleExecutable</key>\n\t<string>tool</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>MinimumOSVersion</key>\n\t<string>17.0</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<string>iPhoneSimulator</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<string>iPhoneOS</string>", DeviceRun.InfoPlist("tool", "dev.sable.tool", NativeTarget.Of("aarch64-apple-ios")), StringComparison.Ordinal);
        Assert.Equal("'it'\\''s'", DeviceRun.ShellQuote("it's"));
        Assert.Equal("arm64-v8a", DeviceRun.AndroidAbi(Android));
        Assert.Equal("x86_64", DeviceRun.AndroidAbi(NativeTarget.Of("x86_64-linux-android")));
    }

    // ---- Run where they run ----------------------------------------------------------

    [Fact]
    public void AProgramRunsOnTheIosSimulator() {
        if (!CanRun(Simulator, "ios", () => DeviceRun.BootedSimulator() is not null)) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(Simulator, ["3"]);
        Assert.True(exitCode == 3, $"exit {exitCode}: {stderr}");
        Assert.Equal("7 true ios ios arm64 2\nProcessError.Unsupported\n", stdout);
    }

    [Fact]
    public void AnAppLaunchesOnTheIosSimulator() {
        if (!CanRun(Simulator, "ios", () => DeviceRun.BootedSimulator() is not null)) {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("sable-ios-");
        try {
            var executable = Path.Combine(directory.FullName, "launched");
            Build(Simulator, executable);
            var app = DeviceRun.AppBundle(executable, Simulator, out var error);
            Assert.True(app is not null, error);
            var device = DeviceRun.BootedSimulator()!;
            Assert.True(DeviceRun.Install(device, app, out error) is not null, error);
            // All it wrote, though it ends at once: its output is sent to a file as it is spawned.
            Assert.Equal("7 true ios ios arm64 2\nProcessError.Unsupported\n", DeviceRun.Launch(device, DeviceRun.BundleIdentifier(app), []));
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>Built for the device's own ABI: arm64 for a phone, x86_64 for the emulator on an x86-64 host.</summary>
    [Fact]
    public void AProgramRunsOnAnAndroidDevice() {
        var target = DeviceRun.Adb() is { } adb && DeviceRun.AndroidDevice(adb) is { } serial
            && DeviceRun.AndroidAbis(adb, serial) is ["x86_64", ..] ? NativeTarget.Of("x86_64-linux-android") : Android;
        if (!CanRun(target, "android", () => DeviceRun.Adb() is { } found && DeviceRun.AndroidDevice(found) is not null)) {
            return;
        }

        var (stdout, stderr, exitCode) = BuildAndRun(target, ["3"]);
        Assert.True(exitCode == 3, $"exit {exitCode}: {stderr}");
        Assert.Equal($"7 true android android {target.Arch} 2\n", stdout);
    }

    /// <summary>
    ///     Whether <paramref name="target" /> can be built for and run here;
    ///     where CI's job for it says it must (<c>SABLE_MOBILE_TESTS</c>),
    ///     not being able to is a failure.
    /// </summary>
    static bool CanRun(NativeTarget target, string job, Func<bool> device) {
        var can = NativeBuild.IsAvailable() && target.FindSysroot() is not null && device();
        Assert.True(can || Environment.GetEnvironmentVariable("SABLE_MOBILE_TESTS") != job, $"SABLE_MOBILE_TESTS={job}, but there is no clang, sysroot or device for {target.Triple}");
        return can;
    }

    static void Build(NativeTarget target, string executable) {
        var tree = SyntaxTree.Parse(new SourceText(Program, "main.sb"), Pipeline.ParseOptionsFor(true, target));
        var result = Pipeline.Compile([tree], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var build = NativeBuild.Build(result.LlvmIr!, executable, NativeOptions.Of(true, false) with { Target = target });
        Assert.True(build.Succeeded, build.Output);
    }

    static (string Stdout, string Stderr, int ExitCode) BuildAndRun(NativeTarget target, IReadOnlyList<string> arguments) {
        var directory = Directory.CreateTempSubdirectory("sable-mobile-");
        try {
            var executable = Path.Combine(directory.FullName, "program");
            Build(target, executable);
            var outcome = DeviceRun.Run(target, executable, arguments, null, capture: true, out var error);
            Assert.True(outcome is not null, error);
            return (outcome.Stdout, outcome.Stderr, outcome.ExitCode);
        } finally {
            directory.Delete(true);
        }
    }
}
