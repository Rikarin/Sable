using System.Collections.Concurrent;

// Port of atomic-array.sb: Interlocked on int[]'s elements. .NET has no
// Interlocked.Min or Max, so each compares and exchanges until it holds.
[Benchmark("library/atomic-array")]
static class LibraryAtomicArray {
    public static string Run() {
        const int cells = 1 << 20;
        var owner = new int[cells];
        Array.Fill(owner, int.MaxValue);
        var other = new int[cells];
        Array.Fill(other, -1);
        Parallel.ForEach(Partitioner.Create(0, 200_000), chunk => {
            for (var t = chunk.Item1; t < chunk.Item2; t++) {
                var first = (t * 7919) & (cells - 1);
                var end = Math.Min(first + 1 + t % 37, cells);
                for (var texel = first; texel < end; texel++) {
                    Min(ref owner[texel], t);
                    Max(ref other[texel], t);
                }
            }
        });

        long sum = 0;
        for (var i = 0; i < cells; i++) {
            var least = Volatile.Read(ref owner[i]);
            sum += (least == int.MaxValue ? 0 : least) + Volatile.Read(ref other[i]);
        }

        return sum.ToString();
    }

    static void Min(ref int cell, int value) {
        var seen = Volatile.Read(ref cell);
        while (value < seen) {
            var was = Interlocked.CompareExchange(ref cell, value, seen);
            if (was == seen) {
                return;
            }

            seen = was;
        }
    }

    static void Max(ref int cell, int value) {
        var seen = Volatile.Read(ref cell);
        while (value > seen) {
            var was = Interlocked.CompareExchange(ref cell, value, seen);
            if (was == seen) {
                return;
            }

            seen = was;
        }
    }
}
