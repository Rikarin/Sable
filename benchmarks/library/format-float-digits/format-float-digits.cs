using System.Globalization;

// Port of format-float-digits.sb. "e3" writes an exponent of three digits, so
// the scientific notation is by a pattern of two, as Sable's is.
[Benchmark("library/format-float-digits")]
static class LibraryFormatFloatDigits {
    public static string Run() {
        checked {
            long x = 12345;
            long characters = 0;
            for (var i = 0; i < 100000; i++) {
                x = (x * 1103515245 + 12345) % 2147483648;
                var value = ((double)(x * 2 + 1) / 4096.0 / 3.0 + 0.5) * (i % 3 == 0 ? 1e20 : i % 3 == 1 ? 1e-20 : 1.0);
                characters += value.ToString("0.000e+00", CultureInfo.InvariantCulture).Length;
                characters += value.ToString("G6", CultureInfo.InvariantCulture).Length;
            }

            return characters.ToString();
        }
    }
}
