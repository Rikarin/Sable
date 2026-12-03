using System.Collections.Immutable;
using Sable.Syntax;

namespace Sable.Symbols;

/// <summary>
///     What <c>@available</c> says of a declaration, or <c>#available</c>
///     asks of the system (spec/SYNTAX.md §22.1, docs/05 §5.2.12): platforms,
///     each with the oldest version of it that has the declaration —
///     <c>macos: "14"</c>, or <c>linux</c> for any — and whether every other
///     platform has it too, <c>*</c>. Without <c>*</c>, the platforms named are
///     the only ones.
/// </summary>
internal sealed record Availability(ImmutableArray<(string Platform, Version? Version)> Platforms, bool Others) {
    /// <summary>The platforms <c>@available</c> may name: what <c>#if os(...)</c> tests (ParseOptions.TargetOs).</summary>
    public static readonly string[] PlatformNames = ["macos", "ios", "linux", "android", "windows", "wasi", "browser"];

    /// <summary>Whether a build for <paramref name="os" /> has it at all.</summary>
    public bool IsOn(string os) => Others || Platforms.Any(p => p.Platform == os);

    /// <summary>The oldest version of <paramref name="os" /> that has it: null for any, or when it is not on that system.</summary>
    public Version? VersionOn(string os) => Platforms.FirstOrDefault(p => p.Platform == os).Version;

    /// <summary>
    ///     What the arguments say, or why they are wrong: each a platform,
    ///     <c>macos</c>, or one with its version as a string, <c>macos: "14"</c>,
    ///     or <c>*</c>.
    /// </summary>
    public static Availability? Of(ArgumentListSyntax? list, out string? error) {
        error = null;
        var arguments = list?.Arguments.ToList() ?? [];
        if (arguments.Count == 0) {
            error = $"'available' names the platforms, among {string.Join(", ", PlatformNames)}, with the oldest version of each that has it, and '*' for every other: 'available(macos: \"14\", *)'";
            return null;
        }

        var platforms = ImmutableArray.CreateBuilder<(string, Version?)>();
        var others = false;
        foreach (var argument in arguments) {
            if (argument.NameToken.IsNone && argument.Expression is IdentifierNameSyntax { Identifier.Kind: SyntaxKind.StarToken }) {
                others = true;
                continue;
            }

            string name;
            Version? version = null;
            if (argument.NameToken.IsNone && argument.ModifierToken.IsNone && argument.Expression is IdentifierNameSyntax { Identifier.Kind: SyntaxKind.IdentifierToken } platform) {
                name = platform.Identifier.Text;
            } else if (!argument.NameToken.IsNone && argument.ModifierToken.IsNone
                && argument.Expression is LiteralExpressionSyntax { Token.Kind: SyntaxKind.StringLiteralToken, Token.Value: string written }) {
                name = argument.NameToken.Text;
                version = OsVersions.Parse(written);
                if (version is null) {
                    error = $"'{written}' is no version: a version is one to three numbers, as '{name}: \"14\"' or '{name}: \"10.0.19041\"' write it";
                    return null;
                }
            } else {
                error = $"'{argument.ToString().Trim()}' is neither a platform nor one with its version: write 'macos', 'macos: \"14\"' or '*'";
                return null;
            }

            if (!PlatformNames.Contains(name)) {
                error = $"'{name}' is no platform: 'available' names some of {string.Join(", ", PlatformNames)}";
                return null;
            }

            if (version is not null && !OsVersions.HasVersions(name)) {
                error = $"{name} has no versions to name: write '{name}' alone";
                return null;
            }

            if (platforms.Any(p => p.Item1 == name)) {
                error = $"'{name}' is named twice";
                return null;
            }

            platforms.Add((name, version));
        }

        return new(platforms.ToImmutable(), others);
    }

    /// <summary>
    ///     The oldest version of <paramref name="os" /> that code at
    ///     <paramref name="node" /> may count on beyond the build's minimum: the
    ///     one an enclosing <c>if #available(...)</c> or <c>while</c> body, or
    ///     an earlier <c>guard #available(...)</c> of an enclosing block, has
    ///     checked. Null for none.
    /// </summary>
    public static Version? Checked(SyntaxNode? node, string os) {
        Version? known = null;
        for (var child = node; child?.Parent is { } parent; child = parent) {
            switch (parent) {
                case IfStatementSyntax @if when ReferenceEquals(child, @if.Body):
                    known = Max(known, Asked(@if.Conditions, os));
                    break;
                case WhileStatementSyntax loop when ReferenceEquals(child, loop.Body):
                    known = Max(known, Asked(loop.Conditions, os));
                    break;
                case BlockSyntax block:
                    foreach (var statement in block.Statements) {
                        if (statement.Span.Start >= child.Span.Start) {
                            break;
                        }

                        if (statement is GuardStatementSyntax guard) {
                            known = Max(known, Asked(guard.Conditions, os));
                        }
                    }

                    break;
            }
        }

        return known;
    }

    /// <summary>What the <c>#available</c> conditions of a list say of <paramref name="os" />, together.</summary>
    static Version? Asked(SeparatedSyntaxList<ConditionSyntax> conditions, string os) {
        Version? known = null;
        foreach (var condition in conditions) {
            if (condition is ExpressionConditionSyntax { Expression: BuiltinExpressionSyntax { NameToken.Text: "available", ArgumentList: { } list } }
                && Of(list, out _) is { } asked && asked.VersionOn(os) is { } version) {
                known = Max(known, version);
            }
        }

        return known;
    }

    public static Version? Max(Version? a, Version? b) => a is null ? b : b is null ? a : a >= b ? a : b;
}
