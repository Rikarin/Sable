// Port of map-array.sb, with Select().ToArray().
[Benchmark("library/map-array")]
static class LibraryMapArray {
    public static Func<string> Setup() {
        checked {
            var values = new long[16384];
            for (long i = 0; i < values.Length; i++) {
                values[i] = i * 7919 % 4001 - 2000;
            }

            return () => Run(values);
        }
    }

    static string Run(long[] values) {
        checked {
            long total = 0;
            for (var round = 0; round < 2000; round++) {
                var mapped = values.Select(v => v * 2 + 1).ToArray();
                total += mapped[round % mapped.Length] + mapped.Length;
            }

            return total.ToString();
        }
    }
}
