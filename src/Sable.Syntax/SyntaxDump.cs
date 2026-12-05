using System.Globalization;
using System.Text;
using Sable.Syntax.Green;

namespace Sable.Syntax;

/// <summary>
///     A parsed file as text (#496): its green tree and its syntax
///     diagnostics, written the same way by every compiler that parses
///     Sable, so that the compiler written in Sable can be compared with this
///     one byte for byte (<c>sable dump tree</c>, <c>tools/selfhost/compare</c>).
/// </summary>
/// <remarks>
///     <para>
///         A node is a line of its kind and its full span; its slots follow,
///         indented, an empty slot as <c>-</c> so that slots keep their
///         places. A list is <c>List</c>. A token is its kind, span and text,
///         then what else it carries: <c>missing</c>, <c>terminates</c> (a
///         statement ends after it), its value, an interpolated string's
///         parts, and its leading and trailing trivia.
///     </para>
///     <para>
///         Every offset is in UTF-8 bytes from the start of the file — what a
///         compiler that keeps text as UTF-8 counts — whatever the compiler
///         counts in itself. Text is quoted with <c>\\</c>, <c>\"</c>,
///         <c>\n</c>, <c>\r</c>, <c>\t</c> and <c>\u{X}</c> for any other
///         control character; the rest is written as it is. A
///         floating-point value is its IEEE bits in hexadecimal, so that no
///         one's way of printing a double has to agree with another's.
///     </para>
/// </remarks>
public static class SyntaxDump {
    /// <summary>The tree's dump, then its diagnostics' (<see cref="Diagnostics" />).</summary>
    public static string Of(SyntaxTree tree) {
        var builder = new StringBuilder();
        var offsets = new Utf8Offsets(tree.Text.Text);
        Write(builder, tree.Root.Green, 0, 0, offsets);
        foreach (var diagnostic in tree.Diagnostics) {
            builder.Append(Diagnostic(diagnostic, offsets, null)).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    ///     The lexer's tokens of a text, a line each as <see cref="Of" /> writes
    ///     a token, before the parser has split or rebuilt any; then the
    ///     lexer's diagnostics. The layer under the tree, which a port of the
    ///     lexer is held to before there is a parser to make trees.
    /// </summary>
    public static string Tokens(SourceText text, ParseOptions options) {
        var tokens = Lexer.TokenizeGreen(text, options, out var diagnostics, out _);
        var builder = new StringBuilder();
        var offsets = new Utf8Offsets(text.Text);
        var position = 0;
        foreach (var token in tokens) {
            WriteToken(builder, token, position, offsets);
            position += token.FullWidth;
        }

        foreach (var diagnostic in diagnostics) {
            builder.Append(Diagnostic(diagnostic, offsets, null)).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    ///     A diagnostic as a line: its severity, code, span in UTF-8 bytes and
    ///     message, then each related place as <c>  related start..end message</c>.
    /// </summary>
    public static string Diagnostic(Diagnostic diagnostic, string text) => Diagnostic(diagnostic, new Utf8Offsets(text), null);

    /// <summary>
    ///     As <see cref="Diagnostic(Sable.Syntax.Diagnostic, string)" />, with each
    ///     related place in a file of its own in that file's UTF-8 offsets:
    ///     <paramref name="textOf" /> gives the text of the file whose root a
    ///     place's anchor is under, or null for <paramref name="text" />'s.
    /// </summary>
    public static string Diagnostic(Diagnostic diagnostic, string text, Func<SyntaxNode, string?> textOf) =>
        Diagnostic(diagnostic, new Utf8Offsets(text), textOf);

    static string Diagnostic(Diagnostic diagnostic, Utf8Offsets offsets, Func<SyntaxNode, string?>? textOf) {
        var builder = new StringBuilder();
        builder.Append(diagnostic.Severity switch {
            DiagnosticSeverity.Error => "error",
            DiagnosticSeverity.Warning => "warning",
            var other => other.ToString().ToLowerInvariant(),
        });
        builder.Append(' ').Append(diagnostic.Id).Append(' ');
        Span(builder, offsets, diagnostic.Span.Start, diagnostic.Span.End);
        builder.Append(' ');
        Quote(builder, diagnostic.Message);
        foreach (var related in diagnostic.Related) {
            builder.Append("\n  related ");
            var relatedOffsets = related.Anchor is { } anchor && textOf?.Invoke(RootOf(anchor)) is { } other
                ? new Utf8Offsets(other)
                : offsets;
            Span(builder, relatedOffsets, related.Span.Start, related.Span.End);
            builder.Append(' ');
            Quote(builder, related.Message);
        }

        return builder.ToString();
    }

    static SyntaxNode RootOf(SyntaxNode node) {
        while (node.Parent is { } parent) {
            node = parent;
        }

        return node;
    }

    static void Write(StringBuilder builder, GreenNode? node, int position, int depth, Utf8Offsets offsets) {
        builder.Append(' ', depth * 2);
        if (node is null) {
            builder.Append("-\n");
            return;
        }

        if (node is GreenToken token) {
            WriteToken(builder, token, position, offsets);
            return;
        }

        builder.Append(node.IsList ? "List" : node.Kind.ToString()).Append(' ');
        Span(builder, offsets, position, position + node.FullWidth);
        builder.Append('\n');
        var at = position;
        for (var i = 0; i < node.SlotCount; i++) {
            var slot = node.GetSlot(i);
            Write(builder, slot, at, depth + 1, offsets);
            at += slot?.FullWidth ?? 0;
        }
    }

    static void WriteToken(StringBuilder builder, GreenToken token, int position, Utf8Offsets offsets) {
        var start = position + token.LeadingTriviaWidth;
        builder.Append(token.Kind.ToString()).Append(' ');
        Span(builder, offsets, start, start + token.Text.Length);
        builder.Append(' ');
        Quote(builder, token.Text);
        if (token.IsMissing) {
            builder.Append(" missing");
        }

        if (token.TerminatesStatement) {
            builder.Append(" terminates");
        }

        if (token.Value is { } value) {
            builder.Append(" value=");
            Value(builder, value);
        }

        if (token.Parts.Length > 0) {
            builder.Append(" parts=[");
            for (var i = 0; i < token.Parts.Length; i++) {
                var part = token.Parts[i];
                builder.Append(i == 0 ? "" : ", ").Append(part.Kind == StringPartKind.Literal ? "literal " : "hole ");
                Span(builder, offsets, start + part.Span.Start, start + part.Span.End);
                builder.Append(' ');
                Quote(builder, part.Text);
            }

            builder.Append(']');
        }

        Trivia(builder, " leading=", token.Leading, position, offsets);
        Trivia(builder, " trailing=", token.Trailing, start + token.Text.Length, offsets);
        builder.Append('\n');
    }

    static void Trivia(StringBuilder builder, string label, IReadOnlyList<GreenTrivia> trivia, int position, Utf8Offsets offsets) {
        if (trivia.Count == 0) {
            return;
        }

        builder.Append(label).Append('[');
        var at = position;
        for (var i = 0; i < trivia.Count; i++) {
            builder.Append(i == 0 ? "" : ", ").Append(trivia[i].Kind.ToString()).Append(' ');
            Span(builder, offsets, at, at + trivia[i].FullWidth);
            builder.Append(' ');
            Quote(builder, trivia[i].Text);
            at += trivia[i].FullWidth;
        }

        builder.Append(']');
    }

    /// <summary>A token's value as the dump writes it.</summary>
    public static void Value(StringBuilder builder, object value) {
        switch (value) {
            case bool b:
                builder.Append(b ? "true" : "false");
                break;
            case string s:
                Quote(builder, s);
                break;
            case double d:
                builder.Append("double 0x").Append(BitConverter.DoubleToUInt64Bits(d).ToString("x16", CultureInfo.InvariantCulture));
                break;
            case float f:
                builder.Append("float 0x").Append(BitConverter.SingleToUInt32Bits(f).ToString("x8", CultureInfo.InvariantCulture));
                break;
            case ulong u:
                builder.Append("integer ").Append(u.ToString(CultureInfo.InvariantCulture));
                break;
            case UInt128 big:
                builder.Append("integer ").Append(big.ToString(CultureInfo.InvariantCulture));
                break;
            case IFormattable formattable:
                builder.Append(value.GetType().Name).Append(' ').Append(formattable.ToString(null, CultureInfo.InvariantCulture));
                break;
            default:
                builder.Append(value.GetType().Name).Append(' ');
                Quote(builder, value.ToString() ?? "");
                break;
        }
    }

    /// <summary>A span as the dump writes it: in bytes, from <paramref name="start" /> to <paramref name="end" />.</summary>
    public static void Span(StringBuilder builder, Utf8Offsets offsets, int start, int end) =>
        builder.Append(offsets.Of(start).ToString(CultureInfo.InvariantCulture)).Append("..").Append(offsets.Of(end).ToString(CultureInfo.InvariantCulture));

    /// <summary><paramref name="text" /> quoted as the dump quotes text.</summary>
    public static void Quote(StringBuilder builder, string text) {
        builder.Append('"');
        for (var i = 0; i < text.Length; i++) {
            var c = text[i];
            switch (c) {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (c < 0x20 || c == 0x7f || char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) && !(char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(text[i - 1]))) {
                        // A control character, or half of a pair UTF-8 cannot write.
                        builder.Append("\\u{").Append(((int)c).ToString("X", CultureInfo.InvariantCulture)).Append('}');
                    } else {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
    }

    /// <summary>UTF-16 offsets into a text, as UTF-8 offsets.</summary>
    public sealed class Utf8Offsets(string text) {
        readonly int[] _prefix = Build(text);

        static int[] Build(string text) {
            var prefix = new int[text.Length + 1];
            var bytes = 0;
            for (var i = 0; i < text.Length; i++) {
                prefix[i] = bytes;
                var c = text[i];
                bytes += c < 0x80 ? 1
                    : c < 0x800 ? 2
                    : char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2
                    : char.IsLowSurrogate(c) && i > 0 && char.IsHighSurrogate(text[i - 1]) ? 2
                    : 3;
            }

            prefix[text.Length] = bytes;
            return prefix;
        }

        public int Of(int offset) => _prefix[Math.Clamp(offset, 0, _prefix.Length - 1)];
    }
}
