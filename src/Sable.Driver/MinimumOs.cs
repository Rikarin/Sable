using Sable.CodeGen;
using Sable.Syntax;

namespace Sable.Driver;

/// <summary>
///     The oldest version of the target's system a build is for
///     (docs/05 §5.2.12): <c>--min-os</c>, else a version the triple names
///     (<c>arm64-apple-macosx14.0</c>), else the manifest's
///     <c>[targets."&lt;triple&gt;"] min-os</c>, else its <c>[platforms]</c>
///     entry for the system, else the system's default
///     (<see cref="OsVersions.DefaultMinimum" />), which is also the oldest the
///     standard library is for.
/// </summary>
public static class MinimumOs {
    /// <summary>
    ///     <paramref name="target" /> (null for this machine) for the version
    ///     <paramref name="written" />; null with why when it is no version, the
    ///     system has none, or it is older than the standard library is for.
    ///     <paramref name="from" /> names where it was written, for the error.
    /// </summary>
    public static NativeTarget? Apply(NativeTarget? target, string written, string from, out string? error) {
        var on = target ?? NativeTarget.Host;
        error = Check(on.Os, written, from, out var version);
        return error is null ? on.WithMinimumOs(version) : null;
    }

    /// <summary>Why <paramref name="written" /> is no minimum for <paramref name="os" />; null when it is one.</summary>
    public static string? Check(string os, string written, string from, out Version? version) {
        version = OsVersions.Parse(written);
        if (version is null) {
            return $"{from} is a version of one to three numbers, as \"14\" or \"10.0.19041\", not '{written}'";
        }

        if (!OsVersions.HasVersions(os)) {
            return $"{from} is for a system with versions, macOS, iOS, Windows or Android, and this builds for {os}";
        }

        if (OsVersions.DefaultMinimum(os) is { } oldest && version < oldest) {
            return $"{from} is {OsVersions.Display(version)}, and the standard library is for {os} {OsVersions.Display(oldest)} and later";
        }

        return null;
    }
}
