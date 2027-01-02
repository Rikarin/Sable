// Port of format-date-locale.sb.
[Benchmark("library/format-date-locale", "write date")]
[Benchmark("library/format-date-locale", "write time")]
[Benchmark("library/format-date-locale", "write time in English")]
[Benchmark("library/format-date-locale", "read date")]
static class LibraryFormatDateLocale {
    public static Func<string> Setup(string what) {
        var german = new System.Globalization.CultureInfo("de-DE");
        var english = new System.Globalization.CultureInfo("en-US");
        var texts = new List<string>();
        for (var i = 0; i < 100; i++) {
            texts.Add(DateTimeOffset.UnixEpoch.AddDays(10957 + i * 37).ToString("D", german));
        }

        return what switch {
            "write date" => () => Write("D", german),
            "write time" => () => Write("T", german),
            "write time in English" => () => Write("T", english),
            _ => () => Read(texts, german),
        };
    }

    static string Write(string pattern, System.Globalization.CultureInfo culture) {
        long total = 0;
        for (long i = 0; i < 20000; i++) {
            total += DateTimeOffset.FromUnixTimeSeconds(946684800 + i * 7919123).ToString(pattern, culture).Length;
        }

        return total.ToString();
    }

    static string Read(List<string> texts, System.Globalization.CultureInfo culture) {
        long total = 0;
        for (var i = 0; i < 20000; i++) {
            total += DateOnly.ParseExact(texts[i % texts.Count], "D", culture).Day;
        }

        return total.ToString();
    }
}
