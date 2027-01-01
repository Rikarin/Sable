using System.IO.Compression;
using System.Linq;
using System.Text;

// Port of zstd-messages.sb.
[Benchmark("library/zstd-messages", "alone", 3)]
[Benchmark("library/zstd-messages", "alone", 19)]
[Benchmark("library/zstd-messages", "dictionary", 3)]
[Benchmark("library/zstd-messages", "dictionary", 19)]
[Benchmark("library/zstd-messages", "read alone", 3)]
[Benchmark("library/zstd-messages", "read dictionary", 3)]
static class LibraryZstdMessages {
    public static Func<string> Setup(string kind, int level) {
        var messages = Enumerable.Range(0, 1000).Select(Message).ToArray();
        var known = Enumerable.Range(1000, 1300).SelectMany(Message).ToArray();
        var dictionary = kind.EndsWith("dictionary") ? ZstandardDictionary.Create(known, level) : null;
        if (kind.StartsWith("read")) {
            var frames = messages.SelectMany(message => Packed(message, level, dictionary)).ToArray();
            return () => Read(frames, dictionary);
        }

        return () => Run(messages, level, dictionary);
    }

    static byte[] Packed(byte[] message, int level, ZstandardDictionary? dictionary) {
        var room = new byte[ZstandardEncoder.GetMaxCompressedLength(message.Length)];
        int written;
        _ = dictionary == null
            ? ZstandardEncoder.TryCompress(message, room, out written, level, 0)
            : ZstandardEncoder.TryCompress(message, room, out written, dictionary, 0);
        return room.AsSpan(0, written).ToArray();
    }

    static string Read(byte[] frames, ZstandardDictionary? dictionary) {
        using var stream = dictionary == null
            ? new ZstandardStream(new MemoryStream(frames), CompressionMode.Decompress)
            : new ZstandardStream(new MemoryStream(frames), CompressionMode.Decompress, dictionary);
        using var output = new MemoryStream();
        stream.CopyTo(output);
        return $"{output.Length}";
    }

    static byte[] Message(int number) {
        return Encoding.UTF8.GetBytes($"{{\"id\": {number}, \"kind\": \"measurement\", \"value\": {number * 31 % 997}, \"unit\": \"meter\"}}");
    }

    static string Run(byte[][] messages, int level, ZstandardDictionary? dictionary) {
        var packed = 0L;
        var whole = 0;
        foreach (var message in messages) {
            var room = new byte[ZstandardEncoder.GetMaxCompressedLength(message.Length)];
            int written;
            var fits = dictionary == null
                ? ZstandardEncoder.TryCompress(message, room, out written, level, 0)
                : ZstandardEncoder.TryCompress(message, room, out written, dictionary, 0);
            if (!fits) {
                return "no room";
            }

            // The bytes alone, as Zstd.compress gives them.
            packed += room.AsSpan(0, written).ToArray().Length;
            whole += message.Length;
        }

        return packed < whole + 20 * messages.Length ? $"{whole}" : "too much";
    }
}
