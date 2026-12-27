// Threads that each build 32 MB of objects and keep them until they are done:
// all of one size, or each those of another.
[Benchmark("library/alloc-live", "one-size", 1)]
[Benchmark("library/alloc-live", "one-size", 8)]
[Benchmark("library/alloc-live", "sizes", 8)]
static class LibraryAllocLive {
    static readonly int[] sizes = [12, 16, 24, 32, 48, 64, 96, 128];

    sealed class Block {
        public readonly ulong[] Words;

        public Block(int count) {
            Words = new ulong[count];
            Array.Fill(Words, 1UL);
        }
    }

    public static Func<string> Setup(string kind, int threads) => () => {
        var totals = new long[threads];
        var running = new Thread[threads];
        for (var t = 0; t < running.Length; t++) {
            var index = t;
            running[t] = new Thread(() => {
                var words = kind == "sizes" ? sizes[index % 8] : 32;
                var live = new Block[(32 << 20) / (words * 8)];
                for (var i = 0; i < live.Length; i++) {
                    live[i] = new Block(words);
                }

                totals[index] = (long)live.Length * words;
            });
            running[t].Start();
        }

        long total = 0;
        for (var t = 0; t < running.Length; t++) {
            running[t].Join();
            total += totals[t];
        }

        return $"{total}";
    };
}
