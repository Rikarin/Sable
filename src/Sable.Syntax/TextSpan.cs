namespace Sable.Syntax;

/// <summary>An immutable half-open range of characters in a source file.</summary>
public readonly record struct TextSpan(int Start, int Length) {
    public int End => Start + Length;
    public bool IsEmpty => Length == 0;

    public static TextSpan FromBounds(int start, int end) {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start, end);
        return new(start, end - start);
    }

    public bool Contains(int position) => position >= Start && position < End;

    public bool OverlapsWith(TextSpan other) => Math.Max(Start, other.Start) < Math.Min(End, other.End);

    public override string ToString() => $"[{Start}..{End})";
}

/// <summary>A one-based line/column pair, for diagnostics.</summary>
public readonly record struct LinePosition(int Line, int Column) {
    public override string ToString() => $"{Line}:{Column}";
}

/// <summary>
///     Source text plus a lazily built line index. Line terminators recognised are
///     LF, CRLF and bare CR, per spec/lexical.md §1.
/// </summary>
public sealed class SourceText {
    int[]? _lineStarts;

    public string Text { get; }
    public string FileName { get; }

    /// <summary>
    ///     The directory the file is in on disk, where what its <c>#embed</c>
    ///     names is found; null for a text that is no file of a directory
    ///     (one made in memory, or embedded in the compiler).
    /// </summary>
    public string? Directory { get; init; }

    /// <summary>The text of the file at <paramref name="path" />, named by it, in the directory it is in.</summary>
    public static SourceText OfFile(string text, string path) =>
        new(text, path) { Directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) };

    public SourceText(string text, string fileName = "<unknown>") {
        Text = text ?? throw new ArgumentNullException(nameof(text));
        FileName = fileName;
    }

    /// <summary>
    ///     The line index, built on first use. An incremental reparse never needs
    ///     it, and scanning a quarter-megabyte file to build it would cost more
    ///     than the reparse itself.
    /// </summary>
    int[] LineStarts => _lineStarts ??= ComputeLineStarts(Text);

    public int Length => Text.Length;
    public char this[int index] => Text[index];
    public int LineCount => LineStarts.Length;

    /// <summary>Applies an edit, returning the resulting text.</summary>
    public SourceText WithChange(TextChange change) {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(change.Span.End, Text.Length);

        var updated = string.Concat(
            Text.AsSpan(0, change.Span.Start),
            change.NewText,
            Text.AsSpan(change.Span.End)
        );

        return new(updated, FileName) { Directory = Directory };
    }

    public ReadOnlySpan<char> Slice(TextSpan span) => Text.AsSpan(span.Start, span.Length);
    public string ToString(TextSpan span) => Text.Substring(span.Start, span.Length);

    static int[] ComputeLineStarts(string text) {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            if (c == '\r') {
                if (i + 1 < text.Length && text[i + 1] == '\n') {
                    i++;
                }

                starts.Add(i + 1);
            } else if (c == '\n') {
                starts.Add(i + 1);
            }
        }

        return [..starts];
    }

    /// <summary>Maps an absolute character offset to a one-based line/column.</summary>
    /// <summary>The position of a one-based line and column: the inverse of <see cref="GetLinePosition" />.</summary>
    public int GetPosition(LinePosition position) {
        var lineStarts = LineStarts;
        var line = Math.Clamp(position.Line - 1, 0, lineStarts.Length - 1);
        return Math.Min(lineStarts[line] + Math.Max(position.Column - 1, 0), Text.Length);
    }

    public LinePosition GetLinePosition(int position) {
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        var lineStarts = LineStarts;
        var index = Array.BinarySearch(lineStarts, position);
        if (index < 0) {
            index = ~index - 1;
        }

        if (index < 0) {
            index = 0;
        }

        return new(index + 1, position - lineStarts[index] + 1);
    }

    /// <summary>Returns the text of a one-based line, without its terminator.</summary>
    public string GetLineText(int line) {
        ArgumentOutOfRangeException.ThrowIfLessThan(line, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(line, LineCount);
        var lineStarts = LineStarts;
        var start = lineStarts[line - 1];
        var end = line < lineStarts.Length ? lineStarts[line] : Text.Length;
        while (end > start && (Text[end - 1] == '\n' || Text[end - 1] == '\r')) {
            end--;
        }

        return Text[start..end];
    }
}
