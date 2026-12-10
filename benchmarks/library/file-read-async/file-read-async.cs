using System.Text;
using Microsoft.Win32.SafeHandles;

// Port of file-read-async.sb: a FileStream opened for async read with
// ReadAsync through one buffer of 64 KiB, or RandomAccess.ReadAsync at the
// offsets by four tasks, a quarter each.
[Benchmark("library/file-read-async", "stream")]
[Benchmark("library/file-read-async", "offsets")]
static class LibraryFileReadAsync {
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
        path = Path.GetFullPath($"file-read-async-dotnet-{mode}.bin");
        File.WriteAllBytes(path, Text());
        return mode == "stream" ? () => Stream(path).GetAwaiter().GetResult() : () => Offsets(path).GetAwaiter().GetResult();
    }

    public static void Cleanup() {
        File.Delete(path);
    }

    static long Sampled(ReadOnlySpan<byte> buffer, long at) {
        long sum = 0;
        for (var i = (int)((4096 - at % 4096) % 4096); i < buffer.Length; i += 4096) {
            sum += buffer[i];
        }

        return sum;
    }

    static async Task<string> Stream(string path) {
        var buffer = new byte[65536];
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        long total = 0;
        long sum = 0;
        while (true) {
            var got = await file.ReadAsync(buffer.AsMemory());
            if (got == 0) {
                return $"{total} {sum}";
            }

            sum += Sampled(buffer.AsSpan(0, got), total);
            total += got;
        }
    }

    static async Task<(long, long)> Quarter(SafeFileHandle file, long start, long end) {
        var buffer = new byte[65536];
        var at = start;
        long sum = 0;
        while (at < end) {
            var wanted = (int)Math.Min(end - at, buffer.Length);
            var got = await RandomAccess.ReadAsync(file, buffer.AsMemory(0, wanted), at);
            if (got == 0) {
                break;
            }

            sum += Sampled(buffer.AsSpan(0, got), at);
            at += got;
        }

        return (at - start, sum);
    }

    static async Task<string> Offsets(string path) {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
        var size = RandomAccess.GetLength(file);
        var piece = (size + 3) / 4;
        var tasks = new Task<(long, long)>[4];
        for (var i = 0; i < 4; i++) {
            var start = Math.Min(i * piece, size);
            var end = Math.Min((i + 1) * piece, size);
            tasks[i] = Task.Run(() => Quarter(file, start, end));
        }

        long total = 0;
        long sum = 0;
        foreach (var task in tasks) {
            var (read, part) = await task;
            total += read;
            sum += part;
        }

        return $"{total} {sum}";
    }
}
