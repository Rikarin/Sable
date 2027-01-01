// Port of hex-decode-short.sb.
[Benchmark("library/hex-decode-short")]
static class LibraryHexDecodeShort {
    public static string Run() {
        checked {
            long total = 0;
            for (var i = 0; i < 1000; i++) {
                total += Convert.FromHexString("4bf92f3577b34da6a3ce929d0e0e4736").Length;
            }

            return total.ToString();
        }
    }
}
