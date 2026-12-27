// Port of resilience-pipeline.sb. .NET has no pipeline of its own (Polly is a
// package), so this is what a program writes without one: a token source that
// cancels itself for each timeout, a semaphore for the limiter, a loop for
// the retries and a lock and two counts for the circuit breaker.
[Benchmark("library/resilience-pipeline", "empty")]
[Benchmark("library/resilience-pipeline", "timeout")]
[Benchmark("library/resilience-pipeline", "standard")]
static class LibraryResiliencePipeline {
    static readonly SemaphoreSlim permits = new(1000);
    static readonly object circuit = new();
    static int succeeded, failed;

    public static Func<string> Setup(string kind) {
        Func<Func<CancellationToken, ValueTask<long>>, ValueTask<long>> pipeline = kind switch {
            "empty" => body => body(CancellationToken.None),
            "timeout" => body => Limited(TimeSpan.FromSeconds(10), CancellationToken.None, body),
            _ => Standard,
        };
        return () => Run(pipeline).GetAwaiter().GetResult();
    }

    static async ValueTask<long> Limited(TimeSpan limit, CancellationToken outer, Func<CancellationToken, ValueTask<long>> body) {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(outer);
        source.CancelAfter(limit);
        try {
            return await body(source.Token);
        } catch (OperationCanceledException) when (!outer.IsCancellationRequested) {
            throw new TimeoutException();
        }
    }

    static async ValueTask<long> Standard(Func<CancellationToken, ValueTask<long>> body) {
        if (!permits.Wait(0)) throw new InvalidOperationException("no permit");
        try {
            return await Limited(TimeSpan.FromSeconds(30), CancellationToken.None, async token => {
                for (var attempt = 0; ; attempt++) {
                    try {
                        var value = await Limited(TimeSpan.FromSeconds(10), token, body);
                        lock (circuit) succeeded++;
                        return value;
                    } catch (Exception error) when (error is not OperationCanceledException && attempt < 3) {
                        lock (circuit) failed++;
                        await Task.Delay(TimeSpan.FromSeconds(2), token);
                    }
                }
            });
        } finally {
            permits.Release();
        }
    }

    static async Task<string> Run(Func<Func<CancellationToken, ValueTask<long>>, ValueTask<long>> pipeline) {
        long sum = 0;
        for (long i = 0; i < 10000; i++) {
            var value = i;
            sum = checked(sum + await pipeline(_ => new ValueTask<long>(value)));
        }

        return sum.ToString();
    }
}
