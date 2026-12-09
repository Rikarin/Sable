using System.IO.Compression;
using System.Text;

// Port of file-read.sb: a FileStream, or a GZipStream over one, read
// through one buffer of 64 KiB.
[Benchmark("library/file-read", "plain")]
[Benchmark("library/file-read", "gzip")]
static class LibraryFileRead {
    static byte[] Text() {
        var text = new MemoryStream();
        for (var i = 0; text.Length < 16_000_000; i++) {
            var line = Encoding.UTF8.GetBytes($"line {i} of the file, with some more text after it\n");
            text.Write(line, 0, line.Length);
        }

        return text.ToArray();
    }

    static string path = "";

    public static Func<string> Setup(string mode) {
        path = Path.GetFullPath($"file-read-dotnet-{mode}.bin");
        var bytes = Text();
        if (mode == "gzip") {
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, new ZLibCompressionOptions { CompressionLevel = 6 }, true)) {
                gzip.Write(bytes, 0, bytes.Length);
            }

            File.WriteAllBytes(path, packed.ToArray());
        } else {
            File.WriteAllBytes(path, bytes);
        }

        return () => Run(path, mode == "gzip");
    }

    public static void Cleanup() {
        File.Delete(path);
    }

    static string Drain(Stream reader, byte[] buffer) {
        long total = 0;
        long sum = 0;
        while (true) {
            var got = reader.Read(buffer, 0, buffer.Length);
            if (got == 0) {
                return $"{total} {sum}";
            }

            for (var i = (int)((4096 - total % 4096) % 4096); i < got; i += 4096) {
                sum += buffer[i];
            }

            total += got;
        }
    }

    static string Run(string path, bool packed) {
        var buffer = new byte[65536];
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        if (packed) {
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            return Drain(gzip, buffer);
        }

        return Drain(file, buffer);
    }
}
