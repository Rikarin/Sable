// Port of collate-marks.sb.
[Benchmark("library/collate-marks")]
static class LibraryCollateMarks {
    public static Func<string> Setup() {
        var signs = "\u0F40" + new string('\u0F71', 4000);
        string[] texts = [signs, signs + "\u0F71", signs + "\u0F71\u0F72"];
        var root = System.Globalization.CultureInfo.InvariantCulture.CompareInfo;
        return () => Run(texts, root);
    }

    static string Run(string[] texts, System.Globalization.CompareInfo root) {
        var keys = texts.Select(t => root.GetSortKey(t)).ToArray();
        string Less(int i) => System.Globalization.SortKey.Compare(keys[i], keys[i + 1]) < 0 ? "true" : "false";
        return $"{Less(0)} {Less(1)}";
    }
}
