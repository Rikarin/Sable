using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Sable.CodeGen;
using Sable.Driver;
using Sable.Driver.Packages;
using Xunit;

namespace Sable.CodeGen.Tests;

/// <summary>
///     <c>sable target add &lt;triple&gt;</c> (docs/05 §5.2.14): a Linux sysroot
///     made from pinned packages, each checked against its SHA-256, and a
///     build for the target using it. Never the network: the packages are
///     made here, as a distribution's are, and served from a directory.
/// </summary>
public sealed class SysrootTests {
    const string Triple = "x86_64-unknown-linux-gnu";

    /// <summary>A file in a package's data: its contents, or the path a link names.</summary>
    sealed record Entry(string Name, TarEntryType Type, string Text = "", string Link = "");

    /// <summary>A Debian package as dpkg-deb makes it: an ar archive of debian-binary, control.tar and data.tar (zstd, or gzip).</summary>
    static byte[] Deb(IEnumerable<Entry> entries, bool zstd = true) {
        var tar = new MemoryStream();
        using (Stream compressed = zstd ? new ZstandardStream(tar, CompressionLevel.Fastest, leaveOpen: true) : new GZipStream(tar, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(compressed, TarEntryFormat.Gnu)) {
            foreach (var entry in entries) {
                var written = new GnuTarEntry(entry.Type, entry.Name);
                if (entry.Type is TarEntryType.SymbolicLink or TarEntryType.HardLink) {
                    written.LinkName = entry.Link;
                } else if (entry.Type == TarEntryType.RegularFile) {
                    written.DataStream = new MemoryStream(Encoding.UTF8.GetBytes(entry.Text));
                }

                writer.WriteEntry(written);
            }
        }

        var deb = new MemoryStream();
        deb.Write("!<arch>\n"u8);
        Member(deb, "debian-binary", "2.0\n"u8.ToArray());
        Member(deb, "control.tar.gz", new byte[11]);
        Member(deb, zstd ? "data.tar.zst" : "data.tar.gz", tar.ToArray());
        return deb.ToArray();
    }

    static void Member(Stream ar, string name, byte[] data) {
        ar.Write(Encoding.ASCII.GetBytes($"{name,-16}{0,-12}{0,-6}{0,-6}{"100644",-8}{data.Length,-10}`\n"));
        ar.Write(data);
        if (data.Length % 2 == 1) {
            ar.WriteByte((byte)'\n');
        }
    }

    /// <summary>An archive laid out as a distribution's (<c>pool/main/…</c>) holding <paramref name="debs" />, and the pin of them.</summary>
    static SysrootPin Archive(string archive, params (string Name, byte[] Deb)[] debs) {
        List<SysrootPackage> packages = [];
        foreach (var (name, deb) in debs) {
            var path = $"pool/main/{name[0]}/{name}/{name}_1.0_amd64.deb";
            var file = Path.Combine(archive, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, deb);
            packages.Add(new(path, Convert.ToHexStringLower(SHA256.HashData(deb))));
        }

        return new(Triple, "a test release", "http://archive.invalid/never", packages);
    }

    static readonly Entry[] LibC = [
        new("./", TarEntryType.Directory),
        new("./lib/x86_64-linux-gnu/", TarEntryType.Directory),
        new("./lib/x86_64-linux-gnu/libc.so.6", TarEntryType.RegularFile, "the C library"),
        new("./lib64/ld-linux-x86-64.so.2", TarEntryType.SymbolicLink, Link: "/lib/x86_64-linux-gnu/ld-linux-x86-64.so.2"),
        new("./lib/x86_64-linux-gnu/ld-linux-x86-64.so.2", TarEntryType.RegularFile, "the loader"),
        new("./usr/share/doc/libc6/copyright", TarEntryType.RegularFile, "not for a build"),
        new("./usr/bin/ldd", TarEntryType.RegularFile, "not for a build"),
    ];

    static readonly Entry[] LibCDev = [
        new("./usr/include/stdio.h", TarEntryType.RegularFile, "int puts(const char *);"),
        new("./usr/lib/x86_64-linux-gnu/libc.so", TarEntryType.RegularFile, "GROUP ( /lib/x86_64-linux-gnu/libc.so.6 )"),
        // A link to another package's file, one to another link, a hard link and a linked directory.
        new("./usr/lib/x86_64-linux-gnu/libm.so", TarEntryType.SymbolicLink, Link: "../../../lib/x86_64-linux-gnu/libc.so.6"),
        new("./usr/lib/x86_64-linux-gnu/libmvec.so", TarEntryType.SymbolicLink, Link: "libm.so"),
        new("./usr/include/cdefs.h", TarEntryType.HardLink, Link: "./usr/include/stdio.h"),
        new("./usr/include/x86_64-linux-gnu/asm", TarEntryType.SymbolicLink, Link: "../asm-generic"),
        new("./usr/include/asm-generic/types.h", TarEntryType.RegularFile, "typedef int s32;"),
        new("./usr/lib/x86_64-linux-gnu/outside.so", TarEntryType.SymbolicLink, Link: "../../../../../../etc/passwd"),
        new("./usr/lib/x86_64-linux-gnu/dangling.so", TarEntryType.SymbolicLink, Link: "nothing.so"),
    ];

    [Fact]
    public void ASysrootIsMadeFromItsPinnedPackages() {
        using var fixture = new PackageFixture();
        var archive = Path.Combine(fixture.Root, "archive");
        var pin = Archive(archive, ("libc6", Deb(LibC)), ("libc6-dev", Deb(LibCDev, zstd: false)));
        var sysroot = Path.Combine(fixture.Home, "sysroots", Triple);

        Assert.True(Sysroots.Add(pin, sysroot, archive));
        string Read(string path) => File.ReadAllText(Path.Combine(sysroot, path));
        Assert.Equal("the C library", Read("lib/x86_64-linux-gnu/libc.so.6"));
        Assert.Equal("int puts(const char *);", Read("usr/include/stdio.h"));
        // Links are copies of what they name, so the sysroot is the same where no link can be made.
        Assert.Equal("the loader", Read("lib64/ld-linux-x86-64.so.2"));
        Assert.Equal("the C library", Read("usr/lib/x86_64-linux-gnu/libm.so"));
        Assert.Equal("the C library", Read("usr/lib/x86_64-linux-gnu/libmvec.so"));
        Assert.Equal("int puts(const char *);", Read("usr/include/cdefs.h"));
        Assert.Equal("typedef int s32;", Read("usr/include/x86_64-linux-gnu/asm/types.h"));
        Assert.False(File.Exists(Path.Combine(sysroot, "usr/lib/x86_64-linux-gnu/outside.so")));
        Assert.False(File.Exists(Path.Combine(sysroot, "usr/lib/x86_64-linux-gnu/dangling.so")));
        // What a build does not need is left out.
        Assert.False(Directory.Exists(Path.Combine(sysroot, "usr", "share")));
        Assert.False(Directory.Exists(Path.Combine(sysroot, "usr", "bin")));
        Assert.Equal(pin.Stamp, Sysroots.StampOf(sysroot));
        Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(sysroot)!));

        // Made once: again, it is there; a sysroot made otherwise is not replaced.
        Assert.False(Sysroots.Add(pin, sysroot, archive));
        var other = pin with { Release = "another release" };
        var there = Assert.Throws<PackageException>(() => Sysroots.Add(other, sysroot, archive));
        Assert.Contains($"'sable target remove {Triple}'", there.Message, StringComparison.Ordinal);
        Sysroots.Remove(Triple, sysroot);
        Assert.False(Directory.Exists(sysroot));
    }

    [Fact]
    public void APackageThatDoesNotMatchItsChecksumInstallsNothing() {
        using var fixture = new PackageFixture();
        var archive = Path.Combine(fixture.Root, "archive");
        var pin = Archive(archive, ("libc6", Deb(LibC)), ("libc6-dev", Deb(LibCDev)));
        var sysroot = Path.Combine(fixture.Home, "sysroots", Triple);

        // The second package changed after it was pinned.
        File.WriteAllBytes(Path.Combine(archive, pin.Packages[1].Path), Deb(LibCDev.Take(1)));
        var tampered = Assert.Throws<PackageException>(() => Sysroots.Add(pin, sysroot, archive));
        Assert.Contains("libc6-dev_1.0_amd64.deb", tampered.Message, StringComparison.Ordinal);
        Assert.Contains("does not match its pinned checksum", tampered.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.GetDirectoryName(sysroot)) && Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(sysroot)!).Any());

        File.Delete(Path.Combine(archive, pin.Packages[1].Path));
        var missing = Assert.Throws<PackageException>(() => Sysroots.Add(pin, sysroot, archive));
        Assert.Contains($"there is no {pin.Packages[1].Path}", missing.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APackageWithAFileOutsideItsRootIsRefused() {
        using var fixture = new PackageFixture();
        var archive = Path.Combine(fixture.Root, "archive");
        var pin = Archive(archive, ("evil", Deb([new("./usr/lib/../../../escaped", TarEntryType.RegularFile, "out")])));
        var sysroot = Path.Combine(fixture.Home, "sysroots", Triple);

        var refused = Assert.Throws<PackageException>(() => Sysroots.Add(pin, sysroot, archive));
        Assert.Contains("has a file outside its root", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(fixture.Home, "escaped")));
        Assert.False(Directory.Exists(sysroot));
    }

    /// <summary>The pins: Ubuntu's packages for each architecture, each with a SHA-256.</summary>
    [Fact]
    public void EachLinuxTargetIsPinned() {
        Assert.Equal(["x86_64-unknown-linux-gnu", "aarch64-unknown-linux-gnu"], Sysroots.Pinned.Select(static p => p.Triple));
        foreach (var pin in Sysroots.Pinned) {
            var arch = pin.Triple.StartsWith("x86_64", StringComparison.Ordinal) ? "amd64" : "arm64";
            Assert.StartsWith("http://", pin.Archive, StringComparison.Ordinal);
            Assert.Equal(["libc6", "libc6-dev", "linux-libc-dev", "libgcc-11-dev", "libgcc-s1"], pin.Packages.Select(static p => p.Path.Split('/')[^1].Split('_')[0]));
            foreach (var package in pin.Packages) {
                Assert.StartsWith("pool/main/", package.Path, StringComparison.Ordinal);
                Assert.EndsWith($"_{arch}.deb", package.Path, StringComparison.Ordinal);
                Assert.Matches("^[0-9a-f]{64}$", package.Sha256);
            }
        }
    }

    /// <summary>
    ///     Through the command: a target with no pin is refused, and a package
    ///     from the mirror that is not the pinned one installs nothing.
    /// </summary>
    [Fact]
    public void TargetAddChecksWhatTheMirrorGives() {
        using var fixture = new PackageFixture();
        var mirror = Path.Combine(fixture.Root, "mirror");
        var pin = Sysroots.Find(Triple)!;
        foreach (var package in pin.Packages) {
            fixture.Write($"mirror/{package.Path}", "not the package");
        }

        var environment = new Dictionary<string, string?> { [Sysroots.MirrorVariable] = mirror };
        var list = SableProcess.Run(fixture.Root, fixture.Home, environment, "target", "list");
        Assert.Contains($"{Triple}  {pin.Release}  not installed", list.Output, StringComparison.Ordinal);

        var tampered = SableProcess.Run(fixture.Root, fixture.Home, environment, "target", "add", Triple);
        Assert.Equal(1, tampered.ExitCode);
        Assert.Contains("does not match its pinned checksum", tampered.Errors, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(fixture.Home, "sysroots", Triple)));

        var unknown = SableProcess.Run(fixture.Root, fixture.Home, environment, "target", "add", "x86_64-unknown-linux-musl");
        Assert.Equal(1, unknown.ExitCode);
        Assert.Contains("no sysroot is provided for 'x86_64-unknown-linux-musl'", unknown.Errors, StringComparison.Ordinal);

        var nothing = SableProcess.Run(fixture.Root, fixture.Home, environment, "target", "remove", Triple);
        Assert.Equal(1, nothing.ExitCode);
        Assert.Contains("there is no sysroot", nothing.Errors, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A build for the target uses the sysroot <c>sable target add</c>
    ///     made: here one with only a header in it, which clang is given and
    ///     the build says is not a whole C library.
    /// </summary>
    [Fact]
    public void ABuildForTheTargetUsesTheSysrootAdded() {
        if (!NativeBuild.IsAvailable()) {
            return;
        }

        // Linux, but not this machine's: a build for the host takes no sysroot.
        var triple = NativeTarget.Host is { Platform: NativePlatform.Linux, Arch: "x86_64" } ? "aarch64-unknown-linux-gnu" : Triple;
        using var fixture = new PackageFixture();
        var archive = Path.Combine(fixture.Root, "archive");
        var pin = Archive(archive, ("libc6-dev", Deb(LibCDev))) with { Triple = triple };
        var sysroot = Path.Combine(fixture.Home, "sysroots", triple);
        Assert.True(Sysroots.Add(pin, sysroot, archive));

        var program = fixture.Write("main.sb", "module Main\n\nfn main() {\n    print(\"hi\")\n}\n");
        var build = SableProcess.Run(fixture.Root, fixture.Home, "build", program, "--target", triple, "-o", Path.Combine(fixture.Root, "main"));
        Assert.NotEqual(0, build.ExitCode);
        Assert.Contains($"the C library for {triple} is not in the sysroot {sysroot}", build.Errors, StringComparison.Ordinal);
    }
}
