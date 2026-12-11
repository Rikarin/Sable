// Port of format-template.sb.
[Benchmark("library/format-template")]
static class LibraryFormatTemplate {
    public static string Run() {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var template = System.Text.CompositeFormat.Parse("{0}: {1,12:F2} ({2:x})");
        long total = 0;
        for (var i = 0; i < 20000; i++) {
            total += string.Format(invariant, template, "item", i * 98.25, i).Length;
        }

        return total.ToString();
    }
}
