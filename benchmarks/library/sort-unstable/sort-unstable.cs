// Port of sort-unstable.sb, with Span<T>.Sort (an introsort).
[Benchmark("library/sort-unstable", "random")]
[Benchmark("library/sort-unstable", "sorted")]
[Benchmark("library/sort-unstable", "reversed")]
[Benchmark("library/sort-unstable", "few-unique")]
static class LibrarySortUnstable {
    public static Func<string> Setup(string shape) {
        checked {
            var values = new long[1000000];
            long x = 42;
            for (var i = 0; i < values.Length; i++) {
                x = (x * 1103515245 + 12345) % 2147483648;
                values[i] = shape switch {
                    "random" => x,
                    "sorted" => i,
                    "reversed" => 1000000 - i,
                    _ => x % 16,
                };
            }

            return () => Run(values);
        }
    }

    static string Run(long[] values) {
        var a = values.ToArray();
        a.AsSpan().Sort();
        var ordered = true;
        for (var i = 1; i < a.Length; i++) {
            if (a[i] < a[i - 1]) { ordered = false; }
        }

        return $"{(ordered ? "true" : "false")} {a[0]} {a[a.Length / 2]} {a[^1]}";
    }
}
