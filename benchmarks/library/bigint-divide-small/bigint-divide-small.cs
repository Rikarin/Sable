// Port of bigint-divide-small.sb: a BigInteger of 10,000 64-bit limbs divided
// by one of a single limb ten times over, and one of two limbs ten thousand
// times, for the quotient and the remainder at once.
[Benchmark("library/bigint-divide-small", 640000, 10)]
[Benchmark("library/bigint-divide-small", 128, 10_000)]
static class LibraryBigintDivideSmall {
    public static Func<string> Setup(int bits, int times) {
        var a = System.Numerics.BigInteger.Pow(2, bits) - System.Numerics.BigInteger.Pow(3, bits / 2);
        System.Numerics.BigInteger b = 1_000_000_007;
        return () => Run(a, b, times);
    }

    static string Run(System.Numerics.BigInteger a, System.Numerics.BigInteger b, int times) {
        checked {
            long bits = 0;
            ulong low = 0;
            for (var i = 0; i < times; i++) {
                var (quotient, remainder) = System.Numerics.BigInteger.DivRem(a + i, b);
                bits += (long)quotient.GetBitLength();
                low ^= (ulong)(remainder & ulong.MaxValue);
            }

            return $"{bits} {low}";
        }
    }
}
