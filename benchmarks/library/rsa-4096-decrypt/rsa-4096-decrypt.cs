using System.Security.Cryptography;

// 4 decryptions, half by OAEP of SHA-256 and half by PKCS #1 v1.5, of a
// byte's sum.
[Benchmark("library/rsa-4096-decrypt")]
static class LibraryRsa4096Decrypt {
    // A key of the RSA encryption benchmarks' alone, of 4096 bits.
    const string Pem = """
        -----BEGIN PRIVATE KEY-----
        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
        9VRNlWOmRBxEW1u/vuDp0gp1+jEWLMw=
        -----END PRIVATE KEY-----
        """;

    public static Func<string> Setup() {
        checked {
            var key = RSA.Create();
            key.ImportFromPem(Pem);
            var message = new byte[32];
            Array.Fill(message, (byte)7);
            message[1] = 9;
            var oaep = key.Encrypt(message, RSAEncryptionPadding.OaepSHA256);
            var pkcs1 = key.Encrypt(message, RSAEncryptionPadding.Pkcs1);
            return () => Run(key, oaep, pkcs1);
        }
    }

    static string Run(RSA key, byte[] oaep, byte[] pkcs1) {
        checked {
            var sum = 0;
            for (var round = 0; round < 4; round++) {
                var message = round % 2 == 0 ? key.Decrypt(oaep, RSAEncryptionPadding.OaepSHA256) : key.Decrypt(pkcs1, RSAEncryptionPadding.Pkcs1);
                sum += message[round % 32];
            }

            return $"{sum}";
        }
    }
}
