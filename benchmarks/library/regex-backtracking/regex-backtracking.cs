using System.Text.RegularExpressions;

// Port of regex-backtracking.sb.
[Benchmark("library/regex-backtracking", "digits")]
[Benchmark("library/regex-backtracking", "atomic")]
[Benchmark("library/regex-backtracking", "doubled")]
static class LibraryRegexBacktracking {
    public static Func<string> Setup(string pattern) {
        var text = string.Concat(Enumerable.Repeat("some words without any digit here, ", 10_000));
        var regex = new Regex(pattern switch {
            "digits" => @"\d+(?!%)",
            "atomic" => @"(?>\w+),",
            _ => @"(\w)\1",
        }, RegexOptions.Compiled);
        return () => $"{regex.Count(text)}";
    }
}
