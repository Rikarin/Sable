using System.Buffers.Binary;
using System.IO.Compression;

// An RGBA PNG of 1024 by 768 decoded four times. .NET's own library has no
// PNG decoder off Windows (System.Drawing is Windows-only), so this is the
// decoder written on what it has: ZLibStream for the data, System.IO.Hashing's
// CRC-32 for the chunks, and the filters undone as Sable's are. The file is
// encoded the same way, by ZLibStream.
[Benchmark("library/png-decode")]
static class LibraryPngDecode {
    const int Width = 1024;
    const int Height = 768;

    public static Func<string> Setup() {
        var bytes = Encode(Sample());
        return () => Run(bytes);
    }

    static string Run(byte[] bytes) {
        long check = 0;
        for (var round = 0; round < 4; round++) {
            var pixels = Decode(bytes, out _, out _);
            for (var i = 0; i < pixels.Length / 4; i += 97) {
                check += pixels[i * 4] + pixels[i * 4 + 1] + pixels[i * 4 + 2] + pixels[i * 4 + 3];
            }
        }

        return $"{check}";
    }

    static byte[] Sample() {
        var pixels = new byte[Width * Height * 4];
        uint state = 1;
        for (var y = 0; y < Height; y++) {
            for (var x = 0; x < Width; x++) {
                state = unchecked(state * 1103515245 + 12345);
                var noise = (byte)(state >> 24);
                var at = (y * Width + x) * 4;
                (byte r, byte g, byte b, byte a) p = (y % 4) switch {
                    0 => ((byte)(x & 0xFF), (byte)(y & 0xFF), 40, 255),
                    1 => (noise, (byte)(noise / 2), (byte)(255 - noise), (byte)(noise | 0x80)),
                    2 => ((byte)(x / 8 & 0xFF), unchecked((byte)((x / 8 & 0xFF) + 3)), 7, 255),
                    _ => (0, 0, 0, 255),
                };
                pixels[at] = p.r;
                pixels[at + 1] = p.g;
                pixels[at + 2] = p.b;
                pixels[at + 3] = p.a;
            }
        }

        return pixels;
    }

    static byte[] Decode(byte[] bytes, out int width, out int height) {
        var at = 8;
        width = 0;
        height = 0;
        var compressed = new MemoryStream();
        while (true) {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
            var kind = bytes.AsSpan(at + 4, 4);
            var data = bytes.AsSpan(at + 8, length);
            if (System.IO.Hashing.Crc32.HashToUInt32(bytes.AsSpan(at + 4, length + 4)) != BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 8 + length))) {
                throw new InvalidDataException("CRC");
            }

            at += 12 + length;
            if (kind.SequenceEqual("IHDR"u8)) {
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(data);
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
            } else if (kind.SequenceEqual("IDAT"u8)) {
                compressed.Write(data);
            } else if (kind.SequenceEqual("IEND"u8)) {
                break;
            }
        }

        var rowBytes = width * 4;
        var raw = new byte[(rowBytes + 1) * height];
        compressed.Position = 0;
        using (var inflater = new ZLibStream(compressed, CompressionMode.Decompress)) {
            inflater.ReadExactly(raw);
        }

        var pixels = new byte[rowBytes * height];
        var previous = new byte[rowBytes];
        var current = new byte[rowBytes];
        for (var y = 0; y < height; y++) {
            var filter = raw[y * (rowBytes + 1)];
            raw.AsSpan(y * (rowBytes + 1) + 1, rowBytes).CopyTo(current);
            Unfilter(filter, current, previous);
            current.CopyTo(pixels.AsSpan(y * rowBytes));
            (previous, current) = (current, previous);
        }

        return pixels;
    }

    static byte Paeth(byte a, byte b, byte c) {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    static void Unfilter(byte filter, byte[] row, byte[] above) {
        switch (filter) {
            case 0:
                break;
            case 1:
                for (var i = 4; i < row.Length; i++) row[i] += row[i - 4];
                break;
            case 2:
                for (var i = 0; i < row.Length; i++) row[i] += above[i];
                break;
            case 3:
                for (var i = 0; i < row.Length; i++) row[i] += (byte)(((i >= 4 ? row[i - 4] : 0) + above[i]) >> 1);
                break;
            case 4:
                for (var i = 0; i < row.Length; i++) row[i] += Paeth(i >= 4 ? row[i - 4] : (byte)0, above[i], i >= 4 ? above[i - 4] : (byte)0);
                break;
            default:
                throw new InvalidDataException("filter");
        }
    }

    static byte[] Encode(byte[] pixels) {
        var rowBytes = Width * 4;
        var raw = new MemoryStream();
        var previous = new byte[rowBytes];
        var trial = new byte[rowBytes];
        var best = new byte[rowBytes];
        for (var y = 0; y < Height; y++) {
            var row = pixels.AsSpan(y * rowBytes, rowBytes);
            var bestScore = long.MaxValue;
            byte bestFilter = 0;
            for (byte filter = 0; filter < 5; filter++) {
                long score = 0;
                for (var i = 0; i < rowBytes; i++) {
                    var left = i >= 4 ? row[i - 4] : (byte)0;
                    var corner = i >= 4 ? previous[i - 4] : (byte)0;
                    var value = unchecked((byte)(filter switch {
                        0 => row[i],
                        1 => row[i] - left,
                        2 => row[i] - previous[i],
                        3 => row[i] - ((left + previous[i]) >> 1),
                        _ => row[i] - Paeth(left, previous[i], corner),
                    }));
                    trial[i] = value;
                    score += value < 128 ? value : 256 - value;
                }

                if (score < bestScore) {
                    bestScore = score;
                    bestFilter = filter;
                    (best, trial) = (trial, best);
                }
            }

            raw.WriteByte(bestFilter);
            raw.Write(best);
            row.CopyTo(previous);
        }

        var packed = new MemoryStream();
        using (var deflater = new ZLibStream(packed, CompressionLevel.Optimal, true)) {
            raw.Position = 0;
            raw.CopyTo(deflater);
        }

        var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, Width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), Height);
        header[8] = 8;
        header[9] = 6;
        Chunk(output, "IHDR"u8, header);
        Chunk(output, "IDAT"u8, packed.ToArray());
        Chunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    static void Chunk(MemoryStream output, ReadOnlySpan<byte> kind, ReadOnlySpan<byte> data) {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
        output.Write(word);
        var crc = new System.IO.Hashing.Crc32();
        crc.Append(kind);
        crc.Append(data);
        output.Write(kind);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, crc.GetCurrentHashAsUInt32());
        output.Write(word);
    }
}
