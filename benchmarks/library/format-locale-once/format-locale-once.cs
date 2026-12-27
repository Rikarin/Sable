using System.Globalization;

// Port of format-locale-once.sb.
[Benchmark("library/format-locale-once", "decimal")]
[Benchmark("library/format-locale-once", "currency")]
[Benchmark("library/format-locale-once", "parse")]
static class LibraryFormatLocaleOnce {
    public static Func<string> Setup(string what) {
        var german = CultureInfo.GetCultureInfo("de-DE");
        return what switch {
            "decimal" => () => 1234.5.ToString("#,##0.###", german),
            "currency" => () => 1234.5.ToString("C", german),
            _ => () => double.Parse("1.234,5", german) == 1234.5 ? "right" : "wrong",
        };
    }
}
