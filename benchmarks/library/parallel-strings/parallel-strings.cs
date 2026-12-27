// Port of parallel-strings.sb: PLINQ.
[Benchmark("library/parallel-strings")]
static class LibraryParallelStrings {
    public static Func<string> Setup() {
        var words = Enumerable.Range(0, 1_000_000).Select(static i => $"a word of some length, number {i}").ToArray();
        return () => {
            var total = words.AsParallel().Sum(static word => (long)word.Length);
            var isLong = words.AsParallel().Any(static word => word.Length > 500);
            long found = 0;
            for (var i = 0; i < 20; i++) {
                found += words.AsParallel().AsOrdered().FirstOrDefault(static word => word.Length > 5)?.Length ?? 0;
            }

            return $"{total} {(isLong ? "true" : "false")} {found}";
        };
    }
}
