using System.Text;

// Port of text-decode-chunks.sb, with Encoding.GetDecoder().
[Benchmark("library/text-decode-chunks", "utf8", 24)]
[Benchmark("library/text-decode-chunks", "utf8", 4096)]
[Benchmark("library/text-decode-chunks", "utf16", 24)]
[Benchmark("library/text-decode-chunks", "utf16", 4096)]
static class LibraryTextDecodeChunks {
    public static Func<string> Setup(string encoding, int size) {
        var text = string.Concat(Enumerable.Repeat("Příliš žluťoučký kůň úpěl, and plain words. ", 2000));
        var wide = encoding == "utf16";
        var bytes = (wide ? Encoding.Unicode : Encoding.UTF8).GetBytes(text);
        return () => Run(bytes, wide ? Encoding.Unicode : Encoding.UTF8, wide ? 2 * size : size);
    }

    static string Run(byte[] bytes, Encoding encoding, int size) {
        var decoder = encoding.GetDecoder();
        var room = new char[encoding.GetMaxCharCount(size)];
        long total = 0;
        for (var at = 0; at < bytes.Length; at += size) {
            var count = decoder.GetChars(bytes.AsSpan(at, Math.Min(size, bytes.Length - at)), room, false);
            total += new string(room, 0, count).Length;
        }

        return total.ToString();
    }
}
