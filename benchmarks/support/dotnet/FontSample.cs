using System.Buffers.Binary;

// The font that font-outline and text-render read, made as their Sable
// sides make it, and Sable.Drawing's reader of it written in C#: the table
// directory and the tables checked, loca's offsets checked, the cmap
// subtable chosen, the kern pairs sorted, and a glyph's points collected
// (components moved into place) and made lines and quadratics; or, of
// font-outline's "cff" case, its CFF table read and a glyph's charstring
// run (CffSample.cs).
static class FontSample {
    static void Put16(List<byte> b, int v) {
        b.Add((byte)((v >> 8) & 0xFF));
        b.Add((byte)(v & 0xFF));
    }

    static void Put32(List<byte> b, int v) {
        Put16(b, (v >> 16) & 0xFFFF);
        Put16(b, v & 0xFFFF);
    }

    public static byte[] Make(bool cff = false) {
        uint state = 5;
        int Next() {
            state = unchecked(state * 1103515245 + 12345);
            return (int)(state >> 16);
        }
        const int count = 600;
        var glyf = new List<byte>();
        var loca = new List<int> { 0 };
        for (var g = 0; g < count; g++) {
            if (g == 0) {
                loca.Add(0);
                continue;
            }
            if (g % 5 == 0) {
                Put16(glyf, -1 & 0xFFFF);
                for (var k = 0; k < 4; k++) Put16(glyf, 0);
                Put16(glyf, 0x0001 | 0x0002 | 0x0020);
                Put16(glyf, g - 1);
                Put16(glyf, 40);
                Put16(glyf, -30 & 0xFFFF);
                Put16(glyf, 0x0001 | 0x0002 | 0x0008);
                Put16(glyf, g - 2);
                Put16(glyf, 300);
                Put16(glyf, 200);
                Put16(glyf, 8192);
            } else {
                var contours = 1 + Next() % 3;
                Put16(glyf, contours);
                for (var k = 0; k < 4; k++) Put16(glyf, 0);
                var total = 0;
                for (var k = 0; k < contours; k++) {
                    total += 6 + Next() % 12;
                    Put16(glyf, total - 1);
                }
                Put16(glyf, 0);
                for (var k = 0; k < total; k++) glyf.Add((byte)(Next() % 3 == 0 ? 0 : 1));
                for (var axis = 0; axis < 2; axis++) {
                    var last = 0;
                    for (var k = 0; k < total; k++) {
                        var v = 100 + Next() % 1600;
                        Put16(glyf, (v - last) & 0xFFFF);
                        last = v;
                    }
                }
            }
            while (glyf.Count % 4 != 0) glyf.Add(0);
            loca.Add(glyf.Count);
        }
        var tables = new List<(string Tag, List<byte> Data)>();
        var cmap = new List<byte>();
        foreach (var v in new[] { 0, 1, 3, 1 }) Put16(cmap, v);
        Put32(cmap, 12);
        foreach (var v in new[] { 4, 32, 0, 4, 4, 1, 0, 126, 0xFFFF, 0, 32, 0xFFFF, -31 & 0xFFFF, 1, 0, 0 }) Put16(cmap, v);
        tables.Add(("cmap", cmap));
        if (cff) tables.Add(("CFF ", CffSample.Make(count)));
        else tables.Add(("glyf", glyf));
        var head = new List<byte>();
        Put32(head, 0x00010000);
        Put32(head, 0);
        Put32(head, 0);
        Put32(head, 0x5F0F3CF5);
        Put16(head, 0);
        Put16(head, 2048);
        while (head.Count < 50) head.Add(0);
        Put16(head, 1);
        Put16(head, 0);
        tables.Add(("head", head));
        var hhea = new List<byte>();
        Put32(hhea, 0x00010000);
        Put16(hhea, 1854);
        Put16(hhea, -434 & 0xFFFF);
        Put16(hhea, 67);
        while (hhea.Count < 34) hhea.Add(0);
        Put16(hhea, count);
        tables.Add(("hhea", hhea));
        var hmtx = new List<byte>();
        for (var g = 0; g < count; g++) {
            Put16(hmtx, 500 + g % 700);
            Put16(hmtx, 0);
        }
        tables.Add(("hmtx", hmtx));
        var pairs = new List<byte>();
        var n = 0;
        for (var l = 1; l < 96; l++) {
            for (var r = 1; r < 96; r++) {
                if ((l * 7 + r * 3) % 9 == 0) {
                    Put16(pairs, l);
                    Put16(pairs, r);
                    Put16(pairs, -(Next() % 200) & 0xFFFF);
                    n++;
                }
            }
        }
        var kern = new List<byte>();
        foreach (var v in new[] { 0, 1, 0, 14 + 6 * n, 1, n, 0, 0, 0 }) Put16(kern, v);
        kern.AddRange(pairs);
        tables.Add(("kern", kern));
        var locaTable = new List<byte>();
        foreach (var v in loca) Put32(locaTable, v);
        if (!cff) tables.Add(("loca", locaTable));
        var maxp = new List<byte>();
        Put32(maxp, 0x00005000);
        Put16(maxp, count);
        tables.Add(("maxp", maxp));
        var font = new List<byte>();
        Put32(font, cff ? 0x4F54544F : 0x00010000);
        Put16(font, tables.Count);
        Put16(font, 0);
        Put16(font, 0);
        Put16(font, 0);
        var at = 12 + 16 * tables.Count;
        foreach (var (tag, data) in tables) {
            foreach (var c in tag) font.Add((byte)c);
            Put32(font, 0);
            Put32(font, at);
            Put32(font, data.Count);
            at += (data.Count + 3) / 4 * 4;
        }
        foreach (var (_, data) in tables) {
            font.AddRange(data);
            while (font.Count % 4 != 0) font.Add(0);
        }
        return font.ToArray();
    }

    public enum Verb : byte { Move, Line, Quad, Cubic, Close }

    /// A path: verbs, and their points.
    public sealed class Path {
        public readonly List<Verb> Verbs = new();
        public readonly List<(float X, float Y)> Points = new();
        public bool Drawing;
        public (float X, float Y) Start;

        public void Move(float x, float y) {
            Verbs.Add(Verb.Move);
            Points.Add((x, y));
            Start = (x, y);
            Drawing = true;
        }
        public void Line(float x, float y) { Verbs.Add(Verb.Line); Points.Add((x, y)); }
        public void Quad(float cx, float cy, float x, float y) {
            Verbs.Add(Verb.Quad);
            Points.Add((cx, cy));
            Points.Add((x, y));
        }
        public void Cubic(float ax, float ay, float bx, float by, float x, float y) {
            Verbs.Add(Verb.Cubic);
            Points.Add((ax, ay));
            Points.Add((bx, by));
            Points.Add((x, y));
        }
        public void Close() {
            if (Drawing) {
                Verbs.Add(Verb.Close);
                Drawing = false;
            }
        }
        public (float X, float Y)? Current => Verbs.Count == 0 ? null : (Drawing ? Points[^1] : Start);
    }

    public sealed class Malformed(string what) : Exception(what);

    sealed class Points {
        public readonly List<float> Xs = new();
        public readonly List<float> Ys = new();
        public readonly List<bool> On = new();
        public readonly List<int> Ends = new();
        public readonly List<byte> Flags = new();

        public void Clear() {
            Xs.Clear();
            Ys.Clear();
            On.Clear();
            Ends.Clear();
        }
    }

    public sealed class Font {
        readonly byte[] bytes;
        public readonly int GlyphCount;
        public readonly int UnitsPerEm;
        readonly int hmtxOffset, metricCount, locaOffset, glyfOffset, glyfLength;
        readonly bool longLoca;
        readonly int cmapAt, cmapFormat, cmapEnd;
        readonly uint[] kernKeys;
        readonly int[] kernValues;
        readonly CffSample.Outlines? cff;

        int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(at));
        int I16(int at) => BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(at));
        int U32(int at) => (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));

        public Font(byte[] bytes) {
            this.bytes = bytes;
            if (bytes.Length < 12) throw new Malformed("truncated");
            var version = (uint)U32(0);
            if (version != 0x00010000 && version != 0x74727565 && version != 0x4F54544F) throw new Malformed("format");
            var count = U16(4);
            if (12 + 16 * count > bytes.Length) throw new Malformed("truncated");
            var tables = new List<(uint Tag, int Offset, int Length)>();
            for (var k = 0; k < count; k++) {
                var at = 12 + 16 * k;
                var offset = U32(at + 8);
                var length = U32(at + 12);
                if (offset > bytes.Length || length > bytes.Length - offset) throw new Malformed("truncated");
                tables.Add(((uint)U32(at), offset, length));
            }
            (uint, int Offset, int Length)? Find(string tag) {
                uint key = 0;
                foreach (var c in tag) key = key << 8 | c;
                foreach (var t in tables) {
                    if (t.Tag == key) return t;
                }
                return null;
            }
            var head = Find("head") ?? throw new Malformed("no head");
            var hhea = Find("hhea") ?? throw new Malformed("no hhea");
            var maxp = Find("maxp") ?? throw new Malformed("no maxp");
            var hmtx = Find("hmtx") ?? throw new Malformed("no hmtx");
            var cmap = Find("cmap") ?? throw new Malformed("no cmap");
            if (head.Length < 54 || hhea.Length < 36 || maxp.Length < 6) throw new Malformed("short");
            UnitsPerEm = U16(head.Offset + 18);
            if (UnitsPerEm == 0) throw new Malformed("units");
            longLoca = I16(head.Offset + 50) == 1;
            GlyphCount = U16(maxp.Offset + 4);
            metricCount = U16(hhea.Offset + 34);
            if (metricCount == 0 || metricCount > GlyphCount) throw new Malformed("metrics");
            if (hmtx.Length < 4 * metricCount + 2 * (GlyphCount - metricCount)) throw new Malformed("hmtx");
            hmtxOffset = hmtx.Offset;
            if (version == 0x4F54544F) {
                var table = Find("CFF ") ?? throw new Malformed("no CFF");
                cff = new CffSample.Outlines(bytes, table.Offset, table.Length, GlyphCount);
            } else {
                var loca = Find("loca") ?? throw new Malformed("no loca");
                var glyf = Find("glyf") ?? throw new Malformed("no glyf");
                locaOffset = loca.Offset;
                glyfOffset = glyf.Offset;
                glyfLength = glyf.Length;
                if (loca.Length < (longLoca ? 4 : 2) * (GlyphCount + 1)) throw new Malformed("loca");
                var previous = 0;
                for (var g = 0; g <= GlyphCount; g++) {
                    var at = longLoca ? U32(locaOffset + 4 * g) : 2 * U16(locaOffset + 2 * g);
                    if (at < previous || at > glyfLength) throw new Malformed("loca");
                    previous = at;
                }
            }
            (cmapAt, cmapFormat) = ChooseCmap(cmap.Offset, cmap.Length);
            cmapEnd = cmap.Offset + cmap.Length;
            (kernKeys, kernValues) = ReadKern(Find("kern"));
        }

        (int, int) ChooseCmap(int offset, int length) {
            if (length < 4) throw new Malformed("cmap");
            var count = U16(offset + 2);
            if (4 + 8 * count > length) throw new Malformed("cmap");
            var order = new (int, int)[] { (3, 10), (0, 6), (0, 4), (3, 1), (0, 3), (0, 2), (0, 1), (0, 0), (1, 0) };
            foreach (var (platform, encoding) in order) {
                for (var k = 0; k < count; k++) {
                    var record = offset + 4 + 8 * k;
                    if (U16(record) != platform || U16(record + 2) != encoding) continue;
                    var sub = U32(record + 4);
                    var end = offset + length;
                    if (sub > length - 4) throw new Malformed("cmap");
                    var at = offset + sub;
                    var format = U16(at);
                    int needed;
                    if (format == 0) needed = 262;
                    else if (format == 6) needed = at + 10 > end ? 10 : 10 + 2 * U16(at + 8);
                    else if (format == 4) needed = at + 8 > end ? 8 : 16 + 8 * (U16(at + 6) / 2);
                    else if (format == 12) {
                        if (at + 16 > end) needed = 16;
                        else {
                            var groups = U32(at + 12);
                            if (groups > (end - at) / 12) throw new Malformed("cmap");
                            needed = 16 + 12 * groups;
                        }
                    } else throw new Malformed("cmap format");
                    if (needed > end - at) throw new Malformed("cmap");
                    return (at, format);
                }
            }
            throw new Malformed("no cmap");
        }

        (uint[], int[]) ReadKern((uint, int Offset, int Length)? table) {
            if (table is not { } t || t.Length < 4 || U16(t.Offset) != 0) return ([], []);
            var end = t.Offset + t.Length;
            var count = U16(t.Offset + 2);
            var at = t.Offset + 4;
            var pairs = new List<(uint Key, int Value)>();
            for (var s = 0; s < count; s++) {
                if (at + 6 > end) throw new Malformed("kern");
                var length = U16(at + 2);
                var coverage = U16(at + 4);
                if (coverage >> 8 == 0 && (coverage & 7) == 1) {
                    if (at + 14 > end) throw new Malformed("kern");
                    var n = U16(at + 6);
                    if (at + 14 + 6 * n > end) throw new Malformed("kern");
                    for (var k = 0; k < n; k++) {
                        var p = at + 14 + 6 * k;
                        pairs.Add(((uint)U16(p) << 16 | (uint)U16(p + 2), I16(p + 4)));
                    }
                }
                at += length;
            }
            pairs.Sort((a, b) => a.Key.CompareTo(b.Key));
            var keys = new List<uint>();
            var values = new List<int>();
            foreach (var (key, value) in pairs) {
                if (keys.Count > 0 && keys[^1] == key) values[^1] += value;
                else {
                    keys.Add(key);
                    values.Add(value);
                }
            }
            return (keys.ToArray(), values.ToArray());
        }

        public int Glyph(int c) {
            var g = 0;
            var at = cmapAt;
            if (cmapFormat == 4) {
                if (c > 0xFFFF) return 0;
                g = Cmap4(c);
            } else if (cmapFormat == 12) {
                g = Cmap12(c);
            } else if (cmapFormat == 0) {
                if (c < 256) g = bytes[at + 6 + c];
            } else {
                var first = U16(at + 6);
                if (c >= first && c - first < U16(at + 8)) g = U16(at + 10 + 2 * (c - first));
            }
            return g >= GlyphCount ? 0 : g;
        }

        int Cmap4(int c) {
            var segments = U16(cmapAt + 6) / 2;
            var ends = cmapAt + 14;
            int low = 0, high = segments;
            while (low < high) {
                var mid = (low + high) / 2;
                if (U16(ends + 2 * mid) < c) low = mid + 1;
                else high = mid;
            }
            if (low == segments) return 0;
            var start = U16(ends + 2 * segments + 2 + 2 * low);
            if (c < start) return 0;
            var delta = U16(ends + 4 * segments + 2 + 2 * low);
            var rangeAt = ends + 6 * segments + 2 + 2 * low;
            var rangeOffset = U16(rangeAt);
            if (rangeOffset == 0) return (c + delta) & 0xFFFF;
            var place = rangeAt + rangeOffset + 2 * (c - start);
            if (place + 2 > cmapEnd) return 0;
            var g = U16(place);
            return g == 0 ? 0 : (g + delta) & 0xFFFF;
        }

        int Cmap12(int c) {
            var groups = U32(cmapAt + 12);
            int low = 0, high = groups;
            while (low < high) {
                var mid = (low + high) / 2;
                if (U32(cmapAt + 16 + 12 * mid + 4) < c) low = mid + 1;
                else high = mid;
            }
            if (low == groups) return 0;
            var group = cmapAt + 16 + 12 * low;
            var start = U32(group);
            return c < start ? 0 : U32(group + 8) + (c - start);
        }

        public int Advance(int g) => g >= GlyphCount ? 0 : U16(hmtxOffset + 4 * (g < metricCount ? g : metricCount - 1));

        public int Kerning(int left, int right) {
            if (kernKeys.Length == 0) return 0;
            var key = (uint)left << 16 | (uint)right;
            int low = 0, high = kernKeys.Length;
            while (low < high) {
                var mid = (low + high) / 2;
                if (kernKeys[mid] < key) low = mid + 1;
                else high = mid;
            }
            return low < kernKeys.Length && kernKeys[low] == key ? kernValues[low] : 0;
        }

        public Path Outline(int glyph) {
            var path = new Path();
            AppendOutline(glyph, path, 1, 1, 0, 0, new Points());
            return path;
        }

        /// The glyphs, each (glyph, x advance), as one path in pixels, y down.
        public Path PathOf(List<(int Glyph, int Advance)> glyphs, float ox, float oy, float size) {
            var scale = size / UnitsPerEm;
            var path = new Path();
            var points = new Points();
            var pen = 0;
            foreach (var (g, advance) in glyphs) {
                try {
                    AppendOutline(g, path, scale, -scale, ox + pen * scale, oy, points);
                } catch (Malformed) {
                }
                pen += advance;
            }
            return path;
        }

        void AppendOutline(int glyph, Path path, float sx, float sy, float x, float y, Points p) {
            if (cff != null) {
                cff.Append(glyph, path, sx, sy, x, y);
                return;
            }
            p.Clear();
            Collect(glyph, 0, p);
            var first = 0;
            foreach (var end in p.Ends) {
                AppendContour(path, p, first, end, sx, sy, x, y);
                first = end;
            }
        }

        float F2Dot14(int at) => I16(at) / 16384f;

        void Collect(int glyph, int depth, Points p) {
            if (glyph >= GlyphCount) throw new Malformed("component");
            if (depth > 8) throw new Malformed("deep");
            var start = glyfOffset + (longLoca ? U32(locaOffset + 4 * glyph) : 2 * U16(locaOffset + 2 * glyph));
            var end = glyfOffset + (longLoca ? U32(locaOffset + 4 * glyph + 4) : 2 * U16(locaOffset + 2 * glyph + 2));
            if (start == end) return;
            if (end - start < 10) throw new Malformed("truncated");
            var contours = I16(start);
            if (contours >= 0) {
                CollectSimple(start, end, contours, p);
                return;
            }
            var b0 = p.Xs.Count;
            var at = start + 10;
            while (true) {
                if (at + 4 > end) throw new Malformed("truncated");
                var flags = U16(at);
                var child = U16(at + 2);
                at += 4;
                var words = (flags & 1) != 0;
                var xy = (flags & 2) != 0;
                if (at + (words ? 4 : 2) > end) throw new Malformed("truncated");
                int a1, a2;
                if (words) {
                    a1 = xy ? I16(at) : U16(at);
                    a2 = xy ? I16(at + 2) : U16(at + 2);
                    at += 4;
                } else {
                    a1 = xy ? (sbyte)bytes[at] : bytes[at];
                    a2 = xy ? (sbyte)bytes[at + 1] : bytes[at + 1];
                    at += 2;
                }
                float a = 1, b = 0, c = 0, d = 1;
                var transformed = true;
                if ((flags & 0x08) != 0) {
                    if (at + 2 > end) throw new Malformed("truncated");
                    a = d = F2Dot14(at);
                    at += 2;
                } else if ((flags & 0x40) != 0) {
                    if (at + 4 > end) throw new Malformed("truncated");
                    a = F2Dot14(at);
                    d = F2Dot14(at + 2);
                    at += 4;
                } else if ((flags & 0x80) != 0) {
                    if (at + 8 > end) throw new Malformed("truncated");
                    a = F2Dot14(at);
                    b = F2Dot14(at + 2);
                    c = F2Dot14(at + 4);
                    d = F2Dot14(at + 6);
                    at += 8;
                } else {
                    transformed = false;
                }
                var childStart = p.Xs.Count;
                Collect(child, depth + 1, p);
                if (transformed) {
                    for (var i = childStart; i < p.Xs.Count; i++) {
                        var px = p.Xs[i];
                        var py = p.Ys[i];
                        p.Xs[i] = a * px + c * py;
                        p.Ys[i] = b * px + d * py;
                    }
                }
                float dx, dy;
                if (xy) {
                    dx = a1;
                    dy = a2;
                    if ((flags & 0x800) != 0 && (flags & 0x1000) == 0) {
                        var ox = dx;
                        dx = a * ox + c * dy;
                        dy = b * ox + d * dy;
                    }
                } else {
                    if (a1 >= childStart - b0 || a2 >= p.Xs.Count - childStart) throw new Malformed("anchor");
                    dx = p.Xs[b0 + a1] - p.Xs[childStart + a2];
                    dy = p.Ys[b0 + a1] - p.Ys[childStart + a2];
                }
                if (dx != 0 || dy != 0) {
                    for (var i = childStart; i < p.Xs.Count; i++) {
                        p.Xs[i] += dx;
                        p.Ys[i] += dy;
                    }
                }
                if (p.Xs.Count > 1 << 20) throw new Malformed("points");
                if ((flags & 0x20) == 0) return;
            }
        }

        void CollectSimple(int start, int end, int contours, Points p) {
            var at = start + 10;
            if (at + 2 * contours + 2 > end) throw new Malformed("truncated");
            var b0 = p.Xs.Count;
            var last = -1;
            for (var k = 0; k < contours; k++) {
                var e = U16(at + 2 * k);
                if (e <= last) throw new Malformed("ends");
                last = e;
                p.Ends.Add(b0 + e + 1);
            }
            at += 2 * contours;
            var total = last + 1;
            at += 2 + U16(at);
            p.Flags.Clear();
            while (p.Flags.Count < total) {
                if (at >= end) throw new Malformed("truncated");
                var f = bytes[at++];
                p.Flags.Add(f);
                if ((f & 8) != 0) {
                    if (at >= end) throw new Malformed("truncated");
                    int repeats = bytes[at++];
                    while (repeats > 0 && p.Flags.Count < total) {
                        p.Flags.Add(f);
                        repeats--;
                    }
                }
            }
            var v = 0;
            for (var i = 0; i < total; i++) {
                var f = p.Flags[i];
                if ((f & 2) != 0) {
                    if (at >= end) throw new Malformed("truncated");
                    v += (f & 16) != 0 ? bytes[at] : -bytes[at];
                    at++;
                } else if ((f & 16) == 0) {
                    if (at + 2 > end) throw new Malformed("truncated");
                    v += I16(at);
                    at += 2;
                }
                p.Xs.Add(v);
                p.On.Add((f & 1) != 0);
            }
            v = 0;
            for (var i = 0; i < total; i++) {
                var f = p.Flags[i];
                if ((f & 4) != 0) {
                    if (at >= end) throw new Malformed("truncated");
                    v += (f & 32) != 0 ? bytes[at] : -bytes[at];
                    at++;
                } else if ((f & 32) == 0) {
                    if (at + 2 > end) throw new Malformed("truncated");
                    v += I16(at);
                    at += 2;
                }
                p.Ys.Add(v);
            }
        }

        static void AppendContour(Path path, Points p, int first, int end, float sx, float sy, float x, float y) {
            var n = end - first;
            if (n <= 0) return;
            float startX, startY;
            var from = first;
            var rest = n;
            if (p.On[first]) {
                startX = p.Xs[first];
                startY = p.Ys[first];
                from = first + 1;
                rest = n - 1;
            } else if (p.On[end - 1]) {
                startX = p.Xs[end - 1];
                startY = p.Ys[end - 1];
                rest = n - 1;
            } else {
                startX = (p.Xs[end - 1] + p.Xs[first]) / 2;
                startY = (p.Ys[end - 1] + p.Ys[first]) / 2;
            }
            path.Move(x + startX * sx, y + startY * sy);
            var k = 0;
            while (k <= rest) {
                var onK = k == rest || p.On[from + k];
                if (onK) {
                    if (k < rest) path.Line(x + p.Xs[from + k] * sx, y + p.Ys[from + k] * sy);
                    k++;
                    continue;
                }
                var cx = p.Xs[from + k];
                var cy = p.Ys[from + k];
                var nextOn = k + 1 == rest || p.On[from + k + 1];
                var nx = k + 1 == rest ? startX : p.Xs[from + k + 1];
                var ny = k + 1 == rest ? startY : p.Ys[from + k + 1];
                if (nextOn) {
                    path.Quad(x + cx * sx, y + cy * sy, x + nx * sx, y + ny * sy);
                    k += 2;
                } else {
                    path.Quad(x + cx * sx, y + cy * sy, x + (cx + nx) / 2 * sx, y + (cy + ny) / 2 * sy);
                    k++;
                }
            }
            path.Close();
        }
    }
}
