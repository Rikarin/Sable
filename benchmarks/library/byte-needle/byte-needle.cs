// Port of byte-needle.sb.
[Benchmark("library/byte-needle")]
static class LibraryByteNeedle {
    public static Func<string> Setup() {
        checked {
            var bytes = new byte[1048576];
            for (var i = 0; i < bytes.Length; i++) {
                bytes[i] = i % 1000 == 999 ? (byte)13 : (byte)(i % 97);
            }

            byte[] end = [13, 10, 13, 10];
            end.CopyTo(bytes, 1048570);
            byte[] boundary = [45, 45, 98, 111, 117, 110, 100, 97, 114, 121, 45, 45, 49, 50, 51, 52];
            byte[] separator = [13, 10];
            return () => Run(bytes, end, boundary, separator);
        }
    }

    static string Run(byte[] bytes, byte[] end, byte[] boundary, byte[] separator) {
        checked {
            long total = 0;
            for (var round = 0; round < 100; round++) {
                total += bytes.AsSpan().IndexOf(end);
                total += bytes.AsSpan().IndexOf(boundary) >= 0 ? 1 : 0;
                // The runs MemoryExtensions.Split gives, as Sable's split returns them.
                var runs = new List<Range>();
                foreach (var range in bytes.AsSpan(0, 65536).Split(separator)) {
                    runs.Add(range);
                }

                total += runs.Count;
            }

            return total.ToString();
        }
    }
}
