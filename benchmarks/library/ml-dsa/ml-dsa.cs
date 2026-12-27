#pragma warning disable SYSLIB5006 // MLDsa is experimental.
using System.Security.Cryptography;

// ML-DSA-65: a signature checked, a message signed, and a key made of its
// seed with its public key, 128 times each: each signature is of another
// message, as how often signing begins again goes by the message.
[Benchmark("library/ml-dsa", "verify")]
[Benchmark("library/ml-dsa", "sign")]
[Benchmark("library/ml-dsa", "key-of-seed")]
static class LibraryMlDsa {
    public static Func<string> Setup(string operation) {
        checked {
            var seed = new byte[32];
            Array.Fill(seed, (byte)5);
            var key = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa65, seed);
            var other = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, key.ExportMLDsaPublicKey());
            var message = new byte[64];
            Array.Fill(message, (byte)7);
            var signature = key.SignData(message);
            return () => Run(operation, key, other, seed, signature);
        }
    }

    static string Run(string operation, MLDsa key, MLDsa other, byte[] seed, byte[] signature) {
        checked {
            var message = new byte[64];
            Array.Fill(message, (byte)7);
            var count = 0;
            for (var i = 0; i < 128; i++) {
                switch (operation) {
                    case "verify":
                        count += other.VerifyData(message, signature) ? 1 : 0;
                        break;
                    case "sign":
                        message[0] = (byte)i;
                        count += key.SignData(message).Length;
                        break;
                    default:
                        using (var imported = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa65, seed)) {
                            count += imported.ExportMLDsaPublicKey().Length;
                        }

                        break;
                }
            }

            return $"{count}";
        }
    }
}
