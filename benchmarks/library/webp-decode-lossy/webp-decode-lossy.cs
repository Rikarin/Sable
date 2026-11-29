using System.Buffers.Binary;

// A lossy WebP (VP8) of 512 by 384, of cwebp -q 80, decoded four times to
// RGBA. .NET's own library has no WebP decoder, so this is the decoder written
// as Sable's is: libwebp's boolean decoder, the coefficients with their
// probabilities, intra prediction in a work buffer of rows of 32, the inverse
// WHT and DCT, the loop filters, and libwebp's fancy upsampling and YUV to RGB.
// The file is the same base64 as Sable's program decodes.
[Benchmark("library/webp-decode-lossy")]
static class LibraryWebpDecodeLossy {
    static readonly string[] Sample = {
    // sample start
    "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",
    "MwAAAA==",
    // sample end
    };

    public static Func<string> Setup() {
        var bytes = Convert.FromBase64String(string.Concat(Sample));
        return () => Run(bytes);
    }

    static string Run(byte[] bytes) {
        long check = 0;
        for (var round = 0; round < 4; round++) {
            var pixels = Decode(bytes);
            for (var i = 0; i < pixels.Length / 4; i += 97) {
                check += pixels[i * 4] + pixels[i * 4 + 1] + pixels[i * 4 + 2] + pixels[i * 4 + 3];
            }
        }

        return $"{check}";
    }

    static byte[] Decode(byte[] bytes) {
        if (bytes.Length < 20 || BinaryPrimitives.ReadUInt32BigEndian(bytes) != 0x52494646 || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)) != 0x57454250) {
            throw new InvalidDataException("RIFF");
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(12)) != 0x56503820) {
            throw new InvalidDataException("VP8");
        }

        var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16));
        var argb = new Vp8Decoder(new ReadOnlyMemory<byte>(bytes, 20, size)).Decode(out var width, out var height);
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

    struct BoolReader {
        readonly ReadOnlyMemory<byte> memory;
        int at;
        ulong value;
        int bits;
        int range;
        public bool Eof;

        public BoolReader(ReadOnlyMemory<byte> data) {
            memory = data;
            at = 0;
            value = 0;
            bits = -8;
            range = 254;
            Eof = false;
            Load();
        }

        void Load() {
            var data = memory.Span;
            if (at + 8 <= data.Length) {
                value = value << 56 | BinaryPrimitives.ReadUInt64BigEndian(data.Slice(at)) >> 8;
                at += 7;
                bits += 56;
            } else if (at < data.Length) {
                value = value << 8 | data[at];
                at += 1;
                bits += 8;
            } else if (!Eof) {
                value <<= 8;
                bits += 8;
                Eof = true;
            } else {
                bits = 0;
            }
        }

        public int Bit(int prob) {
            if (bits < 0) {
                Load();
            }

            var r = range;
            var pos = bits;
            var split = (r * prob) >> 8;
            var v = (int)(uint)(value >> pos);
            var b = 0;
            if (v > split) {
                r -= split;
                value -= (ulong)(split + 1) << pos;
                b = 1;
            } else {
                r = split + 1;
            }

            var shift = System.Numerics.BitOperations.LeadingZeroCount((uint)r) - 24;
            r <<= shift;
            bits -= shift;
            range = r - 1;
            return b;
        }

        public int Signed(int v) {
            if (bits < 0) {
                Load();
            }

            var pos = bits;
            var split = range >> 1;
            var value32 = (int)(uint)(value >> pos);
            var mask = value32 > split ? -1 : 0;
            bits -= 1;
            range = ((range + mask) | 1) & 0xFF;
            value -= (ulong)((split + 1) & mask) << pos;
            return (v ^ mask) - mask;
        }

        public int Literal(int n) {
            var v = 0;
            while (n > 0) {
                n--;
                v |= Bit(0x80) << n;
            }

            return v;
        }

        public int SignedLiteral(int n) {
            var v = Literal(n);
            return Bit(0x80) == 1 ? -v : v;
        }
    }

    struct FilterInfo {
        public int Limit;
        public int Inner;
        public int Hev;
        public bool InnerEdges;
    }

    static readonly int[] Zigzag = { 0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15 };
    static readonly int[] Bands = { 0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7, 0 };
    static readonly int[] CatProbs = { 173, 148, 140, 0, 176, 155, 140, 135, 0, 180, 157, 141, 134, 130, 0, 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129, 0 };
    static readonly int[] CatStarts = { 0, 4, 9, 15 };
    static readonly int[] ModeTree = { 0, 1, -1, 2, -2, 3, 4, 6, -3, 5, -4, -5, -6, 7, -7, 8, -8, -9 };
    const int Bps = 32;
    const int YOff = 40;
    const int UOff = 584;
    const int VOff = 600;

    sealed class Vp8Decoder {
        readonly ReadOnlyMemory<byte> data;
        int width;
        int height;
        int mbw;
        int mbh;
        BoolReader first;
        BoolReader[] parts = Array.Empty<BoolReader>();
        bool useSegment;
        bool updateMap;
        bool absoluteDelta = true;
        readonly int[] quantizer = new int[4];
        readonly int[] filterStrength = new int[4];
        readonly int[] segmentProbs = { 255, 255, 255 };
        int filterType;
        readonly FilterInfo[] filters = new FilterInfo[8];
        readonly int[] dq = new int[24];
        readonly int[] probs = new int[2244];
        bool useSkip;
        int skipProb;

        public Vp8Decoder(ReadOnlyMemory<byte> data) {
            this.data = data;
        }

        public uint[] Decode(out int width, out int height) {
            ReadHeaders();
            width = this.width;
            height = this.height;
            DecodeFrame(out var y, out var u, out var v);
            var yStride = mbw * 16;
            var uvStride = mbw * 8;
            var argb = new uint[width * height];
            FancyRow(argb, 0, y, 0, u, v, 0, 0, width);
            var row = 1;
            while (row + 1 < height) {
                var top = (row >> 1) * uvStride;
                var bottom = top + uvStride;
                FancyRow(argb, row * width, y, row * yStride, u, v, top, bottom, width);
                FancyRow(argb, (row + 1) * width, y, (row + 1) * yStride, u, v, bottom, top, width);
                row += 2;
            }

            if ((height & 1) == 0 && height > 1) {
                var last = ((height - 1) >> 1) * uvStride;
                FancyRow(argb, (height - 1) * width, y, (height - 1) * yStride, u, v, last, last, width);
            }

            return argb;
        }

        void ReadHeaders() {
            var d = data.Span;
            if (d.Length < 10) {
                throw new InvalidDataException("truncated");
            }

            var bits = d[0] | d[1] << 8 | d[2] << 16;
            if ((bits & 1) != 0 || (bits >> 4 & 1) == 0 || (bits >> 1 & 7) > 3) {
                throw new InvalidDataException("frame");
            }

            var partitionLength = bits >> 5;
            if (d[3] != 0x9D || d[4] != 0x01 || d[5] != 0x2A) {
                throw new InvalidDataException("start code");
            }

            width = (d[6] | d[7] << 8) & 0x3FFF;
            height = (d[8] | d[9] << 8) & 0x3FFF;
            mbw = (width + 15) >> 4;
            mbh = (height + 15) >> 4;
            if (partitionLength > d.Length - 10) {
                throw new InvalidDataException("truncated");
            }

            first = new BoolReader(data.Slice(10, partitionLength));
            first.Bit(0x80);
            first.Bit(0x80);
            ReadSegmentHeader();
            ReadFilterHeader();
            var at = 10 + partitionLength;
            var last = (1 << first.Literal(2)) - 1;
            var size = d.Length - at;
            if (size < 3 * last) {
                throw new InvalidDataException("truncated");
            }

            var start = at + 3 * last;
            var left = size - 3 * last;
            parts = new BoolReader[last + 1];
            for (var p = 0; p < last; p++) {
                var psize = d[at + 3 * p] | d[at + 3 * p + 1] << 8 | d[at + 3 * p + 2] << 16;
                if (psize > left) {
                    psize = left;
                }

                parts[p] = new BoolReader(data.Slice(start, psize));
                start += psize;
                left -= psize;
            }

            parts[last] = new BoolReader(data.Slice(start));
            if (start >= d.Length) {
                throw new InvalidDataException("truncated");
            }

            ReadQuantizers();
            first.Bit(0x80);
            ReadProbabilities();
        }

        void ReadSegmentHeader() {
            useSegment = first.Bit(0x80) == 1;
            if (!useSegment) {
                return;
            }

            updateMap = first.Bit(0x80) == 1;
            if (first.Bit(0x80) == 1) {
                absoluteDelta = first.Bit(0x80) == 1;
                for (var s = 0; s < 4; s++) {
                    quantizer[s] = first.Bit(0x80) == 1 ? first.SignedLiteral(7) : 0;
                }

                for (var s = 0; s < 4; s++) {
                    filterStrength[s] = first.Bit(0x80) == 1 ? first.SignedLiteral(6) : 0;
                }
            }

            if (updateMap) {
                for (var s = 0; s < 3; s++) {
                    segmentProbs[s] = first.Bit(0x80) == 1 ? first.Literal(8) : 255;
                }
            }
        }

        void ReadFilterHeader() {
            var simple = first.Bit(0x80) == 1;
            var level = first.Literal(6);
            var sharpness = first.Literal(3);
            var useLfDelta = first.Bit(0x80) == 1;
            var refLfDelta = new int[4];
            var modeLfDelta = new int[4];
            if (useLfDelta && first.Bit(0x80) == 1) {
                for (var i = 0; i < 4; i++) {
                    if (first.Bit(0x80) == 1) {
                        refLfDelta[i] = first.SignedLiteral(6);
                    }
                }

                for (var i = 0; i < 4; i++) {
                    if (first.Bit(0x80) == 1) {
                        modeLfDelta[i] = first.SignedLiteral(6);
                    }
                }
            }

            filterType = level == 0 ? 0 : (simple ? 1 : 2);
            if (filterType == 0) {
                return;
            }

            for (var s = 0; s < 4; s++) {
                var b = level;
                if (useSegment) {
                    b = filterStrength[s];
                    if (!absoluteDelta) {
                        b += level;
                    }
                }

                for (var i4x4 = 0; i4x4 < 2; i4x4++) {
                    var info = new FilterInfo();
                    var l = b;
                    if (useLfDelta) {
                        l += refLfDelta[0];
                        if (i4x4 == 1) {
                            l += modeLfDelta[0];
                        }
                    }

                    l = l < 0 ? 0 : (l > 63 ? 63 : l);
                    if (l > 0) {
                        var inner = l;
                        if (sharpness > 0) {
                            inner >>= sharpness > 4 ? 2 : 1;
                            if (inner > 9 - sharpness) {
                                inner = 9 - sharpness;
                            }
                        }

                        if (inner < 1) {
                            inner = 1;
                        }

                        info.Inner = inner;
                        info.Limit = 2 * l + inner;
                        info.Hev = l >= 40 ? 2 : (l >= 15 ? 1 : 0);
                    }

                    info.InnerEdges = i4x4 == 1;
                    filters[2 * s + i4x4] = info;
                }
            }
        }

        static int Clamp(int v, int most) => v < 0 ? 0 : (v > most ? most : v);

        void ReadQuantizers() {
            var b = first.Literal(7);
            var y1dc = first.Bit(0x80) == 1 ? first.SignedLiteral(4) : 0;
            var y2dc = first.Bit(0x80) == 1 ? first.SignedLiteral(4) : 0;
            var y2ac = first.Bit(0x80) == 1 ? first.SignedLiteral(4) : 0;
            var uvdc = first.Bit(0x80) == 1 ? first.SignedLiteral(4) : 0;
            var uvac = first.Bit(0x80) == 1 ? first.SignedLiteral(4) : 0;
            for (var s = 0; s < 4; s++) {
                var q = b;
                if (useSegment) {
                    q = quantizer[s] + (absoluteDelta ? 0 : b);
                }

                dq[6 * s] = DcTable[Clamp(q + y1dc, 127)];
                dq[6 * s + 1] = AcTable[Clamp(q, 127)];
                dq[6 * s + 2] = DcTable[Clamp(q + y2dc, 127)] * 2;
                var y2 = (AcTable[Clamp(q + y2ac, 127)] * 101581) >> 16;
                dq[6 * s + 3] = y2 < 8 ? 8 : y2;
                dq[6 * s + 4] = DcTable[Clamp(q + uvdc, 117)];
                dq[6 * s + 5] = AcTable[Clamp(q + uvac, 127)];
            }
        }

        void ReadProbabilities() {
            var read = new int[1056];
            for (var i = 0; i < 1056; i++) {
                read[i] = first.Bit(CoeffUpdateProbs[i]) == 1 ? first.Literal(8) : DefaultCoeffProbs[i];
            }

            for (var t = 0; t < 4; t++) {
                for (var n = 0; n < 17; n++) {
                    for (var c = 0; c < 3; c++) {
                        var to = ((t * 17 + n) * 3 + c) * 11;
                        var from = ((t * 8 + Bands[n]) * 3 + c) * 11;
                        for (var p = 0; p < 11; p++) {
                            probs[to + p] = read[from + p];
                        }
                    }
                }
            }

            useSkip = first.Bit(0x80) == 1;
            if (useSkip) {
                skipProb = first.Literal(8);
            }
        }

        void DecodeFrame(out byte[] y, out byte[] u, out byte[] v) {
            var yStride = mbw * 16;
            var uvStride = mbw * 8;
            y = new byte[yStride * mbh * 16];
            u = new byte[uvStride * mbh * 8];
            v = new byte[uvStride * mbh * 8];
            var work = new byte[Bps * 26];
            var tops = new byte[mbw * 32];
            var intraTop = new int[mbw * 4];
            var nzTop = new int[mbw];
            var nzDcTop = new int[mbw];
            var intraLeft = new int[4];
            var modes = new int[16];
            var dc = new short[16];
            var tmp = new int[16];
            var coeffs = new short[384];
            var rowFilters = new FilterInfo[mbw];
            var partsMask = parts.Length - 1;
            for (var mbY = 0; mbY < mbh; mbY++) {
                var tokens = parts[mbY & partsMask];
                var nzLeft = 0;
                var nzDcLeft = 0;
                Array.Clear(intraLeft);
                StartRow(work, mbY);
                for (var mbX = 0; mbX < mbw; mbX++) {
                    var segment = 0;
                    if (updateMap) {
                        segment = first.Bit(segmentProbs[0]) == 0 ? first.Bit(segmentProbs[1]) : first.Bit(segmentProbs[2]) + 2;
                    }

                    var skip = useSkip && first.Bit(skipProb) == 1;
                    var is4x4 = first.Bit(145) == 0;
                    if (!is4x4) {
                        var ymode = first.Bit(156) == 1 ? (first.Bit(128) == 1 ? 1 : 3) : (first.Bit(163) == 1 ? 2 : 0);
                        modes[0] = ymode;
                        for (var i = 0; i < 4; i++) {
                            intraTop[4 * mbX + i] = ymode;
                            intraLeft[i] = ymode;
                        }
                    } else {
                        for (var row = 0; row < 4; row++) {
                            var ymode = intraLeft[row];
                            for (var col = 0; col < 4; col++) {
                                var prob = (intraTop[4 * mbX + col] * 10 + ymode) * 9;
                                var i = ModeTree[first.Bit(ModeProbs[prob])];
                                while (i > 0) {
                                    i = ModeTree[2 * i + first.Bit(ModeProbs[prob + i])];
                                }

                                ymode = -i;
                                intraTop[4 * mbX + col] = ymode;
                                modes[4 * row + col] = ymode;
                            }

                            intraLeft[row] = ymode;
                        }
                    }

                    var uvMode = first.Bit(142) == 0 ? 0 : (first.Bit(114) == 0 ? 2 : (first.Bit(183) == 1 ? 1 : 3));
                    var nonZeroY = 0;
                    var nonZeroUV = 0;
                    var allZero = true;
                    if (!skip) {
                        Array.Clear(coeffs);
                        var q = 6 * segment;
                        var firstCoeff = 0;
                        var acType = 3;
                        if (!is4x4) {
                            Array.Clear(dc);
                            var ctx = nzDcTop[mbX] + nzDcLeft;
                            var nz = Coefficients(ref tokens, probs, 1, ctx, dq[q + 2], dq[q + 3], 0, dc, 0);
                            var flag = nz > 0 ? 1 : 0;
                            nzDcTop[mbX] = flag;
                            nzDcLeft = flag;
                            if (nz > 1) {
                                InverseWht(dc, coeffs, tmp);
                            } else {
                                var dc0 = (short)((dc[0] + 3) >> 3);
                                for (var i = 0; i < 16; i++) {
                                    coeffs[16 * i] = dc0;
                                }
                            }

                            firstCoeff = 1;
                            acType = 0;
                        }

                        var tnz = nzTop[mbX] & 0x0F;
                        var lnz = nzLeft & 0x0F;
                        for (var by = 0; by < 4; by++) {
                            var l = lnz & 1;
                            var codes = 0;
                            for (var bx = 0; bx < 4; bx++) {
                                var ctx = l + (tnz & 1);
                                var b = 16 * (4 * by + bx);
                                var nz = Coefficients(ref tokens, probs, acType, ctx, dq[q], dq[q + 1], firstCoeff, coeffs, b);
                                l = nz > firstCoeff ? 1 : 0;
                                tnz = (tnz >> 1) | (l << 7);
                                codes = codes << 2 | (nz > 3 ? 3 : (nz > 1 ? 2 : (coeffs[b] != 0 ? 1 : 0)));
                            }

                            tnz >>= 4;
                            lnz = (lnz >> 1) | (l << 7);
                            nonZeroY = nonZeroY << 8 | codes;
                        }

                        var outTop = tnz;
                        var outLeft = lnz >> 4;
                        for (var ch = 0; ch < 4; ch += 2) {
                            var codes = 0;
                            tnz = nzTop[mbX] >> (4 + ch);
                            lnz = nzLeft >> (4 + ch);
                            for (var by = 0; by < 2; by++) {
                                var l = lnz & 1;
                                for (var bx = 0; bx < 2; bx++) {
                                    var ctx = l + (tnz & 1);
                                    var b = 256 + 16 * (2 * ch + 2 * by + bx);
                                    var nz = Coefficients(ref tokens, probs, 2, ctx, dq[q + 4], dq[q + 5], 0, coeffs, b);
                                    l = nz > 0 ? 1 : 0;
                                    tnz = (tnz >> 1) | (l << 3);
                                    codes = codes << 2 | (nz > 3 ? 3 : (nz > 1 ? 2 : (coeffs[b] != 0 ? 1 : 0)));
                                }

                                tnz >>= 2;
                                lnz = (lnz >> 1) | (l << 5);
                            }

                            nonZeroUV |= codes << (4 * ch);
                            outTop |= (tnz << 4) << ch;
                            outLeft |= (lnz & 0xF0) << ch;
                        }

                        nzTop[mbX] = outTop;
                        nzLeft = outLeft;
                        allZero = nonZeroY == 0 && nonZeroUV == 0;
                    } else {
                        nzTop[mbX] = 0;
                        nzLeft = 0;
                        if (!is4x4) {
                            nzDcTop[mbX] = 0;
                            nzDcLeft = 0;
                        }
                    }

                    if (tokens.Eof) {
                        throw new InvalidDataException("truncated");
                    }

                    if (filterType > 0) {
                        var info = filters[2 * segment + (is4x4 ? 1 : 0)];
                        info.InnerEdges = info.InnerEdges || !allZero;
                        rowFilters[mbX] = info;
                    }

                    Reconstruct(work, tmp, tops, mbX, mbY, is4x4, modes, uvMode, coeffs, nonZeroY, nonZeroUV);
                    var yAt = mbY * 16 * yStride + mbX * 16;
                    for (var j = 0; j < 16; j++) {
                        var from = YOff + j * Bps;
                        var to = yAt + j * yStride;
                        for (var i = 0; i < 16; i++) {
                            y[to + i] = work[from + i];
                        }
                    }

                    var uvAt = mbY * 8 * uvStride + mbX * 8;
                    for (var j = 0; j < 8; j++) {
                        var to = uvAt + j * uvStride;
                        for (var i = 0; i < 8; i++) {
                            u[to + i] = work[UOff + j * Bps + i];
                            v[to + i] = work[VOff + j * Bps + i];
                        }
                    }
                }

                if (first.Eof) {
                    throw new InvalidDataException("truncated");
                }

                parts[mbY & partsMask] = tokens;
                if (filterType > 0) {
                    for (var mbX = 0; mbX < mbw; mbX++) {
                        FilterMacroblock(y, u, v, yStride, uvStride, mbX, mbY, rowFilters[mbX]);
                    }
                }
            }
        }

        static void StartRow(byte[] work, int mbY) {
            for (var j = 0; j < 16; j++) {
                work[YOff + j * Bps - 1] = 129;
            }

            for (var j = 0; j < 8; j++) {
                work[UOff + j * Bps - 1] = 129;
                work[VOff + j * Bps - 1] = 129;
            }

            if (mbY > 0) {
                work[YOff - Bps - 1] = 129;
                work[UOff - Bps - 1] = 129;
                work[VOff - Bps - 1] = 129;
            } else {
                for (var i = 0; i < 21; i++) {
                    work[YOff - Bps - 1 + i] = 127;
                }

                for (var i = 0; i < 9; i++) {
                    work[UOff - Bps - 1 + i] = 127;
                    work[VOff - Bps - 1 + i] = 127;
                }
            }
        }

        void Reconstruct(byte[] work, int[] tmp, byte[] tops, int mbX, int mbY, bool is4x4, int[] modes, int uvMode, short[] coeffs, int nonZeroY, int nonZeroUV) {
            if (mbX > 0) {
                for (var j = -1; j < 16; j++) {
                    var at = YOff + j * Bps;
                    for (var k = 0; k < 4; k++) {
                        work[at - 4 + k] = work[at + 12 + k];
                    }
                }

                for (var j = -1; j < 8; j++) {
                    var uu = UOff + j * Bps;
                    var vv = VOff + j * Bps;
                    for (var k = 0; k < 4; k++) {
                        work[uu - 4 + k] = work[uu + 4 + k];
                        work[vv - 4 + k] = work[vv + 4 + k];
                    }
                }
            }

            var top = 32 * mbX;
            if (mbY > 0) {
                for (var i = 0; i < 16; i++) {
                    work[YOff - Bps + i] = tops[top + i];
                }

                for (var i = 0; i < 8; i++) {
                    work[UOff - Bps + i] = tops[top + 16 + i];
                    work[VOff - Bps + i] = tops[top + 24 + i];
                }
            }

            var bits = nonZeroY;
            if (is4x4) {
                var topRight = YOff - Bps + 16;
                if (mbY > 0) {
                    for (var k = 0; k < 4; k++) {
                        work[topRight + k] = mbX >= mbw - 1 ? tops[top + 15] : tops[top + 32 + k];
                    }
                }

                for (var r = 1; r < 4; r++) {
                    for (var k = 0; k < 4; k++) {
                        work[topRight + 4 * r * Bps + k] = work[topRight + k];
                    }
                }

                for (var n = 0; n < 16; n++) {
                    var at = YOff + (n >> 2) * 4 * Bps + (n & 3) * 4;
                    Predict4(work, at, modes[n]);
                    AddTransform(work, tmp, at, coeffs, 16 * n, bits >> 30 & 3);
                    bits <<= 2;
                }
            } else {
                Predict16(work, YOff, CheckMode(mbX, mbY, modes[0]), 16);
                if (bits != 0) {
                    for (var n = 0; n < 16; n++) {
                        var at = YOff + (n >> 2) * 4 * Bps + (n & 3) * 4;
                        AddTransform(work, tmp, at, coeffs, 16 * n, bits >> 30 & 3);
                        bits <<= 2;
                    }
                }
            }

            var uvPred = CheckMode(mbX, mbY, uvMode);
            Predict16(work, UOff, uvPred, 8);
            Predict16(work, VOff, uvPred, 8);
            for (var n = 0; n < 4; n++) {
                var off = (n >> 1) * 4 * Bps + (n & 1) * 4;
                AddTransform(work, tmp, UOff + off, coeffs, 256 + 16 * n, nonZeroUV >> (6 - 2 * n) & 3);
                AddTransform(work, tmp, VOff + off, coeffs, 320 + 16 * n, nonZeroUV >> (14 - 2 * n) & 3);
            }

            if (mbY < mbh - 1) {
                for (var i = 0; i < 16; i++) {
                    tops[top + i] = work[YOff + 15 * Bps + i];
                }

                for (var i = 0; i < 8; i++) {
                    tops[top + 16 + i] = work[UOff + 7 * Bps + i];
                    tops[top + 24 + i] = work[VOff + 7 * Bps + i];
                }
            }
        }

        void FilterMacroblock(byte[] y, byte[] u, byte[] v, int yStride, int uvStride, int mbX, int mbY, FilterInfo info) {
            var limit = info.Limit;
            if (limit == 0) {
                return;
            }

            var yAt = mbY * 16 * yStride + mbX * 16;
            if (filterType == 1) {
                if (mbX > 0) {
                    SimpleFilter(y, yAt, 1, yStride, 16, limit + 4);
                }

                if (info.InnerEdges) {
                    for (var k = 1; k < 4; k++) {
                        SimpleFilter(y, yAt + 4 * k, 1, yStride, 16, limit);
                    }
                }

                if (mbY > 0) {
                    SimpleFilter(y, yAt, yStride, 1, 16, limit + 4);
                }

                if (info.InnerEdges) {
                    for (var k = 1; k < 4; k++) {
                        SimpleFilter(y, yAt + 4 * k * yStride, yStride, 1, 16, limit);
                    }
                }

                return;
            }

            var uvAt = mbY * 8 * uvStride + mbX * 8;
            var inner = info.Inner;
            var hev = info.Hev;
            if (mbX > 0) {
                EdgeFilter(y, yAt, 1, yStride, 16, limit + 4, inner, hev, true);
                EdgeFilter(u, uvAt, 1, uvStride, 8, limit + 4, inner, hev, true);
                EdgeFilter(v, uvAt, 1, uvStride, 8, limit + 4, inner, hev, true);
            }

            if (info.InnerEdges) {
                for (var k = 1; k < 4; k++) {
                    EdgeFilter(y, yAt + 4 * k, 1, yStride, 16, limit, inner, hev, false);
                }

                EdgeFilter(u, uvAt + 4, 1, uvStride, 8, limit, inner, hev, false);
                EdgeFilter(v, uvAt + 4, 1, uvStride, 8, limit, inner, hev, false);
            }

            if (mbY > 0) {
                EdgeFilter(y, yAt, yStride, 1, 16, limit + 4, inner, hev, true);
                EdgeFilter(u, uvAt, uvStride, 1, 8, limit + 4, inner, hev, true);
                EdgeFilter(v, uvAt, uvStride, 1, 8, limit + 4, inner, hev, true);
            }

            if (info.InnerEdges) {
                for (var k = 1; k < 4; k++) {
                    EdgeFilter(y, yAt + 4 * k * yStride, yStride, 1, 16, limit, inner, hev, false);
                }

                EdgeFilter(u, uvAt + 4 * uvStride, uvStride, 1, 8, limit, inner, hev, false);
                EdgeFilter(v, uvAt + 4 * uvStride, uvStride, 1, 8, limit, inner, hev, false);
            }
        }
    }

    static int CheckMode(int mbX, int mbY, int mode) {
        if (mode == 0) {
            if (mbX == 0) {
                return mbY == 0 ? 6 : 5;
            }

            return mbY == 0 ? 4 : 0;
        }

        return mode;
    }

    static int LargeValue(ref BoolReader br, int[] probs, int p) {
        if (br.Bit(probs[p + 3]) == 0) {
            if (br.Bit(probs[p + 4]) == 0) {
                return 2;
            }

            return 3 + br.Bit(probs[p + 5]);
        }

        if (br.Bit(probs[p + 6]) == 0) {
            if (br.Bit(probs[p + 7]) == 0) {
                return 5 + br.Bit(159);
            }

            var v7 = 7 + 2 * br.Bit(165);
            return v7 + br.Bit(145);
        }

        var bit1 = br.Bit(probs[p + 8]);
        var bit0 = br.Bit(probs[p + 9 + bit1]);
        var cat = 2 * bit1 + bit0;
        var v = 0;
        var k = CatStarts[cat];
        while (CatProbs[k] != 0) {
            v += v + br.Bit(CatProbs[k]);
            k++;
        }

        return v + 3 + (8 << cat);
    }

    static int Coefficients(ref BoolReader br, int[] probs, int kind, int ctx, int dc, int ac, int first, short[] block, int b) {
        var typeBase = kind * 17;
        var n = first;
        var p = ((typeBase + n) * 3 + ctx) * 11;
        while (n < 16) {
            if (br.Bit(probs[p]) == 0) {
                return n;
            }

            while (br.Bit(probs[p + 1]) == 0) {
                n++;
                if (n == 16) {
                    return 16;
                }

                p = (typeBase + n) * 33;
            }

            var v = 1;
            if (br.Bit(probs[p + 2]) == 0) {
                p = (typeBase + n + 1) * 33 + 11;
            } else {
                v = LargeValue(ref br, probs, p);
                p = (typeBase + n + 1) * 33 + 22;
            }

            block[b + Zigzag[n]] = unchecked((short)(br.Signed(v) * (n > 0 ? ac : dc)));
            n++;
        }

        return 16;
    }

    static void InverseWht(short[] input, short[] block, int[] tmp) {
        for (var i = 0; i < 4; i++) {
            var a0 = input[i] + input[12 + i];
            var a1 = input[4 + i] + input[8 + i];
            var a2 = input[4 + i] - input[8 + i];
            var a3 = input[i] - input[12 + i];
            tmp[i] = a0 + a1;
            tmp[8 + i] = a0 - a1;
            tmp[4 + i] = a3 + a2;
            tmp[12 + i] = a3 - a2;
        }

        for (var i = 0; i < 4; i++) {
            var dc = tmp[4 * i] + 3;
            var a0 = dc + tmp[4 * i + 3];
            var a1 = tmp[4 * i + 1] + tmp[4 * i + 2];
            var a2 = tmp[4 * i + 1] - tmp[4 * i + 2];
            var a3 = dc - tmp[4 * i + 3];
            block[64 * i] = unchecked((short)((a0 + a1) >> 3));
            block[64 * i + 16] = unchecked((short)((a3 + a2) >> 3));
            block[64 * i + 32] = unchecked((short)((a0 - a1) >> 3));
            block[64 * i + 48] = unchecked((short)((a3 - a2) >> 3));
        }
    }

    static byte Clip8(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));

    static int Mul1(int a) => ((a * 20091) >> 16) + a;

    static int Mul2(int a) => (a * 35468) >> 16;

    static void AddTransform(byte[] work, int[] tmp, int at, short[] coeffs, int from, int kind) {
        if (kind == 0) {
            return;
        }

        if (kind == 1) {
            var dc = (coeffs[from] + 4) >> 3;
            for (var j = 0; j < 4; j++) {
                for (var i = 0; i < 4; i++) {
                    var p = at + j * Bps + i;
                    work[p] = Clip8(work[p] + dc);
                }
            }

            return;
        }

        for (var i = 0; i < 4; i++) {
            int c0 = coeffs[from + i], c4 = coeffs[from + 4 + i], c8 = coeffs[from + 8 + i], c12 = coeffs[from + 12 + i];
            var a = c0 + c8;
            var b = c0 - c8;
            var c = Mul2(c4) - Mul1(c12);
            var d = Mul1(c4) + Mul2(c12);
            tmp[4 * i] = a + d;
            tmp[4 * i + 1] = b + c;
            tmp[4 * i + 2] = b - c;
            tmp[4 * i + 3] = a - d;
        }

        for (var i = 0; i < 4; i++) {
            var dc = tmp[i] + 4;
            var a = dc + tmp[8 + i];
            var b = dc - tmp[8 + i];
            var c = Mul2(tmp[4 + i]) - Mul1(tmp[12 + i]);
            var d = Mul1(tmp[4 + i]) + Mul2(tmp[12 + i]);
            var row = at + i * Bps;
            work[row] = Clip8(work[row] + ((a + d) >> 3));
            work[row + 1] = Clip8(work[row + 1] + ((b + c) >> 3));
            work[row + 2] = Clip8(work[row + 2] + ((b - c) >> 3));
            work[row + 3] = Clip8(work[row + 3] + ((a - d) >> 3));
        }
    }

    static void Predict16(byte[] work, int at, int mode, int size) {
        var shift = size == 16 ? 4 : 3;
        var fill = -1;
        switch (mode) {
            case 0: {
                var dc = size;
                for (var j = 0; j < size; j++) {
                    dc += work[at - 1 + j * Bps] + work[at + j - Bps];
                }

                fill = dc >> (shift + 1);
                break;
            }
            case 4: {
                var dc = size >> 1;
                for (var j = 0; j < size; j++) {
                    dc += work[at - 1 + j * Bps];
                }

                fill = dc >> shift;
                break;
            }
            case 5: {
                var dc = size >> 1;
                for (var i = 0; i < size; i++) {
                    dc += work[at + i - Bps];
                }

                fill = dc >> shift;
                break;
            }
            case 6:
                fill = 0x80;
                break;
            case 1:
                TrueMotion(work, at, size);
                break;
            case 2:
                for (var j = 0; j < size; j++) {
                    for (var i = 0; i < size; i++) {
                        work[at + j * Bps + i] = work[at - Bps + i];
                    }
                }

                break;
            default:
                for (var j = 0; j < size; j++) {
                    var left = work[at + j * Bps - 1];
                    for (var i = 0; i < size; i++) {
                        work[at + j * Bps + i] = left;
                    }
                }

                break;
        }

        if (fill >= 0) {
            for (var j = 0; j < size; j++) {
                for (var i = 0; i < size; i++) {
                    work[at + j * Bps + i] = (byte)fill;
                }
            }
        }
    }

    static void TrueMotion(byte[] work, int at, int size) {
        var corner = work[at - Bps - 1];
        for (var j = 0; j < size; j++) {
            var left = work[at + j * Bps - 1] - corner;
            for (var i = 0; i < size; i++) {
                work[at + j * Bps + i] = Clip8(work[at - Bps + i] + left);
            }
        }
    }

    static byte Avg3(int a, int b, int c) => (byte)((a + 2 * b + c + 2) >> 2);

    static byte Avg2(int a, int b) => (byte)((a + b + 1) >> 1);

    static void Put(byte[] w, int at, int x, int y, byte v) => w[at + x + y * Bps] = v;

    static void Predict4(byte[] w, int at, int mode) {
        const int s = Bps;
        var top = at - s;
        int x = w[top - 1], a = w[top], b = w[top + 1], c = w[top + 2], d = w[top + 3];
        int e = w[top + 4], f = w[top + 5], g = w[top + 6], h = w[top + 7];
        int i = w[at - 1], j = w[at + s - 1], k = w[at + 2 * s - 1], l = w[at + 3 * s - 1];
        switch (mode) {
            case 0: {
                var dc = (byte)((a + b + c + d + i + j + k + l + 4) >> 3);
                for (var r = 0; r < 4; r++) {
                    for (var q = 0; q < 4; q++) {
                        w[at + r * s + q] = dc;
                    }
                }

                break;
            }
            case 1:
                TrueMotion(w, at, 4);
                break;
            case 2: {
                byte v0 = Avg3(x, a, b), v1 = Avg3(a, b, c), v2 = Avg3(b, c, d), v3 = Avg3(c, d, e);
                for (var r = 0; r < 4; r++) {
                    w[at + r * s] = v0;
                    w[at + r * s + 1] = v1;
                    w[at + r * s + 2] = v2;
                    w[at + r * s + 3] = v3;
                }

                break;
            }
            case 3: {
                byte r0 = Avg3(x, i, j), r1 = Avg3(i, j, k), r2 = Avg3(j, k, l), r3 = Avg3(k, l, l);
                for (var q = 0; q < 4; q++) {
                    w[at + q] = r0;
                    w[at + s + q] = r1;
                    w[at + 2 * s + q] = r2;
                    w[at + 3 * s + q] = r3;
                }

                break;
            }
            case 4:
                Put(w, at, 0, 3, Avg3(j, k, l));
                Put(w, at, 1, 3, Avg3(i, j, k)); Put(w, at, 0, 2, Avg3(i, j, k));
                Put(w, at, 2, 3, Avg3(x, i, j)); Put(w, at, 1, 2, Avg3(x, i, j)); Put(w, at, 0, 1, Avg3(x, i, j));
                Put(w, at, 3, 3, Avg3(a, x, i)); Put(w, at, 2, 2, Avg3(a, x, i)); Put(w, at, 1, 1, Avg3(a, x, i)); Put(w, at, 0, 0, Avg3(a, x, i));
                Put(w, at, 3, 2, Avg3(b, a, x)); Put(w, at, 2, 1, Avg3(b, a, x)); Put(w, at, 1, 0, Avg3(b, a, x));
                Put(w, at, 3, 1, Avg3(c, b, a)); Put(w, at, 2, 0, Avg3(c, b, a));
                Put(w, at, 3, 0, Avg3(d, c, b));
                break;
            case 5:
                Put(w, at, 0, 0, Avg2(x, a)); Put(w, at, 1, 2, Avg2(x, a));
                Put(w, at, 1, 0, Avg2(a, b)); Put(w, at, 2, 2, Avg2(a, b));
                Put(w, at, 2, 0, Avg2(b, c)); Put(w, at, 3, 2, Avg2(b, c));
                Put(w, at, 3, 0, Avg2(c, d));
                Put(w, at, 0, 3, Avg3(k, j, i));
                Put(w, at, 0, 2, Avg3(j, i, x));
                Put(w, at, 0, 1, Avg3(i, x, a)); Put(w, at, 1, 3, Avg3(i, x, a));
                Put(w, at, 1, 1, Avg3(x, a, b)); Put(w, at, 2, 3, Avg3(x, a, b));
                Put(w, at, 2, 1, Avg3(a, b, c)); Put(w, at, 3, 3, Avg3(a, b, c));
                Put(w, at, 3, 1, Avg3(b, c, d));
                break;
            case 6:
                Put(w, at, 0, 0, Avg3(a, b, c));
                Put(w, at, 1, 0, Avg3(b, c, d)); Put(w, at, 0, 1, Avg3(b, c, d));
                Put(w, at, 2, 0, Avg3(c, d, e)); Put(w, at, 1, 1, Avg3(c, d, e)); Put(w, at, 0, 2, Avg3(c, d, e));
                Put(w, at, 3, 0, Avg3(d, e, f)); Put(w, at, 2, 1, Avg3(d, e, f)); Put(w, at, 1, 2, Avg3(d, e, f)); Put(w, at, 0, 3, Avg3(d, e, f));
                Put(w, at, 3, 1, Avg3(e, f, g)); Put(w, at, 2, 2, Avg3(e, f, g)); Put(w, at, 1, 3, Avg3(e, f, g));
                Put(w, at, 3, 2, Avg3(f, g, h)); Put(w, at, 2, 3, Avg3(f, g, h));
                Put(w, at, 3, 3, Avg3(g, h, h));
                break;
            case 7:
                Put(w, at, 0, 0, Avg2(a, b));
                Put(w, at, 1, 0, Avg2(b, c)); Put(w, at, 0, 2, Avg2(b, c));
                Put(w, at, 2, 0, Avg2(c, d)); Put(w, at, 1, 2, Avg2(c, d));
                Put(w, at, 3, 0, Avg2(d, e)); Put(w, at, 2, 2, Avg2(d, e));
                Put(w, at, 0, 1, Avg3(a, b, c));
                Put(w, at, 1, 1, Avg3(b, c, d)); Put(w, at, 0, 3, Avg3(b, c, d));
                Put(w, at, 2, 1, Avg3(c, d, e)); Put(w, at, 1, 3, Avg3(c, d, e));
                Put(w, at, 3, 1, Avg3(d, e, f)); Put(w, at, 2, 3, Avg3(d, e, f));
                Put(w, at, 3, 2, Avg3(e, f, g));
                Put(w, at, 3, 3, Avg3(f, g, h));
                break;
            case 8:
                Put(w, at, 0, 0, Avg2(i, x)); Put(w, at, 2, 1, Avg2(i, x));
                Put(w, at, 0, 1, Avg2(j, i)); Put(w, at, 2, 2, Avg2(j, i));
                Put(w, at, 0, 2, Avg2(k, j)); Put(w, at, 2, 3, Avg2(k, j));
                Put(w, at, 0, 3, Avg2(l, k));
                Put(w, at, 3, 0, Avg3(a, b, c));
                Put(w, at, 2, 0, Avg3(x, a, b));
                Put(w, at, 1, 0, Avg3(i, x, a)); Put(w, at, 3, 1, Avg3(i, x, a));
                Put(w, at, 1, 1, Avg3(j, i, x)); Put(w, at, 3, 2, Avg3(j, i, x));
                Put(w, at, 1, 2, Avg3(k, j, i)); Put(w, at, 3, 3, Avg3(k, j, i));
                Put(w, at, 1, 3, Avg3(l, k, j));
                break;
            default:
                Put(w, at, 0, 0, Avg2(i, j));
                Put(w, at, 2, 0, Avg2(j, k)); Put(w, at, 0, 1, Avg2(j, k));
                Put(w, at, 2, 1, Avg2(k, l)); Put(w, at, 0, 2, Avg2(k, l));
                Put(w, at, 1, 0, Avg3(i, j, k));
                Put(w, at, 3, 0, Avg3(j, k, l)); Put(w, at, 1, 1, Avg3(j, k, l));
                Put(w, at, 3, 1, Avg3(k, l, l)); Put(w, at, 1, 2, Avg3(k, l, l));
                Put(w, at, 3, 2, (byte)l); Put(w, at, 2, 2, (byte)l); Put(w, at, 0, 3, (byte)l);
                Put(w, at, 1, 3, (byte)l); Put(w, at, 2, 3, (byte)l); Put(w, at, 3, 3, (byte)l);
                break;
        }
    }

    static int Sclip1(int v) => v < -128 ? -128 : (v > 127 ? 127 : v);

    static int Sclip2(int v) => v < -16 ? -16 : (v > 15 ? 15 : v);

    static void Filter2(byte[] px, int p, int step) {
        int p1 = px[p - 2 * step], p0 = px[p - step], q0 = px[p], q1 = px[p + step];
        var a = 3 * (q0 - p0) + Sclip1(p1 - q1);
        var a1 = Sclip2((a + 4) >> 3);
        var a2 = Sclip2((a + 3) >> 3);
        px[p - step] = Clip8(p0 + a2);
        px[p] = Clip8(q0 - a1);
    }

    static void SimpleFilter(byte[] px, int at, int step, int along, int count, int thresh) {
        var thresh2 = 2 * thresh + 1;
        for (var n = 0; n < count; n++) {
            var p = at + n * along;
            int p1 = px[p - 2 * step], p0 = px[p - step], q0 = px[p], q1 = px[p + step];
            if (4 * Math.Abs(p0 - q0) + Math.Abs(p1 - q1) <= thresh2) {
                Filter2(px, p, step);
            }
        }
    }

    static void EdgeFilter(byte[] px, int at, int step, int along, int count, int thresh, int inner, int hevThresh, bool macroblock) {
        var thresh2 = 2 * thresh + 1;
        for (var n = 0; n < count; n++) {
            var p = at + n * along;
            int p3 = px[p - 4 * step], p2 = px[p - 3 * step], p1 = px[p - 2 * step], p0 = px[p - step];
            int q0 = px[p], q1 = px[p + step], q2 = px[p + 2 * step], q3 = px[p + 3 * step];
            if (4 * Math.Abs(p0 - q0) + Math.Abs(p1 - q1) > thresh2) {
                continue;
            }

            if (Math.Abs(p3 - p2) > inner || Math.Abs(p2 - p1) > inner || Math.Abs(p1 - p0) > inner || Math.Abs(q3 - q2) > inner || Math.Abs(q2 - q1) > inner || Math.Abs(q1 - q0) > inner) {
                continue;
            }

            if (Math.Abs(p1 - p0) > hevThresh || Math.Abs(q1 - q0) > hevThresh) {
                Filter2(px, p, step);
            } else if (macroblock) {
                var a = Sclip1(3 * (q0 - p0) + Sclip1(p1 - q1));
                var a1 = (27 * a + 63) >> 7;
                var a2 = (18 * a + 63) >> 7;
                var a3 = (9 * a + 63) >> 7;
                px[p - 3 * step] = Clip8(p2 + a3);
                px[p - 2 * step] = Clip8(p1 + a2);
                px[p - step] = Clip8(p0 + a1);
                px[p] = Clip8(q0 - a1);
                px[p + step] = Clip8(q1 - a2);
                px[p + 2 * step] = Clip8(q2 - a3);
            } else {
                var a = 3 * (q0 - p0);
                var a1 = Sclip2((a + 4) >> 3);
                var a2 = Sclip2((a + 3) >> 3);
                var a3 = (a1 + 1) >> 1;
                px[p - 2 * step] = Clip8(p1 + a3);
                px[p - step] = Clip8(p0 + a2);
                px[p] = Clip8(q0 - a1);
                px[p + step] = Clip8(q1 - a3);
            }
        }
    }

    static uint YuvClip(int v) => (v & ~16383) == 0 ? (uint)(v >> 6) : (v < 0 ? 0u : 255u);

    static uint YuvToArgb(int y, int u, int v) {
        var yy = (y * 19077) >> 8;
        var r = YuvClip(yy + ((v * 26149) >> 8) - 14234);
        var g = YuvClip(yy - ((u * 6419) >> 8) - ((v * 13320) >> 8) + 8708);
        var b = YuvClip(yy + ((u * 33050) >> 8) - 17685);
        return 0xFF000000 | r << 16 | g << 8 | b;
    }

    static void FancyRow(uint[] argb, int outAt, byte[] y, int yAt, byte[] u, byte[] v, int near, int far, int width) {
        var lastPair = (width - 1) >> 1;
        int nu = u[near], nv = v[near], fu = u[far], fv = v[far];
        argb[outAt] = YuvToArgb(y[yAt], (3 * nu + fu + 2) >> 2, (3 * nv + fv + 2) >> 2);
        for (var x = 1; x <= lastPair; x++) {
            int tu = u[near + x], tv = v[near + x], cu = u[far + x], cv = v[far + x];
            var avgU = nu + tu + fu + cu + 8;
            var avgV = nv + tv + fv + cv + 8;
            var aU = (avgU + 2 * (tu + fu)) >> 3;
            var bU = (avgU + 2 * (nu + cu)) >> 3;
            var aV = (avgV + 2 * (tv + fv)) >> 3;
            var bV = (avgV + 2 * (nv + cv)) >> 3;
            argb[outAt + 2 * x - 1] = YuvToArgb(y[yAt + 2 * x - 1], (aU + nu) >> 1, (aV + nv) >> 1);
            argb[outAt + 2 * x] = YuvToArgb(y[yAt + 2 * x], (bU + tu) >> 1, (bV + tv) >> 1);
            nu = tu;
            nv = tv;
            fu = cu;
            fv = cv;
        }

        if ((width & 1) == 0) {
            argb[outAt + width - 1] = YuvToArgb(y[yAt + width - 1], (3 * nu + fu + 2) >> 2, (3 * nv + fv + 2) >> 2);
        }
    }

    static readonly int[] DcTable = {
        4, 5, 6, 7, 8, 9, 10, 10, 11, 12, 13, 14, 15, 16, 17, 17,
        18, 19, 20, 20, 21, 21, 22, 22, 23, 23, 24, 25, 25, 26, 27, 28,
        29, 30, 31, 32, 33, 34, 35, 36, 37, 37, 38, 39, 40, 41, 42, 43,
        44, 45, 46, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58,
        59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74,
        75, 76, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89,
        91, 93, 95, 96, 98, 100, 101, 102, 104, 106, 108, 110, 112, 114, 116, 118,
        122, 124, 126, 128, 130, 132, 134, 136, 138, 140, 143, 145, 148, 151, 154, 157,
    };

    static readonly int[] AcTable = {
        4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19,
        20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35,
        36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51,
        52, 53, 54, 55, 56, 57, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76,
        78, 80, 82, 84, 86, 88, 90, 92, 94, 96, 98, 100, 102, 104, 106, 108,
        110, 112, 114, 116, 119, 122, 125, 128, 131, 134, 137, 140, 143, 146, 149, 152,
        155, 158, 161, 164, 167, 170, 173, 177, 181, 185, 189, 193, 197, 201, 205, 209,
        213, 217, 221, 225, 229, 234, 239, 245, 249, 254, 259, 264, 269, 274, 279, 284,
    };

    static readonly int[] DefaultCoeffProbs = {
        128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
        128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
        128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
        253, 136, 254, 255, 228, 219, 128, 128, 128, 128, 128,
        189, 129, 242, 255, 227, 213, 255, 219, 128, 128, 128,
        106, 126, 227, 252, 214, 209, 255, 255, 128, 128, 128,
        1, 98, 248, 255, 236, 226, 255, 255, 128, 128, 128,
        181, 133, 238, 254, 221, 234, 255, 154, 128, 128, 128,
        78, 134, 202, 247, 198, 180, 255, 219, 128, 128, 128,
        1, 185, 249, 255, 243, 255, 128, 128, 128, 128, 128,
        184, 150, 247, 255, 236, 224, 128, 128, 128, 128, 128,
        77, 110, 216, 255, 236, 230, 128, 128, 128, 128, 128,
        1, 101, 251, 255, 241, 255, 128, 128, 128, 128, 128,
        170, 139, 241, 252, 236, 209, 255, 255, 128, 128, 128,
        37, 116, 196, 243, 228, 255, 255, 255, 128, 128, 128,
        1, 204, 254, 255, 245, 255, 128, 128, 128, 128, 128,
        207, 160, 250, 255, 238, 128, 128, 128, 128, 128, 128,
        102, 103, 231, 255, 211, 171, 128, 128, 128, 128, 128,
        1, 152, 252, 255, 240, 255, 128, 128, 128, 128, 128,
        177, 135, 243, 255, 234, 225, 128, 128, 128, 128, 128,
        80, 129, 211, 255, 194, 224, 128, 128, 128, 128, 128,
        1, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        246, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        255, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
        198, 35, 237, 223, 193, 187, 162, 160, 145, 155, 62,
        131, 45, 198, 221, 172, 176, 220, 157, 252, 221, 1,
        68, 47, 146, 208, 149, 167, 221, 162, 255, 223, 128,
        1, 149, 241, 255, 221, 224, 255, 255, 128, 128, 128,
        184, 141, 234, 253, 222, 220, 255, 199, 128, 128, 128,
        81, 99, 181, 242, 176, 190, 249, 202, 255, 255, 128,
        1, 129, 232, 253, 214, 197, 242, 196, 255, 255, 128,
        99, 121, 210, 250, 201, 198, 255, 202, 128, 128, 128,
        23, 91, 163, 242, 170, 187, 247, 210, 255, 255, 128,
        1, 200, 246, 255, 234, 255, 128, 128, 128, 128, 128,
        109, 178, 241, 255, 231, 245, 255, 255, 128, 128, 128,
        44, 130, 201, 253, 205, 192, 255, 255, 128, 128, 128,
        1, 132, 239, 251, 219, 209, 255, 165, 128, 128, 128,
        94, 136, 225, 251, 218, 190, 255, 255, 128, 128, 128,
        22, 100, 174, 245, 186, 161, 255, 199, 128, 128, 128,
        1, 182, 249, 255, 232, 235, 128, 128, 128, 128, 128,
        124, 143, 241, 255, 227, 234, 128, 128, 128, 128, 128,
        35, 77, 181, 251, 193, 211, 255, 205, 128, 128, 128,
        1, 157, 247, 255, 236, 231, 255, 255, 128, 128, 128,
        121, 141, 235, 255, 225, 227, 255, 255, 128, 128, 128,
        45, 99, 188, 251, 195, 217, 255, 224, 128, 128, 128,
        1, 1, 251, 255, 213, 255, 128, 128, 128, 128, 128,
        203, 1, 248, 255, 255, 128, 128, 128, 128, 128, 128,
        137, 1, 177, 255, 224, 255, 128, 128, 128, 128, 128,
        253, 9, 248, 251, 207, 208, 255, 192, 128, 128, 128,
        175, 13, 224, 243, 193, 185, 249, 198, 255, 255, 128,
        73, 17, 171, 221, 161, 179, 236, 167, 255, 234, 128,
        1, 95, 247, 253, 212, 183, 255, 255, 128, 128, 128,
        239, 90, 244, 250, 211, 209, 255, 255, 128, 128, 128,
        155, 77, 195, 248, 188, 195, 255, 255, 128, 128, 128,
        1, 24, 239, 251, 218, 219, 255, 205, 128, 128, 128,
        201, 51, 219, 255, 196, 186, 128, 128, 128, 128, 128,
        69, 46, 190, 239, 201, 218, 255, 228, 128, 128, 128,
        1, 191, 251, 255, 255, 128, 128, 128, 128, 128, 128,
        223, 165, 249, 255, 213, 255, 128, 128, 128, 128, 128,
        141, 124, 248, 255, 255, 128, 128, 128, 128, 128, 128,
        1, 16, 248, 255, 255, 128, 128, 128, 128, 128, 128,
        190, 36, 230, 255, 236, 255, 128, 128, 128, 128, 128,
        149, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        1, 226, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        247, 192, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        240, 128, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        1, 134, 252, 255, 255, 128, 128, 128, 128, 128, 128,
        213, 62, 250, 255, 255, 128, 128, 128, 128, 128, 128,
        55, 93, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
        128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
        128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
        202, 24, 213, 235, 186, 191, 220, 160, 240, 175, 255,
        126, 38, 182, 232, 169, 184, 228, 174, 255, 187, 128,
        61, 46, 138, 219, 151, 178, 240, 170, 255, 216, 128,
        1, 112, 230, 250, 199, 191, 247, 159, 255, 255, 128,
        166, 109, 228, 252, 211, 215, 255, 174, 128, 128, 128,
        39, 77, 162, 232, 172, 180, 245, 178, 255, 255, 128,
        1, 52, 220, 246, 198, 199, 249, 220, 255, 255, 128,
        124, 74, 191, 243, 183, 193, 250, 221, 255, 255, 128,
        24, 71, 130, 219, 154, 170, 243, 182, 255, 255, 128,
        1, 182, 225, 249, 219, 240, 255, 224, 128, 128, 128,
        149, 150, 226, 252, 216, 205, 255, 171, 128, 128, 128,
        28, 108, 170, 242, 183, 194, 254, 223, 255, 255, 128,
        1, 81, 230, 252, 204, 203, 255, 192, 128, 128, 128,
        123, 102, 209, 247, 188, 196, 255, 233, 128, 128, 128,
        20, 95, 153, 243, 164, 173, 255, 203, 128, 128, 128,
        1, 222, 248, 255, 216, 213, 128, 128, 128, 128, 128,
        168, 175, 246, 252, 235, 205, 255, 255, 128, 128, 128,
        47, 116, 215, 255, 211, 212, 255, 255, 128, 128, 128,
        1, 121, 236, 253, 212, 214, 255, 255, 128, 128, 128,
        141, 84, 213, 252, 201, 202, 255, 219, 128, 128, 128,
        42, 80, 160, 240, 162, 185, 255, 205, 128, 128, 128,
        1, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        244, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        238, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
    };

    static readonly int[] CoeffUpdateProbs = {
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        176, 246, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        223, 241, 252, 255, 255, 255, 255, 255, 255, 255, 255,
        249, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 244, 252, 255, 255, 255, 255, 255, 255, 255, 255,
        234, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 246, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        239, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        254, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 248, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        251, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        251, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        254, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 254, 253, 255, 254, 255, 255, 255, 255, 255, 255,
        250, 255, 254, 255, 254, 255, 255, 255, 255, 255, 255,
        254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        217, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        225, 252, 241, 253, 255, 255, 254, 255, 255, 255, 255,
        234, 250, 241, 250, 253, 255, 253, 254, 255, 255, 255,
        255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        223, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        238, 253, 254, 254, 255, 255, 255, 255, 255, 255, 255,
        255, 248, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        249, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        247, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        252, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 254, 253, 255, 255, 255, 255, 255, 255, 255, 255,
        250, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        186, 251, 250, 255, 255, 255, 255, 255, 255, 255, 255,
        234, 251, 244, 254, 255, 255, 255, 255, 255, 255, 255,
        251, 251, 243, 253, 254, 255, 254, 255, 255, 255, 255,
        255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        236, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        251, 253, 253, 254, 254, 255, 255, 255, 255, 255, 255,
        255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        254, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        248, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        250, 254, 252, 254, 255, 255, 255, 255, 255, 255, 255,
        248, 254, 249, 253, 255, 255, 255, 255, 255, 255, 255,
        255, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
        246, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
        252, 254, 251, 254, 254, 255, 255, 255, 255, 255, 255,
        255, 254, 252, 255, 255, 255, 255, 255, 255, 255, 255,
        248, 254, 253, 255, 255, 255, 255, 255, 255, 255, 255,
        253, 255, 254, 254, 255, 255, 255, 255, 255, 255, 255,
        255, 251, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        245, 251, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        253, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 251, 253, 255, 255, 255, 255, 255, 255, 255, 255,
        252, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 252, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        249, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 253, 255, 255, 255, 255, 255, 255, 255, 255,
        250, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
    };

    static readonly int[] ModeProbs = {
        231, 120, 48, 89, 115, 113, 120, 152, 112,
        152, 179, 64, 126, 170, 118, 46, 70, 95,
        175, 69, 143, 80, 85, 82, 72, 155, 103,
        56, 58, 10, 171, 218, 189, 17, 13, 152,
        114, 26, 17, 163, 44, 195, 21, 10, 173,
        121, 24, 80, 195, 26, 62, 44, 64, 85,
        144, 71, 10, 38, 171, 213, 144, 34, 26,
        170, 46, 55, 19, 136, 160, 33, 206, 71,
        63, 20, 8, 114, 114, 208, 12, 9, 226,
        81, 40, 11, 96, 182, 84, 29, 16, 36,
        134, 183, 89, 137, 98, 101, 106, 165, 148,
        72, 187, 100, 130, 157, 111, 32, 75, 80,
        66, 102, 167, 99, 74, 62, 40, 234, 128,
        41, 53, 9, 178, 241, 141, 26, 8, 107,
        74, 43, 26, 146, 73, 166, 49, 23, 157,
        65, 38, 105, 160, 51, 52, 31, 115, 128,
        104, 79, 12, 27, 217, 255, 87, 17, 7,
        87, 68, 71, 44, 114, 51, 15, 186, 23,
        47, 41, 14, 110, 182, 183, 21, 17, 194,
        66, 45, 25, 102, 197, 189, 23, 18, 22,
        88, 88, 147, 150, 42, 46, 45, 196, 205,
        43, 97, 183, 117, 85, 38, 35, 179, 61,
        39, 53, 200, 87, 26, 21, 43, 232, 171,
        56, 34, 51, 104, 114, 102, 29, 93, 77,
        39, 28, 85, 171, 58, 165, 90, 98, 64,
        34, 22, 116, 206, 23, 34, 43, 166, 73,
        107, 54, 32, 26, 51, 1, 81, 43, 31,
        68, 25, 106, 22, 64, 171, 36, 225, 114,
        34, 19, 21, 102, 132, 188, 16, 76, 124,
        62, 18, 78, 95, 85, 57, 50, 48, 51,
        193, 101, 35, 159, 215, 111, 89, 46, 111,
        60, 148, 31, 172, 219, 228, 21, 18, 111,
        112, 113, 77, 85, 179, 255, 38, 120, 114,
        40, 42, 1, 196, 245, 209, 10, 25, 109,
        88, 43, 29, 140, 166, 213, 37, 43, 154,
        61, 63, 30, 155, 67, 45, 68, 1, 209,
        100, 80, 8, 43, 154, 1, 51, 26, 71,
        142, 78, 78, 16, 255, 128, 34, 197, 171,
        41, 40, 5, 102, 211, 183, 4, 1, 221,
        51, 50, 17, 168, 209, 192, 23, 25, 82,
        138, 31, 36, 171, 27, 166, 38, 44, 229,
        67, 87, 58, 169, 82, 115, 26, 59, 179,
        63, 59, 90, 180, 59, 166, 93, 73, 154,
        40, 40, 21, 116, 143, 209, 34, 39, 175,
        47, 15, 16, 183, 34, 223, 49, 45, 183,
        46, 17, 33, 183, 6, 98, 15, 32, 183,
        57, 46, 22, 24, 128, 1, 54, 17, 37,
        65, 32, 73, 115, 28, 128, 23, 128, 205,
        40, 3, 9, 115, 51, 192, 18, 6, 223,
        87, 37, 9, 115, 59, 77, 64, 21, 47,
        104, 55, 44, 218, 9, 54, 53, 130, 226,
        64, 90, 70, 205, 40, 41, 23, 26, 57,
        54, 57, 112, 184, 5, 41, 38, 166, 213,
        30, 34, 26, 133, 152, 116, 10, 32, 134,
        39, 19, 53, 221, 26, 114, 32, 73, 255,
        31, 9, 65, 234, 2, 15, 1, 118, 73,
        75, 32, 12, 51, 192, 255, 160, 43, 51,
        88, 31, 35, 67, 102, 85, 55, 186, 85,
        56, 21, 23, 111, 59, 205, 45, 37, 192,
        55, 38, 70, 124, 73, 102, 1, 34, 98,
        125, 98, 42, 88, 104, 85, 117, 175, 82,
        95, 84, 53, 89, 128, 100, 113, 101, 45,
        75, 79, 123, 47, 51, 128, 81, 171, 1,
        57, 17, 5, 71, 102, 57, 53, 41, 49,
        38, 33, 13, 121, 57, 73, 26, 1, 85,
        41, 10, 67, 138, 77, 110, 90, 47, 114,
        115, 21, 2, 10, 102, 255, 166, 23, 6,
        101, 29, 16, 10, 85, 128, 101, 196, 26,
        57, 18, 10, 102, 102, 213, 34, 20, 43,
        117, 20, 15, 36, 163, 128, 68, 1, 26,
        102, 61, 71, 37, 34, 53, 31, 243, 192,
        69, 60, 71, 38, 73, 119, 28, 222, 37,
        68, 45, 128, 34, 1, 47, 11, 245, 171,
        62, 17, 19, 70, 146, 85, 55, 62, 70,
        37, 43, 37, 154, 100, 163, 85, 160, 1,
        63, 9, 92, 136, 28, 64, 32, 201, 85,
        75, 15, 9, 9, 64, 255, 184, 119, 16,
        86, 6, 28, 5, 64, 255, 25, 248, 1,
        56, 8, 17, 132, 137, 255, 55, 116, 128,
        58, 15, 20, 82, 135, 57, 26, 121, 40,
        164, 50, 31, 137, 154, 133, 25, 35, 218,
        51, 103, 44, 131, 131, 123, 31, 6, 158,
        86, 40, 64, 135, 148, 224, 45, 183, 128,
        22, 26, 17, 131, 240, 154, 14, 1, 209,
        45, 16, 21, 91, 64, 222, 7, 1, 197,
        56, 21, 39, 155, 60, 138, 23, 102, 213,
        83, 12, 13, 54, 192, 255, 68, 47, 28,
        85, 26, 85, 85, 128, 128, 32, 146, 171,
        18, 11, 7, 63, 144, 171, 4, 4, 246,
        35, 27, 10, 146, 174, 171, 12, 26, 128,
        190, 80, 35, 99, 180, 80, 126, 54, 45,
        85, 126, 47, 87, 176, 51, 41, 20, 32,
        101, 75, 128, 139, 118, 146, 116, 128, 85,
        56, 41, 15, 176, 236, 85, 37, 9, 62,
        71, 30, 17, 119, 118, 255, 17, 18, 138,
        101, 38, 60, 138, 55, 70, 43, 26, 142,
        146, 36, 19, 30, 171, 255, 97, 27, 20,
        138, 45, 61, 62, 219, 1, 81, 188, 64,
        32, 41, 20, 117, 151, 142, 20, 21, 163,
        112, 19, 12, 61, 195, 128, 48, 4, 24,
    };
}
