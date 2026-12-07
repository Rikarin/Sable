using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Sable.CodeGen;

/// <summary>
///     What a program is built for: an LLVM target triple, and what the
///     compiler needs to know about it — the architecture and operating
///     system <c>#if arch(...)</c> and <c>#if os(...)</c> test, the C calling
///     convention, how the platform links (docs/04 §2.3, docs/05 §5.1).
/// </summary>
/// <remarks>
///     <para>
///         The triple is the one clang is given with <c>--target=</c>; the
///         host's is the one clang builds for when it is given none. What
///         LLVM needs to lay data out for the target — its
///         <c>target datalayout</c>, and the CPU and features clang gives a
///         C function there — is asked of clang once per triple
///         (<see cref="Describe" />), so that the program's IR says exactly
///         what the runtime, which clang compiles, was compiled for.
///     </para>
///     <para>
///         Every target the triple parser knows can be compiled to an object
///         file. Linking an executable needs the runtime, whose platform
///         layer is POSIX for macOS and Linux, Win32 for Windows and WASI
///         for WebAssembly (<see cref="HasRuntime" />); and for another
///         machine, its C library: a sysroot, given with <c>--sysroot</c> or
///         found (<see cref="FindSysroot" />).
///     </para>
/// </remarks>
public sealed record NativeTarget {
    NativeTarget(string triple, string arch, NativePlatform platform, bool isHost) {
        Triple = triple;
        Given = triple;
        Arch = arch;
        Platform = platform;
        IsHost = isHost;
    }

    /// <summary>
    ///     The triple as given, or for the host the one clang reports; for
    ///     macOS, with the oldest version built for, as clang's
    ///     <c>arm64-apple-macosx13.0</c> has it — which LLVM writes into each
    ///     object's build version (<c>LC_BUILD_VERSION</c>) and the linker
    ///     into the program's.
    /// </summary>
    public string Triple { get; private init; }

    /// <summary>
    ///     The triple as <c>--target</c> wrote it, or the host's as clang
    ///     reports it, without the version the minimum adds: what the output
    ///     directory, <c>target/&lt;triple&gt;/</c>, and a sysroot are named for.
    /// </summary>
    public string Given { get; }

    /// <summary>
    ///     The oldest version of the system the program is built for
    ///     (docs/05 §5.2.12): what <c>@available</c> is checked against and
    ///     <c>#available</c> folds by. Null for a system with no versions.
    /// </summary>
    public Version? MinimumOs { get; private init; }

    /// <summary>Whether the triple, as written, named the version: <c>arm64-apple-macosx14.0</c>.</summary>
    public bool NamesMinimumOs { get; private init; }

    /// <summary>
    ///     This target, for the oldest version <paramref name="minimum" /> of
    ///     its system; null for the system's default. A system with no
    ///     versions is as it was.
    /// </summary>
    public NativeTarget WithMinimumOs(Version? minimum) {
        if (!Sable.Syntax.OsVersions.HasVersions(Os)) {
            return this;
        }

        minimum ??= Sable.Syntax.OsVersions.DefaultMinimum(Os);
        return this with {
            MinimumOs = minimum,
            Triple = Platform switch {
                NativePlatform.MacOS or NativePlatform.IOS => AppleTriple(Triple, minimum!, Platform, IsSimulator),
                NativePlatform.Android => AndroidTriple(Triple, minimum!),
                _ => Triple,
            },
        };
    }

    /// <summary>
    ///     A macOS triple with its version: <c>arm64-apple-macosx13.0</c>, as
    ///     clang's <c>-mmacosx-version-min=13.0</c> makes it. A Darwin version,
    ///     <c>darwin24.1.0</c>, is the host's kernel, not a version to build for.
    /// </summary>
    /// <remarks>iOS's is <c>arm64-apple-ios17.0</c>, and the simulator's <c>arm64-apple-ios17.0-simulator</c>.</remarks>
    static string AppleTriple(string triple, Version minimum, NativePlatform platform, bool simulator) {
        var parts = triple.Split('-');
        var version = $"{minimum.Major}.{minimum.Minor}{(minimum.Build > 0 ? $".{minimum.Build}" : "")}";
        return platform == NativePlatform.IOS
            ? $"{parts[0]}-apple-ios{version}{(simulator ? "-simulator" : "")}"
            : $"{parts[0]}-{(parts.Length > 2 ? parts[1] : "apple")}-macosx{version}";
    }

    /// <summary>
    ///     An Android triple with its API level, as the NDK's clangs are
    ///     named: <c>aarch64-linux-android28</c>, the level Bionic's headers
    ///     declare each function from (<c>__ANDROID_API__</c>).
    /// </summary>
    static string AndroidTriple(string triple, Version minimum) =>
        string.Join('-', triple.Split('-').Select(p => p.StartsWith("android", StringComparison.Ordinal) ? $"android{minimum.Major}" : p));

    /// <summary>
    ///     The version a triple names its system with, <c>macosx14.0</c>,
    ///     <c>macos14</c>, <c>ios17.0</c>, or Android's API level,
    ///     <c>android28</c>; null for none.
    /// </summary>
    static Version? TripleVersion(string[] rest) {
        foreach (var part in rest) {
            var name = part.StartsWith("macosx", StringComparison.Ordinal) ? part[6..]
                : part.StartsWith("macos", StringComparison.Ordinal) ? part[5..]
                : part.StartsWith("ios", StringComparison.Ordinal) ? part[3..]
                : part.StartsWith("android", StringComparison.Ordinal) ? part[7..]
                : null;
            if (name is { Length: > 0 } && Sable.Syntax.OsVersions.Parse(name) is { } version) {
                return version;
            }
        }

        return null;
    }

    /// <summary>Whether it is iOS's simulator (<c>arm64-apple-ios-simulator</c>), which runs on this Mac, not on a device.</summary>
    public bool IsSimulator { get; private init; }

    /// <summary>
    ///     The system it builds and links as: macOS for iOS (Mach-O, Apple's
    ///     linker, dyld), Linux for Android (ELF, lld, the Linux kernel), and
    ///     otherwise its own. What differs between the two of a family is
    ///     asked of <see cref="Platform" />.
    /// </summary>
    public NativePlatform Family => FamilyOf(Platform);

    /// <inheritdoc cref="Family" />
    public static NativePlatform FamilyOf(NativePlatform platform) => platform switch {
        NativePlatform.IOS => NativePlatform.MacOS,
        NativePlatform.Android => NativePlatform.Linux,
        NativePlatform.Browser => NativePlatform.Wasi,
        _ => platform,
    };

    /// <summary>
    ///     Whether a program for it is run by something else than this
    ///     machine's system (<see cref="DeviceRun" />): iOS's (installed in a
    ///     booted simulator with <c>simctl</c>), Android's (pushed to a device
    ///     or an emulator with <c>adb</c>), WASI's (a module wasmtime runs)
    ///     and the browser's (a module Node runs, standing in for the page).
    /// </summary>
    public bool RunsOnDevice => Platform is NativePlatform.IOS or NativePlatform.Android or NativePlatform.Wasi or NativePlatform.Browser;

    /// <summary>The architecture, as <c>#if arch(...)</c> names it: <c>arm64</c>, <c>x86_64</c> or <c>wasm32</c>.</summary>
    public string Arch { get; }

    public NativePlatform Platform { get; }

    /// <summary>The machine running the compiler, for which clang needs no <c>--target</c>.</summary>
    public bool IsHost { get; }

    /// <summary>The operating system, as <c>#if os(...)</c> names it.</summary>
    public string Os => OsName(Platform);

    /// <summary>The bits in a pointer: what LLVM lays addresses out with.</summary>
    public int PointerBits => Arch == "wasm32" ? 32 : 64;

    /// <summary>
    ///     Whether a program runs more than one thread: everywhere but WASI
    ///     without its threads, <c>wasm32-wasip1-threads</c> (WASI's
    ///     <c>wasi_thread_spawn</c> under wasi-libc's pthreads), which is
    ///     compiled with atomics and linked with a shared memory the module
    ///     imports, as an engine with threads (<c>wasmtime run -W threads=y
    ///     -S threads=y</c>) gives each thread's instance.
    /// </summary>
    public bool HasThreads => Family != NativePlatform.Wasi || Platform == NativePlatform.Wasi && Given.ToLowerInvariant().Split('-').Skip(1).Contains("threads");

    /// <summary>
    ///     Whether the runtime can be built for it, and so an executable
    ///     linked: the runtime's platform layer (threads, a trap's backtrace,
    ///     files, processes) is POSIX on macOS and Linux, Win32 on Windows,
    ///     and WASI's on WebAssembly, with one thread unless it has
    ///     <see cref="HasThreads" />, no processes, and sockets only for
    ///     <c>wasm32-wasip2</c>, a component, whose wasi-libc has
    ///     wasi:sockets' TCP (runtime/platform_wasi.c). The browser's is
    ///     WASI's too, with what the page's loader answers.
    /// </summary>
    /// <remarks>
    ///     iOS's and Android's are POSIX's, with what their systems keep from
    ///     an app — another program started, POSIX shared memory on Android —
    ///     reported unsupported, as WASI reports what it has not.
    /// </remarks>
    public bool HasRuntime => Platform is NativePlatform.MacOS or NativePlatform.Linux or NativePlatform.Windows or NativePlatform.Wasi
        or NativePlatform.IOS or NativePlatform.Android or NativePlatform.Browser;

    /// <summary>
    ///     Where a sysroot for this target is kept for Sable to find:
    ///     <c>$SABLE_HOME/sysroots/&lt;triple&gt;</c>, the triple as written.
    /// </summary>
    public string SysrootHome => Path.Combine(NativeBuild.SableHome, "sysroots", Given);

    /// <summary>
    ///     The sysroot a build for this target uses when none is given: the
    ///     first of <see cref="SysrootCandidates" /> that is there. Null for
    ///     the host, whose C library clang knows, and when there is none —
    ///     clang may still know of one (a Linux system's cross libraries under
    ///     <c>/usr/&lt;triple&gt;</c>, wasi-sdk's clang its own).
    /// </summary>
    public string? FindSysroot() => IsHost ? null : SysrootCandidates().FirstOrDefault(Directory.Exists);

    /// <summary>
    ///     Where a sysroot for this target is looked for, in order:
    ///     <see cref="SysrootHome" />; and for WASI, <c>$WASI_SYSROOT</c>,
    ///     wasi-sdk's (<c>$WASI_SDK_PATH</c>, <c>/opt/wasi-sdk</c>), and
    ///     wasi-libc's as Homebrew and Debian install it.
    /// </summary>
    public IEnumerable<string> SysrootCandidates() {
        yield return SysrootHome;
        if (Platform == NativePlatform.IOS) {
            // The SDK Xcode has for it: iPhoneSimulator.sdk, or iPhoneOS.sdk for a device.
            if (AppleSdk(IsSimulator ? "iphonesimulator" : "iphoneos") is { } appleSdk) {
                yield return appleSdk;
            }

            yield break;
        }

        if (Platform == NativePlatform.Android) {
            foreach (var ndk in AndroidNdks()) {
                yield return Path.Combine(ndk, "toolchains", "llvm", "prebuilt", NdkHostTag, "sysroot");
            }

            yield break;
        }

        if (Family != NativePlatform.Wasi) {
            yield break;
        }

        if (Environment.GetEnvironmentVariable("WASI_SYSROOT") is { Length: > 0 } sysroot) {
            yield return sysroot;
        }

        if (Environment.GetEnvironmentVariable("WASI_SDK_PATH") is { Length: > 0 } sdk) {
            yield return Path.Combine(sdk, "share", "wasi-sysroot");
        }

        yield return "/opt/wasi-sdk/share/wasi-sysroot";
        yield return "/opt/homebrew/share/wasi-sysroot";
        yield return "/usr/local/share/wasi-sysroot";
        yield return "/usr/share/wasi-sysroot";
    }

    /// <summary>The path of an Apple SDK, as <c>xcrun --sdk &lt;name&gt; --show-sdk-path</c> says it; null without Xcode's tools.</summary>
    static string? AppleSdk(string name) => AppleSdks.GetOrAdd(name, static name => {
        if (!OperatingSystem.IsMacOS()) {
            return null;
        }

        try {
            var (exitCode, output) = Run("xcrun", ["--sdk", name, "--show-sdk-path"]);
            return exitCode == 0 && output.Trim() is { Length: > 0 } path && Directory.Exists(path) ? path : null;
        } catch (System.ComponentModel.Win32Exception) {
            return null;
        }
    });

    static readonly ConcurrentDictionary<string, string?> AppleSdks = new(StringComparer.Ordinal);

    /// <summary>
    ///     The Android NDKs on this machine, the newest of each place first:
    ///     <c>$ANDROID_NDK_HOME</c>, <c>$ANDROID_NDK_ROOT</c>, then those in
    ///     an SDK's <c>ndk/</c> (<c>$ANDROID_HOME</c>, <c>$ANDROID_SDK_ROOT</c>,
    ///     and where Android Studio puts the SDK: <c>~/Library/Android/sdk</c>,
    ///     <c>~/Android/Sdk</c>, <c>%LOCALAPPDATA%\Android\Sdk</c>).
    /// </summary>
    public static IEnumerable<string> AndroidNdks() {
        foreach (var name in (string[])["ANDROID_NDK_HOME", "ANDROID_NDK_ROOT"]) {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } ndk) {
                yield return ndk;
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string?[] sdks = [
            Environment.GetEnvironmentVariable("ANDROID_HOME"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(home, "Library", "Android", "sdk"), Path.Combine(home, "Android", "Sdk"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk"),
        ];
        foreach (var sdk in sdks) {
            var under = sdk is { Length: > 0 } ? Path.Combine(sdk, "ndk") : null;
            if (under is null || !Directory.Exists(under)) {
                continue;
            }

            foreach (var ndk in Directory.GetDirectories(under).OrderByDescending(static d => System.Version.TryParse(Path.GetFileName(d), out var v) ? v : new(0, 0))) {
                yield return ndk;
            }
        }
    }

    /// <summary>The NDK's name for this machine's prebuilt toolchain: <c>darwin-x86_64</c> on every Mac, whose binaries are universal.</summary>
    static string NdkHostTag =>
        OperatingSystem.IsMacOS() ? "darwin-x86_64" : OperatingSystem.IsWindows() ? "windows-x86_64" : "linux-x86_64";

    /// <summary>
    ///     For Android, the NDK's toolchain a sysroot is part of: its
    ///     <c>ld.lld</c>, which links for Android as this machine's linker
    ///     cannot, and its clang's resource directory, whose compiler-rt
    ///     builtins and libunwind the link takes (as the NDK's clang links
    ///     them). Null for another target, or a sysroot not in an NDK.
    /// </summary>
    public static (string Linker, string? ResourceDirectory)? AndroidToolchain(string sysroot) {
        var toolchain = Path.GetDirectoryName(Path.GetFullPath(sysroot).TrimEnd(Path.DirectorySeparatorChar));
        var linker = toolchain is null ? null : Path.Combine(toolchain, "bin", OperatingSystem.IsWindows() ? "ld.lld.exe" : "ld.lld");
        if (linker is null || !File.Exists(linker)) {
            return null;
        }

        var clang = Path.Combine(toolchain!, "lib", "clang");
        var resource = Directory.Exists(clang) ? Directory.GetDirectories(clang).OrderByDescending(static d => d, StringComparer.Ordinal).FirstOrDefault() : null;
        return (linker, resource);
    }

    /// <summary>What an executable's file name ends with on the target.</summary>
    public string ExecutableSuffix => Platform switch {
        NativePlatform.Windows => ".exe",
        NativePlatform.Wasi or NativePlatform.Browser => ".wasm",
        _ => "",
    };

    /// <summary>
    ///     What clang is told when it compiles our IR: not to warn that the
    ///     IR names its own target, and, for Apple's arm64, not to use
    ///     GlobalISel, which it does at -O0 alone. A small struct passed on
    ///     the stack, <c>{ i8 }</c>, takes a byte there as GlobalISel has it
    ///     and four as SelectionDAG has it, which compiles the functions
    ///     GlobalISel gives up on and everything optimised: a caller and a
    ///     callee would find its arguments in different places. C's calls are
    ///     clang's to lay out, and are not affected.
    /// </summary>
    public IReadOnlyList<string> IrFlags => [
        "-Wno-override-module",
        ..Family == NativePlatform.MacOS && Arch == "arm64" ? new[] { "-fno-global-isel" } : [],
    ];

    /// <summary>
    ///     What clang is told so that it builds for this target: its triple,
    ///     but for the host. On Windows, the C runtime is the DLL, as
    ///     Microsoft's compiler links it by default: the Universal C Runtime
    ///     is the system's, and a program carries none of it.
    /// </summary>
    /// <remarks>
    ///     On macOS the triple says the oldest version to build for, so it is
    ///     given for the host too. The browser's module is WASI's to clang
    ///     (<see cref="BrowserClangTriple" />). WASI with threads is <c>-pthread</c>, which
    ///     a newer clang implies by the triple: atomics and bulk memory in
    ///     what it compiles, and a shared memory where it links.
    /// </remarks>
    public IReadOnlyList<string> ClangFlags => [
        ..IsHost && Platform != NativePlatform.MacOS ? [] : new[] { "--target=" + (Platform == NativePlatform.Browser ? BrowserClangTriple : Triple) },
        ..Platform == NativePlatform.Windows ? new[] { "-fms-runtime-lib=dll" } : [],
        ..Platform == NativePlatform.Wasi && HasThreads ? new[] { "-pthread" } : [],
    ];

    public override string ToString() => Triple;

    /// <summary>The machine running the compiler.</summary>
    public static NativeTarget Host => HostTarget.Value;

    static readonly Lazy<NativeTarget> HostTarget = new(() => {
        var arch = RuntimeInformation.OSArchitecture switch {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x86_64",
            Architecture.Wasm => "wasm32",
            var other => other.ToString().ToLowerInvariant(),
        };
        var platform = OperatingSystem.IsMacOS() ? NativePlatform.MacOS
            : OperatingSystem.IsLinux() ? NativePlatform.Linux
            : OperatingSystem.IsWindows() ? NativePlatform.Windows
            : NativePlatform.Other;

        // The triple clang builds for by default, when it can be asked; a
        // plausible one otherwise, since without a compiler nothing is built.
        var triple = HostTriple() ?? (arch, platform) switch {
            (_, NativePlatform.MacOS) => $"{(arch == "arm64" ? "arm64" : arch)}-apple-macosx",
            (_, NativePlatform.Linux) => $"{(arch == "arm64" ? "aarch64" : arch)}-unknown-linux-gnu",
            (_, NativePlatform.Windows) => $"{(arch == "arm64" ? "aarch64" : arch)}-pc-windows-msvc",
            _ => $"{arch}-unknown-unknown",
        };
        return new NativeTarget(triple, arch, platform, isHost: true).WithMinimumOs(null);
    });

    static string? HostTriple() {
        try {
            var (exitCode, output) = Run(NativeBuild.CompilerPath, ["-print-target-triple"]);
            return exitCode == 0 && output.Trim() is { Length: > 0 } triple && !triple.Contains(' ') ? triple : null;
        } catch (System.ComponentModel.Win32Exception) {
            return null;
        }
    }

    /// <summary>
    ///     The target a triple names: <c>&lt;arch&gt;-&lt;vendor&gt;-&lt;os&gt;[-&lt;env&gt;]</c>,
    ///     as clang takes it — <c>aarch64-unknown-linux-gnu</c>,
    ///     <c>x86_64-apple-darwin</c>, <c>x86_64-pc-windows-msvc</c>,
    ///     <c>wasm32-wasi</c>. Null, with why, for one the compiler does not
    ///     know how to build for.
    /// </summary>
    public static NativeTarget? Parse(string triple, out string? error) {
        error = null;
        var parts = triple.Trim().ToLowerInvariant().Split('-');
        if (parts.Length < 2 || parts.Any(static p => p.Length == 0)) {
            error = $"'{triple}' is not a target triple: it is <arch>-<vendor>-<os>[-<environment>], such as aarch64-unknown-linux-gnu";
            return null;
        }

        var arch = parts[0] switch {
            "aarch64" or "arm64" => "arm64",
            "x86_64" or "amd64" or "x86-64" => "x86_64",
            "wasm32" => "wasm32",
            _ => null,
        };
        if (arch is null) {
            error = $"the target '{triple}' has an architecture the compiler does not build for: it knows aarch64 (arm64), x86_64 and wasm32";
            return null;
        }

        var rest = parts.Skip(1).ToArray();
        NativePlatform? platform =
            rest.Contains("browser") ? NativePlatform.Browser
            : rest.Any(static p => p.StartsWith("ios", StringComparison.Ordinal)) ? NativePlatform.IOS
            : rest.Any(static p => p.StartsWith("darwin", StringComparison.Ordinal) || p.StartsWith("macos", StringComparison.Ordinal)) ? NativePlatform.MacOS
            : rest.Any(static p => p.StartsWith("android", StringComparison.Ordinal)) ? NativePlatform.Android
            : rest.Contains("linux") ? NativePlatform.Linux
            : rest.Any(static p => p.StartsWith("windows", StringComparison.Ordinal) || p == "win32") ? NativePlatform.Windows
            : rest.Any(static p => p.StartsWith("wasi", StringComparison.Ordinal)) || arch == "wasm32" ? NativePlatform.Wasi
            : null;
        if (platform is null) {
            error = $"the target '{triple}' has an operating system the compiler does not build for: it knows darwin (macOS), ios, linux, android, windows, wasi and browser";
            return null;
        }

        // Android is built for arm64 and x86_64, its emulator's on an x86-64 host's KVM.
        if (platform == NativePlatform.IOS && arch != "arm64") {
            error = $"the target '{triple}' is ios on {arch}: the compiler builds for ios on arm64 (aarch64) alone";
            return null;
        }

        if (arch == "wasm32" != (FamilyOf(platform.Value) == NativePlatform.Wasi)) {
            error = $"the target '{triple}' pairs {arch} with {OsName(platform.Value)}: WebAssembly is built for WASI or a browser, and those only for WebAssembly";
            return null;
        }

        // The host's own triple is the host, built without '--target'.
        var host = Host;
        var isHost = string.Equals(triple.Trim(), host.Triple, StringComparison.OrdinalIgnoreCase);
        var named = TripleVersion(rest);
        var simulator = platform == NativePlatform.IOS && rest.Any(static p => p.EndsWith("simulator", StringComparison.Ordinal));
        return new NativeTarget(triple.Trim(), arch, platform.Value, isHost) { IsSimulator = simulator }.WithMinimumOs(named) with { NamesMinimumOs = named is not null };
    }

    /// <summary>
    ///     What clang builds the browser's module as: WASI's preview 1, whose
    ///     wasi-libc the runtime is compiled with; the page's loader answers
    ///     its imports (<c>wasi_snapshot_preview1</c>).
    /// </summary>
    public const string BrowserClangTriple = "wasm32-wasip1";

    /// <summary>The target a triple names, or the host for null.</summary>
    public static NativeTarget Of(string? triple) =>
        triple is null ? Host
        : Parse(triple, out var error) ?? throw new ArgumentException(error, nameof(triple));

    static string OsName(NativePlatform platform) => platform switch {
        NativePlatform.MacOS => "macos",
        NativePlatform.Linux => "linux",
        NativePlatform.Windows => "windows",
        NativePlatform.Wasi => "wasi",
        NativePlatform.Browser => "browser",
        NativePlatform.IOS => "ios",
        NativePlatform.Android => "android",
        _ => "unknown",
    };

    // =======================================================================
    // What clang says about the target
    // =======================================================================

    /// <summary>What LLVM is told about a target in the program's IR, as clang tells it for C.</summary>
    /// <param name="Triple">The triple, as clang normalises it.</param>
    /// <param name="DataLayout">How the target lays data out: pointer and integer sizes and alignments.</param>
    /// <param name="FunctionAttributes">The <c>target-cpu</c> and <c>target-features</c> clang gives a C function there.</param>
    public sealed record Description(string Triple, string DataLayout, string? FunctionAttributes) {
        /// <summary>The module's header: its data layout and triple, which every unit of the program shares with the runtime.</summary>
        public string Header => $"target datalayout = \"{DataLayout}\"\ntarget triple = \"{Triple}\"\n";
    }

    /// <summary>
    ///     What clang says about this target, from the IR of a one-line C
    ///     function it compiles for it — needing no headers or libraries, so
    ///     it works for any target clang was built with. Null when clang
    ///     cannot be run or does not know the target. Asked once per process.
    /// </summary>
    public Description? Describe() => Descriptions.GetOrAdd(Triple, _ => new(() => Probe(this))).Value;

    static readonly ConcurrentDictionary<string, Lazy<Description?>> Descriptions = new(StringComparer.Ordinal);

    static Description? Probe(NativeTarget target) {
        DirectoryInfo? directory = null;
        try {
            directory = Directory.CreateTempSubdirectory("sable-probe-");
            var probe = Path.Combine(directory.FullName, "probe.c");
            var output = Path.Combine(directory.FullName, "probe.ll");
            File.WriteAllText(probe, "int sable_probe(int x) { return x + 1; }\n");
            if (Run(NativeBuild.CompilerPath, [..target.ClangFlags, "-O2", "-S", "-emit-llvm", probe, "-o", output]).ExitCode != 0) {
                return null;
            }

            var text = File.ReadAllText(output);
            var layout = Regex.Match(text, "^target datalayout = \"([^\"]*)\"", RegexOptions.Multiline);
            var triple = Regex.Match(text, "^target triple = \"([^\"]*)\"", RegexOptions.Multiline);
            if (!layout.Success || !triple.Success) {
                return null;
            }

            var cpu = Regex.Match(text, "\"target-cpu\"=\"[^\"]*\"");
            var features = Regex.Match(text, "\"target-features\"=\"[^\"]*\"");
            var attributes = cpu.Success ? cpu.Value + (features.Success ? " " + features.Value : "") : null;
            return new(triple.Groups[1].Value, layout.Groups[1].Value, attributes);
        } catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) {
            return null;
        } finally {
            directory?.Delete(true);
        }
    }

    static (int ExitCode, string Output) Run(string program, IEnumerable<string> arguments) {
        var start = new ProcessStartInfo(program) {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {program}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result + stderr);
    }
}
