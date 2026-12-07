using System.Reflection;

namespace Sable.Symbols;

/// <summary>
///     Where the standard library and the runtime come from: the one place
///     that decides it, and the one every reader of them goes through. By
///     default, the resources the compiler's assemblies embed: <c>lib/</c>'s
///     source and <c>lib/package.sb</c> (Sable.Symbols, the driver), the
///     runtime's C and the browser's modules (Sable.CodeGen). With
///     <c>SABLE_LIBRARY_SOURCE=&lt;root&gt;</c>, a checkout's
///     <c>&lt;root&gt;/lib/**</c> and <c>&lt;root&gt;/runtime/*</c>, read from
///     disk under the names the resources have, in their place: what lets a
///     released compiler build the compiler in Sable against the checkout's
///     library (docs/selfhost.md, Bootstrapping).
/// </summary>
/// <remarks>
///     A library read from disk is used as source, never as a built interface
///     (<see cref="LibrarySymbols.Mode" /> is <c>source</c>), and its files are
///     hashed into the compiler's identity, so that nothing the build cache
///     holds from the embedded library is used with it.
/// </remarks>
public static class LibrarySource {
    /// <summary>The environment variable naming the checkout.</summary>
    public const string Variable = "SABLE_LIBRARY_SOURCE";

    static readonly Lazy<(string? Root, string? Problem)> Located = new(Locate);

    /// <summary>
    ///     The checkout whose library and runtime are used, a full path; null
    ///     for the embedded ones. Throws when the variable names no checkout
    ///     (<see cref="Problem" />): there is no falling back to the embedded
    ///     library.
    /// </summary>
    public static string? Root => Located.Value.Problem is { } problem ? throw new InvalidOperationException(problem) : Located.Value.Root;

    /// <summary>Why <c>SABLE_LIBRARY_SOURCE</c> names no checkout whose library can be read; null when it does, or is not set.</summary>
    public static string? Problem => Located.Value.Problem;

    static (string?, string?) Locate() {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } given) {
            return (null, null);
        }

        var root = Path.GetFullPath(given);
        if (!Directory.Exists(root)) {
            return (null, $"{Variable} is '{given}', which is not a directory");
        }

        foreach (var needed in new[] { "lib/package.sb", "lib/Sable.Core", "runtime/sable_runtime.c" }) {
            var path = Path.Combine(root, needed);
            if (!File.Exists(path) && !Directory.Exists(path)) {
                return (null, $"{Variable} is '{given}', which has no {needed}: it names a checkout of Sable, whose library and runtime the compiler reads");
            }
        }

        try {
            File.ReadAllBytes(Path.Combine(root, "lib", "package.sb"));
            Directory.GetFiles(Path.Combine(root, "lib", "Sable.Core"));
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return (null, $"{Variable} is '{given}', whose library cannot be read");
        }

        return (root, null);
    }

    /// <summary>
    ///     The resources of <paramref name="assembly" /> whose names start
    ///     with <paramref name="prefix" />, each by its name and text, in
    ///     ordinal order of name: the embedded ones, or the checkout's files
    ///     for those that are the library's or the runtime's.
    /// </summary>
    public static IReadOnlyList<(string Name, string Text)> Read(Assembly assembly, string prefix) =>
        [..Resources(assembly).Where(r => r.Name.StartsWith(prefix, StringComparison.Ordinal)).Select(static r => (r.Name, TextOf(r.Open)))];

    /// <summary>The text of one resource of <paramref name="assembly" />, as <see cref="Read" /> gives it; throws when there is none.</summary>
    public static string ReadOne(Assembly assembly, string name) =>
        Resources(assembly).FirstOrDefault(r => r.Name == name) is { Open: not null } found
            ? TextOf(found.Open)
            : throw new InvalidOperationException($"{name} is missing from {assembly.GetName().Name}");

    /// <summary>
    ///     Every resource of <paramref name="assembly" />, by name in ordinal
    ///     order, with a way to open it: what the compiler's identity hashes.
    /// </summary>
    public static IReadOnlyList<(string Name, Func<Stream> Open)> Resources(Assembly assembly) {
        var name = assembly.GetName().Name ?? "";
        var resources = new List<(string Name, Func<Stream> Open)>();
        var replaced = Root is null ? [] : Replaced(name);
        foreach (var resource in assembly.GetManifestResourceNames()) {
            if (!replaced.Any(p => resource.StartsWith(p, StringComparison.Ordinal))) {
                resources.Add((resource, () => assembly.GetManifestResourceStream(resource)!));
            }
        }

        if (Root is { } root) {
            foreach (var (resource, path) in OnDisk(name, root)) {
                resources.Add((resource, () => File.OpenRead(path)));
            }
        }

        resources.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return resources;
    }

    static string TextOf(Func<Stream> open) {
        using var reader = new StreamReader(open());
        return reader.ReadToEnd();
    }

    /// <summary>The prefixes of an assembly's resources that are the library's or the runtime's: what the checkout stands in for.</summary>
    static string[] Replaced(string assembly) => assembly switch {
        "Sable.Symbols" => ["lib/"],
        "sable" => ["lib/", "generators/"],
        "Sable.CodeGen" => ["Sable.CodeGen.runtime/", "Sable.CodeGen.browser/"],
        _ => [],
    };

    /// <summary>
    ///     The checkout's files an assembly embeds, each by the name its
    ///     resource has and its path: as the projects' <c>EmbeddedResource</c>
    ///     items name them (Sable.Symbols.csproj, Sable.Driver.csproj,
    ///     Sable.CodeGen.csproj), MSBuild's <c>%(RecursiveDir)</c> with this
    ///     machine's separator.
    /// </summary>
    static IEnumerable<(string Name, string Path)> OnDisk(string assembly, string root) {
        var lib = Path.Combine(root, "lib");
        var runtime = Path.Combine(root, "runtime");
        switch (assembly) {
            case "Sable.Symbols":
                foreach (var file in Matching(Path.Combine(lib, "Sable.Core"), ".sb")) {
                    yield return ("lib/Sable.Core/" + Path.GetFileName(file), file);
                }

                yield return ("lib/package.sb", Path.Combine(lib, "package.sb"));
                break;
            case "sable":
                foreach (var file in Directory.EnumerateFiles(lib, "*", SearchOption.AllDirectories).Where(static f => f.EndsWith(".sb", StringComparison.Ordinal))) {
                    var relative = Path.GetRelativePath(lib, file);
                    var parts = relative.Split(Path.DirectorySeparatorChar);
                    if (parts.Length >= 2 && parts[^2] == "generators") {
                        // lib/**/generators/*.sb, as generators/<RecursiveDir><file>:
                        // MSBuild's RecursiveDir runs from the '**' to the
                        // file's directory, 'generators' included.
                        yield return ("generators/" + relative, file);
                    }

                    if (relative == "package.sb" || parts is ["Sable.Core", _] || parts.Length >= 3 && parts[1] == "generators") {
                        continue;
                    }

                    yield return ("lib/" + relative, file);
                }

                break;
            case "Sable.CodeGen":
                foreach (var file in Matching(runtime, ".c").Concat(Matching(runtime, ".h"))) {
                    yield return ("Sable.CodeGen.runtime/" + Path.GetFileName(file), file);
                }

                foreach (var file in Matching(Path.Combine(runtime, "browser"), ".mjs")) {
                    yield return ("Sable.CodeGen.browser/" + Path.GetFileName(file), file);
                }

                break;
        }
    }

    static IEnumerable<string> Matching(string directory, string extension) =>
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory).Where(f => f.EndsWith(extension, StringComparison.Ordinal)) : [];
}
