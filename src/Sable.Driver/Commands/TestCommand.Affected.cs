using System.Text.Json;
using Sable.Driver.Build;
using Sable.Driver.Packages;

namespace Sable.Driver.Commands;

/// <summary><c>sable test --affected &lt;base&gt;</c>: the tests a change can reach (<see cref="AffectedTests" />), listed or run.</summary>
public sealed partial class TestCommand {
    // '--affected ... --list --json': the selection as JSON.
    bool _affectedJson;

    /// <summary>
    ///     The arguments with an <c>--affected</c> run's <c>--json</c> taken
    ///     out where it asks for the selection as JSON: bare, or <c>-</c>
    ///     beside <c>--list</c>. A <c>--json</c> with a path is the results'.
    /// </summary>
    IReadOnlyList<string> AffectedListing(IReadOnlyList<string> arguments) {
        _affectedJson = false;
        var end = arguments.ToList().IndexOf("--") is var dashes and >= 0 ? dashes : arguments.Count;
        var own = arguments.Take(end).ToList();
        if (!own.Contains("--affected") || !own.Contains("--list")) {
            return arguments;
        }

        var kept = new List<string>();
        for (var i = 0; i < own.Count; i++) {
            if (own[i] == "--json" && (i + 1 == own.Count || own[i + 1] == "-" || own[i + 1].StartsWith('-'))) {
                _affectedJson = true;
                if (i + 1 < own.Count && own[i + 1] == "-") {
                    i++;
                }

                continue;
            }

            kept.Add(own[i]);
        }

        return [..kept, ..arguments.Skip(end)];
    }

    /// <summary>What one run of the selection builds: a package's harness, filtered, or a directory of files.</summary>
    internal sealed record AffectedRun(string Label, IReadOnlyList<string> Arguments);

    /// <summary>
    ///     The longest file filter a harness is given: Windows starts no
    ///     process whose command line is past 32,767 characters, and the
    ///     harness's path, the user's filter and options share it.
    /// </summary>
    internal const int AffectedFilterBudget = 8192;

    int Affected(IReadOnlyList<string> arguments) {
        string? since = null;
        string? package = null;
        string? filter = null;
        var list = false;
        var doc = false;
        var passed = new List<string>();
        for (var i = 0; i < arguments.Count; i++) {
            switch (arguments[i]) {
                case "--":
                    passed.AddRange(arguments.Skip(i));
                    i = arguments.Count;
                    break;
                case "--affected" or "-p" or "--package" or "--filter" when i + 1 >= arguments.Count:
                    return BadUsage();
                case "--affected": since = arguments[++i]; break;
                case "-p" or "--package": package = arguments[++i]; break;
                case "--filter": filter = arguments[++i]; break;
                case "--list": list = true; break;
                case "--doc": doc = true; break;
                case var named when named.EndsWith(".sb", StringComparison.Ordinal) || Directory.Exists(named):
                    Console.Error.WriteLine($"sable: --affected selects from the package's tests, not from files named ('{named}')");
                    return 2;
                case var other:
                    passed.Add(other);
                    // An option's value goes with it.
                    if (HarnessOptions.TryGetValue(other, out var takesValue) && takesValue && i + 1 < arguments.Count) {
                        passed.Add(arguments[++i]);
                    }

                    break;
            }
        }

        if (_affectedJson && !list) {
            return BadUsage();
        }

        AffectedSelection selection;
        AffectedSelection every;
        IReadOnlyList<LocalPackage> members;
        IReadOnlyList<AffectedChange> changes;
        string root;
        try {
            var workspace = Workspace.Load(Directory.GetCurrentDirectory());
            members = PackageBuilder.Selected(workspace, package);
            if (AffectedScopes.Root(workspace.Root) is not { } found) {
                Console.Error.WriteLine($"sable: --affected compares with git, and {workspace.Root} is not in a git repository");
                return 1;
            }

            root = found;
            changes = AffectedScopes.Changes(root, since!, out var problem) ?? [];
            // Every member is in the graph, for one to reach another's tests;
            // the members tested are those selected.
            var scope = AffectedScopes.Of(root, workspace.Root, workspace.Members);
            selection = AffectedTests.Select(scope, changes, problem is null ? null : $"{problem}; every test is selected");
            every = selection.Everything is null ? AffectedTests.Select(scope, [], "every test") : selection;
        } catch (Exception e) when (PackageCommand.IsPackageError(e)) {
            PackageCommand.Report(e);
            return 1;
        }

        var names = members.Select(static m => m.Name).ToHashSet(StringComparer.Ordinal);
        var tests = selection.Tests(doc).Where(e => names.Contains(e.Unit.Package)).ToList();
        if (list) {
            if (_affectedJson) {
                WriteAffectedJson(since!, changes, selection, tests, doc);
            } else {
                WriteAffected(since!, changes, selection, tests, doc);
            }

            return 0;
        }

        var runs = AffectedRuns(root, members, [..every.Tests(doc)], tests, doc, filter, passed);
        WriteAffected(since!, changes, selection, tests, doc, briefly: true);
        if (runs.Count == 0) {
            return 0;
        }

        if (runs.Count > 1 && _reports.Count > 0) {
            Console.Error.WriteLine("sable: --affected runs several harnesses here, and --junit, --trx and --json <path> write one run's results: name a package with -p, or list the selection with --list");
            return 2;
        }

        var code = 0;
        foreach (var run in runs) {
            Said.WriteLine();
            Said.WriteLine($"{run.Label}:");
            code = Math.Max(code, base.Run(run.Arguments));
        }

        return code;
    }

    /// <summary>
    ///     The runs that test the selection: each member's harness, filtered
    ///     to the files of its selected units; each program's directory; each
    ///     module of a package of many, by its directory. A harness whose
    ///     units are all selected runs with no file filter. Otherwise the
    ///     filter names the selected files or, where shorter, excludes those
    ///     not selected; where even that is past <paramref name="budget" />
    ///     characters, the harness runs every test: more than was selected,
    ///     never fewer, and a command line Windows starts.
    /// </summary>
    /// <param name="all">Every test unit of the scope; <paramref name="tests" /> are those selected.</param>
    internal static List<AffectedRun> AffectedRuns(string root, IReadOnlyList<LocalPackage> members, IReadOnlyList<AffectedEntry> all, IReadOnlyList<AffectedEntry> tests, bool doc, string? filter, IReadOnlyList<string> passed, int budget = AffectedFilterBudget) {
        var runs = new List<AffectedRun>();
        IReadOnlyList<string> Filter(string? selected) =>
            (selected, filter) switch {
                (null, null) => [],
                (null, { } own) => ["--filter", own],
                ({ } chosen, null) => ["--filter", chosen],
                var (chosen, own) => ["--filter", $"({own}) & ({chosen})"],
            };

        foreach (var member in members) {
            var own = tests.Where(e => e.Unit.Package == member.Name).ToList();
            var selected = own.Where(static e => e.Unit.Directory is null).Select(static e => e.Unit).ToList();
            if (selected.Count > 0) {
                // A unit is known by its name within its package.
                var chosen = selected.Select(static u => u.Name).ToHashSet(StringComparer.Ordinal);
                var unselected = all.Where(e => e.Unit.Package == member.Name && e.Unit.Directory is null && !chosen.Contains(e.Unit.Name))
                    .Select(static e => e.Unit).ToList();
                // A test's file is named from the workspace's root, as the
                // harness's files are: matched whole, by a pattern.
                var workspaceRoot = AffectedScopes.Relative(root, Workspace.Load(member.Directory).Root);
                string Terms(IEnumerable<AffectedUnit> units) =>
                    string.Join(" | ", units.SelectMany(static u => u.Files).Select(f => $"file:\"{AffectedTests.Relative(workspaceRoot, f)}*\""));
                string? files = null;
                var label = $"{member.Name}: {selected.Count} selected";
                if (unselected.Count > 0) {
                    var named = Terms(selected);
                    var excluded = $"!({Terms(unselected)})";
                    files = excluded.Length < named.Length ? excluded : named;
                    if (files.Length > budget) {
                        files = null;
                        label += ", every test run: the filter would be too long for a command line";
                    }
                }

                runs.Add(new(label, [
                    ..doc ? ["--doc"] : Array.Empty<string>(), "-p", member.Name, ..Filter(files), ..passed,
                ]));
            }

            foreach (var entry in own.Where(static e => e.Unit.Directory is not null)) {
                var directory = Path.GetRelativePath(Directory.GetCurrentDirectory(), Path.Combine(root, entry.Unit.Directory!));
                var withDoc = entry.Unit.Kind == AffectedKind.Library && doc;
                runs.Add(new($"{entry.Unit.Name}{(withDoc ? " (with its doc examples)" : "")}", [
                    ..withDoc ? ["--doc"] : Array.Empty<string>(), directory, ..Filter(null), ..passed,
                ]));
            }
        }

        return runs;
    }

    static string Describe(AffectedEntry entry, bool doc) =>
        entry.Unit.Kind switch {
            AffectedKind.Program => "program",
            AffectedKind.Tests => "test module",
            _ when entry.Unit.HasTests && doc && entry.Unit.HasExamples => "tests, doc examples",
            _ when entry.Unit.HasTests => "tests",
            _ => "doc examples",
        };

    /// <summary>The selection, a line a test with the changed file that reached it, and what was not run or not mapped.</summary>
    void WriteAffected(string since, IReadOnlyList<AffectedChange> changes, AffectedSelection selection, IReadOnlyList<AffectedEntry> tests, bool doc, bool briefly = false) {
        var said = Said;
        said.WriteLine($"affected since {since}: {changes.Count} changed file{(changes.Count == 1 ? "" : "s")}, {tests.Count} test unit{(tests.Count == 1 ? "" : "s")} selected");
        if (selection.Everything is { } why) {
            said.WriteLine($"  every test: {why}");
        }

        if (tests.Count == 0) {
            said.WriteLine("  nothing to test: no test depends on what changed");
        }

        if (!briefly || selection.Everything is null) {
            var width = tests.Count == 0 ? 0 : tests.Max(static e => e.Unit.Name.Length);
            foreach (var entry in tests) {
                var on = entry.Platforms.Count == 0 ? "" : $" [{string.Join(", ", entry.Platforms)}]";
                said.WriteLine($"  {entry.Unit.Name.PadRight(width)}  {Describe(entry, doc)}{on}  <- {(selection.Everything is null ? entry.Reason : "every test")}");
            }
        }

        if (selection.Unmapped.Count > 0) {
            said.WriteLine("unmapped (declare them in [tests] inputs or data, or they reach no test):");
            foreach (var line in selection.Unmapped) {
                said.WriteLine($"  {line}");
            }
        }
    }

    /// <summary>
    ///     The selection as one JSON object, for CI to build its jobs from:
    ///     the tests, each with its kind, directory, package, the changed file
    ///     that reached it and the systems it is for; the systems the whole
    ///     needs; the changed files and those mapped to nothing.
    /// </summary>
    static void WriteAffectedJson(string since, IReadOnlyList<AffectedChange> changes, AffectedSelection selection, IReadOnlyList<AffectedEntry> tests, bool doc) {
        using var output = Console.OpenStandardOutput();
        using (var json = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
            json.WriteStartObject();
            json.WriteString("base", since);
            if (selection.Everything is { } why) {
                json.WriteString("everything", why);
            } else {
                json.WriteNull("everything");
            }

            json.WriteNumber("count", tests.Count);
            json.WriteStartArray("platforms");
            // None but those named, when every test is for some systems alone.
            if (tests.Count > 0 && tests.All(static e => e.Platforms.Count > 0)) {
                foreach (var platform in tests.SelectMany(static e => e.Platforms).Distinct().Order(StringComparer.Ordinal)) {
                    json.WriteStringValue(platform);
                }
            } else if (tests.Count > 0) {
                json.WriteStringValue("all");
            }

            json.WriteEndArray();
            json.WriteStartArray("tests");
            foreach (var entry in tests) {
                json.WriteStartObject();
                json.WriteString("name", entry.Unit.Name);
                json.WriteString("package", entry.Unit.Package);
                json.WriteString("kind", entry.Unit.Kind switch {
                    AffectedKind.Program => "program",
                    AffectedKind.Tests => "tests",
                    _ => "library",
                });
                if (entry.Unit.Directory is { } directory) {
                    json.WriteString("directory", directory);
                } else {
                    json.WriteNull("directory");
                }

                json.WriteBoolean("tests", entry.Unit.Kind != AffectedKind.Library || entry.Unit.HasTests);
                json.WriteBoolean("docExamples", doc && entry.Unit.Kind == AffectedKind.Library && entry.Unit.HasExamples);
                json.WriteString("reason", entry.Reason);
                json.WriteStartArray("platforms");
                foreach (var platform in entry.Platforms) {
                    json.WriteStringValue(platform);
                }

                json.WriteEndArray();
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteStartArray("changed");
            foreach (var change in changes) {
                json.WriteStringValue(change.Path);
            }

            json.WriteEndArray();
            json.WriteStartArray("unmapped");
            foreach (var line in selection.Unmapped) {
                json.WriteStringValue(line);
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        output.WriteByte((byte)'\n');
    }
}
