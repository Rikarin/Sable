using System.Collections.Immutable;
using System.Text;

namespace Sable.Symbols;

/// <summary>A placeholder of a log template: <c>{elapsed:.1}</c>, its name and the spec after the ':'.</summary>
public sealed record LogPlaceholder(string Name, string Spec);

/// <summary>
///     A log template, <c>"Order {id} shipped in {elapsed:.1}ms"</c>, read:
///     the compiler's twin of <c>LogMessage.init</c> in
///     <c>lib/Sable.Diagnostics/LogMessage.sb</c>, whose form it reads. A
///     placeholder is a name in braces, with a format spec after a ':' where
///     one is wanted; "{{" and "}}" are braces themselves. What
///     <c>@logMessage</c> is written with, and what a
///     <c>LogMessage(level, "…")</c> of a literal is checked against (S3670).
/// </summary>
public sealed record LogTemplate(ImmutableArray<LogPlaceholder> Placeholders) {
    /// <summary>The template the text is, or null and why it is not one, in the words the runtime traps with.</summary>
    public static LogTemplate? Read(string template, out string error) {
        error = "";
        var placeholders = ImmutableArray.CreateBuilder<LogPlaceholder>();
        var i = 0;
        while (i < template.Length) {
            var c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{') {
                i += 2;
                continue;
            }

            if (c == '}') {
                if (i + 1 >= template.Length || template[i + 1] != '}') {
                    error = $"a '}}' alone in the log template \"{template}\"; write \"}}}}\" for one";
                    return null;
                }

                i += 2;
                continue;
            }

            if (c != '{') {
                i += 1;
                continue;
            }

            var name = new StringBuilder();
            var spec = new StringBuilder();
            var inSpec = false;
            i += 1;
            while (i < template.Length && template[i] != '}') {
                var d = template[i];
                if (d == ':' && !inSpec) {
                    inSpec = true;
                } else if (inSpec) {
                    spec.Append(d);
                } else {
                    name.Append(d);
                }

                i += 1;
            }

            if (i >= template.Length) {
                error = $"a placeholder not closed in the log template \"{template}\"";
                return null;
            }

            var trimmed = name.ToString().Trim();
            if (trimmed.Length == 0 || trimmed.Contains('{')) {
                error = $"a placeholder with no name in the log template \"{template}\"";
                return null;
            }

            if (FormatSpecifier.Parse(spec.ToString(), out _, out _) is null) {
                error = $"the spec \"{spec}\" of {{{trimmed}}} in the log template \"{template}\" is not one";
                return null;
            }

            placeholders.Add(new LogPlaceholder(trimmed, spec.ToString()));
            i += 1;
        }

        return new LogTemplate(placeholders.ToImmutable());
    }
}
