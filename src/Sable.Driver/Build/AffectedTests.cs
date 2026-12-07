using Sable.Driver.Packages;
using Sable.Syntax;

namespace Sable.Driver.Build;

/// <summary>What a unit of <see cref="AffectedTests" /> is.</summary>
public enum AffectedKind {
    /// <summary>A module of a package's library (or of the standard library, in its own repository).</summary>
    Library,

    /// <summary>A test module: the files under a package's <c>tests/</c> declaring one module, built into its harness.</summary>
    Tests,

    /// <summary>A test program of its own, a directory built and run apart (<c>[tests] programs</c>).</summary>
    Program,

    /// <summary>An executable of a package, which its tests may run.</summary>
    Executable,
}

/// <summary>Patterns (<see cref="FileGlob" />, which may start with <c>../</c>) relative to a directory, itself relative to the repository's root.</summary>
public sealed record PathPatterns(string Directory, IReadOnlyList<string> Patterns) {
    public static PathPatterns None { get; } = new("", []);

    /// <summary>Whether one of the patterns matches <paramref name="path" />, a file relative to the root with '/'.</summary>
    public bool Matches(string path) =>
        Patterns.Count > 0 && FileGlob.MatchesAny(Patterns, AffectedTests.Relative(Directory, path));
}

/// <summary>A unit <c>sable test --affected</c> selects or passes over.</summary>
/// <param name="Name">The module's name; a program's directory.</param>
/// <param name="Package">The package it is of.</param>
/// <param name="Files">Its source files, relative to the root with '/'.</param>
/// <param name="Directory">A directory every file under which is the unit's (a program's, a module's of a package of many), or null.</param>
/// <param name="Facts">What it declares, imports and names, from which its dependencies are found (<see cref="UnitGraph.Direct" />).</param>
/// <param name="HasTests">Whether it declares <c>@test</c> functions or <c>@suite</c>s.</param>
/// <param name="HasExamples">Whether its doc comments hold <c>```sable</c> examples, which <c>--doc</c> runs.</param>
/// <param name="Data">The files it reads as it runs (<c>[tests.data]</c>).</param>
public sealed record AffectedUnit(
    string Name,
    string Package,
    AffectedKind Kind,
    IReadOnlyList<string> Files,
    string? Directory,
    UnitFacts Facts,
    bool HasTests,
    bool HasExamples,
    PathPatterns Data);

/// <summary>What the selection is made from: every unit of the packages, and the files whose change selects all of them.</summary>
/// <param name="Inputs">Each package's global inputs: its manifest, the lock file, the toolchain's pin, and its <c>[tests] inputs</c>.</param>
/// <param name="Packages">Each package's directory, relative to the root: a changed file under one that maps to nothing is unmapped.</param>
public sealed record AffectedScope(IReadOnlyList<AffectedUnit> Units, IReadOnlyList<PathPatterns> Inputs, IReadOnlyList<string> Packages);

/// <summary>A file changed since the base, the systems it is built for (none: every one), and, for a source file now gone, the module it declared.</summary>
public sealed record AffectedChange(string Path, IReadOnlyList<string> Platforms, string? GoneModule = null, bool Gone = false) {
    public AffectedChange(string path) : this(path, []) {
    }
}

/// <summary>A unit selected, the first changed file (in order) that reached it, and the systems it is selected on (none: every one).</summary>
public sealed record AffectedEntry(AffectedUnit Unit, string Reason, IReadOnlyList<string> Platforms);

/// <summary>What a change selects.</summary>
/// <param name="Units">The units the change reaches, in the scope's order.</param>
/// <param name="Unmapped">The changed files under a package that map to no unit and no declared input, each with why.</param>
/// <param name="Everything">Why every unit is selected, when it is: a global input changed, there is no merge base.</param>
public sealed record AffectedSelection(IReadOnlyList<AffectedEntry> Units, IReadOnlyList<string> Unmapped, string? Everything) {
    /// <summary>The selected units that are tests to run: test modules and programs, and library modules declaring tests; with <paramref name="doc" />, those with doc examples too.</summary>
    public IEnumerable<AffectedEntry> Tests(bool doc) =>
        Units.Where(e => e.Unit.Kind is AffectedKind.Tests or AffectedKind.Program
            || (e.Unit.Kind == AffectedKind.Library && (e.Unit.HasTests || (doc && e.Unit.HasExamples))));
}

/// <summary>
///     <c>sable test --affected &lt;base&gt;</c> (docs/05 §5.2.17): the tests a
///     change since <c>base</c> can reach. The changed files map to units;
///     the units that depend on those, directly or through others, are
///     affected, by the whole of what they depend on, not its interface; and
///     the tests of the affected units are selected. A global input selects
///     every unit; a changed file under a package that maps to nothing is said
///     to be unmapped, never passed over in silence.
/// </summary>
public static class AffectedTests {
    /// <summary>The units <paramref name="changes" /> reach in <paramref name="scope" />; every unit, with <paramref name="everything" /> as why, when that is given.</summary>
    public static AffectedSelection Select(AffectedScope scope, IReadOnlyList<AffectedChange> changes, string? everything = null) {
        var units = scope.Units;
        if (everything is null) {
            foreach (var change in changes) {
                if (scope.Inputs.FirstOrDefault(i => i.Matches(change.Path)) is not null) {
                    everything = $"{change.Path} is an input of every test";
                    break;
                }
            }
        }

        if (everything is not null) {
            return new([..units.Select(u => new AffectedEntry(u, everything, []))], [], everything);
        }

        // Which units depend on which: a library module is seen by every
        // unit; a test module, by its package's others; a program's files,
        // by its own alone.
        var direct = UnitGraph.Direct([..units.Select(static u => u.Facts)], (unit, other) => Sees(units[unit], units[other]));
        var dependents = units.Select(static _ => new List<int>()).ToArray();
        for (var i = 0; i < units.Count; i++) {
            foreach (var dependency in direct[i]) {
                dependents[dependency].Add(i);
            }
        }

        var byFile = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < units.Count; i++) {
            foreach (var file in units[i].Files) {
                if (!byFile.TryGetValue(file, out var list)) {
                    byFile[file] = list = [];
                }

                list.Add(i);
            }
        }

        var reasons = new string?[units.Count];
        var platforms = new SortedSet<string>?[units.Count];
        var unmapped = new List<string>();
        foreach (var change in changes) {
            var touched = Touched(change, units, byFile, out var why);
            if (touched is null) {
                return Select(scope, changes, why);
            }

            if (touched.Count == 0) {
                if (why is not null) {
                    unmapped.Add(why);
                }

                continue;
            }

            // The units touched, and every unit depending on one of them.
            var seen = new HashSet<int>();
            var pending = new Queue<int>(touched);
            while (pending.TryDequeue(out var next)) {
                if (!seen.Add(next)) {
                    continue;
                }

                reasons[next] ??= change.Path;
                platforms[next] = (platforms[next], change.Platforms.Count) switch {
                    // Already on every system, or now so.
                    ({ Count: 0 }, _) => platforms[next],
                    (_, 0) => [],
                    (null, _) => [..change.Platforms],
                    var (some, _) => [..some, ..change.Platforms],
                };
                foreach (var dependent in dependents[next]) {
                    pending.Enqueue(dependent);
                }

                // An executable is what its package's tests may run.
                if (units[next].Kind == AffectedKind.Executable) {
                    for (var i = 0; i < units.Count; i++) {
                        if (units[i].Package == units[next].Package && units[i].Kind == AffectedKind.Tests) {
                            pending.Enqueue(i);
                        }
                    }
                }
            }
        }

        var selected = new List<AffectedEntry>();
        for (var i = 0; i < units.Count; i++) {
            if (reasons[i] is { } reason) {
                selected.Add(new(units[i], reason, [..platforms[i] ?? []]));
            }
        }

        return new(selected, unmapped, null);

        // The units a changed file belongs to; none, with why when it is
        // under a package, for a file nothing claims; null, with why, when
        // it could be any unit's.
        List<int>? Touched(AffectedChange change, IReadOnlyList<AffectedUnit> all, Dictionary<string, List<int>> files, out string? why) {
            var path = change.Path;
            why = null;
            var found = new HashSet<int>(files.GetValueOrDefault(path) ?? []);
            for (var i = 0; i < all.Count; i++) {
                if ((all[i].Directory is { } directory && Under(path, directory)) || all[i].Data.Matches(path)) {
                    found.Add(i);
                }
            }

            if (found.Count > 0) {
                return [..found.Order()];
            }

            var package = scope.Packages.Where(p => Under(path, p)).MaxBy(static p => p.Length);
            if (package is null) {
                return [];
            }

            // A deleted source file: what declares or uses its module is
            // touched; with its module not known, the units of the files
            // beside it.
            if (change.GoneModule is { } gone) {
                for (var i = 0; i < all.Count; i++) {
                    var facts = all[i].Facts;
                    if (facts.Modules.Contains(gone) || facts.Imports.Contains(gone)
                        || facts.References.Any(r => r == gone || r.StartsWith(gone + ".", StringComparison.Ordinal))) {
                        found.Add(i);
                    }
                }

                return [..found.Order()];
            }

            if (change.Gone && path.EndsWith(".sb", StringComparison.Ordinal)) {
                var beside = Parent(path);
                for (var i = 0; i < all.Count; i++) {
                    if (all[i].Files.Any(f => Parent(f) == beside)) {
                        found.Add(i);
                    }
                }

                if (found.Count > 0) {
                    return [..found.Order()];
                }

                why = $"{path} is gone, and no unit is left beside it to say what it was";
                return null;
            }

            // A file still there that no unit has (a bench, a script, a
            // document) is unmapped, a source file too.
            why = $"{path}: no unit has it, and no [tests] inputs or data name it";
            return [];
        }
    }

    static bool Sees(AffectedUnit unit, AffectedUnit other) =>
        other.Kind == AffectedKind.Library
        || (other.Kind == AffectedKind.Tests && unit.Kind == AffectedKind.Tests && other.Package == unit.Package)
        || (other.Kind == AffectedKind.Program && unit.Kind == AffectedKind.Program && other.Directory == unit.Directory);

    static bool Under(string path, string directory) =>
        directory.Length == 0 || path.StartsWith(directory + "/", StringComparison.Ordinal);

    static string Parent(string path) => path.LastIndexOf('/') is var slash and >= 0 ? path[..slash] : "";

    /// <summary><paramref name="path" /> relative to <paramref name="directory" />, both relative to the root, with '/': <c>../tests/lib/x.sb</c> from <c>lib</c>.</summary>
    public static string Relative(string directory, string path) {
        if (directory.Length == 0) {
            return path;
        }

        var from = directory.Split('/');
        var to = path.Split('/');
        var common = 0;
        while (common < from.Length && common < to.Length - 1 && from[common] == to[common]) {
            common++;
        }

        return string.Join('/', Enumerable.Repeat("..", from.Length - common).Concat(to.Skip(common)));
    }

    /// <summary>
    ///     A unit's facts and what it holds, from its files' text: the
    ///     modules declared and imported, the dotted names written (any of
    ///     which may start with a module's), and whether it declares tests
    ///     or has doc examples.
    /// </summary>
    public static (UnitFacts Facts, bool HasTests, bool HasExamples) Read(IEnumerable<SyntaxTree> trees, IEnumerable<string> modules) {
        var declared = new HashSet<string>(modules, StringComparer.Ordinal);
        var imports = new HashSet<string>(StringComparer.Ordinal);
        var aliased = new HashSet<string>(StringComparer.Ordinal);
        var references = new HashSet<string>(StringComparer.Ordinal);
        var tests = false;
        var examples = false;
        foreach (var tree in trees) {
            var (module, imported, aliases) = UnitFacts.Of(tree);
            if (module is not null) {
                declared.Add(module);
            }

            imports.UnionWith(imported);
            aliased.UnionWith(aliases);
            examples |= tree.Text.Text.Contains("```sable", StringComparison.Ordinal);
            var tokens = tree.Root.DescendantTokens().ToList();
            for (var i = 0; i < tokens.Count; i++) {
                if (tokens[i].Kind == SyntaxKind.AtToken && i + 1 < tokens.Count && tokens[i + 1].Text is "test" or "suite") {
                    tests = true;
                }

                // 'A.B.c': each name written with dots, whole.
                if (tokens[i].Kind != SyntaxKind.IdentifierToken || (i > 0 && tokens[i - 1].Kind == SyntaxKind.DotToken)) {
                    continue;
                }

                var name = tokens[i].Text;
                var j = i;
                while (j + 2 < tokens.Count && tokens[j + 1].Kind == SyntaxKind.DotToken && tokens[j + 2].Kind == SyntaxKind.IdentifierToken) {
                    name += "." + tokens[j + 2].Text;
                    j += 2;
                }

                if (j > i) {
                    references.Add(name);
                }
            }
        }

        return (new UnitFacts(declared, imports, references, aliased), tests, examples);
    }

    /// <summary>
    ///     The systems a file is built for, when the whole of it after its
    ///     module and imports is one <c>#if os(a) || os(b)</c> without an
    ///     <c>#else</c>; none (every system) otherwise.
    /// </summary>
    public static IReadOnlyList<string> Platforms(string text) {
        var lines = text.Split('\n').Select(static l => l.Trim()).ToList();
        var first = lines.FindIndex(static l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal)
            && !l.StartsWith("module ", StringComparison.Ordinal) && !l.StartsWith("import ", StringComparison.Ordinal));
        if (first < 0 || !lines[first].StartsWith("#if ", StringComparison.Ordinal)) {
            return [];
        }

        var systems = new List<string>();
        foreach (var term in lines[first]["#if ".Length..].Split("||")) {
            var os = term.Trim();
            if (!os.StartsWith("os(", StringComparison.Ordinal) || !os.EndsWith(')')) {
                return [];
            }

            systems.Add(os[3..^1].Trim());
        }

        var depth = 0;
        for (var i = first; i < lines.Count; i++) {
            var line = lines[i];
            if (line.StartsWith("#if ", StringComparison.Ordinal)) {
                depth++;
            } else if (line.StartsWith("#endif", StringComparison.Ordinal)) {
                if (--depth == 0) {
                    // Nothing but comments after it.
                    return lines.Skip(i + 1).All(static l => l.Length == 0 || l.StartsWith("//", StringComparison.Ordinal)) ? [..systems.Distinct().Order(StringComparer.Ordinal)] : [];
                }
            } else if (depth == 1 && (line.StartsWith("#else", StringComparison.Ordinal) || line.StartsWith("#elseif", StringComparison.Ordinal))) {
                return [];
            }
        }

        return [];
    }
}
