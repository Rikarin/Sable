// Port of buffer-pool.sb. A rented array is as long as it was asked for, so
// the bytes are written at an index rather than appended.
using System.Buffers;

[Benchmark("library/buffer-pool")]
static class LibraryBufferPool {
    public static string Run() {
        checked {
            long total = 0;
            for (var i = 0; i < 100000; i++) {
                var bytes = ArrayPool<byte>.Shared.Rent(4096);
                for (var j = 0; j < 100; j++) {
                    bytes[j] = unchecked((byte)(i + j));
                }

                total += bytes[99];
                ArrayPool<byte>.Shared.Return(bytes);
            }

            return $"{total}";
        }
    }
}
