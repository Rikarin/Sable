using System.Globalization;

// Port of collate-search.sb: .NET has no split by a culture, so this goes
// from one IndexOf to the next. Its loosest compare, without accents and
// case, has "ß" as "ss" too.
[Benchmark("library/collate-search", "split")]
[Benchmark("library/collate-search", "ends")]
static class LibraryCollateSearch {
    const CompareOptions Loose = CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreCase;

    public static Func<string> Setup(string what) {
        var german = CultureInfo.GetCultureInfo("de-DE").CompareInfo;
        var text = string.Concat(Enumerable.Repeat("Straße 7, ", 2000));
        if (what == "ends") {
            return () => $"{(german.IsPrefix(text, "strasse 7", Loose) ? "true" : "false")} {(german.IsSuffix(text, "7, ", Loose) ? "true" : "false")}";
        }

        return () => {
            var pieces = 1;
            var at = 0;
            while (true) {
                var found = german.IndexOf(text.AsSpan(at), "STRASSE", Loose, out var length);
                if (found < 0) {
                    return $"{pieces}";
                }

                pieces++;
                at += found + length;
            }
        };
    }
}
