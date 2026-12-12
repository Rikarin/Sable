// Port of map-append.sb: each key's List appended to where the dictionary
// keeps it.
[Benchmark("library/map-append")]
static class LibraryMapAppend {
    public static Func<string> Setup() {
        checked {
            var values = new List<long>();
            for (long i = 0; i < 100000; i++) {
                values.Add(i * 7919 % 100000);
            }

            return () => Run(values);
        }
    }

    static string Run(List<long> values) {
        checked {
            var lists = new Dictionary<long, List<long>>();
            for (long key = 0; key < 64; key++) {
                lists[key] = new List<long>();
            }

            foreach (var v in values) {
                var key = v % 64;
                lists[key].Add(v);
                if (lists.TryGetValue(key + 64, out var missing)) {
                    missing.Add(v);
                }
            }

            long total = 0;
            for (long key = 0; key < 64; key++) {
                var list = lists[key];
                total += key * list.Count + list[list.Count - 1];
            }

            return $"{lists.Count} {total}";
        }
    }
}
