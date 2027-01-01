using System.Globalization;

// Port of string-case-locale.sb, with ToUpper(CultureInfo) and ToLower, and
// TextInfo.ToTitleCase.
[Benchmark("library/string-case-locale", "upper")]
[Benchmark("library/string-case-locale", "lower")]
[Benchmark("library/string-case-locale", "title")]
static class LibraryStringCaseLocale {
    public static Func<string> Setup(string what) {
        var turkish = CultureInfo.GetCultureInfo("tr");
        var text = string.Concat(Enumerable.Repeat("İstanbul'da ILIK bir ilkbahar günü, ağaçlar çiçek açtı. ", 2000));
        var english = string.Concat(Enumerable.Repeat("the quick brown fox jumps over the lazy dog. ", 2000));
        return what switch {
            "upper" => () => text.ToUpper(turkish).Length.ToString(),
            "lower" => () => text.ToLower(turkish).Length.ToString(),
            _ => () => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(english).Length.ToString(),
        };
    }
}
