using System.Security.Cryptography;

// ML-KEM-768: a secret encapsulated for a key, taken out of its ciphertext
// again, and a key made of its seed with its public key, 100 times each.
[Benchmark("library/ml-kem", "encapsulate")]
[Benchmark("library/ml-kem", "decapsulate")]
[Benchmark("library/ml-kem", "key-of-seed")]
static class LibraryMlKem {
    public static Func<string> Setup(string operation) {
        checked {
            var seed = new byte[64];
            Array.Fill(seed, (byte)5);
            var key = MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, seed);
            var other = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, key.ExportEncapsulationKey());
            other.Encapsulate(out var ciphertext, out _);
            return () => Run(operation, key, other, seed, ciphertext);
        }
    }

    static string Run(string operation, MLKem key, MLKem other, byte[] seed, byte[] ciphertext) {
        checked {
            var count = 0;
            for (var i = 0; i < 100; i++) {
                switch (operation) {
                    case "encapsulate":
                        other.Encapsulate(out var made, out _);
                        count += made.Length;
                        break;
                    case "decapsulate":
                        count += key.Decapsulate(ciphertext).Length;
                        break;
                    default:
                        using (var imported = MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, seed)) {
                            count += imported.ExportEncapsulationKey().Length;
                        }

                        break;
                }
            }

            return $"{count}";
        }
    }
}
