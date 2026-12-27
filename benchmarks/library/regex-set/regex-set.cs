using System.Text;
using System.Text.RegularExpressions;

// Port of regex-set.sb: which of many patterns match, each asked in turn.
[Benchmark("library/regex-set", "none-10")]
[Benchmark("library/regex-set", "none-100")]
[Benchmark("library/regex-set", "route")]
static class LibraryRegexSet {
    static readonly string[] Words = { "alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa" };

    public static Func<string> Setup(string kind) {
        if (kind == "route") {
            var routes = Enumerable.Range(0, 50).Select(i => new Regex($"^/api/v[0-9]+/{Words[i % 10]}/{i}$", RegexOptions.Compiled)).ToArray();
            var paths = Enumerable.Range(0, 50).Select(i => $"/api/v2/{Words[i % 10]}/{i}").ToArray();
            return () => Route(routes, paths);
        }

        var set = Enumerable.Range(0, kind == "none-10" ? 10 : 100).Select(i => new Regex($"{Words[i % 10]}{i}x[0-9]+", RegexOptions.Compiled)).ToArray();
        var text = new StringBuilder().Insert(0, "The quick brown fox jumps over the lazy dog. Alphabets begin well.\n", 15_000).ToString();
        return () => NoneMatch(set, text);
    }

    static List<int> Matches(Regex[] set, string text) {
        var found = new List<int>();
        for (var i = 0; i < set.Length; i++) {
            if (set[i].IsMatch(text)) {
                found.Add(i);
            }
        }

        return found;
    }

    static string NoneMatch(Regex[] set, string text) {
        var any = false;
        foreach (var regex in set) {
            if (regex.IsMatch(text)) {
                any = true;
                break;
            }
        }

        return $"{(any ? "true" : "false")} {Matches(set, text).Count}";
    }

    static string Route(Regex[] set, string[] paths) {
        checked {
            long sum = 0;
            for (var i = 0; i < 10_000; i++) {
                sum += Matches(set, paths[i % paths.Length])[0];
            }

            return $"{sum}";
        }
    }
}
