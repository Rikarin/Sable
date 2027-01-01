// The median of a million doubles in no order, and a quantile of as many in
// ascending order: of a copy, sorted, as .NET has neither.
[Benchmark("library/statistics-median")]
static class LibraryStatisticsMedian {
    public static Func<string> Setup() {
        checked {
            var values = new double[1000000];
            long x = 12345;
            for (var i = 0; i < values.Length; i++) {
                x = (x * 1103515245 + 12345) % 2147483648;
                values[i] = x / 1024.0;
            }

            var ascending = (double[])values.Clone();
            Array.Sort(ascending);
            return () => $"{Quantile(values, 0.5)} {Quantile(ascending, 0.25)}";
        }
    }

    static double Quantile(double[] values, double p) {
        var sorted = (double[])values.Clone();
        Array.Sort(sorted);
        var at = p * (sorted.Length - 1);
        var below = (int)at;
        return sorted[below] + (sorted[below + 1] - sorted[below]) * (at - below);
    }
}
