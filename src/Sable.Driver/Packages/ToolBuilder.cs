using System.Security.Cryptography;
using Sable.CodeGen;

namespace Sable.Driver.Packages;

/// <summary>
///     An executable a package may run as a tool: one of the binaries of a
///     package its <c>[tools]</c> names, at the version the lock file holds,
///     and where it is built for this machine.
/// </summary>
/// <param name="Name">The executable's name, which <c>allowExec</c> and <c>sable tool run</c> say.</param>
/// <param name="Package">The tool's package, as the graph for this machine resolved it.</param>
/// <param name="Bin">Its binary target.</param>
/// <param name="Directory"><c>target/tools/&lt;package&gt;-&lt;version&gt;/</c>.</param>
public sealed record ToolExecutable(string Name, ResolvedPackage Package, BinTarget Bin, string Directory) {
    /// <summary>The executable, once built.</summary>
    public string Path => System.IO.Path.Combine(Directory, Bin.Name + NativeTarget.Host.ExecutableSuffix);
}

/// <summary>
///     Builds packages' tools (docs/05 §5.2, §5.6): each executable a
///     <c>[tools]</c> entry names, from the package's source at its locked
///     version, built for this machine — whatever the build is for — into
///     <c>target/tools/&lt;package&gt;-&lt;version&gt;/</c>, with the
///     release profile, incrementally and cached as any binary is. A tool is
///     built when it is first needed: by a build script whose
///     <c>allowExec</c> names it, by <c>sable tool run</c> or <c>sable tool
///     list</c>. There is no separate step that restores them.
/// </summary>
public sealed class ToolBuilder {
    readonly PackageGraph _graph;
    readonly Profile _profile;
    readonly PackageEnvironment _environment;
    readonly Dictionary<string, string> _built = new(StringComparer.Ordinal);
    PackageGraph? _host;

    /// <param name="graph">The build's graph, for whatever it builds for.</param>
    /// <param name="profile">The build's profile, which the tools' packages' build scripts run with.</param>
    public ToolBuilder(PackageGraph graph, Profile profile, PackageEnvironment environment) {
        _graph = graph;
        _profile = profile;
        _environment = environment;
    }

    /// <summary>
    ///     <c>sable tool list</c>: the tools <paramref name="member" /> may
    ///     run, each built (or found up to date) for this machine, by name.
    /// </summary>
    public static IReadOnlyList<(ToolExecutable Tool, string Path)> List(Workspace workspace, PackageEnvironment environment, string member) {
        var tools = For(workspace, environment, member);
        return [
            ..tools.ToolsOf(member).Values.OfType<ToolExecutable>().OrderBy(static t => t.Name, StringComparer.Ordinal)
                .Select(t => (t, tools.Build(t))),
        ];
    }

    /// <summary><c>sable tool run</c>: the executable of the tool <paramref name="name" /> of <paramref name="member" />, built for this machine.</summary>
    /// <exception cref="PackageException">The member has no tool of that name in its lock file.</exception>
    public static string Find(Workspace workspace, PackageEnvironment environment, string member, string name) {
        var tools = For(workspace, environment, member);
        var available = tools.ToolsOf(member);
        if (available.GetValueOrDefault(name) is not { } tool) {
            var named = available.Where(static t => t.Value is not null).Select(static t => t.Key).Order(StringComparer.Ordinal).ToList();
            throw new PackageException(available.ContainsKey(name)
                ? $"'{name}' is an executable of one of {member}'s tools that the tool's 'executables' does not name; add it there to run it"
                : $"{member} has no tool called '{name}': {(named.Count == 0 ? "it has none" : $"it has {string.Join(", ", named)}")}; a tool is a package in the manifest's tools, locked with the rest");
        }

        return tools.Build(tool);
    }

    /// <summary>A builder for a member's tools: the workspace resolved for this machine, at the lock file's versions.</summary>
    static ToolBuilder For(Workspace workspace, PackageEnvironment environment, string member) {
        var graph = PackageGraph.ResolveCached(workspace, environment, new(Packages: [member]));
        return new(graph, workspace.RootManifest.Dev, environment);
    }

    /// <summary>Whether a graph is resolved for this machine.</summary>
    public static bool IsForHost(PackageGraph graph) =>
        graph.Target is not { } target || target == (Sable.Syntax.ParseOptions.HostOs, Sable.Syntax.ParseOptions.HostArch);

    /// <summary>
    ///     The graph the tools are built from: the build's own when it is for
    ///     this machine; else the workspace resolved again for this machine, at
    ///     the versions the lock file holds — so that a cross build's tools
    ///     run where it is built, and its package is built for its target.
    /// </summary>
    public PackageGraph HostGraph =>
        _host ??= IsForHost(_graph)
            ? _graph
            : PackageGraph.ResolveCached(_graph.Workspace, _environment, new(Locked: false));

    /// <summary>The directory a tool's package is built in: <c>target/tools/&lt;package&gt;-&lt;version&gt;/</c>.</summary>
    public static string DirectoryOf(Workspace workspace, ResolvedPackage package) =>
        Path.Combine(workspace.TargetDirectory, "tools", $"{package.Name.Replace('/', '~')}-{package.Version}");

    /// <summary>
    ///     The executables <paramref name="package" /> may run as tools, by
    ///     name; and, as null, those of its tools' packages that its manifest
    ///     does not name, which it may not run.
    /// </summary>
    /// <exception cref="PackageException">A tool names an executable its package does not have, or two tools have executables of one name.</exception>
    public IReadOnlyDictionary<string, ToolExecutable?> ToolsOf(string package) {
        var host = HostGraph;
        var result = new Dictionary<string, ToolExecutable?>(StringComparer.Ordinal);
        if (!host.Packages.TryGetValue(package, out var resolved)) {
            return result;
        }

        var manifest = resolved.Package.Manifest;
        foreach (var name in resolved.Tools) {
            var tool = host.Packages[name];
            var spec = manifest.Tools.First(t => t.Name == name);
            var bins = tool.Package.Bins;
            if (bins.Count == 0) {
                throw new PackageException($"{manifest.File}:{spec.Line}: tool '{name}': {name} v{tool.Version} has no executables; a tool is a package with an .executable target");
            }

            var named = spec.Executables is { Count: > 0 } listed ? listed : [..bins.Select(static b => b.Name)];
            foreach (var missing in named.Where(n => bins.All(b => b.Name != n))) {
                throw new PackageException($"{manifest.File}:{spec.Line}: tool '{name}': {name} v{tool.Version} has no executable '{missing}'; it has {string.Join(", ", bins.Select(static b => b.Name))}");
            }

            foreach (var bin in bins) {
                if (!named.Contains(bin.Name)) {
                    result.TryAdd(bin.Name, null);
                    continue;
                }

                if (result.GetValueOrDefault(bin.Name) is { } other) {
                    throw new PackageException($"{manifest.File}:{spec.Line}: tools {other.Package.Name} and {name} both have an executable called '{bin.Name}'; name the one to run in 'executables'");
                }

                result[bin.Name] = new(bin.Name, tool, bin, DirectoryOf(host.Workspace, tool));
            }
        }

        return result;
    }

    /// <summary>
    ///     What a build script's rerun key holds of a tool: its package, the
    ///     version and source the lock file has; for a tool on disk (a path
    ///     dependency), whose source may change under the same version, the
    ///     executable's bytes too.
    /// </summary>
    public string Key(ToolExecutable tool) {
        var locked = HostGraph.Lock.Find(tool.Package.Name);
        var key = $"{tool.Name}={tool.Package.Name} {tool.Package.Version} {locked?.Source} {locked?.Checksum}";
        if (tool.Package is { IsLocal: true, Git: null } && File.Exists(tool.Path)) {
            key += " " + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(tool.Path)));
        }

        return key;
    }

    /// <summary>
    ///     The tool's executable: built, or found up to date in its cache —
    ///     its package's build scripts, and those of what it depends on, run
    ///     first, in the graph for this machine.
    /// </summary>
    /// <exception cref="PackageException">It does not build.</exception>
    public string Build(ToolExecutable tool) {
        if (_built.TryGetValue(tool.Name, out var path)) {
            return path;
        }

        var host = HostGraph;
        BuildScripts.Run(host, _profile, _environment, this, [..host.Closure(tool.Package.Name).Select(static p => p.Name)]);
        var built = PackageBuilder.BuildTool(host, tool.Package, tool.Bin, tool.Directory, _environment)
            ?? throw new PackageException($"could not build the tool '{tool.Name}' of {tool.Package.Name} v{tool.Package.Version}");
        if (built.Outcome.Kind != "fresh") {
            _environment.Status.WriteLine($"       Built tool {tool.Name} ({tool.Package.Name} v{tool.Package.Version}) for {NativeTarget.Host.Triple}");
        }

        _built[tool.Name] = built.Path;
        return built.Path;
    }
}
