// jpeg-decode's image, 1024 by 768, YCbCr 4:2:0, of the same coefficients,
// in libjpeg's default progressive scans, decoded to RGBA twice. .NET's own
// library has no JPEG decoder off Windows (System.Drawing is Windows-only),
// so this is Sable.Drawing's decoder written in C#: jpeg-decode's port, its
// coefficients kept for the whole image and refined scan after scan, as
// T.81's Annex G and libjpeg's jdphuff.c read them, and made samples after
// the last. The file is made as jpeg-decode-progressive.sb makes it.
[Benchmark("library/jpeg-decode-progressive")]
static class LibraryJpegDecodeProgressive {
    const string TablesHex = "ffdb0043000503040404030504040405050506070c08070707070f0b0b090c110f1212110f111113161c1713141a1511111821181a1d1d1f1f1f13172224221e241c1e1f1effdb0043010505050706070e08080e1e1411141e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1e1effc4001f0000010501010101010100000000000000000102030405060708090a0bffc400b5100002010303020403050504040000017d01020300041105122131410613516107227114328191a1082342b1c11552d1f02433627282090a161718191a25262728292a3435363738393a434445464748494a535455565758595a636465666768696a737475767778797a838485868788898a92939495969798999aa2a3a4a5a6a7a8a9aab2b3b4b5b6b7b8b9bac2c3c4c5c6c7c8c9cad2d3d4d5d6d7d8d9dae1e2e3e4e5e6e7e8e9eaf1f2f3f4f5f6f7f8f9faffc4001f0100030101010101010101010000000000000102030405060708090a0bffc400b51100020102040403040705040400010277000102031104052131061241510761711322328108144291a1b1c109233352f0156272d10a162434e125f11718191a262728292a35363738393a434445464748494a535455565758595a636465666768696a737475767778797a82838485868788898a92939495969798999aa2a3a4a5a6a7a8a9aab2b3b4b5b6b7b8b9bac2c3c4c5c6c7c8c9cad2d3d4d5d6d7d8d9dae2e3e4e5e6e7e8e9eaf2f3f4f5f6f7f8f9fa";

    static readonly byte[] Zigzag = [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    public static Func<string> Setup() {
        var bytes = Sample();
        return () => Run(bytes);
    }

    static string Run(byte[] bytes) {
        long check = 0;
        for (var round = 0; round < 2; round++) {
            var pixels = new Decoder(bytes).Decode();
            for (var i = 0; i < pixels.Length / 4; i += 97) {
                check += pixels[i * 4] + pixels[i * 4 + 1] + pixels[i * 4 + 2] + pixels[i * 4 + 3];
            }
        }

        return $"{check}";
    }

    static readonly (int[] Scan, int Ss, int Se, int Ah, int Al)[] Script = [
        ([0, 1, 2], 0, 0, 0, 1), ([0], 1, 5, 0, 2), ([2], 1, 63, 0, 1), ([1], 1, 63, 0, 1), ([0], 6, 63, 0, 2),
        ([0], 1, 63, 2, 1), ([0, 1, 2], 0, 0, 1, 0), ([2], 1, 63, 1, 0), ([1], 1, 63, 1, 0), ([0], 1, 63, 1, 0),
    ];

    sealed class Writer {
        public List<byte> Bytes = [];
        int value;
        public int Count;
        public readonly int[] Codes = new int[4 * 256];
        public readonly int[] Lengths = new int[4 * 256];

        public void Put(int bits, int n) {
            for (var k = n - 1; k >= 0; k--) {
                value = value << 1 | (bits >> k) & 1;
                if (++Count == 8) {
                    Bytes.Add((byte)value);
                    if (value == 0xFF) {
                        Bytes.Add(0);
                    }

                    value = 0;
                    Count = 0;
                }
            }
        }

        public void Symbol(int table, int v) => Put(Codes[table * 256 + v], Lengths[table * 256 + v]);

        public void Amount(int v) {
            var s = Size(v);
            Put(v < 0 ? v + (1 << s) - 1 : v, s);
        }

        public void Pad() {
            while (Count != 0) {
                Put(1, 1);
            }
        }
    }

    static int Size(int v) {
        var size = 0;
        while (Math.Abs(v) >> size != 0) {
            size++;
        }

        return size;
    }

    static void AcFirst(Writer w, int table, ReadOnlySpan<int> block, int ss, int se, int al) {
        var run = 0;
        for (var k = ss; k <= se; k++) {
            var v = block[k];
            var t = Math.Abs(v) >> al;
            if (t == 0) {
                run++;
                continue;
            }

            for (; run > 15; run -= 16) {
                w.Symbol(table, 0xF0);
            }

            var signed = v < 0 ? -t : t;
            w.Symbol(table, run << 4 | Size(signed));
            w.Amount(signed);
            run = 0;
        }

        if (run > 0) {
            w.Symbol(table, 0);
        }
    }

    static void AcRefine(Writer w, int table, ReadOnlySpan<int> block, int ss, int se, int al) {
        var last = -1;
        for (var k = ss; k <= se; k++) {
            if (Math.Abs(block[k]) >> al == 1) {
                last = k;
            }
        }

        var run = 0;
        var pending = new List<int>();
        for (var k = ss; k <= se; k++) {
            var t = Math.Abs(block[k]) >> al;
            if (t == 0) {
                run++;
                continue;
            }

            while (run > 15 && k <= last) {
                w.Symbol(table, 0xF0);
                run -= 16;
                foreach (var b in pending) {
                    w.Put(b, 1);
                }

                pending.Clear();
            }

            if (t > 1) {
                pending.Add(t & 1);
                continue;
            }

            w.Symbol(table, run << 4 | 1);
            w.Put(block[k] < 0 ? 0 : 1, 1);
            foreach (var b in pending) {
                w.Put(b, 1);
            }

            pending.Clear();
            run = 0;
        }

        if (run > 0 || pending.Count > 0) {
            w.Symbol(table, 0);
            foreach (var b in pending) {
                w.Put(b, 1);
            }
        }
    }

    static int Place(int c, int mx, int my, int b) => c == 0 ? ((2 * my + b / 2) * 128 + 2 * mx + b % 2) * 64 : (my * 64 + mx) * 64;

    static byte[] Sample() {
        var tables = Convert.FromHexString(TablesHex);
        var w = new Writer();
        for (var at = 0; at < tables.Length; at += 2 + (tables[at + 2] << 8 | tables[at + 3])) {
            if (tables[at + 1] != 0xC4) {
                continue;
            }

            var table = (tables[at + 4] >> 4) * 2 + (tables[at + 4] & 15);
            int code = 0, k = 0;
            for (var bits = 1; bits <= 16; bits++) {
                for (var j = 0; j < tables[at + 4 + bits]; j++) {
                    var value = tables[at + 21 + k];
                    w.Codes[table * 256 + value] = code;
                    w.Lengths[table * 256 + value] = bits;
                    code++;
                    k++;
                }

                code <<= 1;
            }
        }

        int[] across = [128, 64, 64];
        int[][] planes = [new int[128 * 96 * 64], new int[64 * 48 * 64], new int[64 * 48 * 64]];
        uint state = 1;
        var predictions = new int[3];
        for (var mcu = 0; mcu < 64 * 48; mcu++) {
            int mx = mcu % 64, my = mcu / 64;
            for (var b = 0; b < 6; b++) {
                var c = b < 4 ? 0 : b - 3;
                state = unchecked(state * 1103515245 + 12345);
                var dc = (int)(state >> 16 & 0x7FFF) % 41 - 20 - predictions[c] / 4;
                var place = Place(c, mx, my, b);
                for (var k = 1; k < 64; k++) {
                    state = unchecked(state * 1103515245 + 12345);
                    var r = (int)(state >> 16 & 0x7FFF);
                    var odds = Math.Max(60 - k * 2, 2);
                    var v = 0;
                    if (r % 100 < odds) {
                        var magnitude = 1 + r / 100 % (k < 10 ? 12 : 3);
                        v = (r & 0x4000) != 0 ? magnitude : -magnitude;
                    }

                    planes[c][place + k] = v;
                }

                predictions[c] += dc;
                planes[c][place] = predictions[c];
            }
        }

        var bytes = new List<byte> { 0xFF, 0xD8 };
        bytes.AddRange(tables);
        bytes.AddRange([0xFF, 0xC2, 0, 17, 8, 0x03, 0x00, 0x04, 0x00, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        foreach (var (scan, ss, se, ah, al) in Script) {
            bytes.AddRange([0xFF, 0xDA, 0, (byte)(6 + 2 * scan.Length), (byte)scan.Length]);
            foreach (var c in scan) {
                bytes.AddRange([(byte)(c + 1), (byte)(c == 0 ? 0x00 : 0x11)]);
            }

            bytes.AddRange([(byte)ss, (byte)se, (byte)(ah << 4 | al)]);
            w.Bytes = [];
            if (ss == 0) {
                var last = new int[3];
                for (var mcu = 0; mcu < 64 * 48; mcu++) {
                    for (var b = 0; b < 6; b++) {
                        var c = b < 4 ? 0 : b - 3;
                        var v = planes[c][Place(c, mcu % 64, mcu / 64, b)] >> al;
                        if (ah == 0) {
                            w.Symbol(c == 0 ? 0 : 1, Size(v - last[c]));
                            w.Amount(v - last[c]);
                            last[c] = v;
                        } else {
                            w.Put(v & 1, 1);
                        }
                    }
                }
            } else {
                var c = scan[0];
                for (var block = 0; block < across[c] * across[c] * 3 / 4; block++) {
                    var coefficients = planes[c].AsSpan(block * 64, 64);
                    if (ah == 0) {
                        AcFirst(w, c == 0 ? 2 : 3, coefficients, ss, se, al);
                    } else {
                        AcRefine(w, c == 0 ? 2 : 3, coefficients, ss, se, al);
                    }
                }
            }

            w.Pad();
            bytes.AddRange(w.Bytes);
        }

        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    struct Component {
        public int Id, H, V, Quant, Dc, Ac, Width, Height, Offset, Stride;
        public bool Latched;
    }

    sealed class Decoder(byte[] data) {
        int width, height, hMax = 1, vMax = 1, mcusX, mcusY;
        Component[] components = [];
        readonly int[] quant = new int[256];
        readonly ushort[] fast = new ushort[8 * 512];
        readonly int[] maxCode = new int[8 * 18];
        readonly int[] valueOffset = new int[8 * 18];
        readonly byte[] values = new byte[8 * 256];
        byte[] planes = [];
        short[] coefficients = [];
        int[] latched = [];
        bool progressive;
        int at, count, invented;
        long buffer;

        public byte[] Decode() {
            var pos = 2;
            while (true) {
                while (data[pos] != 0xFF) {
                    pos++;
                }

                while (data[pos] == 0xFF) {
                    pos++;
                }

                var marker = data[pos++];
                if (marker == 0xD9) {
                    break;
                }

                var length = data[pos] << 8 | data[pos + 1];
                var s = data.AsSpan(pos + 2, length - 2);
                var next = pos + length;
                if (marker == 0xC0 || marker == 0xC1 || marker == 0xC2) {
                    progressive = marker == 0xC2;
                    ReadFrame(s);
                } else if (marker == 0xC4) {
                    ReadHuffman(s);
                } else if (marker == 0xDB) {
                    for (var q = 0; q < s.Length; q += 65) {
                        for (var k = 0; k < 64; k++) {
                            quant[(s[q] & 15) * 64 + k] = s[q + 1 + k];
                        }
                    }
                } else if (marker == 0xDA) {
                    pos = DecodeScan(s, next);
                    continue;
                }

                pos = next;
            }

            if (progressive) {
                Finish();
            }

            return Output();
        }

        void ReadFrame(ReadOnlySpan<byte> s) {
            height = s[1] << 8 | s[2];
            width = s[3] << 8 | s[4];
            components = new Component[s[5]];
            for (var i = 0; i < components.Length; i++) {
                components[i] = new Component { Id = s[6 + 3 * i], H = s[7 + 3 * i] >> 4, V = s[7 + 3 * i] & 15, Quant = s[8 + 3 * i] };
                hMax = Math.Max(hMax, components[i].H);
                vMax = Math.Max(vMax, components[i].V);
            }

            mcusX = (width + 8 * hMax - 1) / (8 * hMax);
            mcusY = (height + 8 * vMax - 1) / (8 * vMax);
            var total = 0;
            for (var i = 0; i < components.Length; i++) {
                ref var c = ref components[i];
                c.Width = (width * c.H + hMax - 1) / hMax;
                c.Height = (height * c.V + vMax - 1) / vMax;
                c.Stride = mcusX * c.H * 8;
                c.Offset = total;
                total += c.Stride * mcusY * c.V * 8;
            }

            if (progressive) {
                coefficients = new short[total];
                latched = new int[64 * components.Length];
            } else {
                planes = new byte[total];
            }
        }

        void ReadHuffman(ReadOnlySpan<byte> s) {
            for (var p = 0; p < s.Length;) {
                var table = (s[p] >> 4) * 4 + (s[p] & 15);
                var total = 0;
                for (var i = 0; i < 16; i++) {
                    total += s[p + 1 + i];
                }

                Array.Clear(fast, table * 512, 512);
                int code = 0, k = 0;
                for (var length = 1; length <= 16; length++) {
                    var n = s[p + length];
                    valueOffset[table * 18 + length] = k - code;
                    for (var j = 0; j < n; j++) {
                        var value = s[p + 17 + k];
                        values[table * 256 + k] = value;
                        if (length <= 9) {
                            var first = code << (9 - length);
                            for (var f = 0; f < 1 << (9 - length); f++) {
                                fast[table * 512 + first + f] = (ushort)(length << 8 | value);
                            }
                        }

                        code++;
                        k++;
                    }

                    maxCode[table * 18 + length] = n == 0 ? -1 : code - 1;
                    code <<= 1;
                }

                p += 17 + total;
            }
        }

        void Fill() {
            while (count <= 48) {
                var b = 0;
                if (at < data.Length && data[at] != 0xFF) {
                    b = data[at++];
                } else if (at + 1 < data.Length && data[at + 1] == 0) {
                    b = 0xFF;
                    at += 2;
                } else {
                    invented += 8;
                }

                buffer = (buffer & ((1L << count) - 1)) << 8 | (long)b;
                count += 8;
            }
        }

        int Peek(int n) => (int)((buffer >> (count - n)) & ((1L << n) - 1));

        int Huffman(int table) {
            if (count < 16) {
                Fill();
            }

            int entry = fast[table * 512 + Peek(9)];
            if (entry != 0) {
                count -= entry >> 8;
                return entry & 0xFF;
            }

            for (var length = 10; length <= 16; length++) {
                var code = Peek(length);
                if (code <= maxCode[table * 18 + length]) {
                    count -= length;
                    return values[table * 256 + valueOffset[table * 18 + length] + code];
                }
            }

            throw new InvalidDataException("a Huffman code of none of the table's");
        }

        int Receive(int n) {
            if (n == 0) {
                return 0;
            }

            if (count < n) {
                Fill();
            }

            var v = Peek(n);
            count -= n;
            return v < 1 << (n - 1) ? v - (1 << n) + 1 : v;
        }

        int DecodeScan(ReadOnlySpan<byte> s, int start) {
            int n = s[0];
            var scan = new int[n];
            for (var i = 0; i < n; i++) {
                for (var k = 0; k < components.Length; k++) {
                    if (components[k].Id == s[1 + 2 * i]) {
                        scan[i] = k;
                        components[k].Dc = s[2 + 2 * i] >> 4;
                        components[k].Ac = s[2 + 2 * i] & 15;
                    }
                }
            }

            at = start;
            buffer = 0;
            count = 0;
            invented = 0;
            if (progressive) {
                return DecodeProgressive(scan, s[1 + 2 * n], s[2 + 2 * n], s[3 + 2 * n] >> 4, s[3 + 2 * n] & 15);
            }

            var predictions = new int[n];
            var block = new int[64];
            var work = new int[64];
            for (var my = 0; my < mcusY; my++) {
                for (var mx = 0; mx < mcusX; mx++) {
                    for (var i = 0; i < n; i++) {
                        var c = components[scan[i]];
                        for (var by = 0; by < c.V; by++) {
                            for (var bx = 0; bx < c.H; bx++) {
                                predictions[i] += Receive(Huffman(c.Dc));
                                var q = c.Quant * 64;
                                block[0] = predictions[i] * quant[q];
                                for (var k = 1; k < 64;) {
                                    var rs = Huffman(4 + c.Ac);
                                    int run = rs >> 4, size = rs & 15;
                                    if (size == 0) {
                                        if (run != 15) {
                                            break;
                                        }

                                        k += 16;
                                        continue;
                                    }

                                    k += run;
                                    block[Zigzag[k]] = Receive(size) * quant[q + k];
                                    k++;
                                }

                                Idct(block, work, planes, c.Offset + ((my * c.V + by) * c.Stride + (mx * c.H + bx)) * 8, c.Stride);
                            }
                        }
                    }
                }

                if (invented > count) {
                    throw new InvalidDataException("truncated");
                }
            }

            return at;
        }

        int Take(int n) {
            if (count < n) {
                Fill();
            }

            var v = Peek(n);
            count -= n;
            return v;
        }

        int DecodeProgressive(int[] scan, int ss, int se, int ah, int al) {
            foreach (var i in scan) {
                if (!components[i].Latched) {
                    components[i].Latched = true;
                    for (var k = 0; k < 64; k++) {
                        latched[i * 64 + Zigzag[k]] = quant[components[i].Quant * 64 + k];
                    }
                }
            }

            var n = scan.Length;
            var single = n == 1;
            var first = components[scan[0]];
            var across = single ? (first.Width + 7) / 8 : mcusX;
            var down = single ? (first.Height + 7) / 8 : mcusY;
            var predictions = new int[n];
            var eobRun = 0;
            for (var my = 0; my < down; my++) {
                for (var mx = 0; mx < across; mx++) {
                    for (var i = 0; i < n; i++) {
                        var c = components[scan[i]];
                        int h = single ? 1 : c.H, v = single ? 1 : c.V;
                        for (var by = 0; by < v; by++) {
                            for (var bx = 0; bx < h; bx++) {
                                var at = c.Offset + ((my * v + by) * (c.Stride / 8) + (mx * h + bx)) * 64;
                                if (ss == 0) {
                                    if (ah == 0) {
                                        predictions[i] += Receive(Huffman(c.Dc));
                                        coefficients[at] = (short)(predictions[i] << al);
                                    } else if (Take(1) != 0) {
                                        coefficients[at] |= (short)(1 << al);
                                    }
                                } else if (ah == 0) {
                                    AcFirst(4 + c.Ac, at, ss, se, al, ref eobRun);
                                } else {
                                    AcRefine(4 + c.Ac, at, ss, se, al, ref eobRun);
                                }
                            }
                        }
                    }
                }

                if (invented > count) {
                    throw new InvalidDataException("truncated");
                }
            }

            return this.at;
        }

        void AcFirst(int table, int at, int ss, int se, int al, ref int eobRun) {
            if (eobRun > 0) {
                eobRun--;
                return;
            }

            for (var k = ss; k <= se;) {
                var rs = Huffman(table);
                int run = rs >> 4, s = rs & 15;
                if (s == 0) {
                    if (run != 15) {
                        eobRun = (1 << run) - 1 + (run == 0 ? 0 : Take(run));
                        return;
                    }

                    k += 16;
                    continue;
                }

                k += run;
                if (k > se) {
                    throw new InvalidDataException("a band of more coefficients than its scan's");
                }

                coefficients[at + Zigzag[k]] = (short)(Receive(s) << al);
                k++;
            }
        }

        void AcRefine(int table, int at, int ss, int se, int al, ref int eobRun) {
            var p1 = 1 << al;
            var k = ss;
            if (eobRun == 0) {
                for (; k <= se; k++) {
                    var rs = Huffman(table);
                    int run = rs >> 4, s = rs & 15;
                    if (s != 0) {
                        s = Take(1) != 0 ? p1 : -p1;
                    } else if (run != 15) {
                        eobRun = (1 << run) + (run == 0 ? 0 : Take(run));
                        break;
                    }

                    for (; k <= se; k++) {
                        int place = at + Zigzag[k], coefficient = coefficients[place];
                        if (coefficient != 0) {
                            if (Take(1) != 0 && (coefficient & p1) == 0) {
                                coefficients[place] = (short)(coefficient + (coefficient >= 0 ? p1 : -p1));
                            }
                        } else if (--run < 0) {
                            break;
                        }
                    }

                    if (s != 0) {
                        if (k > se) {
                            throw new InvalidDataException("a band of more coefficients than its scan's");
                        }

                        coefficients[at + Zigzag[k]] = (short)s;
                    }
                }
            }

            if (eobRun > 0) {
                for (; k <= se; k++) {
                    int place = at + Zigzag[k], coefficient = coefficients[place];
                    if (coefficient != 0 && Take(1) != 0 && (coefficient & p1) == 0) {
                        coefficients[place] = (short)(coefficient + (coefficient >= 0 ? p1 : -p1));
                    }
                }

                eobRun--;
            }
        }

        void Finish() {
            planes = new byte[coefficients.Length];
            var block = new int[64];
            var work = new int[64];
            for (var i = 0; i < components.Length; i++) {
                var c = components[i];
                for (var by = 0; by < (c.Height + 7) / 8; by++) {
                    for (var bx = 0; bx < (c.Width + 7) / 8; bx++) {
                        var at = c.Offset + (by * (c.Stride / 8) + bx) * 64;
                        for (var k = 0; k < 64; k++) {
                            block[k] = coefficients[at + k] * latched[i * 64 + k];
                        }

                        Idct(block, work, planes, c.Offset + by * 8 * c.Stride + bx * 8, c.Stride);
                    }
                }
            }

            coefficients = [];
        }

        static byte Clamp(int v) => (byte)(v < 0 ? 0 : v > 255 ? 255 : v);

        static (int, int, int, int) Odd(int a0, int a1, int a2, int a3) {
            var z5 = (a0 + a2 + a1 + a3) * 9633;
            var z1 = (a0 + a3) * -7373;
            var z2 = (a1 + a2) * -20995;
            var z3 = (a0 + a2) * -16069 + z5;
            var z4 = (a1 + a3) * -3196 + z5;
            return (a0 * 2446 + z1 + z3, a1 * 16819 + z2 + z4, a2 * 25172 + z2 + z3, a3 * 12299 + z1 + z4);
        }

        static void Idct(int[] block, int[] work, byte[] output, int at, int stride) {
            for (var col = 0; col < 8; col++) {
                int d0 = block[col], d1 = block[8 + col], d2 = block[16 + col], d3 = block[24 + col];
                int d4 = block[32 + col], d5 = block[40 + col], d6 = block[48 + col], d7 = block[56 + col];
                if ((d1 | d2 | d3 | d4 | d5 | d6 | d7) == 0) {
                    var dc = d0 << 2;
                    for (var k = 0; k < 8; k++) {
                        work[k * 8 + col] = dc;
                    }

                    continue;
                }

                var z1 = (d2 + d6) * 4433;
                var t2 = z1 - d6 * 15137;
                var t3 = z1 + d2 * 6270;
                var t0 = (d0 + d4) << 13;
                var t1 = (d0 - d4) << 13;
                int t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2;
                var (o0, o1, o2, o3) = Odd(d7, d5, d3, d1);
                const int round = 1 << 10;
                work[col] = (t10 + o3 + round) >> 11;
                work[56 + col] = (t10 - o3 + round) >> 11;
                work[8 + col] = (t11 + o2 + round) >> 11;
                work[48 + col] = (t11 - o2 + round) >> 11;
                work[16 + col] = (t12 + o1 + round) >> 11;
                work[40 + col] = (t12 - o1 + round) >> 11;
                work[24 + col] = (t13 + o0 + round) >> 11;
                work[32 + col] = (t13 - o0 + round) >> 11;
            }

            for (var row = 0; row < 8; row++) {
                var w = row * 8;
                var place = at + row * stride;
                var z1 = (work[w + 2] + work[w + 6]) * 4433;
                var t2 = z1 - work[w + 6] * 15137;
                var t3 = z1 + work[w + 2] * 6270;
                var t0 = (work[w] + work[w + 4]) << 13;
                var t1 = (work[w] - work[w + 4]) << 13;
                int t10 = t0 + t3, t13 = t0 - t3, t11 = t1 + t2, t12 = t1 - t2;
                var (o0, o1, o2, o3) = Odd(work[w + 7], work[w + 5], work[w + 3], work[w + 1]);
                const int round = (1 << 17) + (128 << 18);
                output[place] = Clamp((t10 + o3 + round) >> 18);
                output[place + 7] = Clamp((t10 - o3 + round) >> 18);
                output[place + 1] = Clamp((t11 + o2 + round) >> 18);
                output[place + 6] = Clamp((t11 - o2 + round) >> 18);
                output[place + 2] = Clamp((t12 + o1 + round) >> 18);
                output[place + 5] = Clamp((t12 - o1 + round) >> 18);
                output[place + 3] = Clamp((t13 + o0 + round) >> 18);
                output[place + 4] = Clamp((t13 - o0 + round) >> 18);
            }

            Array.Clear(block);
        }

        void Upsample(Component c, int y, Span<byte> target) {
            int hr = hMax / c.H, vr = vMax / c.V, w = c.Width, row = y / vr;
            var at = c.Offset + row * c.Stride;
            if (hr == 1 && vr == 1) {
                planes.AsSpan(at, w).CopyTo(target);
                return;
            }

            if (vr == 2 && hr == 2 && w > 2) {
                var near = planes.AsSpan(at, w);
                var otherRow = y % 2 == 0 ? Math.Max(row - 1, 0) : Math.Min(row + 1, c.Height - 1);
                var other = planes.AsSpan(c.Offset + otherRow * c.Stride, w);
                int last, self = near[0] * 3 + other[0], next = near[1] * 3 + other[1];
                target[0] = (byte)((self * 4 + 8) >> 4);
                target[1] = (byte)((self * 3 + next + 7) >> 4);
                for (var x = 1; x < w - 1; x++) {
                    last = self;
                    self = next;
                    next = near[x + 1] * 3 + other[x + 1];
                    target[2 * x] = (byte)((self * 3 + last + 8) >> 4);
                    target[2 * x + 1] = (byte)((self * 3 + next + 7) >> 4);
                }

                target[2 * w - 2] = (byte)((next * 3 + self + 8) >> 4);
                target[2 * w - 1] = (byte)((next * 4 + 7) >> 4);
                return;
            }

            for (var x = 0; x < w; x++) {
                for (var k = 0; k < hr; k++) {
                    target[x * hr + k] = planes[at + x];
                }
            }
        }

        byte[] Output() {
            var rowLength = mcusX * hMax * 8;
            var rows = new byte[rowLength * 3];
            var pixels = new byte[width * height * 4];
            for (var y = 0; y < height; y++) {
                for (var c = 0; c < 3; c++) {
                    Upsample(components[c], y, rows.AsSpan(c * rowLength, rowLength));
                }

                var line = pixels.AsSpan(y * width * 4, width * 4);
                for (var x = 0; x < width; x++) {
                    int luma = rows[x], cb = rows[rowLength + x] - 128, cr = rows[2 * rowLength + x] - 128;
                    line[4 * x] = Clamp(luma + ((91881 * cr + 32768) >> 16));
                    line[4 * x + 1] = Clamp(luma + ((-22554 * cb + 32768 - 46802 * cr) >> 16));
                    line[4 * x + 2] = Clamp(luma + ((116130 * cb + 32768) >> 16));
                    line[4 * x + 3] = 255;
                }
            }

            return pixels;
        }
    }
}
