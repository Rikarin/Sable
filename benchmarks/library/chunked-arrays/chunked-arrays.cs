// Port of chunked-arrays.sb: Parallel.For over the rows, a Span of each of
// the fifteen channels' row.
[Benchmark("library/chunked-arrays")]
static class LibraryChunkedArrays {
    const int Width = 256;
    const int Height = 1024;
    const int ChannelCount = 15;

    public static Func<string> Setup() {
        var channels = new double[ChannelCount][];
        for (var c = 0; c < ChannelCount; c++) {
            channels[c] = new double[Width * Height];
        }

        return () => Run(channels);
    }

    static string Run(double[][] channels) {
        long total = 0;
        Parallel.For(0, Height, y => {
            long sum = 0;
            for (var c = 0; c < ChannelCount; c++) {
                var row = channels[c].AsSpan(y * Width, Width);
                for (var x = 0; x < row.Length; x++) {
                    row[x] = ((y * Width + x) * (c + 1)) & 1023;
                }

                sum += (long)row[0] + (long)row[row.Length - 1];
            }

            Interlocked.Add(ref total, sum);
        });

        return $"{total}";
    }
}
