// BigInteger.ModPow of 256, 1024 and 2048 bits, by an odd modulus and by the
// even one after it.
[Benchmark("library/bigint-powmod")]
static class LibraryBigintPowmod {
    public static Func<string> Setup() {
        checked {
            int[] bits = [256, 1024, 2048];
            var moduli = bits.Select(n => System.Numerics.BigInteger.Pow(3, n) % System.Numerics.BigInteger.Pow(2, n)).ToArray();
            var bases = bits.Select(n => System.Numerics.BigInteger.Pow(5, n) % System.Numerics.BigInteger.Pow(2, n)).ToArray();
            var exponents = bits.Select(n => System.Numerics.BigInteger.Pow(7, n) % System.Numerics.BigInteger.Pow(2, n)).ToArray();
            return () => Run(bases, exponents, moduli);
        }
    }

    static string Run(System.Numerics.BigInteger[] bases, System.Numerics.BigInteger[] exponents, System.Numerics.BigInteger[] moduli) {
        checked {
            long bits = 0;
            ulong low = 0;
            for (var i = 0; i < moduli.Length; i++) {
                foreach (var modulus in new[] { moduli[i], moduli[i] + 1 }) {
                    var power = System.Numerics.BigInteger.ModPow(bases[i], exponents[i], modulus);
                    bits += (long)power.GetBitLength();
                    low ^= (ulong)(power & ulong.MaxValue);
                }
            }

            return $"{bits} {low}";
        }
    }
}
