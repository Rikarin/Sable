// Port of sorted-set.sb.
[Benchmark("library/sorted-set")]
static class LibrarySortedSet {
    public static Func<string> Setup() {
        checked {
            var values = new List<long>();
            long x = 12345;
            for (var i = 0; i < 200000; i++) {
                x = (x * 1103515245 + 12345) % 2147483648;
                values.Add(x);
            }

            var others = new List<long>();
            for (var i = 0; i < values.Count; i++) {
                others.Add(i % 2 == 0 ? values[i] : values[i] + 1);
            }

            return () => Run(values, others);
        }
    }

    static string Run(List<long> values, List<long> others) {
        checked {
            var members = new SortedSet<long>();
            foreach (var value in values) {
                members.Add(value);
            }

            var hits = 0;
            foreach (var value in values) {
                if (members.Contains(value)) { hits++; }
                if (members.Contains(value + 2147483648)) { hits++; }
            }

            for (var i = 0; i < 200000; i += 3) {
                members.Remove(values[i]);
            }

            long total = 0;
            foreach (var value in members) {
                total = (total * 31 + value) % 1000000007;
            }

            var few = new SortedSet<long>(values.GetRange(0, 20));
            long shared = 0;
            for (var round = 0; round < 50; round++) {
                members.UnionWith(few);
                var common = new SortedSet<long>(few);
                common.IntersectWith(members);
                shared += common.Count;
                members.ExceptWith(few);
                if (!few.Overlaps(members)) { shared++; }
            }

            var many = new SortedSet<long>(others);
            var all = new SortedSet<long>(members);
            all.UnionWith(many);
            var both = new SortedSet<long>(members);
            both.IntersectWith(many);
            shared += all.Count + both.Count;
            members.ExceptWith(many);
            return $"{shared} {members.Count} {hits} {total} {members.Min} {members.Max}";
        }
    }
}
