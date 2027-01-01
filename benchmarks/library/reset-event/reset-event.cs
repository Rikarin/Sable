// Port of reset-event.sb, with ManualResetEventSlim and CountdownEvent.
[Benchmark("library/reset-event", 1)]
[Benchmark("library/reset-event", 8)]
static class LibraryResetEvent {
    public static Func<string> Setup(int threads) => () => Run(threads);

    static string Run(int threads) {
        using var ready = new ManualResetEventSlim(true);
        using var done = new CountdownEvent(0);
        var passes = 800_000 / threads;
        var passed = new long[threads];
        var running = new Thread[threads];
        for (var t = 0; t < threads; t++) {
            var index = t;
            running[t] = new Thread(() => {
                long count = 0;
                for (var i = 0; i < passes; i++) {
                    ready.Wait();
                    done.Wait();
                    count++;
                }

                passed[index] = count;
            });
            running[t].Start();
        }

        foreach (var thread in running) {
            thread.Join();
        }

        return passed.Sum().ToString();
    }
}
