namespace Sable.Syntax;

/// <summary>
///     The fenced <c>sable</c> blocks of doc comments (spec/SYNTAX.md §25),
///     which <c>sable test --doc</c> runs as tests with the file's imports: a
///     block whose info string says <c>ignore</c> (<c>```sable ignore</c>),
///     and one of another language, is not one.
/// </summary>
public static class DocExampleBlocks {
    /// <summary>Every example's code in a file's text, in order.</summary>
    public static IEnumerable<string> In(string text) {
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++) {
            if (!IsDocLine(lines[i])) {
                continue;
            }

            var start = i;
            while (i < lines.Length && IsDocLine(lines[i])) {
                i++;
            }

            foreach (var (_, code) in Within(lines, start, i)) {
                yield return code;
            }
        }
    }

    /// <summary>A line of a <c>///</c> doc comment.</summary>
    public static bool IsDocLine(string line) {
        var text = line.TrimStart();
        return text.StartsWith("///", StringComparison.Ordinal) && !text.StartsWith("////", StringComparison.Ordinal);
    }

    /// <summary>The examples among the doc lines from <paramref name="start" /> to <paramref name="end" />: the 1-based line each one's code starts on, and the code.</summary>
    public static IEnumerable<(int Line, string Code)> Within(string[] lines, int start, int end) {
        for (var i = start; i < end; i++) {
            var text = Content(lines[i]).Trim();
            if (!text.StartsWith("```", StringComparison.Ordinal)) {
                continue;
            }

            var info = text[3..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var wanted = info is ["sable", ..] && !info.Contains("ignore");
            var code = new System.Text.StringBuilder();
            var first = i + 1;
            for (i++; i < end && !Content(lines[i]).Trim().StartsWith("```", StringComparison.Ordinal); i++) {
                code.Append(Content(lines[i])).Append('\n');
            }

            if (wanted) {
                yield return (first + 1, code.ToString());
            }
        }
    }

    /// <summary>A doc line without its '///' and the one space after it.</summary>
    static string Content(string line) {
        var text = line.TrimStart()[3..].TrimEnd('\r');
        return text.StartsWith(' ') ? text[1..] : text;
    }
}
