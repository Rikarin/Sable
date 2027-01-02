// Port of date-time.sb. .NET writes a TimeSpan as a clock ("01:02:03.5"), so
// the "duration" writes its parts as Sable does ("1h 2m 3.5s").
[Benchmark("library/date-time", "round trip")]
[Benchmark("library/date-time", "pattern")]
[Benchmark("library/date-time", "duration")]
[Benchmark("library/date-time", "sort")]
[Benchmark("library/date-time", "read mail")]
[Benchmark("library/date-time", "read pattern")]
static class LibraryDateTime {
    public static Func<string> Setup(string what) => what switch {
        "round trip" => RoundTrip,
        "pattern" => Pattern,
        "duration" => Duration,
        "sort" => Sort,
        _ => () => Read(what == "read mail"),
    };

    static string Read(bool mail) {
        checked {
            const string named = "dddd, d MMMM yyyy HH:mm:ss.fff zzz";
            const string header = "ddd, d MMM yyyy HH:mm:ss zzz";
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var texts = new List<string>();
            for (long i = 0; i < 100; i++) {
                var moment = DateTimeOffset.FromUnixTimeMilliseconds(946684800120 + i * 2_719_123_456).ToOffset(TimeSpan.FromHours(1));
                var text = moment.ToString(mail ? header : named, culture);
                // A header's offset has no colon.
                texts.Add(mail ? text.Remove(text.Length - 3, 1) : text);
            }

            long total = 0;
            for (var i = 0; i < 50000; i++) {
                var back = mail ? DateTimeOffset.Parse(texts[i % 100], culture) : DateTimeOffset.ParseExact(texts[i % 100], named, culture);
                total += back.ToUnixTimeSeconds() % 1000 + back.Day;
            }

            return total.ToString();
        }
    }

    static string Sort() {
        checked {
            var epoch = new DateOnly(1970, 1, 1);
            var dates = new List<DateOnly>();
            for (var i = 0; i < 100000; i++) {
                dates.Add(epoch.AddDays((int)((long)i * 7919 % 100003)));
            }

            dates.Sort();
            long total = 0;
            for (var i = 0; i < 100000; i++) {
                total += dates[i].Year * (i % 7) + dates[i].Day;
            }

            return total.ToString();
        }
    }

    static string Duration() {
        checked {
            long total = 0;
            for (long i = 0; i < 100000; i++) {
                total += Text(TimeSpan.FromMilliseconds(3723500 + i * 7919)).Length;
            }

            return total.ToString();
        }
    }

    // A duration of a minute at least.
    static string Text(TimeSpan duration) {
        var text = new System.Text.StringBuilder(32);
        var hours = duration.Ticks / TimeSpan.TicksPerHour;
        if (hours > 0) { text.Append(hours).Append('h'); }

        if (duration.Minutes > 0) {
            if (hours > 0) { text.Append(' '); }

            text.Append(duration.Minutes).Append('m');
        }

        var rest = duration.Ticks % TimeSpan.TicksPerMinute;
        if (rest > 0) {
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $" {(double)rest / TimeSpan.TicksPerSecond:0.#######}s");
        }

        return text.ToString();
    }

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
