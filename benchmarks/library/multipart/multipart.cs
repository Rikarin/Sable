using System.Text;
using Microsoft.AspNetCore.WebUtilities;

// Port of multipart.sb: ASP.NET Core's MultipartReader over the same body,
// held in memory, its file read so many bytes at a time.
[Benchmark("library/multipart", 64)]
[Benchmark("library/multipart", 16384)]
static class LibraryMultipart {
    static byte[] Form(int size) {
        var bytes = new List<byte>(Encoding.ASCII.GetBytes(
            "--boundary\r\nContent-Disposition: form-data; name=\"f\"; filename=\"f.bin\"\r\nContent-Type: application/octet-stream\r\n\r\n"));
        for (var i = 0; i < size; i++) {
            bytes.Add(i % 64 == 63 ? (byte)13 : (byte)(97 + i % 23));
        }

        bytes.AddRange(Encoding.ASCII.GetBytes("\r\n--boundary--\r\n"));
        return bytes.ToArray();
    }

    public static Func<string> Setup(int step) {
        var bytes = Form(1 << 20);
        return () => RunAsync(bytes, step).GetAwaiter().GetResult();
    }

    static async Task<string> RunAsync(byte[] bytes, int step) {
        var reader = new MultipartReader("boundary", new MemoryStream(bytes));
        var room = new byte[step];
        long count = 0;
        long sum = 0;
        while (await reader.ReadNextSectionAsync() is { } section) {
            int got;
            while ((got = await section.Body.ReadAsync(room)) > 0) {
                for (var i = 0; i < got; i++) {
                    sum += room[i];
                }

                count += got;
            }
        }

        return $"{count} {sum}";
    }
}
