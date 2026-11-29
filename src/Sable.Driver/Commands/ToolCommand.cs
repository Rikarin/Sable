using System.Diagnostics;
using Sable.Driver.Packages;

namespace Sable.Driver.Commands;

/// <summary>
///     <c>sable tool</c>: the package's tools (<c>tools:</c> in its manifest,
///     docs/05 §5.2), each built for this machine at its locked version on
///     first use (<see cref="ToolBuilder" />) and from the cache after.
/// </summary>
public sealed class ToolCommand : PackageCommand {
    public override string Name => "tool";
    public override string Summary => "run or list the package's tools, built at their locked versions";

    public override string Usage => """
        usage: sable tool run [-p <member>] <name> [args...]
               sable tool list [-p <member>]

          run    build the tool called <name> for this machine, if it is not built yet, and run it
                 with the arguments that follow; its exit code is sable's
          list   build every tool, and print each one's name, package, version and executable

        A tool is an executable of a package in the manifest's tools:, resolved and locked with the
        other dependencies and built into target/tools/<package>-<version>/. There is no separate
        step that restores them: run, list and the build scripts that run one build it when needed.
        """;

    public override int Run(IReadOnlyList<string> arguments) {
        var rest = arguments.Skip(1).ToList();
        string? member = null;
        if (rest is ["-p" or "--package", var name, ..]) {
            member = name;
            rest.RemoveRange(0, 2);
        }

        switch (arguments) {
            case ["list", ..] when rest.Count == 0:
                return Guard(() => {
                    var workspace = LoadWorkspace();
                    var tools = ToolBuilder.List(workspace, Environment, Member(workspace, member).Name);
                    foreach (var (tool, path) in tools) {
                        Console.WriteLine($"{tool.Name,-20} {tool.Package.Name} v{tool.Package.Version,-12} {path}");
                    }

                    return 0;
                });
            case ["run", ..] when rest.Count > 0:
                return Guard(() => {
                    var workspace = LoadWorkspace();
                    var path = ToolBuilder.Find(workspace, Environment, Member(workspace, member).Name, rest[0]);
                    var start = new ProcessStartInfo(path);
                    foreach (var argument in rest.Skip(1)) {
                        start.ArgumentList.Add(argument);
                    }

                    using var process = Process.Start(start) ?? throw new PackageException($"could not run '{path}'");
                    process.WaitForExit();
                    return process.ExitCode;
                });
            default:
                return BadUsage();
        }
    }
}
