// Port of ip-address.sb, with IPAddress.
[Benchmark("library/ip-address")]
static class LibraryIpAddress {
    public static string Run() {
        checked {
            long characters = 0;
            ulong bits = 0;
            var bytes = new byte[16];
            for (var i = 0; i < 100000; i++) {
                var number = (ulong)i * 40503;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, (uint)(0x0A000000 | number & 0xFFFFFF));
                var v4Text = new System.Net.IPAddress(bytes.AsSpan(0, 4)).ToString();
                characters += v4Text.Length;
                System.Net.IPAddress.Parse(v4Text).TryWriteBytes(bytes, out _);
                bits ^= System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes);

                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes, 0x20010DB800000000 | number);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(8), i % 4 == 0 ? number & 0xFFFF : number << 32 | number + 1);
                var v6Text = new System.Net.IPAddress(bytes).ToString();
                characters += v6Text.Length;
                System.Net.IPAddress.Parse(v6Text).TryWriteBytes(bytes, out _);
                bits ^= System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(8));
            }

            return $"{characters} {bits}";
        }
    }
}
