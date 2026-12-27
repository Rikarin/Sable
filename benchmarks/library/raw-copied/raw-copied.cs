// Port of raw-copied.sb: a span's ToArray, which copies from any address.
[Benchmark("library/raw-copied")]
static class LibraryRawCopied {
    public static string Run() {
        var bytes = GC.AllocateUninitializedArray<byte>(100_000, pinned: true);
        var floats = GC.AllocateUninitializedArray<double>(10_000, pinned: true);
        for (var i = 0; i < 100_000; i++) {
            bytes[i] = (byte)(i % 251);
        }

        for (var i = 0; i < 10_000; i++) {
            floats[i] = i;
        }

        var total = 0.0;
        for (var round = 1; round <= 10; round++) {
            var few = bytes.AsSpan(0, 1_000).ToArray();
            var many = bytes.AsSpan().ToArray();
            var wide = floats.AsSpan().ToArray();
            total += few[round] + many[^round] + wide[^round];
        }

        return ((long)total).ToString();
    }
}
