using System.Globalization;

// Port of collator-made-once.sb.
[Benchmark("library/collator-made-once", "en")]
[Benchmark("library/collator-made-once", "hu")]
static class LibraryCollatorMadeOnce {
    public static Func<string> Setup(string tag) {
        var culture = CultureInfo.GetCultureInfo(tag);
        return () => string.Compare("kávé", "kavics", culture, CompareOptions.None) < 0 ? "less" : "not less";
    }
}
