// Port of random-default.sb.
[Benchmark("library/random-default")]
static class LibraryRandomDefault {
    public static string Run() {
        checked {
            long total = 0;
            for (var i = 0; i < 20000000; i++) {
                total += Random.Shared.Next(0, 1000);
            }

            return $"{(total + 100000000) / 200000000}";
        }
    }
}
