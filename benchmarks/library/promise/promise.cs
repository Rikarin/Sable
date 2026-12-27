// Port of promise.sb: a TaskCompletionSource<long>.
[Benchmark("library/promise")]
static class LibraryPromise {
    public static string Run() => RunAsync().GetAwaiter().GetResult();

    static async Task<long> Completed() {
        long sum = 0;
        for (long i = 0; i < 500000; i++) {
            var promise = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            promise.TrySetResult(i);
            sum = checked(sum + await promise.Task);
        }

        return sum;
    }

    static async Task<long> Awaited() {
        var promises = new List<TaskCompletionSource<long>>();
        var tasks = new List<Task<long>>();
        for (var i = 0; i < 10000; i++) {
            var promise = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            promises.Add(promise);
            tasks.Add(Task.Run(async () => await promise.Task));
        }

        for (var i = 0; i < 10000; i++) {
            promises[i].TrySetResult(i);
        }

        return (await Task.WhenAll(tasks)).Sum();
    }

    static async Task<string> RunAsync() => $"{await Completed()} {await Awaited()}";
}
