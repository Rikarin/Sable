using System.IO.Compression;


[Benchmark("library/brotli-compress", "text")]
[Benchmark("library/brotli-compress", "numbers")]
static class LibraryBrotliCompress {
    public static Func<string> Setup(string kind) {
        if (kind == "numbers") {
            var numbers = Numbers();
            return () => RunNumbers(numbers);
        }

        var text = CompressionSample.Text();
        return () => Run(text);
    }

    static byte[] Numbers() {
        var bytes = new byte[400_000];
        var state = 1UL;
        var number = 0;
        for (var at = 0; at < bytes.Length; at += 4) {
            state = unchecked(state * 6364136223846793005 + 1442695040888963407);
            number += 7 + (int) ((state >> 33) % 11);
            BitConverter.TryWriteBytes(bytes.AsSpan(at), number);
        }

        return bytes;
    }

    static string RunNumbers(byte[] numbers) {
        var packed = CompressionSample.Compressed(numbers, static packed => new BrotliStream(packed, new BrotliCompressionOptions { Quality = 5 }, true)).Length;
        return packed < numbers.Length / 3 ? $"{numbers.Length}" : "too much";
    }

    static string Run(byte[] text) {
        long total = 0;
        for (var round = 0; round < 3; round++) {
            total += CompressionSample.Compressed(text, static packed => new BrotliStream(packed, new BrotliCompressionOptions { Quality = 4 }, true)).Length;
        }

        total += CompressionSample.Compressed(text, static packed => new BrotliStream(packed, new BrotliCompressionOptions { Quality = 1 }, true)).Length;
        return total > text.Length ? $"{text.Length}" : "nothing";
    }
}
