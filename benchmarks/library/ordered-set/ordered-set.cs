// Port of ordered-set.sb: .NET has no ordered set, so it is the keys of an
// OrderedDictionary whose values say nothing.
[Benchmark("library/ordered-set")]
static class LibraryOrderedSet {
    public static Func<string> Setup() {
        var names = new string[40_000];
        long x = 12345;
        for (var i = 0; i < names.Length; i++) {
            x = (x * 1103515245 + 12345) % 2147483648;
            names[i] = $"a name that is not short, {x / 1024 % 20_000}";
        }

        return () => Run(names);
    }

    static string Run(string[] names) {
        var set = new OrderedDictionary<string, byte>();
        foreach (var name in names) {
            set.TryAdd(name, 0);
        }

        long total = 0;
        foreach (var name in names) {
            total += set.IndexOf(name);
        }

        foreach (var (name, _) in set) {
            total += name.Length;
        }

        for (var i = 0; i < set.Count; i++) {
            total += set.GetAt(i).Key.Length * 3;
        }

        var middle = set.Count / 2;
        for (var i = 0; i < 200; i++) {
            set.Insert(middle, $"new {i}", 0);
        }

        for (var i = 0; i < 200; i++) {
            set.Remove($"new {i}");
        }

        return $"{set.Count} {total} {set.GetAt(middle).Key}";
    }
}
