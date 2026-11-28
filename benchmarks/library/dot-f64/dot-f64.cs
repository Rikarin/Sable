// Port of dot-f64.sb: the same loop, in order.
[Benchmark("library/dot-f64")]
static class LibraryDotF64 {
    public static Func<string> Setup() {
        var xs = new double[16384];
        var ys = new double[16384];
        for (var i = 0; i < xs.Length; i++) {
            xs[i] = i % 17 * 0.5;
            ys[i] = i % 13 * 0.25;
        }

        return () => Run(xs, ys);
    }

    static double Dot(double[] a, double[] b) {
        var s = 0.0;
        for (var i = 0; i < a.Length; i++) {
            s += a[i] * b[i];
        }

        return s;
    }

    static string Run(double[] xs, double[] ys) {
        var total = 0.0;
        for (var round = 0; round < 2000; round++) {
            total += Dot(xs, ys);
        }

        return ((long)total).ToString();
    }
}
