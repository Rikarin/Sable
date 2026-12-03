// Port of locale-made-once.sb.
[Benchmark("library/locale-made-once")]
static class LibraryLocaleMadeOnce {
    public static Func<string> Setup() {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        return () => culture.Name.Length == 0 ? "und" : culture.Name;
    }
}
