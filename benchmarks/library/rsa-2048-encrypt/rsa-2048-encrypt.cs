using System.Security.Cryptography;

// 200 encryptions, half by OAEP of SHA-256 and half by PKCS #1 v1.5, the last
// of which is decrypted.
[Benchmark("library/rsa-2048-encrypt")]
static class LibraryRsa2048Encrypt {
    // A key of the RSA encryption benchmarks' alone, of 2048 bits.
    const string Pem = """
        -----BEGIN PRIVATE KEY-----
        MIIEvAIBADANBgkqhkiG9w0BAQEFAASCBKYwggSiAgEAAoIBAQC0Kl/dR/FfKoKq
        UaHJS0I0Qo6QsGOGzdqoutR6bot7kENLd1k2sAlIymsqgRJISg0vQOSnvupD/icd
        MCuL/eugx6Pw0lC3SUIodDiRor6G8PjBhCgTErdjZ8P9SGa/Bbrs6fYH0HHlo4I6
        uEo/YOjFCdbHzc56vEN4mpx32iBlFMo75Az/xWJ8+7C5Cho5pw6F8P0z/vlckZya
        KNWV9Urtpfj079sE2/YXzB6hC1jrAenp9PIgQBKyZ/KFvUSNL4nXu88N1LqasWLO
        4jw4k4ZhJJEXX9Lfk2PEozxI4HJ28YccxCT40iOkZ/V9n1awkXUqppl3HKK1VS92
        vCD0K78tAgMBAAECggEABDmTKaE1UPk++uEy4hsy8f7jXeBZCr3691msQACMIk/O
        scjnQJ/nrW6O87GQdqQDHT02r3olZbmvYqD9mgj24W+uq0GcIkD949N34rucuRVF
        2ON+I6/2bEawaXKtDPE3zs4pibAS0uMFW7zbHUaq2exu/jZk3DfcFpdJMIrrsNsX
        uAnPwkjoR6qPf01tjkhfJ77bGpYkXrYr7yjrBTaQLcHX3MZ3bsfXBr+BC5rGzxHz
        GGhEN2dlD+jQ1tqgUFLdNYz4kzmOy3xBUBxgMghUQsIpeF10CkO1gfOSWXTQUrZr
        PKtXMQguSC0RjhK5TXtrLrGAmF7rR+svJbn87tnoCQKBgQDhWAwSPHZ4qfpdCjGW
        Vlet/GS3MFxbEUeecL9CVEwqdChx7zl1tPAw2GLxWpehfFhL90K0E6ilGlC2DGHT
        9mN2K8CdRsztc1AZ8GjwwG2h0kdZVeUCjz6V/qee0BjJHDtwO9Vs7s6DwyZ8ldc3
        tOw7ntZ1JSVd7HrLs/TzqBWCJQKBgQDMrOtC0LkeaoxDsI6pu1xlm0tq9jF/HFmI
        8CTKpUiD11fUD1gQM5Dz8ugMpm/ZifiWXiSmbgCeAh59ontaPjuzhcW4QPUgBpkh
        B7PvsZhwWXThDJv4MnTOsjSiJ/012OJsWZgugM2TvmqnFMsug9uvFD+ZSPGJykQ2
        N7UaHjKGaQKBgA27qfCqkqXD5igpaOA6ntlRmmm3nslGAlFbmaxXKtUjgxt+csgD
        oOe5KD6BQOBsjY0DoqMK16pIMkcF9ihOybz36aMsH20RK/6IsjyJ3aSRBhwhqfU/
        +ZZ2kIyTLg+DkvPCEb2zyA4rpHrPPvB8LDFt+q/k9aQFt24Wp4T552WpAoGAYhXw
        PLnoLSJki7/d7otikTLl5qGLQN4mLlDfYNnqsXwOlAqyajk8Gxxqhj1w1rCfF/iP
        2c5Xr2FWmWC3epzeYX8XLOC8WBexZLnbSmAyrIzCTWOMj1omzjNqs9c0Ko0AnWom
        WwrQ+h/D3sRBRs5cBkBO5jelwSHUpKL3wEd+cRkCgYBiAqR6HJ9hzEHg6OibFXGe
        2MHFXWozdf7+ibuf/zlDAb03Rus1/ew1UJL3vgtLcaNXYn3pPwsXu3bdNX3gyFlK
        5GblA0gvms4v7OLBOjbMksdSqxtkGsPUyhGEUOF/v5MVxji9TK5IZuU281PyeBDi
        9Y2yInWyf6e+vKDSkD41Xw==
        -----END PRIVATE KEY-----
        """;

    public static Func<string> Setup() {
        checked {
            var key = RSA.Create();
            key.ImportFromPem(Pem);
            return () => Run(key);
        }
    }

    static string Run(RSA key) {
        checked {
            var message = new byte[32];
            Array.Fill(message, (byte)7);
            var ciphertext = Array.Empty<byte>();
            for (var round = 0; round < 200; round++) {
                message[round % 32] = (byte)(round % 256);
                ciphertext = key.Encrypt(message, round % 2 == 0 ? RSAEncryptionPadding.OaepSHA256 : RSAEncryptionPadding.Pkcs1);
            }

            return key.Decrypt(ciphertext, RSAEncryptionPadding.Pkcs1).AsSpan().SequenceEqual(message) ? "1" : "0";
        }
    }
}
