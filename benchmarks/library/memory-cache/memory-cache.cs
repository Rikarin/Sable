using Microsoft.Extensions.Caching.Memory;

// Port of memory-cache.sb: threads for its tasks. In "large", an entry set
// where there is no room is not kept, and the cache is compacted on another
// thread, so that this one sets as many but keeps others.
[Benchmark("library/memory-cache", "ints")]
[Benchmark("library/memory-cache", "objects")]
[Benchmark("library/memory-cache", "replace")]
[Benchmark("library/memory-cache", "large")]
static class LibraryMemoryCache {
    sealed class Item(long number) {
        public readonly long Number = number;
    }

    static MemoryCache? kept;

    public static Func<string> Setup(string what) {
        var items = new Item[8192];
        for (var i = 0; i < items.Length; i++) {
            items[i] = new Item(i);
        }

        switch (what) {
            case "ints": return () => Run(4, Ints);
            case "objects": return () => Run(16, (cache, entry, seed) => Objects(cache, entry, seed, items));
            case "replace": {
                var cache = kept = new MemoryCache(new MemoryCacheOptions { SizeLimit = 4096 });
                return () => Replace(cache, items);
            }
            default: {
                var cache = kept = new MemoryCache(new MemoryCacheOptions { SizeLimit = 1_600_000 });
                var one = new MemoryCacheEntryOptions { Size = 1 };
                for (var i = 0; i < 1_600_000; i++) {
                    cache.Set((long)i, (long)i, one);
                }

                var large = new MemoryCacheEntryOptions { Size = 400 };
                var next = 2_000_000L;
                return () => {
                    checked {
                        for (var i = 0; i < 20_000; i++) {
                            cache.Set(next, next, large);
                            next++;
                        }

                        return "";
                    }
                };
            }
        }
    }

    public static void Cleanup() {
        kept?.Dispose();
    }

    static long Ints(MemoryCache cache, MemoryCacheEntryOptions entry, int seed) {
        checked {
            long x = seed * 7919 + 1;
            long sum = 0;
            for (var i = 0; i < 250_000; i++) {
                x = (x * 1103515245 + 12345) % 2147483648;
                var key = x % 8192;
                if (cache.TryGetValue(key, out long found)) {
                    sum += found;
                } else {
                    cache.Set(key, key, entry);
                    sum += key;
                }
            }

            return sum;
        }
    }

    static long Objects(MemoryCache cache, MemoryCacheEntryOptions entry, int seed, Item[] items) {
        checked {
            long x = seed * 7919 + 1;
            long sum = 0;
            for (var i = 0; i < 50_000; i++) {
                x = (x * 1103515245 + 12345) % 2147483648;
                var key = x % 8192;
                if (cache.TryGetValue(key, out Item? found)) {
                    sum += found!.Number;
                } else {
                    cache.Set(key, items[key], entry);
                    sum += key;
                }
            }

            return sum;
        }
    }

    static string Run(int tasks, Func<MemoryCache, MemoryCacheEntryOptions, int, long> read) {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 4096 });
        var entry = new MemoryCacheEntryOptions { Size = 1 };
        var sums = new long[tasks];
        var threads = new Thread[tasks];
        for (var t = 0; t < threads.Length; t++) {
            var seed = t;
            threads[t] = new Thread(() => sums[seed] = read(cache, entry, seed));
            threads[t].Start();
        }

        foreach (var thread in threads) {
            thread.Join();
        }

        return $"{sums.Sum()}";
    }

    static string Replace(MemoryCache cache, Item[] items) {
        checked {
            var entry = new MemoryCacheEntryOptions { Size = 1 };
            for (var i = 0; i < 200_000; i++) {
                cache.Set((long)(i % 1000), items[i & 8191], entry);
            }

            long sum = 0;
            for (long key = 0; key < 1000; key++) {
                sum += cache.Get<Item>(key)!.Number;
            }

            return $"{sum}";
        }
    }
}
