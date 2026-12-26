// Port of date-time.sb but for its "duration": .NET writes a TimeSpan as a clock.
[Benchmark("library/date-time", "round trip")]
[Benchmark("library/date-time", "pattern")]
static class LibraryDateTime {
    public static Func<string> Setup(string what) => what == "pattern" ? Pattern : RoundTrip;

    static string Pattern() {
        checked {
            long total = 0;
            for (long i = 0; i < 100000; i++) {
                var moment = DateTimeOffset.FromUnixTimeMilliseconds(946684800120 + i * 7919123);
                var text = moment.ToOffset(TimeSpan.FromHours(1)).ToString("ddd yyyy-MM-dd HH:mm:ss.fff zzz", System.Globalization.CultureInfo.InvariantCulture);
                total += text.Length + text[26];
            }

            return total.ToString();
        }
    }

    static string RoundTrip() {
        checked {
            long total = 0;
            for (long i = 0; i < 200000; i++) {
                var moment = DateTimeOffset.FromUnixTimeSeconds(946684800 + i * 7919);
                var text = moment.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
                var back = DateTimeOffset.Parse(text, null, System.Globalization.DateTimeStyles.RoundtripKind);
                total += back.ToUnixTimeSeconds() % 1000 + back.Year + back.Month * 31 + back.Day + back.DayOfYear;
            }

            return total.ToString();
        }
    }
}
