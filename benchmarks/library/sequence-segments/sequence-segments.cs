using System.Buffers;

// Port of sequence-segments.sb.
[Benchmark("library/sequence-segments", 16)]
[Benchmark("library/sequence-segments", 4096)]
static class LibrarySequenceSegments {
    sealed class Segment : ReadOnlySequenceSegment<byte> {
        public Segment(byte[] bytes, Segment? previous) {
            Memory = bytes;
            if (previous != null) {
                RunningIndex = previous.RunningIndex + previous.Memory.Length;
                previous.Next = this;
            }
        }
    }

    public static Func<string> Setup(int size) {
        Segment? first = null;
        Segment? last = null;
        var next = 0;
        while (next < 1 << 17) {
            var bytes = new byte[size];
            for (var i = 0; i < size; i++) {
                bytes[i] = Byte(next);
                next++;
            }

            last = new Segment(bytes, last);
            first ??= last;
        }

        var sequence = new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
        return () => Run(sequence);
    }

    static byte Byte(int at) {
        if (at % 64 == 63) {
            return 10;
        }

        var low = unchecked((byte)(at * 31)) & 0x7F;
        var value = low == 10 ? 11 : low;
        return (byte)(at % 5 == 0 && at % 64 != 62 ? value | 0x80 : value);
    }

    static string Run(ReadOnlySequence<byte> bytes) {
        ulong total = 0;
        for (var round = 0; round < 10; round++) {
            var lines = new SequenceReader<byte>(bytes);
            while (lines.TryReadTo(out ReadOnlySequence<byte> line, 10)) {
                total = unchecked(total + (ulong)line.Length);
            }

            var integers = new SequenceReader<byte>(bytes);
            while (!integers.End) {
                total = unchecked(total + ReadVarUInt(ref integers));
            }

            total = unchecked(total + (bytes.PositionOf((byte)255) == null ? 1UL : 0));
            total = unchecked(total + (ulong)bytes.ToArray().Length);
        }

        return $"{total}";
    }

    static ulong ReadVarUInt(ref SequenceReader<byte> reader) {
        ulong result = 0;
        for (var shift = 0; reader.TryRead(out var next); shift += 7) {
            result |= (ulong)(next & 0x7F) << shift;
            if (next < 0x80) {
                return result;
            }
        }

        throw new InvalidOperationException("an integer cut short");
    }
}
