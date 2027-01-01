// Port of string-case-long.sb.
[Benchmark("library/string-case-long", "change")]
[Benchmark("library/string-case-long", "same")]
[Benchmark("library/string-case-long", "compare")]
[Benchmark("library/string-case-long", "compare-ascii")]
[Benchmark("library/string-case-long", "compare-mixed")]
static class LibraryStringCaseLong {
    static string Times(string text) => string.Concat(Enumerable.Repeat(text, 2000));

    public static Func<string> Setup(string what) {
        var title = Times("The Quick Brown Fox Jumps Over The Lazy Dog. ");
        var small = title.ToLowerInvariant();
        var mixed = Times("Čtyři Kůň Jedou Přes Most, Four Horses Cross. ");
        var mixedSmall = mixed.ToLowerInvariant();
        switch (what) {
            case "change":
                return () => {
                    var bytes = 0;
                    for (var i = 0; i < 50; i++) {
                        bytes += title.ToLowerInvariant().Length + title.ToUpperInvariant().Length;
                    }

                    return $"{bytes}";
                };
            case "same":
                return () => {
                    var bytes = 0;
                    for (var i = 0; i < 100; i++) {
                        bytes += small.ToLowerInvariant().Length;
                    }

                    return $"{bytes}";
                };
            case "compare-ascii":
                return () => $"{Equal(() => System.Text.Ascii.EqualsIgnoreCase(title, small))}";
            case "compare":
                return () => $"{Equal(() => string.Equals(title, small, StringComparison.OrdinalIgnoreCase))}";
            default:
                return () => $"{Equal(() => string.Equals(mixed, mixedSmall, StringComparison.OrdinalIgnoreCase))}";
        }
    }

    static int Equal(Func<bool> compare) {
        var same = 0;
        for (var i = 0; i < 50; i++) {
            if (compare()) {
                same++;
            }
        }

        return same;
    }
}
