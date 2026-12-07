using Sable.Driver.Generators;
using System.Diagnostics;
using Sable.CodeGen;
using Sable.Driver.Build;
using Sable.SIL;
using Sable.Syntax;

namespace Sable.Driver.Commands;

/// <summary>
///     <c>sable build &lt;file.sb&gt;</c>: one file to a native executable.
///     <see cref="RunCommand" /> shares it, and runs what it built.
/// </summary>
public class BuildCommand : Command {
    public override string Name => "build";
    public override string Summary => "compile to a native executable";

    public override string Usage => """
        usage: sable build [--release] [--features <a,b>] [-p <package>] [--bin <name>] [--deny-warnings]
               sable build <file.sb> [-o <output>] [--emit sil|llvm-ir|obj|staticlib|dylib|plugin|patch] [-O0|-O1|-O2|-O3|-Os|-Oz] [-g] [--exclusivity=checked|unchecked]
                                     [--target <triple>] [--min-os <version>] [--sysroot <dir>] [--runtime minimal|standard|full]
                                     [--deny-reflection] [--deny-unsafe] [--vectorize-report] [--shared <file>] [--plugin-host] [--hot]
                                     [--profile-generate[=<file>] | --profile-use <file>] [--deny-warnings]

        Without a file, builds the package in this directory or the nearest above it (sable.toml).

          --deny-warnings          fail (exit status 1) on any warning the build reports, as on an error: the
                                   compiler's, a manifest's, a generator's (the lints are 'sable check''s);
                                   with a file or a package

        """ + PackageCommand.BuildOptions + """

        With a file, builds just that file:

          -o <output>        the executable's name (default: the file's)
          --emit sil         print the verified SIL instead of building
          --emit llvm-ir     print the LLVM IR instead of building
          --emit obj         write the program's object file (<output>.o), without the runtime or a link
          --emit staticlib   build a static library C links (libname.a, name.lib on Windows): no entry
                             point; C calls the @export functions, and the globals are set up as it loads
          --emit dylib       the same as a shared library (libname.dylib, libname.so, name.dll)
          --emit plugin      a plugin: a shared library a program built with --plugin-host loads as it
                             runs (PluginContext), on that program's runtime
          --shared <file>    a file of a module a plugin and its program share, compiled in, its
                             interface checked as the plugin is loaded; given to both (repeatable)
          --plugin-host      a program that loads plugins: its runtime's symbols kept, for them
          --hot              a program whose functions a patch replaces as it runs (HotReload)
          --emit patch       a patch of such a program: its file built again, only bodies changed
          --vectorize-report say, for each loop by its place in the source, whether LLVM's loop
                             vectoriser vectorised it in an optimised build, and if not, why not
          -O0 ... -O3        the optimisation level, clang's and the SIL passes' (default -O2);
          -Os, -Oz           -Os and -Oz optimise for size
          -g                 build with debug information, for lldb: at -O0 unless a level is given,
                             so that every variable is where the debugger looks
          --exclusivity=...  keep the dynamic exclusivity checks, or drop them; by default
                             kept in a debug or -O0 build, dropped in an optimised one
          --target <triple>  build for another machine: aarch64-unknown-linux-gnu, x86_64-apple-darwin,
                             x86_64-pc-windows-msvc, wasm32-wasi, wasm32-browser (with sable.mjs, the
                             page's loader, beside it), arm64-apple-ios-simulator (also written out as
                             <output>.app, signed ad hoc), aarch64-linux-android, x86_64-linux-android, ...
                             (default: this one)
          --min-os <v>       the oldest version of the target's system to build for, "14" or
                             "10.0.19041" (default: macOS 13, Windows 10; or the triple's own,
                             arm64-apple-macosx14.0): what @available is checked against
          --sysroot <dir>    where the target's C library is (default: $SABLE_HOME/sysroots/<triple>,
                             or for WASI, wasi-sdk's or wasi-libc's where they are installed)
          --runtime <p>      the runtime profile: minimal, standard or full (the default); what a
                             smaller one leaves out is an error where the file uses it (S3451)
          --deny-reflection  carry no reflection: Mirror and TypeInfo are errors (S3450), and the
                             runtime's field descriptors have no names
          --deny-unsafe      fail on any 'unsafe' block or 'unsafe fn' in the file (S3472)
          --profile-generate count, as the program runs, which function each call through a vtable,
                             a witness table or a closure reaches; written as it ends to the file
                             given, or <output>.sableprof, or where SABLE_PROFILE_FILE says
          --profile-use <f>  test for, and call directly, the function such a call reached nearly
                             always in the profile <f>; a call the profile does not know is left
        """;

    /// <summary>What the command line asked for.</summary>
    protected sealed record Options(string Input, string? Output, string? Emit, string OptLevel, bool Debug, bool? Exclusivity, IReadOnlyList<string> ProgramArguments) {
        public bool Optimise => OptLevel != "0";

        /// <summary>What to build for: null for this machine.</summary>
        public NativeTarget? Target { get; init; }

        public string? Sysroot { get; init; }

        /// <summary><c>--deny-reflection</c> (docs/06 §6.1).</summary>
        public bool DenyReflection { get; init; }

        /// <summary><c>--deny-unsafe</c> (SYNTAX.md §23).</summary>
        public bool DenyUnsafe { get; init; }

        /// <summary><c>--runtime</c>: the runtime profile (docs/06 §6.1).</summary>
        public RuntimeProfile Runtime { get; init; } = RuntimeProfile.Full;

        /// <summary><c>--profile-generate</c>: the file the program writes its counts to, or "" for the default.</summary>
        public string? ProfileGenerate { get; init; }

        /// <summary><c>--profile-use</c>: the profile to guess calls' callees from.</summary>
        public string? ProfileUse { get; init; }

        /// <summary><c>--shared</c>: files of the modules a plugin shares with the program that loads it (#243).</summary>
        public IReadOnlyList<string> Shared { get; init; } = [];

        /// <summary><c>--plugin-host</c>: a program that loads plugins.</summary>
        public bool PluginHost { get; init; }

        /// <summary><c>--hot</c>: a program whose functions a patch (<c>--emit patch</c>) may replace as it runs (#324).</summary>
        public bool Hot { get; init; }

        /// <summary>What clang is asked for.</summary>
        public NativeOptions Native => new() { OptLevel = OptLevel, DebugInfo = Debug, Target = Target, Sysroot = Sysroot, Runtime = Runtime };
    }

    protected virtual bool TakesProgramArguments => false;

    public override bool TakesDenyWarnings => true;

    protected Options? Parse(IReadOnlyList<string> args) {
        string? input = null;
        string? output = null;
        string? emit = null;
        string? level = null;
        var debug = false;
        bool? exclusivity = null;
        string? triple = null;
        string? minimumOs = null;
        string? sysroot = null;
        var denyReflection = false;
        var denyUnsafe = false;
        string? runtime = null;
        string? profileGenerate = null;
        string? profileUse = null;
        var shared = new List<string>();
        var pluginHost = false;
        var hot = false;
        var arguments = new List<string>();

        for (var i = 0; i < args.Count; i++) {
            switch (args[i]) {
                case "--" when TakesProgramArguments:
                    // Everything after '--' is the program's.
                    arguments.AddRange(args.Skip(i + 1));
                    i = args.Count;
                    break;
                case "-o" when i + 1 < args.Count && !TakesProgramArguments: output = args[++i]; break;
                case "--emit" when i + 1 < args.Count && !TakesProgramArguments: emit = args[++i]; break;
                case "--target" when i + 1 < args.Count: triple = args[++i]; break;
                case "--min-os" when i + 1 < args.Count: minimumOs = args[++i]; break;
                case "--sysroot" when i + 1 < args.Count: sysroot = args[++i]; break;
                case "--runtime" when i + 1 < args.Count: runtime = args[++i]; break;
                case "--deny-reflection": denyReflection = true; break;
                case "--shared" when i + 1 < args.Count: shared.Add(args[++i]); break;
                case "--plugin-host": pluginHost = true; break;
                case "--hot": hot = true; break;
                case "--deny-unsafe": denyUnsafe = true; break;
                case "-O0" or "-O1" or "-O2" or "-O3" or "-Os" or "-Oz": level = args[i][2..]; break;
                case "-g": debug = true; break;
                case "--vectorize-report" when !TakesProgramArguments: emit = "vectorize-report"; break;
                case "--profile-generate": profileGenerate = ""; break;
                case var generate when generate.StartsWith("--profile-generate=", StringComparison.Ordinal) && generate.Length > "--profile-generate=".Length:
                    profileGenerate = generate["--profile-generate=".Length..];
                    break;
                case "--profile-use" when i + 1 < args.Count: profileUse = args[++i]; break;
                case "--exclusivity=checked": exclusivity = true; break;
                case "--exclusivity=unchecked": exclusivity = false; break;
                default:
                    if (input is not null || args[i].StartsWith('-')) {
                        return null;
                    }

                    input = args[i];
                    break;
            }
        }

        if (input is null || emit is not (null or "sil" or "llvm-ir" or "obj" or "vectorize-report" or "staticlib" or "dylib" or "plugin" or "patch") || profileGenerate is not null && profileUse is not null) {
            return null;
        }

        NativeTarget? target = null;
        if (triple is not null && (target = NativeTarget.Parse(triple, out var error)) is null) {
            Console.Error.WriteLine($"sable: {error}");
            return null;
        }

        if (minimumOs is not null && (target = MinimumOs.Apply(target, minimumOs, "--min-os", out var minimumError)) is null) {
            Console.Error.WriteLine($"sable: {minimumError}");
            return null;
        }

        var profile = RuntimeProfile.Full;
        if (runtime is not null) {
            if (RuntimeProfiles.Parse(runtime) is not { } parsed) {
                Console.Error.WriteLine($"sable: --runtime is {RuntimeProfiles.Expected}, not '{runtime}'");
                return null;
            }

            profile = parsed;
        }

        // A debug build is unoptimised unless it asks for a level: then the
        // passes run, and the debugger sees what they leave. A vectorisation
        // report is of the optimised build.
        level ??= debug && emit != "vectorize-report" ? "0" : "2";
        return new(input, output, emit, level, debug, exclusivity, arguments) {
            Target = target, Sysroot = sysroot, DenyReflection = denyReflection, DenyUnsafe = denyUnsafe, ProfileGenerate = profileGenerate, ProfileUse = profileUse,
            Runtime = profile, Shared = shared, PluginHost = pluginHost, Hot = hot,
        };
    }

    public override int Run(IReadOnlyList<string> arguments) {
        if (PackageCommand.IsPackageMode(arguments)) {
            return PackageCommand.BuildPackage(arguments, Usage);
        }

        if (Parse(arguments) is not { } options) {
            return BadUsage();
        }

        var target = options.Target ?? NativeTarget.Host;
        var name = Path.GetFileNameWithoutExtension(options.Input);
        var output = options.Output ?? (LibraryKindOf(options.Emit) is { } kind
            ? NativeBuild.LibraryFileName(name, kind, target)
            : name + (options.Emit == "obj" ? ".o" : target.ExecutableSuffix));
        if (Build(options, output) is { } failure) {
            return Math.Max(failure, 0);
        }

        // An iOS program is an app: its executable, packaged and signed beside it.
        if (target.Platform == NativePlatform.IOS && options.Emit is null && DeviceRun.AppBundle(output, target, out var error) is null) {
            Console.Error.WriteLine($"sable: {error}");
            return 1;
        }

        return 0;
    }

    /// <summary>The directory a file on disk is in: where its <c>#embed</c>s are found.</summary>
    internal static string DirectoryOf(string file) => Path.GetDirectoryName(Path.GetFullPath(file))!;

    /// <summary>The library <c>--emit</c> asks for, if it asks for one.</summary>
    static LibraryKind? LibraryKindOf(string? emit) => emit switch {
        "staticlib" => LibraryKind.Static,
        "dylib" or "plugin" or "patch" => LibraryKind.Dynamic,
        _ => null,
    };

    /// <summary>Builds <paramref name="executable" />; null when built, -1 when --emit printed a stage instead, else the exit code to fail with.</summary>
    protected static int? Build(Options options, string executable) {
        if (!File.Exists(options.Input)) {
            Console.Error.WriteLine($"sable: no such file '{options.Input}'");
            return 1;
        }

        var source = new SourceText(File.ReadAllText(options.Input), Path.GetFileName(options.Input)) { Directory = DirectoryOf(options.Input) };
        var target = options.Target ?? NativeTarget.Host;
        foreach (var file in options.Shared) {
            if (!File.Exists(file)) {
                Console.Error.WriteLine($"sable: no such file '{file}'");
                return 1;
            }
        }

        // A plugin, or a program that loads plugins (#243): what each says of
        // the modules they share, which the other is checked against.
        var sharedTrees = options.Shared.Select(file => SyntaxTree.Parse(new SourceText(File.ReadAllText(file), Path.GetFileName(file)) { Directory = DirectoryOf(file) }, Pipeline.ParseOptionsFor(options.Optimise, target))).ToList();
        string? manifest = null;
        if (options.PluginHost || options.Hot || options.Emit is "plugin" or "patch") {
            if (!target.HasRuntime || target.Family == NativePlatform.Wasi) {
                Console.Error.WriteLine($"sable: a program for {target.Triple} loads no plugins");
                return 1;
            }

            // A patch and its program: the program's own files, whose bodies alone a patch may change.
            manifest = options.Hot || options.Emit == "patch"
                ? PluginManifest.Of([SyntaxTree.Parse(source, Pipeline.ParseOptionsFor(options.Optimise, target)), ..sharedTrees], target)
                : PluginManifest.Of(sharedTrees, target);
        }
        // Dynamic exclusivity checks: on in a debug build, off in a release one,
        // unless asked for (docs/02 §2.3).
        // A vectorisation report is of the optimised build, with the debug
        // information that gives LLVM's remarks their places in the source.
        var report = options.Emit == "vectorize-report";
        var tree = SyntaxTree.Parse(source, Pipeline.ParseOptionsFor(options.Optimise, target));
        if (options.DenyUnsafe && Pipeline.UnsafeDenied([tree]) is { Count: > 0 } denied) {
            Report(denied);
            return 1;
        }

        if (Pipeline.RuntimeProfileDenied([tree], options.Runtime) is { Count: > 0 } excluded) {
            Report(excluded);
            return 1;
        }

        if (options.ProfileGenerate is not null && options.Runtime != RuntimeProfile.Full) {
            Console.Error.WriteLine($"sable: --profile-generate counts calls in the full runtime's call profiles, which the {options.Runtime.Name()} runtime profile leaves out");
            return 1;
        }

        if ((options.ProfileGenerate ?? options.ProfileUse) is not null && !options.Optimise) {
            Console.Error.WriteLine("sable: a profile is of an optimised build: --profile-generate and --profile-use need -O1 or above");
            return 1;
        }

        // Unoptimised, the file is compiled on its own and linked against the
        // standard library's archive in the build cache, compiled by the
        // first build that needed it; optimised, the program is compiled
        // whole, the library with it, so that the SIL passes see all of it.
        if (options.Hot || options.Emit is "plugin" or "patch" || !options.Optimise && !report && options.Emit is null or "staticlib" or "dylib" && target.HasRuntime) {
            return BuildSeparately(options, executable, target, manifest);
        }

        // Counting the calls, or guessing from what was counted (SIL's CallProfile.cs).
        ISilPass? profile = null;
        if (options.ProfileGenerate is { } counts) {
            profile = new InstrumentProfile(Path.GetFullPath(counts.Length > 0 ? counts : executable + ".sableprof"));
        } else if (options.ProfileUse is { } profilePath) {
            if (!File.Exists(profilePath)) {
                Console.Error.WriteLine($"sable: no such profile '{profilePath}'");
                return 1;
            }

            if (ProfileData.Parse(File.ReadAllText(profilePath), out var problem) is { } data) {
                profile = new UseProfile(data);
            } else {
                Console.Error.WriteLine($"warning: the profile '{profilePath}' is not used: {problem}");
            }
        }

        var result = Pipeline.Compile(
            [tree, ..sharedTrees],
            options.Debug || report ? Path.GetDirectoryName(Path.GetFullPath(options.Input)) : null,
            options.Exclusivity ?? ((options.Debug && !report) || !options.Optimise),
            target: target,
            optimised: options.Optimise,
            optLevel: options.OptLevel,
            library: LibraryKindOf(options.Emit) is not null,
            denyReflection: options.DenyReflection,
            profile: profile
        );
        Report(result.Warnings);

        // --emit shows a stage's output, even when a later stage could not run.
        if (options.Emit == "sil" && result.Sil is { } sil) {
            Console.Write(SilPrinter.Print(sil));
            Report(result.Errors);
            return result.Errors.Count == 0 ? -1 : 1;
        }

        if (!result.Succeeded) {
            Report(result.Errors);
            return 1;
        }

        if (options.Emit == "llvm-ir") {
            // As clang is given it: with the target's data layout and triple.
            Console.Write(NativeBuild.WithTargetHeader(result.LlvmIr!, target));
            return -1;
        }

        if (!NativeBuild.IsAvailable()) {
            Console.Error.WriteLine($"sable: {NativeBuild.MissingCompilerMessage}");
            return 1;
        }

        if (report) {
            var remarks = NativeBuild.Remarks(result.LlvmIr!, options.Native with { DebugInfo = false }, VectorizationReport.Flags);
            if (!remarks.Succeeded) {
                Console.Error.WriteLine($"internal error: compiling for {target.Triple} failed:");
                Console.Error.Write(remarks.Output);
                return 1;
            }

            Console.Write(VectorizationReport.Format(VectorizationReport.Parse(remarks.Output)));
            return -1;
        }

        // An object file needs no runtime: it is what another machine's link,
        // or a target the runtime is not built for yet, starts from.
        if (options.Emit == "obj") {
            var compiled = NativeObjects.CompileIr(result.LlvmIr!, Path.GetFullPath(executable), options.Native with { Lto = LtoMode.Off });
            if (!compiled.Succeeded) {
                Console.Error.WriteLine($"internal error: compiling for {target.Triple} failed:");
                Console.Error.Write(compiled.Output);
                return 1;
            }

            return null;
        }

        if (!target.HasRuntime) {
            Console.Error.WriteLine($"sable: {NativeBuild.NoRuntime(target)}");
            return 1;
        }

        var build = LibraryKindOf(options.Emit) is { } library
            ? NativeBuild.BuildLibrary(result.LlvmIr!, executable, library, options.Native)
            : NativeBuild.Build(result.LlvmIr!, executable, options.Native with { PluginHostManifest = options.PluginHost ? manifest : null });
        if (!build.Succeeded) {
            Console.Error.WriteLine((build.Setup ? "sable: " : "") + build.Report.TrimEnd());
            return 1;
        }

        return null;
    }

    /// <summary>
    ///     An unoptimised build of one file, as a package's dev build is made
    ///     (<see cref="IncrementalBuild" />): the file is its own unit, and the
    ///     standard library and the runtime are archives from the build cache.
    ///     Nothing of the file's is kept between builds.
    /// </summary>
    static int? BuildSeparately(Options options, string executable, NativeTarget target, string? manifest) {
        if (!NativeObjects.CompilerAvailable) {
            Console.Error.WriteLine($"sable: {NativeBuild.MissingCompilerMessage}");
            return 1;
        }

        var input = Path.GetFullPath(options.Input);
        var settings = new BuildSettings("file", false, options.Debug ? Path.GetDirectoryName(input) : null, options.Exclusivity ?? true) {
            Native = options.Native with { PluginHostManifest = options.PluginHost || options.Hot ? manifest : null },
            DenyReflection = options.DenyReflection,
            Library = LibraryKindOf(options.Emit),
            PluginManifest = options.Emit is "plugin" or "patch" ? manifest : null,
            HotManifest = options.Hot ? manifest : null,
            HotPatch = options.Emit == "patch",
        };
        if (settings.Library is not null) {
            settings = settings with { Native = settings.Native with { PositionIndependent = true } };
        }

        var cache = Directory.CreateTempSubdirectory("sable-file-");
        try {
            var sources = new List<SourceFile> { new(input, Path.GetFileName(options.Input), []) };
            // What the library's generators write for it is compiled with it.
            var tree = SyntaxTree.Parse(new SourceText(File.ReadAllText(input), Path.GetFileName(options.Input)) { Directory = DirectoryOf(input) }, Pipeline.ParseOptionsFor(options.Optimise, target));
            var (_, errors, warnings) = LibraryGenerators.Expand([tree]);
            Report(warnings);
            if (errors.Count > 0) {
                Report(errors);
                return 1;
            }

            foreach (var file in LibraryGenerators.Run([tree]).Files) {
                var path = Path.Combine(cache.FullName, LibraryGenerators.NameOf(file));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file.Text);
                sources.Add(new(path, LibraryGenerators.NameOf(file), []));
            }

            // The shared modules' files, a unit of their own.
            List<UnitPlan> plans = [new UnitPlan("main", sources)];
            if (options.Shared.Count > 0) {
                plans.Add(new UnitPlan("shared", [..options.Shared.Select(static f => new SourceFile(Path.GetFullPath(f), Path.GetFileName(f), []))]));
            }

            var outcome = IncrementalBuild.Build(plans, settings, Path.GetFullPath(executable), cache.FullName, log: Console.Error);
            Report(outcome.Warnings);
            if (!outcome.Succeeded) {
                Report(outcome.Errors);
                return 1;
            }

            // The file's object goes with the temporary cache.
            if (options.Debug && options.Emit != "staticlib") {
                NativeBuild.GatherDebugInfo(Path.GetFullPath(executable), target);
            }

            return null;
        } finally {
            cache.Delete(true);
        }
    }

    protected static void Report(IReadOnlyList<string> diagnostics) {
        foreach (var diagnostic in diagnostics) {
            Console.Error.WriteLine(diagnostic);
            Console.Error.WriteLine();
        }

        DiagnosticDocs.WriteHint(Console.Error, diagnostics);
    }

    /// <summary>Runs <paramref name="executable" /> and returns its exit code.</summary>
    protected static int Execute(string executable, IReadOnlyList<string> arguments) {
        var start = new ProcessStartInfo(executable);
        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        process.WaitForExit();
        return process.ExitCode;
    }
}

/// <summary><c>sable run &lt;file.sb&gt;</c>: build to a temporary executable, run it, and exit with its code.</summary>
public sealed class RunCommand : BuildCommand {
    public override string Name => "run";
    public override string Summary => "compile and run, exiting with the program's exit code";

    public override string Usage => """
        usage: sable run [--release] [--features <a,b>] [-p <package>] [--bin <name>] [-- <arguments>]
               sable run <file.sb> [-O0|-O1|-O2|-O3|-Os|-Oz] [-g] [--exclusivity=checked|unchecked] [--target <triple>] [--hot] [-- <arguments>]

        Without a file, builds and runs the package's binary (see 'sable build --help').

          what follows '--' is passed to the program
          --hot              run it built for hot reload, and build a patch of the file each time it is
                             saved, which the program applies where it calls HotReload.applyPending()
          --target <triple>  build for a phone and run it there: arm64-apple-ios-simulator on a booted
                             simulator (SABLE_IOS_SIMULATOR names one), aarch64- or x86_64-linux-android on the
                             device or emulator adb lists (ANDROID_SERIAL names one); or for WASI
                             (wasm32-wasi, wasm32-wasip1-threads, wasm32-wasip2), run by wasmtime;
                             or for the browser (wasm32-browser), run by Node in a page's stead
        """;

    protected override bool TakesProgramArguments => true;

    // What the program prints is not the build's: 'sable build --deny-warnings' builds it so.
    public override bool TakesDenyWarnings => false;

    public override int Run(IReadOnlyList<string> arguments) {
        if (PackageCommand.IsPackageMode(arguments)) {
            return PackageCommand.RunPackage(arguments, Usage);
        }

        if (Parse(arguments) is not { } options) {
            return BadUsage();
        }

        var target = options.Target ?? NativeTarget.Host;
        var executable = Path.Combine(Path.GetTempPath(), $"sable-run-{Guid.NewGuid():N}{target.ExecutableSuffix}");
        try {
            if (Build(options, executable) is { } failure) {
                return Math.Max(failure, 0);
            }

            if (options.Hot && !target.RunsOnDevice) {
                return RunHot(options, executable);
            }

            if (!target.RunsOnDevice) {
                return Execute(executable, options.ProgramArguments);
            }

            if (DeviceRun.Run(target, executable, options.ProgramArguments, null, capture: false, out var error) is not { } outcome) {
                Console.Error.WriteLine($"sable: {error}");
                return 1;
            }

            return outcome.ExitCode;
        } finally {
            File.Delete(executable);
        }
    }

    /// <summary>
    ///     <c>sable run --hot</c> (#324): the program, built for hot reload, run
    ///     with <c>SABLE_HOT_PATCHES</c> naming a directory; and, each time its
    ///     file is saved, a patch of it built there (<c>1.patch</c>, <c>2.patch</c>,
    ///     …) for the program to apply where it calls <c>HotReload.applyPending()</c>.
    ///     The compiler stays in this process, so a patch costs its unit's
    ///     compile and link alone. Ends with the program, with its exit code.
    /// </summary>
    static int RunHot(Options options, string executable) {
        var patches = Directory.CreateTempSubdirectory("sable-hot-");
        try {
            var start = new ProcessStartInfo(executable);
            foreach (var argument in options.ProgramArguments) {
                start.ArgumentList.Add(argument);
            }

            start.Environment["SABLE_HOT_PATCHES"] = patches.FullName;
            using var program = Process.Start(start) ?? throw new InvalidOperationException();
            var source = Path.GetFullPath(options.Input);
            var seen = File.GetLastWriteTimeUtc(source);
            var count = 0;
            Console.Error.WriteLine($"sable: watching {options.Input}: each save builds a patch the program applies at HotReload.applyPending()");
            while (!program.WaitForExit(50)) {
                var written = File.GetLastWriteTimeUtc(source);
                if (written == seen) {
                    continue;
                }

                seen = written;
                var clock = Stopwatch.StartNew();
                var next = Path.Combine(patches.FullName, $"{count + 1}.patch");
                var building = next + ".building";
                if (Build(options with { Emit = "patch", Hot = false }, building) is null && File.Exists(building)) {
                    File.Move(building, next);
                    count++;
                    Console.Error.WriteLine($"sable: patch {count} built in {clock.ElapsedMilliseconds} ms");
                } else {
                    Console.Error.WriteLine("sable: the change did not build; the program runs on as it was");
                }
            }

            return program.ExitCode;
        } finally {
            patches.Delete(true);
        }
    }
}
