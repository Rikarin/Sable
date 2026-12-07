using System.Collections.Immutable;

namespace Sable.Symbols;

/// <summary>
///     Which lints there are and at which level, by name: the built-in ones,
///     at what a package's <c>[lints]</c> table says, over each lint's
///     default.
/// </summary>
public sealed class LintConfiguration {
    readonly ImmutableDictionary<string, LintLevel> _levels;

    LintConfiguration(ImmutableDictionary<string, LintLevel> levels) {
        _levels = levels;
    }

    /// <summary>Every built-in lint at its default level.</summary>
    public static LintConfiguration Default { get; } = new(ImmutableDictionary<string, LintLevel>.Empty.WithComparers(StringComparer.Ordinal));

    /// <summary>Every lint it runs.</summary>
    public IEnumerable<Lint> All => Lints.All;

    public Lint? Find(string name) => All.FirstOrDefault(l => l.Name == name);

    /// <summary>The same, with one lint at another level.</summary>
    /// <exception cref="ArgumentException">No lint has that name.</exception>
    public LintConfiguration With(string name, LintLevel level) =>
        Find(name) is null
            ? throw new ArgumentException($"no lint named '{name}'", nameof(name))
            : new(_levels.SetItem(name, level));

    public LintLevel LevelOf(Lint lint) => _levels.TryGetValue(lint.Name, out var level) ? level : lint.DefaultLevel;

    /// <summary>
    ///     Everything apart from the sources that decides what the lints
    ///     report: each lint's level. Two runs over the same sources with the
    ///     same fingerprint report the same.
    /// </summary>
    public string Fingerprint => string.Join(",", All.Select(l => $"{l.Name}={LevelOf(l)}"));

    /// <summary>
    ///     Reads a <c>[lints]</c> table: <c>name = "allow" | "warn" | "error"</c>,
    ///     over <paramref name="start" />. What it cannot read is in <paramref name="errors" />,
    ///     and left at its default.
    /// </summary>
    public static LintConfiguration FromTable(
        IEnumerable<KeyValuePair<string, string>> table,
        out IReadOnlyList<string> errors,
        LintConfiguration? start = null
    ) {
        var problems = new List<string>();
        var configuration = start ?? Default;
        foreach (var (name, value) in table) {
            if (configuration.Find(name) is null) {
                problems.Add($"no lint named '{name}'; the lints are {string.Join(", ", configuration.All.Select(static l => l.Name))}");
            } else if (ParseLevel(value) is not { } level) {
                problems.Add($"lint '{name}': '{value}' is not a level; use \"allow\", \"warn\" or \"error\"");
            } else {
                configuration = configuration.With(name, level);
            }
        }

        errors = problems;
        return configuration;
    }

    public static LintLevel? ParseLevel(string text) =>
        text switch {
            "allow" => LintLevel.Allow,
            "warn" => LintLevel.Warn,
            "error" or "deny" => LintLevel.Error,
            _ => null,
        };
}
