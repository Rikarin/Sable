// Port of sorted-build.sb: a SortedDictionary takes no pairs in order at
// once, so they are added; it is split as its entries are, and a SortedSet
// is made of a sequence.
[Benchmark("library/sorted-build")]
static class LibrarySortedBuild {
    public static Func<string> Setup() {
        var pairs = new KeyValuePair<long, long>[200_000];
        var keys = new long[200_000];
        for (var i = 0; i < pairs.Length; i++) {
            pairs[i] = new(i * 3L, i);
            keys[i] = i * 3L;
        }

        return () => Run(pairs, keys);
    }

    static SortedDictionary<long, long> Made(IEnumerable<KeyValuePair<long, long>> pairs) {
        var made = new SortedDictionary<long, long>();
        foreach (var pair in pairs) {
            made.Add(pair.Key, pair.Value);
        }

        return made;
    }

    static string Run(KeyValuePair<long, long>[] pairs, long[] keys) {
        var all = Made(pairs);
        var set = new SortedSet<long>(keys);
        var whole = all.Count;
        var middle = keys[keys.Length / 2];
        var low = Made(all.Where(pair => pair.Key < middle));
        var high = Made(all.Where(pair => pair.Key >= middle));
        var taken = high.Keys.ToArray();
        return $"{whole} {set.Count} {low.Count} {high.Count} {taken[^1]}";
    }
}
