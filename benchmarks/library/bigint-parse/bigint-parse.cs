// BigInteger.Parse of 5, 38 and 380 digits, a thousand, a hundred and ten
// times over, and of 100,000.
[Benchmark("library/bigint-parse")]
static class LibraryBigintParse {
    public static Func<string> Setup() {
        checked {
            var texts = new[] { (Digits(5), 1000), (Digits(38), 100), (Digits(380), 10), (Digits(100000), 1) };
            return () => Run(texts);
        }
    }

    static string Digits(long count) {
        checked {
            var text = new System.Text.StringBuilder();
            for (long i = 0; i < count; i++) {
                text.Append((i * i + 7 * i + 1) % 9 + 1);
            }

            return text.ToString();
        }
    }

    static string Run((string, int)[] texts) {
        long bits = 0;
        ulong low = 0;
        foreach (var (text, times) in texts) {
            for (var i = 0; i < times; i++) {
                var value = System.Numerics.BigInteger.Parse(text);
                bits += (long)value.GetBitLength();
                low = unchecked(low * 31 + (ulong)(value & ulong.MaxValue));
            }
        }

        return $"{bits} {low}";
    }
}
