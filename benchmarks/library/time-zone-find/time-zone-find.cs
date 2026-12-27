// Port of the "now" of time-zone-find.sb: .NET reads no zone in brackets.
[Benchmark("library/time-zone-find", "now")]
static class LibraryTimeZoneFind {
    public static string Run() {
        checked {
            long total = 0;
            for (long i = 0; i < 2000; i++) { total += DateTime.Now.Year > 2000 ? 1 : 0; }

            return total.ToString();
        }
    }
}
