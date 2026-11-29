// An image of 1024 by 768 written as baseline JPEG of quality 85, 4:2:0,
// with T.81's Huffman tables and with optimised ones. .NET's own library
// has no JPEG encoder off Windows (System.Drawing is Windows-only), so this
// is Sable.Drawing's encoder written in C#: an MCU row at a time, libjpeg's
// colour conversion, h2v2 downsampling, islow FDCT, libjpeg-turbo's
// quantisation by reciprocals, and its Huffman coding, a first pass counting the symbols where the tables
// are made for the image. The image is made as jpeg-encode.sb makes it.
[Benchmark("library/jpeg-encode", "standard")]
[Benchmark("library/jpeg-encode", "optimized")]
static class LibraryJpegEncode {
    public static Func<string> Setup(string tables) {
        var rgb = Picture();
        var optimized = tables == "optimized";
        return () => Run(rgb, optimized);
    }

    static byte[] Picture() {
        var rgb = new byte[1024 * 768 * 3];
        uint state = 1;
        var i = 0;
        for (var y = 0; y < 768; y++) {
            for (var x = 0; x < 1024; x++) {
                state = unchecked(state * 1103515245 + 12345);
                var n = (int)(state >> 16 & 15);
                rgb[i++] = (byte)((x / 4 + n) & 255);
                rgb[i++] = (byte)((y / 3 + n) & 255);
                rgb[i++] = (byte)(((x + y) / 8 + 2 * n) & 255);
            }
        }
        return rgb;
    }

    static string Run(byte[] rgb, bool optimized) {
        var bytes = Encode(rgb, 1024, 768, 85, optimized);
        long check = 0;
        for (var i = 0; i < bytes.Length; i += 97) {
            check += bytes[i];
        }
        return $"{bytes.Length} {check}";
    }

    internal static readonly byte[] Zigzag = [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    static readonly byte[] BaseQuantisation = [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55,
        14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92,
        49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99,
        24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];

    static readonly byte[] StandardHuffman = [
        0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0,
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B,
        0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 125,
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07,
        0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0,
        0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
        0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
        0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7,
        0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5,
        0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA,
        0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0,
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B,
        0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 119,
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71,
        0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0,
        0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
        0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48,
        0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68,
        0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5,
        0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3,
        0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
        0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8,
        0xF9, 0xFA,
    ];

    /// RGB, 3 bytes a pixel, as baseline JFIF of YCbCr 4:2:0.
    internal static byte[] Encode(byte[] rgb, int width, int height, int quality, bool optimized) {
        var e = new Encoder(width, height, quality, optimized);
        e.WriteHeaders();
        if (optimized) {
            for (var my = 0; my < e.McusY; my++) {
                e.Fill(rgb, my);
                e.Transform(my, my * e.StripBlocks * 64);
                e.Code(my * e.StripBlocks * 64, true);
            }
            e.OptimizeTables();
            e.WriteTablesAndScan();
            e.Predictions = new int[3];
            for (var my = 0; my < e.McusY; my++) {
                e.Code(my * e.StripBlocks * 64, false);
            }
        } else {
            e.WriteTablesAndScan();
            for (var my = 0; my < e.McusY; my++) {
                e.Fill(rgb, my);
                e.Transform(my, 0);
                e.Code(0, false);
            }
        }
        return e.Finish();
    }

    sealed class Encoder {
        readonly int width, height, rowLength, blocksX, blocksY, mcusX;
        public readonly int McusY, StripBlocks;
        const int Factor = 2, McuBlocks = 6;
        readonly int[] steps = new int[128];
        readonly int[] divisors = new int[3 * 128];
        readonly byte[] luma, cb, cr, cbHalf, crHalf;
        readonly short[] coefficients;
        readonly int[] work = new int[64];
        readonly int[] codes = new int[4 * 256], lengths = new int[4 * 256];
        readonly byte[][] tables = new byte[4][];
        readonly int[] counts = new int[4 * 257];
        public int[] Predictions = new int[3];
        readonly List<byte> bytes;
        long buffer;
        int bits;

        public Encoder(int width, int height, int quality, bool optimized) {
            this.width = width;
            this.height = height;
            mcusX = (width + 15) / 16;
            McusY = (height + 15) / 16;
            blocksX = (width + 7) / 8;
            blocksY = (height + 7) / 8;
            rowLength = mcusX * 16;
            StripBlocks = McuBlocks * mcusX;
            var q = quality < 1 ? 1 : (quality > 100 ? 100 : quality);
            var scale = q < 50 ? 5000 / q : 200 - 2 * q;
            for (var i = 0; i < 128; i++) {
                steps[i] = Math.Min(Math.Max((BaseQuantisation[i] * scale + 50) / 100, 1), 255);
                var divisor = steps[i] << 3;
                var r = 16 + System.Numerics.BitOperations.Log2((uint)divisor);
                var multiplier = (1 << r) / divisor;
                var fraction = (1 << r) % divisor;
                var correction = divisor / 2;
                if (fraction == 0) {
                    multiplier >>= 1;
                    r--;
                } else if (fraction <= divisor / 2) {
                    correction++;
                } else {
                    multiplier++;
                }
                divisors[i] = multiplier;
                divisors[128 + i] = correction;
                divisors[256 + i] = r;
            }
            luma = new byte[rowLength * 16];
            cb = new byte[rowLength * 16];
            cr = new byte[rowLength * 16];
            cbHalf = new byte[mcusX * 64];
            crHalf = new byte[mcusX * 64];
            coefficients = new short[StripBlocks * 64 * (optimized ? McusY : 1)];
            bytes = new List<byte>(width * height / 4 + 1024);
            var at = 0;
            for (var t = 0; t < 4; t++) {
                var n = 0;
                for (var i = 0; i < 16; i++) {
                    n += StandardHuffman[at + i];
                }
                tables[t] = StandardHuffman[at..(at + 16 + n)];
                at += 16 + n;
            }
        }

        void Segment(byte marker, ReadOnlySpan<byte> body) {
            bytes.Add(0xFF);
            bytes.Add(marker);
            bytes.Add((byte)((body.Length + 2) >> 8));
            bytes.Add((byte)((body.Length + 2) & 0xFF));
            foreach (var b in body) {
                bytes.Add(b);
            }
        }

        public void WriteHeaders() {
            bytes.Add(0xFF);
            bytes.Add(0xD8);
            Segment(0xE0, [0x4A, 0x46, 0x49, 0x46, 0, 1, 1, 0, 0, 1, 0, 1, 0, 0]);
            for (var t = 0; t < 2; t++) {
                var dqt = new byte[65];
                dqt[0] = (byte)t;
                for (var k = 0; k < 64; k++) {
                    dqt[1 + k] = (byte)steps[t * 64 + Zigzag[k]];
                }
                Segment(0xDB, dqt);
            }
            Segment(0xC0, [8, (byte)(height >> 8), (byte)(height & 0xFF), (byte)(width >> 8), (byte)(width & 0xFF), 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        }

        public void WriteTablesAndScan() {
            for (var t = 0; t < 4; t++) {
                var body = new byte[1 + tables[t].Length];
                body[0] = (byte)((t & 1) << 4 | t >> 1);
                tables[t].CopyTo(body, 1);
                Segment(0xC4, body);
                var code = 0;
                var k = 0;
                for (var length = 1; length <= 16; length++) {
                    for (var i = 0; i < tables[t][length - 1]; i++) {
                        var v = tables[t][16 + k];
                        codes[t * 256 + v] = code;
                        lengths[t * 256 + v] = length;
                        code++;
                        k++;
                    }
                    code <<= 1;
                }
            }
            Segment(0xDA, [3, 1, 0x00, 2, 0x11, 3, 0x11, 0, 63, 0]);
        }

        public void Fill(byte[] rgb, int my) {
            for (var r = 0; r < 16; r++) {
                var y = my * 16 + r;
                var at = r * rowLength;
                if (y >= height) {
                    for (var x = 0; x < rowLength; x++) {
                        luma[at + x] = luma[at - rowLength + x];
                        cb[at + x] = cb[at - rowLength + x];
                        cr[at + x] = cr[at - rowLength + x];
                    }
                    continue;
                }
                var row = y * width * 3;
                for (var x = 0; x < width; x++) {
                    int red = rgb[row + 3 * x], green = rgb[row + 3 * x + 1], blue = rgb[row + 3 * x + 2];
                    luma[at + x] = (byte)((19595 * red + 38470 * green + 7471 * blue + 32768) >> 16);
                    cb[at + x] = (byte)((-11059 * red - 21709 * green + 32768 * blue + 8421375) >> 16);
                    cr[at + x] = (byte)((32768 * red - 27439 * green - 5329 * blue + 8421375) >> 16);
                }
                for (var x = width; x < rowLength; x++) {
                    luma[at + x] = luma[at + width - 1];
                    cb[at + x] = cb[at + width - 1];
                    cr[at + x] = cr[at + width - 1];
                }
            }
            var half = mcusX * 8;
            var last = (height + 1) / 2 - 1 - my * 8;
            for (var r = 0; r < 8; r++) {
                var from = 2 * Math.Min(r, last) * rowLength;
                var bias = 1;
                for (var x = 0; x < half; x++) {
                    var at = from + 2 * x;
                    cbHalf[r * half + x] = (byte)((cb[at] + cb[at + 1] + cb[at + rowLength] + cb[at + rowLength + 1] + bias) >> 2);
                    crHalf[r * half + x] = (byte)((cr[at] + cr[at + 1] + cr[at + rowLength] + cr[at + rowLength + 1] + bias) >> 2);
                    bias ^= 3;
                }
            }
        }

        public void Transform(int my, int at) {
            var o = at;
            for (var mx = 0; mx < mcusX; mx++) {
                for (var by = 0; by < Factor; by++) {
                    for (var bx = 0; bx < Factor; bx++) {
                        if (mx * Factor + bx < blocksX && my * Factor + by < blocksY) {
                            ForwardDct(luma, by * 8 * rowLength + (mx * Factor + bx) * 8, rowLength, work);
                            Quantise(work, 0, o);
                        } else {
                            Array.Clear(coefficients, o, 64);
                            coefficients[o] = coefficients[o - 64];
                        }
                        o += 64;
                    }
                }
                ForwardDct(cbHalf, mx * 8, mcusX * 8, work);
                Quantise(work, 64, o);
                ForwardDct(crHalf, mx * 8, mcusX * 8, work);
                Quantise(work, 64, o + 64);
                o += 128;
            }
        }

        void Quantise(int[] d, int table, int at) {
            for (var i = 0; i < 64; i++) {
                var v = d[i];
                var magnitude = (int)(((long)(v < 0 ? -v : v) + divisors[128 + table + i]) * divisors[table + i] >> divisors[256 + table + i]);
                coefficients[at + i] = (short)(v < 0 ? -magnitude : magnitude);
            }
        }

        static int Size(int v) => 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(v < 0 ? -v : v));

        public void Code(int at, bool gather) {
            var o = at;
            for (var mx = 0; mx < mcusX; mx++) {
                for (var b = 0; b < McuBlocks; b++) {
                    var c = b < 4 ? 0 : b - 3;
                    var table = c == 0 ? 0 : 2;
                    int dc = coefficients[o];
                    var diff = dc - Predictions[c];
                    Predictions[c] = dc;
                    var size = Size(diff);
                    if (gather) {
                        counts[table * 257 + size]++;
                    } else {
                        Put(codes[table * 256 + size] << size | ((diff < 0 ? diff - 1 : diff) & ((1 << size) - 1)), lengths[table * 256 + size] + size);
                    }
                    var ac = (table + 1) * 256;
                    var run = 0;
                    for (var k = 1; k < 64; k++) {
                        int v = coefficients[o + Zigzag[k]];
                        if (v == 0) {
                            run++;
                            continue;
                        }
                        while (run > 15) {
                            if (gather) {
                                counts[(table + 1) * 257 + 0xF0]++;
                            } else {
                                Put(codes[ac + 0xF0], lengths[ac + 0xF0]);
                            }
                            run -= 16;
                        }
                        var s = Size(v);
                        var symbol = run << 4 | s;
                        if (gather) {
                            counts[(table + 1) * 257 + symbol]++;
                        } else {
                            Put(codes[ac + symbol] << s | ((v < 0 ? v - 1 : v) & ((1 << s) - 1)), lengths[ac + symbol] + s);
                        }
                        run = 0;
                    }
                    if (run > 0) {
                        if (gather) {
                            counts[(table + 1) * 257]++;
                        } else {
                            Put(codes[ac], lengths[ac]);
                        }
                    }
                    o += 64;
                }
            }
        }

        void Put(int value, int n) {
            buffer = buffer << n | (uint)value;
            bits += n;
            if (bits >= 32) {
                bits -= 32;
                var word = buffer >> bits;
                Emit((byte)(word >> 24));
                Emit((byte)(word >> 16));
                Emit((byte)(word >> 8));
                Emit((byte)word);
                buffer &= (1L << bits) - 1;
            }
        }

        void Emit(byte b) {
            bytes.Add(b);
            if (b == 0xFF) {
                bytes.Add(0);
            }
        }

        public void OptimizeTables() {
            for (var t = 0; t < 4; t++) {
                tables[t] = OptimalTable(counts.AsSpan(t * 257, 257));
            }
        }

        public byte[] Finish() {
            while (bits >= 8) {
                bits -= 8;
                Emit((byte)(buffer >> bits));
            }
            if (bits > 0) {
                Emit((byte)((buffer << (8 - bits)) | ((1L << (8 - bits)) - 1)));
            }
            bytes.Add(0xFF);
            bytes.Add(0xD9);
            return bytes.ToArray();
        }
    }

    static void ForwardDct(byte[] samples, int at, int stride, int[] d) {
        for (var row = 0; row < 8; row++) {
            var s = at + row * stride;
            var p = row * 8;
            int d0 = samples[s] - 128, d1 = samples[s + 1] - 128, d2 = samples[s + 2] - 128, d3 = samples[s + 3] - 128;
            int d4 = samples[s + 4] - 128, d5 = samples[s + 5] - 128, d6 = samples[s + 6] - 128, d7 = samples[s + 7] - 128;
            int tmp0 = d0 + d7, tmp7 = d0 - d7, tmp1 = d1 + d6, tmp6 = d1 - d6;
            int tmp2 = d2 + d5, tmp5 = d2 - d5, tmp3 = d3 + d4, tmp4 = d3 - d4;
            int tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
            d[p] = (tmp10 + tmp11) << 2;
            d[p + 4] = (tmp10 - tmp11) << 2;
            var z1 = (tmp12 + tmp13) * 4433;
            d[p + 2] = (z1 + tmp13 * 6270 + 1024) >> 11;
            d[p + 6] = (z1 - tmp12 * 15137 + 1024) >> 11;
            var z5 = (tmp4 + tmp6 + tmp5 + tmp7) * 9633;
            var o1 = (tmp4 + tmp7) * -7373;
            var o2 = (tmp5 + tmp6) * -20995;
            var o3 = (tmp4 + tmp6) * -16069 + z5;
            var o4 = (tmp5 + tmp7) * -3196 + z5;
            d[p + 7] = (tmp4 * 2446 + o1 + o3 + 1024) >> 11;
            d[p + 5] = (tmp5 * 16819 + o2 + o4 + 1024) >> 11;
            d[p + 3] = (tmp6 * 25172 + o2 + o3 + 1024) >> 11;
            d[p + 1] = (tmp7 * 12299 + o1 + o4 + 1024) >> 11;
        }
        for (var col = 0; col < 8; col++) {
            int tmp0 = d[col] + d[56 + col], tmp7 = d[col] - d[56 + col];
            int tmp1 = d[8 + col] + d[48 + col], tmp6 = d[8 + col] - d[48 + col];
            int tmp2 = d[16 + col] + d[40 + col], tmp5 = d[16 + col] - d[40 + col];
            int tmp3 = d[24 + col] + d[32 + col], tmp4 = d[24 + col] - d[32 + col];
            int tmp10 = tmp0 + tmp3, tmp13 = tmp0 - tmp3, tmp11 = tmp1 + tmp2, tmp12 = tmp1 - tmp2;
            d[col] = (tmp10 + tmp11 + 2) >> 2;
            d[32 + col] = (tmp10 - tmp11 + 2) >> 2;
            var z1 = (tmp12 + tmp13) * 4433;
            d[16 + col] = (z1 + tmp13 * 6270 + 16384) >> 15;
            d[48 + col] = (z1 - tmp12 * 15137 + 16384) >> 15;
            var z5 = (tmp4 + tmp6 + tmp5 + tmp7) * 9633;
            var o1 = (tmp4 + tmp7) * -7373;
            var o2 = (tmp5 + tmp6) * -20995;
            var o3 = (tmp4 + tmp6) * -16069 + z5;
            var o4 = (tmp5 + tmp7) * -3196 + z5;
            d[56 + col] = (tmp4 * 2446 + o1 + o3 + 16384) >> 15;
            d[40 + col] = (tmp5 * 16819 + o2 + o4 + 16384) >> 15;
            d[24 + col] = (tmp6 * 25172 + o2 + o3 + 16384) >> 15;
            d[8 + col] = (tmp7 * 12299 + o1 + o4 + 16384) >> 15;
        }
    }

    static byte[] OptimalTable(ReadOnlySpan<int> used) {
        var freq = new long[257];
        for (var i = 0; i < 256; i++) {
            freq[i] = used[i];
        }
        freq[256] = 1;
        var sizes = new int[257];
        var others = new int[257];
        Array.Fill(others, -1);
        while (true) {
            int c1 = -1, c2 = -1;
            long v = 1000000000L;
            for (var i = 0; i <= 256; i++) {
                if (freq[i] != 0 && freq[i] <= v) {
                    v = freq[i];
                    c1 = i;
                }
            }
            v = 1000000000L;
            for (var i = 0; i <= 256; i++) {
                if (freq[i] != 0 && freq[i] <= v && i != c1) {
                    v = freq[i];
                    c2 = i;
                }
            }
            if (c2 < 0) {
                break;
            }
            freq[c1] += freq[c2];
            freq[c2] = 0;
            sizes[c1]++;
            while (others[c1] >= 0) {
                c1 = others[c1];
                sizes[c1]++;
            }
            others[c1] = c2;
            sizes[c2]++;
            while (others[c2] >= 0) {
                c2 = others[c2];
                sizes[c2]++;
            }
        }
        var lengths = new int[33];
        for (var i = 0; i <= 256; i++) {
            if (sizes[i] != 0) {
                lengths[sizes[i]]++;
            }
        }
        var n = 32;
        for (; n > 16; n--) {
            while (lengths[n] > 0) {
                var j = n - 2;
                while (lengths[j] == 0) {
                    j--;
                }
                lengths[n] -= 2;
                lengths[n - 1]++;
                lengths[j + 1] += 2;
                lengths[j]--;
            }
        }
        while (lengths[n] == 0) {
            n--;
        }
        lengths[n]--;
        var table = new List<byte>();
        for (var i = 1; i <= 16; i++) {
            table.Add((byte)lengths[i]);
        }
        for (var size = 1; size <= 32; size++) {
            for (var symbol = 0; symbol < 256; symbol++) {
                if (sizes[symbol] == size) {
                    table.Add((byte)symbol);
                }
            }
        }
        return table.ToArray();
    }
}
