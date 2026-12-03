// Port of locale-invariant.sb.
[Benchmark("library/locale-invariant")]
static class LibraryLocaleInvariant {
    public static string Run() {
        var name = System.Globalization.CultureInfo.InvariantCulture.Name;
        return name.Length == 0 ? "und" : name;
    }
}
