// Port of zip-sequences.sb, with LINQ's Zip and Concat.
[Benchmark("library/zip-sequences")]
static class LibraryZipSequences {
    public static Func<string> Setup() {
        var xs = new long[1_000_000];
        var ys = new long[1_000_000];
        for (var i = 0; i < xs.Length; i++) {
            xs[i] = i % 1000;
            ys[i] = i % 777;
        }

        return () => Run(xs, ys);
    }

    static string Run(long[] xs, long[] ys) {
        checked {
            long pairs = 0;
            long threes = 0;
            long chained = 0;
            for (var round = 0; round < 5; round++) {
                foreach (var (x, y) in xs.Zip(ys)) {
                    pairs += x * y;
                }

                foreach (var (x, y, z) in xs.Zip(ys, xs)) {
                    threes += x * y + z;
                }

                foreach (var x in xs.Concat(ys)) {
                    chained += x;
                }
            }

            var kept = xs.Zip(ys).ToArray().Length + xs.Zip(ys, xs).ToArray().Length + xs.Concat(ys).ToArray().Length;
            return $"{pairs} {threes} {chained} {kept}";
        }
    }
}
