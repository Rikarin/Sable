// Port of time-zone-find.sb. .NET reads no zone in brackets, so "parse" takes
// it from the text, finds it, and holds the offset to it.
[Benchmark("library/time-zone-find", "now")]
[Benchmark("library/time-zone-find", "parse")]
static class LibraryTimeZoneFind {
    static readonly string[] texts = [
        "2026-11-17T09:05:03+01:00[Europe/Prague]",
        "2026-07-01T10:00:11Z[America/New_York]",
        "2026-07-01T10:00:17+05:30[Asia/Kolkata]",
        "2026-02-03T04:05:06[Australia/Sydney]",
    ];

    public static Func<string> Setup(string what) => what == "now" ? Now : Parse;

    static string Parse() {
        checked {
            long total = 0;
            for (long i = 0; i < 2000; i++) { total += Moment(texts[i % texts.Length]).ToUnixTimeSeconds() % 1000; }

            return total.ToString();
        }
    }

    static DateTimeOffset Moment(string text) {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var open = text.IndexOf('[');
        var zone = TimeZoneInfo.FindSystemTimeZoneById(text[(open + 1)..^1]);
        var stamp = text.AsSpan(0, open);
        if (stamp[^1] != 'Z' && stamp[19..].IsEmpty) {
            var local = DateTime.ParseExact(stamp, "yyyy-MM-dd'T'HH:mm:ss", invariant);
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }

        var moment = DateTimeOffset.ParseExact(stamp, "yyyy-MM-dd'T'HH:mm:ssK", invariant);
        if (stamp[^1] != 'Z' && zone.GetUtcOffset(moment) != moment.Offset) { throw new FormatException(text); }

        return TimeZoneInfo.ConvertTime(moment, zone);
    }

    static string Now() {
        checked {
            long total = 0;
            for (long i = 0; i < 2000; i++) { total += DateTime.Now.Year > 2000 ? 1 : 0; }

            return total.ToString();
        }
    }
}
