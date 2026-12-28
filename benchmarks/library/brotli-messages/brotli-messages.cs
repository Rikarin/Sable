using System.IO.Compression;
using System.Linq;
using System.Text;

// Port of brotli-messages.sb.
[Benchmark("library/brotli-messages", 4)]
[Benchmark("library/brotli-messages", 9)]
[Benchmark("library/brotli-messages", 11)]
static class LibraryBrotliMessages {
    public static Func<string> Setup(int quality) {
        var messages = Enumerable.Range(0, 100).Select(Message).ToArray();
        return () => Run(messages, quality);
    }

    static byte[] Message(int number) {
        return Encoding.UTF8.GetBytes($"{{\"id\": {number}, \"kind\": \"measurement\", \"value\": {number * 31 % 997}, \"unit\": \"meter\"}}");
    }

    static string Run(byte[][] messages, int quality) {
        var packed = new byte[1024];
        var total = 0;
        var whole = 0;
        foreach (var message in messages) {
            using var encoder = new BrotliEncoder(quality, 22);
            encoder.Compress(message, packed, out _, out var written, isFinalBlock: false);
            total += written;
            encoder.Flush(packed.AsSpan(), out written);
            total += written;
            encoder.Compress([], packed, out _, out written, isFinalBlock: true);
            total += written;
            whole += message.Length;
        }

        return total < whole + 20 * messages.Length ? $"{whole}" : "too much";
    }
}
