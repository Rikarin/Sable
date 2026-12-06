using System.Diagnostics;
using System.Globalization;
using Sable.Driver.Packages;
using Sable.SIL;
using Sable.Symbols;

namespace Sable.Driver.Commands;

/// <summary>
///     <c>sable test</c>: build the <c>@test</c> functions into a harness and
///     run them, each in a process of its own; exits 0 when all pass.
/// </summary>
public sealed partial class TestCommand : HarnessCommand {
    public override string Name => "test";
    public override string Summary => "run the @test functions (and, with --doc, the doc examples)";

    public override string Usage => """
        usage: sable test [<file.sb>|<directory>...] [filter...] [--filter <expression>] [--doc] [--bless] [--list] [--exact] [--show-output] [--release] [-g] [--deny-warnings] [-- <harness options>]
               sable test --affected <base> [--list [--json]] [--doc] [-p <package>] [filter...] [options]

        Without a file, tests the package in this directory or the nearest above it: its
        library with the files under tests/, and its dependencies. Its executables are built
        first, as 'sable build' builds them (with --release, the release profile's), for a test
        to run: TestContext.executable("name") is the path of one. At the root of a workspace,
        tests every member in turn, and says at the end how each did. A directory stands for
        every .sb file under it, built as one program.

          -p, --package <n>  test this workspace member only
          --affected <base>  run only the tests a change since the merge base of HEAD and <base> can
                             reach (docs/05 §5.2.17): the test modules, programs ([tests] programs) and,
                             with --doc, doc examples of the units changed and of those depending on them;
                             with --list, say which and why instead, and with --list --json, as JSON

          filter             run the tests whose names (Module.function) contain it; a case of a
                             @test(arguments:) test is named Module.function(arguments)
          --filter <expr>    run the tests it selects: 'tag:fast & !name:*Slow*', 'file:Parser | parse' —
                             tag:, name: and file: terms, with & | ! ( ) between them, '*' for any text
          --doc              also run the ```sable examples in doc comments, as tests: the package's
                             own, not its dependencies' (which testing each of them runs)
          --bless            write the snapshots the tests compare with (as SABLE_UPDATE_SNAPSHOTS=1 does),
                             and each generator snapshot case's expected/ (docs/08 §8.8), from what they are now
          --list             list the tests instead of running them
          --exact            a filter is a whole name, not part of one
          --show-output      show what passing tests print, too
          --release          build optimised (tests build without the optimiser by default)
          -g                 build with debug information
          --deny-warnings    run nothing, and fail, if building the tests reported any warning: the
                             compiler's, a manifest's, a generator's (the lints are 'sable check''s)
          --exclusivity=...  keep or drop the dynamic exclusivity checks (kept by default)
          --explicit         run the tests marked explicit too (a test named with --exact is run anyway)
          -j, --jobs <n>     run n tests at once (default: one per processor); --max-parallel is the same
          --timeout <secs>   stop a test that runs longer, and fail it (default: none; one running
                             over 60 s is said to be); a test's own @test(timeout:) wins
          --seed <n>         make the property tests' cases from this seed, as a failure's report gives it,
                             or from one chosen, with 'random' (default: the same each run)
          --cases-scale <f>  multiply every property test's cases by f, rounded up, as a nightly run does
                             (default: SABLE_TEST_CASES_SCALE, else 1); shown beside the seed
          --junit <path>     write the results there too, as JUnit's XML
          --trx <path>       write the results there too, as Visual Studio's TRX
          --json <path>      write the results there too, a JSON object a line; with '-', print the run
                             so as it goes, in place of its text (and with --list, the tests)
          --attachments <d>  keep the files tests attach in d (default: target/test-attachments)
          --in-process       run the tests one after another in one process, the first failure ending it
          --harness-out <p>  build the harness to p, with '-g' to debug it ('<p> --run-test <name>'), and run nothing
          --target <triple>  build the files' harness for a phone and run it there: arm64-apple-ios-simulator
                             on a booted simulator, in one process (as --in-process), aarch64- or x86_64-linux-android
                             on the device or emulator adb lists; or for WASI (wasm32-wasi,
                             wasm32-wasip1-threads, wasm32-wasip2), run by wasmtime in one process; or
                             for the browser (wasm32-browser), run by Node in a page's stead, in one process
          --vectorize-report say, for each loop of the optimised harness (the library's too), whether LLVM
                             vectorised it, and if not, why not, as 'sable build --vectorize-report' does; run nothing
          --coverage         count the lines and branches of the package's code the tests run: a
                             summary per file, and target/coverage/lcov.info for a coverage viewer
          --cover <module>   count coverage in a standard library module instead (implies --coverage):
                             a name (Sable.Collections), its directory (lib/Sable.Collections) or one
                             file of it (lib/Sable.Collections/Stack.sb); may be given more than once
          --lcov <path>      write the LCOV file there instead
          --cobertura <path> write Cobertura's XML there too
        """;

    public override bool TakesDenyWarnings => true;

    int _jobs;
    TimeSpan? _timeout;
    bool _coverage;
    List<string> _covered = [];
    string? _lcov;
    string? _cobertura;
    string? _attachments;
    bool _events;
    List<TestReport> _reports = [];

    // A run of every member of a workspace: what each one's tests came to,
    // and the whole's, for the reports and the coverage written once at the end.
    List<(LocalPackage Member, IReadOnlyList<TestRunner.Outcome>? Outcomes)>? _members;
    DateTimeOffset _begun;
    long _started;
    SortedDictionary<string, SortedDictionary<int, long>> _lines = new(StringComparer.Ordinal);
    SortedDictionary<string, IReadOnlyList<CoverageBranch>> _branches = new(StringComparer.Ordinal);

    protected override bool MeasureCoverage => _coverage;

    protected override Func<string, bool>? CoveredLibrary =>
        _covered.Count == 0 ? null : file => _covered.Any(c => file == c || (c.EndsWith('/') && file.StartsWith(c, StringComparison.Ordinal)));

    public override int Run(IReadOnlyList<string> arguments) {
        // The runner's own options; the rest are the harness's and the build's.
        _jobs = Environment.ProcessorCount;
        _timeout = null;
        _coverage = false;
        _covered = [];
        _lcov = null;
        _cobertura = null;
        _attachments = null;
        _events = false;
        _reports = [];
        _members = null;
        _lines = new(StringComparer.Ordinal);
        _branches = new(StringComparer.Ordinal);
        arguments = AffectedListing(arguments);
        var rest = new List<string>();
        for (var i = 0; i < arguments.Count; i++) {
            switch (arguments[i]) {
                case "-j" or "--jobs" or "--max-parallel" when i + 1 < arguments.Count && int.TryParse(arguments[i + 1], CultureInfo.InvariantCulture, out var jobs) && jobs > 0:
                    _jobs = jobs;
                    i++;
                    break;
                case "--timeout" when i + 1 < arguments.Count && double.TryParse(arguments[i + 1], CultureInfo.InvariantCulture, out var seconds) && seconds > 0:
                    _timeout = TimeSpan.FromSeconds(seconds);
                    i++;
                    break;
                case "--coverage":
                    _coverage = true;
                    break;
                case "--cover" when i + 1 < arguments.Count:
                    if (LibraryFiles(arguments[++i]) is not { } covered) {
                        return 2;
                    }

                    _covered.Add(covered);
                    _coverage = true;
                    break;
                case "--lcov" when i + 1 < arguments.Count:
                    _lcov = Path.GetFullPath(arguments[++i]);
                    break;
                case "--cobertura" when i + 1 < arguments.Count:
                    _cobertura = Path.GetFullPath(arguments[++i]);
                    _coverage = true;
                    break;
                case "--attachments" when i + 1 < arguments.Count:
                    _attachments = Path.GetFullPath(arguments[++i]);
                    break;
                case "--json" when i + 1 < arguments.Count:
                    if (arguments[++i] == "-") {
                        _events = true;
                    } else {
                        _reports.Add(new(TestReportFormat.Json, Path.GetFullPath(arguments[i])));
                    }

                    break;
                case "--junit" when i + 1 < arguments.Count:
                    _reports.Add(new(TestReportFormat.Junit, Path.GetFullPath(arguments[++i])));
                    break;
                case "--trx" when i + 1 < arguments.Count:
                    _reports.Add(new(TestReportFormat.Trx, Path.GetFullPath(arguments[++i])));
                    break;
                case "-j" or "--jobs" or "--max-parallel" or "--timeout" or "--cover" or "--lcov" or "--cobertura" or "--attachments" or "--junit" or "--trx" or "--json":
                    return BadUsage();
                case "--":
                    rest.AddRange(arguments.Skip(i));
                    i = arguments.Count;
                    break;
                default:
                    rest.Add(arguments[i]);
                    break;
            }
        }

        // '--affected' before any '--' (after it, the harness's own).
        var affected = rest.IndexOf("--affected");
        return affected >= 0 && (rest.IndexOf("--") is var end && (end < 0 || affected < end)) ? Affected(rest) : base.Run(rest);
    }

    /// <summary>
    ///     What '--cover' names, as the prefix of the names the library's
    ///     files are embedded with: <c>lib/Sable.Collections/</c> for the
    ///     module (by name or directory), or one file's whole name. Null,
    ///     having said why, when it names no module of the library.
    /// </summary>
    static string? LibraryFiles(string named) {
        var path = named.Replace('\\', '/').TrimEnd('/');
        // A path is taken from its 'lib' directory on: lib/Sable.Collections,
        // ./lib/Sable.Collections/Stack.sb, /checkout/lib/Sable.Collections.
        var within = path.StartsWith("lib/", StringComparison.Ordinal) ? path["lib/".Length..]
            : path.LastIndexOf("/lib/", StringComparison.Ordinal) is var at and >= 0 ? path[(at + "/lib/".Length)..]
            : path;
        var parts = within.Split('/');
        var module = parts[0];
        if ((module != Library.Core && !Library.ModuleNames.Contains(module)) || parts.Length > 2 || (parts.Length == 2 && !parts[1].EndsWith(".sb", StringComparison.Ordinal))) {
            Console.Error.WriteLine($"sable: --cover: '{named}' is not a module of the standard library, or a file of one");
            return null;
        }

        return parts.Length == 2 ? $"lib/{module}/{parts[1]}" : $"lib/{module}/";
    }

    /// <summary>
    ///     Runs the tests several at once, each in a process of its own and
    ///     within the time limit (<see cref="TestRunner" />); a listing, or a
    ///     run in one process, is the harness's own.
    /// </summary>
    protected override int Execute(string executable, IReadOnlyList<string> arguments) {
        // Where a snapshot's file is: beside the test's, whose name is from there.
        var environment = new Dictionary<string, string> {
            ["SABLE_TEST_ROOT"] = ProgramDirectory,
            ["SABLE_TEST_ATTACHMENTS"] = _attachments ?? Path.Combine(ProgramDirectory, "target", "test-attachments"),
        };
        if (Bless) {
            environment["SABLE_UPDATE_SNAPSHOTS"] = "1";
        }

        // The package's executables, a line each, 'name=path', for TestContext.executable.
        if (Executables.Count > 0) {
            environment["SABLE_TEST_EXECUTABLES"] = string.Join('\n', Executables.Select(static e => $"{e.Name}={Path.GetFullPath(e.Path)}"));
        }

        // What 'sable fuzz' kept is run once each, as tests of its targets' names.
        var replays = FuzzReplays.List(ProgramDirectory, TargetDirectory);
        if (replays is null) {
            return ExecuteIn(environment, executable, arguments);
        }

        try {
            environment[FuzzReplays.Variable] = replays;
            return ExecuteIn(environment, executable, arguments);
        } finally {
            Directory.Delete(replays, true);
        }
    }

    int ExecuteIn(Dictionary<string, string> environment, string executable, IReadOnlyList<string> arguments) {
        if (CoverageCounters is not { } counters) {
            return Run(executable, arguments, environment);
        }

        // Each test process appends its counts to one file, which is then
        // read. The file is named to those processes alone, not set in this
        // process's environment, which every command running here shares.
        var counts = Path.Combine(Path.GetTempPath(), $"sable-coverage-{Guid.NewGuid():N}.txt");
        try {
            environment["SABLE_COVERAGE"] = counts;
            var code = Run(executable, arguments, environment);
            if (!arguments.Contains("--list")) {
                Report(counters, Coverage.ReadCounts(counts));
            }

            return code;
        } finally {
            File.Delete(counts);
        }
    }

    int Run(string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment = null) =>
        TestRunner.Handles(arguments)
            ? TestRunner.Run(executable, arguments, new TestRunner.Settings(_jobs, _timeout) {
                Environment = environment,
                // A workspace's run writes its reports once, of every member's tests.
                Reports = _members is null ? _reports : [],
                Events = _events,
                Ended = _members is null ? null : outcomes => _members[^1] = (_members[^1].Member, outcomes),
            }, Console.Out, Console.Error)
            : _events && arguments.Contains("--list") ? TestRunner.List(executable, arguments, Console.Out, Console.Error)
            : Execute(executable, arguments, environment);

    /// <summary>What is said besides the tests' results: on standard error when they are printed as JSON, which holds nothing else.</summary>
    TextWriter Said => _events ? Console.Error : Console.Out;

    protected override void StartingMember(LocalPackage member) {
        if (_members is null) {
            _members = [];
            _begun = DateTimeOffset.Now;
            _started = Stopwatch.GetTimestamp();
        }

        _members.Add((member, null));
        Said.WriteLine($"{(_members.Count > 1 ? Environment.NewLine : "")}{member.Name} ({Path.GetRelativePath(Directory.GetCurrentDirectory(), member.Directory).Replace('\\', '/')}):");
    }

    /// <summary>
    ///     A line for each member, what its tests came to, then the reports
    ///     and the coverage of the whole.
    /// </summary>
    protected override int FinishedMembers(IReadOnlyList<(LocalPackage Member, int? Code)> ran) {
        var members = _members!;
        var outcomes = members.SelectMany(static m => m.Outcomes ?? []).ToList();
        foreach (var report in _reports) {
            report.Write(outcomes, _begun, Stopwatch.GetElapsedTime(_started));
        }

        Said.WriteLine();
        Said.WriteLine($"workspace: {ran.Count(static r => r.Code is not null)} of {ran.Count} members tested");
        foreach (var ((member, code), (_, tests)) in ran.Zip(members)) {
            // One whose harness did not build, or was not run by the runner
            // (a listing), has no tests' outcomes to count.
            var failed = tests?.Count(static o => TestRunner.Verdict(o) is not null) ?? 0;
            var skipped = tests?.Count(static o => o.Skipped is not null) ?? 0;
            var said = code is null ? "nothing to test"
                : tests is not null ? $"{(failed == 0 ? "ok" : "FAILED")}. {tests.Count - failed - skipped} passed; {failed} failed{(skipped == 0 ? "" : $"; {skipped} skipped")}"
                : code == 0 ? "ok" : $"FAILED (exit code {code})";
            Said.WriteLine($"  {member.Name}: {said}");
        }

        if (MeasureCoverage && _lines.Count > 0) {
            Summarise(_lines, _branches, WriteCoverage(_lines, _branches), eachFile: false);
        }

        return base.FinishedMembers(ran);
    }

    /// <summary>
    ///     The lines and branches of each measured file the tests ran: the
    ///     share of each, the lines that never ran, the decisions some of
    ///     whose outcomes never happened, and an LCOV file of the whole for
    ///     a coverage viewer.
    /// </summary>
    void Report(CoverageMap counters, IReadOnlyDictionary<int, long> counts) {
        var files = counters.Lines(counts);
        var branches = counters.Branches(counts);
        if (_members is null) {
            Summarise(files, branches, WriteCoverage(files, branches), eachFile: true);
            return;
        }

        // A member's own files: no two members' are the same.
        foreach (var (file, lines) in files) {
            _lines[file] = lines;
        }

        foreach (var (file, decisions) in branches) {
            _branches[file] = decisions;
        }

        Summarise(files, branches, null, eachFile: true);
    }

    /// <summary>Writes the LCOV file, and Cobertura's if asked; returns the LCOV file's path.</summary>
    string WriteCoverage(SortedDictionary<string, SortedDictionary<int, long>> files, SortedDictionary<string, IReadOnlyList<CoverageBranch>> branches) {
        var lcov = _lcov ?? Path.Combine(ProgramDirectory, "target", "coverage", "lcov.info");
        Directory.CreateDirectory(Path.GetDirectoryName(lcov)!);
        File.WriteAllText(lcov, Coverage.Lcov(files, branches));
        if (_cobertura is { } cobertura) {
            Directory.CreateDirectory(Path.GetDirectoryName(cobertura)!);
            using var xml = File.Create(cobertura);
            CoberturaReport.Write(xml, ProgramDirectory, files, branches);
        }

        return lcov;
    }

    /// <summary>The share of lines and branches run, the whole's and (with <paramref name="eachFile" />) each file's; and where the LCOV file is, if written.</summary>
    void Summarise(SortedDictionary<string, SortedDictionary<int, long>> files, SortedDictionary<string, IReadOnlyList<CoverageBranch>> branches, string? lcov, bool eachFile) {
        var summary = Said;

        var total = files.Values.Sum(static f => f.Count);
        var hit = files.Values.Sum(static f => f.Values.Count(static c => c > 0));
        var outcomes = branches.Values.Sum(static f => f.Sum(static d => d.Outcomes.Count));
        var happened = branches.Values.Sum(static f => f.Sum(static d => d.Outcomes.Count(static o => o.Count > 0)));
        summary.WriteLine();
        summary.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"coverage: {Percent(hit, total)} of lines ({hit} of {total}), {Percent(happened, outcomes)} of branches ({happened} of {outcomes}){(lcov is null ? "" : $"; {Path.GetRelativePath(Directory.GetCurrentDirectory(), lcov)}")}"));
        foreach (var (file, lines) in eachFile ? files : []) {
            var ran = lines.Values.Count(static c => c > 0);
            var missed = Ranges([..lines.Where(static l => l.Value == 0).Select(static l => l.Key)]);
            var decisions = branches.GetValueOrDefault(file) ?? [];
            var fileOutcomes = decisions.Sum(static d => d.Outcomes.Count);
            var fileHappened = decisions.Sum(static d => d.Outcomes.Count(static o => o.Count > 0));
            var name = Path.IsPathRooted(file) ? Path.GetRelativePath(ProgramDirectory, file) : file;
            summary.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  {name}: {Percent(ran, lines.Count)} ({ran} of {lines.Count}){(missed.Length > 0 ? $", not run: {missed}" : "")}; branches {Percent(fileHappened, fileOutcomes)} ({fileHappened} of {fileOutcomes})"));

            // A decision made but not every way: the line ran, yet some of
            // it did not. One never made is on a line not run, said above.
            foreach (var decision in decisions.Where(static d => d.Reached && d.Missed.Any())) {
                summary.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"    {decision.Line}:{decision.Column} '{decision.Kind}' never: {string.Join(", ", decision.Missed)}"));
            }
        }
    }

    static string Percent(int part, int whole) =>
        whole == 0 ? "100%" : (100.0 * part / whole).ToString("0.#", CultureInfo.InvariantCulture) + "%";

    /// <summary>Line numbers as runs: <c>3, 7-9, 12</c>.</summary>
    static string Ranges(IReadOnlyList<int> lines) {
        var parts = new List<string>();
        for (var i = 0; i < lines.Count; i++) {
            var start = lines[i];
            while (i + 1 < lines.Count && lines[i + 1] == lines[i] + 1) {
                i++;
            }

            parts.Add(start == lines[i] ? start.ToString(CultureInfo.InvariantCulture) : string.Create(CultureInfo.InvariantCulture, $"{start}-{lines[i]}"));
        }

        return string.Join(", ", parts);
    }

    protected override TestKind Kind => TestKind.Test;
    protected override bool BuildsExecutables => true;
    protected override bool OptimiseByDefault => false;

    protected override IReadOnlyDictionary<string, bool> HarnessOptions { get; } = new Dictionary<string, bool>(StringComparer.Ordinal) {
        ["--list"] = false,
        ["--exact"] = false,
        ["--show-output"] = false,
        ["--in-process"] = false,
        ["--explicit"] = false,
        ["--filter"] = true,
        ["--seed"] = true,
        ["--cases-scale"] = true,
    };
}
