// A paragraph of Hindi of 1,500 characters or so shaped with the default
// features, in the font the Sable side makes (GSUB `rphf`, `blwf`, `half` and
// `pres` ligatures, GPOS `abvm` mark-to-base). .NET has no OpenType shaper of
// its own, so this is OpenTypeShaper's Indic shaper in C#, as far as
// Devanagari's new specification and the scalars of the text take it: the
// glyphs mapped by the cmap (FontSample.Font) with their Indic categories
// and positions, the syllables found as HarfBuzz's machine finds them, each
// consonant's position asked of the font (whether `blwf` would make a form
// of it with a virama), each syllable reordered (its base found, the reph
// and the vowels written before it moved, its glyphs sorted by position with
// their clusters merged) and given the masks of its features, the lookups
// of each stage applied to the glyphs of their masks and within their
// syllables, each syllable reordered again (the vowels written before put
// after the half forms, the reph after the base and its matras), and the
// anusvara attached. .NET has no Indic categories and no combining classes,
// so the port has them for the scalars the text can have.
using System.Buffers.Binary;
using System.Globalization;

[Benchmark("library/text-shape-devanagari")]
static class LibraryTextShapeDevanagari {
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

    static List<byte> LayoutTable(string[] features, List<List<byte>> lookups) {
        var scripts = new List<byte>();
        Put16(scripts, 1);
        PutTag(scripts, "dev2");
        Put16(scripts, 8);
        Put16(scripts, 4);
        Put16(scripts, 0);
        Put16(scripts, 0);
        Put16(scripts, 0xFFFF);
        Put16(scripts, features.Length);
        for (var k = 0; k < features.Length; k++) Put16(scripts, k);
        var list = new List<byte>();
        Put16(list, features.Length);
        for (var k = 0; k < features.Length; k++) {
            PutTag(list, features[k]);
            Put16(list, 2 + 6 * features.Length + 6 * k);
        }
        for (var k = 0; k < features.Length; k++) {
            Put16(list, 0);
            Put16(list, 1);
            Put16(list, k);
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

    static List<byte> LookupBytes(int type, List<byte> subtable) {
        var l = new List<byte>();
        Put16(l, type);
        Put16(l, 0);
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

    static List<byte> Ligatures(List<int> firsts, List<int> seconds, List<int> made) {
        var s = new List<byte>();
        var sets = 6 + 2 * firsts.Count;
        Put16(s, 1);
        Put16(s, sets + 10 * firsts.Count);
        Put16(s, firsts.Count);
        for (var k = 0; k < firsts.Count; k++) Put16(s, sets + 10 * k);
        for (var k = 0; k < firsts.Count; k++) {
            Put16(s, 1);
            Put16(s, 4);
            Put16(s, made[k]);
            Put16(s, 2);
            Put16(s, seconds[k]);
        }
        s.AddRange(CoverageBytes(firsts));
        return s;
    }

    static int BlockGlyph(int c) => 2 + c - 0x900;
    const int FullStop = 130, FirstHalf = 131, ConsonantCount = 37, Reph = 168, RaBelow = 169, Kssa = 170, Jnya = 171, GlyphCount = 172;
    const int HalantCode = 0x94D, AnusvaraCode = 0x902;

    static byte[] MakeFont() {
        var tables = new List<(string, List<byte>)>();
        (int, int, int)[] segments = [(0x20, 0x20, 1), (0x2E, 0x2E, FullStop), (0x900, 0x97F, 2), (0xFFFF, 0xFFFF, 0)];
        var sub = new List<byte>();
        Put16(sub, 4);
        Put16(sub, 16 + 8 * segments.Length);
        Put16(sub, 0);
        Put16(sub, 2 * segments.Length);
        Put16(sub, 4);
        Put16(sub, 1);
        Put16(sub, 2 * segments.Length - 4);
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
        var mark = BlockGlyph(AnusvaraCode);
        var gdef = new List<byte>();
        Put32(gdef, 0x00010000);
        Put16(gdef, 12);
        Put16(gdef, 0);
        Put16(gdef, 0);
        Put16(gdef, 0);
        Put16(gdef, 2);
        Put16(gdef, 3);
        foreach (var (first, last, cls) in new[] { (1, mark - 1, 1), (mark, mark, 3), (mark + 1, GlyphCount - 1, 1) }) {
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
            Put16(hmtx, g == mark ? 0 : 300 + (g * 53) % 400);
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

        List<int> consonants = [], halves = [], halants = [];
        for (var k = 0; k < ConsonantCount; k++) {
            consonants.Add(BlockGlyph(0x915 + k));
            halves.Add(FirstHalf + k);
            halants.Add(BlockGlyph(HalantCode));
        }
        var ra = BlockGlyph(0x930);
        tables.Add(("GSUB", LayoutTable(["rphf", "blwf", "half", "pres"], [
            LookupBytes(4, Ligatures([ra], [BlockGlyph(HalantCode)], [Reph])),
            LookupBytes(4, Ligatures([BlockGlyph(HalantCode)], [ra], [RaBelow])),
            LookupBytes(4, Ligatures(consonants, halants, halves)),
            LookupBytes(4, Ligatures([FirstHalf, FirstHalf + 0x91C - 0x915], [BlockGlyph(0x937), BlockGlyph(0x91E)], [Kssa, Jnya])),
        ])));

        var markBase = new List<byte>();
        var markCoverage = CoverageBytes([mark]);
        var baseGlyphs = new List<int>();
        for (var g = 2; g < GlyphCount; g++) {
            if (g != mark) baseGlyphs.Add(g);
        }
        var baseCoverage = CoverageBytes(baseGlyphs);
        var markArray = 12 + markCoverage.Count + baseCoverage.Count;
        Put16(markBase, 1);
        Put16(markBase, 12);
        Put16(markBase, 12 + markCoverage.Count);
        Put16(markBase, 1);
        Put16(markBase, markArray);
        Put16(markBase, markArray + 2 + 4 + 6);
        markBase.AddRange(markCoverage);
        markBase.AddRange(baseCoverage);
        Put16(markBase, 1);
        Put16(markBase, 0);
        Put16(markBase, 6);
        Put16(markBase, 1);
        Put16(markBase, 60);
        Put16(markBase, 640);
        Put16(markBase, baseGlyphs.Count);
        for (var b = 0; b < baseGlyphs.Count; b++) Put16(markBase, 2 + 2 * baseGlyphs.Count + 6 * b);
        for (var b = 0; b < baseGlyphs.Count; b++) {
            Put16(markBase, 1);
            Put16(markBase, 100 + (b * 31) % 200);
            Put16(markBase, 700 + (b * 7) % 50);
        }
        tables.Add(("GPOS", LayoutTable(["abvm"], [LookupBytes(4, markBase)])));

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
            "भारत", "किताब", "प्रकाश",
            "धर्म", "हिन्दी", "क्षत्रिय",
            "संस्कृत", "विद्यार्थी",
            "ज्ञान", "आम", "इसमें", "उर्दू",
            "कर्म", "मित्र", "सूर्य", "गंगा",
            "देश", "सत्य", "प्रेम", "क्षमा",
        ];
        uint state = 7;
        var text = new System.Text.StringBuilder();
        for (var k = 0; k < 240; k++) {
            state = unchecked(state * 1103515245 + 12345);
            if (k > 0) text.Append(k % 11 == 0 ? ". " : " ");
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
        public int Glyph, Cluster, CodePoint, GlyphClass, MarkClass, Ligature, Component, Components, Mask, Syllable, Category, Position;
        public bool Multiplied, Ligated, Substituted;
    }

    struct LayoutPosition {
        public int XAdvance, XOffset, YOffset, Chain, Attachment;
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

        public bool HasFeature(uint tag, int system) {
            if (system == 0) return false;
            var list = Data.U16(6);
            for (var k = 0; k < Data.U16(system + 4); k++) {
                if (Data.U32(list + 2 + 6 * Data.U16(system + 6 + 2 * k)) == tag) return true;
            }
            return false;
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

    // A lookup's mask has PerSyllable where its feature matches within the
    // syllable of the glyph it is applied at.
    const int PerSyllable = 0x4000;

    /// The engine as LayoutEngine: the lookup types the benchmark's font
    /// has (ligature substitution, mark-to-base), each lookup applied to the
    /// glyphs of its mask, within a syllable where its feature is so.
    sealed class Engine(List<LayoutGlyph> glyphs, Table table, Layout layout) {
        public List<LayoutGlyph> Glyphs = glyphs;
        public List<LayoutPosition> Positions = [];
        public Table Table = table;
        public Bytes Data = table.Data;
        public bool Substituting = true;
        int lookupMask;
        int lookupSyllable;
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

        bool InSyllable(int i) => lookupSyllable == 0 || Glyphs[i].Syllable == lookupSyllable;

        List<int> MatchInput(int start, int count, int array, int flag) {
            var result = new List<int> { start };
            var j = start;
            for (var k = 0; k < count - 1; k++) {
                j++;
                var found = false;
                while (j < Glyphs.Count) {
                    var g = Glyphs[j];
                    if (Skips(g, flag)) { j++; continue; }
                    if (Masked(j) && InSyllable(j) && g.Glyph == Data.U16(array + 2 * k)) found = true;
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
                lookupMask = given & ~PerSyllable;
                var perSyllable = (given & PerSyllable) != 0;
                lookupSyllable = 0;
                var lookup = Table.Lookup(lookups[n]);
                if (lookup.Subtables.Count == 0) continue;
                var digest = DigestOf(lookup);
                var i = 0;
                while (i < Glyphs.Count && budget > 0) {
                    if (!digest.MayHave(Glyphs[i].Glyph) || !Masked(i) || Skips(Glyphs[i], lookup.Flag)) { i++; continue; }
                    var before = Glyphs.Count;
                    if (perSyllable) lookupSyllable = Glyphs[i].Syllable;
                    var next = ApplySubtables(lookup, i);
                    i = next < 0 || (next <= i && Glyphs.Count >= before) ? i + 1 : next;
                }
                Compact();
            }
            lookupMask = 0;
            lookupSyllable = 0;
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
                var next = Substituting ? Substitute(lookup.Type, s, i, lookup.Flag) : Position(lookup.Type, s, i);
                if (next >= 0) return next;
            }
            return -1;
        }

        LayoutGlyph Classified(LayoutGlyph g, int glyph) {
            g.Glyph = glyph;
            g.Substituted = true;
            if (layout.Gdef.Length > 0) {
                g.GlyphClass = layout.GlyphClass(glyph);
                g.MarkClass = layout.MarkClass(glyph);
            }
            return g;
        }

        int Substitute(int type, int s, int i, int flag) {
            var covered = Data.Coverage(s + Data.U16(s + 2), Glyphs[i].Glyph);
            if (covered < 0 || type != 4 || Data.U16(s) != 1 || covered >= Data.U16(s + 4)) return -1;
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

        int Ligate(List<int> matched, int ligatureGlyph) {
            var first = matched[0];
            var last = matched[^1];
            var allMarks = true;
            foreach (var p in matched) {
                if (Glyphs[p].GlyphClass != 3) allMarks = false;
            }
            MergeClusters(Glyphs, first, last + 1);
            var id = allMarks ? 0 : nextLigature;
            if (!allMarks) nextLigature = nextLigature % 255 + 1;
            var info = Classified(Glyphs[first], ligatureGlyph);
            info.Ligature = id;
            info.Component = 0;
            info.Components = matched.Count;
            info.Multiplied = false;
            info.Ligated = true;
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

        int Position(int type, int s, int i) {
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
                if (g.GlyphClass != 3 && (!g.Multiplied || g.Component == 0 || Data.Coverage(s + Data.U16(s + 4), g.Glyph) >= 0)) break;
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
            if (j < i) {
                p.XOffset += q.XOffset;
                p.YOffset += q.YOffset;
                for (var k = j; k < i; k++) {
                    p.XOffset -= Positions[k].XAdvance;
                }
            }
            Positions[i] = p;
        }
    }

    /// The clusters of the glyphs from `start` to `end` made the smallest of
    /// them, and of those before and after in the same clusters.
    static void MergeClusters(List<LayoutGlyph> glyphs, int start, int end) {
        if (end - start < 2) return;
        var cluster = glyphs[start].Cluster;
        for (var j = start; j < end; j++) cluster = Math.Min(cluster, glyphs[j].Cluster);
        var first = start;
        while (first > 0 && glyphs[first - 1].Cluster == glyphs[first].Cluster) first--;
        var last = end;
        while (last < glyphs.Count && glyphs[last].Cluster == glyphs[last - 1].Cluster) last++;
        for (var j = first; j < last; j++) {
            var g = glyphs[j];
            g.Cluster = cluster;
            glyphs[j] = g;
        }
    }

    static class Shaper {
        // HarfBuzz's Indic categories and positions.
        const int CatX = 0, CatC = 1, CatV = 2, CatN = 3, CatH = 4, CatZwnj = 5, CatZwj = 6, CatM = 7, CatSM = 8, CatRS = 12, CatMPst = 13,
            CatRa = 15, CatCM = 16;
        const int PosStart = 0, PosRaToBecomeReph = 1, PosPreM = 2, PosPreC = 3, PosBaseC = 4, PosBelowC = 8, PosAfterSub = 9,
            PosBeforePost = 10, PosSmvd = 13, PosEnd = 14;
        const int MaskPref = 1, MaskBelow = 2, MaskAbove = 4, MaskPost = 8, MaskHalf = 16, MaskRepha = 0x800;
        // The categories that are consonants and joiners, a bit each.
        const ulong Consonants = 1 << CatC | 1 << 18 | 1 << CatRa | 1 << CatCM | 1 << CatV | 1 << 10 | 1 << 11;
        const ulong Joiners = 1 << CatZwnj | 1 << CatZwj;
        const ulong Matras = 1 << CatM | 1 << CatMPst;

        // The Indic shaper's stages: "~" after a feature that matches within
        // a syllable, "@" what is done after the stage.
        static readonly string[][] IndicStages = [
            ["ltra", "ltrm", "frac", "numr", "dnom", "rand", "@syllables"], ["~locl", "~ccmp", "@reorder"], ["~nukt"], ["~akhn"], ["~rphf"],
            ["~rkrf"], ["~pref"], ["~blwf"], ["~abvf"], ["~half"], ["~pstf"], ["~vatu"], ["~cjct", "@final"],
            ["~init", "~pres", "~abvs", "~blws", "~psts", "~haln", "rlig", "calt", "clig", "rclt"],
        ];
        static readonly string[] PositioningStage = ["ltra", "ltrm", "abvm", "blwm", "mark", "mkmk", "curs", "dist", "kern"];

        static int FeatureMask(uint tag) => tag switch {
            0x70726566 => MaskPref,
            0x626C7766 => MaskBelow,
            0x61627666 => MaskAbove,
            0x70737466 => MaskPost,
            0x68616C66 => MaskHalf,
            0x72706866 => MaskRepha,
            _ => 0,
        };

        /// Devanagari's plan: its virama's glyph and the lookups of the
        /// features that make forms of consonants.
        sealed class Plan {
            public int Virama;
            public bool HasRepha;
            public List<Lookup> Rphf = [], Blwf = [], Pstf = [], Pref = [], Vatu = [];
            public Bytes Data;
        }

        public static List<ShapedGlyph> Shape(string text, FontSample.Font font, Layout layout) {
            var glyphs = new List<LayoutGlyph>(text.Length);
            var offset = 0;
            foreach (var rune in text.EnumerateRunes()) {
                var code = rune.Value;
                glyphs.Add(MapGlyph(code, offset, glyphs.Count == 0 ? -1 : glyphs[^1].Cluster, font, layout));
                offset += rune.Utf8SequenceLength;
            }
            var result = new List<ShapedGlyph>(glyphs.Count);
            ShapeRun(glyphs, Tag("dev2"), layout, font, result);
            return result;
        }

        static LayoutGlyph MapGlyph(int code, int offset, int previous, FontSample.Font font, Layout layout) {
            var glyph = font.Glyph(code);
            var category = CharUnicodeInfo.GetUnicodeCategory(code);
            var isMark = category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
            var cluster = previous >= 0 && isMark ? previous : offset;
            var (indicCategory, position) = IndicProperties(code);
            return new LayoutGlyph {
                Glyph = glyph, Cluster = cluster, CodePoint = code, GlyphClass = layout.GlyphClass(glyph), MarkClass = layout.MarkClass(glyph),
                Components = 1, Category = indicCategory, Position = position,
            };
        }

        /// HarfBuzz's Indic category and position of the scalars the text
        /// can have.
        static (int, int) IndicProperties(int c) {
            if (c == 0x930) return (CatRa, PosBaseC);
            if (c >= 0x915 && c <= 0x939) return (CatC, PosBaseC);
            if (c >= 0x904 && c <= 0x914) return (CatV, PosBaseC);
            if (c >= 0x900 && c <= 0x903) return (CatSM, PosSmvd);
            if (c == 0x93F) return (CatM, PosPreM);
            if (c >= 0x93E && c <= 0x94C) return (CatM, PosAfterSub);
            if (c == HalantCode) return (CatH, PosBelowC);
            return (CatX, PosEnd);
        }

        /// The canonical combining classes of the marks the text can have:
        /// the virama's 9 (the others' 0).
        static int CombiningClass(int c) => c == HalantCode ? 9 : 0;

        static void ShapeRun(List<LayoutGlyph> glyphs, uint script, Layout layout, FontSample.Font font, List<ShapedGlyph> result) {
            // The marks after each base sorted by their classes (none of the
            // text's scalars decomposes or composes).
            for (var i = 1; i < glyphs.Count; i++) {
                var k = i;
                var cls = CombiningClass(glyphs[i].CodePoint);
                if (cls == 0) continue;
                while (k > 0 && CombiningClass(glyphs[k - 1].CodePoint) > cls) k--;
                if (k != i) {
                    var moved = glyphs[i];
                    glyphs.RemoveAt(i);
                    glyphs.Insert(k, moved);
                }
            }
            var engine = new Engine(glyphs, layout.Gsub, layout);
            var lookups = new List<int>();
            var masks = new List<int>();
            var system = layout.Gsub.LanguageSystem(layout.Gsub.Script(script));
            var plan = new Plan {
                Virama = font.Glyph(HalantCode), HasRepha = layout.Gsub.HasFeature(Tag("rphf"), system), Data = layout.Gsub.Data,
                Rphf = Resolved(layout.Gsub, system, "rphf"), Blwf = Resolved(layout.Gsub, system, "blwf"),
                Pstf = Resolved(layout.Gsub, system, "pstf"), Pref = Resolved(layout.Gsub, system, "pref"), Vatu = Resolved(layout.Gsub, system, "vatu"),
            };
            engine.ApplyLookups(layout.Gsub.Lookups(system, [Tag("rvrn")], true), []);
            foreach (var stage in IndicStages) {
                StageLookups(layout.Gsub, system, stage, lookups, masks);
                engine.ApplyLookups(lookups, masks);
                foreach (var name in stage) {
                    if (name == "@syllables") FindSyllables(engine.Glyphs);
                    else if (name == "@reorder") Reorder(engine.Glyphs, plan);
                    else if (name == "@final") Finish(engine.Glyphs, plan);
                }
            }
            engine.Positions = new List<LayoutPosition>(engine.Glyphs.Count);
            foreach (var g in engine.Glyphs) engine.Positions.Add(new LayoutPosition { XAdvance = font.Advance(g.Glyph) });
            engine.Table = layout.Gpos;
            engine.Data = layout.Gpos.Data;
            engine.Substituting = false;
            var gposSystem = layout.Gpos.LanguageSystem(layout.Gpos.Script(script));
            StageLookups(layout.Gpos, gposSystem, PositioningStage, lookups, masks);
            engine.ApplyLookups(layout.Gpos.Lookups(gposSystem, [], true), []);
            engine.ApplyLookups(lookups, masks);
            engine.FinishOffsets();
            for (var i = 0; i < engine.Glyphs.Count; i++) {
                var g = engine.Glyphs[i];
                var p = engine.Positions[i];
                result.Add(new ShapedGlyph(g.Glyph, g.Cluster, p.XAdvance, 0, p.XOffset, p.YOffset));
            }
        }

        static List<Lookup> Resolved(Table table, int system, string feature) {
            var result = new List<Lookup>();
            foreach (var index in table.Lookups(system, [Tag(feature)], false)) result.Add(table.Lookup(index));
            return result;
        }

        static void StageLookups(Table table, int system, string[] stage, List<int> lookups, List<int> masks) {
            lookups.Clear();
            masks.Clear();
            foreach (var name in stage) {
                if (name[0] == '@') continue;
                var syllable = name[0] == '~';
                var tag = Tag(syllable ? name[1..] : name);
                var mask = FeatureMask(tag);
                foreach (var index in table.Lookups(system, [tag], false)) {
                    var at = lookups.IndexOf(index);
                    if (at >= 0) {
                        int kept = masks[at] & ~PerSyllable;
                        masks[at] = (kept == 0 || mask == 0 ? 0 : kept | mask) | (masks[at] & PerSyllable);
                        continue;
                    }
                    var k = lookups.Count;
                    while (k > 0 && lookups[k - 1] > index) k--;
                    lookups.Insert(k, index);
                    masks.Insert(k, mask | (syllable ? PerSyllable : 0));
                }
            }
        }

        /// The syllables as HarfBuzz's Indic machine finds them, of the
        /// categories the text has: a consonant (or an independent vowel)
        /// and the consonants joined to it by viramas, then a virama or its
        /// matras, then its syllable modifiers; any other glyph alone. Each
        /// glyph's syllable is its serial number (1 to 15) times 16 plus its
        /// kind (0 a consonant's, 1 a vowel's, 5 another's).
        static void FindSyllables(List<LayoutGlyph> glyphs) {
            var serial = 1;
            var i = 0;
            while (i < glyphs.Count) {
                var c = glyphs[i].Category;
                var end = i + 1;
                var kind = 5;
                if (c == CatC || c == CatRa || c == CatV) {
                    kind = c == CatV ? 1 : 0;
                    while (end + 1 < glyphs.Count && glyphs[end].Category == CatH && glyphs[end + 1].Category is CatC or CatRa) end += 2;
                    if (end < glyphs.Count && glyphs[end].Category == CatH) {
                        end++;
                    } else {
                        while (end < glyphs.Count && glyphs[end].Category == CatM) end++;
                    }
                    for (var n = 0; n < 2 && end < glyphs.Count && glyphs[end].Category == CatSM; n++) end++;
                }
                for (var g = i; g < end; g++) {
                    var glyph = glyphs[g];
                    glyph.Syllable = serial << 4 | kind;
                    glyphs[g] = glyph;
                }
                serial = serial == 15 ? 1 : serial + 1;
                i = end;
            }
        }

        static List<int> SyllableBounds(List<LayoutGlyph> glyphs) {
            var bounds = new List<int>();
            var start = 0;
            while (start < glyphs.Count) {
                var end = start + 1;
                while (end < glyphs.Count && glyphs[end].Syllable == glyphs[start].Syllable) end++;
                bounds.Add(start);
                bounds.Add(end);
                start = end;
            }
            return bounds;
        }

        static bool IsOneOf(in LayoutGlyph g, ulong categories) => !g.Ligated && ((categories >> g.Category) & 1) != 0;
        static bool IsConsonant(in LayoutGlyph g) => IsOneOf(g, Consonants);
        static bool IsJoiner(in LayoutGlyph g) => IsOneOf(g, Joiners);
        static bool IsHalant(in LayoutGlyph g) => IsOneOf(g, 1 << CatH);

        /// Whether a ligature of the lookups would substitute the two glyphs,
        /// as HarfBuzz's `hb_ot_layout_lookup_would_substitute` asks.
        static bool WouldSubstitute(Plan plan, List<Lookup> lookups, int a, int b) {
            var data = plan.Data;
            foreach (var lookup in lookups) {
                if (lookup.Type != 4) continue;
                foreach (var s in lookup.Subtables) {
                    var covered = data.Coverage(s + data.U16(s + 2), a);
                    if (covered < 0 || covered >= data.U16(s + 4)) continue;
                    var set = s + data.U16(s + 6 + 2 * covered);
                    for (var r = 0; r < data.U16(set); r++) {
                        var ligature = set + data.U16(set + 2 + 2 * r);
                        if (data.U16(ligature + 2) == 2 && data.U16(ligature + 4) == b) return true;
                    }
                }
            }
            return false;
        }

        static int ConsonantPosition(Plan plan, int consonant) {
            var v = plan.Virama;
            if (WouldSubstitute(plan, plan.Blwf, v, consonant) || WouldSubstitute(plan, plan.Blwf, consonant, v) ||
                WouldSubstitute(plan, plan.Vatu, v, consonant) || WouldSubstitute(plan, plan.Vatu, consonant, v)) return PosBelowC;
            if (WouldSubstitute(plan, plan.Pstf, v, consonant) || WouldSubstitute(plan, plan.Pstf, consonant, v) ||
                WouldSubstitute(plan, plan.Pref, v, consonant) || WouldSubstitute(plan, plan.Pref, consonant, v)) return 11;
            return PosBaseC;
        }

        static void MoveForward(List<LayoutGlyph> glyphs, int from, int to) {
            var moved = glyphs[from];
            for (var j = from; j < to; j++) glyphs[j] = glyphs[j + 1];
            glyphs[to] = moved;
        }

        static void MoveBack(List<LayoutGlyph> glyphs, int from, int to) {
            var moved = glyphs[from];
            for (var j = from; j > to; j--) glyphs[j] = glyphs[j - 1];
            glyphs[to] = moved;
        }

        static void Reverse(List<LayoutGlyph> glyphs, int start, int end) {
            for (int a = start, b = end - 1; a < b; a++, b--) (glyphs[a], glyphs[b]) = (glyphs[b], glyphs[a]);
        }

        static void SetPosition(List<LayoutGlyph> glyphs, int i, int position) {
            var g = glyphs[i];
            g.Position = position;
            glyphs[i] = g;
        }

        static void AddMask(List<LayoutGlyph> glyphs, int i, int mask) {
            var g = glyphs[i];
            g.Mask |= mask;
            glyphs[i] = g;
        }

        /// The first reordering: each consonant's position asked of the
        /// font, and each consonant or vowel syllable reordered.
        static void Reorder(List<LayoutGlyph> glyphs, Plan plan) {
            for (var i = 0; i < glyphs.Count; i++) {
                if (glyphs[i].Position == PosBaseC) SetPosition(glyphs, i, ConsonantPosition(plan, glyphs[i].Glyph));
            }
            var bounds = SyllableBounds(glyphs);
            for (var k = 0; k < bounds.Count; k += 2) {
                var kind = glyphs[bounds[k]].Syllable & 0xF;
                if (kind is 0 or 1 or 2 or 4) ReorderSyllable(glyphs, plan, bounds[k], bounds[k + 1]);
            }
        }

        static void ReorderSyllable(List<LayoutGlyph> glyphs, Plan plan, int start, int end) {
            // The base: the last consonant without a form below or after it.
            var b = end;
            var hasReph = false;
            var limit = start;
            if (plan.HasRepha && start + 3 <= end && !IsJoiner(glyphs[start + 2]) && WouldSubstitute(plan, plan.Rphf, glyphs[start].Glyph, glyphs[start + 1].Glyph)) {
                limit += 2;
                while (limit < end && IsJoiner(glyphs[limit])) limit++;
                b = start;
                hasReph = true;
            }
            var i = end;
            var seenBelow = false;
            while (true) {
                i--;
                if (IsConsonant(glyphs[i])) {
                    var p = glyphs[i].Position;
                    if (p != PosBelowC && (p != 11 || seenBelow)) {
                        b = i;
                        break;
                    }
                    if (p == PosBelowC) seenBelow = true;
                    b = i;
                } else if (start < i && glyphs[i].Category == CatZwj && glyphs[i - 1].Category == CatH) {
                    break;
                }
                if (i <= limit) break;
            }
            if (hasReph && b == start && limit - b <= 2) hasReph = false;
            for (i = start; i < b; i++) SetPosition(glyphs, i, Math.Min(glyphs[i].Position, PosPreC));
            if (b < end) SetPosition(glyphs, b, PosBaseC);
            if (hasReph) SetPosition(glyphs, start, PosRaToBecomeReph);

            // Joiners, nuktas, register shifters, medials and halants go with
            // the glyph before them.
            var lastPosition = PosStart;
            const ulong attached = Joiners | 1 << CatN | 1 << CatRS | 1 << CatCM | 1 << CatH;
            for (var n = start; n < end; n++) {
                var c = glyphs[n].Category;
                if (((attached >> c) & 1) != 0) {
                    SetPosition(glyphs, n, lastPosition);
                    if (c == CatH && glyphs[n].Position == PosPreM) {
                        for (var j = n; j > start; j--) {
                            if (glyphs[j - 1].Position != PosPreM) {
                                SetPosition(glyphs, n, glyphs[j - 1].Position);
                                break;
                            }
                        }
                    }
                } else if (glyphs[n].Position != PosSmvd) {
                    if (c == CatMPst && n > start && glyphs[n - 1].Category == CatSM) SetPosition(glyphs, n - 1, glyphs[n].Position);
                    lastPosition = glyphs[n].Position;
                }
            }

            // A consonant after the base takes what is before it, up to a matra.
            var last = b;
            for (i = b + 1; i < end; i++) {
                if (IsConsonant(glyphs[i])) {
                    for (var j = last + 1; j < i; j++) {
                        if (glyphs[j].Position < PosSmvd) SetPosition(glyphs, j, glyphs[i].Position);
                    }
                    last = i;
                } else if (((Matras >> glyphs[i].Category) & 1) != 0) {
                    last = i;
                }
            }

            // Sorted by position, each glyph's place before it kept in its
            // syllable to merge the clusters of those that move after the base.
            var syllable = glyphs[start].Syllable;
            for (var n = start; n < end; n++) {
                var g = glyphs[n];
                g.Syllable = n - start;
                glyphs[n] = g;
            }
            for (var n = start + 1; n < end; n++) {
                var j = n;
                while (j > start && glyphs[j - 1].Position > glyphs[n].Position) j--;
                if (j != n) MoveBack(glyphs, n, j);
            }
            int firstLeft = end, lastLeft = end;
            b = end;
            for (var n = start; n < end; n++) {
                if (glyphs[n].Position == PosBaseC) {
                    b = n;
                    break;
                }
                if (glyphs[n].Position == PosPreM) {
                    if (firstLeft == end) firstLeft = n;
                    lastLeft = n;
                }
            }
            if (firstLeft < lastLeft) {
                Reverse(glyphs, firstLeft, lastLeft + 1);
                var from = firstLeft;
                for (var j = firstLeft; j <= lastLeft; j++) {
                    if (((Matras >> glyphs[j].Category) & 1) != 0) {
                        Reverse(glyphs, from, j + 1);
                        from = j + 1;
                    }
                }
            }
            if (end - start > 127) {
                MergeClusters(glyphs, b, end);
            } else {
                for (i = b; i < end; i++) {
                    if (glyphs[i].Syllable == 255) continue;
                    int low = i, high = i;
                    var j = start + glyphs[i].Syllable;
                    while (j != i) {
                        low = Math.Min(low, j);
                        high = Math.Max(high, j);
                        var next = start + glyphs[j].Syllable;
                        var g = glyphs[j];
                        g.Syllable = 255;
                        glyphs[j] = g;
                        j = next;
                    }
                    MergeClusters(glyphs, Math.Max(b, low), high + 1);
                }
            }
            for (var n = start; n < end; n++) {
                var g = glyphs[n];
                g.Syllable = syllable;
                glyphs[n] = g;
            }

            // The masks of the features for some of the syllable's glyphs.
            for (i = start; i < end && glyphs[i].Position == PosRaToBecomeReph; i++) AddMask(glyphs, i, MaskRepha);
            for (i = start; i < b; i++) AddMask(glyphs, i, MaskHalf | MaskBelow);
            for (i = b + 1; i < end; i++) AddMask(glyphs, i, MaskBelow | MaskAbove | MaskPost);
        }

        /// The last reordering, after the basic features.
        static void Finish(List<LayoutGlyph> glyphs, Plan plan) {
            var bounds = SyllableBounds(glyphs);
            for (var k = 0; k < bounds.Count; k += 2) FinishSyllable(glyphs, plan, bounds[k], bounds[k + 1]);
        }

        static void FinishSyllable(List<LayoutGlyph> glyphs, Plan plan, int start, int end) {
            var b = start;
            while (b < end) {
                if (glyphs[b].Position >= PosBaseC) {
                    if (start < b && glyphs[b].Position > PosBaseC) b--;
                    break;
                }
                b++;
            }
            if (b == end && start < b && IsOneOf(glyphs[b - 1], 1 << CatZwj)) b--;
            if (b < end) {
                while (start < b && IsOneOf(glyphs[b], 1 << CatN | 1 << CatH)) b--;
            }

            // Vowels written before move to after the last halant before the base.
            if (start + 1 < end && start < b) {
                var newPosition = b == end ? b - 2 : b - 1;
                while (true) {
                    while (newPosition > start && !IsOneOf(glyphs[newPosition], Matras | 1 << CatH)) newPosition--;
                    if (IsHalant(glyphs[newPosition]) && glyphs[newPosition].Position != PosPreM) {
                        if (newPosition + 1 < end && glyphs[newPosition + 1].Category == CatZwj && newPosition > start) {
                            newPosition--;
                            continue;
                        }
                    } else {
                        newPosition = start;
                    }
                    break;
                }
                if (start < newPosition && glyphs[newPosition].Position != PosPreM) {
                    for (var i = newPosition; i > start; i--) {
                        if (glyphs[i - 1].Position == PosPreM) {
                            var old = i - 1;
                            if (old < b && b <= newPosition) b--;
                            MoveForward(glyphs, old, newPosition);
                            MergeClusters(glyphs, newPosition, Math.Min(end, b + 1));
                            newPosition--;
                        }
                    }
                } else {
                    for (var i = start; i < b; i++) {
                        if (glyphs[i].Position == PosPreM) {
                            MergeClusters(glyphs, i, Math.Min(end, b + 1));
                            break;
                        }
                    }
                }
            }

            // The reph, where `rphf` formed one: after the first halant
            // before the base, else at the end before the syllable modifiers.
            if (start + 1 < end && glyphs[start].Position == PosRaToBecomeReph && glyphs[start].Ligated && !glyphs[start].Multiplied) {
                var target = RephAfterHalant(glyphs, start, b);
                if (target < 0) {
                    var p = end - 1;
                    while (p > start && glyphs[p].Position == PosSmvd) p--;
                    if (IsHalant(glyphs[p])) {
                        for (var i = b + 1; i < p; i++) {
                            if (((Matras >> glyphs[i].Category) & 1) != 0) p--;
                        }
                    }
                    target = p;
                }
                MergeClusters(glyphs, start, target + 1);
                MoveForward(glyphs, start, target);
            }
        }

        static int RephAfterHalant(List<LayoutGlyph> glyphs, int start, int b) {
            var p = start + 1;
            while (p < b && !IsHalant(glyphs[p])) p++;
            if (p < b && IsHalant(glyphs[p])) {
                if (p + 1 < b && IsJoiner(glyphs[p + 1])) p++;
                return p;
            }
            return -1;
        }
    }
}
