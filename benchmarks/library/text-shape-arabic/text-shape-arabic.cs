// A paragraph of Arabic of 1,500 characters or so shaped right to left with
// the default features, in the font the Sable side makes (GSUB `fina`,
// `init` and `medi` single substitutions and an `rlig` ligature, GPOS
// `mark` mark-to-base). .NET has no OpenType shaper of its own, so this is
// OpenTypeShaper's algorithm in C#: the direction found from the first
// strong character, the script runs found and mapped by the cmap
// (FontSample.Font), each run's scalars mirrored where they have a mirror
// (or marked for `rtlm`), the marks after each base sorted by their
// combining classes (Arabic's, shadda first) and composed where they
// compose, the joining forms found by Arabic joining, the lookups of each
// stage applied to the glyphs of their features' forms, the ligatures made
// with their clusters merged, the marks attached, and the glyphs put in the
// order they are drawn. .NET has no Joining_Type and no combining classes,
// so the port has them for the scalars the text can have.
using System.Buffers.Binary;
using System.Globalization;

[Benchmark("library/text-shape-arabic")]
static class LibraryTextShapeArabic {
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

    static void PutTag(List<byte> b, string tag) {
        foreach (var c in tag) b.Add((byte)c);
    }

    static List<byte> LayoutTable(string[] features, int[][] lookupsOf, List<List<byte>> lookups) {
        var scripts = new List<byte>();
        Put16(scripts, 1);
        PutTag(scripts, "arab");
        Put16(scripts, 8);
        Put16(scripts, 4);
        Put16(scripts, 0);
        Put16(scripts, 0);
        Put16(scripts, 0xFFFF);
        Put16(scripts, features.Length);
        for (var k = 0; k < features.Length; k++) Put16(scripts, k);
        var list = new List<byte>();
        Put16(list, features.Length);
        var at = 2 + 6 * features.Length;
        for (var k = 0; k < features.Length; k++) {
            PutTag(list, features[k]);
            Put16(list, at);
            at += 4 + 2 * lookupsOf[k].Length;
        }
        for (var k = 0; k < features.Length; k++) {
            Put16(list, 0);
            Put16(list, lookupsOf[k].Length);
            foreach (var l in lookupsOf[k]) Put16(list, l);
        }
        var lookupList = new List<byte>();
        Put16(lookupList, lookups.Count);
        var next = 2 + 2 * lookups.Count;
        foreach (var l in lookups) {
            Put16(lookupList, next);
            next += l.Count;
        }
        foreach (var l in lookups) lookupList.AddRange(l);
        var table = new List<byte>();
        Put32(table, 0x00010000);
        Put16(table, 10);
        Put16(table, 10 + scripts.Count);
        Put16(table, 10 + scripts.Count + list.Count);
        table.AddRange(scripts);
        table.AddRange(list);
        table.AddRange(lookupList);
        return table;
    }

    static List<byte> LookupBytes(int type, int flag, List<byte> subtable) {
        var l = new List<byte>();
        Put16(l, type);
        Put16(l, flag);
        Put16(l, 1);
        Put16(l, 8);
        l.AddRange(subtable);
        return l;
    }

    static List<byte> CoverageBytes(List<int> glyphs) {
        var c = new List<byte>();
        Put16(c, 1);
        Put16(c, glyphs.Count);
        foreach (var g in glyphs) Put16(c, g);
        return c;
    }

    static List<byte> Single(List<int> from, List<int> to) {
        var s = new List<byte>();
        Put16(s, 2);
        Put16(s, 6 + 2 * to.Count);
        Put16(s, to.Count);
        foreach (var g in to) Put16(s, g);
        s.AddRange(CoverageBytes(from));
        return s;
    }

    // The letters U+0621 to U+064A: Joining_Type (ArabicShaping.txt).
    const string Joining = "URRRRDRDRDDDDDRRRRDDDDDDDDDDDDDCDDDDDDDRDD";
    const int LetterCount = 42;
    static int LetterGlyph(int k) => 2 + k;
    static int FinalGlyph(int k) => 46 + k;
    static int InitialGlyph(int k) => 90 + k;
    static int MedialGlyph(int k) => 134 + k;
    const int LamAlef = 178, LamAlefFinal = 179, FirstMark = 180, FullStop = 188, ArabicComma = 189, GlyphCount = 190;

    static byte[] MakeFont() {
        var tables = new List<(string, List<byte>)>();
        (int, int, int)[] segments = [(0x20, 0x20, 1), (0x2E, 0x2E, FullStop), (0x60C, 0x60C, ArabicComma), (0x621, 0x64A, 2),
                                      (0x64B, 0x652, FirstMark), (0xFFFF, 0xFFFF, 0)];
        var sub = new List<byte>();
        Put16(sub, 4);
        Put16(sub, 16 + 8 * segments.Length);
        Put16(sub, 0);
        Put16(sub, 2 * segments.Length);
        Put16(sub, 8);
        Put16(sub, 2);
        Put16(sub, 2 * segments.Length - 8);
        foreach (var (_, last, _) in segments) Put16(sub, last);
        Put16(sub, 0);
        foreach (var (first, _, _) in segments) Put16(sub, first);
        foreach (var (first, _, glyph) in segments) Put16(sub, first == 0xFFFF ? 1 : (glyph - first) & 0xFFFF);
        foreach (var _ in segments) Put16(sub, 0);
        var cmap = new List<byte>();
        Put16(cmap, 0);
        Put16(cmap, 1);
        Put16(cmap, 3);
        Put16(cmap, 1);
        Put32(cmap, 12);
        cmap.AddRange(sub);
        tables.Add(("cmap", cmap));
        var gdef = new List<byte>();
        Put32(gdef, 0x00010000);
        Put16(gdef, 12);
        Put16(gdef, 0);
        Put16(gdef, 0);
        Put16(gdef, 0);
        Put16(gdef, 2);
        Put16(gdef, 3);
        foreach (var (first, last, cls) in new[] { (1, FirstMark - 1, 1), (FirstMark, FirstMark + 7, 3), (FullStop, ArabicComma, 1) }) {
            Put16(gdef, first);
            Put16(gdef, last);
            Put16(gdef, cls);
        }
        tables.Add(("GDEF", gdef));
        tables.Add(("glyf", []));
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
        Put16(hhea, GlyphCount);
        tables.Add(("hhea", hhea));
        var hmtx = new List<byte>();
        for (var g = 0; g < GlyphCount; g++) {
            Put16(hmtx, g >= FirstMark && g < FullStop ? 0 : 300 + (g * 53) % 400);
            Put16(hmtx, 0);
        }
        tables.Add(("hmtx", hmtx));
        var loca = new List<byte>();
        for (var g = 0; g <= GlyphCount; g++) Put16(loca, 0);
        tables.Add(("loca", loca));
        var maxp = new List<byte>();
        Put32(maxp, 0x00005000);
        Put16(maxp, GlyphCount);
        tables.Add(("maxp", maxp));

        List<int> finals = [], finalForms = [], duals = [], initials = [], medials = [];
        for (var k = 0; k < LetterCount; k++) {
            var type = Joining[k];
            if (type is 'D' or 'R') {
                finals.Add(LetterGlyph(k));
                finalForms.Add(FinalGlyph(k));
            }
            if (type == 'D') {
                duals.Add(LetterGlyph(k));
                initials.Add(InitialGlyph(k));
                medials.Add(MedialGlyph(k));
            }
        }
        const int lam = 0x644 - 0x621, alef = 0x627 - 0x621;
        var rlig = new List<byte>();
        Put16(rlig, 1);
        Put16(rlig, 10);
        Put16(rlig, 2);
        Put16(rlig, 10 + 8);
        Put16(rlig, 10 + 8 + 10);
        rlig.AddRange(CoverageBytes([InitialGlyph(lam), MedialGlyph(lam)]));
        foreach (var ligature in new[] { LamAlef, LamAlefFinal }) {
            Put16(rlig, 1);
            Put16(rlig, 4);
            Put16(rlig, ligature);
            Put16(rlig, 2);
            Put16(rlig, FinalGlyph(alef));
        }
        tables.Add(("GSUB", LayoutTable(["fina", "init", "medi", "rlig"], [[0], [1], [2], [3]],
            [LookupBytes(1, 0, Single(finals, finalForms)), LookupBytes(1, 0, Single(duals, initials)), LookupBytes(1, 0, Single(duals, medials)),
             LookupBytes(4, 0x8, rlig)])));

        const int markCount = 8;
        var markBase = new List<byte>();
        var markCoverage = CoverageBytes([180, 181, 182, 183, 184, 185, 186, 187]);
        var baseGlyphs = new List<int>();
        for (var g = 2; g < FirstMark; g++) baseGlyphs.Add(g);
        var baseCoverage = CoverageBytes(baseGlyphs);
        var markArray = 12 + markCoverage.Count + baseCoverage.Count;
        var markArraySize = 2 + 4 * markCount + 6 * markCount;
        Put16(markBase, 1);
        Put16(markBase, 12);
        Put16(markBase, 12 + markCoverage.Count);
        Put16(markBase, 2);
        Put16(markBase, markArray);
        Put16(markBase, markArray + markArraySize);
        markBase.AddRange(markCoverage);
        markBase.AddRange(baseCoverage);
        Put16(markBase, markCount);
        for (var m = 0; m < markCount; m++) {
            Put16(markBase, m is 2 or 5 ? 1 : 0);
            Put16(markBase, 2 + 4 * markCount + 6 * m);
        }
        for (var m = 0; m < markCount; m++) {
            Put16(markBase, 1);
            Put16(markBase, 40 + 10 * m);
            Put16(markBase, m is 2 or 5 ? -40 & 0xFFFF : 620);
        }
        Put16(markBase, baseGlyphs.Count);
        for (var b = 0; b < baseGlyphs.Count; b++) {
            Put16(markBase, 2 + 4 * baseGlyphs.Count + 12 * b);
            Put16(markBase, 2 + 4 * baseGlyphs.Count + 12 * b + 6);
        }
        for (var b = 0; b < baseGlyphs.Count; b++) {
            Put16(markBase, 1);
            Put16(markBase, 100 + (b * 31) % 200);
            Put16(markBase, 700);
            Put16(markBase, 1);
            Put16(markBase, 80 + (b * 17) % 200);
            Put16(markBase, -120 & 0xFFFF);
        }
        tables.Add(("GPOS", LayoutTable(["mark"], [[0]], [LookupBytes(4, 0, markBase)])));

        var font = new List<byte>();
        Put32(font, 0x00010000);
        Put16(font, tables.Count);
        Put16(font, 0);
        Put16(font, 0);
        Put16(font, 0);
        var offset = 12 + 16 * tables.Count;
        foreach (var (tag, data) in tables) {
            PutTag(font, tag);
            Put32(font, 0);
            Put32(font, offset);
            Put32(font, data.Count);
            offset += (data.Count + 3) / 4 * 4;
        }
        foreach (var (_, data) in tables) {
            font.AddRange(data);
            while (font.Count % 4 != 0) font.Add(0);
        }
        return [.. font];
    }

    static string Paragraph() {
        string[] words = [
            "كتاب", "السلام", "مدرسة",
            "بَيْتٌ", "لا", "قلم", "عَلَّمَ",
            "العربية", "محمد", "في", "من",
            "إلى", "شمس", "قَمَرٌ", "جميل",
            "كِتَابٍ", "سيارة", "خبز",
            "القاهرة", "غَدًا",
        ];
        uint state = 11;
        var text = new System.Text.StringBuilder();
        for (var k = 0; k < 200; k++) {
            state = unchecked(state * 1103515245 + 12345);
            if (k > 0) text.Append(k % 13 == 0 ? "، " : " ");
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
            x += g.XAdvance + g.XOffset + g.YOffset;
        }
        return $"{glyphs.Count} {check} {x}";
    }

    public record struct ShapedGlyph(int Glyph, int Cluster, int XAdvance, int YAdvance, int XOffset, int YOffset);

    struct LayoutGlyph {
        public int Glyph, Cluster, CodePoint, GlyphClass, MarkClass, Ligature, Component, Components, Mask;
        public bool Multiplied, Ignorable;
    }

    struct LayoutPosition {
        public int XAdvance, YAdvance, XOffset, YOffset, Chain, Attachment;
    }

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

        public List<uint> FeatureTags(int system) {
            var tags = new List<uint>();
            if (system == 0) return tags;
            var list = Data.U16(6);
            var required = Data.U16(system + 2);
            if (required != 0xFFFF) tags.Add(Data.U32(list + 2 + 6 * required));
            for (var k = 0; k < Data.U16(system + 4); k++) {
                var tag = Data.U32(list + 2 + 6 * Data.U16(system + 6 + 2 * k));
                if (!tags.Contains(tag)) tags.Add(tag);
            }
            return tags;
        }

        public List<int> Lookups(int system, List<uint> wanted, bool includingRequired) {
            var result = new List<int>();
            if (system == 0) return result;
            var list = Data.U16(6);
            var features = Data.U16(list);
            var lookups = Data.U16(LookupList);
            var taken = new List<uint>();
            var required = Data.U16(system + 2);
            var count = Data.U16(system + 4);
            for (var k = includingRequired ? -1 : 0; k < count; k++) {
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
        public readonly Bytes Gdef;
        public readonly bool HasGsub, HasGpos;

        public Layout(byte[] bytes) {
            var count = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4));
            Bytes gsub = new(bytes, 0, 0), gpos = new(bytes, 0, 0), gdef = new(bytes, 0, 0);
            for (var k = 0; k < count; k++) {
                var at = 12 + 16 * k;
                var tag = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
                var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 8));
                var length = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at + 12));
                if (tag == Tag("GSUB")) gsub = new(bytes, offset, length);
                if (tag == Tag("GPOS")) gpos = new(bytes, offset, length);
                if (tag == Tag("GDEF")) gdef = new(bytes, offset, length);
            }
            HasGsub = gsub.Length > 0;
            HasGpos = gpos.Length > 0;
            Gsub = new Table(gsub, 7);
            Gpos = new Table(gpos, 9);
            Gdef = gdef;
        }

        public int GlyphClass(int glyph) => Gdef.Length == 0 || Gdef.U16(4) == 0 ? 0 : Gdef.Class(Gdef.U16(4), glyph);
        public int MarkClass(int glyph) => Gdef.Length == 0 || Gdef.U16(10) == 0 ? 0 : Gdef.Class(Gdef.U16(10), glyph);
    }

    /// The engine as LayoutEngine: the lookup types the benchmark's font
    /// has (single substitution, ligature, mark-to-base), each lookup
    /// applied to the glyphs of its mask.
    sealed class Engine(List<LayoutGlyph> glyphs, Table table, Layout layout) {
        public List<LayoutGlyph> Glyphs = glyphs;
        public List<LayoutPosition> Positions = [];
        public Table Table = table;
        public Bytes Data = table.Data;
        public bool Substituting = true;
        public bool RightToLeft;
        public bool ManualJoiners;
        int lookupMask;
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

        bool Masked(int i) => lookupMask == 0 || (Glyphs[i].Mask & lookupMask) != 0;

        bool Passes(in LayoutGlyph g) {
            if (!g.Ignorable) return false;
            if (Substituting && g.CodePoint == 0x200C) return false;
            return !ManualJoiners || g.CodePoint != 0x200D;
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
                    if (Masked(j) && g.Glyph == Data.U16(array + 2 * k)) { found = true; break; }
                    if (Passes(g)) { j++; continue; }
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
                AddCoverage(ref digest, s + Data.U16(s + 2));
                if (digest.Low == ~0UL && digest.Middle == ~0UL && digest.High == ~0UL) break;
            }
            return digest;
        }

        public void ApplyLookups(List<int> lookups, List<int> masks) {
            for (var n = 0; n < lookups.Count; n++) {
                var given = n < masks.Count ? masks[n] : 0;
                lookupMask = given & 0x7FFF;
                ManualJoiners = (given & 0x8000) != 0;
                var lookup = Table.Lookup(lookups[n]);
                if (lookup.Subtables.Count == 0) continue;
                var digest = DigestOf(lookup);
                var i = 0;
                while (i < Glyphs.Count && budget > 0) {
                    if (!digest.MayHave(Glyphs[i].Glyph) || !Masked(i) || Skips(Glyphs[i], lookup.Flag)) { i++; continue; }
                    var before = Glyphs.Count;
                    var next = ApplySubtables(lookup, i);
                    i = next < 0 || (next <= i && Glyphs.Count >= before) ? i + 1 : next;
                }
                Compact();
            }
            lookupMask = 0;
            ManualJoiners = false;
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

        LayoutGlyph Classified(LayoutGlyph g, int glyph) {
            g.Glyph = glyph;
            g.Ignorable = false;
            if (layout.Gdef.Length > 0) {
                g.GlyphClass = layout.GlyphClass(glyph);
                g.MarkClass = layout.MarkClass(glyph);
            }
            return g;
        }

        int Substitute(int type, int s, int i, int flag) {
            var covered = Data.Coverage(s + Data.U16(s + 2), Glyphs[i].Glyph);
            if (covered < 0) return -1;
            if (type == 1) {
                int replacement;
                if (Data.U16(s) == 1) replacement = (Glyphs[i].Glyph + Data.I16(s + 4)) & 0xFFFF;
                else if (Data.U16(s) == 2 && covered < Data.U16(s + 4)) replacement = Data.U16(s + 6 + 2 * covered);
                else return -1;
                Glyphs[i] = Classified(Glyphs[i], replacement);
                return i + 1;
            }
            if (type != 4 || Data.U16(s) != 1 || covered >= Data.U16(s + 4)) return -1;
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
            var info = Classified(Glyphs[first], ligatureGlyph);
            if (layout.Gdef.Length == 0 && !allMarks) info.GlyphClass = 2;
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

        int Position(int type, int s, int i, int flag) {
            if (type != 4 || Data.U16(s) != 1) return -1;
            var markIndex = Data.Coverage(s + Data.U16(s + 2), Glyphs[i].Glyph);
            if (markIndex < 0) return -1;
            var classCount = Data.U16(s + 6);
            var marks = s + Data.U16(s + 8);
            var bases = s + Data.U16(s + 10);
            if (markIndex >= Data.U16(marks)) return -1;
            var j = i - 1;
            while (j >= 0) {
                var g = Glyphs[j];
                if (g.GlyphClass != 3 && !g.Ignorable && (!g.Multiplied || g.Component == 0 || Data.Coverage(s + Data.U16(s + 4), g.Glyph) >= 0)) break;
                j--;
            }
            if (j < 0) return -1;
            var baseIndex = Data.Coverage(s + Data.U16(s + 4), Glyphs[j].Glyph);
            if (baseIndex < 0 || baseIndex >= Data.U16(bases)) return -1;
            var markRecord = marks + 2 + 4 * markIndex;
            var markClass = Data.U16(markRecord);
            if (markClass >= classCount) return -1;
            var offset = Data.U16(bases + 2 + 2 * (baseIndex * classCount + markClass));
            var markOffset = Data.U16(markRecord + 2);
            if (offset == 0 || markOffset == 0) return -1;
            var baseAnchor = bases + offset;
            var markAnchor = marks + markOffset;
            var p = Positions[i];
            p.XOffset = Data.I16(baseAnchor + 2) - Data.I16(markAnchor + 2);
            p.YOffset = Data.I16(baseAnchor + 4) - Data.I16(markAnchor + 4);
            p.Attachment = 1;
            p.Chain = j - i;
            Positions[i] = p;
            return i + 1;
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
                if (RightToLeft) {
                    for (var k = j + 1; k <= i; k++) {
                        p.XOffset += Positions[k].XAdvance;
                        p.YOffset += Positions[k].YAdvance;
                    }
                } else {
                    for (var k = j; k < i; k++) {
                        p.XOffset -= Positions[k].XAdvance;
                        p.YOffset -= Positions[k].YAdvance;
                    }
                }
            }
            Positions[i] = p;
        }
    }

    static class Shaper {
        const int FeatureIsolated = 1, FeatureFinal = 2, FeatureFinal2 = 4, FeatureFinal3 = 8, FeatureMedial = 16, FeatureMedial2 = 32,
            FeatureInitial = 64, FeatureMirrored = 128;

        // Arabic's stages, for a font without `rclt`; "!" before a feature
        // that takes joiners as they are.
        static readonly string[][] ArabicStages = [
            ["rtla", "rtlm", "frac", "numr", "dnom", "stch"], ["!ccmp", "!locl"], ["!isol"], ["!fina"], ["!fin2"], ["!fin3"], ["!medi"],
            ["!med2"], ["!init"], ["!rlig"], ["!calt"], ["!liga", "!clig", "!mset", "rclt"],
        ];
        const int ManualJoiners = 0x8000;
        static readonly string[] PositioningStage = ["rtla", "rtlm", "abvm", "blwm", "mark", "mkmk", "curs", "dist", "kern"];

        // HarfBuzz's joining state machine, as joiningStates.
        static readonly int[] JoiningStates = [
            770, 702, 701, 702, 701, 706,
            770, 702, 701, 702, 725, 706,
            770, 702, 611, 613, 614, 616,
            770, 702, 411, 413, 414, 416,
            770, 702, 501, 502, 525, 506,
            770, 702, 1, 2, 25, 6,
            770, 702, 701, 702, 735, 706,
        ];

        static int FeatureMask(uint tag) => tag switch {
            0x69736F6C => FeatureIsolated,
            0x66696E61 => FeatureFinal,
            0x66696E32 => FeatureFinal2,
            0x66696E33 => FeatureFinal3,
            0x6D656469 => FeatureMedial,
            0x6D656432 => FeatureMedial2,
            0x696E6974 => FeatureInitial,
            0x72746C6D => FeatureMirrored,
            _ => 0,
        };

        public static List<ShapedGlyph> Shape(string text, FontSample.Font font, Layout layout) {
            var rightToLeft = FirstStrongIsRightToLeft(text);
            var glyphs = new List<LayoutGlyph>(text.Length);
            var starts = new List<int> { 0 };
            var scripts = new List<uint> { 0 };
            var offset = 0;
            foreach (var rune in text.EnumerateRunes()) {
                var code = rune.Value;
                var s = ScriptTag(code);
                if (s != 0 && s != scripts[^1]) {
                    if (scripts[^1] == 0) scripts[^1] = s;
                    else {
                        starts.Add(glyphs.Count);
                        scripts.Add(s);
                    }
                }
                glyphs.Add(MapGlyph(code, offset, glyphs.Count == 0 ? -1 : glyphs[^1].Cluster, font, layout));
                offset += rune.Utf8SequenceLength;
            }
            var result = new List<ShapedGlyph>(glyphs.Count);
            if (starts.Count == 1) {
                ShapeRun(glyphs, scripts[0] == 0 ? Tag("DFLT") : scripts[0], rightToLeft, layout, font, result);
                return result;
            }
            var bounds = new List<int>();
            for (var k = 0; k < starts.Count; k++) {
                var end = k + 1 < starts.Count ? starts[k + 1] : glyphs.Count;
                bounds.Add(result.Count);
                ShapeRun(glyphs.GetRange(starts[k], end - starts[k]), scripts[k], rightToLeft, layout, font, result);
            }
            if (!rightToLeft) return result;
            var visual = new List<ShapedGlyph>(result.Count);
            for (var k = bounds.Count - 1; k >= 0; k--) {
                var end = k + 1 < bounds.Count ? bounds[k + 1] : result.Count;
                for (var i = bounds[k]; i < end; i++) visual.Add(result[i]);
            }
            return visual;
        }

        static bool FirstStrongIsRightToLeft(string text) {
            foreach (var rune in text.EnumerateRunes()) {
                var c = rune.Value;
                if (c < 0x80) {
                    if ((c | 0x20) >= 'a' && (c | 0x20) <= 'z') return false;
                    continue;
                }
                if ((c >= 0x590 && c <= 0x8FF) || (c >= 0xFB1D && c <= 0xFDFF) || (c >= 0xFE70 && c <= 0xFEFF)) {
                    if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.OtherLetter) return true;
                    continue;
                }
                if (char.IsLetter((char)Math.Min(c, 0xFFFF))) return false;
            }
            return false;
        }

        static LayoutGlyph MapGlyph(int code, int offset, int previous, FontSample.Font font, Layout layout) {
            var glyph = font.Glyph(code);
            var ignorable = IsDefaultIgnorable(code);
            var category = CharUnicodeInfo.GetUnicodeCategory(code);
            var isMark = category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
            var cluster = previous >= 0 && (isMark || code == 0x200D) ? previous : offset;
            var glyphClass = category == UnicodeCategory.NonSpacingMark && !ignorable ? 3 : 1;
            var markClass = 0;
            if (layout.Gdef.Length > 0) {
                glyphClass = layout.GlyphClass(glyph);
                markClass = layout.MarkClass(glyph);
            }
            return new LayoutGlyph { Glyph = glyph, Cluster = cluster, CodePoint = code, GlyphClass = glyphClass, MarkClass = markClass, Components = 1, Ignorable = ignorable };
        }

        static void ShapeRun(List<LayoutGlyph> glyphs, uint script, bool rightToLeft, Layout layout, FontSample.Font font, List<ShapedGlyph> result) {
            // The run's script, Arabic, is written right to left: shaped as
            // it is given when that is its direction.
            var backward = rightToLeft;
            if (rightToLeft) {
                for (var i = 0; i < glyphs.Count; i++) {
                    var g = glyphs[i];
                    var mirror = Mirror(g.CodePoint);
                    if (mirror != 0 && font.Glyph(mirror) != 0) {
                        glyphs[i] = MapGlyph(mirror, g.Cluster, -1, font, layout) with { Mask = g.Mask };
                        continue;
                    }
                    g.Mask |= FeatureMirrored;
                    glyphs[i] = g;
                }
            }
            glyphs = Normalize(glyphs, font, layout);
            Join(glyphs);
            var engine = new Engine(glyphs, layout.Gsub, layout) { RightToLeft = backward };
            var lookups = new List<int>();
            var masks = new List<int>();
            if (layout.HasGsub) {
                var system = layout.Gsub.LanguageSystem(layout.Gsub.Script(script));
                engine.ApplyLookups(layout.Gsub.Lookups(system, [Tag("rvrn")], true), []);
                foreach (var stage in ArabicStages) {
                    StageLookups(layout.Gsub, system, stage, lookups, masks);
                    engine.ApplyLookups(lookups, masks);
                }
            }
            engine.Positions = new List<LayoutPosition>(engine.Glyphs.Count);
            foreach (var g in engine.Glyphs) engine.Positions.Add(new LayoutPosition { XAdvance = font.Advance(g.Glyph) });
            var positioned = false;
            var gposKern = false;
            if (layout.HasGpos) {
                positioned = true;
                gposKern = layout.Gpos.HasFeature(Tag("kern"));
                engine.Table = layout.Gpos;
                engine.Data = layout.Gpos.Data;
                engine.Substituting = false;
                var system = layout.Gpos.LanguageSystem(layout.Gpos.Script(script));
                StageLookups(layout.Gpos, system, PositioningStage, lookups, masks);
                engine.ApplyLookups(layout.Gpos.Lookups(system, [], true), []);
                engine.ApplyLookups(lookups, masks);
            }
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
            var count = engine.Glyphs.Count;
            for (var n = 0; n < count; n++) {
                var i = backward ? count - 1 - n : n;
                var g = engine.Glyphs[i];
                var p = engine.Positions[i];
                result.Add(new ShapedGlyph(g.Ignorable ? space : g.Glyph, g.Cluster, p.XAdvance, p.YAdvance, p.XOffset, p.YOffset));
            }
        }

        static void StageLookups(Table table, int system, string[] stage, List<int> lookups, List<int> masks) {
            lookups.Clear();
            masks.Clear();
            foreach (var name in stage) {
                var manual = name[0] == '!';
                var tag = Tag(manual ? name[1..] : name);
                var mask = FeatureMask(tag) | (manual ? ManualJoiners : 0);
                foreach (var index in table.Lookups(system, [tag], false)) {
                    var at = lookups.IndexOf(index);
                    if (at >= 0) {
                        int kept = masks[at] & ~ManualJoiners, wanted = mask & ~ManualJoiners;
                        masks[at] = (kept == 0 || wanted == 0 ? 0 : kept | wanted) | (masks[at] & ManualJoiners);
                        continue;
                    }
                    var k = lookups.Count;
                    while (k > 0 && lookups[k - 1] > index) k--;
                    lookups.Insert(k, index);
                    masks.Insert(k, mask);
                }
            }
        }

        /// The marks after each base sorted by their combining classes, then
        /// each composed with its base where it composes and the font has
        /// the composite, as OpenTypeShaper's normalize.
        static List<LayoutGlyph> Normalize(List<LayoutGlyph> glyphs, FontSample.Font font, Layout layout) {
            var marks = false;
            foreach (var g in glyphs) {
                if (IsMark(g.CodePoint)) marks = true;
            }
            if (!marks) return glyphs;
            var classes = new List<int>(glyphs.Count);
            foreach (var g in glyphs) classes.Add(IsMark(g.CodePoint) ? ModifiedCombiningClass(g.CodePoint) : 0);
            var i = 0;
            while (i < glyphs.Count) {
                if (classes[i] == 0) { i++; continue; }
                var end = i + 1;
                while (end < glyphs.Count && classes[end] != 0) end++;
                if (end - i <= 32) {
                    for (var k = i + 1; k < end; k++) {
                        var j = k;
                        while (j > i && classes[j - 1] > classes[k]) j--;
                        if (j == k) continue;
                        MergeClusters(glyphs, j, k + 1);
                        var moved = glyphs[k];
                        var movedClass = classes[k];
                        glyphs.RemoveAt(k);
                        classes.RemoveAt(k);
                        glyphs.Insert(j, moved);
                        classes.Insert(j, movedClass);
                    }
                }
                i = end;
            }
            var output = new List<LayoutGlyph>(glyphs.Count);
            var outClasses = new List<int>(glyphs.Count);
            var starter = 0;
            for (var k = 0; k < glyphs.Count; k++) {
                var g = glyphs[k];
                if (k > 0 && IsMark(g.CodePoint) && (starter == output.Count - 1 || outClasses[^1] < classes[k])) {
                    var composite = Compose(output[starter].CodePoint, g.CodePoint);
                    if (composite >= 0 && font.Glyph(composite) != 0) {
                        output.Add(g);
                        MergeClusters(output, starter, output.Count);
                        output.RemoveAt(output.Count - 1);
                        output[starter] = MapGlyph(composite, output[starter].Cluster, -1, font, layout) with { Mask = output[starter].Mask };
                        continue;
                    }
                }
                output.Add(g);
                outClasses.Add(classes[k]);
                if (classes[k] == 0) starter = output.Count - 1;
            }
            return output;
        }

        static void MergeClusters(List<LayoutGlyph> glyphs, int start, int end) {
            if (end - start < 2) return;
            var cluster = glyphs[start].Cluster;
            for (var j = start; j < end; j++) cluster = Math.Min(cluster, glyphs[j].Cluster);
            var first = start;
            while (first > 0 && glyphs[first - 1].Cluster == glyphs[first].Cluster) first--;
            var last = end;
            while (last < glyphs.Count && glyphs[last].Cluster == glyphs[last - 1].Cluster) last++;
            for (var j = first; j < last; j++) glyphs[j] = glyphs[j] with { Cluster = cluster };
        }

        /// The joining forms as masks, by HarfBuzz's state machine.
        static void Join(List<LayoutGlyph> glyphs) {
            var forms = new List<int>(glyphs.Count);
            var previous = -1;
            var state = 0;
            for (var i = 0; i < glyphs.Count; i++) {
                var kind = JoiningClass(glyphs[i].CodePoint);
                if (kind == 6) {
                    forms.Add(7);
                    continue;
                }
                var entry = JoiningStates[6 * state + kind];
                var before = entry / 100;
                if (before != 7 && previous >= 0) forms[previous] = before;
                forms.Add(entry / 10 % 10);
                previous = i;
                state = entry % 10;
            }
            for (var i = 0; i < glyphs.Count; i++) {
                if (forms[i] != 7) glyphs[i] = glyphs[i] with { Mask = glyphs[i].Mask | (1 << forms[i]) };
            }
        }

        /// The joining class of a scalar the text can have: Joining_Type
        /// of the Arabic letters, transparent for marks, else non-joining.
        static int JoiningClass(int c) {
            if (c >= 0x621 && c <= 0x64A) {
                return Joining[c - 0x621] switch { 'R' => 2, 'D' or 'C' => 3, _ => 0 };
            }
            if (c == 0x200D) return 3;
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            return category is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format ? 6 : 0;
        }

        static bool IsMark(int c) {
            if (c < 0x300) return false;
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            return category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
        }

        /// Arabic's harakat's combining classes (27 to 34) as HarfBuzz
        /// orders them, shadda first; 230 for any other mark.
        static int ModifiedCombiningClass(int c) => c switch {
            >= 0x64B and <= 0x650 => 28 + (c - 0x64B),
            0x651 => 27,
            0x652 => 34,
            _ => 230,
        };

        /// The composite of the two, where NFC composes them (only the
        /// hamza and madda marks do, after Arabic letters); -1 otherwise.
        static int Compose(int a, int b) {
            if (b < 0x653 || b > 0x655) return -1;
            var pair = string.Concat(char.ConvertFromUtf32(a), char.ConvertFromUtf32(b)).Normalize(System.Text.NormalizationForm.FormC);
            return pair.Length == 1 ? pair[0] : -1;
        }

        static int Mirror(int c) => c switch {
            '(' => ')', ')' => '(', '[' => ']', ']' => '[', '{' => '}', '}' => '{', '<' => '>', '>' => '<',
            0xAB => 0xBB, 0xBB => 0xAB, _ => 0,
        };

        static bool IsDefaultIgnorable(int c) {
            if (c < 0xAD) return false;
            return c == 0xAD || c == 0x34F || c == 0x61C || (c >= 0x17B4 && c <= 0x17B5) || (c >= 0x180B && c <= 0x180F)
                || (c >= 0x200B && c <= 0x200F) || (c >= 0x202A && c <= 0x202E) || (c >= 0x2060 && c <= 0x206F)
                || (c >= 0xFE00 && c <= 0xFE0F) || c == 0xFEFF || (c >= 0xFFF0 && c <= 0xFFF8)
                || (c >= 0x1D173 && c <= 0x1D17A) || (c >= 0xE0000 && c <= 0xE0FFF);
        }

        /// OpenTypeShaper's scriptTag for what the text has: Arabic's block,
        /// and the characters of no script.
        static uint ScriptTag(int c) {
            if (c >= 0x600 && c <= 0x6FF) return 0x61726162;
            if ((c >= 0x41 && c <= 0x5A) || (c >= 0x61 && c <= 0x7A)) return 0x6C61746E;
            return 0;
        }
    }
}
