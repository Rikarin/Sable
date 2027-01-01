// Port of bigint-gcd.sb: BigInteger.GreatestCommonDivisor of numbers of 32,
// 100, 1,000 and 4,000 limbs.
[Benchmark("library/bigint-gcd", 32, 100)]
[Benchmark("library/bigint-gcd", 100, 20)]
[Benchmark("library/bigint-gcd", 1000, 1)]
[Benchmark("library/bigint-gcd", 4000, 1)]
static class LibraryBigintGcd {
    public static Func<string> Setup(int limbs, int times) {
        System.Numerics.BigInteger factor = 1_000_000_007;
        var a = Number(limbs, 1) * factor;
        var b = Number(limbs, 2) * factor;
        return () => Run(a, b, factor, times);
    }

    static string Run(System.Numerics.BigInteger a, System.Numerics.BigInteger b, System.Numerics.BigInteger factor, int times) {
        System.Numerics.BigInteger sum = 0;
        for (var i = 0; i < times; i++) {
            sum += System.Numerics.BigInteger.GreatestCommonDivisor(a, b + factor * (2 * i));
        }

        return $"{sum}";
    }

    static System.Numerics.BigInteger Number(int limbs, ulong seed) {
        unchecked {
            var bytes = new byte[limbs * 8];
            var state = seed;
            for (var i = 0; i < bytes.Length; i++) {
                state = state * 6364136223846793005 + 1442695040888963407;
                bytes[i] = (byte)(state >> 56);
            }

            bytes[0] |= 1;
            return new System.Numerics.BigInteger(bytes, isUnsigned: true);
        }
    }
}
