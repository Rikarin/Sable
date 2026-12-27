using System.Threading.Channels;

// Port of async-operators.sb: .NET's library has no such operators, so each of these is
// written with a task that goes through the sequence and a channel of sixteen,
// as Sable's. A timeout is a CancellationTokenSource that is put off.
[Benchmark("library/async-operators", "merge")]
[Benchmark("library/async-operators", "merge-three")]
[Benchmark("library/async-operators", "timeout")]
[Benchmark("library/async-operators", "chunked-every")]
[Benchmark("library/async-operators", "combine-latest")]
[Benchmark("library/async-operators", "flat-map")]
[Benchmark("library/async-operators", "switch-to-latest")]
static class LibraryAsyncOperators {
    public static Func<string> Setup(string name) => () => (name switch {
        "merge" => Merged(50000, 50000),
        "merge-three" => Merged(30000, 30000, 30000),
        "timeout" => TimedOut(100000),
        "chunked-every" => Chunked(100000, 100),
        "combine-latest" => Combined(50000),
        "flat-map" => FlatMapped(100, 1000, 4),
        _ => Switched(100000),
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

    // A chunk is given when it is full, or when its time is over.
    static async Task<long> Chunked(long count, int size) {
        var elements = Channel.CreateBounded<long>(16);
        _ = Task.Run(async () => {
            await foreach (var n in Numbers(0, count)) {
                await elements.Writer.WriteAsync(n);
            }

            elements.Writer.Complete();
        });

        long sum = 0;
        var chunk = new List<long>(size);
        using var late = new CancellationTokenSource();
        late.CancelAfter(TimeSpan.FromSeconds(30));
        while (true) {
            if (elements.Reader.TryRead(out var n)) {
                chunk.Add(n);
                if (chunk.Count < size) {
                    continue;
                }
            } else if (await elements.Reader.WaitToReadAsync(late.Token)) {
                continue;
            }

            if (chunk.Count == 0) {
                return sum;
            }

            sum = checked(sum + chunk.Count * chunk[0]);
            chunk = new List<long>(size);
            late.CancelAfter(TimeSpan.FromSeconds(30));
        }
    }

    static async Task<long> Combined(long count) {
        var pairs = Channel.CreateBounded<(long, long)>(16);
        var latest = new long?[2];
        var gate = new object();
        var left = 2;
        for (var side = 0; side < 2; side++) {
            var own = side;
            _ = Task.Run(async () => {
                await foreach (var n in Numbers(0, count)) {
                    (long, long)? pair = null;
                    lock (gate) {
                        latest[own] = n;
                        if (latest[0] is long a && latest[1] is long b) {
                            pair = (a, b);
                        }
                    }

                    if (pair is { } both) {
                        await pairs.Writer.WriteAsync(both);
                    }
                }

                if (Interlocked.Decrement(ref left) == 0) {
                    pairs.Writer.Complete();
                }
            });
        }

        // The pairs of two writers may come in another order than they were
        // made in: the last is the one that is greatest.
        long last = 0;
        await foreach (var (a, b) in pairs.Reader.ReadAllAsync()) {
            last = Math.Max(last, a + b);
        }

        return last;
    }

    static async Task<long> FlatMapped(long sequences, long each, int parallel) {
        var elements = Channel.CreateBounded<long>(16);
        _ = Task.Run(async () => {
            var options = new ParallelOptions { MaxDegreeOfParallelism = parallel };
            await Parallel.ForEachAsync(Numbers(0, sequences), options, async (i, _) => {
                await foreach (var n in Numbers(i * each, (i + 1) * each)) {
                    await elements.Writer.WriteAsync(n);
                }
            });
            elements.Writer.Complete();
        });

        long sum = 0;
        await foreach (var n in elements.Reader.ReadAllAsync()) {
            sum = checked(sum + n);
        }

        return sum;
    }

    // Of one sequence, which nothing takes the place of.
    static async Task<long> Switched(long count) {
        var elements = Channel.CreateBounded<long>(16);
        using var replaced = new CancellationTokenSource();
        _ = Task.Run(async () => {
            await foreach (var n in Numbers(0, count).WithCancellation(replaced.Token)) {
                await elements.Writer.WriteAsync(n, replaced.Token);
            }

            elements.Writer.Complete();
        });

        long sum = 0;
        await foreach (var n in elements.Reader.ReadAllAsync()) {
            sum = checked(sum + n);
        }

        return sum;
    }
}
