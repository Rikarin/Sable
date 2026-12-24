// Port of local-executor.sb: async methods on a SynchronizationContext of the
// loop's own, whose posted continuations the loop runs. The wait for a frame is
// an awaiter that keeps the continuation, as a game engine's is, so that it
// allocates nothing and needs no TaskCompletionSource.
[Benchmark("library/local-executor")]
static class LibraryLocalExecutor {
    sealed class World {
        public long Moved, Landed;
    }

    sealed class LoopContext : SynchronizationContext {
        readonly object gate = new();
        readonly Queue<(SendOrPostCallback Run, object? State)> ready = new();

        public override void Post(SendOrPostCallback run, object? state) {
            lock (gate) {
                ready.Enqueue((run, state));
            }
        }

        public void RunReady() {
            while (true) {
                (SendOrPostCallback Run, object? State) next;
                lock (gate) {
                    if (!ready.TryDequeue(out next)) {
                        return;
                    }
                }

                next.Run(next.State);
            }
        }
    }

    // Woken, those waiting are posted to the context they waited in.
    sealed class Frames {
        List<(Action Continue, SynchronizationContext Context)> waiting = new(), waking = new();
        static readonly SendOrPostCallback Invoke = state => ((Action)state!)();

        public readonly struct Awaiter(Frames frames) : System.Runtime.CompilerServices.ICriticalNotifyCompletion {
            public Awaiter GetAwaiter() => this;
            public bool IsCompleted => false;
            public void GetResult() { }
            public void OnCompleted(Action next) => UnsafeOnCompleted(next);
            public void UnsafeOnCompleted(Action next) => frames.waiting.Add((next, SynchronizationContext.Current!));
        }

        public Awaiter Next() => new(this);

        public void WakeAll() {
            (waiting, waking) = (waking, waiting);
            foreach (var (next, context) in waking) {
                context.Post(Invoke, next);
            }

            waking.Clear();
        }
    }

    static int unfinished;

    static async Task Move(Frames frames, World world, long i) {
        unfinished++;
        for (long frame = 0; frame < 1000; frame++) {
            await frames.Next();
            world.Moved = checked(world.Moved + (i ^ frame));
        }

        unfinished--;
    }

    static async Task Land(Frames frames, World world, long i, long frame) {
        unfinished++;
        await frames.Next();
        await frames.Next();
        world.Landed = checked(world.Landed + i + frame);
        unfinished--;
    }

    public static string Run() {
        var before = SynchronizationContext.Current;
        var context = new LoopContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try {
            unfinished = 0;
            var frames = new Frames();
            var world = new World();
            for (long i = 0; i < 1000; i++) {
                _ = Move(frames, world, i);
            }

            for (long frame = 0; frame < 1000; frame++) {
                for (long i = 0; i < 100; i++) {
                    _ = Land(frames, world, i, frame);
                }

                frames.WakeAll();
                context.RunReady();
            }

            frames.WakeAll();
            context.RunReady();
            return $"{world.Moved} {world.Landed} {unfinished}";
        } finally {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }
}
