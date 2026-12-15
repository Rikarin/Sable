// Threads taking a lock a million times in all to add one to a shared count:
// .NET 11's Lock, through the 'lock' statement.
[Benchmark("library/mutex-threads", 1)]
[Benchmark("library/mutex-threads", 2)]
[Benchmark("library/mutex-threads", 8)]
[Benchmark("library/mutex-threads", 100)]
static class LibraryMutexThreads {
    public static Func<string> Setup(int threads) => () => Run(threads);

    static string Run(int threads) {
        var gate = new Lock();
        long count = 0;
        var each = 1_000_000 / threads;
        var running = new Thread[threads];
        for (var t = 0; t < running.Length; t++) {
            running[t] = new Thread(() => {
                for (var i = 0; i < each; i++) {
                    lock (gate) {
                        count++;
                    }
                }
            });
            running[t].Start();
        }

        foreach (var thread in running) {
            thread.Join();
        }

        return count.ToString();
    }
}
