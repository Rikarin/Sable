using System.Buffers.Binary;

// A lossless WebP (VP8L) of 1024 by 768 decoded four times to RGBA. .NET's own
// library has no WebP decoder, so this is the decoder written as Sable's is:
// the RIFF read, the prefix codes built as libwebp builds them (a root table
// of 8 bits and tables after it), the pixels decoded with their backward
// references and colour cache, and the transforms undone. The file is encoded
// the same way as Sable's encoder does, byte for byte.
[Benchmark("library/webp-decode")]
static class LibraryWebpDecode {
    const int Width = 1024;
    const int Height = 768;

    public static Func<string> Setup() {
        var bytes = Encoder.Encode(Sample(), Width, Height);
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

    /// ARGB words, as VP8L keeps them.
    static uint[] Sample() {
        var argb = new uint[Width * Height];
        uint state = 1;
        for (var y = 0; y < Height; y++) {
            for (var x = 0; x < Width; x++) {
                state = unchecked(state * 1103515245 + 12345);
                var noise = (byte)(state >> 24);
                (byte r, byte g, byte b, byte a) p = (y % 4) switch {
                    0 => ((byte)(x & 0xFF), (byte)(y & 0xFF), 40, 255),
                    1 => (noise, (byte)(noise / 2), (byte)(255 - noise), (byte)(noise | 0x80)),
                    2 => ((byte)(x / 8 & 0xFF), unchecked((byte)((x / 8 & 0xFF) + 3)), 7, 255),
                    _ => (0, 0, 0, 255),
                };
                argb[y * Width + x] = (uint)p.a << 24 | (uint)p.r << 16 | (uint)p.g << 8 | p.b;
            }
        }

        return argb;
    }

    static byte[] Decode(byte[] bytes, out int width, out int height) {
        if (bytes.Length < 20 || BinaryPrimitives.ReadUInt32BigEndian(bytes) != 0x52494646 || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)) != 0x57454250) {
            throw new InvalidDataException("RIFF");
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(12)) != 0x5650384C) {
            throw new InvalidDataException("VP8L");
        }

        var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16));
        var decoder = new Vp8lDecoder(bytes.AsSpan(20, size).ToArray());
        var argb = decoder.Decode(out width, out height);
        var pixels = new byte[argb.Length * 4];
        for (var i = 0; i < argb.Length; i++) {
            var p = argb[i];
            pixels[i * 4] = (byte)(p >> 16);
            pixels[i * 4 + 1] = (byte)(p >> 8);
            pixels[i * 4 + 2] = (byte)p;
            pixels[i * 4 + 3] = (byte)(p >> 24);
        }

        return pixels;
    }

    static readonly int[] CodeLengthOrder = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];

    static readonly byte[] DistanceMap = [
        0x18, 0x07, 0x17, 0x19, 0x28, 0x06, 0x27, 0x29, 0x16, 0x1A,
        0x26, 0x2A, 0x38, 0x05, 0x37, 0x39, 0x15, 0x1B, 0x36, 0x3A,
        0x25, 0x2B, 0x48, 0x04, 0x47, 0x49, 0x14, 0x1C, 0x35, 0x3B,
        0x46, 0x4A, 0x24, 0x2C, 0x58, 0x45, 0x4B, 0x34, 0x3C, 0x03,
        0x57, 0x59, 0x13, 0x1D, 0x56, 0x5A, 0x23, 0x2D, 0x44, 0x4C,
        0x55, 0x5B, 0x33, 0x3D, 0x68, 0x02, 0x67, 0x69, 0x12, 0x1E,
        0x66, 0x6A, 0x22, 0x2E, 0x54, 0x5C, 0x43, 0x4D, 0x65, 0x6B,
        0x32, 0x3E, 0x78, 0x01, 0x77, 0x79, 0x53, 0x5D, 0x11, 0x1F,
        0x64, 0x6C, 0x42, 0x4E, 0x76, 0x7A, 0x21, 0x2F, 0x75, 0x7B,
        0x31, 0x3F, 0x63, 0x6D, 0x52, 0x5E, 0x00, 0x74, 0x7C, 0x41,
        0x4F, 0x10, 0x20, 0x62, 0x6E, 0x30, 0x73, 0x7D, 0x51, 0x5F,
        0x40, 0x72, 0x7E, 0x61, 0x6F, 0x50, 0x71, 0x7F, 0x60, 0x70,
    ];

    static uint AddPixels(uint a, uint b) {
        var ag = (a & 0xFF00FF00) + (b & 0xFF00FF00);
        var rb = (a & 0x00FF00FF) + (b & 0x00FF00FF);
        return (ag & 0xFF00FF00) | (rb & 0x00FF00FF);
    }

    static uint SubtractPixels(uint a, uint b) {
        var ag = ((a | 0x00FF00FF) - (b & 0xFF00FF00)) & 0xFF00FF00;
        var rb = ((a | 0xFF00FF00) - (b & 0x00FF00FF)) & 0x00FF00FF;
        return ag | rb;
    }

    static uint Average2(uint a, uint b) => (((a ^ b) & 0xFEFEFEFE) >> 1) + (a & b);

    static int Channel(uint p, int shift) => (int)(p >> shift & 0xFF);

    static uint Clamp255(int v) => (uint)(v < 0 ? 0 : v > 255 ? 255 : v);

    static uint Select(uint l, uint t, uint tl) {
        var toLeft = 0;
        var toTop = 0;
        for (var shift = 0; shift < 32; shift += 8) {
            toLeft += Math.Abs(Channel(t, shift) - Channel(tl, shift));
            toTop += Math.Abs(Channel(l, shift) - Channel(tl, shift));
        }

        return toLeft < toTop ? l : t;
    }

    static uint ClampAddSubtractFull(uint a, uint b, uint c) {
        uint result = 0;
        for (var shift = 0; shift < 32; shift += 8) {
            result |= Clamp255(Channel(a, shift) + Channel(b, shift) - Channel(c, shift)) << shift;
        }

        return result;
    }

    static uint ClampAddSubtractHalf(uint a, uint b) {
        uint result = 0;
        for (var shift = 0; shift < 32; shift += 8) {
            var x = Channel(a, shift);
            result |= Clamp255(x + (x - Channel(b, shift)) / 2) << shift;
        }

        return result;
    }

    static uint Predict(int mode, uint[] p, int at, int width) {
        var l = p[at - 1];
        var t = p[at - width];
        return mode switch {
            1 => l,
            2 => t,
            3 => p[at - width + 1],
            4 => p[at - width - 1],
            5 => Average2(Average2(l, p[at - width + 1]), t),
            6 => Average2(l, p[at - width - 1]),
            7 => Average2(l, t),
            8 => Average2(p[at - width - 1], t),
            9 => Average2(t, p[at - width + 1]),
            10 => Average2(Average2(l, p[at - width - 1]), Average2(t, p[at - width + 1])),
            11 => Select(l, t, p[at - width - 1]),
            12 => ClampAddSubtractFull(l, t, p[at - width - 1]),
            13 => ClampAddSubtractHalf(Average2(l, t), p[at - width - 1]),
            _ => 0xFF000000,
        };
    }

    struct Bits {
        public byte[] Data;
        public int At;
        public ulong Value;
        public int Held;
        public int Invented;

        public void Fill() {
            if (At + 8 <= Data.Length) {
                Value |= BinaryPrimitives.ReadUInt64LittleEndian(Data.AsSpan(At)) << Held;
                var taken = (63 - Held) >> 3;
                At += taken;
                Held += taken << 3;
                return;
            }

            while (Held <= 56) {
                if (At < Data.Length) {
                    Value |= (ulong)Data[At] << Held;
                    At++;
                } else {
                    Invented += 8;
                }

                Held += 8;
            }
        }

        public int Read(int n) {
            if (Held < n) {
                Fill();
            }

            var v = (int)(Value & ((1UL << n) - 1));
            Value >>= n;
            Held -= n;
            return v;
        }

        public int Symbol(uint[] table, int start) {
            if (Held < 32) {
                Fill();
            }

            var low = (int)(Value & 0xFF);
            var entry = table[start + low];
            var n = (int)(entry & 0xFF);
            if (n > 8) {
                Value >>= 8;
                Held -= 8;
                var mask = (1UL << (n - 8)) - 1;
                entry = table[start + low + (int)(entry >> 16) + (int)(Value & mask)];
                n = (int)(entry & 0xFF);
            }

            Value >>= n;
            Held -= n;
            return (int)(entry >> 16);
        }

        public readonly bool Overrun => Invented > Held;
    }

    static int PrefixValue(int symbol, ref Bits bits) {
        if (symbol < 4) {
            return symbol + 1;
        }

        var extra = (symbol - 2) >> 1;
        var offset = (2 + (symbol & 1)) << extra;
        return offset + bits.Read(extra) + 1;
    }

    static int PlaneDistance(int code, int width) {
        if (code > 120) {
            return code - 120;
        }

        int packed = DistanceMap[code - 1];
        var d = (packed >> 4) * width + (8 - (packed & 0xF));
        return d >= 1 ? d : 1;
    }

    static int NextKey(int key, int len) {
        var step = 1 << (len - 1);
        while ((key & step) != 0) {
            step >>= 1;
        }

        return step != 0 ? (key & (step - 1)) + step : key;
    }

    static int NextTableBits(int[] count, int len, int rootBits) {
        var n = len;
        var left = 1 << (n - rootBits);
        while (n < 15) {
            left -= count[n];
            if (left <= 0) {
                break;
            }

            n++;
            left <<= 1;
        }

        return n - rootBits;
    }

    static bool BuildPrefixCode(ReadOnlySpan<int> lengths, List<uint> table, int[] sorted) {
        const int rootBits = 8;
        var count = new int[16];
        foreach (var len in lengths) {
            count[len]++;
        }

        if (count[0] == lengths.Length) {
            return false;
        }

        var offset = new int[16];
        for (var len = 1; len < 15; len++) {
            if (count[len] > 1 << len) {
                return false;
            }

            offset[len + 1] = offset[len] + count[len];
        }

        var symbols = 0;
        for (var symbol = 0; symbol < lengths.Length; symbol++) {
            if (lengths[symbol] > 0) {
                sorted[offset[lengths[symbol]]++] = symbol;
                symbols++;
            }
        }

        var b = table.Count;
        const int rootSize = 1 << rootBits;
        for (var i = 0; i < rootSize; i++) {
            table.Add(0);
        }

        if (symbols == 1) {
            for (var i = 0; i < rootSize; i++) {
                table[b + i] = (uint)sorted[0] << 16;
            }

            return true;
        }

        var key = 0;
        var s = 0;
        var nodes = 1;
        var available = 1;
        for (var len = 1; len <= rootBits; len++) {
            var step = 1 << len;
            available <<= 1;
            nodes += available;
            available -= count[len];
            if (available < 0) {
                return false;
            }

            for (; count[len] > 0; count[len]--) {
                var entry = (uint)sorted[s++] << 16 | (uint)len;
                for (var at = rootSize - step; at >= 0; at -= step) {
                    table[b + key + at] = entry;
                }

                key = NextKey(key, len);
            }
        }

        var tableStart = b;
        var tableSize = rootSize;
        var low = -1;
        const int mask = rootSize - 1;
        for (var len = rootBits + 1; len <= 15; len++) {
            var step = 1 << (len - rootBits);
            available <<= 1;
            nodes += available;
            available -= count[len];
            if (available < 0) {
                return false;
            }

            for (; count[len] > 0; count[len]--) {
                if ((key & mask) != low) {
                    tableStart += tableSize;
                    var bits = NextTableBits(count, len, rootBits);
                    tableSize = 1 << bits;
                    for (var i = 0; i < tableSize; i++) {
                        table.Add(0);
                    }

                    low = key & mask;
                    table[b + low] = (uint)(tableStart - b - low) << 16 | (uint)(bits + rootBits);
                }

                var entry = (uint)sorted[s++] << 16 | (uint)(len - rootBits);
                for (var at = tableSize - step; at >= 0; at -= step) {
                    table[tableStart + (key >> rootBits) + at] = entry;
                }

                key = NextKey(key, len);
            }
        }

        return nodes == 2 * symbols - 1;
    }

    sealed class Vp8lDecoder(byte[] data) {
        Bits bits = new() { Data = data };
        readonly List<uint> tables = [];
        uint[] table = [];
        readonly int[] lengths = new int[2328];
        readonly int[] sorted = new int[2328];

        public uint[] Decode(out int width, out int height) {
            if (bits.Read(8) != 0x2F) {
                throw new InvalidDataException("signature");
            }

            width = bits.Read(14) + 1;
            height = bits.Read(14) + 1;
            bits.Read(1);
            if (bits.Read(3) != 0) {
                throw new InvalidDataException("version");
            }

            var transforms = new List<(int Kind, int Bits, int Width, uint[] Data)>();
            var xsize = width;
            while (bits.Read(1) == 1) {
                var kind = bits.Read(2);
                var transformBits = 0;
                uint[] transformData = [];
                var transformWidth = xsize;
                if (kind == 0 || kind == 1) {
                    transformBits = bits.Read(3) + 2;
                    var blocks = (xsize + (1 << transformBits) - 1) >> transformBits;
                    var rows = (height + (1 << transformBits) - 1) >> transformBits;
                    transformData = DecodeImage(blocks, rows, false);
                } else if (kind == 3) {
                    var size = bits.Read(8) + 1;
                    transformBits = size > 16 ? 0 : size > 4 ? 1 : size > 2 ? 2 : 3;
                    var palette = DecodeImage(size, 1, false);
                    for (var i = 1; i < size; i++) {
                        palette[i] = AddPixels(palette[i], palette[i - 1]);
                    }

                    Array.Resize(ref palette, 256);
                    transformData = palette;
                    xsize = (xsize + (1 << transformBits) - 1) >> transformBits;
                }

                transforms.Add((kind, transformBits, transformWidth, transformData));
            }

            var pixels = DecodeImage(xsize, height, true);
            for (var i = transforms.Count - 1; i >= 0; i--) {
                var t = transforms[i];
                switch (t.Kind) {
                    case 0:
                        InversePredict(pixels, t.Width, height, t.Bits, t.Data);
                        break;
                    case 1:
                        InverseColour(pixels, t.Width, height, t.Bits, t.Data);
                        break;
                    case 2:
                        AddGreen(pixels);
                        break;
                    default:
                        pixels = Unbundle(pixels, t.Width, height, t.Bits, t.Data);
                        break;
                }
            }

            return pixels;
        }

        uint[] DecodeImage(int xsize, int ysize, bool main) {
            var cacheBits = 0;
            if (bits.Read(1) == 1) {
                cacheBits = bits.Read(4);
                if (cacheBits < 1 || cacheBits > 11) {
                    throw new InvalidDataException("cache");
                }
            }

            var metaBits = 0;
            uint[] meta = [];
            var metaWidth = 0;
            var groupCount = 1;
            if (main && bits.Read(1) == 1) {
                metaBits = bits.Read(3) + 2;
                metaWidth = (xsize + (1 << metaBits) - 1) >> metaBits;
                var metaHeight = (ysize + (1 << metaBits) - 1) >> metaBits;
                meta = DecodeImage(metaWidth, metaHeight, false);
                var most = 0;
                for (var k = 0; k < meta.Length; k++) {
                    var g = (int)(meta[k] >> 8 & 0xFFFF);
                    meta[k] = (uint)g;
                    most = Math.Max(most, g);
                }

                groupCount = most + 1;
            }

            var used = new bool[groupCount];
            if (meta.Length == 0) {
                used[0] = true;
            }

            foreach (var g in meta) {
                used[g] = true;
            }

            int[] alphabets = [256 + 24 + (cacheBits > 0 ? 1 << cacheBits : 0), 256, 256, 256, 40];
            var mark = tables.Count;
            var groups = new int[5 * groupCount];
            for (var g = 0; g < groupCount; g++) {
                var before = tables.Count;
                for (var c = 0; c < 5; c++) {
                    groups[5 * g + c] = ReadCode(alphabets[c]);
                }

                if (!used[g]) {
                    tables.RemoveRange(before, tables.Count - before);
                }
            }

            var pixels = new uint[xsize * ysize];
            table = tables.ToArray();
            DecodePixels(pixels, xsize, cacheBits, metaBits, metaWidth, meta, groups);
            tables.RemoveRange(mark, tables.Count - mark);
            return pixels;
        }

        int ReadCode(int alphabet) {
            Array.Clear(lengths, 0, alphabet);
            if (bits.Read(1) == 1) {
                var count = bits.Read(1) + 1;
                var first = bits.Read(bits.Read(1) == 1 ? 8 : 1);
                if (first >= alphabet) {
                    throw new InvalidDataException("symbol");
                }

                lengths[first] = 1;
                if (count == 2) {
                    var second = bits.Read(8);
                    if (second >= alphabet) {
                        throw new InvalidDataException("symbol");
                    }

                    lengths[second] = 1;
                }
            } else {
                var codeLengths = new int[19];
                var n = bits.Read(4) + 4;
                for (var i = 0; i < n; i++) {
                    codeLengths[CodeLengthOrder[i]] = bits.Read(3);
                }

                var start = tables.Count;
                if (!BuildPrefixCode(codeLengths, tables, sorted)) {
                    throw new InvalidDataException("code lengths' code");
                }

                var lengthTable = tables.ToArray();
                var left = alphabet;
                if (bits.Read(1) == 1) {
                    var width = 2 + 2 * bits.Read(3);
                    left = 2 + bits.Read(width);
                    if (left > alphabet) {
                        throw new InvalidDataException("max symbol");
                    }
                }

                var previous = 8;
                var symbol = 0;
                while (symbol < alphabet && left > 0) {
                    left--;
                    var code = bits.Symbol(lengthTable, start);
                    if (code < 16) {
                        lengths[symbol++] = code;
                        if (code != 0) {
                            previous = code;
                        }

                        continue;
                    }

                    var repeats = code == 16 ? bits.Read(2) + 3 : code == 17 ? bits.Read(3) + 3 : bits.Read(7) + 11;
                    if (symbol + repeats > alphabet) {
                        throw new InvalidDataException("repeats");
                    }

                    var value = code == 16 ? previous : 0;
                    for (var k = 0; k < repeats; k++) {
                        lengths[symbol++] = value;
                    }
                }

                tables.RemoveRange(start, tables.Count - start);
            }

            var at = tables.Count;
            if (!BuildPrefixCode(lengths.AsSpan(0, alphabet), tables, sorted)) {
                throw new InvalidDataException("code lengths");
            }

            return at;
        }

        void DecodePixels(uint[] pixels, int xsize, int cacheBits, int metaBits, int metaWidth, uint[] meta, int[] groups) {
            var total = pixels.Length;
            var cache = new uint[cacheBits > 0 ? 1 << cacheBits : 0];
            var cacheShift = 32 - cacheBits;
            var mask = metaBits == 0 ? -1 : (1 << metaBits) - 1;
            var cached = 0;
            var x = 0;
            var y = 0;
            var pos = 0;
            var group = 0;
            var t = table;
            while (pos < total) {
                if ((x & mask) == 0) {
                    group = metaBits == 0 ? 0 : 5 * (int)meta[(y >> metaBits) * metaWidth + (x >> metaBits)];
                }

                var green = bits.Symbol(t, groups[group]);
                if (green < 256) {
                    var red = bits.Symbol(t, groups[group + 1]);
                    var blue = bits.Symbol(t, groups[group + 2]);
                    var alpha = bits.Symbol(t, groups[group + 3]);
                    pixels[pos] = (uint)alpha << 24 | (uint)red << 16 | (uint)green << 8 | (uint)blue;
                    pos++;
                    x++;
                    if (x == xsize) {
                        x = 0;
                        y++;
                        if (bits.Overrun) {
                            throw new EndOfStreamException();
                        }
                    }
                } else if (green < 280) {
                    var length = PrefixValue(green - 256, ref bits);
                    var distanceSymbol = bits.Symbol(t, groups[group + 4]);
                    var distance = PlaneDistance(PrefixValue(distanceSymbol, ref bits), xsize);
                    if (distance > pos || length > total - pos) {
                        throw new InvalidDataException("backward reference");
                    }

                    for (var k = 0; k < length; k++) {
                        pixels[pos + k] = pixels[pos - distance + k];
                    }

                    pos += length;
                    x += length;
                    while (x >= xsize) {
                        x -= xsize;
                        y++;
                    }

                    if (bits.Overrun) {
                        throw new EndOfStreamException();
                    }

                    if (metaBits > 0 && pos < total && (x & mask) != 0) {
                        group = 5 * (int)meta[(y >> metaBits) * metaWidth + (x >> metaBits)];
                    }
                } else {
                    while (cached < pos) {
                        var p = pixels[cached];
                        cache[(int)((p * 0x1E35A7BD) >> cacheShift)] = p;
                        cached++;
                    }

                    pixels[pos] = cache[green - 280];
                    pos++;
                    x++;
                    if (x == xsize) {
                        x = 0;
                        y++;
                        if (bits.Overrun) {
                            throw new EndOfStreamException();
                        }
                    }
                }
            }

            if (bits.Overrun) {
                throw new EndOfStreamException();
            }
        }
    }

    static void InversePredict(uint[] pixels, int width, int height, int bits, uint[] modes) {
        pixels[0] = AddPixels(pixels[0], 0xFF000000);
        for (var x = 1; x < width; x++) {
            pixels[x] = AddPixels(pixels[x], pixels[x - 1]);
        }

        var blocks = (width + (1 << bits) - 1) >> bits;
        for (var y = 1; y < height; y++) {
            var row = y * width;
            pixels[row] = AddPixels(pixels[row], pixels[row - width]);
            var modeRow = (y >> bits) * blocks;
            var x = 1;
            while (x < width) {
                var mode = (int)(modes[modeRow + (x >> bits)] >> 8 & 0xF);
                var end = Math.Min(((x >> bits) + 1) << bits, width);
                switch (mode) {
                    case 1: {
                        var left = pixels[row + x - 1];
                        for (var at = row + x; at < row + end; at++) {
                            left = AddPixels(pixels[at], left);
                            pixels[at] = left;
                        }

                        break;
                    }
                    case 2:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], pixels[at - width]);
                        }

                        break;
                    case 3:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], pixels[at - width + 1]);
                        }

                        break;
                    case 4:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], pixels[at - width - 1]);
                        }

                        break;
                    case 5:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], Average2(Average2(pixels[at - 1], pixels[at - width + 1]), pixels[at - width]));
                        }

                        break;
                    case 6:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], Average2(pixels[at - 1], pixels[at - width - 1]));
                        }

                        break;
                    case 7:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], Average2(pixels[at - 1], pixels[at - width]));
                        }

                        break;
                    case 8:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], Average2(pixels[at - width - 1], pixels[at - width]));
                        }

                        break;
                    case 9:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], Average2(pixels[at - width], pixels[at - width + 1]));
                        }

                        break;
                    case 10:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], Average2(Average2(pixels[at - 1], pixels[at - width - 1]), Average2(pixels[at - width], pixels[at - width + 1])));
                        }

                        break;
                    case 11:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], Select(pixels[at - 1], pixels[at - width], pixels[at - width - 1]));
                        }

                        break;
                    case 12:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], ClampAddSubtractFull(pixels[at - 1], pixels[at - width], pixels[at - width - 1]));
                        }

                        break;
                    case 13:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], ClampAddSubtractHalf(Average2(pixels[at - 1], pixels[at - width]), pixels[at - width - 1]));
                        }

                        break;
                    default:
                        for (var at = row + x; at < row + end; at++) {
                            pixels[at] = AddPixels(pixels[at], 0xFF000000);
                        }

                        break;
                }

                x = end;
            }
        }
    }

    static int ColourDelta(int t, int c) => (((t ^ 0x80) - 0x80) * ((c ^ 0x80) - 0x80)) >> 5;

    static void InverseColour(uint[] pixels, int width, int height, int bits, uint[] elements) {
        var blocks = (width + (1 << bits) - 1) >> bits;
        for (var y = 0; y < height; y++) {
            var row = y * width;
            var elementRow = (y >> bits) * blocks;
            for (var x = 0; x < width; x++) {
                var e = elements[elementRow + (x >> bits)];
                var p = pixels[row + x];
                var green = (int)(p >> 8 & 0xFF);
                var red = ((int)(p >> 16 & 0xFF) + ColourDelta((int)(e & 0xFF), green)) & 0xFF;
                var blue = ((int)(p & 0xFF) + ColourDelta((int)(e >> 8 & 0xFF), green) + ColourDelta((int)(e >> 16 & 0xFF), red)) & 0xFF;
                pixels[row + x] = (p & 0xFF00FF00) | (uint)red << 16 | (uint)blue;
            }
        }
    }

    static void AddGreen(uint[] pixels) {
        for (var i = 0; i < pixels.Length; i++) {
            var p = pixels[i];
            var green = (p >> 8) & 0xFF;
            pixels[i] = (p & 0xFF00FF00) | (((p & 0x00FF00FF) + (green << 16 | green)) & 0x00FF00FF);
        }
    }

    static uint[] Unbundle(uint[] packed, int width, int height, int bits, uint[] palette) {
        var pixels = new uint[width * height];
        var packedWidth = (width + (1 << bits) - 1) >> bits;
        var indexBits = 8 >> bits;
        var indexMask = (1 << indexBits) - 1;
        var perPixel = (1 << bits) - 1;
        for (var y = 0; y < height; y++) {
            for (var x = 0; x < width; x++) {
                var g = (int)(packed[y * packedWidth + (x >> bits)] >> 8 & 0xFF);
                pixels[y * width + x] = palette[g >> ((x & perPixel) * indexBits) & indexMask];
            }
        }

        return pixels;
    }

    /// Sable's VP8L encoder, step for step, so that the file is the same.
    static class Encoder {
        sealed class Writer {
            public readonly List<byte> Bytes = [];
            ulong bits;
            int held;

            public void Write(int value, int n) {
                bits |= (ulong)value << held;
                held += n;
                while (held >= 8) {
                    Bytes.Add((byte)bits);
                    bits >>= 8;
                    held -= 8;
                }
            }

            public byte[] Finish() {
                if (held > 0) {
                    Bytes.Add((byte)bits);
                }

                return [.. Bytes];
            }
        }

        record struct Token(int Kind, uint Value, int Length, int DistanceCode);

        public static byte[] Encode(uint[] argb, int width, int height) {
            var alpha = false;
            var residuals = new uint[argb.Length];
            for (var i = 0; i < argb.Length; i++) {
                var p = argb[i];
                alpha = alpha || p >> 24 != 255;
                var green = (p >> 8) & 0xFF;
                residuals[i] = (p & 0xFF00FF00) | (((p | 0xFF00FF00) - (green << 16 | green)) & 0x00FF00FF);
            }

            const int blockBits = 4;
            var modes = ChoosePredictors(residuals, width, height, blockBits);
            var predicted = ForwardPredict(residuals, width, height, blockBits, modes);
            var blocks = (width + (1 << blockBits) - 1) >> blockBits;
            byte[] best = [];
            foreach (var cacheBits in new[] { 0, 10 }) {
                var w = new Writer();
                w.Write(0x2F, 8);
                w.Write(width - 1, 14);
                w.Write(height - 1, 14);
                w.Write(alpha ? 1 : 0, 1);
                w.Write(0, 3);
                w.Write(1, 1);
                w.Write(2, 2);
                w.Write(1, 1);
                w.Write(0, 2);
                w.Write(blockBits - 2, 3);
                WriteEntropyImage(w, modes, blocks, 0, false);
                w.Write(0, 1);
                WriteEntropyImage(w, predicted, width, cacheBits, true);
                var bytes = w.Finish();
                if (best.Length == 0 || bytes.Length < best.Length) {
                    best = bytes;
                }
            }

            var file = new List<byte>();
            file.AddRange("RIFF"u8.ToArray());
            file.AddRange(new byte[4]);
            file.AddRange("WEBPVP8L"u8.ToArray());
            var size = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)best.Length);
            file.AddRange(size);
            file.AddRange(best);
            if (best.Length % 2 == 1) {
                file.Add(0);
            }

            var all = file.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(all.AsSpan(4), (uint)(all.Length - 8));
            return all;
        }

        static uint[] ChoosePredictors(uint[] pixels, int width, int height, int bits) {
            var blocks = (width + (1 << bits) - 1) >> bits;
            var rows = (height + (1 << bits) - 1) >> bits;
            var modes = new uint[blocks * rows];
            for (var by = 0; by < rows; by++) {
                for (var bx = 0; bx < blocks; bx++) {
                    var bestMode = 1;
                    var bestCost = long.MaxValue;
                    for (var mode = 0; mode < 14; mode++) {
                        long cost = 0;
                        var yEnd = Math.Min((by + 1) << bits, height);
                        var xEnd = Math.Min((bx + 1) << bits, width);
                        for (var y = Math.Max(by << bits, 1); y < yEnd; y++) {
                            for (var x = Math.Max(bx << bits, 1); x < xEnd; x++) {
                                var at = y * width + x;
                                cost += ResidualCost(pixels[at], Predict(mode, pixels, at, width));
                            }
                        }

                        if (cost < bestCost) {
                            bestCost = cost;
                            bestMode = mode;
                        }
                    }

                    modes[by * blocks + bx] = 0xFF000000 | (uint)bestMode << 8;
                }
            }

            return modes;
        }

        static int ResidualCost(uint p, uint prediction) {
            var d = SubtractPixels(p, prediction);
            var cost = 0;
            for (var shift = 0; shift < 32; shift += 8) {
                var c = (int)(d >> shift & 0xFF);
                cost += c < 128 ? c : 256 - c;
            }

            return cost;
        }

        static uint[] ForwardPredict(uint[] pixels, int width, int height, int bits, uint[] modes) {
            var result = new uint[pixels.Length];
            var blocks = (width + (1 << bits) - 1) >> bits;
            result[0] = SubtractPixels(pixels[0], 0xFF000000);
            for (var x = 1; x < width; x++) {
                result[x] = SubtractPixels(pixels[x], pixels[x - 1]);
            }

            for (var y = 1; y < height; y++) {
                var row = y * width;
                result[row] = SubtractPixels(pixels[row], pixels[row - width]);
                for (var x = 1; x < width; x++) {
                    var mode = (int)(modes[(y >> bits) * blocks + (x >> bits)] >> 8 & 0xF);
                    result[row + x] = SubtractPixels(pixels[row + x], Predict(mode, pixels, row + x, width));
                }
            }

            return result;
        }

        static Dictionary<int, int> DistanceCodes(int width) {
            var codes = new Dictionary<int, int>();
            for (var code = 120; code >= 1; code--) {
                int packed = DistanceMap[code - 1];
                var d = (packed >> 4) * width + (8 - (packed & 0xF));
                if (d >= 1) {
                    codes[d] = code;
                }
            }

            return codes;
        }

        static int PairHash(uint a, uint b, int bits) => (int)((((ulong)a << 32 | b) * 0x9E3779B97F4A7C15) >> (64 - bits));

        static List<Token> Tokenize(uint[] pixels, int width, int cacheBits) {
            var n = pixels.Length;
            const int hashBits = 16;
            var head = new int[1 << hashBits];
            Array.Fill(head, -1);
            var chain = new int[n];
            Array.Fill(chain, -1);
            var codes = DistanceCodes(width);
            const int window = (1 << 20) - 120;
            var cache = new uint[cacheBits > 0 ? 1 << cacheBits : 0];
            var cacheShift = 32 - cacheBits;
            var tokens = new List<Token>();
            var i = 0;
            while (i < n) {
                var bestLength = 0;
                var bestDistance = 0;
                if (i + 1 < n) {
                    var candidate = head[PairHash(pixels[i], pixels[i + 1], hashBits)];
                    var tries = 0;
                    var most = Math.Min(n - i, 4096);
                    while (candidate >= 0 && i - candidate <= window && tries < 32) {
                        var length = 0;
                        while (length < most && pixels[candidate + length] == pixels[i + length]) {
                            length++;
                        }

                        if (length > bestLength) {
                            bestLength = length;
                            bestDistance = i - candidate;
                            if (length == most) {
                                break;
                            }
                        }

                        candidate = chain[candidate];
                        tries++;
                    }
                }

                var advance = 1;
                if (bestLength >= 3) {
                    var code = codes.TryGetValue(bestDistance, out var c) ? c : bestDistance + 120;
                    tokens.Add(new Token(2, 0, bestLength, code));
                    advance = bestLength;
                } else {
                    var p = pixels[i];
                    var key = cacheBits > 0 ? (int)((p * 0x1E35A7BD) >> cacheShift) : 0;
                    tokens.Add(cacheBits > 0 && cache[key] == p ? new Token(1, (uint)key, 1, 0) : new Token(0, p, 1, 0));
                }

                for (var k = i; k < i + advance; k++) {
                    if (k + 1 < n) {
                        var h = PairHash(pixels[k], pixels[k + 1], hashBits);
                        chain[k] = head[h];
                        head[h] = k;
                    }

                    if (cacheBits > 0) {
                        var p = pixels[k];
                        cache[(int)((p * 0x1E35A7BD) >> cacheShift)] = p;
                    }
                }

                i += advance;
            }

            return tokens;
        }

        static (int Symbol, int Bits, int Value) PrefixOf(int value) {
            var d = value - 1;
            if (d < 4) {
                return (d, 0, 0);
            }

            var h = 0;
            while (d >> (h + 1) != 0) {
                h++;
            }

            var second = (d >> (h - 1)) & 1;
            return (2 * h + second, h - 1, d & ((1 << (h - 1)) - 1));
        }

        static void WriteEntropyImage(Writer w, uint[] pixels, int width, int cacheBits, bool main) {
            if (cacheBits > 0) {
                w.Write(1, 1);
                w.Write(cacheBits, 4);
            } else {
                w.Write(0, 1);
            }

            if (main) {
                w.Write(0, 1);
            }

            var tokens = Tokenize(pixels, width, cacheBits);
            int[] alphabets = [256 + 24 + (cacheBits > 0 ? 1 << cacheBits : 0), 256, 256, 256, 40];
            var counts = alphabets.Select(a => new int[a]).ToArray();
            foreach (var t in tokens) {
                if (t.Kind == 0) {
                    counts[0][(int)(t.Value >> 8 & 0xFF)]++;
                    counts[1][(int)(t.Value >> 16 & 0xFF)]++;
                    counts[2][(int)(t.Value & 0xFF)]++;
                    counts[3][(int)(t.Value >> 24)]++;
                } else if (t.Kind == 1) {
                    counts[0][280 + (int)t.Value]++;
                } else {
                    counts[0][256 + PrefixOf(t.Length).Symbol]++;
                    counts[4][PrefixOf(t.DistanceCode).Symbol]++;
                }
            }

            var lengths = new int[5][];
            var codes = new int[5][];
            for (var c = 0; c < 5; c++) {
                lengths[c] = WritePrefixCode(w, counts[c]);
                codes[c] = CanonicalCodes(lengths[c]);
            }

            foreach (var t in tokens) {
                if (t.Kind == 0) {
                    var g = (int)(t.Value >> 8 & 0xFF);
                    var r = (int)(t.Value >> 16 & 0xFF);
                    var b = (int)(t.Value & 0xFF);
                    var a = (int)(t.Value >> 24);
                    w.Write(codes[0][g], lengths[0][g]);
                    w.Write(codes[1][r], lengths[1][r]);
                    w.Write(codes[2][b], lengths[2][b]);
                    w.Write(codes[3][a], lengths[3][a]);
                } else if (t.Kind == 1) {
                    var s = 280 + (int)t.Value;
                    w.Write(codes[0][s], lengths[0][s]);
                } else {
                    var (ls, lb, lv) = PrefixOf(t.Length);
                    w.Write(codes[0][256 + ls], lengths[0][256 + ls]);
                    w.Write(lv, lb);
                    var (ds, db, dv) = PrefixOf(t.DistanceCode);
                    w.Write(codes[4][ds], lengths[4][ds]);
                    w.Write(dv, db);
                }
            }
        }

        static int[] WritePrefixCode(Writer w, int[] counts) {
            var used = new List<int>();
            for (var s = 0; s < counts.Length; s++) {
                if (counts[s] > 0) {
                    used.Add(s);
                }
            }

            var lengths = new int[counts.Length];
            if (used.Count <= 2 && (used.Count == 0 || used[^1] < 256)) {
                w.Write(1, 1);
                if (used.Count <= 1) {
                    var s = used.Count == 0 ? 0 : used[0];
                    w.Write(0, 1);
                    w.Write(s > 1 ? 1 : 0, 1);
                    w.Write(s, s > 1 ? 8 : 1);
                    return lengths;
                }

                w.Write(1, 1);
                w.Write(1, 1);
                w.Write(used[0], 8);
                w.Write(used[1], 8);
                lengths[used[0]] = 1;
                lengths[used[1]] = 1;
                return lengths;
            }

            if (used.Count == 1) {
                lengths[used[0]] = 1;
                lengths[used[0] == 0 ? 1 : 0] = 1;
            } else {
                lengths = LimitedLengths(counts, 15);
            }

            var symbols = new List<int>();
            var extras = new List<int>();
            var i = 0;
            while (i < lengths.Length) {
                var run = 0;
                while (i + run < lengths.Length && lengths[i + run] == 0 && run < 138) {
                    run++;
                }

                if (run >= 11) {
                    symbols.Add(18);
                    extras.Add(run - 11);
                    i += run;
                } else if (run >= 3) {
                    symbols.Add(17);
                    extras.Add(run - 3);
                    i += run;
                } else {
                    symbols.Add(lengths[i]);
                    extras.Add(0);
                    i++;
                }
            }

            var lengthCounts = new int[19];
            foreach (var s in symbols) {
                lengthCounts[s]++;
            }

            var lengthLengths = LimitedLengths(lengthCounts, 7);
            var nonzero = lengthLengths.Count(l => l > 0);
            if (nonzero == 1) {
                Array.Clear(lengthLengths);
                lengthLengths[symbols[0]] = 1;
            }

            var n = 19;
            while (n > 4 && lengthLengths[CodeLengthOrder[n - 1]] == 0) {
                n--;
            }

            w.Write(0, 1);
            w.Write(n - 4, 4);
            for (var k = 0; k < n; k++) {
                w.Write(lengthLengths[CodeLengthOrder[k]], 3);
            }

            w.Write(0, 1);
            var lengthCodes = CanonicalCodes(lengthLengths);
            for (var k = 0; k < symbols.Count; k++) {
                var s = symbols[k];
                w.Write(lengthCodes[s], nonzero == 1 ? 0 : lengthLengths[s]);
                if (s == 17) {
                    w.Write(extras[k], 3);
                } else if (s == 18) {
                    w.Write(extras[k], 7);
                }
            }

            return lengths;
        }

        static int[] CanonicalCodes(int[] lengths) {
            var count = new int[16];
            foreach (var l in lengths) {
                count[l]++;
            }

            count[0] = 0;
            var next = new int[16];
            var code = 0;
            for (var len = 1; len < 16; len++) {
                code = (code + count[len - 1]) << 1;
                next[len] = code;
            }

            var codes = new int[lengths.Length];
            for (var s = 0; s < lengths.Length; s++) {
                var l = lengths[s];
                if (l > 0) {
                    var c = next[l]++;
                    var reversed = 0;
                    for (var k = 0; k < l; k++) {
                        reversed = reversed << 1 | (c & 1);
                        c >>= 1;
                    }

                    codes[s] = reversed;
                }
            }

            return codes;
        }

        static int[] LimitedLengths(int[] counts, int limit) {
            var weights = (int[])counts.Clone();
            while (true) {
                var lengths = HuffmanLengths(weights);
                if (lengths.Max() <= limit) {
                    return lengths;
                }

                for (var k = 0; k < weights.Length; k++) {
                    if (weights[k] > 0) {
                        weights[k] = (weights[k] + 1) / 2;
                    }
                }
            }
        }

        static int[] HuffmanLengths(int[] counts) {
            var leaves = new List<long>();
            for (var s = 0; s < counts.Length; s++) {
                if (counts[s] > 0) {
                    leaves.Add((long)counts[s] << 16 | (long)s);
                }
            }

            leaves.Sort();
            var lengths = new int[counts.Length];
            var n = leaves.Count;
            if (n == 1) {
                lengths[(int)(leaves[0] & 0xFFFF)] = 1;
                return lengths;
            }

            var weight = new long[2 * n];
            var parent = new int[2 * n];
            for (var k = 0; k < n; k++) {
                weight[k] = leaves[k] >> 16;
            }

            var leaf = 0;
            var made = n;
            var taken = n;
            for (var j = 0; j < n - 1; j++) {
                var pair = new int[2];
                for (var p = 0; p < 2; p++) {
                    if (leaf < n && (taken >= made || weight[leaf] <= weight[taken])) {
                        pair[p] = leaf++;
                    } else {
                        pair[p] = taken++;
                    }
                }

                weight[made] = weight[pair[0]] + weight[pair[1]];
                parent[pair[0]] = made;
                parent[pair[1]] = made;
                made++;
            }

            var depth = new int[2 * n];
            for (var k = made - 2; k >= 0; k--) {
                depth[k] = depth[parent[k]] + 1;
            }

            for (var j = 0; j < n; j++) {
                lengths[(int)(leaves[j] & 0xFFFF)] = depth[j];
            }

            return lengths;
        }
    }
}
