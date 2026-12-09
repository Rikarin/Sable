using System.Buffers;

// Port of sequence-reader.sb.
[Benchmark("library/sequence-reader")]
static class LibrarySequenceReader {
    sealed class Segment : ReadOnlySequenceSegment<byte> {
        public Segment(byte[] bytes, Segment? previous) {
            Memory = bytes;
            if (previous != null) {
                RunningIndex = previous.RunningIndex + previous.Memory.Length;
                previous.Next = this;
            }
        }
    }

    public static Func<string> Setup() {
        checked {
            Segment? first = null;
            Segment? last = null;
            var left = 1 << 20;
            var next = 0;
            while (left > 0) {
                var size = Math.Min(left, 4093);
                var bytes = new byte[size];
                for (var i = 0; i < size; i++) {
                    bytes[i] = unchecked((byte)(next * 31));
                    next++;
                }

                last = new Segment(bytes, last);
                first ??= last;
                left -= size;
            }

            var sequence = new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
            return () => Run(sequence);
        }
    }

    static string Run(ReadOnlySequence<byte> sequence) {
        var reader = new SequenceReader<byte>(sequence);
        uint total = 0;
        while (reader.Remaining >= 4) {
            reader.TryReadBigEndian(out int value);
            total = unchecked(total + (uint)value);
        }

        return $"{total}";
    }
}
