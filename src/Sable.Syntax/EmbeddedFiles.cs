using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Sable.Syntax;

/// <summary>
///     What <c>#embed</c> puts in a program (spec/SYNTAX.md §21, #496): a
///     file's text, or the text of every file of a directory a pattern
///     matches, read as the program is compiled. A path is relative to the
///     directory of the file that embeds it, written with <c>/</c>.
/// </summary>
/// <remarks>
///     What is embedded is part of what a build is: a build cache keys a
///     file by its text and by what it embeds (<see cref="Fingerprint" />),
///     so a build is not reused after an embedded file changes.
/// </remarks>
public static partial class EmbeddedFiles {
    /// <summary>A file's text: null, with why, when it cannot be read or is not UTF-8.</summary>
    public static string? Text(string directory, string path, out string? error) {
        var full = Resolve(directory, path);
        if (!File.Exists(full)) {
            error = $"there is no file '{path}' to embed";
            return null;
        }

        return Decode(File.ReadAllBytes(full), path, out error);
    }

    /// <summary>
    ///     Every file under a directory whose path in it <paramref name="matching" />
    ///     matches (every file when null), by its path in it, in ordinal order:
    ///     null, with why, when the directory is not there or a file is not UTF-8.
    /// </summary>
    /// <remarks>
    ///     The pattern is a glob over the path in the directory: <c>*</c> is
    ///     any run of characters but <c>/</c>, <c>?</c> one of them, and
    ///     <c>**/</c> any number of directories, none included.
    /// </remarks>
    public static IReadOnlyList<(string Path, string Text)>? Directory(string directory, string path, string? matching, out string? error) {
        var full = Resolve(directory, path);
        if (!System.IO.Directory.Exists(full)) {
            error = $"there is no directory '{path}' to embed";
            return null;
        }

        var pattern = matching is null ? null : Glob(matching);
        var files = new List<(string Path, string Text)>();
        foreach (var file in System.IO.Directory.GetFiles(full, "*", SearchOption.AllDirectories)) {
            var relative = Path.GetRelativePath(full, file).Replace('\\', '/');
            if (pattern is not null && !pattern.IsMatch(relative)) {
                continue;
            }

            if (Decode(File.ReadAllBytes(file), path.TrimEnd('/') + "/" + relative, out error) is not { } text) {
                return null;
            }

            files.Add((relative, text));
        }

        files.Sort(static (a, b) => string.CompareOrdinal(a.Path, b.Path));
        error = null;
        return files;
    }

    /// <summary>
    ///     A hash of everything a file's <paramref name="text" /> embeds,
    ///     found by its <c>#embed</c>s whose arguments are string literals —
    ///     the only ones there are — for a build cache to key the file by;
    ///     empty when it embeds nothing.
    /// </summary>
    public static string Fingerprint(string? directory, string text) {
        if (directory is null || !text.Contains("#embed", StringComparison.Ordinal)) {
            return "";
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (Match embed in EmbedPattern().Matches(text)) {
            var path = embed.Groups["path"].Value;
            hash.AppendData(Encoding.UTF8.GetBytes(embed.Value + "\n"));
            if (embed.Groups["directory"].Success) {
                var matching = embed.Groups["matching"].Success ? embed.Groups["matching"].Value : null;
                foreach (var (name, contents) in Directory(directory, path, matching, out _) ?? []) {
                    hash.AppendData(Encoding.UTF8.GetBytes($"{name}\n{contents.Length}\n{contents}\n"));
                }
            } else if (Text(directory, path, out _) is { } contents) {
                hash.AppendData(Encoding.UTF8.GetBytes($"{contents.Length}\n{contents}\n"));
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    static string Resolve(string directory, string path) => Path.GetFullPath(Path.Combine(directory, path));

    static string? Decode(byte[] bytes, string path, out string? error) {
        try {
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            error = null;
            // A byte order mark is no part of the text.
            return text.StartsWith('\uFEFF') ? text[1..] : text;
        } catch (DecoderFallbackException) {
            error = $"'{path}' is not UTF-8 text";
            return null;
        }
    }

    static Regex Glob(string pattern) {
        var builder = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++) {
            if (pattern.AsSpan(i).StartsWith("**/")) {
                builder.Append("(?:[^/]*/)*");
                i += 2;
            } else if (pattern[i] == '*') {
                builder.Append("[^/]*");
            } else if (pattern[i] == '?') {
                builder.Append("[^/]");
            } else {
                builder.Append(Regex.Escape(pattern[i].ToString()));
            }
        }

        return new Regex(builder.Append('$').ToString(), RegexOptions.CultureInvariant);
    }

    [GeneratedRegex("""#embed\(\s*(?:(?<directory>directory:)\s*)?"(?<path>[^"\\]*)"(?:\s*,\s*matching:\s*"(?<matching>[^"\\]*)")?\s*\)""")]
    private static partial Regex EmbedPattern();
}
