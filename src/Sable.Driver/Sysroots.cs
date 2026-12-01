using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Sable.Driver.Packages;

namespace Sable.Driver;

/// <summary>One package a sysroot is made of: its path under the archive, and the SHA-256 it must have.</summary>
public sealed record SysrootPackage(string Path, string Sha256);

/// <summary>
///     A pinned sysroot: the target it is for, the distribution release its
///     packages are from, the archive they are downloaded from, and each
///     package with its checksum.
/// </summary>
public sealed record SysrootPin(string Triple, string Release, string Archive, IReadOnlyList<SysrootPackage> Packages) {
    /// <summary>
    ///     What <see cref="Sysroots.StampFile" /> says of a sysroot made from
    ///     this pin: a sysroot whose stamp says the same is this pin's.
    /// </summary>
    public string Stamp {
        get {
            var text = new StringBuilder($"{Triple}\n{Release}\n");
            foreach (var package in Packages) {
                text.Append($"{package.Sha256}  {package.Path}\n");
            }

            return text.ToString();
        }
    }
}

/// <summary>
///     <c>sable target add &lt;triple&gt;</c> (docs/05 §5.2.14): a Linux
///     sysroot — the target's C library, its headers and start-up objects,
///     the kernel's headers and libgcc — made from a pinned set of a
///     distribution's packages, each checked against its SHA-256, and kept at
///     <c>$SABLE_HOME/sysroots/&lt;triple&gt;</c>, where a build for the
///     target finds it (<see cref="Sable.CodeGen.NativeTarget.SysrootHome" />).
/// </summary>
/// <remarks>
///     <para>
///         The packages are Ubuntu 22.04's (<c>jammy</c>, glibc 2.35), from its
///         release pocket, whose files are never replaced: a program built
///         with them runs on that glibc and every later one. x86-64's come
///         from <c>archive.ubuntu.com</c>, arm64's from <c>ports.ubuntu.com</c>;
///         the checksums are those of the release's <c>Packages</c> index, so a
///         package from anywhere else — a mirror, <see cref="MirrorVariable" />
///         — is the same one or is refused.
///     </para>
///     <para>
///         A <c>.deb</c> is an <c>ar</c> archive whose <c>data.tar</c> (zstd,
///         gzip or none) holds the files: what a build needs — <c>lib</c>,
///         <c>lib64</c>, <c>usr/lib</c>, <c>usr/include</c> — is taken out, and
///         a symbolic or hard link becomes a copy of what it names, so that
///         the sysroot is the same on a system that makes no links (Windows,
///         without the privilege).
///     </para>
/// </remarks>
public static class Sysroots {
    /// <summary>
    ///     Where the packages are downloaded from instead of each pin's
    ///     archive, when set: a URL or a directory laid out as the archive is
    ///     (<c>pool/main/…</c>). They are checked against the pins all the same.
    /// </summary>
    public const string MirrorVariable = "SABLE_SYSROOT_MIRROR";

    /// <summary>The file in a sysroot that says which pin made it (<see cref="SysrootPin.Stamp" />).</summary>
    public const string StampFile = "sable-sysroot";

    const string Jammy = "Ubuntu 22.04 (jammy), glibc 2.35";

    /// <summary>The sysroots <c>sable target add</c> provides, by triple.</summary>
    public static readonly IReadOnlyList<SysrootPin> Pinned = [
        new("x86_64-unknown-linux-gnu", Jammy, "http://archive.ubuntu.com/ubuntu", [
            new("pool/main/g/glibc/libc6_2.35-0ubuntu3_amd64.deb", "ea9a27e0ebdd0cfc9c750d94f8074f3a35d1f97dcc77ae04c370fb498a6b6db2"),
            new("pool/main/g/glibc/libc6-dev_2.35-0ubuntu3_amd64.deb", "cc37cab5c60bcfe4bbf289a8002f369949a41ed46e8b51a0503a001099370c56"),
            new("pool/main/l/linux/linux-libc-dev_5.15.0-25.25_amd64.deb", "1b2a93020593c9e94a25f750ce442da5a6e8ff48a20f52cec92dfc3fa35336d8"),
            new("pool/main/g/gcc-11/libgcc-11-dev_11.2.0-19ubuntu1_amd64.deb", "adae5a301c7899c1bce8ae26b5423716a47e516df25c09d6d536607bc34853bc"),
            new("pool/main/g/gcc-12/libgcc-s1_12-20220319-1ubuntu1_amd64.deb", "c9a93721431be07557c810d7e1b24c3b3c51f398334ded104362a68a415b9e61"),
        ]),
        new("aarch64-unknown-linux-gnu", Jammy, "http://ports.ubuntu.com/ubuntu-ports", [
            new("pool/main/g/glibc/libc6_2.35-0ubuntu3_arm64.deb", "b1206b51690a810efc701e1d311e0ac5fd9a9f0f8e216585362512d805d261af"),
            new("pool/main/g/glibc/libc6-dev_2.35-0ubuntu3_arm64.deb", "2f254d6e843e413d549f407362885171c285f08383bb7e9392da855810ff78fd"),
            new("pool/main/l/linux/linux-libc-dev_5.15.0-25.25_arm64.deb", "ffbdfcd181d87b92c108cb49ca20e152c0688825b5a1aac9ecbc63391b348aeb"),
            new("pool/main/g/gcc-11/libgcc-11-dev_11.2.0-19ubuntu1_arm64.deb", "ce742ecc7426fb2dd0bfc86365a7419a5c7e2aaed9c3faad9e400a1f1f7e89b1"),
            new("pool/main/g/gcc-12/libgcc-s1_12-20220319-1ubuntu1_arm64.deb", "b6e9a39b0ef3302053734e3a5e52ef12151566bb42d625feab7a502b3071c13b"),
        ]),
    ];

    /// <summary>The pin for <paramref name="triple" />, as written; null when none is provided.</summary>
    public static SysrootPin? Find(string triple) => Pinned.FirstOrDefault(p => p.Triple == triple);

    /// <summary>The archive in effect for <paramref name="pin" />: <see cref="MirrorVariable" />'s, else its own.</summary>
    public static string ArchiveFor(SysrootPin pin) =>
        Environment.GetEnvironmentVariable(MirrorVariable) is { Length: > 0 } mirror ? mirror : pin.Archive;

    /// <summary>The pin a sysroot at <paramref name="directory" /> was made from; null for one made otherwise, or none.</summary>
    public static string? StampOf(string directory) {
        var stamp = Path.Combine(directory, StampFile);
        return File.Exists(stamp) ? File.ReadAllText(stamp) : null;
    }

    /// <summary>
    ///     Makes the sysroot of <paramref name="pin" /> at
    ///     <paramref name="destination" /> from the packages under
    ///     <paramref name="archive" /> (a URL or a directory). Returns false
    ///     when it is there already; nothing is changed when a package is
    ///     missing or does not match its checksum.
    /// </summary>
    public static bool Add(SysrootPin pin, string destination, string archive) {
        if (Directory.Exists(destination)) {
            return StampOf(destination) == pin.Stamp
                ? false
                : throw new PackageException($"there is already a sysroot for {pin.Triple} at {destination}, not the one 'sable target add' provides: remove it with 'sable target remove {pin.Triple}' to replace it");
        }

        var downloads = Directory.CreateTempSubdirectory("sable-sysroot-");
        var parent = Path.GetDirectoryName(Path.GetFullPath(destination))!;
        Directory.CreateDirectory(parent);
        var temporary = Path.Combine(parent, $"{Path.GetFileName(destination)}.tmp-{Guid.NewGuid():N}");
        try {
            // Every package is checked before any is opened.
            List<string> files = [];
            foreach (var package in pin.Packages) {
                var name = package.Path[(package.Path.LastIndexOf('/') + 1)..];
                var file = Path.Combine(downloads.FullName, name);
                Toolchains.Fetch(archive, package.Path, file, $"there is no {package.Path} at {archive}");
                string actual;
                using (var stream = File.OpenRead(file)) {
                    actual = Convert.ToHexStringLower(SHA256.HashData(stream));
                }

                if (!string.Equals(actual, package.Sha256, StringComparison.OrdinalIgnoreCase)) {
                    throw new PackageException($"{name} from {archive} does not match its pinned checksum (SHA-256 {actual}, not {package.Sha256}), so the sysroot for {pin.Triple} was not installed");
                }

                files.Add(file);
            }

            Directory.CreateDirectory(temporary);
            List<(string Link, string Target)> links = [];
            foreach (var file in files) {
                ExtractDeb(file, temporary, links);
            }

            MaterialiseLinks(temporary, links);
            File.WriteAllText(Path.Combine(temporary, StampFile), pin.Stamp);
            Directory.Move(temporary, destination);
            return true;
        } finally {
            downloads.Delete(true);
            if (Directory.Exists(temporary)) {
                Directory.Delete(temporary, true);
            }
        }
    }

    /// <summary>Removes the sysroot at <paramref name="directory" />.</summary>
    public static void Remove(string triple, string directory) {
        if (!Directory.Exists(directory)) {
            throw new PackageException($"there is no sysroot for {triple} at {directory}");
        }

        Directory.Delete(directory, true);
    }

    /// <summary>
    ///     Takes the files a build needs out of the <c>.deb</c>
    ///     <paramref name="deb" /> into <paramref name="root" />; its links are
    ///     added to <paramref name="links" />, each as the path it is at and
    ///     the one it names — absolute from <paramref name="root" />, or
    ///     relative to the link's directory.
    /// </summary>
    static void ExtractDeb(string deb, string root, List<(string Link, string Target)> links) {
        var name = Path.GetFileName(deb);
        using var file = File.OpenRead(deb);
        Span<byte> magic = stackalloc byte[8];
        if (file.ReadAtLeast(magic, 8, throwOnEndOfStream: false) != 8 || !magic.SequenceEqual("!<arch>\n"u8)) {
            throw new PackageException($"{name} is not a Debian package: it is not an ar archive");
        }

        var header = new byte[60];
        while (file.ReadAtLeast(header, 60, throwOnEndOfStream: false) == 60) {
            var member = Encoding.ASCII.GetString(header, 0, 16).TrimEnd().TrimEnd('/');
            if (!long.TryParse(Encoding.ASCII.GetString(header, 48, 10).Trim(), out var size) || size < 0) {
                throw new PackageException($"{name} is not a Debian package: its member {member} has no size");
            }

            if (!member.StartsWith("data.tar", StringComparison.Ordinal)) {
                file.Seek(size + (size & 1), SeekOrigin.Current);
                continue;
            }

            var data = new byte[size];
            file.ReadExactly(data);
            using var compressed = new MemoryStream(data);
            using Stream tar = member switch {
                "data.tar" => compressed,
                "data.tar.zst" => new ZstandardStream(compressed, CompressionMode.Decompress),
                "data.tar.gz" => new GZipStream(compressed, CompressionMode.Decompress),
                _ => throw new PackageException($"{name} keeps its files in {member}, which this toolchain cannot read (it reads zstd and gzip)"),
            };
            ExtractTar(tar, root, links, name);
            return;
        }

        throw new PackageException($"{name} is not a Debian package: it has no data.tar");
    }

    static void ExtractTar(Stream stream, string root, List<(string Link, string Target)> links, string name) {
        using var reader = new TarReader(stream);
        while (reader.GetNextEntry() is { } entry) {
            if (Relative(entry.Name) is not { } relative) {
                throw new PackageException($"{name} has a file outside its root, {entry.Name}, so it was not installed");
            }

            if (!Wanted(relative)) {
                continue;
            }

            var path = Path.Combine(root, relative);
            switch (entry.EntryType) {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(path);
                    break;
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile:
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, overwrite: true);
                    break;
                case TarEntryType.SymbolicLink:
                    links.Add((relative, entry.LinkName));
                    break;
                case TarEntryType.HardLink:
                    // A hard link names its file from the archive's root.
                    links.Add((relative, "/" + (Relative(entry.LinkName) ?? throw new PackageException($"{name} links {entry.Name} outside its root"))));
                    break;
            }
        }
    }

    /// <summary>A path in a package's archive without its <c>./</c>, with <c>/</c> between its parts; null for one that leaves the root.</summary>
    static string? Relative(string path) {
        List<string> parts = [];
        foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (part == "..") {
                return null;
            }

            if (part != ".") {
                parts.Add(part);
            }
        }

        return string.Join('/', parts);
    }

    /// <summary>Whether a build needs what is at <paramref name="relative" />: libraries, start-up objects and headers, not documentation or programs.</summary>
    static bool Wanted(string relative) =>
        relative.Length > 0 && ((string[])["lib", "lib64", "usr/lib", "usr/lib64", "usr/include"])
            .Any(p => relative == p || relative.StartsWith(p + "/", StringComparison.Ordinal));

    /// <summary>
    ///     Makes each link a copy of what it names, once that is there: a link
    ///     may name another link, or a file under a linked directory. One that
    ///     names nothing in the sysroot, or a place outside it, is left out.
    /// </summary>
    static void MaterialiseLinks(string root, List<(string Link, string Target)> links) {
        var full = Path.GetFullPath(root);
        var pending = links;
        while (pending.Count > 0) {
            List<(string Link, string Target)> left = [];
            foreach (var (link, target) in pending) {
                var named = target.StartsWith('/') ? target[1..] : $"{(link.LastIndexOf('/') is var slash and >= 0 ? link[..slash] : "")}/{target}";
                var source = Path.GetFullPath(Path.Combine(full, named.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar)));
                if (!source.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.Ordinal)) {
                    continue;
                }

                var path = Path.Combine(full, link.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(source)) {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.Copy(source, path, overwrite: true);
                } else if (Directory.Exists(source)) {
                    CopyDirectory(source, path);
                } else {
                    left.Add((link, target));
                }
            }

            if (left.Count == pending.Count) {
                return;
            }

            pending = left;
        }
    }

    static void CopyDirectory(string source, string target) {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source)) {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var directory in Directory.GetDirectories(source)) {
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }
}
