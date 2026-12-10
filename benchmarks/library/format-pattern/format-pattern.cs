// Port of format-pattern.sb.
[Benchmark("library/format-pattern")]
static class LibraryFormatPattern {
    public static string Run() {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        long total = 0;
        for (var i = 0; i < 20000; i++) {
            total += ((i - 10000) * 98.25).ToString("#,##0.00;(#,##0.00)", invariant).Length;
        }

        return total.ToString();
    }
}
