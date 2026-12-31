using System.Buffers.Binary;
using System.IO.Compression;

// An RGBA image of 1024 by 768 written as a PNG. .NET's own library has no PNG
// encoder off Windows (System.Drawing is Windows-only), so this is the encoder
// written on what it has: each row filtered in the five ways, a loop for each
// filter, the one whose bytes sum least kept, then ZLibStream for the data and
// System.IO.Hashing's CRC-32 for the chunks.
[Benchmark("library/png-encode", 1)]
[Benchmark("library/png-encode", 6)]
static class LibraryPngEncode {
    const int Width = 1024;
    const int Height = 768;

    public static Func<string> Setup(int level) {
        var pixels = Sample();
        return () => Encode(pixels, level).Length < pixels.Length ? $"{Width * Height}" : "nothing";
    }

    static byte[] Sample() {
        var pixels = new byte[Width * Height * 4];
        uint state = 7;
        for (var y = 0; y < Height; y++) {
            for (var x = 0; x < Width; x++) {
                state = unchecked(state * 1103515245 + 12345);
                var n = (int)((state >> 16) & 15);
                var at = (y * Width + x) * 4;
                pixels[at] = (byte)((x / 5 + n) & 255);
                pixels[at + 1] = (byte)((y / 4 + n) & 255);
                pixels[at + 2] = (byte)(((x + y) & 127) + n);
                pixels[at + 3] = (byte)(255 - (x & 63));
            }
        }

        return pixels;
    }

    static byte Paeth(byte a, byte b, byte c) {
        var pa = Math.Abs(b - c);
        var pb = Math.Abs(a - c);
        var pc = Math.Abs(a + b - c - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    /// <summary>The row filtered, and the sum of its bytes read as signed.</summary>
    static long Filter(int filter, ReadOnlySpan<byte> row, ReadOnlySpan<byte> left, ReadOnlySpan<byte> above, ReadOnlySpan<byte> corner, Span<byte> trial) {
        unchecked {
            switch (filter) {
                case 0:
                    row.CopyTo(trial);
                    break;
                case 1:
                    for (var i = 0; i < row.Length; i++) trial[i] = (byte)(row[i] - left[i]);
                    break;
                case 2:
                    for (var i = 0; i < row.Length; i++) trial[i] = (byte)(row[i] - above[i]);
                    break;
                case 3:
                    for (var i = 0; i < row.Length; i++) trial[i] = (byte)(row[i] - ((left[i] + above[i]) >> 1));
                    break;
                default:
                    for (var i = 0; i < row.Length; i++) trial[i] = (byte)(row[i] - Paeth(left[i], above[i], corner[i]));
                    break;
            }
        }

        long score = 0;
        foreach (var value in trial) {
            score += value < 128 ? value : 256 - value;
        }

        return score;
    }

    static byte[] Encode(byte[] pixels, int level) {
        var rowBytes = Width * 4;
        var raw = new byte[(rowBytes + 1) * Height];
        // The rows with a pixel of zeros before them.
        var previous = new byte[rowBytes + 4];
        var current = new byte[rowBytes + 4];
        var trial = new byte[rowBytes];
        var best = new byte[rowBytes];
        for (var y = 0; y < Height; y++) {
            pixels.AsSpan(y * rowBytes, rowBytes).CopyTo(current.AsSpan(4));
            var bestScore = long.MaxValue;
            byte bestFilter = 0;
            for (byte filter = 0; filter < 5; filter++) {
                var score = Filter(filter, current.AsSpan(4), current.AsSpan(0, rowBytes), previous.AsSpan(4), previous.AsSpan(0, rowBytes), trial);
                if (score < bestScore) {
                    bestScore = score;
                    bestFilter = filter;
                    (best, trial) = (trial, best);
                }
            }

            raw[y * (rowBytes + 1)] = bestFilter;
            best.CopyTo(raw, y * (rowBytes + 1) + 1);
            (previous, current) = (current, previous);
        }

        var packed = new MemoryStream();
        using (var deflater = new ZLibStream(packed, new ZLibCompressionOptions { CompressionLevel = level }, true)) {
            deflater.Write(raw);
        }

        var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, Width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), Height);
        header[8] = 8;
        header[9] = 6;
        Chunk(output, "IHDR"u8, header);
        Chunk(output, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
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
