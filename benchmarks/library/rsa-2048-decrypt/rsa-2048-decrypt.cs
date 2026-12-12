using System.Security.Cryptography;

// 20 decryptions, half by OAEP of SHA-256 and half by PKCS #1 v1.5, of a
// byte's sum.
[Benchmark("library/rsa-2048-decrypt")]
static class LibraryRsa2048Decrypt {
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
            for (var round = 0; round < 20; round++) {
                var message = round % 2 == 0 ? key.Decrypt(oaep, RSAEncryptionPadding.OaepSHA256) : key.Decrypt(pkcs1, RSAEncryptionPadding.Pkcs1);
                sum += message[round % 32];
            }

            return $"{sum}";
        }
    }
}
