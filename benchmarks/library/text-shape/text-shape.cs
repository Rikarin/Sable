// A paragraph of 1,600 characters or so shaped with the default features,
// in the font the Sable side makes (a GSUB `liga`, a GPOS `kern` of pairs of
// classes and of glyphs). .NET has no OpenType shaper of its own, so this
// is OpenTypeShaper's algorithm in C#: the characters' script runs found
// and mapped by the cmap (FontSample.Font), the lookups of the features
// found through the script and its language system, each lookup applied
// along the run with its flags' skipping, ligatures made with their
// clusters merged and their components' ids, pairs adjusted, marks and
// default ignorables made to take no room, attachments propagated.
using System.Buffers.Binary;
using System.Globalization;

[Benchmark("library/text-shape")]
static class LibraryTextShape {
    public static Func<string> Setup() {
        var bytes = MakeFont();
        var font = new FontSample.Font(bytes);
        var layout = new Layout(bytes);
        var text = Paragraph();
        return () => Run(font, layout, text);
    }

    static void Put16(List<byte> b, int v) {
        b.Add((byte)((v >> 8) & 0xFF));
        b.Add((byte)(v & 0xFF));
    }

    static void Put32(List<byte> b, int v) {
        Put16(b, (v >> 16) & 0xFFFF);
        Put16(b, v & 0xFFFF);
    }

    static List<byte> LayoutTable(string feature, List<List<byte>> lookups) {
        var scripts = new List<byte>();
        Put16(scripts, 1);
        foreach (var c in "latn") scripts.Add((byte)c);
        Put16(scripts, 8);
        Put16(scripts, 4);
        Put16(scripts, 0);
        Put16(scripts, 0);
        Put16(scripts, 0xFFFF);
        Put16(scripts, 1);
        Put16(scripts, 0);
        var features = new List<byte>();
        Put16(features, 1);
        foreach (var c in feature) features.Add((byte)c);
        Put16(features, 8);
        Put16(features, 0);
        Put16(features, lookups.Count);
        for (var k = 0; k < lookups.Count; k++) Put16(features, k);
        var list = new List<byte>();
        Put16(list, lookups.Count);
        var at = 2 + 2 * lookups.Count;
        foreach (var l in lookups) {
            Put16(list, at);
            at += l.Count;
        }
        foreach (var l in lookups) list.AddRange(l);
        var table = new List<byte>();
        Put32(table, 0x00010000);
        Put16(table, 10);
        Put16(table, 10 + scripts.Count);
        Put16(table, 10 + scripts.Count + features.Count);
        table.AddRange(scripts);
        table.AddRange(features);
        table.AddRange(list);
        return table;
    }

    static List<byte> LookupBytes(int type, List<byte> subtable) {
        var l = new List<byte>();
        Put16(l, type);
        Put16(l, 0);
        Put16(l, 1);
        Put16(l, 8);
        l.AddRange(subtable);
        return l;
    }

    static byte[] MakeFont() {
        const int count = 100;
        var tables = new List<(string, List<byte>)>();
        var cmap = new List<byte>();
        foreach (var v in new[] { 0, 1, 3, 1 }) Put16(cmap, v);
        Put32(cmap, 12);
        foreach (var v in new[] { 4, 32, 0, 4, 4, 1, 0, 126, 0xFFFF, 0, 32, 0xFFFF, -31 & 0xFFFF, 1, 0, 0 }) Put16(cmap, v);
        tables.Add(("cmap", cmap));
        tables.Add(("glyf", new List<byte>()));
        var head = new List<byte>();
        Put32(head, 0x00010000);
        Put32(head, 0);
        Put32(head, 0);
        Put32(head, 0x5F0F3CF5);
        Put16(head, 0);
        Put16(head, 1000);
        while (head.Count < 50) head.Add(0);
        Put16(head, 0);
        Put16(head, 0);
        tables.Add(("head", head));
        var hhea = new List<byte>();
        Put32(hhea, 0x00010000);
        Put16(hhea, 800);
        Put16(hhea, -200 & 0xFFFF);
        Put16(hhea, 0);
        while (hhea.Count < 34) hhea.Add(0);
        Put16(hhea, count);
        tables.Add(("hhea", hhea));
        var hmtx = new List<byte>();
        for (var g = 0; g < count; g++) {
            Put16(hmtx, 400 + (g * 37) % 300);
            Put16(hmtx, 0);
        }
        tables.Add(("hmtx", hmtx));
        var loca = new List<byte>();
        for (var g = 0; g <= count; g++) Put16(loca, 0);
        tables.Add(("loca", loca));
        var maxp = new List<byte>();
        Put32(maxp, 0x00005000);
        Put16(maxp, count);
        tables.Add(("maxp", maxp));

        const int f = 71;
        var ligatures = new (int, int[])[] { (99, [f, 74]), (98, [f]), (96, [74]), (97, [77]) };
        var ligSet = new List<byte>();
        Put16(ligSet, ligatures.Length);
        var at = 2 + 2 * ligatures.Length;
        foreach (var (_, rest) in ligatures) {
            Put16(ligSet, at);
            at += 4 + 2 * rest.Length;
        }
        foreach (var (glyph, rest) in ligatures) {
            Put16(ligSet, glyph);
            Put16(ligSet, rest.Length + 1);
            foreach (var g in rest) Put16(ligSet, g);
        }
        var liga = new List<byte>();
        foreach (var v in new[] { 1, 8, 1, 14, 1, 1, f }) Put16(liga, v);
        liga.AddRange(ligSet);
        tables.Add(("GSUB", LayoutTable("liga", [LookupBytes(4, liga)])));

        var records = new List<byte>();
        for (var c1 = 0; c1 < 4; c1++) {
            for (var c2 = 0; c2 < 5; c2++) Put16(records, -((c1 * 5 + c2) * 7 % 40));
        }
        var body = new List<byte>();
        foreach (var v in new[] { 2, 1, 1, count - 1, 0 }) Put16(body, v);
        foreach (var k in new[] { 1, 2 }) {
            Put16(body, 1);
            Put16(body, 1);
            Put16(body, count - 1);
            for (var g = 1; g < count; g++) Put16(body, k == 1 ? g % 4 : g * 3 % 5);
        }
        var b = 16 + records.Count;
        var pairs2 = new List<byte>();
        foreach (var v in new[] { 2, b, 4, 0, b + 10, b + 10 + 6 + 2 * (count - 1), 4, 5 }) Put16(pairs2, v);
        pairs2.AddRange(records);
        pairs2.AddRange(body);

        var pairs1 = new List<byte>();
        const int capitals = 26;
        var seconds = new[] { 66, 70, 80, 83, 90 };
        foreach (var v in new[] { 1, 10 + 2 * capitals, 4, 0, capitals }) Put16(pairs1, v);
        var setsAt = 10 + 2 * capitals + 4 + 2 * capitals;
        var setSize = 2 + 4 * seconds.Length;
        for (var k = 0; k < capitals; k++) Put16(pairs1, setsAt + k * setSize);
        Put16(pairs1, 1);
        Put16(pairs1, capitals);
        for (var k = 0; k < capitals; k++) Put16(pairs1, 34 + k);
        for (var k = 0; k < capitals; k++) {
            Put16(pairs1, seconds.Length);
            for (var n = 0; n < seconds.Length; n++) {
                Put16(pairs1, seconds[n]);
                Put16(pairs1, -(20 + (k * 11 + n * 17) % 60) & 0xFFFF);
            }
        }
        tables.Add(("GPOS", LayoutTable("kern", [LookupBytes(2, pairs2), LookupBytes(2, pairs1)])));

        var font = new List<byte>();
        Put32(font, 0x00010000);
        Put16(font, tables.Count);
        Put16(font, 0);
        Put16(font, 0);
        Put16(font, 0);
        var offset = 12 + 16 * tables.Count;
        foreach (var (tag, data) in tables) {
            foreach (var c in tag) font.Add((byte)c);
            Put32(font, 0);
            Put32(font, offset);
            Put32(font, data.Count);
            offset += (data.Count + 3) / 4 * 4;
        }
        foreach (var (_, data) in tables) {
            font.AddRange(data);
            while (font.Count % 4 != 0) font.Add(0);
        }
        return font.ToArray();
    }

    static string Paragraph() {
        string[] words = ["office", "fluffy", "fit", "Typography", "AVATAR", "waffle", "Kerning", "finally", "efficient", "The", "quick", "flow",
                          "affix", "To", "Yours", "different", "flag", "of", "Wave", "coffee"];
        uint state = 11;
        var text = new System.Text.StringBuilder();
        for (var k = 0; k < 200; k++) {
            state = unchecked(state * 1103515245 + 12345);
            if (k > 0) text.Append(k % 13 == 0 ? ", " : " ");
            text.Append(words[(int)(state >> 16) % words.Length]);
        }
        return text.Append('.').ToString();
    }

    static string Run(FontSample.Font font, Layout layout, string text) {
        var glyphs = Shaper.Shape(text, font, layout);
        long check = 0;
        long x = 0;
        for (var k = 0; k < glyphs.Count; k++) {
            var g = glyphs[k];
            check += g.Glyph * (k % 7 + 1) + g.Cluster;
            x += g.XAdvance + g.XOffset;
        }
        return $"{glyphs.Count} {check} {x}";
    }

    public record struct ShapedGlyph(int Glyph, int Cluster, int XAdvance, int YAdvance, int XOffset, int YOffset);

    struct LayoutGlyph {
        public int Glyph, Cluster, CodePoint, GlyphClass, MarkClass, Ligature, Component, Components;
        public bool Multiplied, Ignorable;
    }

    struct LayoutPosition {
        public int XAdvance, YAdvance, XOffset, YOffset, Chain, Attachment;
    }

    /// A layout table's bytes read bounded, as LayoutBytes.
    readonly struct Bytes(byte[] bytes, int start, int length) {
        public readonly int Length = length;
        public int U16(int at) => at < 0 || at > Length - 2 ? 0 : BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(start + at));
        public int I16(int at) => at < 0 || at > Length - 2 ? 0 : BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(start + at));
        public uint U32(int at) => at < 0 || at > Length - 4 ? 0 : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(start + at));

        public int Coverage(int at, int glyph) {
            var format = U16(at);
            if (format == 1) {
                int low = 0, high = U16(at + 2);
                while (low < high) {
                    var mid = (low + high) / 2;
                    var g = U16(at + 4 + 2 * mid);
                    if (g < glyph) low = mid + 1;
                    else if (g > glyph) high = mid;
                    else return mid;
                }
            } else if (format == 2) {
                int low = 0, high = U16(at + 2);
                while (low < high) {
                    var mid = (low + high) / 2;
                    var r = at + 4 + 6 * mid;
                    if (U16(r + 2) < glyph) low = mid + 1;
                    else if (U16(r) > glyph) high = mid;
                    else return U16(r + 4) + glyph - U16(r);
                }
            }
            return -1;
        }

        public int Class(int at, int glyph) {
            var format = U16(at);
            if (format == 1) {
                var first = U16(at + 2);
                if (glyph >= first && glyph - first < U16(at + 4)) return U16(at + 6 + 2 * (glyph - first));
            } else if (format == 2) {
                int low = 0, high = U16(at + 2);
                while (low < high) {
                    var mid = (low + high) / 2;
                    var r = at + 4 + 6 * mid;
                    if (U16(r + 2) < glyph) low = mid + 1;
                    else if (U16(r) > glyph) high = mid;
                    else return U16(r + 4);
                }
            }
            return 0;
        }
    }

    record struct Lookup(int Type, int Flag, int MarkSet, List<int> Subtables);

    sealed class Table(Bytes data, int extensionType) {
        public readonly Bytes Data = data;
        int LookupList => Data.U16(8);

        public Lookup Lookup(int index) {
            var result = new Lookup(0, 0, 0, []);
            if (index >= Data.U16(LookupList)) return result;
            var at = LookupList + Data.U16(LookupList + 2 + 2 * index);
            var declared = Data.U16(at);
            var type = declared;
            var flag = Data.U16(at + 2);
            var count = Data.U16(at + 4);
            var markSet = (flag & 0x10) != 0 ? Data.U16(at + 6 + 2 * count) : 0;
            for (var k = 0; k < count; k++) {
                var s = at + Data.U16(at + 6 + 2 * k);
                if (declared == extensionType) {
                    if (Data.U16(s) != 1) continue;
                    var wrapped = Data.U16(s + 2);
                    var offset = (int)Data.U32(s + 4);
                    if (wrapped == extensionType || offset == 0 || s + offset >= Data.Length) continue;
                    if (result.Subtables.Count == 0) type = wrapped;
                    else if (type != wrapped) continue;
                    result.Subtables.Add(s + offset);
                } else {
                    result.Subtables.Add(s);
                }
            }
            return result with { Type = type, Flag = flag, MarkSet = markSet };
        }

        public int Script(uint tag) {
            var list = Data.U16(4);
            var count = Data.U16(list);
            foreach (var wanted in new[] { tag, Tag("DFLT"), Tag("dflt"), Tag("latn") }) {
                for (var k = 0; k < count; k++) {
                    var r = list + 2 + 6 * k;
                    if (Data.U32(r) == wanted) {
                        var offset = Data.U16(r + 4);
                        return offset == 0 ? 0 : list + offset;
                    }
                }
            }
            return 0;
        }

        public int LanguageSystem(int script) {
            if (script == 0) return 0;
            var offset = Data.U16(script);
            return offset == 0 ? 0 : script + offset;
        }

        public bool HasFeature(uint tag) {
            var list = Data.U16(6);
            for (var k = 0; k < Data.U16(list); k++) {
                if (Data.U32(list + 2 + 6 * k) == tag) return true;
            }
            return false;
        }

        public List<int> Lookups(int system, List<uint> wanted) {
            var result = new List<int>();
            if (system == 0) return result;
            var list = Data.U16(6);
            var features = Data.U16(list);
            var lookups = Data.U16(LookupList);
            var taken = new List<uint>();
            var required = Data.U16(system + 2);
            var count = Data.U16(system + 4);
            for (var k = -1; k < count; k++) {
                var index = k < 0 ? required : Data.U16(system + 6 + 2 * k);
                if (index == 0xFFFF || index >= features) continue;
                var r = list + 2 + 6 * index;
                var tag = Data.U32(r);
                if (k >= 0 && (!wanted.Contains(tag) || taken.Contains(tag))) continue;
                taken.Add(tag);
                var feature = list + Data.U16(r + 4);
                for (var n = 0; n < Data.U16(feature + 2); n++) {
                    var lookup = Data.U16(feature + 4 + 2 * n);
                    if (lookup < lookups && !result.Contains(lookup)) result.Add(lookup);
                }
            }
            result.Sort();
            return result;
        }
    }

    static uint Tag(string name) {
        uint tag = 0;
        var n = 0;
        foreach (var c in name) {
            if (n == 4) break;
            tag = tag << 8 | c;
            n++;
        }
        for (; n < 4; n++) tag = tag << 8 | 0x20;
        return tag;
    }

    sealed class Layout {
        public readonly Table Gsub, Gpos;
        public readonly bool HasGsub, HasGpos;

        public Layout(byte[] bytes) {
            var count = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4));
            Bytes gsub = new(bytes, 0, 0), gpos = new(bytes, 0, 0);
            for (var k = 0; k < count; k++) {
                var at = 12 + 16 * k;
                var tag = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
                var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 8));
                var length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 12));
                if (tag == Tag("GSUB")) gsub = new(bytes, offset, length);
                if (tag == Tag("GPOS")) gpos = new(bytes, offset, length);
            }
            HasGsub = gsub.Length > 0;
            HasGpos = gpos.Length > 0;
            Gsub = new Table(gsub, 7);
            Gpos = new Table(gpos, 9);
        }
    }

    /// The engine as LayoutEngine: GSUB's ligatures and GPOS's pairs of the
    /// benchmark's font (the other lookup types are not reached by it).
    sealed class Engine(List<LayoutGlyph> glyphs, Table table) {
        public List<LayoutGlyph> Glyphs = glyphs;
        public List<LayoutPosition> Positions = [];
        public Table Table = table;
        public Bytes Data = table.Data;
        public bool Substituting = true;
        int nextLigature = 1;
        int budget = 64 * glyphs.Count + 4096;

        const int Removed = -1;
        bool removed;

        static bool Skips(in LayoutGlyph g, int flag) {
            return g.GlyphClass switch {
                Removed => true,
                1 => (flag & 0x2) != 0,
                2 => (flag & 0x4) != 0,
                3 => (flag & 0x8) != 0 || ((flag >> 8) != 0 && g.MarkClass != flag >> 8),
                _ => false,
            };
        }

        int Next(int from, int flag) {
            for (var j = from + 1; j < Glyphs.Count; j++) {
                if (!Skips(Glyphs[j], flag) && !Glyphs[j].Ignorable) return j;
            }
            return -1;
        }

        List<int> MatchInput(int start, int count, int array, int flag) {
            var result = new List<int> { start };
            var j = start;
            for (var k = 0; k < count - 1; k++) {
                j++;
                var found = false;
                while (j < Glyphs.Count) {
                    var g = Glyphs[j];
                    if (Skips(g, flag)) { j++; continue; }
                    if (g.Glyph == Data.U16(array + 2 * k)) { found = true; break; }
                    if (g.Ignorable) { j++; continue; }
                    break;
                }
                if (!found) return [];
                result.Add(j);
            }
            return result;
        }

        static ulong DigestRange(int first, int last, int shift) {
            int a = first >> shift, b = last >> shift;
            if (b - a >= 63) return ~0UL;
            ulong mask = 0;
            for (var k = a; k <= b; k++) mask |= 1UL << (k & 63);
            return mask;
        }

        struct Digest {
            public ulong Low, Middle, High;
            public readonly bool MayHave(int g) => ((Low >> (g & 63)) & 1) != 0 && ((Middle >> ((g >> 4) & 63)) & 1) != 0 && ((High >> ((g >> 9) & 63)) & 1) != 0;
            public void Add(int first, int last) {
                Low |= DigestRange(first, last, 0);
                Middle |= DigestRange(first, last, 4);
                High |= DigestRange(first, last, 9);
            }
        }

        void AddCoverage(ref Digest digest, int at) {
            var format = Data.U16(at);
            var count = Data.U16(at + 2);
            if (format == 1) {
                for (var k = 0; k < count; k++) {
                    var g = Data.U16(at + 4 + 2 * k);
                    digest.Add(g, g);
                }
            } else if (format == 2) {
                for (var k = 0; k < count; k++) {
                    var r = at + 4 + 6 * k;
                    if (Data.U16(r) <= Data.U16(r + 2)) digest.Add(Data.U16(r), Data.U16(r + 2));
                }
            } else {
                digest = new Digest { Low = ~0UL, Middle = ~0UL, High = ~0UL };
            }
        }

        Digest DigestOf(Lookup lookup) {
            var digest = new Digest();
            foreach (var s in lookup.Subtables) {
                var type = lookup.Type;
                var format = Data.U16(s);
                var context = Substituting ? type is 5 or 6 : type is 7 or 8;
                if (context && format == 3) {
                    if ((Substituting && type == 5) || (!Substituting && type == 7)) AddCoverage(ref digest, s + Data.U16(s + 6));
                    else AddCoverage(ref digest, s + Data.U16(s + 4 + 2 * Data.U16(s + 2) + 2));
                } else {
                    AddCoverage(ref digest, s + Data.U16(s + 2));
                }
                if (digest.Low == ~0UL && digest.Middle == ~0UL && digest.High == ~0UL) break;
            }
            return digest;
        }

        public void ApplyLookups(List<int> lookups) {
            foreach (var index in lookups) {
                var lookup = Table.Lookup(index);
                if (lookup.Subtables.Count == 0) continue;
                var digest = DigestOf(lookup);
                var i = 0;
                while (i < Glyphs.Count && budget > 0) {
                    if (!digest.MayHave(Glyphs[i].Glyph) || Skips(Glyphs[i], lookup.Flag)) { i++; continue; }
                    var before = Glyphs.Count;
                    var next = ApplySubtables(lookup, i);
                    i = next < 0 || (next <= i && Glyphs.Count >= before) ? i + 1 : next;
                }
                Compact();
            }
        }

        void Compact() {
            if (!removed) return;
            var to = 0;
            for (var from = 0; from < Glyphs.Count; from++) {
                if (Glyphs[from].GlyphClass != Removed) {
                    if (to != from) Glyphs[to] = Glyphs[from];
                    to++;
                }
            }
            Glyphs.RemoveRange(to, Glyphs.Count - to);
            removed = false;
        }

        int ApplySubtables(Lookup lookup, int i) {
            if (--budget <= 0) return -1;
            foreach (var s in lookup.Subtables) {
                var next = Substituting ? Substitute(lookup.Type, s, i, lookup.Flag) : Position(lookup.Type, s, i, lookup.Flag);
                if (next >= 0) return next;
            }
            return -1;
        }

        int Substitute(int type, int s, int i, int flag) {
            if (type != 4) return -1;
            var covered = Data.Coverage(s + Data.U16(s + 2), Glyphs[i].Glyph);
            if (Data.U16(s) != 1 || covered < 0 || covered >= Data.U16(s + 4)) return -1;
            var set = s + Data.U16(s + 6 + 2 * covered);
            for (var l = 0; l < Data.U16(set); l++) {
                var ligature = set + Data.U16(set + 2 + 2 * l);
                var count = Data.U16(ligature + 2);
                if (count == 0) continue;
                var matched = MatchInput(i, count, ligature + 4, flag);
                if (matched.Count == 0) continue;
                return Ligate(matched, Data.U16(ligature));
            }
            return -1;
        }

        void MergeClusters(int start, int end) {
            if (end - start < 2) return;
            var cluster = Glyphs[start].Cluster;
            for (var j = start; j < end; j++) cluster = Math.Min(cluster, Glyphs[j].Cluster);
            var first = start;
            while (first > 0 && Glyphs[first - 1].Cluster == Glyphs[first].Cluster) first--;
            var last = end;
            while (last < Glyphs.Count && Glyphs[last].Cluster == Glyphs[last - 1].Cluster) last++;
            for (var j = first; j < last; j++) {
                var g = Glyphs[j];
                g.Cluster = cluster;
                Glyphs[j] = g;
            }
        }

        // Along the run, as OpenTypeShaper's ligate at depth 0: the other
        // components marked removed, the run closed up after the lookup.
        int Ligate(List<int> matched, int ligatureGlyph) {
            var first = matched[0];
            var last = matched[^1];
            var allMarks = true;
            foreach (var p in matched) {
                if (Glyphs[p].GlyphClass != 3) allMarks = false;
            }
            MergeClusters(first, last + 1);
            var id = allMarks ? 0 : nextLigature;
            if (!allMarks) nextLigature = nextLigature % 255 + 1;
            var info = Glyphs[first];
            info.Glyph = ligatureGlyph;
            info.Ignorable = false;
            if (!allMarks) info.GlyphClass = 2;
            info.Ligature = id;
            info.Component = 0;
            info.Components = matched.Count;
            info.Multiplied = false;
            int soFar = 0, previous = 1, k = 0;
            for (var j = first; j <= last; j++) {
                var g = Glyphs[j];
                if (k < matched.Count && matched[k] == j) {
                    previous = g.GlyphClass == 2 ? g.Components : 1;
                    soFar += previous;
                    k++;
                    if (j > first) {
                        g.GlyphClass = Removed;
                        Glyphs[j] = g;
                    }
                    continue;
                }
                if (g.GlyphClass == Removed) continue;
                if (id != 0) {
                    var comp = g.Component == 0 ? previous : g.Component;
                    g.Component = soFar - previous + Math.Min(comp, previous);
                    g.Ligature = id;
                    Glyphs[j] = g;
                }
            }
            Glyphs[first] = info;
            removed = true;
            return last + 1;
        }

        static int ValueSize(int format) => 2 * System.Numerics.BitOperations.PopCount((uint)(format & 0xFF));

        void Adjust(int i, int format, int at) {
            var p = Positions[i];
            if ((format & 0x1) != 0) { p.XOffset += Data.I16(at); at += 2; }
            if ((format & 0x2) != 0) { p.YOffset += Data.I16(at); at += 2; }
            if ((format & 0x4) != 0) { p.XAdvance += Data.I16(at); at += 2; }
            if ((format & 0x8) != 0) p.YAdvance += Data.I16(at);
            Positions[i] = p;
        }

        int Position(int type, int s, int i, int flag) {
            if (type != 2) return -1;
            var format = Data.U16(s);
            var covered = Data.Coverage(s + Data.U16(s + 2), Glyphs[i].Glyph);
            if (covered < 0) return -1;
            var j = Next(i, flag);
            if (j < 0) return -1;
            int format1 = Data.U16(s + 4), format2 = Data.U16(s + 6);
            int size1 = ValueSize(format1), size2 = ValueSize(format2);
            var second = Glyphs[j].Glyph;
            var record = 0;
            if (format == 1) {
                if (covered >= Data.U16(s + 8)) return -1;
                var set = s + Data.U16(s + 10 + 2 * covered);
                var size = 2 + size1 + size2;
                int low = 0, high = Data.U16(set);
                while (low < high) {
                    var mid = (low + high) / 2;
                    var r = set + 2 + size * mid;
                    var g = Data.U16(r);
                    if (g < second) low = mid + 1;
                    else if (g > second) high = mid;
                    else { record = r + 2; break; }
                }
                if (record == 0) return -1;
            } else if (format == 2) {
                var class1 = Data.Class(s + Data.U16(s + 8), Glyphs[i].Glyph);
                var class2 = Data.Class(s + Data.U16(s + 10), second);
                int count1 = Data.U16(s + 12), count2 = Data.U16(s + 14);
                if (class1 >= count1 || class2 >= count2) return -1;
                record = s + 16 + (class1 * count2 + class2) * (size1 + size2);
            } else {
                return -1;
            }
            Adjust(i, format1, record);
            Adjust(j, format2, record + size1);
            return format2 != 0 ? j + 1 : j;
        }

        public void KernPairs(FontSample.Font font) {
            var i = 0;
            while (i < Glyphs.Count) {
                if (Glyphs[i].GlyphClass == 3 || Glyphs[i].Ignorable) { i++; continue; }
                var j = Next(i, 0x8);
                if (j < 0) break;
                var kern = font.Kerning(Glyphs[i].Glyph, Glyphs[j].Glyph);
                if (kern != 0) {
                    var a = Positions[i];
                    var b = Positions[j];
                    a.XAdvance += kern >> 1;
                    b.XAdvance += kern - (kern >> 1);
                    b.XOffset += kern - (kern >> 1);
                    Positions[i] = a;
                    Positions[j] = b;
                }
                i = j;
            }
        }

        public void FinishOffsets() {
            for (var i = 0; i < Positions.Count; i++) Propagate(i, 0);
        }

        void Propagate(int i, int depth) {
            var p = Positions[i];
            if (p.Chain == 0) return;
            var j = i + p.Chain;
            p.Chain = 0;
            Positions[i] = p;
            if (j < 0 || j >= Positions.Count || depth > 64) return;
            Propagate(j, depth + 1);
            p = Positions[i];
            var q = Positions[j];
            if (p.Attachment == 2) {
                p.YOffset += q.YOffset;
            } else if (j < i) {
                p.XOffset += q.XOffset;
                p.YOffset += q.YOffset;
                for (var k = j; k < i; k++) {
                    p.XOffset -= Positions[k].XAdvance;
                    p.YOffset -= Positions[k].YAdvance;
                }
            }
            Positions[i] = p;
        }
    }

    static class Shaper {
        static readonly string[] SubstitutionFeatures = ["ccmp", "locl", "rlig", "calt", "clig", "liga", "rclt", "ltra", "ltrm"];
        static readonly string[] PositioningFeatures = ["abvm", "blwm", "mark", "mkmk", "curs", "dist", "kern", "ltra", "ltrm"];

        static List<uint> Wanted(string[] names) {
            var tags = new List<uint>();
            foreach (var n in names) tags.Add(Tag(n));
            return tags;
        }

        public static List<ShapedGlyph> Shape(string text, FontSample.Font font, Layout layout) {
            var codes = new List<int>();
            var offsets = new List<int>();
            var offset = 0;
            foreach (var rune in text.EnumerateRunes()) {
                codes.Add(rune.Value);
                offsets.Add(offset);
                offset += rune.Utf8SequenceLength;
            }
            var result = new List<ShapedGlyph>(codes.Count);
            int start = 0;
            uint current = 0;
            for (var k = 0; k < codes.Count; k++) {
                var s = ScriptTag(codes[k]);
                if (s == 0) continue;
                if (current == 0) current = s;
                else if (s != current) {
                    ShapeRun(codes, offsets, start, k, current, layout, font, result);
                    start = k;
                    current = s;
                }
            }
            if (start < codes.Count) ShapeRun(codes, offsets, start, codes.Count, current == 0 ? Tag("DFLT") : current, layout, font, result);
            return result;
        }

        static void ShapeRun(List<int> codes, List<int> offsets, int start, int end, uint script, Layout layout, FontSample.Font font, List<ShapedGlyph> result) {
            var glyphs = new List<LayoutGlyph>(end - start);
            for (var k = start; k < end; k++) {
                var code = codes[k];
                var glyph = font.Glyph(code);
                var ignorable = IsDefaultIgnorable(code);
                var category = CharUnicodeInfo.GetUnicodeCategory(code);
                var isMark = category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
                var cluster = offsets[k];
                if (glyphs.Count > 0 && (isMark || code == 0x200D)) cluster = glyphs[^1].Cluster;
                glyphs.Add(new LayoutGlyph {
                    Glyph = glyph, Cluster = cluster, CodePoint = code, MarkClass = 0,
                    GlyphClass = category == UnicodeCategory.NonSpacingMark && !ignorable ? 3 : 1, Components = 1, Ignorable = ignorable,
                });
            }
            var engine = new Engine(glyphs, layout.Gsub);
            var positioned = false;
            var gposKern = false;
            if (layout.HasGsub) {
                var system = layout.Gsub.LanguageSystem(layout.Gsub.Script(script));
                engine.ApplyLookups(layout.Gsub.Lookups(system, Wanted(["rvrn"])));
                engine.ApplyLookups(layout.Gsub.Lookups(system, Wanted(SubstitutionFeatures)));
            }
            engine.Positions = new List<LayoutPosition>(engine.Glyphs.Count);
            foreach (var g in engine.Glyphs) engine.Positions.Add(new LayoutPosition { XAdvance = font.Advance(g.Glyph) });
            if (layout.HasGpos) {
                positioned = true;
                gposKern = layout.Gpos.HasFeature(Tag("kern"));
                engine.Table = layout.Gpos;
                engine.Data = layout.Gpos.Data;
                engine.Substituting = false;
                var system = layout.Gpos.LanguageSystem(layout.Gpos.Script(script));
                engine.ApplyLookups(layout.Gpos.Lookups(system, Wanted(PositioningFeatures)));
            }
            if (!gposKern) engine.KernPairs(font);
            for (var i = 0; i < engine.Glyphs.Count; i++) {
                var p = engine.Positions[i];
                if (engine.Glyphs[i].GlyphClass == 3) {
                    if (!positioned) {
                        p.XOffset -= p.XAdvance;
                        p.YOffset -= p.YAdvance;
                    }
                    p.XAdvance = 0;
                    p.YAdvance = 0;
                }
                if (engine.Glyphs[i].Ignorable) p = new LayoutPosition { Chain = p.Chain, Attachment = p.Attachment };
                engine.Positions[i] = p;
            }
            engine.FinishOffsets();
            var space = font.Glyph(' ');
            for (var i = 0; i < engine.Glyphs.Count; i++) {
                var g = engine.Glyphs[i];
                var p = engine.Positions[i];
                result.Add(new ShapedGlyph(g.Ignorable ? space : g.Glyph, g.Cluster, p.XAdvance, p.YAdvance, p.XOffset, p.YOffset));
            }
        }

        static bool IsDefaultIgnorable(int c) {
            if (c < 0xAD) return false;
            return c == 0xAD || c == 0x34F || c == 0x61C || (c >= 0x17B4 && c <= 0x17B5) || (c >= 0x180B && c <= 0x180F)
                || (c >= 0x200B && c <= 0x200F) || (c >= 0x202A && c <= 0x202E) || (c >= 0x2060 && c <= 0x206F)
                || (c >= 0xFE00 && c <= 0xFE0F) || c == 0xFEFF || (c >= 0xFFF0 && c <= 0xFFF8)
                || (c >= 0x1D173 && c <= 0x1D17A) || (c >= 0xE0000 && c <= 0xE0FFF);
        }

        /// The script tags of OpenTypeShaper's scriptTag, for Latin and the
        /// characters of no script; the benchmark's text has no others.
        static uint ScriptTag(int c) {
            if (c < 0x41) return 0;
            if ((c >= 0x41 && c <= 0x5A) || (c >= 0x61 && c <= 0x7A) || c == 0xAA || c == 0xBA || (c >= 0xC0 && c <= 0x24F && c != 0xD7 && c != 0xF7)) return 0x6C61746E;
            if (c < 0x370) return 0;
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            return category is UnicodeCategory.OtherLetter or UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter ? 0x44464C54u : 0;
        }
    }
}
