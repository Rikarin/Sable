using Sable.CodeGen;

namespace Sable.Driver.Commands;

/// <summary><c>sable target &lt;add|list|remove&gt;</c> (docs/05 §5.2.14): the sysroots of <see cref="Sysroots" />.</summary>
public sealed class TargetCommand : PackageCommand {
    public override string Name => "target";
    public override string Summary => "provide another machine's C library for cross-builds: add, list, remove";

    public override string Usage => """
        usage: sable target list
               sable target add <triple>
               sable target remove <triple>

          list                       the targets a sysroot is provided for, and those there are
          add <triple>               download the target's pinned packages, check each against its
                                     SHA-256 and make its sysroot, which 'sable build --target <triple>'
                                     then uses: x86_64-unknown-linux-gnu, aarch64-unknown-linux-gnu
          remove <triple>            remove the target's sysroot

        Sysroots live in $SABLE_HOME/sysroots/<triple> (default ~/.sable/sysroots). Linux's are
        Ubuntu 22.04's packages (glibc 2.35), from archive.ubuntu.com and ports.ubuntu.com, or from
        $SABLE_SYSROOT_MIRROR (a URL, or a directory laid out as the archive is: pool/main/...).
        """;

    public override int Run(IReadOnlyList<string> arguments) => arguments switch {
        ["list"] => List(),
        ["add", var triple] => Guard(() => {
            var pin = Pin(triple);
            var destination = Home(triple);
            var archive = Sysroots.ArchiveFor(pin);
            Console.Error.WriteLine($" Downloading the sysroot for {triple}: {pin.Release}, from {archive}");
            Console.Error.WriteLine(Sysroots.Add(pin, destination, archive)
                ? $"   Installed the sysroot for {triple} in {destination}"
                : $"     Present: the sysroot for {triple} is installed in {destination}");
            return 0;
        }),
        ["remove", var triple] => Guard(() => {
            var destination = Home(triple);
            Sysroots.Remove(triple, destination);
            Console.Error.WriteLine($"    Removed the sysroot for {triple}");
            return 0;
        }),
        _ => BadUsage(),
    };

    static SysrootPin Pin(string triple) =>
        Sysroots.Find(triple) ?? throw new Packages.PackageException(
            $"no sysroot is provided for '{triple}': 'sable target add' provides {string.Join(" and ", Sysroots.Pinned.Select(static p => p.Triple))}; for another, give one with --sysroot <dir> or put it at {Home(triple)}");

    /// <summary>Where the sysroot for <paramref name="triple" /> is kept; an error for what is not a triple.</summary>
    static string Home(string triple) =>
        (NativeTarget.Parse(triple, out var error) ?? throw new Packages.PackageException(error!)).SysrootHome;

    static int List() {
        var root = Path.Combine(NativeBuild.SableHome, "sysroots");
        foreach (var pin in Sysroots.Pinned) {
            var directory = Home(pin.Triple);
            var state = !Directory.Exists(directory) ? "not installed"
                : Sysroots.StampOf(directory) == pin.Stamp ? $"installed  {directory}"
                : $"another sysroot  {directory}";
            Console.WriteLine($"{pin.Triple}  {pin.Release}  {state}");
        }

        if (Directory.Exists(root)) {
            foreach (var directory in Directory.GetDirectories(root).Order(StringComparer.Ordinal)) {
                var triple = Path.GetFileName(directory);
                if (Sysroots.Find(triple) is null && !triple.Contains(".tmp-", StringComparison.Ordinal)) {
                    Console.WriteLine($"{triple}  {directory}");
                }
            }
        }

        return 0;
    }
}
