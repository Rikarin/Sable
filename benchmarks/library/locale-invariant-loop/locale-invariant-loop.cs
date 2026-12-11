// Port of locale-invariant-loop.sb.
[Benchmark("library/locale-invariant-loop")]
static class LibraryLocaleInvariantLoop {
    public static Func<string> Setup() {
        var words = new List<string>();
        for (var i = 0; i < 1000; i++) {
            words.Add("w" + i);
        }

        return () => Run(words).ToString();
    }

    // The invariant culture's language, "und" where .NET says "iv".
    static string Language() {
        var name = System.Globalization.CultureInfo.InvariantCulture.TwoLetterISOLanguageName;
        return name == "iv" ? "und" : name;
    }

    static long Run(List<string> words) {
        var name = System.Globalization.CultureInfo.InvariantCulture.Name;
        long total = name.Length == 0 ? 3 : name.Length;
        foreach (var word in words) {
            if (word.Length > Language().Length) {
                total += word.Length;
            }
        }

        return total;
    }
}
