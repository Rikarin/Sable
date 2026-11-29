using System.Buffers.Binary;

// The CFF table that font-outline's "cff" case reads, made as its Sable side
// makes it, and Sable.Drawing's reader of it (Font+Cff.sb) written in C#:
// the INDEXes and DICTs checked, the Private DICTs, FDArray and FDSelect
// read, and a glyph's Type 2 charstring run to lines and cubics, its stack
// of 48 and its subroutines 10 deep.
static class CffSample {
    static void Put16(List<byte> b, int v) {
        b.Add((byte)((v >> 8) & 0xFF));
        b.Add((byte)(v & 0xFF));
    }

    static void Put32(List<byte> b, int v) {
        Put16(b, (v >> 16) & 0xFFFF);
        Put16(b, v & 0xFFFF);
    }

    static void PutNumber(List<byte> b, int v) {
        if (v >= -107 && v <= 107) {
            b.Add((byte)(v + 139));
        } else if (v >= 108 && v <= 1131) {
            b.Add((byte)(((v - 108) >> 8) + 247));
            b.Add((byte)((v - 108) & 0xFF));
        } else if (v >= -1131 && v <= -108) {
            b.Add((byte)(((-v - 108) >> 8) + 251));
            b.Add((byte)((-v - 108) & 0xFF));
        } else {
            b.Add(28);
            Put16(b, v & 0xFFFF);
        }
    }

    static void PutIndex(List<byte> b, List<List<byte>> items) {
        Put16(b, items.Count);
        if (items.Count == 0) return;
        b.Add(4);
        var offset = 1;
        Put32(b, offset);
        foreach (var item in items) {
            offset += item.Count;
            Put32(b, offset);
        }
        foreach (var item in items) b.AddRange(item);
    }

    static void Put5(List<byte> b, int v) {
        b.Add(29);
        Put32(b, v);
    }

    /// The CFF table of `count` glyphs, as font-outline.sb's makeCff.
    public static List<byte> Make(int count) {
        uint state = 7;
        int Next() {
            state = unchecked(state * 1103515245 + 12345);
            return (int)(state >> 16);
        }
        var gsubrs = new List<List<byte>>();
        var subrs = new List<List<byte>>();
        for (var i = 0; i < 8; i++) {
            var g = new List<byte>();
            for (var k = 0; k < 4; k++) PutNumber(g, Next() % 200 - 100);
            g.Add(5);
            g.Add(11);
            gsubrs.Add(g);
            var l = new List<byte>();
            for (var k = 0; k < 6; k++) PutNumber(l, Next() % 200 - 100);
            l.Add(8);
            l.Add(11);
            subrs.Add(l);
        }
        var glyphs = new List<List<byte>>();
        for (var g = 0; g < count; g++) {
            var s = new List<byte>();
            if (g > 0) {
                foreach (var v in new[] { 10, 20, 30, 40 }) PutNumber(s, v);
                s.Add(18);
                PutNumber(s, 50);
                PutNumber(s, 60);
                s.Add(23);
                s.Add(19);
                s.Add(0xE0);
                var contours = 1 + Next() % 3;
                for (var c = 0; c < contours; c++) {
                    PutNumber(s, Next() % 3000 - 1500);
                    PutNumber(s, Next() % 3000 - 1500);
                    s.Add(21);
                    var steps = 4 + Next() % 8;
                    for (var k = 0; k < steps; k++) {
                        var kind = Next() % 5;
                        if (kind == 3 || kind == 4) {
                            PutNumber(s, Next() % 8 - 107);
                            s.Add((byte)(kind == 3 ? 10 : 29));
                            continue;
                        }
                        var operands = kind == 0 ? 2 : (kind == 1 ? 6 : 4);
                        for (var o = 0; o < operands; o++) PutNumber(s, Next() % 400 - 200);
                        s.Add((byte)(kind == 0 ? 5 : (kind == 1 ? 8 : 31)));
                    }
                }
            }
            s.Add(14);
            glyphs.Add(s);
        }
        var gsubrIndex = new List<byte>();
        PutIndex(gsubrIndex, gsubrs);
        var charStrings = new List<byte>();
        PutIndex(charStrings, glyphs);
        var charStringsAt = 4 + 16 + 28 + 2 + gsubrIndex.Count;
        var privateAt = charStringsAt + charStrings.Count;
        var top = new List<byte>();
        Put5(top, charStringsAt);
        top.Add(17);
        Put5(top, 6);
        Put5(top, privateAt);
        top.Add(18);
        var cff = new List<byte> { 1, 0, 4, 4 };
        PutIndex(cff, [[0x42, 0x65, 0x6E, 0x63, 0x68]]);
        PutIndex(cff, [top]);
        PutIndex(cff, []);
        cff.AddRange(gsubrIndex);
        cff.AddRange(charStrings);
        Put5(cff, 6);
        cff.Add(19);
        PutIndex(cff, subrs);
        return cff;
    }

    struct Index {
        public int Count, OffSize, OffsetsAt, DataBase, End;

        public Index(byte[] bytes, int at, int limit) {
            if (at < 0 || at + 2 > limit) throw new FontSample.Malformed("truncated");
            Count = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at));
            OffSize = 1;
            if (Count == 0) {
                OffsetsAt = at + 2;
                DataBase = at + 1;
                End = at + 2;
                return;
            }
            if (at + 3 > limit) throw new FontSample.Malformed("truncated");
            OffSize = bytes[at + 2];
            if (OffSize < 1 || OffSize > 4) throw new FontSample.Malformed("offsize");
            OffsetsAt = at + 3;
            var offsetsEnd = OffsetsAt + (Count + 1) * OffSize;
            if (offsetsEnd > limit) throw new FontSample.Malformed("truncated");
            DataBase = offsetsEnd - 1;
            End = 0;
            var first = Offset(bytes, 0);
            var last = Offset(bytes, Count);
            if (first != 1 || last < 1) throw new FontSample.Malformed("offsets");
            if (last > limit - DataBase) throw new FontSample.Malformed("truncated");
            End = DataBase + last;
        }

        public readonly int Offset(byte[] bytes, int i) {
            var at = OffsetsAt + i * OffSize;
            var v = 0;
            for (var k = 0; k < OffSize; k++) v = v << 8 | bytes[at + k];
            return v;
        }

        public readonly (int, int) Item(byte[] bytes, int i) {
            var a = Offset(bytes, i);
            var b = Offset(bytes, i + 1);
            if (a < 1 || a > b || DataBase + b > End) throw new FontSample.Malformed("offsets");
            return (DataBase + a, DataBase + b);
        }
    }

    sealed class Dict {
        readonly List<int> operators = new();
        readonly List<int> starts = new();
        readonly List<double> operands = new();

        public Dict(byte[] bytes, int start, int end) {
            var at = start;
            var pending = 0;
            while (at < end) {
                int b0 = bytes[at];
                if (b0 <= 21) {
                    var op = b0;
                    at++;
                    if (b0 == 12) {
                        if (at >= end) throw new FontSample.Malformed("escape");
                        op = 1200 + bytes[at];
                        at++;
                    }
                    operators.Add(op);
                    starts.Add(operands.Count - pending);
                    pending = 0;
                    continue;
                }
                if (pending == 48) throw new FontSample.Malformed("operands");
                if (b0 == 30) {
                    at = Real(bytes, at + 1, end);
                } else if (b0 >= 32 && b0 <= 246) {
                    operands.Add(b0 - 139);
                    at++;
                } else if (b0 >= 247 && b0 <= 254) {
                    if (at + 2 > end) throw new FontSample.Malformed("number");
                    int b1 = bytes[at + 1];
                    operands.Add(b0 <= 250 ? (b0 - 247) * 256 + b1 + 108 : -(b0 - 251) * 256 - b1 - 108);
                    at += 2;
                } else if (b0 == 28) {
                    if (at + 3 > end) throw new FontSample.Malformed("number");
                    operands.Add(BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(at + 1)));
                    at += 3;
                } else if (b0 == 29) {
                    if (at + 5 > end) throw new FontSample.Malformed("number");
                    operands.Add(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at + 1)));
                    at += 5;
                } else {
                    throw new FontSample.Malformed("byte");
                }
                pending++;
            }
            starts.Add(operands.Count - pending);
        }

        int Real(byte[] bytes, int at, int end) {
            var text = new System.Text.StringBuilder();
            while (true) {
                if (at >= end || text.Length > 64) throw new FontSample.Malformed("real");
                int b = bytes[at++];
                foreach (var nibble in new[] { b >> 4, b & 15 }) {
                    if (nibble == 15) {
                        operands.Add(double.Parse(text.Length == 0 ? "0" : text.ToString()));
                        return at;
                    }
                    if (nibble == 13) throw new FontSample.Malformed("real");
                    text.Append(nibble switch { 10 => ".", 11 => "E", 12 => "E-", 14 => "-", _ => nibble.ToString() });
                }
            }
        }

        public (int, int)? Find(int op) {
            for (var k = 0; k < operators.Count; k++) {
                if (operators[k] == op) return (starts[k], k + 1 < starts.Count ? starts[k + 1] : operands.Count);
            }
            return null;
        }

        public int[]? Integers(int op, int count) {
            if (Find(op) is not var (a, b)) return null;
            if (b - a != count) throw new FontSample.Malformed("operands");
            var result = new int[count];
            for (var k = a; k < b; k++) {
                var v = operands[k];
                if (!(v >= int.MinValue && v <= int.MaxValue) || v != Math.Truncate(v)) throw new FontSample.Malformed("integer");
                result[k - a] = (int)v;
            }
            return result;
        }

        public double Number(int op, double otherwise) {
            if (Find(op) is not var (a, b)) return otherwise;
            if (b - a != 1) throw new FontSample.Malformed("operands");
            return operands[a];
        }
    }

    sealed class Private {
        public Index Subrs;
        public double DefaultWidth, NominalWidth;

        public Private() { }

        public Private(byte[] bytes, Dict dict, int b, int limit) {
            if (dict.Integers(18, 2) is not { } place) return;
            var size = place[0];
            var at = b + place[1];
            if (size < 0 || place[1] < 0 || at > limit || size > limit - at) throw new FontSample.Malformed("truncated");
            var p = new Dict(bytes, at, at + size);
            DefaultWidth = p.Number(20, 0);
            NominalWidth = p.Number(21, 0);
            if (p.Integers(19, 1) is { } subrs) {
                if (subrs[0] < 0) throw new FontSample.Malformed("subrs");
                Subrs = new Index(bytes, at + subrs[0], limit);
            }
        }
    }

    static int Place(int offset, int b, int limit) {
        if (offset < 0 || offset >= limit - b) throw new FontSample.Malformed("truncated");
        return b + offset;
    }

    /// The charstring machine's state.
    sealed class Run {
        public readonly double[] Stack = new double[48];
        public readonly double[] Transient = new double[32];
        public int Count;
        public double X, Y;
        public int Stems;
        public bool WidthSeen, Drawing, Ended;
        public float Sx, Sy, Ox, Oy;

        public void Reset(float sx, float sy, float ox, float oy) {
            Count = 0;
            Array.Clear(Transient);
            X = Y = 0;
            Stems = 0;
            WidthSeen = Drawing = Ended = false;
            Sx = sx;
            Sy = sy;
            Ox = ox;
            Oy = oy;
        }

        public void Push(double v) {
            if (Count >= 48) throw new FontSample.Malformed("stack");
            Stack[Count++] = v;
        }

        public void Width(bool extra) {
            if (WidthSeen) return;
            WidthSeen = true;
            if (extra && Count > 0) {
                Array.Copy(Stack, 1, Stack, 0, Count - 1);
                Count--;
            }
        }

        public void MoveTo(double dx, double dy, FontSample.Path path) {
            if (Drawing) path.Close();
            X += dx;
            Y += dy;
            path.Move(Ox + (float)X * Sx, Oy + (float)Y * Sy);
            Drawing = true;
        }

        public void LineTo(double dx, double dy, FontSample.Path path) {
            if (!Drawing) throw new FontSample.Malformed("draw");
            X += dx;
            Y += dy;
            path.Line(Ox + (float)X * Sx, Oy + (float)Y * Sy);
        }

        public void CurveTo(double dx1, double dy1, double dx2, double dy2, double dx3, double dy3, FontSample.Path path) {
            if (!Drawing) throw new FontSample.Malformed("draw");
            var x1 = X + dx1;
            var y1 = Y + dy1;
            var x2 = x1 + dx2;
            var y2 = y1 + dy2;
            X = x2 + dx3;
            Y = y2 + dy3;
            path.Cubic(Ox + (float)x1 * Sx, Oy + (float)y1 * Sy, Ox + (float)x2 * Sx, Oy + (float)y2 * Sy, Ox + (float)X * Sx, Oy + (float)Y * Sy);
        }

        public void Finish(FontSample.Path path) {
            if (Drawing) {
                path.Close();
                Drawing = false;
            }
            Ended = true;
        }
    }

    static int Bias(int count) => count < 1240 ? 107 : (count < 33900 ? 1131 : 32768);

    static int IndexOf(double v) {
        if (!(v > -1048576 && v < 1048576)) throw new FontSample.Malformed("index");
        return (int)Math.Truncate(v);
    }

    static int StandardSid(int code) {
        if (code >= 32 && code <= 126) return code - 31;
        if (code >= 161 && code <= 175) return code - 65;
        if (code >= 177 && code <= 180) return code - 66;
        if (code >= 182 && code <= 189) return code - 67;
        return code switch {
            191 => 123,
            >= 193 and <= 200 => code - 69,
            202 or 203 => code - 70,
            >= 205 and <= 208 => code - 71,
            225 => 138,
            227 => 139,
            >= 232 and <= 235 => code - 92,
            241 => 144,
            245 => 145,
            >= 248 and <= 251 => code - 102,
            _ => 0,
        };
    }

    /// The table's charstrings, subroutines and Private DICTs.
    public sealed class Outlines {
        readonly byte[] bytes;
        readonly Index charStrings, globalSubrs;
        readonly List<Private> privates = new();
        readonly byte[] fdSelect = [];
        readonly int charset, limit;
        readonly Run run = new();

        public Outlines(byte[] bytes, int b, int length, int glyphs) {
            this.bytes = bytes;
            limit = b + length;
            if (length < 4) throw new FontSample.Malformed("truncated");
            if (bytes[b] != 1) throw new FontSample.Malformed("version");
            int headerSize = bytes[b + 2];
            if (headerSize < 4) throw new FontSample.Malformed("header");
            var names = new Index(bytes, b + headerSize, limit);
            var tops = new Index(bytes, names.End, limit);
            var strings = new Index(bytes, tops.End, limit);
            globalSubrs = new Index(bytes, strings.End, limit);
            if (tops.Count < 1) throw new FontSample.Malformed("top");
            var (topStart, topEnd) = tops.Item(bytes, 0);
            var top = new Dict(bytes, topStart, topEnd);
            if (top.Number(1206, 2) != 2) throw new FontSample.Malformed("type");
            var charStringsAt = top.Integers(17, 1) ?? throw new FontSample.Malformed("charstrings");
            charStrings = new Index(bytes, Place(charStringsAt[0], b, limit), limit);
            if (charStrings.Count != glyphs) throw new FontSample.Malformed("count");
            charset = (top.Integers(15, 1) ?? [0])[0];
            if (charset > 2) {
                if (charset >= length) throw new FontSample.Malformed("truncated");
                charset += b;
            } else if (charset < 0) {
                throw new FontSample.Malformed("charset");
            }
            if (top.Find(1230) != null) {
                var fdArrayAt = top.Integers(1236, 1) ?? throw new FontSample.Malformed("fdarray");
                var fdSelectAt = top.Integers(1237, 1) ?? throw new FontSample.Malformed("fdselect");
                var fonts = new Index(bytes, Place(fdArrayAt[0], b, limit), limit);
                if (fonts.Count == 0 || fonts.Count > 256) throw new FontSample.Malformed("fdarray");
                for (var k = 0; k < fonts.Count; k++) {
                    var (s, e) = fonts.Item(bytes, k);
                    privates.Add(new Private(bytes, new Dict(bytes, s, e), b, limit));
                }
                fdSelect = ReadFdSelect(Place(fdSelectAt[0], b, limit), glyphs, fonts.Count);
            } else {
                privates.Add(new Private(bytes, top, b, limit));
            }
        }

        byte[] ReadFdSelect(int at, int glyphs, int fonts) {
            if (at >= limit) throw new FontSample.Malformed("truncated");
            int format = bytes[at];
            var result = new List<byte>();
            if (format == 0) {
                if (glyphs > limit - at - 1) throw new FontSample.Malformed("truncated");
                for (var g = 0; g < glyphs; g++) {
                    var fd = bytes[at + 1 + g];
                    if (fd >= fonts) throw new FontSample.Malformed("fd");
                    result.Add(fd);
                }
                return result.ToArray();
            }
            if (format != 3) throw new FontSample.Malformed("fdselect");
            if (at + 3 > limit) throw new FontSample.Malformed("truncated");
            var ranges = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 1));
            if (ranges == 0 || 3 * ranges + 2 > limit - at - 3) throw new FontSample.Malformed("truncated");
            for (var k = 0; k < ranges; k++) {
                var r = at + 3 + 3 * k;
                var first = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(r));
                var fd = bytes[r + 2];
                var next = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(r + 3));
                if (first != result.Count || next <= first || next > glyphs || fd >= fonts) throw new FontSample.Malformed("range");
                while (result.Count < next) result.Add(fd);
            }
            if (result.Count != glyphs) throw new FontSample.Malformed("fdselect");
            return result.ToArray();
        }

        Private PrivateOf(int glyph) => fdSelect.Length == 0 ? privates[0] : privates[fdSelect[glyph]];

        int? GlyphNamed(int sid) {
            var glyphs = charStrings.Count;
            if (sid == 0) return 0;
            if (charset == 0) return sid < glyphs && sid <= 228 ? sid : null;
            if (charset <= 2) throw new FontSample.Malformed("expert");
            if (charset >= limit) throw new FontSample.Malformed("truncated");
            int format = bytes[charset];
            var at = charset + 1;
            var g = 1;
            while (g < glyphs) {
                if (format == 0) {
                    if (at + 2 > limit) throw new FontSample.Malformed("truncated");
                    if (BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at)) == sid) return g;
                    at += 2;
                    g++;
                } else if (format == 1 || format == 2) {
                    var size = format == 1 ? 3 : 4;
                    if (at + size > limit) throw new FontSample.Malformed("truncated");
                    int first = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at));
                    int left = format == 1 ? bytes[at + 2] : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at + 2));
                    if (sid >= first && sid <= first + left) {
                        var found = g + sid - first;
                        return found < glyphs ? found : null;
                    }
                    at += size;
                    g += left + 1;
                } else {
                    throw new FontSample.Malformed("charset");
                }
            }
            return null;
        }

        public void Append(int glyph, FontSample.Path path, float sx, float sy, float x, float y) {
            if (glyph < 0 || glyph >= charStrings.Count) throw new FontSample.Malformed("glyph");
            run.Reset(sx, sy, x, y);
            RunGlyph(glyph, path, true);
        }

        void RunGlyph(int glyph, FontSample.Path path, bool accents) {
            var (start, end) = charStrings.Item(bytes, glyph);
            var fd = PrivateOf(glyph);
            if (Execute(fd, start, end, path, 0) is var (adx, ady, b, a)) {
                if (!accents) throw new FontSample.Malformed("seac");
                if (fdSelect.Length != 0) throw new FontSample.Malformed("seac");
                var bg = GlyphNamed(StandardSid(b)) ?? throw new FontSample.Malformed("seac");
                var ag = GlyphNamed(StandardSid(a)) ?? throw new FontSample.Malformed("seac");
                var (sx, sy, ox, oy) = (run.Sx, run.Sy, run.Ox, run.Oy);
                run.Reset(sx, sy, ox, oy);
                RunGlyph(bg, path, false);
                run.Reset(sx, sy, ox + (float)adx * sx, oy + (float)ady * sy);
                RunGlyph(ag, path, false);
                return;
            }
            if (!run.Ended) throw new FontSample.Malformed("endchar");
        }

        (double, double, int, int)? Execute(Private fd, int start, int end, FontSample.Path path, int depth) {
            if (depth > 10) throw new FontSample.Malformed("deep");
            var r = run;
            var s = r.Stack;
            var at = start;
            while (at < end) {
                int b0 = bytes[at++];
                if (b0 >= 32 || b0 == 28) {
                    if (b0 >= 32 && b0 <= 246) {
                        r.Push(b0 - 139);
                    } else if (b0 == 28 || b0 == 255) {
                        var size = b0 == 28 ? 2 : 4;
                        if (at + size > end) throw new FontSample.Malformed("number");
                        r.Push(b0 == 28 ? BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(at)) : BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at)) / 65536.0);
                        at += size;
                    } else {
                        if (at >= end) throw new FontSample.Malformed("number");
                        int b1 = bytes[at++];
                        r.Push(b0 <= 250 ? (b0 - 247) * 256 + b1 + 108 : -(b0 - 251) * 256 - b1 - 108);
                    }
                    continue;
                }
                var n = r.Count;
                switch (b0) {
                    case 1 or 3 or 18 or 23:
                        r.Width(n % 2 == 1);
                        r.Stems += r.Count / 2;
                        r.Count = 0;
                        break;
                    case 19 or 20:
                        r.Width(n % 2 == 1);
                        r.Stems += r.Count / 2;
                        r.Count = 0;
                        at += (r.Stems + 7) / 8;
                        if (at > end) throw new FontSample.Malformed("hintmask");
                        break;
                    case 21:
                        r.Width(n > 2);
                        if (r.Count < 2) throw new FontSample.Malformed("rmoveto");
                        r.MoveTo(s[0], s[1], path);
                        r.Count = 0;
                        break;
                    case 22 or 4:
                        r.Width(n > 1);
                        if (r.Count == 0) throw new FontSample.Malformed("moveto");
                        if (b0 == 22) r.MoveTo(s[0], 0, path);
                        else r.MoveTo(0, s[0], path);
                        r.Count = 0;
                        break;
                    case 5:
                        if (n < 2 || n % 2 != 0) throw new FontSample.Malformed("rlineto");
                        for (var k = 0; k < n; k += 2) r.LineTo(s[k], s[k + 1], path);
                        r.Count = 0;
                        break;
                    case 6 or 7: {
                        if (n < 1) throw new FontSample.Malformed("hlineto");
                        var across = b0 == 6;
                        for (var k = 0; k < n; k++) {
                            if (across) r.LineTo(s[k], 0, path);
                            else r.LineTo(0, s[k], path);
                            across = !across;
                        }
                        r.Count = 0;
                        break;
                    }
                    case 8:
                        if (n < 6 || n % 6 != 0) throw new FontSample.Malformed("rrcurveto");
                        Curves(0, n, path);
                        r.Count = 0;
                        break;
                    case 24:
                        if (n < 8 || (n - 2) % 6 != 0) throw new FontSample.Malformed("rcurveline");
                        Curves(0, n - 2, path);
                        r.LineTo(s[n - 2], s[n - 1], path);
                        r.Count = 0;
                        break;
                    case 25:
                        if (n < 8 || (n - 6) % 2 != 0) throw new FontSample.Malformed("rlinecurve");
                        for (var k = 0; k < n - 6; k += 2) r.LineTo(s[k], s[k + 1], path);
                        Curves(n - 6, n, path);
                        r.Count = 0;
                        break;
                    case 26 or 27: {
                        if (n < 4 || n % 4 > 1) throw new FontSample.Malformed("vvcurveto");
                        var k = n % 4;
                        var side = k == 1 ? s[0] : 0;
                        while (k < n) {
                            if (b0 == 26) r.CurveTo(side, s[k], s[k + 1], s[k + 2], 0, s[k + 3], path);
                            else r.CurveTo(s[k], side, s[k + 1], s[k + 2], s[k + 3], 0, path);
                            side = 0;
                            k += 4;
                        }
                        r.Count = 0;
                        break;
                    }
                    case 30 or 31: {
                        if (n < 4 || n % 4 > 1) throw new FontSample.Malformed("vhcurveto");
                        var across = b0 == 31;
                        for (var k = 0; k + 4 <= n; k += 4) {
                            var last = k + 5 == n ? s[k + 4] : 0;
                            if (across) r.CurveTo(s[k], 0, s[k + 1], s[k + 2], last, s[k + 3], path);
                            else r.CurveTo(0, s[k], s[k + 1], s[k + 2], s[k + 3], last, path);
                            across = !across;
                        }
                        r.Count = 0;
                        break;
                    }
                    case 10 or 29: {
                        if (n < 1) throw new FontSample.Malformed("call");
                        var subrs = b0 == 10 ? fd.Subrs : globalSubrs;
                        var index = IndexOf(s[--r.Count]) + Bias(subrs.Count);
                        if (index < 0 || index >= subrs.Count) throw new FontSample.Malformed("call");
                        var (a, b) = subrs.Item(bytes, index);
                        if (Execute(fd, a, b, path, depth + 1) is { } seac) return seac;
                        if (r.Ended) return null;
                        break;
                    }
                    case 11:
                        if (depth == 0) throw new FontSample.Malformed("return");
                        return null;
                    case 14:
                        r.Width(n == 1 || n == 5);
                        if (r.Count == 4) {
                            var b = IndexOf(s[2]);
                            var a = IndexOf(s[3]);
                            r.Count = 0;
                            if (r.Drawing) throw new FontSample.Malformed("seac");
                            r.Ended = true;
                            return (s[0], s[1], b, a);
                        }
                        if (r.Count != 0) throw new FontSample.Malformed("endchar");
                        r.Finish(path);
                        return null;
                    case 12:
                        if (at >= end) throw new FontSample.Malformed("escape");
                        Escaped(bytes[at++], path);
                        break;
                    default:
                        throw new FontSample.Malformed("operator");
                }
            }
            return null;
        }

        void Curves(int from, int to, FontSample.Path path) {
            var s = run.Stack;
            for (var k = from; k < to; k += 6) run.CurveTo(s[k], s[k + 1], s[k + 2], s[k + 3], s[k + 4], s[k + 5], path);
        }

        void Escaped(int op, FontSample.Path path) {
            var r = run;
            var s = r.Stack;
            var n = r.Count;
            switch (op) {
                case 35:
                    if (n != 13) throw new FontSample.Malformed("flex");
                    r.CurveTo(s[0], s[1], s[2], s[3], s[4], s[5], path);
                    r.CurveTo(s[6], s[7], s[8], s[9], s[10], s[11], path);
                    r.Count = 0;
                    break;
                case 34:
                    if (n != 7) throw new FontSample.Malformed("hflex");
                    r.CurveTo(s[0], 0, s[1], s[2], s[3], 0, path);
                    r.CurveTo(s[4], 0, s[5], -s[2], s[6], 0, path);
                    r.Count = 0;
                    break;
                case 36:
                    if (n != 9) throw new FontSample.Malformed("hflex1");
                    r.CurveTo(s[0], s[1], s[2], s[3], s[4], 0, path);
                    r.CurveTo(s[5], 0, s[6], s[7], s[8], -(s[1] + s[3] + s[7]), path);
                    r.Count = 0;
                    break;
                case 37: {
                    if (n != 11) throw new FontSample.Malformed("flex1");
                    var dx = s[0] + s[2] + s[4] + s[6] + s[8];
                    var dy = s[1] + s[3] + s[5] + s[7] + s[9];
                    var wide = Math.Abs(dx) > Math.Abs(dy);
                    r.CurveTo(s[0], s[1], s[2], s[3], s[4], s[5], path);
                    r.CurveTo(s[6], s[7], s[8], s[9], wide ? s[10] : -dx, wide ? -dy : s[10], path);
                    r.Count = 0;
                    break;
                }
                case 3 or 4 or 10 or 11 or 12 or 15 or 24: {
                    if (n < 2) throw new FontSample.Malformed("arithmetic");
                    var b = s[--r.Count];
                    var a = s[--r.Count];
                    s[r.Count++] = op switch {
                        3 => a != 0 && b != 0 ? 1 : 0,
                        4 => a != 0 || b != 0 ? 1 : 0,
                        10 => a + b,
                        11 => a - b,
                        12 => a / b,
                        15 => a == b ? 1 : 0,
                        _ => a * b,
                    };
                    break;
                }
                case 5 or 9 or 14 or 26 or 27: {
                    if (n < 1) throw new FontSample.Malformed("arithmetic");
                    var a = s[n - 1];
                    if (op == 27) r.Push(a);
                    else s[n - 1] = op switch { 5 => a == 0 ? 1 : 0, 9 => Math.Abs(a), 14 => -a, _ => Math.Sqrt(a) };
                    break;
                }
                case 18:
                    if (n < 1) throw new FontSample.Malformed("drop");
                    r.Count--;
                    break;
                case 28:
                    if (n < 2) throw new FontSample.Malformed("exch");
                    (s[n - 1], s[n - 2]) = (s[n - 2], s[n - 1]);
                    break;
                case 29: {
                    if (n < 1) throw new FontSample.Malformed("index");
                    var i = Math.Max(IndexOf(s[n - 1]), 0);
                    if (i >= n - 1) throw new FontSample.Malformed("index");
                    s[n - 1] = s[n - 2 - i];
                    break;
                }
                case 30: {
                    if (n < 2) throw new FontSample.Malformed("roll");
                    var count = IndexOf(s[n - 2]);
                    var shift = IndexOf(s[n - 1]);
                    if (count < 0 || count > n - 2) throw new FontSample.Malformed("roll");
                    r.Count -= 2;
                    if (count > 0) {
                        var first = n - 2 - count;
                        var part = s.AsSpan(first, count).ToArray();
                        var j = ((shift % count) + count) % count;
                        for (var k = 0; k < count; k++) s[first + (k + j) % count] = part[k];
                    }
                    break;
                }
                case 20: {
                    if (n < 2) throw new FontSample.Malformed("put");
                    var i = IndexOf(s[n - 1]);
                    if (i < 0 || i >= 32) throw new FontSample.Malformed("put");
                    r.Transient[i] = s[n - 2];
                    r.Count -= 2;
                    break;
                }
                case 21: {
                    if (n < 1) throw new FontSample.Malformed("get");
                    var i = IndexOf(s[n - 1]);
                    if (i < 0 || i >= 32) throw new FontSample.Malformed("get");
                    s[n - 1] = r.Transient[i];
                    break;
                }
                case 22: {
                    if (n < 4) throw new FontSample.Malformed("ifelse");
                    var chosen = s[n - 2] <= s[n - 1] ? s[n - 4] : s[n - 3];
                    r.Count -= 3;
                    s[n - 4] = chosen;
                    break;
                }
                default:
                    throw new FontSample.Malformed("operator");
            }
        }
    }
}
