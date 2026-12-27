using System.Buffers;
using System.Buffers.Binary;
using System.Text;

// Port of byte-buffer.sb.
[Benchmark("library/byte-buffer")]
static class LibraryByteBuffer {
    static void WriteVarUInt(ArrayBufferWriter<byte> buffer, ulong value) {
        var span = buffer.GetSpan(10);
        var used = 0;
        while (value >= 0x80) {
            span[used++] = (byte)(value & 0x7F | 0x80);
            value >>= 7;
        }

        span[used++] = (byte)value;
        buffer.Advance(used);
    }

    public static string Run() {
        checked {
            var names = new[] { "identifier", "naïve café", "x", "a longer piece of text, of ASCII alone" };
            var buffer = new ArrayBufferWriter<byte>();
            ulong total = 0;
            for (var round = 0; round < 10; round++) {
                buffer.ResetWrittenCount();
                for (var i = 0; i < 10_000; i++) {
                    var name = names[i & 3];
                    BinaryPrimitives.WriteUInt16BigEndian(buffer.GetSpan(2), (ushort)i);
                    buffer.Advance(2);
                    BinaryPrimitives.WriteUInt32BigEndian(buffer.GetSpan(4), (uint)(i * 7 + round));
                    buffer.Advance(4);
                    BinaryPrimitives.WriteUInt64BigEndian(buffer.GetSpan(8), (ulong)i * 1_000_003);
                    buffer.Advance(8);
                    WriteVarUInt(buffer, (ulong)(i * round));
                    buffer.GetSpan(1)[0] = (byte)Encoding.UTF8.GetByteCount(name);
                    buffer.Advance(1);
                    Encoding.UTF8.GetBytes(name, buffer);
                }

                var bytes = buffer.WrittenSpan;
                total += (ulong)bytes.Length;
                for (var at = 0; at + 8 <= bytes.Length; at += 64) {
                    total = (total + BinaryPrimitives.ReadUInt64BigEndian(bytes[at..]) % 1_000_000_007) % 1_000_000_007;
                }
            }

            return total.ToString();
        }
    }
}
