using System.Buffers.Binary;

// An RGB TIFF of 1024 by 768, 8 bits a sample, in strips of 16 rows,
// LZW-compressed after the horizontal predictor, decoded four times to RGBA.
// .NET's own library has no TIFF decoder, so this is the decoder written as
// Sable's is: the IFD read, each strip's LZW decoded into the page's bytes
// (a code of the table a string the output has already, where it starts and
// its length), the predictor undone, and the samples made pixels. The file
// is encoded the same way as Sable's benchmark does, byte for byte.
[Benchmark("library/tiff-decode")]
static class LibraryTiffDecode {
    const int Width = 1024;
    const int Height = 768;
    const int RowsPerStrip = 16;

    public static Func<string> Setup() {
        var bytes = File();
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
        var bytes = new byte[Width * Height * 3];
        uint state = 1;
        var at = 0;
        for (var y = 0; y < Height; y++) {
            for (var x = 0; x < Width; x++) {
                state = unchecked(state * 1103515245 + 12345);
                var noise = (byte)(state >> 24);
                (byte r, byte g, byte b) p = (y % 4) switch {
                    0 => ((byte)(x & 0xFF), (byte)(y & 0xFF), 40),
                    1 => (noise, (byte)(noise / 2), (byte)(255 - noise)),
                    2 => ((byte)(x / 8 & 0xFF), unchecked((byte)((x / 8 & 0xFF) + 3)), 7),
                    _ => (0, 0, 0),
                };
                bytes[at++] = p.r;
                bytes[at++] = p.g;
                bytes[at++] = p.b;
            }
        }

        return bytes;
    }

    sealed class BitWriter {
        public readonly List<byte> Output = [];
        ulong bits;
        int held;

        public void Emit(int code, int width) {
            bits = bits << width | (uint)code;
            held += width;
            while (held >= 8) {
                held -= 8;
                Output.Add((byte)(bits >> held));
            }
        }

        public void Flush() {
            if (held > 0) {
                Output.Add((byte)(bits << (8 - held)));
            }
        }
    }

    static byte[] Lzw(byte[] data) {
        var w = new BitWriter();
        var table = new Dictionary<int, int>();
        var width = 9;
        var next = 258;
        w.Emit(256, width);
        int current = data[0];
        for (var i = 1; i < data.Length; i++) {
            int c = data[i];
            var key = current << 8 | c;
            if (table.TryGetValue(key, out var found)) {
                current = found;
                continue;
            }

            w.Emit(current, width);
            table[key] = next;
            next++;
            if (next >= 1 << width && width < 12) {
                width++;
            }

            if (next == 4093) {
                w.Emit(256, width);
                table = [];
                width = 9;
                next = 258;
            }

            current = c;
        }

        w.Emit(current, width);
        next++;
        if (next >= 1 << width && width < 12) {
            width++;
        }

        w.Emit(257, width);
        w.Flush();
        return [.. w.Output];
    }

    static byte[] File() {
        var samples = Sample();
        const int rowBytes = Width * 3;
        var output = new List<byte> { 0x49, 0x49, 42, 0, 0, 0, 0, 0 };
        var offsets = new List<int>();
        var counts = new List<int>();
        for (var y = 0; y < Height; y += RowsPerStrip) {
            var strip = samples.AsSpan(y * rowBytes, RowsPerStrip * rowBytes).ToArray();
            for (var r = 0; r < RowsPerStrip; r++) {
                for (var i = (r + 1) * rowBytes - 1; i >= r * rowBytes + 3; i--) {
                    strip[i] = unchecked((byte)(strip[i] - strip[i - 3]));
                }
            }

            var packed = Lzw(strip);
            offsets.Add(output.Count);
            counts.Add(packed.Length);
            output.AddRange(packed);
        }

        var ifd = output.Count;
        void U16(int v) { output.Add((byte)v); output.Add((byte)(v >> 8)); }
        void U32(int v) { U16(v & 0xFFFF); U16(v >> 16 & 0xFFFF); }
        output[4] = (byte)ifd;
        output[5] = (byte)(ifd >> 8);
        output[6] = (byte)(ifd >> 16);
        output[7] = (byte)(ifd >> 24);
        const int entries = 10;
        var outside = ifd + 2 + 12 * entries + 4;
        U16(entries);
        (int tag, int kind, int count, int value)[] tags = [
            (256, 4, 1, Width), (257, 4, 1, Height), (258, 3, 3, outside), (259, 3, 1, 5), (262, 3, 1, 2),
            (273, 4, offsets.Count, outside + 8), (277, 3, 1, 3), (278, 4, 1, RowsPerStrip),
            (279, 4, counts.Count, outside + 8 + 4 * offsets.Count), (317, 3, 1, 2),
        ];
        foreach (var (tag, kind, count, value) in tags) {
            U16(tag);
            U16(kind);
            U32(count);
            if (kind == 3 && count == 1) {
                U16(value);
                U16(0);
            } else {
                U32(value);
            }
        }

        U32(0);
        U16(8);
        U16(8);
        U16(8);
        U16(0);
        foreach (var o in offsets) {
            U32(o);
        }

        foreach (var c in counts) {
            U32(c);
        }

        return [.. output];
    }

    static int[] Values(byte[] b, int entry) {
        var kind = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(entry + 2));
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(entry + 4));
        var size = kind == 3 ? 2 : kind == 4 ? 4 : 1;
        var at = count * size <= 4 ? entry + 8 : (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(entry + 8));
        if (count > b.Length / size || at > b.Length - count * size) {
            throw new InvalidDataException("truncated");
        }

        var values = new int[count];
        for (var i = 0; i < count; i++) {
            values[i] = size switch {
                1 => b[at + i],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at + i * 2)),
                _ => (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at + i * 4)),
            };
        }

        return values;
    }

    static byte[] Decode(byte[] b, out int width, out int height) {
        if (b.Length < 8 || b[0] != 0x49 || b[1] != 0x49 || b[2] != 42) {
            throw new InvalidDataException("TIFF");
        }

        var ifd = (int)BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(ifd));
        width = 0;
        height = 0;
        var samples = 1;
        var rowsPerStrip = int.MaxValue;
        var compression = 1;
        var predictor = 1;
        int[] offsets = [];
        int[] counts = [];
        for (var i = 0; i < count; i++) {
            var entry = ifd + 2 + 12 * i;
            switch (BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(entry))) {
                case 256: width = Values(b, entry)[0]; break;
                case 257: height = Values(b, entry)[0]; break;
                case 259: compression = Values(b, entry)[0]; break;
                case 273: offsets = Values(b, entry); break;
                case 277: samples = Values(b, entry)[0]; break;
                case 278: rowsPerStrip = Values(b, entry)[0]; break;
                case 279: counts = Values(b, entry); break;
                case 317: predictor = Values(b, entry)[0]; break;
            }
        }

        if (compression != 5 || samples != 3) {
            throw new NotSupportedException("only LZW RGB");
        }

        var rowBytes = width * samples;
        var raw = new byte[rowBytes * height];
        var chunk = new byte[rowBytes * Math.Min(rowsPerStrip, height)];
        var starts = new uint[4096];
        var lengths = new uint[4096];
        for (var s = 0; s < offsets.Length; s++) {
            var y0 = s * rowsPerStrip;
            var rows = Math.Min(rowsPerStrip, height - y0);
            var expected = rows * rowBytes;
            var output = chunk.AsSpan(0, expected);
            LzwDecode(b.AsSpan(offsets[s], counts[s]), output, starts, lengths);
            if (predictor == 2) {
                for (var r = 0; r < rows; r++) {
                    var start = r * rowBytes;
                    for (var i = start + samples; i < start + rowBytes; i++) {
                        output[i] = unchecked((byte)(output[i] + output[i - samples]));
                    }
                }
            }

            output.CopyTo(raw.AsSpan(y0 * rowBytes));
        }

        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++) {
            for (var x = 0; x < width; x++) {
                var at = y * rowBytes + x * samples;
                var to = (y * width + x) * 4;
                pixels[to] = raw[at];
                pixels[to + 1] = raw[at + 1];
                pixels[to + 2] = raw[at + 2];
                pixels[to + 3] = 255;
            }
        }

        return pixels;
    }

    static void LzwDecode(ReadOnlySpan<byte> data, Span<byte> output, uint[] starts, uint[] lengths) {
        var count = output.Length;
        var width = 9;
        var next = 258;
        var previousStart = 0;
        var previousLength = 0;
        var made = 0;
        ulong bits = 0;
        var held = 0;
        var at = 0;
        while (made < count) {
            if (held < width) {
                // Four bytes at a time where there are four, else one.
                if (at + 4 <= data.Length) {
                    bits = bits << 32 | BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
                    at += 4;
                    held += 32;
                } else {
                    while (held < width) {
                        if (at >= data.Length) {
                            throw new InvalidDataException("truncated");
                        }

                        bits = bits << 8 | data[at++];
                        held += 8;
                    }
                }
            }

            var code = (int)((bits >> (held - width)) & ((1UL << width) - 1));
            held -= width;
            if (code == 256) {
                width = 9;
                next = 258;
                previousLength = 0;
                continue;
            }

            if (code == 257) {
                break;
            }

            var length = 1;
            if (code < 256) {
                output[made] = (byte)code;
            } else if (previousLength == 0) {
                throw new InvalidDataException("LZW code before any entry");
            } else if (code < next) {
                var source = (int)starts[code];
                length = (int)lengths[code];
                var n = Math.Min(length, count - made);
                for (var k = 0; k < n; k++) {
                    output[made + k] = output[source + k];
                }
            } else if (code == next && next < 4096) {
                length = previousLength + 1;
                var n = Math.Min(previousLength, count - made);
                for (var k = 0; k < n; k++) {
                    output[made + k] = output[previousStart + k];
                }

                if (made + previousLength < count) {
                    output[made + previousLength] = output[previousStart];
                }
            } else {
                throw new InvalidDataException("LZW code past those in use");
            }

            if (previousLength > 0 && next < 4096) {
                starts[next] = (uint)previousStart;
                lengths[next] = (uint)(previousLength + 1);
                next++;
            }

            if (next + 1 >= 1 << width && width < 12) {
                width++;
            }

            previousStart = made;
            previousLength = length;
            made = length < count - made ? made + length : count;
        }

        if (made < count) {
            throw new InvalidDataException("truncated");
        }
    }
}
