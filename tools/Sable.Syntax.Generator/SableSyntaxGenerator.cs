using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sable.Syntax.Generator;

/// <summary>
///     Turns <c>Syntax.xml</c> and <c>SyntaxKind.cs</c> into the Sable
///     compiler's syntax (#496): a <c>@syntax</c> union over Sable.Syntax's
///     green and red trees, from which Sable.Syntax's own generator writes the
///     kinds, a view of each node, its <c>make</c>, the visitor and the
///     rewriter.
/// </summary>
/// <remarks>
///     <para>
///         Each kind of <c>SyntaxKind</c> is a case, in the enum's order: a
///         node's kind with its slots, as <c>Syntax.xml</c> has them; any other
///         a kind of token, <c>@trivia</c> when its name ends in <c>Trivia</c>,
///         <c>@text</c> when SyntaxFacts gives it one spelling.
///         <c>None</c> is Sable.Syntax's list kind, so it is no case. An
///         abstract node is a <c>@base</c> case of the category its name gives
///         (<c>ExpressionSyntax</c>, <c>Expression</c>), in its own base's
///         category; a node is in its base's.
///     </para>
///     <para>
///         A field is a slot of the same name, its first letter lowered — but
///         a name that is a keyword of Sable, which a label may not be, has
///         <c>Name</c> after it (<c>moduleName</c>). A token is a
///         <c>SyntaxToken</c>, a list of tokens a <c>SyntaxTokenList</c>, a
///         list a <c>SyntaxList</c>, a separated list a
///         <c>SeparatedSyntaxList</c> and a node its view; an optional token or
///         node is optional.
///     </para>
/// </remarks>
public static partial class SableSyntaxGenerator {
    /// <summary>
    ///     Every file of the Sable compiler's syntax, by its path relative to
    ///     the repository's root: the union, the error codes and the kinds'
    ///     numbers. Sable's keywords are SyntaxFacts's, which no slot's
    ///     label may be; a token of fixed text has it as <c>@text</c>.
    /// </summary>
    public static IReadOnlyList<(string Name, string Content)> GenerateAll() {
        var schema = File.ReadAllText(RepositoryPaths.SchemaFile);
        var kinds = File.ReadAllText(RepositoryPaths.SyntaxKindFile);
        var facts = File.ReadAllText(RepositoryPaths.SyntaxFactsFile);
        var keywords = KeywordEntry().Matches(facts);
        var texts = keywords.ToDictionary(static m => m.Groups[2].Value, static m => m.Groups[1].Value, StringComparer.Ordinal);
        foreach (Match m in PunctuationEntry().Matches(facts)) {
            texts[m.Groups[1].Value] = m.Groups[2].Value;
        }

        texts["BackslashToken"] = "\\";
        var names = keywords.Select(static m => m.Groups[1].Value).ToList();
        var diagnostics = File.ReadAllText(RepositoryPaths.DiagnosticsFile);
        return [
            (OutputFile, Generate(schema, kinds, names, texts)),
            (ErrorCodeFile, GenerateErrorCodes(diagnostics)),
            (KindNumbersFile, GenerateKindNumbers(kinds)),
            (KindListFile, KindList(kinds, texts)),
            (CodeListFile, CodeList(diagnostics)),
        ];
    }

    /// <summary>
    ///     Where <c>SyntaxKind</c> goes as data, relative to the repository's
    ///     root: what <c>tools/syntax/generate.sb</c>, the generator in Sable,
    ///     reads, and what outlives src/ as the kinds' source.
    /// </summary>
    public const string KindListFile = "compiler/src/Syntax/SyntaxKinds.txt";

    /// <summary>Where <c>ErrorCode</c> goes as data, as <see cref="KindListFile" />.</summary>
    public const string CodeListFile = "compiler/src/Syntax/ErrorCodes.txt";

    /// <summary>
    ///     <c>SyntaxKind</c>'s members, one a line as <c>Name = number</c>,
    ///     with the text of a token of one spelling quoted after it
    ///     (<c>PlusToken = 240 "+"</c>, escaped as <c>@text</c> escapes it);
    ///     the enum's comments and blank lines kept, less a trailing comment
    ///     that only repeats the text.
    /// </summary>
    public static string KindList(string syntaxKindSource, IReadOnlyDictionary<string, string> texts) => List(
        syntaxKindSource,
        "public enum SyntaxKind : ushort {",
        """
        // Sable's kinds of tokens, trivia and nodes, in order: each one's name, its
        // number, and the text of a token of one spelling, quoted. The numbers are
        // in ranges: 0-99 control and trivia, 100-199 literals and identifiers,
        // 200-399 punctuation and operators, 400-599 reserved keywords, 600-699
        // contextual keywords, 700-799 directives, 1000 and on nodes, each node's
        // slots in Syntax.xml. tools/syntax/generate.sb makes Sable.g.sb and
        // SyntaxKindNumbers.g.sb of it.
        //
        // While src/ is there this is written from src/Sable.Syntax/SyntaxKind.cs and
        // SyntaxFacts.cs by 'dotnet run --project tools/Sable.Syntax.Generator':
        // edit those, not this.

        """,
        texts);

    /// <summary><c>ErrorCode</c>'s members as <see cref="KindList" /> writes <c>SyntaxKind</c>'s.</summary>
    public static string CodeList(string diagnosticsSource) => List(
        diagnosticsSource,
        "public enum ErrorCode {",
        """
        // What a diagnostic is, by number: each code's name and number, in order.
        // tools/syntax/generate.sb makes ErrorCode.g.sb of it.
        //
        // While src/ is there this is written from src/Sable.Syntax/Diagnostics.cs
        // by 'dotnet run --project tools/Sable.Syntax.Generator': edit that, not this.

        """,
        new Dictionary<string, string>());

    static string List(string source, string opening, string header, IReadOnlyDictionary<string, string> texts) {
        var start = source.IndexOf(opening, StringComparison.Ordinal) + opening.Length;
        var end = source.IndexOf("\n}", start, StringComparison.Ordinal);
        var builder = new StringBuilder(header).Append('\n');
        foreach (var raw in source[start..end].Split('\n').Skip(1)) {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) {
                builder.Append(line).Append('\n');
                continue;
            }

            var member = ListMember().Match(line);
            if (!member.Success) {
                throw new InvalidOperationException($"not a member: {line}");
            }

            var name = member.Groups[1].Value;
            builder.Append(name).Append(" = ").Append(member.Groups[2].Value);
            texts.TryGetValue(name, out var text);
            if (text is not null) {
                builder.Append(" \"").Append(Quoted(text)).Append('"');
            }

            var comment = member.Groups[3].Value;
            if (comment.Length > 0 && comment != text) {
                builder.Append(" // ").Append(comment);
            }

            builder.Append('\n');
        }

        return builder.ToString();
    }

    static string Quoted(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>Where the file goes, relative to the repository's root.</summary>
    public const string OutputFile = "compiler/src/Syntax/Sable.g.sb";

    /// <summary>Sable's keywords that are some field's name.</summary>
    static readonly HashSet<string> Keywords = new(StringComparer.Ordinal);

    public static string Generate(string schemaXml, string syntaxKindSource, IEnumerable<string> keywords, IReadOnlyDictionary<string, string> texts) {
        Keywords.Clear();
        Keywords.UnionWith(keywords);
        var root = XDocument.Parse(schemaXml).Root ?? throw new InvalidOperationException("Syntax.xml has no root element");
        var abstracts = root.Elements("Abstract").ToDictionary(static e => Name(e), static e => e, StringComparer.Ordinal);
        var nodes = root.Elements("Node").ToDictionary(static e => (string)e.Attribute("Kind")!, static e => e, StringComparer.Ordinal);

        var builder = new StringBuilder();
        builder.Append("""
            // Generated from Syntax.xml and SyntaxKinds.txt by tools/syntax/generate.sb:
            // do not edit. Run 'sable run tools/syntax/generate.sb'.
            module Compiler.Syntax

            import Sable.Syntax

            /// Sable's kinds of tokens, trivia and nodes: the C# compiler's SyntaxKind,
            /// each node's slots as Syntax.xml has them (#496).
            @syntax
            public union Sable {

            """);

        // The categories first, outermost first, so each is known where it is used.
        foreach (var (name, element) in abstracts.OrderBy(a => Depth(a.Key, abstracts)).ThenBy(static a => a.Key, StringComparer.Ordinal)) {
            Doc(builder, element);
            builder.Append("    @base\n");
            if (Category((string)element.Attribute("Base")!) is { } outer) {
                builder.Append("    @category(\"").Append(outer).Append("\")\n");
            }

            builder.Append("    ").Append(Category(name)).Append("\n\n");
        }

        foreach (Match member in KindMember().Matches(syntaxKindSource)) {
            var kind = member.Groups[1].Value;
            if (kind == "None") {
                continue;
            }

            if (nodes.TryGetValue(kind, out var node)) {
                Doc(builder, node);
                if (Category((string)node.Attribute("Base")!) is { } category) {
                    builder.Append("    @category(\"").Append(category).Append("\")\n");
                }

                builder.Append("    ").Append(kind).Append('(');
                builder.AppendJoin(", ", node.Elements("Field").Select(Slot));
                builder.Append(")\n\n");
            } else {
                if (kind.EndsWith("Trivia", StringComparison.Ordinal)) {
                    builder.Append("    @trivia\n");
                } else if (texts.TryGetValue(kind, out var text)) {
                    builder.Append("    @text(\"").Append(Quoted(text)).Append("\")\n");
                }

                builder.Append("    ").Append(kind).Append("\n\n");
            }
        }

        // One blank line between cases, none before the brace.
        return builder.ToString().TrimEnd('\n') + "\n}\n";
    }

    static string Label(XElement field) {
        var name = (string)field.Attribute("Name")!;
        var label = char.ToLowerInvariant(name[0]) + name[1..];
        return Keywords.Contains(label) ? label + "Name" : label;
    }

    static bool IsOptionalSlot(XElement field) {
        var type = (string)field.Attribute("Type")!;
        return string.Equals((string?)field.Attribute("Optional"), "true", StringComparison.OrdinalIgnoreCase) && !type.Contains(':') && type != "TokenList";
    }

    /// <summary>Where the diagnostics' codes go, relative to the repository's root.</summary>
    public const string ErrorCodeFile = "compiler/src/Syntax/ErrorCode.g.sb";

    /// <summary>
    ///     <c>ErrorCode</c> of <c>Diagnostics.cs</c> as a Sable enum: each code
    ///     with its number, so that both compilers say <c>S0001</c> for the
    ///     same thing.
    /// </summary>
    public static string GenerateErrorCodes(string diagnosticsSource) {
        var start = diagnosticsSource.IndexOf("public enum ErrorCode {", StringComparison.Ordinal);
        var end = diagnosticsSource.IndexOf("\n}", start, StringComparison.Ordinal);
        var builder = new StringBuilder();
        builder.Append("""
            // Generated from ErrorCodes.txt by tools/syntax/generate.sb: do not edit.
            // Run 'sable run tools/syntax/generate.sb'.
            module Compiler.Syntax

            /// What a diagnostic is, by number: S0001-0999 lexical, S1000-1999
            /// syntactic, S2000-2999 names, S3000-3999 types, S4000-4999 ownership,
            /// S5000-5999 concurrency, S6000-6999 patterns, S7000-7999 code, S8000-8999
            /// linking, S9000 and on internal.
            @derive(Equatable, Hashable, Debug)
            public enum ErrorCode: U16 {

            """);
        var numbers = new List<string>();
        foreach (Match member in CodeMember().Matches(diagnosticsSource[start..end])) {
            builder.Append("    ").Append(member.Groups[1].Value).Append(" = ").Append(member.Groups[2].Value).Append('\n');
            if (member.Groups[2].Value != "0") {
                numbers.Add(member.Groups[2].Value);
            }
        }

        builder.Append("""
            }

            extension ErrorCode {
                /// Its number.
                public var raw: U16 => self as U16

                /// 'S' and its number in four digits or more: "S0001".
                public var id: String {
                    get {
                        let n = self as U16
                        return n < 10 ? "S000\(n)" : n < 100 ? "S00\(n)" : n < 1000 ? "S0\(n)" : "S\(n)"
                    }
                }

                /// The code a number is, none for one no code is (0 among them):
                /// 'sable explain' asks it of what a user typed.
                public static fn of(_ number: U16) -> ErrorCode? {
                    return match number {

            """);
        // The arrows aligned, as 'sable fmt' aligns them.
        var patterns = numbers.Chunk(16).Select(static chunk => "case " + string.Join(", ", chunk)).ToList();
        var width = patterns.Max(static p => p.Length);
        foreach (var pattern in patterns) {
            builder.Append("            ").Append(pattern.PadRight(width)).Append(" => number as ErrorCode\n");
        }

        builder.Append("            ").Append("default".PadRight(width)).Append(" => none\n");
        builder.Append("""
                    }
                }
            }

            """);
        return builder.ToString();
    }

    /// <summary>Where the kinds' numbers in the C# compiler go, relative to the repository's root.</summary>
    public const string KindNumbersFile = "compiler/src/Syntax/SyntaxKindNumbers.g.sb";

    /// <summary>
    ///     Each kind's number in <c>SyntaxKind.cs</c>, by its number in the
    ///     Sable compiler's syntax (the enum's order, <c>None</c> left out):
    ///     what a fingerprint the C# compiler writes a kind as
    ///     (<c>InterfaceFingerprint</c>) is written with, so that both
    ///     compilers' <c>.sbi</c> files are the same bytes.
    /// </summary>
    public static string GenerateKindNumbers(string syntaxKindSource) {
        var builder = new StringBuilder();
        builder.Append("""
            // Generated from SyntaxKinds.txt by tools/syntax/generate.sb: do not edit.
            // Run 'sable run tools/syntax/generate.sb'.
            module Compiler.Syntax

            /// Each kind's number in the C# compiler's SyntaxKind, by its number here
            /// less one: what the C# writes a kind as where its number is part of what
            /// is written or hashed (an interface's fingerprint, InterfaceFingerprint).
            public struct SyntaxKindNumbers {
                static let numbers: Int[>..] = [

            """);
        foreach (Match member in CodeMember().Matches(syntaxKindSource)) {
            if (member.Groups[1].Value == "None") {
                continue;
            }

            builder.Append("        ").Append(member.Groups[2].Value).Append(", // ").Append(member.Groups[1].Value).Append('\n');
        }

        builder.Append("""
                ]

                /// The C# compiler's number of the kind numbered 'raw' here; 0, the C#'s
                /// 'None', for a list's.
                public static fn of(_ raw: U16) -> Int {
                    let index = Int(raw) - 1
                    return index >= 0 && index < SyntaxKindNumbers.numbers.count ? SyntaxKindNumbers.numbers[index] : 0
                }
            }

            """);
        return builder.ToString();
    }

    static string Name(XElement element) => (string)element.Attribute("Name")!;

    /// <summary>An abstract node's category: its name without <c>Syntax</c>; none for <c>SyntaxNode</c>.</summary>
    static string? Category(string type) => type == "SyntaxNode" ? null : type[..^"Syntax".Length];

    static int Depth(string name, Dictionary<string, XElement> abstracts) =>
        abstracts.TryGetValue(name, out var element) ? 1 + Depth((string)element.Attribute("Base")!, abstracts) : 0;

    static string Slot(XElement field) {
        var type = (string)field.Attribute("Type")!;
        var sable = type switch {
            "Token" => "SyntaxToken",
            "TokenList" => "SyntaxTokenList",
            _ when type.StartsWith("List:", StringComparison.Ordinal) => $"SyntaxList<{type["List:".Length..]}>",
            _ when type.StartsWith("SeparatedList:", StringComparison.Ordinal) => $"SeparatedSyntaxList<{type["SeparatedList:".Length..]}>",
            _ => type,
        };

        return $"{Label(field)}: {sable}{(IsOptionalSlot(field) ? "?" : "")}";
    }

    static void Doc(StringBuilder builder, XElement element) {
        if (element.Attribute("Doc")?.Value is not { Length: > 0 } doc) {
            return;
        }

        foreach (var line in Wrap(doc, 84)) {
            builder.Append("    /// ").Append(line).Append('\n');
        }
    }

    static IEnumerable<string> Wrap(string text, int width) {
        var line = new StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries)) {
            if (line.Length > 0 && line.Length + 1 + word.Length > width) {
                yield return line.ToString();
                line.Clear();
            }

            line.Append(line.Length > 0 ? " " : "").Append(word);
        }

        if (line.Length > 0) {
            yield return line.ToString();
        }
    }

    [GeneratedRegex("""\["(\w+)"\] = SyntaxKind\.(\w+Keyword)""")]
    private static partial Regex KeywordEntry();

    [GeneratedRegex("""SyntaxKind\.(\w+Token) => "([^"]+)",""")]
    private static partial Regex PunctuationEntry();

    [GeneratedRegex(@"^\s{4}(\w+) = \d+,?", RegexOptions.Multiline)]
    private static partial Regex KindMember();

    [GeneratedRegex(@"^\s{4}(\w+) = (\d+),?", RegexOptions.Multiline)]
    private static partial Regex CodeMember();

    [GeneratedRegex(@"^(\w+) = (\d+),?(?:\s*//\s*(.*?))?\s*$")]
    private static partial Regex ListMember();
}
