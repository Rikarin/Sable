namespace Sable.Syntax;

/// <summary>
///     The versions of an operating system that <c>@available</c>,
///     <c>#available</c>, a package's <c>platforms</c> and <c>--min-os</c>
///     write: one to three numbers, <c>"14"</c>, <c>"14.1"</c>,
///     <c>"10.0.19041"</c> (docs/05 §5.2.12). Only macOS and Windows have them:
///     a Linux distribution's version says nothing of what it has, and WASI is
///     a host's sandbox.
/// </summary>
public static class OsVersions {
    /// <summary>
    ///     The oldest version of each system a build is for when nothing says
    ///     otherwise: macOS 13, as the toolchains of today still build for, and
    ///     Windows 10, the oldest Microsoft supports. Null for a system with no
    ///     versions.
    /// </summary>
    public static Version? DefaultMinimum(string os) => os switch {
        "macos" => new(13, 0, 0),
        "windows" => new(10, 0, 0),
        _ => null,
    };

    /// <summary>Whether the system has versions to require.</summary>
    public static bool HasVersions(string os) => os is "macos" or "windows";

    /// <summary>A version as written, with three parts, missing ones 0; null for what is not one.</summary>
    public static Version? Parse(string text) {
        var parts = text.Split('.');
        if (parts.Length is 0 or > 3) {
            return null;
        }

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++) {
            if (parts[i].Length is 0 or > 9 || !parts[i].All(char.IsAsciiDigit)) {
                return null;
            }

            numbers[i] = int.Parse(parts[i], System.Globalization.CultureInfo.InvariantCulture);
        }

        return new(numbers[0], numbers[1], numbers[2]);
    }

    /// <summary>A version as a person writes it: <c>13</c>, <c>14.1</c>, <c>10.0.19041</c>.</summary>
    public static string Display(Version version) =>
        version.Build > 0 ? $"{version.Major}.{version.Minor}.{version.Build}"
        : version.Minor > 0 ? $"{version.Major}.{version.Minor}"
        : $"{version.Major}";
}
