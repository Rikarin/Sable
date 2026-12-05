using Sable.Driver.Packages;

namespace Sable.Driver.Commands;

/// <summary><c>sable toolchain &lt;install|list|pin|uninstall&gt;</c> (docs/05 §5.1): see <see cref="Toolchains" />.</summary>
public sealed class ToolchainCommand : PackageCommand {
    public override string Name => "toolchain";
    public override string Summary => "manage toolchain versions: install, list, default, pin";

    public override string Usage => """
        usage: sable toolchain list
               sable toolchain install <version> [--from <build>]
               sable toolchain uninstall <version>
               sable toolchain default [<version>]
               sable toolchain pin <version>

          list                       the installed toolchains, this one, the default and the pin here
          install <version>          download the released toolchain for this platform, check it
                                     against the release's SHA256SUMS and install it
            --from <build>           install it from a build of it instead: a directory with sable
                                     (or sable.dll) in it, or a .tar or .tar.gz of one
          uninstall <version>        remove an installed toolchain (not the default)
          default [<version>]        make that toolchain the one $SABLE_HOME/bin/sable runs outside a
                                     pinned workspace; with no version, print the default
          pin <version>              build this workspace with that toolchain: writes sable-toolchain
                                     at its root, which 'sable' then hands every command to

        Toolchains live in $SABLE_HOME/toolchains (default ~/.sable/toolchains). The default is
        $SABLE_HOME/bin/sable, a link to toolchains/<version>/sable as install.sh makes it; on
        Windows bin\sable.cmd, which runs the toolchain $SABLE_HOME\default-toolchain names.
        Releases are downloaded from GitHub, or from $SABLE_RELEASES (a URL, or a directory laid
        out as v<version>/sable-<version>-<platform>.tar.gz beside v<version>/SHA256SUMS).
        """;

    public override int Run(IReadOnlyList<string> arguments) {
        var home = PackageEnvironment.HomeFromProcess;
        return arguments switch {
            ["list"] => List(home),
            ["install", var version, "--from", var source] => Guard(() => {
                var installed = Toolchains.Install(home, version, source);
                Console.Error.WriteLine($"  Installed toolchain {version} in {installed}");
                return 0;
            }),
            ["install", var version] => Guard(() => {
                Console.Error.WriteLine($" Downloading toolchain {version} for {Toolchains.ReleasePlatform ?? "this platform"}");
                var installed = Toolchains.Download(home, version, Toolchains.Releases);
                Console.Error.WriteLine($"  Installed toolchain {version} in {installed}");
                return 0;
            }),
            ["uninstall", var version] => Guard(() => {
                Toolchains.Uninstall(home, version);
                Console.Error.WriteLine($"    Removed toolchain {version}");
                return 0;
            }),
            ["default"] => Guard(() => {
                if (Toolchains.Default(home) is not { } current) {
                    Console.Error.WriteLine("error: there is no default toolchain: 'sable toolchain default <version>' makes an installed one the default");
                    return 1;
                }

                Console.WriteLine(current);
                if (Toolchains.Installed(home).All(t => t.Version != current)) {
                    Console.Error.WriteLine($"warning: the default toolchain {current} is not installed: 'sable toolchain install {current}' installs it");
                }

                return 0;
            }),
            ["default", var version] => Guard(() => {
                Toolchains.SetDefault(home, version);
                Console.Error.WriteLine($"     Default toolchain is now {version}: {Toolchains.DefaultEntry(home)} runs it");
                return 0;
            }),
            ["pin", var version] => Guard(() => {
                var file = Toolchains.WritePin(Directory.GetCurrentDirectory(), version);
                Console.Error.WriteLine($"      Pinned {Path.GetDirectoryName(file)} to toolchain {version}");
                if (version != Toolchains.RunningVersion && Toolchains.Installed(home).All(t => t.Version != version)) {
                    Console.Error.WriteLine($"warning: toolchain {version} is not installed: 'sable toolchain install {version}' installs it");
                }

                return 0;
            }),
            _ => BadUsage(),
        };
    }

    static int List(string home) {
        var pinned = Toolchains.Pin(Directory.GetCurrentDirectory());
        var pin = pinned?.Version;
        var standard = Toolchains.Default(home);
        var installed = Toolchains.Installed(home);
        Console.WriteLine($"{Toolchains.RunningVersion} ({Marks(Toolchains.RunningVersion, "this one")})");
        foreach (var toolchain in installed.Where(static t => t.Version != Toolchains.RunningVersion)) {
            var marks = Marks(toolchain.Version, null);
            Console.WriteLine($"{toolchain.Version}{(marks.Length > 0 ? $" ({marks})" : "")}  {toolchain.Directory}");
        }

        if (pinned is var (version, file) && version != Toolchains.RunningVersion && installed.All(t => t.Version != version)) {
            Console.WriteLine($"{version} (pinned by {file}{(version == standard ? ", default" : "")}, not installed)");
        }

        if (standard is not null && standard != Toolchains.RunningVersion && standard != pin && installed.All(t => t.Version != standard)) {
            Console.WriteLine($"{standard} (default, not installed)");
        }

        return 0;

        string Marks(string version, string? first) =>
            string.Join(", ", ((string?[])[first, version == standard ? "default" : null, version == pin ? "pinned here" : null]).OfType<string>());
    }
}
