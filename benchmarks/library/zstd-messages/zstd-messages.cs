using System.IO.Compression;
using System.Linq;
using System.Text;

// Port of zstd-messages.sb.
[Benchmark("library/zstd-messages", 3)]
[Benchmark("library/zstd-messages", 19)]
static class LibraryZstdMessages {
    public static Func<string> Setup(int level) {
        var messages = Enumerable.Range(0, 1000).Select(Message).ToArray();
        return () => Run(messages, level);
    }

    static byte[] Message(int number) {
        return Encoding.UTF8.GetBytes($"{{\"id\": {number}, \"kind\": \"measurement\", \"value\": {number * 31 % 997}, \"unit\": \"meter\"}}");
    }

    static string Run(byte[][] messages, int level) {
        var packed = 0L;
        var whole = 0;
        foreach (var message in messages) {
            var room = new byte[ZstandardEncoder.GetMaxCompressedLength(message.Length)];
            if (!ZstandardEncoder.TryCompress(message, room, out var written, level, 0)) {
                return "no room";
            }

            // The bytes alone, as Zstd.compress gives them.
            packed += room.AsSpan(0, written).ToArray().Length;
            whole += message.Length;
        }

        return packed < whole + 20 * messages.Length ? $"{whole}" : "too much";
    }
}
