// Port of dot-i32.sb: the same loop, checked.
[Benchmark("library/dot-i32")]
static class LibraryDotI32 {
    public static Func<string> Setup() {
        var xs = new int[16384];
        var ys = new int[16384];
        for (var i = 0; i < xs.Length; i++) {
            xs[i] = i % 17 - 8;
            ys[i] = i % 13 - 5;
        }

        return () => Run(xs, ys);
    }

    static int Dot(int[] a, int[] b) {
        checked {
            var s = 0;
            for (var i = 0; i < a.Length; i++) {
                s += a[i] * b[i];
            }

            return s;
        }
    }

    static string Run(int[] xs, int[] ys) {
        checked {
            long total = 0;
            for (var round = 0; round < 4000; round++) {
                total += Dot(xs, ys);
            }

            return total.ToString();
        }
    }
}
