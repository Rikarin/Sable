using System.Diagnostics;
using Vixen.Ecs;

// Vixen's WorldBenchmarks.IterateChunksBySpan (Benchmarks/Vixen.Benchmarks.Ecs)
// over its own World, at the entity counts ecs.sb has: a pass's time, the
// median of 31 samples after as many passes of warm-up.
foreach (var count in new[] { 10_000, 1_000_000 }) {
    using var world = new World("benchmark");
    var moving = new QueryDescription().WithAll<Position, Velocity>();
    for (var index = 0; index < count; index++) {
        world.Create(new Position(), new Velocity { X = 1 }, new Health { Value = index });
    }

    void Pass() {
        foreach (var chunk in world.Chunks(moving)) {
            var positions = chunk.Values<Position>();
            var velocities = chunk.ReadValues<Velocity>()[..positions.Length];
            for (var index = 0; index < positions.Length; index++) {
                positions[index].X += velocities[index].X;
            }
        }
    }

    var passes = count >= 1_000_000 ? 50 : 5000;
    for (var i = 0; i < passes; i++) {
        Pass();
    }

    var times = new double[31];
    for (var r = 0; r < times.Length; r++) {
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < passes; i++) {
            Pass();
        }

        times[r] = watch.Elapsed.TotalNanoseconds / passes;
    }

    Array.Sort(times);
    Console.WriteLine($"{count}\t{times[15]:F0}");
}

public struct Position {
    public float X, Y, Z;
}

public struct Velocity {
    public float X, Y, Z;
}

public struct Health {
    public int Value;
}
