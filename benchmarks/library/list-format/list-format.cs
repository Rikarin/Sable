// Port of list-format.sb. .NET writes no lists by a culture: the same texts
// by a StringBuilder, with English's, Spanish's and Japanese's own words.
[Benchmark("library/list-format")]
static class LibraryListFormat {
    public static Func<string> Setup() {
        var names = Enumerable.Range(0, 1000).Select(i => $"item{i}").ToList();
        string[] three = ["agujas", "hilo", "imanes"];
        return () => {
            var length = Join(names, ", ", ", and ").Length;
            length += Join(three, ", ", ", or ").Length;
            length += Join(three, ", ", " o ").Length;
            length += Join(three, "、", "、または").Length;
            return $"{length}";
        };
    }

    static string Join(IReadOnlyList<string> items, string between, string last) {
        var text = new System.Text.StringBuilder();
        for (var i = 0; i < items.Count; i++) {
            if (i > 0) {
                text.Append(i == items.Count - 1 ? last : between);
            }

            text.Append(items[i]);
        }

        return text.ToString();
    }
}
