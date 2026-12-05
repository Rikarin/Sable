using System.Runtime.InteropServices;

// Port of archetype-iterate.sb: .NET has no entity component system, so
// Vixen's chunks (Vixen.Ecs.Chunk) as they are: 16 KB of bytes a chunk, the
// entity column first and then one column a component, each aligned, and
// the system's loop over spans cast from the bytes, bounded by the span
// (Vixen's IterateChunksBySpan).
[Benchmark("library/archetype-iterate", 10_000)]
[Benchmark("library/archetype-iterate", 1_000_000)]
static class LibraryArchetypeIterate {
    struct Position {
        public float X, Y, Z;
    }

    struct Velocity {
        public float X, Y, Z;
    }

    struct Health {
        public int Value;
    }

    sealed class Chunk {
        public readonly byte[] Buffer;
        public int Count;

        public Chunk(int bytes) => Buffer = GC.AllocateUninitializedArray<byte>(bytes);
    }

    const int Budget = 16 * 1024;
    static readonly int[] Sizes = [8, 12, 12, 4];
    static readonly int[] Alignments = [8, 4, 4, 4];

    public static Func<string> Setup(int count) {
        checked {
            var stride = 0;
            var slack = 0;
            for (var c = 0; c < Sizes.Length; c++) {
                stride += Sizes[c];
                slack += Alignments[c] - 1;
            }

            var capacity = Math.Max(1, (Budget - slack) / stride);
            var offsets = new int[Sizes.Length];
            var offset = 0;
            for (var c = 0; c < Sizes.Length; c++) {
                offset = (offset + Alignments[c] - 1) & ~(Alignments[c] - 1);
                offsets[c] = offset;
                offset += Sizes[c] * capacity;
            }

            var chunks = new List<Chunk>();
            for (var i = 0; i < count; i++) {
                if (chunks.Count == 0 || chunks[^1].Count == capacity) {
                    chunks.Add(new Chunk(offset));
                }

                var chunk = chunks[^1];
                var row = chunk.Count++;
                var buffer = chunk.Buffer.AsSpan();
                MemoryMarshal.Cast<byte, ulong>(buffer[offsets[0]..])[row] = (ulong)i;
                MemoryMarshal.Cast<byte, Position>(buffer[offsets[1]..])[row] = new Position { X = 0, Y = 0, Z = 0 };
                MemoryMarshal.Cast<byte, Velocity>(buffer[offsets[2]..])[row] = new Velocity { X = 1, Y = 0, Z = 0 };
                MemoryMarshal.Cast<byte, Health>(buffer[offsets[3]..])[row] = new Health { Value = i % 100 };
            }

            return () => Run(chunks, offsets);
        }
    }

    static string Run(List<Chunk> chunks, int[] offsets) {
        checked {
            for (var round = 0; round < 32; round++) {
                foreach (var chunk in chunks) {
                    var positions = MemoryMarshal.Cast<byte, Position>(chunk.Buffer.AsSpan(offsets[1], chunk.Count * 12));
                    var velocities = MemoryMarshal.Cast<byte, Velocity>(chunk.Buffer.AsSpan(offsets[2], chunk.Count * 12))[..positions.Length];
                    for (var index = 0; index < positions.Length; index++) {
                        positions[index].X = positions[index].X * 0.5f + velocities[index].X;
                    }
                }
            }

            var total = 0.0;
            foreach (var chunk in chunks) {
                foreach (var p in MemoryMarshal.Cast<byte, Position>(chunk.Buffer.AsSpan(offsets[1], chunk.Count * 12))) {
                    total += p.X;
                }
            }

            return $"{(long)total}";
        }
    }
}
