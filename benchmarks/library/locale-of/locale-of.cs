// Port of locale-of.sb.
[Benchmark("library/locale-of")]
static class LibraryLocaleOf {
    public static string Run() {
        return System.Globalization.CultureInfo.GetCultureInfo("en").Name;
    }
}
