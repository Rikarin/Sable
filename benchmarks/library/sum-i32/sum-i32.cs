// Port of sum-i32.sb: the same loop, checked.
[Benchmark("library/sum-i32")]
static class LibrarySumI32 {
    public static Func<string> Setup() {
        var xs = new int[100_000];
        for (var i = 0; i < xs.Length; i++) {
            xs[i] = i % 17 - 8;
        }

        return () => Run(xs);
    }

    static int Sum(int[] xs) {
        checked {
            var s = 0;
            foreach (var x in xs) {
                s += x;
            }

            return s;
        }
    }

    static string Run(int[] xs) {
        checked {
            long total = 0;
            for (var round = 0; round < 1000; round++) {
                total += Sum(xs);
            }

            return total.ToString();
        }
    }
}
