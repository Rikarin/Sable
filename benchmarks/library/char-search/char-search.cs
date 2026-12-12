// Port of char-search.sb.
[Benchmark("library/char-search", "ascii", "Char")]
[Benchmark("library/char-search", "ascii", "String")]
[Benchmark("library/char-search", "mixed", "Char")]
[Benchmark("library/char-search", "mixed", "String")]
static class LibraryCharSearch {
    public static Func<string> Setup(string text, string form) {
        checked {
            var line = text == "ascii" ? "lorem ipsum dolor sit amet, consectetur adipiscing elit; " : "lorem ipsum café über naïve → consectetur adipiscing; ";
            var wanted = text == "ascii" ? '#' : '€';
            var builder = new System.Text.StringBuilder();
            for (var i = 0; i < 7000; i++) {
                builder.Append(line);
            }

            builder.Append(wanted);
            builder.Append(" end");
            var haystack = builder.ToString();
            return () => Run(haystack, wanted, form == "String");
        }
    }

    static string Run(string text, char wanted, bool byString) {
        checked {
            var wantedText = wanted.ToString();
            long total = 0;
            for (var round = 0; round < 20; round++) {
                if (byString) {
                    total += text.Contains("\t", StringComparison.Ordinal) ? 1 : 0;
                    total += text.IndexOf(wantedText, StringComparison.Ordinal);
                } else {
                    total += text.Contains('\t') ? 1 : 0;
                    total += text.IndexOf(wanted);
                }
            }

            return $"{total}";
        }
    }
}
