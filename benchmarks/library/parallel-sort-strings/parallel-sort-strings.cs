// Port of parallel-sort-strings.sb: PLINQ's OrderBy, which has no sort in place.
[Benchmark("library/parallel-sort-strings")]
static class LibraryParallelSortStrings {
    public static Func<string> Setup() {
        var words = Enumerable.Range(0, 1_000_000).Select(static i => $"a word of some length, number {i * 7919L % 1_000_003}").ToArray();
        var own = words;
        return () => {
            own = own.AsParallel().AsOrdered().OrderBy(static word => word.Length).ToArray();
            var sorted = words.AsParallel().AsOrdered().OrderBy(static word => word.Length).ToArray();
            return $"{own[0].Length} {own[999_999].Length} {sorted[0].Length} {sorted[999_999].Length}";
        };
    }
}
