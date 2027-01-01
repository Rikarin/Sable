// Four threads each counting a quarter of a million keys of 4096 with
// AddOrUpdate and reading one back with GetOrAdd; or one looking at each of a
// thousand strings of a thousand characters a hundred times over.
[Benchmark("library/concurrent-dictionary", "ints")]
[Benchmark("library/concurrent-dictionary", "long")]
static class LibraryConcurrentDictionary {
    public static Func<string> Setup(string keys) {
        if (keys == "ints") {
            return Run;
        }

        var all = new string[1000];
        var numbers = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
        for (var i = 0; i < all.Length; i++) {
            all[i] = new string('k', 1000) + i;
            numbers[all[i]] = i;
        }

        return () => {
            long total = 0;
            for (var round = 0; round < 100; round++) {
                foreach (var key in all) {
                    total += numbers.TryGetValue(key, out var number) ? number : 0;
                }
            }

            return total.ToString();
        };
    }

    static string Run() {
        checked {
            var counts = new System.Collections.Concurrent.ConcurrentDictionary<long, long>();
            var threads = new Thread[4];
            for (var t = 0; t < threads.Length; t++) {
                var seed = t;
                threads[t] = new Thread(() => {
                    long x = seed * 7919 + 1;
                    for (var i = 0; i < 250000; i++) {
                        x = (x * 1103515245 + 12345) % 2147483648;
                        var key = x % 4096;
                        counts.AddOrUpdate(key, 1, static (_, v) => v + 1);
                        counts.GetOrAdd(key + 4096, static _ => 1);
                    }
                });
                threads[t].Start();
            }

            foreach (var thread in threads) {
                thread.Join();
            }

            long total = 0;
            foreach (var entry in counts) {
                total += entry.Value;
            }

            return $"{counts.Count} {total}";
        }
    }
}
