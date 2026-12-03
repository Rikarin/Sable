using Microsoft.Extensions.Caching.Memory;

// Four threads each reading a quarter of a million keys of 8192 from a
// MemoryCache of 4096, and setting what they miss; the sum of the values
// read or set.
[Benchmark("library/memory-cache")]
static class LibraryMemoryCache {
    public static string Run() {
        checked {
            using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 4096 });
            var entry = new MemoryCacheEntryOptions { Size = 1 };
            var sums = new long[4];
            var threads = new Thread[4];
            for (var t = 0; t < threads.Length; t++) {
                var seed = t;
                threads[t] = new Thread(() => {
                    long x = seed * 7919 + 1;
                    long sum = 0;
                    for (var i = 0; i < 250000; i++) {
                        x = (x * 1103515245 + 12345) % 2147483648;
                        var key = x % 8192;
                        if (cache.TryGetValue(key, out long found)) {
                            sum += found;
                        } else {
                            cache.Set(key, key, entry);
                            sum += key;
                        }
                    }

                    sums[seed] = sum;
                });
                threads[t].Start();
            }

            foreach (var thread in threads) {
                thread.Join();
            }

            return $"{sums.Sum()}";
        }
    }
}
