// Threads making objects a thousand at a time and letting them go: two
// million in all, however many threads share them.
[Benchmark("library/alloc-threads", 1)]
[Benchmark("library/alloc-threads", 2)]
[Benchmark("library/alloc-threads", 8)]
[Benchmark("library/alloc-threads", 100)]
static class LibraryAllocThreads {
    sealed class Node(long value) {
        public readonly long Value = value;
    }

    public static Func<string> Setup(int threads) => () => Run(threads);

    static string Run(int threads) {
        var each = 2_000_000 / threads;
        var sums = new long[threads];
        var running = new Thread[threads];
        for (var t = 0; t < running.Length; t++) {
            var index = t;
            running[t] = new Thread(() => {
                long sum = 0;
                for (var made = 0; made < each; made += 1000) {
                    var nodes = new Node[1000];
                    for (var i = 0; i < nodes.Length; i++) {
                        nodes[i] = new Node(i);
                    }

                    sum += nodes[999].Value;
                }

                sums[index] = sum;
            });
            running[t].Start();
        }

        long total = 0;
        for (var t = 0; t < running.Length; t++) {
            running[t].Join();
            total += sums[t];
        }

        return total.ToString();
    }
}
