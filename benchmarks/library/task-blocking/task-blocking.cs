// Port of task-blocking.sb, with Task.Run: .NET's one pool is given blocking
// work too.
[Benchmark("library/task-blocking")]
static class LibraryTaskBlocking {
    public static string Run() => RunAsync().GetAwaiter().GetResult();

    static async Task<string> RunAsync() {
        long total = 0;
        for (long i = 0; i < 1000; i++) {
            var value = i;
            total = checked(total + await Task.Run(() => value));
        }

        return total.ToString();
    }
}
