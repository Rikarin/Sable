using System.Diagnostics;
using Sable.CodeGen;
using Sable.SIL;
using Sable.Driver.Build;
using Sable.Driver.Generators;
using Sable.Driver.Packages;
using Sable.Symbols;
using Sable.Syntax;

namespace Sable.Driver.Commands;

/// <summary>
///     What <c>sable test</c> and <c>sable bench</c> share: build the
///     files with the harness the compiler writes (<see cref="TestHarness" />),
///     run it with the filters and options given, and exit as it does.
///     <c>sable fuzz</c> finds its program the same way, and builds it its own.
/// </summary>
public abstract class HarnessCommand : Command {
    protected abstract TestKind Kind { get; }

    /// <summary>Optimised unless asked otherwise: a benchmark is, a test is not.</summary>
    protected abstract bool OptimiseByDefault { get; }

    /// <summary>The harness's options this command passes on as they are, and whether each takes a value.</summary>
    protected abstract IReadOnlyDictionary<string, bool> HarnessOptions { get; }

    /// <summary>Whether the build counts the lines the program's code runs (<c>sable test --coverage</c>).</summary>
    protected virtual bool MeasureCoverage => false;

    /// <summary>
    ///     Which of the standard library's files to count coverage in, by the
    ///     names they are embedded with (<c>sable test --cover</c>); null to
    ///     count the program's own code.
    /// </summary>
    protected virtual Func<string, bool>? CoveredLibrary => null;

    /// <summary>The counters of the harness just built, when it measures coverage.</summary>
    protected CoverageMap? CoverageCounters { get; private set; }

    /// <summary>Whether a package's harness built before may be run again: not when the build itself is wanted, each benchmark in it a function of its own.</summary>
    protected virtual bool KeepsHarness => true;

    /// <summary>The harness just built, and how; null for one kept from before.</summary>
    protected CompileResult? Built { get; private set; }

    protected NativeOptions Native { get; private set; } = new();

    /// <summary>The directory of what is built: the workspace's root, or the first file's.</summary>
    protected string ProgramDirectory { get; private set; } = ".";

    /// <summary>Where what is built of it goes: its <c>target/</c>.</summary>
    protected string TargetDirectory { get; private set; } = "target";

    /// <summary>'--bless': what is compared with a file is written to it instead.</summary>
    protected bool Bless { get; private set; }

    /// <summary>
    ///     Whether a package's executables are built, in the profile the
    ///     harness is (dev, or release with <c>--release</c>), before it is
    ///     run: a test may run one (<c>TestContext.executable</c>).
    /// </summary>
    protected virtual bool BuildsExecutables => false;

    /// <summary>The package's executables built for the run, by name; empty for files named, or a package with none.</summary>
    protected IReadOnlyList<BuiltBinary> Executables { get; private set; } = [];

    /// <summary>What the command line asked for.</summary>
    protected sealed record Options(
        IReadOnlyList<string> Files,
        IReadOnlyList<string> HarnessArguments,
        bool DocExamples,
        bool Optimise,
        bool Debug,
        bool? Exclusivity,
        bool Bless = false) {
        /// <summary>'--harness-out': where to write the harness, built and not run (to debug a test with).</summary>
        public string? Output { get; init; }

        /// <summary>
        ///     '--vectorize-report': what LLVM's loop vectoriser made of the
        ///     loops of the harness, optimised, the library's among them —
        ///     what 'sable build --vectorize-report' says of a program — and
        ///     nothing run.
        /// </summary>
        public bool VectorizeReport { get; init; }

        /// <summary>'-O1' and the like, for a benchmark: clang's level and the SIL passes'; null for the command's own.</summary>
        public string? OptLevel { get; init; }

        /// <summary>
        ///     '--target': the machine the harness is built for, when it is not
        ///     this one: a phone's, whose harness is run on a simulator or a
        ///     device, or WASI's, run by wasmtime (<see cref="DeviceRun" />).
        ///     Null for this machine.
        /// </summary>
        public NativeTarget? Target { get; init; }

        /// <summary>'-p &lt;name&gt;': the workspace member to test, in place of the one this is run in, or every one at the root.</summary>
        public string? Package { get; init; }

        /// <summary>What clang is asked for.</summary>
        public NativeOptions Native => (OptLevel is { } level ? new() { OptLevel = level, DebugInfo = Debug } : NativeOptions.Of(Optimise, Debug)) with { Target = Target };
    }

    protected Options? Parse(IReadOnlyList<string> args) {
        var files = new List<string>();
        var harness = new List<string>();
        var doc = false;
        var optimise = OptimiseByDefault;
        var debug = false;
        var bless = false;
        bool? exclusivity = null;
        string? output = null;
        string? level = null;
        var report = false;
        NativeTarget? target = null;
        string? package = null;
        for (var i = 0; i < args.Count; i++) {
            var argument = args[i];
            switch (argument) {
                case "--":
                    harness.AddRange(args.Skip(i + 1));
                    i = args.Count;
                    break;
                case "--doc" when Kind == TestKind.Test: doc = true; break;
                case "--bless" when Kind == TestKind.Test: bless = true; break;
                case "-O0":
                    optimise = false;
                    level = Kind == TestKind.Bench ? "0" : null;
                    break;
                case "-O1" or "-O2" or "-O3" or "-Os" or "-Oz" when Kind == TestKind.Bench:
                    optimise = true;
                    level = argument[2..];
                    break;
                case "--release": optimise = true; break;
                case "--vectorize-report":
                    report = true;
                    optimise = true;
                    break;
                case "-g": debug = true; break;
                case "-p" or "--package":
                    if (i + 1 >= args.Count) {
                        return null;
                    }

                    package = args[++i];
                    break;
                case "--exclusivity=checked": exclusivity = true; break;
                case "--exclusivity=unchecked": exclusivity = false; break;
                case "--harness-out":
                    if (i + 1 >= args.Count) {
                        return null;
                    }

                    output = Path.GetFullPath(args[++i]);
                    break;
                case "--target" when Kind == TestKind.Test:
                    if (i + 1 >= args.Count) {
                        return null;
                    }

                    if ((target = NativeTarget.Parse(args[++i], out var error)) is null) {
                        Console.Error.WriteLine($"sable: {error}");
                        return null;
                    }

                    break;
                default:
                    if (HarnessOptions.TryGetValue(argument, out var takesValue)) {
                        harness.Add(argument);
                        if (takesValue) {
                            if (i + 1 >= args.Count) {
                                return null;
                            }

                            harness.Add(args[++i]);
                        }
                    } else if (argument.StartsWith('-')) {
                        return null;
                    } else if (argument.EndsWith(".sb", StringComparison.Ordinal)) {
                        files.Add(argument);
                    } else if (Directory.Exists(argument)) {
                        // A directory stands for every source file under it, as one program.
                        var under = Directory.GetFiles(argument, "*.sb", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
                        if (under.Count == 0) {
                            Console.Error.WriteLine($"sable: no .sb files under '{argument}'");
                            return null;
                        }

                        files.AddRange(under);
                    } else {
                        // Anything else selects tests by name.
                        harness.Add(argument);
                    }

                    break;
            }
        }

        // A benchmark is of the code 'sable build' makes: every pass of its level.
        level ??= Kind != TestKind.Bench ? null : optimise && !debug ? "2" : "0";
        return new(files, harness, doc, optimise, debug, exclusivity, bless) { Output = output, OptLevel = level, VectorizeReport = report, Target = target, Package = package };
    }

    public override int Run(IReadOnlyList<string> arguments) {
        if (Parse(arguments) is not { } options) {
            return BadUsage();
        }

        if (options.Files.Count > 0) {
            return Run(options, null) ?? 0;
        }

        // At a workspace's root, the tests of every member, one after another
        // (docs/05 §5.2.3), as 'sable build' and 'sable check' there take
        // every member; a benchmark or a fuzz target is of one package, and
        // so is a harness built to be kept.
        IReadOnlyList<LocalPackage> members;
        try {
            var workspace = Workspace.Load(Directory.GetCurrentDirectory());
            members = PackageBuilder.Selected(workspace, options.Package);
            if (members.Count > 1 && (Kind != TestKind.Test || options.Output is not null || options.VectorizeReport)) {
                throw new PackageException(SeveralMembers(workspace));
            }
        } catch (Exception e) when (PackageCommand.IsPackageError(e)) {
            PackageCommand.Report(e);
            return 1;
        }

        if (members.Count == 1) {
            return Run(options, members[0]) ?? 0;
        }

        // A member with nothing to test — a binary alone — is passed over.
        var ran = new List<(LocalPackage Member, int? Code)>();
        foreach (var member in members) {
            StartingMember(member);
            ran.Add((member, Run(options, member, passOverEmpty: true)));
        }

        return FinishedMembers(ran);
    }

    /// <summary>Whether a package has a library or <c>tests/</c> or <c>benches/</c> files: something a harness can be built of.</summary>
    static bool HasFilesToTest(LocalPackage member) =>
        member.LibrarySources().Count > 0
        || new[] { "tests", "benches" }.Select(d => Path.Combine(member.Directory, d))
            .Any(static d => Directory.Exists(d) && Directory.EnumerateFiles(d, "*.sb", SearchOption.AllDirectories).Any());

    /// <summary>What a command that takes one package says at the root of a workspace of several.</summary>
    static string SeveralMembers(Workspace workspace) =>
        $"this is a workspace of several packages ({string.Join(", ", workspace.Members.Select(static m => m.Name))}): say which with -p <package>, or run it in the member's directory";

    /// <summary>Said before a member's tests are built, in a run of every member's.</summary>
    protected virtual void StartingMember(LocalPackage member) {
    }

    /// <summary>
    ///     Said once every member's tests have run, each with its exit code
    ///     (null for one with nothing to test); returns the run's: the worst
    ///     of theirs.
    /// </summary>
    protected virtual int FinishedMembers(IReadOnlyList<(LocalPackage Member, int? Code)> ran) => ran.Max(static r => r.Code ?? 0);

    /// <summary>
    ///     Builds and runs the harness of the files named (<paramref name="member" />
    ///     null) or of one package; returns the exit code, or null for a package
    ///     with nothing to test when <paramref name="passOverEmpty" />.
    /// </summary>
    int? Run(Options options, LocalPackage? member, bool passOverEmpty = false) {
        // '--deny-warnings': the warnings of this harness's build, not an earlier member's.
        var warned = WarningCounter.Current?.Count ?? 0;

        // A package's generator snapshots run first (docs/08 §8.8); a package
        // of generators alone has nothing else to test.
        var snapshots = Kind == TestKind.Test && member is not null ? Snapshots(member, options.Bless) : null;
        if (snapshots is { HasSources: false } only) {
            return only.Outcome.Failed == 0 ? 0 : 1;
        }

        if (options.Target is not null && options.Files.Count == 0) {
            Console.Error.WriteLine("sable: --target builds the harness of the files or directories named, not yet of a package");
            return 1;
        }

        if (passOverEmpty && member is not null && !HasFilesToTest(member)) {
            return null;
        }

        if (Program(options, member) is not { } program) {
            return 1;
        }

        Executables = [];
        if (BuildsExecutables && options is { Files.Count: 0, Output: null, VectorizeReport: false } && !options.HarnessArguments.Contains("--list")) {
            if (PackageExecutables(member!, options.Optimise) is not { } built) {
                return 1;
            }

            Executables = built;
        }

        // Built to be run here, and then gone; or, with '--harness-out',
        // written there and kept, for a debugger to start.
        var executable = options.Output ?? Path.Combine(Path.GetTempPath(), $"sable-{Name}-{Guid.NewGuid():N}{(options.Target ?? NativeTarget.Host).ExecutableSuffix}");
        ProgramDirectory = program.Directory;
        TargetDirectory = program.TargetDirectory;
        Bless = options.Bless;
        try {
            var code = Build(program.Trees, program.Directory, options, executable, program.Cache, program.Link, program.LinkInputs, program.Own);

            // A build with warnings, under '--deny-warnings', fails as one with
            // errors does, running nothing; what the tests print is theirs.
            if (code is null && WarningCounter.Current is { } counter && counter.Count > warned) {
                Console.Error.WriteLine(WarningCounter.Denied(counter.Count - warned));
                code = 1;
            }

            using (WarningCounter.Current?.Pause()) {
                code ??= options.Output is not null ? 0
                    : options.Target is { RunsOnDevice: true } device ? ExecuteOnDevice(device, executable, options.HarnessArguments)
                    : Execute(executable, options.HarnessArguments);
            }

            return snapshots is { Outcome.Failed: > 0 } ? 1 : code;
        } finally {
            if (options.Output is null) {
                File.Delete(executable);
            }
        }
    }

    /// <summary>
    ///     Runs the harness on the simulator or device found for
    ///     <paramref name="target" /> (<see cref="DeviceRun" />), its output
    ///     this command's. An iOS app and a WebAssembly module start no other
    ///     program, so their tests run in the one process (<c>--in-process</c>),
    ///     the first failure ending the run; Android's harness starts itself
    ///     again for each, as here.
    /// </summary>
    static int ExecuteOnDevice(NativeTarget target, string executable, IReadOnlyList<string> arguments) {
        var oneProcess = target.Platform is NativePlatform.IOS or NativePlatform.Wasi or NativePlatform.Browser;
        IReadOnlyList<string> passed = oneProcess && !arguments.Contains("--in-process") ? [..arguments, "--in-process"] : arguments;
        if (DeviceRun.Run(target, executable, passed, null, capture: false, out var error) is not { } outcome) {
            Console.Error.WriteLine($"sable: {error}");
            return 1;
        }

        return outcome.ExitCode;
    }

    /// <summary>
    ///     The generator snapshot cases of the package in this directory, run;
    ///     null when it has none (or there is no package here).
    /// </summary>
    static (SnapshotOutcome Outcome, bool HasSources)? Snapshots(LocalPackage member, bool bless) {
        try {
            if (GeneratorSnapshots.Run(member.Name, member.Directory, bless, Console.Out) is not { } outcome) {
                return null;
            }

            return (outcome, HasFilesToTest(member));
        } catch (Exception e) when (PackageCommand.IsPackageError(e)) {
            // Said by the harness's build, which meets it too.
            return null;
        }
    }

    /// <summary>What a harness is built from (<see cref="Program(Options)" />).</summary>
    /// <param name="Own">
    ///     The names of the files that are the package's own, its tests' among
    ///     them: those whose doc examples '--doc' runs and whose coverage is
    ///     counted, not its dependencies'. Every file, for files named.
    /// </param>
    protected sealed record HarnessProgram(
        IReadOnlyList<SyntaxTree> Trees,
        string Directory,
        string? Cache,
        IReadOnlyList<string> Link,
        string LinkInputs,
        string TargetDirectory,
        IReadOnlySet<string> Own);

    /// <summary>
    ///     What to build: the files named on the command line or, with none,
    ///     the package in this directory or the nearest one above it (or
    ///     '-p''s) — its library with its <c>tests/</c> and <c>benches/</c>
    ///     files, and its dependencies'. Null, having said why, when there is
    ///     nothing to build, or this is the root of a workspace of several
    ///     packages and none was named.
    /// </summary>
    protected static HarnessProgram? Program(Options options) {
        if (options.Files.Count > 0) {
            return Program(options, null);
        }

        try {
            var workspace = Workspace.Load(Directory.GetCurrentDirectory());
            var members = PackageBuilder.Selected(workspace, options.Package);
            return members.Count == 1 ? Program(options, members[0]) : throw new PackageException(SeveralMembers(workspace));
        } catch (Exception e) when (PackageCommand.IsPackageError(e)) {
            PackageCommand.Report(e);
            return null;
        }
    }

    /// <summary>The same, for the files named (<paramref name="member" /> null) or one package.</summary>
    /// <remarks>
    ///     A package's harness is kept in <c>target/harness/</c> (<see cref="Build" />); files named on the command line have no cache.
    ///     <c>TargetDirectory</c> is the workspace's <c>target/</c>, or one beside the files.
    /// </remarks>
    static HarnessProgram? Program(Options options, LocalPackage? member) {
        if (member is null) {
            foreach (var file in options.Files.Where(static f => !File.Exists(f))) {
                Console.Error.WriteLine($"sable: no such file '{file}'");
                return null;
            }

            var parseOptions = options.Target is { } target ? Pipeline.ParseOptionsFor(options.Optimise, target) : Pipeline.ParseOptionsFor(options.Optimise);
            var directory = Path.GetDirectoryName(Path.GetFullPath(options.Files[0]))!;
            // Each file by its name, from the first one's directory: those
            // under it or beside it are told apart.
            List<SyntaxTree> named = [..options.Files.Select(f => SyntaxTree.Parse(new SourceText(File.ReadAllText(f), Path.GetRelativePath(directory, Path.GetFullPath(f)).Replace('\\', '/')) { Directory = BuildCommand.DirectoryOf(f) }, parseOptions))];
            return new(named, directory, null, [], "", Path.Combine(directory, "target"), named.Select(static t => t.Text.FileName).ToHashSet(StringComparer.Ordinal));
        }

        try {
            var workspace = Workspace.Load(member.Directory);
            var environment = PackageEnvironment.FromProcess();
            var graph = PackageBuilder.Resolve(workspace, environment, new BuildRequest(Package: member.Name));
            // The tests' generators too: those of the dev-dependencies (docs/08 §8.2).
            var generated = PackageGenerators.Run(graph, member.Name, dev: true, options.Optimise);
            foreach (var message in generated.Warnings.Concat(generated.Errors)) {
                Console.Error.WriteLine(message);
                Console.Error.WriteLine();
            }

            if (generated.Errors.Count > 0) {
                Console.Error.WriteLine($"error: could not compile {member.Name}");
                return null;
            }

            var trees = PackageBuilder.TestProgram(graph, member.Name, options.Optimise, generated);
            if (trees.Count == 0) {
                Console.Error.WriteLine($"sable: package '{member.Name}' has no source files");
                return null;
            }

            // Its own files are parsed as its package's; a dependency's, as
            // that one's — a path dependency in the workspace, a git one.
            var own = trees.Where(t => t.Options.Package == member.Name).Select(static t => t.Text.FileName).ToHashSet(StringComparer.Ordinal);
            // What the package's build scripts found for the link: the harness links it too.
            return new(trees, workspace.Root, Path.Combine(workspace.TargetDirectory, "harness", ResultCache.FileName(member.Name)),
                graph.LinkArguments(member.Name), graph.LinkInputs(member.Name), workspace.TargetDirectory, own);
        } catch (Exception e) when (PackageCommand.IsPackageError(e)) {
            PackageCommand.Report(e);
            return null;
        }
    }

    /// <summary>
    ///     The executables of the package in this directory, built as
    ///     <c>sable build</c> builds them (incrementally, into
    ///     <c>target/&lt;profile&gt;/</c>): none for a package without one,
    ///     and null, having said why, when one does not build.
    /// </summary>
    static IReadOnlyList<BuiltBinary>? PackageExecutables(LocalPackage member, bool optimise) {
        try {
            if (member.Bins.Count == 0) {
                return [];
            }

            var workspace = Workspace.Load(member.Directory);
            var request = new BuildRequest(Profile: optimise ? "release" : "dev", Package: member.Name) { BinariesOnly = true };
            return PackageBuilder.Build(workspace, PackageEnvironment.FromProcess(), request);
        } catch (Exception e) when (PackageCommand.IsPackageError(e)) {
            PackageCommand.Report(e);
            return null;
        }
    }

    /// <summary>Builds the harness; null when built, else the exit code to fail with.</summary>
    /// <param name="cache">
    ///     Where the harness built last is kept, with the key of what it was
    ///     built from: run again on unchanged sources with the same options,
    ///     it is copied from there rather than compiled again. (Not with
    ///     debug information, which names the executable's own path.)
    /// </param>
    /// <param name="link">More for the link, from build scripts; <paramref name="linkInputs" /> hashes what it brings in.</param>
    /// <param name="own">The files that are the program's own (<see cref="HarnessProgram.Own" />); every file when null.</param>
    protected int? Build(IReadOnlyList<SyntaxTree> trees, string directory, Options options, string executable, string? cache = null,
        IReadOnlyList<string>? link = null, string linkInputs = "", IReadOnlySet<string>? own = null) {
        link ??= [];
        string? kept = null, record = null, key = null;

        // A build measured for coverage is not kept: its counters are this build's.
        if (cache is not null && !options.Debug && !options.VectorizeReport && !MeasureCoverage && KeepsHarness) {
            kept = Path.Combine(cache, Name);
            record = kept + ".json";
            key = ResultCache.Key(trees, $"{Name}|{Kind}|doc={options.DocExamples}|opt={options.Optimise}{options.OptLevel}|exclusivity={options.Exclusivity}|link={string.Join(' ', link)}|{linkInputs}");
            if (File.Exists(kept) && ResultCache.Read(record, key) is { } hit) {
                foreach (var warning in hit.Warnings) {
                    Console.Error.WriteLine(warning);
                    Console.Error.WriteLine();
                }

                File.Copy(kept, executable, overwrite: true);
                return null;
            }
        }

        var result = TestHarness.Compile(
            trees,
            Kind,
            out _,
            options.DocExamples,
            options.Debug || options.VectorizeReport ? directory : null,
            options.Exclusivity ?? (options.Debug || !options.Optimise),
            // What the compiler wrote ('<...>') is no one's to measure.
            MeasureCoverage && CoveredLibrary is null ? file => !file.StartsWith('<') && (own?.Contains(file) ?? true) : null,
            MeasureCoverage ? CoveredLibrary : null,
            options.OptLevel,
            !KeepsHarness,
            options.Target,
            own is null ? null : own.Contains
        );
        Built = result;
        Native = options.Native;
        CoverageCounters = result.Coverage;
        foreach (var warning in result.Warnings) {
            Console.Error.WriteLine(warning);
            Console.Error.WriteLine();
        }

        if (!result.Succeeded) {
            foreach (var error in result.Errors) {
                Console.Error.WriteLine(error);
                Console.Error.WriteLine();
            }

            DiagnosticDocs.WriteHint(Console.Error, result.Errors);
            return 1;
        }

        if (!NativeBuild.IsAvailable()) {
            Console.Error.WriteLine($"sable: {NativeBuild.MissingCompilerMessage}");
            return 1;
        }

        if (options.VectorizeReport) {
            var remarks = NativeBuild.Remarks(result.LlvmIr!, options.Native with { DebugInfo = false }, VectorizationReport.Flags);
            if (!remarks.Succeeded) {
                Console.Error.WriteLine("internal error: the native build failed:");
                Console.Error.Write(remarks.Output);
                return 1;
            }

            Console.Write(VectorizationReport.Format(VectorizationReport.Parse(remarks.Output)));
            return 0;
        }

        var build = NativeBuild.Build(result.LlvmIr!, executable, options.Native with { LinkArguments = link });
        if (!build.Succeeded) {
            Console.Error.WriteLine(build.Setup ? $"sable: {build.Output}" : "internal error: the native build failed:");
            if (!build.Setup) {
                Console.Error.Write(build.Output);
            }

            return 1;
        }

        if (kept is not null) {
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
                File.Copy(executable, kept, overwrite: true);
                ResultCache.Write(record!, key!, [], result.Warnings);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // A cache that cannot be written is only slower next time.
            }
        }

        return null;
    }

    /// <summary>Runs the built harness with the arguments meant for it; returns its exit code.</summary>
    protected virtual int Execute(string executable, IReadOnlyList<string> arguments) => Execute(executable, arguments, null);

    /// <param name="environment">Variables set for the harness's process only: this process's own are shared by every command it runs.</param>
    protected static int Execute(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment) {
        var start = new ProcessStartInfo(executable);
        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        process.WaitForExit();
        return process.ExitCode;
    }
}
