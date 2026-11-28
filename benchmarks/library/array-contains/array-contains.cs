// Port of array-contains.sb, with Span's Contains.
[Benchmark("library/array-contains")]
static class LibraryArrayContains {
    public static Func<string> Setup() {
        checked {
            var values = new long[65536];
            for (long i = 0; i < values.Length; i++) {
                values[i] = i % 97;
            }

            values[65530] = 999;
            return () => Run(values);
        }
    }

    static string Run(long[] values) {
        checked {
            long total = 0;
            for (var round = 0; round < 1000; round++) {
                total += values.AsSpan().Contains(999L) ? round : 0;
                total += values.AsSpan().Contains(-1L) ? 1 : 0;
            }

            return total.ToString();
        }
    }
}
