using System.Threading.Channels;

// Port of async-operators.sb: .NET's library has no such operators, so each of these is
// written with a task that goes through the sequence and a channel of sixteen,
// as Sable's. A timeout is a CancellationTokenSource that is put off.
[Benchmark("library/async-operators", "merge")]
[Benchmark("library/async-operators", "merge-three")]
[Benchmark("library/async-operators", "timeout")]
static class LibraryAsyncOperators {
    public static string Run(string name) => (name switch {
        "merge" => Merged(50000, 50000),
        "merge-three" => Merged(30000, 30000, 30000),
        _ => TimedOut(100000),
    }).GetAwaiter().GetResult().ToString();

    static async IAsyncEnumerable<long> Numbers(long from, long to) {
        await Task.CompletedTask;
        for (var n = from; n < to; n++) {
            yield return n;
        }
    }

    static async Task<long> Merged(params long[] counts) {
        var merged = Channel.CreateBounded<long>(16);
        var left = counts.Length;
        long start = 0;
        foreach (var count in counts) {
            var from = start;
            start += count;
            _ = Task.Run(async () => {
                await foreach (var n in Numbers(from, from + count)) {
                    await merged.Writer.WriteAsync(n);
                }

                if (Interlocked.Decrement(ref left) == 0) {
                    merged.Writer.Complete();
                }
            });
        }

        long sum = 0;
        await foreach (var n in merged.Reader.ReadAllAsync()) {
            sum = checked(sum + n);
        }

        return sum;
    }

    static async Task<long> TimedOut(long count) {
        var elements = Channel.CreateBounded<long>(16);
        _ = Task.Run(async () => {
            await foreach (var n in Numbers(0, count)) {
                await elements.Writer.WriteAsync(n);
            }

            elements.Writer.Complete();
        });

        long sum = 0;
        using var late = new CancellationTokenSource();
        while (true) {
            if (!elements.Reader.TryRead(out var n)) {
                late.CancelAfter(TimeSpan.FromSeconds(30));
                if (!await elements.Reader.WaitToReadAsync(late.Token)) {
                    return sum;
                }

                continue;
            }

            sum = checked(sum + n);
        }
    }
}
