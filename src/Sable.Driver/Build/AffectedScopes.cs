using Sable.Driver.Packages;
using Sable.Syntax;

namespace Sable.Driver.Build;

/// <summary>
///     Where <see cref="AffectedTests" /> gets what it selects from: the
///     files changed since a base, from git, and the units of a workspace's
///     packages, from their files and manifests.
/// </summary>
public static class AffectedScopes {
    /// <summary>
    ///     The root of the git repository holding <paramref name="directory" />;
    ///     null when it is in none. It is reached from the directory as written
    ///     (git's <c>--show-cdup</c>), not as git resolves it: through a link
    ///     (macOS's <c>/var</c>, which is <c>/private/var</c>) the packages'
    ///     paths and the root's must start alike to be compared.
    /// </summary>
    public static string? Root(string directory) {
        var (code, output, _) = GitSource.Run(directory, ["rev-parse", "--show-cdup"]);
        return code == 0 ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(directory, output))) : null;
    }

    /// <summary>
    ///     The files changed since the merge base of <c>HEAD</c> and
    ///     <paramref name="base" />, relative to <paramref name="root" /> with
    ///     '/': the commits since, staged and unstaged edits, new files not
    ///     ignored, deleted ones; a rename is both of its paths. With no
    ///     merge base, null, and <paramref name="problem" /> says why.
    /// </summary>
    public static IReadOnlyList<AffectedChange>? Changes(string root, string @base, out string? problem) {
        var (code, mergeBase, error) = GitSource.Run(root, ["merge-base", "HEAD", @base]);
        if (code != 0 || mergeBase.Length == 0) {
            var said = error.Trim().Split('\n')[0];
            problem = $"HEAD and {@base} have no merge base{(said.Length > 0 ? $" ({said})" : "")}: a shallow checkout needs more history (fetch-depth: 0)";
            return null;
        }

        var files = new SortedSet<string>(StringComparer.Ordinal);
        // The working tree against the merge base: commits, staged and unstaged edits at once.
        var diff = Git(root, ["-c", "core.quotepath=off", "diff", "--name-status", "-M", "-z", mergeBase]);
        var fields = diff.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < fields.Length; i++) {
            var status = fields[i];
            var paths = status.StartsWith('R') || status.StartsWith('C') ? 2 : 1;
            for (var j = 0; j < paths && i + 1 < fields.Length; j++) {
                files.Add(fields[++i]);
            }
        }

        foreach (var file in Git(root, ["-c", "core.quotepath=off", "ls-files", "--others", "--exclude-standard", "-z"]).Split('\0', StringSplitOptions.RemoveEmptyEntries)) {
            files.Add(file);
        }

        problem = null;
        return [..files.Select(f => f.EndsWith(".sb", StringComparison.Ordinal) ? Source(root, mergeBase, f) : new AffectedChange(f))];
    }

    /// <summary>A changed source file: the systems it is built for, as it is now, or as it was if it is gone, with the module it declared then.</summary>
    static AffectedChange Source(string root, string mergeBase, string file) {
        var path = Path.Combine(root, file);
        if (File.Exists(path)) {
            return new(file, AffectedTests.Platforms(File.ReadAllText(path)));
        }

        var (code, text, _) = GitSource.Run(root, ["show", $"{mergeBase}:{file}"]);
        return code != 0 ? new(file, [], null, Gone: true)
            : new(file, AffectedTests.Platforms(text), UnitFacts.Of(SyntaxTree.Parse(new SourceText(text, file), Pipeline.ParseOptionsFor(false))).Module, Gone: true);
    }

    static string Git(string root, string[] arguments) {
        var (code, output, error) = GitSource.Run(root, arguments);
        return code == 0 ? output : throw new PackageException($"git {string.Join(' ', arguments)} failed:\n{error.TrimEnd()}");
    }

    /// <summary>
    ///     The units of <paramref name="packages" />, with paths relative to
    ///     <paramref name="root" />: each library module (a package of many
    ///     keeps each in the directory of its name), executable, test module
    ///     under <c>tests/</c> and test program (<c>[tests] programs</c>); and
    ///     the global inputs, the manifests, the lock file and the toolchain's
    ///     pin among them.
    /// </summary>
    public static AffectedScope Of(string root, string workspaceRoot, IReadOnlyList<LocalPackage> packages) {
        var options = Pipeline.ParseOptionsFor(false);
        var units = new List<AffectedUnit>();
        var inputs = new List<PathPatterns> {
            new("", ["/" + Toolchains.PinFile]),
            new(Relative(root, workspaceRoot), ["/" + ManifestFiles.WorkspaceFile, "/" + Workspace.LockName, "/" + Toolchains.PinFile]),
        };
        foreach (var package in packages) {
            var directory = Relative(root, package.Directory);
            var tests = package.Manifest.Tests;
            inputs.Add(new(directory, ["/" + ManifestFiles.PackageFile, "/" + ManifestFiles.TomlFile, ..tests.Inputs]));

            PathPatterns DataOf(string name) =>
                tests.Data.TryGetValue(name, out var patterns) ? new(directory, patterns) : PathPatterns.None;

            AffectedUnit Unit(string name, AffectedKind kind, IReadOnlyList<string> files, string? owned, IEnumerable<string> modules) {
                var trees = files.Select(f => SyntaxTree.Parse(new SourceText(File.ReadAllText(f), f), options));
                var (facts, hasTests, hasExamples) = AffectedTests.Read(trees, modules);
                return new(name, package.Name, kind, [..files.Select(f => Relative(root, f))], owned is null ? null : Relative(root, owned), facts, hasTests, hasExamples,
                    DataOf(kind == AffectedKind.Program ? Path.GetFileName(owned!) : name));
            }

            // The library: a listed module kept in the directory of its name
            // (the standard library's lib/Sable.Text/) is that directory;
            // the rest of its files, wherever the package keeps them (src/,
            // or src/Text/ for a listed module that has no directory of its
            // name), by the module each declares.
            var kept = new List<string>();
            foreach (var (module, _) in package.Manifest.Modules) {
                var moduleDirectory = Path.Combine(package.Directory, module);
                if (Directory.Exists(moduleDirectory)) {
                    units.Add(Unit(module, AffectedKind.Library, Sources(moduleDirectory), moduleDirectory, [module]));
                    kept.Add(Path.GetFullPath(moduleDirectory) + Path.DirectorySeparatorChar);
                }
            }

            var rest = package.LibrarySources().Select(Path.GetFullPath)
                .Where(f => !kept.Any(k => f.StartsWith(k, StringComparison.Ordinal))).ToList();
            foreach (var (module, files) in ByModule(rest, options)) {
                units.Add(Unit(module, AffectedKind.Library, files, null, []));
            }

            foreach (var bin in package.Bins.Where(static b => File.Exists(b.Path))) {
                units.Add(Unit(bin.Name, AffectedKind.Executable, [Path.GetFullPath(bin.Path)], null, []));
            }

            var testDirectory = Path.Combine(package.Directory, "tests");
            if (Directory.Exists(testDirectory)) {
                foreach (var (module, files) in ByModule(Sources(testDirectory), options)) {
                    units.Add(Unit(module, AffectedKind.Tests, files, null, []));
                }
            }

            foreach (var program in Programs(package.Directory, tests.Programs)) {
                units.Add(Unit(Relative(root, program), AffectedKind.Program, Sources(program), program, []));
            }
        }

        return new(units, inputs, [..packages.Select(p => Relative(root, p.Directory))]);
    }

    /// <summary>The directories <c>[tests] programs</c> names, each holding a source file; a trailing <c>/*</c> takes every one there.</summary>
    public static IReadOnlyList<string> Programs(string package, IReadOnlyList<string> patterns) {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var pattern in patterns) {
            var every = pattern.EndsWith("/*", StringComparison.Ordinal);
            var directory = Path.GetFullPath(Path.Combine(package, every ? pattern[..^2] : pattern.TrimEnd('/')));
            var candidates = !Directory.Exists(directory) ? [] : every ? Directory.GetDirectories(directory) : [directory];
            foreach (var candidate in candidates.Where(static c => Directory.EnumerateFiles(c, "*.sb", SearchOption.AllDirectories).Any())) {
                found.Add(Path.GetFullPath(candidate));
            }
        }

        return [..found];
    }

    static IReadOnlyList<string> Sources(string directory) =>
        [..Directory.GetFiles(directory, "*.sb", SearchOption.AllDirectories).Select(Path.GetFullPath).Order(StringComparer.Ordinal)];

    /// <summary>Files grouped by the module each declares; one declaring none is a unit of its own, by its name.</summary>
    static IEnumerable<(string Module, IReadOnlyList<string> Files)> ByModule(IReadOnlyList<string> files, ParseOptions options) =>
        files.GroupBy(f => UnitFacts.Of(SyntaxTree.Parse(new SourceText(File.ReadAllText(f), f), options)).Module ?? Path.GetFileNameWithoutExtension(f), StringComparer.Ordinal)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => (g.Key, (IReadOnlyList<string>)[..g]));

    /// <summary>A path relative to the root, with '/'; empty for the root itself.</summary>
    public static string Relative(string root, string path) {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        return relative == "." ? "" : relative;
    }
}
