// Port of parse-int-bytes.sb, with long's IUtf8SpanParsable and Utf8Parser.
[Benchmark("library/parse-int-bytes")]
static class LibraryParseIntBytes {
    public static Func<string> Setup() {
        checked {
            var bytes = new List<byte>();
            var ends = new List<int>();
            long x = 12345;
            for (var i = 0; i < 200000; i++) {
                x = (x * 1103515245 + 12345) % 2147483648;
                bytes.AddRange(System.Text.Encoding.UTF8.GetBytes($"{(i % 2 == 0 ? x : -x)}"));
                ends.Add(bytes.Count);
            }

            var all = bytes.ToArray();
            return () => Run(all, ends);
        }
    }

    static string Run(byte[] bytes, List<int> ends) {
        checked {
            long total = 0;
            for (var round = 0; round < 5; round++) {
                var start = 0;
                foreach (var end in ends) {
                    total += long.Parse(bytes.AsSpan(start, end - start), System.Globalization.CultureInfo.InvariantCulture);
                    start = end;
                }

                start = 0;
                foreach (var end in ends) {
                    if (!System.Buffers.Text.Utf8Parser.TryParse(bytes.AsSpan(start, end - start), out long value, out var read) || read != end - start) {
                        throw new FormatException();
                    }

                    total -= value / 2;
                    start = end;
                }
            }

            return total.ToString();
        }
    }
}
