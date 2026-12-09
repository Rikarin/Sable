// Port of grouped.sb.
[Benchmark("library/grouped")]
static class LibraryGrouped {
    public static Func<string> Setup() {
        checked {
            var values = new List<long>();
            for (long i = 0; i < 100000; i++) {
                values.Add((i * 7919) % 100000);
            }

            return () => Run(values);
        }
    }

    static string Run(List<long> values) {
        checked {
            long total = 0;
            foreach (var group in values.ToLookup(v => v % 10)) {
                total += group.Key * group.Count() + group.First();
            }

            foreach (var group in values.ToLookup(v => v / 4)) {
                total += group.Key % 7 * group.Count();
            }

            return total.ToString();
        }
    }
}
