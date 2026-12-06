using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Sable.Driver.Packages;

namespace Sable.Driver;

/// <summary>An installed toolchain: its version and the directory holding its <c>sable</c>.</summary>
public sealed record InstalledToolchain(string Version, string Directory);

/// <summary>
///     <c>sable toolchain</c> (docs/05 §5.1): toolchains installed side by side
///     under <c>$SABLE_HOME/toolchains/&lt;version&gt;/</c>, and a workspace's pin
///     on one in a <c>sable-toolchain</c> file at its root — so that the
///     toolchain version, which with the manifest and the lock file determines
///     the artifact, is written down and used.
/// </summary>
/// <remarks>
///     <para>
///         A pinned workspace is built by the pinned toolchain: the <c>sable</c>
///         on the path hands the command to it, as rustup's proxies do. A pin on
///         a toolchain that is not installed is an error naming the command that
///         installs it, never a silent build with another.
///     </para>
///     <para>
///         <c>install</c> downloads a released toolchain — the archive a GitHub
///         release carries for this platform (.github/workflows/release.yml),
///         checked against the release's <c>SHA256SUMS</c> — or takes one from
///         a build of it: a directory with <c>sable</c> (or <c>sable.dll</c>)
///         in it, or a <c>.tar</c> or <c>.tar.gz</c> of one.
///     </para>
/// </remarks>
public static class Toolchains {
    /// <summary>The file at a workspace's root naming the toolchain it is built with.</summary>
    public const string PinFile = "sable-toolchain";

    /// <summary>Set in the environment of a toolchain this one hands a command to, so that it does not hand it on again.</summary>
    const string ActiveVariable = "SABLE_TOOLCHAIN_ACTIVE";

    /// <summary>The running toolchain's version: the driver's, without its build metadata.</summary>
    public static string RunningVersion {
        get {
            var informational = typeof(Toolchains).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            return plus < 0 ? informational : informational[..plus];
        }
    }

    /// <summary>The running toolchain's build: the commit it was built from, when the build recorded it, else its assembly's identity.</summary>
    public static string RunningBuild {
        get {
            var informational = typeof(Toolchains).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            return plus >= 0 && informational.Length > plus + 1
                ? informational[(plus + 1)..][..Math.Min(12, informational.Length - plus - 1)]
                : typeof(Toolchains).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];
        }
    }

    public static string Directory(string home) => Path.Combine(home, "toolchains");

    /// <summary>
    ///     Where released toolchains are downloaded from, when set: a URL, or a
    ///     directory laid out as a release server is,
    ///     <c>v&lt;version&gt;/sable-&lt;version&gt;-&lt;platform&gt;.tar.gz</c>
    ///     beside <c>v&lt;version&gt;/SHA256SUMS</c>.
    /// </summary>
    public const string ReleasesVariable = "SABLE_RELEASES";

    /// <summary>The release server when <see cref="ReleasesVariable" /> is not set: the repository's GitHub releases.</summary>
    public const string DefaultReleases = "https://github.com/Rikarin/Sable/releases/download";

    /// <summary>The release server in effect: <see cref="ReleasesVariable" />'s, else <see cref="DefaultReleases" />.</summary>
    public static string Releases =>
        Environment.GetEnvironmentVariable(ReleasesVariable) is { Length: > 0 } releases ? releases : DefaultReleases;

    /// <summary>
    ///     The platform a release is packaged for that runs here, as its
    ///     archive names it (.NET's runtime identifier, which
    ///     tools/release/package.sh publishes for); null where there is none.
    /// </summary>
    public static string? ReleasePlatform =>
        (OperatingSystem.IsLinux(), OperatingSystem.IsMacOS(), OperatingSystem.IsWindows(), RuntimeInformation.OSArchitecture) switch {
            (true, _, _, Architecture.X64) => "linux-x64",
            (true, _, _, Architecture.Arm64) => "linux-arm64",
            (_, true, _, Architecture.Arm64) => "osx-arm64",
            (_, _, true, Architecture.X64) => "win-x64",
            _ => null,
        };

    /// <summary>
    ///     Downloads the released toolchain <paramref name="version" /> for this
    ///     platform from <paramref name="releases" /> (see
    ///     <see cref="ReleasesVariable" />), checks it against the release's
    ///     checksums and installs it; returns where.
    /// </summary>
    public static string Download(string home, string version, string releases) {
        CheckVersion(version);
        var target = Path.Combine(Directory(home), version);
        if (System.IO.Directory.Exists(target)) {
            throw new PackageException($"toolchain {version} is already installed at {target}");
        }

        var platform = ReleasePlatform
            ?? throw new PackageException($"no toolchain is released for {RuntimeInformation.OSDescription} on {RuntimeInformation.OSArchitecture}: build one from source and install it with 'sable toolchain install {version} --from <build>'");
        var name = $"sable-{version}-{platform}.tar.gz";
        var temporary = System.IO.Directory.CreateTempSubdirectory("sable-toolchain-");
        try {
            var archive = Path.Combine(temporary.FullName, name);
            Fetch(releases, $"v{version}/{name}", archive, $"there is no toolchain {version} for {platform} at {releases}");
            var sums = Path.Combine(temporary.FullName, "SHA256SUMS");
            Fetch(releases, $"v{version}/SHA256SUMS", sums, $"the release of {version} at {releases} has no SHA256SUMS to check {name} against");
            var expected = File.ReadLines(sums)
                .Select(static l => l.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                .FirstOrDefault(p => p is [_, var file] && file.TrimStart('*') == name)?[0]
                ?? throw new PackageException($"the SHA256SUMS of {version} does not list {name}");
            string actual;
            using (var stream = File.OpenRead(archive)) {
                actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            }

            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) {
                throw new PackageException($"{name} does not match its checksum in the release's SHA256SUMS, so it was not installed");
            }

            return Install(home, version, archive);
        } finally {
            temporary.Delete(true);
        }
    }

    /// <summary>
    ///     Copies <paramref name="path" /> under <paramref name="releases" />, a URL
    ///     or a directory, to <paramref name="destination" />; <paramref name="missing" />
    ///     is the error when it is not there. Sysroots are fetched the same way.
    /// </summary>
    internal static void Fetch(string releases, string path, string destination, string missing) {
        if (!releases.Contains("://", StringComparison.Ordinal)) {
            var source = Path.Combine(releases, path);
            if (!File.Exists(source)) {
                throw new PackageException(missing);
            }

            File.Copy(source, destination);
            return;
        }

        var url = releases.TrimEnd('/') + "/" + path;
        try {
            using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            using var response = client.Send(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) {
                throw new PackageException(missing);
            }

            response.EnsureSuccessStatusCode();
            using var body = response.Content.ReadAsStream();
            using var file = File.Create(destination);
            body.CopyTo(file);
        } catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) {
            throw new PackageException($"cannot download {url}: {e.Message}");
        }
    }

    /// <summary>Every toolchain installed under <paramref name="home" />, by version.</summary>
    public static IReadOnlyList<InstalledToolchain> Installed(string home) {
        var root = Directory(home);
        if (!System.IO.Directory.Exists(root)) {
            return [];
        }

        return [
            ..System.IO.Directory.GetDirectories(root)
                .Where(static d => Entry(d) is not null)
                .Select(static d => new InstalledToolchain(Path.GetFileName(d), d))
                .OrderBy(static t => SemVersion.TryParse(t.Version, out var v, out _) ? v : null)
                .ThenBy(static t => t.Version, StringComparer.Ordinal),
        ];
    }

    /// <summary>The pin in effect in <paramref name="directory" />: the nearest <c>sable-toolchain</c> at or above it, with where it is.</summary>
    public static (string Version, string File)? Pin(string directory) {
        for (var current = new DirectoryInfo(Path.GetFullPath(directory)); current is not null; current = current.Parent) {
            var file = Path.Combine(current.FullName, PinFile);
            if (File.Exists(file)) {
                var version = File.ReadAllLines(file).Select(static l => l.Trim()).FirstOrDefault(static l => l.Length > 0 && !l.StartsWith('#'));
                return version is null ? null : (version, file);
            }
        }

        return null;
    }

    /// <summary>
    ///     Pins the workspace in <paramref name="directory" /> (or the directory
    ///     itself, outside one) to <paramref name="version" />; returns the file written.
    /// </summary>
    public static string WritePin(string directory, string version) {
        CheckVersion(version);
        var root = Workspace.FindManifestDirectory(directory) is null ? Path.GetFullPath(directory) : Workspace.Load(directory).Root;
        var file = Path.Combine(root, PinFile);
        File.WriteAllText(file, version + "\n");
        return file;
    }

    /// <summary>
    ///     Installs the toolchain at <paramref name="source" /> — a build's
    ///     directory, or a <c>.tar</c> / <c>.tar.gz</c> of one — as
    ///     <paramref name="version" />; returns where.
    /// </summary>
    public static string Install(string home, string version, string source) {
        CheckVersion(version);
        var target = Path.Combine(Directory(home), version);
        if (System.IO.Directory.Exists(target)) {
            throw new PackageException($"toolchain {version} is already installed at {target}; 'sable toolchain uninstall {version}' first to replace it");
        }

        var temporary = target + $".tmp-{Guid.NewGuid():N}";
        System.IO.Directory.CreateDirectory(temporary);
        try {
            if (System.IO.Directory.Exists(source)) {
                Copy(source, temporary);
            } else if (File.Exists(source) && (source.EndsWith(".tar", StringComparison.Ordinal) || source.EndsWith(".tar.gz", StringComparison.Ordinal) || source.EndsWith(".tgz", StringComparison.Ordinal))) {
                using var file = File.OpenRead(source);
                using Stream stream = source.EndsWith(".tar", StringComparison.Ordinal) ? file : new GZipStream(file, CompressionMode.Decompress);
                TarFile.ExtractToDirectory(stream, temporary, overwriteFiles: false);
            } else {
                throw new PackageException($"'{source}' is not a toolchain: give the directory of a build of sable, or a .tar or .tar.gz of one");
            }

            // An archive may hold the toolchain one directory down.
            var root = Entry(temporary) is not null ? temporary
                : System.IO.Directory.GetDirectories(temporary) is [var only] && Entry(only) is not null ? only
                : throw new PackageException($"'{source}' has no sable or sable.dll in it, so it is not a toolchain");
            System.IO.Directory.CreateDirectory(Directory(home));
            System.IO.Directory.Move(root, target);
            return target;
        } finally {
            if (System.IO.Directory.Exists(temporary)) {
                System.IO.Directory.Delete(temporary, true);
            }
        }
    }

    /// <summary>
    ///     Removes an installed toolchain. The default one is refused: removing
    ///     it would leave <c>$SABLE_HOME/bin/sable</c> running nothing, which
    ///     every command outside a pinned workspace would then fail on.
    /// </summary>
    public static void Uninstall(string home, string version) {
        var target = Path.Combine(Directory(home), version);
        if (!System.IO.Directory.Exists(target)) {
            throw new PackageException($"toolchain {version} is not installed");
        }

        if (Default(home) == version) {
            throw new PackageException($"toolchain {version} is the default, which {DefaultEntry(home)} runs, so it was not removed: make another the default first with 'sable toolchain default <version>', or remove {DefaultEntry(home)}");
        }

        System.IO.Directory.Delete(target, true);
    }

    /// <summary>
    ///     On Windows, the file naming the default toolchain, which
    ///     <c>bin\sable.cmd</c> reads (see <see cref="SetDefault" />).
    /// </summary>
    public const string DefaultFile = "default-toolchain";

    /// <summary>
    ///     What runs the default toolchain: <c>$SABLE_HOME/bin/sable</c>, a
    ///     link; on Windows <c>bin\sable.cmd</c>, a script that reads
    ///     <see cref="DefaultFile" />.
    /// </summary>
    public static string DefaultEntry(string home) => Path.Combine(home, "bin", OperatingSystem.IsWindows() ? "sable.cmd" : "sable");

    /// <summary>
    ///     The default toolchain: the one <see cref="DefaultEntry" /> runs, by
    ///     version, whether or not it is still installed; null when there is
    ///     none, or when <c>bin/sable</c> is not a link to a toolchain.
    /// </summary>
    public static string? Default(string home) {
        if (OperatingSystem.IsWindows()) {
            var file = Path.Combine(home, DefaultFile);
            return File.Exists(file) && File.Exists(DefaultEntry(home)) ? File.ReadAllLines(file).Select(static l => l.Trim()).FirstOrDefault(static l => l.Length > 0) : null;
        }

        var link = DefaultEntry(home);
        if (new FileInfo(link).LinkTarget is not { } target) {
            return null;
        }

        // install.sh writes ../toolchains/<version>/sable; an absolute link is read too.
        var resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(link)!, target));
        var directory = Path.GetDirectoryName(resolved);
        return directory is not null && Path.GetFileName(resolved) == "sable"
            && string.Equals(Path.GetDirectoryName(directory), Path.GetFullPath(Directory(home)), StringComparison.Ordinal)
            ? Path.GetFileName(directory)
            : null;
    }

    /// <summary>
    ///     Makes the installed toolchain <paramref name="version" /> the one
    ///     <see cref="DefaultEntry" /> runs. On macOS and Linux that is a link,
    ///     <c>bin/sable</c> → <c>../toolchains/&lt;version&gt;/sable</c>, as
    ///     tools/release/install.sh writes it: written beside the old one and
    ///     moved over it, so an interrupted switch leaves the old one. On
    ///     Windows, where a link needs developer mode or an administrator,
    ///     <c>bin\sable.cmd</c> is a script that never changes and runs the
    ///     toolchain <see cref="DefaultFile" /> names; that file is replaced the
    ///     same way. (Rewriting the script itself could break a <c>sable</c>
    ///     running from it, as cmd.exe reads a script while it runs it.)
    /// </summary>
    public static void SetDefault(string home, string version) {
        CheckVersion(version);
        var directory = Path.Combine(Directory(home), version);
        if (!System.IO.Directory.Exists(directory) || Entry(directory) is null) {
            throw new PackageException($"toolchain {version} is not installed: 'sable toolchain install {version}' installs it");
        }

        var native = OperatingSystem.IsWindows() ? "sable.exe" : "sable";
        if (!File.Exists(Path.Combine(directory, native))) {
            throw new PackageException($"toolchain {version} has no {native} to run, only sable.dll, so it cannot be the default");
        }

        var bin = Path.Combine(home, "bin");
        System.IO.Directory.CreateDirectory(bin);
        var entry = DefaultEntry(home);
        if (OperatingSystem.IsWindows()) {
            // A sable.exe beside it (a build published into bin) is found first.
            if (File.Exists(Path.Combine(bin, "sable.exe"))) {
                throw new PackageException($"{Path.Combine(bin, "sable.exe")} is not a toolchain's, and it runs before {entry} would: move it away, or install it as a toolchain with 'sable toolchain install <version> --from <its directory>'");
            }

            if (!File.Exists(entry) || File.ReadAllText(entry) != WindowsShim) {
                Replace(entry, path => File.WriteAllText(path, WindowsShim));
            }

            Replace(Path.Combine(home, DefaultFile), path => File.WriteAllText(path, version + "\r\n"));
            return;
        }

        var existing = new FileInfo(entry);
        if (existing.Exists && existing.LinkTarget is null) {
            throw new PackageException($"{entry} is not a link to a toolchain (a build published there?), so it was left as it is: move it away, or install it as a toolchain with 'sable toolchain install <version> --from <its directory>'");
        }

        Replace(entry, path => File.CreateSymbolicLink(path, $"../toolchains/{version}/sable"));
    }

    /// <summary>
    ///     <c>bin\sable.cmd</c> on Windows: runs the toolchain
    ///     <see cref="DefaultFile" /> names, with the arguments it was given.
    /// </summary>
    static readonly string WindowsShim = """
        @echo off
        rem Runs the default Sable toolchain, which ..\default-toolchain names: 'sable toolchain default <version>' sets it.
        setlocal
        set "SABLE_DEFAULT_TOOLCHAIN="
        if exist "%~dp0..\default-toolchain" set /p SABLE_DEFAULT_TOOLCHAIN=<"%~dp0..\default-toolchain"
        if not defined SABLE_DEFAULT_TOOLCHAIN (
            >&2 echo error: there is no default toolchain: 'sable toolchain default ^<version^>' sets one
            exit /b 1
        )
        if not exist "%~dp0..\toolchains\%SABLE_DEFAULT_TOOLCHAIN%\sable.exe" (
            >&2 echo error: the default toolchain %SABLE_DEFAULT_TOOLCHAIN% is not installed
            exit /b 1
        )
        "%~dp0..\toolchains\%SABLE_DEFAULT_TOOLCHAIN%\sable.exe" %*

        """.ReplaceLineEndings("\r\n");

    /// <summary>Writes <paramref name="path" /> beside it with <paramref name="write" /> and moves it over it, so that it is the old or the new, never half of one.</summary>
    static void Replace(string path, Action<string> write) {
        var temporary = path + ".tmp";
        File.Delete(temporary);
        write(temporary);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    ///     When the current directory is pinned to another toolchain: runs the
    ///     command with it and returns its exit code. Null when this toolchain
    ///     is the one to use.
    /// </summary>
    public static int? Redirect(IReadOnlyList<string> arguments) {
        if (Environment.GetEnvironmentVariable(ActiveVariable) is { Length: > 0 } || Pin(System.IO.Directory.GetCurrentDirectory()) is not var (version, file)) {
            return null;
        }

        if (version == RunningVersion) {
            return null;
        }

        var home = PackageEnvironment.HomeFromProcess;
        var installed = Installed(home).FirstOrDefault(t => t.Version == version);
        if (installed is null || Entry(installed.Directory) is not { } entry) {
            Console.Error.WriteLine($"error: {file} pins toolchain {version}, which is not installed (this is {RunningVersion}); install it with 'sable toolchain install {version}', or change the pin with 'sable toolchain pin {RunningVersion}'");
            return 1;
        }

        var start = entry.EndsWith(".dll", StringComparison.Ordinal) ? new ProcessStartInfo("dotnet") { ArgumentList = { entry } } : new ProcessStartInfo(entry);
        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        start.Environment[ActiveVariable] = version;
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"could not run {entry}");
        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>The program that runs a toolchain in <paramref name="directory" />: its native <c>sable</c>, else its <c>sable.dll</c>.</summary>
    static string? Entry(string directory) {
        foreach (var name in (string[])[OperatingSystem.IsWindows() ? "sable.exe" : "sable", "sable.dll"]) {
            var path = Path.Combine(directory, name);
            if (File.Exists(path)) {
                return path;
            }
        }

        return null;
    }

    static void CheckVersion(string version) {
        if (version.Length == 0 || version.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or '_')) || version.StartsWith('.')) {
            throw new PackageException($"'{version}' is not a toolchain version: write it as 'sable --version' prints it, such as 0.5.0");
        }
    }

    static void Copy(string source, string target) {
        System.IO.Directory.CreateDirectory(target);
        foreach (var file in System.IO.Directory.GetFiles(source)) {
            var copied = Path.Combine(target, Path.GetFileName(file));
            File.Copy(file, copied);
            if (!OperatingSystem.IsWindows()) {
                File.SetUnixFileMode(copied, File.GetUnixFileMode(file));
            }
        }

        foreach (var directory in System.IO.Directory.GetDirectories(source)) {
            Copy(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }
}
