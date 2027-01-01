// Port of char-set-search.sb.
[Benchmark("library/char-set-search", "search")]
[Benchmark("library/char-set-search", "make")]
[Benchmark("library/char-set-search", "named")]
static class LibraryCharSetSearch {
    static string TextOf(int count, int first, int step) {
        checked {
            var builder = new System.Text.StringBuilder();
            for (var i = 0; i < count; i++) {
                builder.Append((char)(first + (int)((long)i * 7919 % 2000) * step));
            }

            return builder.ToString();
        }
    }

    public static Func<string> Setup(string what) {
        if (what == "make") {
            var twice = TextOf(4000, 0x4E00, 3);
            return () => System.Buffers.SearchValues.Create(twice).Contains('\u4E03') ? "true" : "false";
        }

        if (what == "named") {
            var words = string.Concat(Enumerable.Repeat("some words, 123 of them \u2003", 4000));
            return () => {
                var spaces = 0;
                foreach (var character in words) {
                    if (char.IsWhiteSpace(character) && !char.IsAsciiLetterOrDigit(character)) {
                        spaces++;
                    }
                }

                return $"{spaces}";
            };
        }

        var set = System.Buffers.SearchValues.Create(TextOf(2000, 0x4E00, 3));
        var text = TextOf(100_000, 0x4E01, 3);
        return () => text.AsSpan().IndexOfAny(set) < 0 ? "true" : "false";
    }
}
