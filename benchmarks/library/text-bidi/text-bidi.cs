// Port of text-bidi.sb. .NET has no bidirectional algorithm a program can
// call (CharUnicodeInfo's Bidi_Class is internal, and of strong classes
// only), so this is Sable.Text's Bidi.sb in C#, over UTF-16 code points: the
// same tables, staged as .NET stages its own (a block index and blocks of
// 128, made once from runs that tools/unicode-tables.py writes below), the
// same uniform paragraphs that keep nothing, the same arrays kept from one
// paragraph to the next, and the same rules (P2–P3, X1–X10, W1–W7, N0–N2,
// I1–I2, L1–L2), checked for overflow as Sable's are. A paragraph keeps a
// level for each UTF-16 unit, where Bidi.sb keeps one for each scalar: the
// same number for text of the Basic Multilingual Plane, each found where
// the language's own indices are (Bidi.sb's, from byte offsets).
[Benchmark("library/text-bidi", 1)]
[Benchmark("library/text-bidi", 8)]
static class LibraryTextBidi {
    const string English = "The quick brown fox (it was quick) jumps over 12 lazy dogs, again and again; that is 3.5% of them.";
    const string Hebrew = "He wrote \"\u05E9\u05DC\u05D5\u05DD \u05E2\u05D5\u05DC\u05DD [123]\" and then 4-5 more \u05D3\u05D1\u05E8\u05D9\u05DD.";
    const string Arabic = "\u0645\u0631\u062D\u0628\u0627 \u0628\u0627\u0644\u0639\u0627\u0644\u0645 (\u0661\u0662\u0663) \u2066abc 42\u2069 \u0648 7.5 \u0645\u0646 \u0643\u0644!";

    public static Func<string> Setup(int count) {
        checked {
            Bidi.Load();
            var paragraphs = Sentences(English, count) + "\n" + Sentences(Hebrew, count) + "\n" + Sentences(Arabic, count) + "\n";
            var text = string.Concat(Enumerable.Repeat(paragraphs, 1000 / count));
            return () => Run(text);
        }
    }

    static string Sentences(string sentence, int count) => string.Join(" ", Enumerable.Repeat(sentence, count));

    static string Run(string text) {
        checked {
            long total = 0;
            foreach (var paragraph in Bidi.Paragraphs(text)) {
                total += paragraph.Level;
                // Lines of ten words: each ends after its tenth space.
                var start = paragraph.Start;
                var spaces = 0;
                for (var at = start; at < paragraph.End; at++) {
                    if (text[at] == ' ' && ++spaces == 10) {
                        total += Line(paragraph, start, at + 1);
                        start = at + 1;
                        spaces = 0;
                    }
                }
                if (start < paragraph.End) total += Line(paragraph, start, paragraph.End);
            }
            return total.ToString();
        }
    }

    static long Line(Paragraph paragraph, int start, int end) {
        checked {
            long total = 0;
            foreach (var run in paragraph.Line(start, end)) total += run.Level + 1;
            return total;
        }
    }

    readonly record struct BidiRun(int Start, int End, byte Level);

    sealed class Paragraph {
        public string Text = "";
        public int Start, End, Level;
        // Each UTF-16 unit's level, + 128 for what L1 puts at the
        // paragraph's level at a line's end; empty for a uniform paragraph.
        public byte[] Levels = [];

        public List<BidiRun> Line(int lineStart, int lineEnd) {
            checked {
                var from = lineStart - Start;
                var to = lineEnd - Start;
                var trailing = to;
                if (Levels.Length > 0) {
                    while (trailing > from && Levels[trailing - 1] >= 128) trailing--;
                }
                var runs = Runs(from, to, trailing);
                Bidi.Reorder(runs);
                return runs;
            }
        }

        List<BidiRun> Runs(int from, int to, int trailing) {
            checked {
                if (from == to) return new List<BidiRun>();
                if (Levels.Length == 0) return new List<BidiRun>(1) { new BidiRun(Start + from, Start + to, (byte)Level) };
                var paragraphLevel = (byte)Level;
                var count = 1;
                var previous = from < trailing ? (byte)(Levels[from] & 127) : paragraphLevel;
                for (var i = from + 1; i < trailing; i++) {
                    var here = (byte)(Levels[i] & 127);
                    if (here != previous) {
                        count++;
                        previous = here;
                    }
                }
                if (trailing < to && previous != paragraphLevel) count++;
                var found = new List<BidiRun>(count);
                var first = from;
                previous = from < trailing ? (byte)(Levels[from] & 127) : paragraphLevel;
                for (var i = from + 1; i < trailing; i++) {
                    var here = (byte)(Levels[i] & 127);
                    if (here != previous) {
                        found.Add(new BidiRun(Start + first, Start + i, previous));
                        first = i;
                        previous = here;
                    }
                }
                if (trailing < to && previous != paragraphLevel) {
                    found.Add(new BidiRun(Start + first, Start + trailing, previous));
                    first = trailing;
                    previous = paragraphLevel;
                }
                found.Add(new BidiRun(Start + first, Start + to, previous));
                return found;
            }
        }
    }

    static class Bidi {
        public const int L = 0, R = 1, AL = 2, EN = 3, ES = 4, ET = 5, AN = 6, CS = 7, NSM = 8, BN = 9, B = 10, S = 11,
            WS = 12, ON = 13, LRE = 14, LRO = 15, RLE = 16, RLO = 17, PDF = 18, LRI = 19, RLI = 20, FSI = 21, PDI = 22;
        public const uint RemovedMask = 0x7_C200, TrailingMask = 0x7F_D200, InitiatorMask = 0x38_0000,
            NeutralMask = 0x78_3C00, RightOrNumberMask = 0x4E;

        static ushort[] index = [];
        static byte[] blocks = [];
        static readonly Dictionary<int, int> pairs = new();
        static readonly Dictionary<int, int> canonical = new();

        public static bool In(uint mask, int kind) => ((mask >> kind) & 1) == 1;

        // The class runs, staged: an index of blocks of 128 code points, each block kept once.
        public static void Load() {
            checked {
                if (index.Length != 0) return;
                var values = new byte[0x110000];
                var records = ClassRuns.Length / 7;
                for (var r = 0; r < records; r++) {
                    var start = Number(ClassRuns, r * 7, 5);
                    var end = r + 1 < records ? Number(ClassRuns, (r + 1) * 7, 5) : 0x110000;
                    var value = (byte)Number(ClassRuns, r * 7 + 5, 2);
                    for (var c = start; c < end; c++) values[c] = value;
                }
                var found = new Dictionary<string, int>();
                var list = new List<byte>();
                index = new ushort[0x110000 >> 7];
                for (var b = 0; b < index.Length; b++) {
                    var key = Convert.ToBase64String(values, b << 7, 128);
                    if (!found.TryGetValue(key, out var at)) {
                        at = found.Count;
                        found[key] = at;
                        list.AddRange(new ArraySegment<byte>(values, b << 7, 128));
                    }
                    index[b] = (ushort)at;
                }
                blocks = list.ToArray();
                for (var i = 0; i < BracketPairs.Length; i += 2) pairs[BracketPairs[i]] = BracketPairs[i + 1];
                for (var i = 0; i < CanonicalBrackets.Length; i += 2) canonical[CanonicalBrackets[i]] = CanonicalBrackets[i + 1];
            }
        }

        static int Number(string text, int at, int width) {
            checked {
                var value = 0;
                for (var i = 0; i < width; i++) value = value * 32 + (text[at + i] - '0');
                return value;
            }
        }

        public static byte ClassOf(int code) => blocks[index[code >> 7] << 7 | code & 127];

        static int CanonicalBracket(int code) => canonical.TryGetValue(code, out var other) ? other : code;

        public static List<Paragraph> Paragraphs(string text) {
            checked {
                var count = 0;
                for (var i = 0; i < text.Length; i = ParagraphEnd(text, i)) count++;
                var found = new List<Paragraph>(count);
                var resolver = new Resolver();
                for (var i = 0; i < text.Length;) {
                    var next = ParagraphEnd(text, i);
                    found.Add(Resolve(text, i, next, resolver));
                    i = next;
                }
                return found;
            }
        }

        static int ParagraphEnd(string text, int start) {
            checked {
                var i = start;
                while (i < text.Length) {
                    // A separator is below U+0020, from U+0080 to U+00BF or from
                    // U+2000 to U+2FFF (tools/unicode-tables.py checks).
                    int unit = text[i];
                    if (unit >= 0x20 && (unit < 0x80 || unit >= 0xC0 && unit < 0x2000 || unit >= 0x3000)) {
                        i++;
                        continue;
                    }
                    var code = CodePointAt(text, i, out var width);
                    i += width;
                    if (ClassOf(code) == B && !(code == 0x0D && i < text.Length && text[i] == '\n')) return i;
                }
                return text.Length;
            }
        }

        static int CodePointAt(string text, int at, out int width) {
            checked {
                var unit = text[at];
                if (char.IsHighSurrogate(unit) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1])) {
                    width = 2;
                    return char.ConvertToUtf32(unit, text[at + 1]);
                }
                width = 1;
                return unit;
            }
        }

        public static Paragraph Resolve(string text, int start, int end, Resolver resolver) {
            checked {
                var uniform = UniformLevel(text, start, end, -1);
                if (uniform >= 0) return new Paragraph { Text = text, Start = start, End = end, Level = uniform };
                resolver.Reset(text, start, end);
                var level = resolver.FirstStrong(0, resolver.Count) == 1 ? 1 : 0;
                resolver.Resolve((byte)level);
                return new Paragraph { Text = text, Start = start, End = end, Level = level, Levels = resolver.UnitLevels(start, end) };
            }
        }

        public const uint ExplicitMask = 0x7F_C000, LeftLevelMask = 0x46, RightLevelMask = 0x49;

        // As Bidi.sb's bidiUniformLevel: four ASCII units at once (a ulong).
        static int UniformLevel(string text, int start, int end, int given) {
            checked {
                var level = given;
                uint seen = 0;
                var i = start;
                while (i < end) {
                    uint kinds = 0;
                    var word = end - i >= 4
                        ? System.Runtime.InteropServices.MemoryMarshal.Read<ulong>(System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan(i, 4)))
                        : ulong.MaxValue;
                    if ((word & 0xFF80_FF80_FF80_FF80) == 0) {
                        for (var b = 0; b < 4; b++) {
                            kinds |= 1u << (ClassOf((int)(word & 0x7F)) & 31);
                            word >>= 16;
                        }
                        i += 4;
                    } else {
                        var code = CodePointAt(text, i, out var width);
                        kinds = 1u << (ClassOf(code) & 31);
                        i += width;
                    }
                    if (level < 0) {
                        if ((kinds & (1u << L | 1u << B)) != 0) level = 0;
                        else if ((kinds & (1u << R | 1u << AL)) != 0) level = 1;
                    }
                    seen |= kinds;
                    if ((seen & (ExplicitMask | 1u << AN)) != 0 || level == 0 && (seen & LeftLevelMask) != 0
                        || level == 1 && (seen & RightLevelMask) != 0) {
                        return -1;
                    }
                }
                return level < 0 ? 0 : level;
            }
        }

        public static void Reorder(List<BidiRun> runs) {
            checked {
                int highest = 0, lowestOdd = 127;
                foreach (var run in runs) {
                    if (run.Level > highest) highest = run.Level;
                    if (run.Level % 2 == 1 && run.Level < lowestOdd) lowestOdd = run.Level;
                }
                for (var level = highest; level >= lowestOdd; level--) {
                    var i = 0;
                    while (i < runs.Count) {
                        if (runs[i].Level < level) {
                            i++;
                            continue;
                        }
                        var end = i + 1;
                        while (end < runs.Count && runs[end].Level >= level) end++;
                        runs.Reverse(i, end - i);
                        i = end;
                    }
                }
            }
        }

        static byte DirectionOf(byte type) => type == L ? (byte)L : In(RightOrNumberMask, type) ? (byte)R : (byte)ON;

        static byte ImplicitLevel(byte level, byte type) {
            checked {
                if (level % 2 == 1) return type == R ? level : (byte)(level + 1);
                return type == L ? level : type == R ? (byte)(level + 1) : (byte)(level + 2);
            }
        }

        public sealed class Resolver {
            string text = "";
            // Each code point's class, of a paragraph with explicit formatting
            // or what X9 removes alone.
            byte[] Classes = [];
            // The brackets in order, three numbers each: the place, the code
            // point, and 32 for an opening one or 64 for a closing one, + 128
            // for each nonspacing mark right after it.
            readonly List<int> brackets = new();
            public int Count;
            uint seen;
            bool hasBrackets;
            byte[] types = [];
            public byte[] Levels = [];
            // Empty without isolates; else the scratch array, of which the
            // first Count are the paragraph's.
            int[] matching = [];
            int[] matchingScratch = [];
            byte[] explicitScratch = [];
            // The sequence, and before X10 the unmatched initiators and the
            // directional status stack.
            List<int> sequence = new();
            // The sequence's types: an array of the paragraph's count, of
            // which the first 'length' are the sequence's.
            byte[] work = [];
            int length;
            bool whole;
            readonly List<int> pairList = new();
            readonly List<int> openings = new();
            byte paragraphLevel;

            public void Reset(string text, int start, int end) {
                checked {
                    this.text = text;
                    seen = 0;
                    whole = false;
                    brackets.Clear();
                    sequence.Clear();
                    matching = [];
                    var count = end - start;
                    for (var at = start; at < end; at++) {
                        if (char.IsLowSurrogate(text[at]) && at > start && char.IsHighSurrogate(text[at - 1])) count--;
                    }
                    // A unit each: the levels are made of them, in place, for the
                    // whole paragraph.
                    types = new byte[end - start];
                    var i = start;
                    var n = 0;
                    while (i < end) {
                        int code = text[i];
                        var width = 1;
                        if (code >= 0xD800) code = CodePointAt(text, i, out width);
                        var value = ClassOf(code);
                        var kind = (byte)(value & 31);
                        if (value >= 32) {
                            brackets.Add(n);
                            brackets.Add(code);
                            brackets.Add(value & 96);
                        } else if (kind == NSM && brackets.Count > 0) {
                            var last = brackets.Count - 3;
                            if (brackets[last] + (brackets[last + 2] >> 7) + 1 == n) brackets[last + 2] += 128;
                        }
                        types[n] = kind;
                        n++;
                        seen |= 1u << kind;
                        i += width;
                    }
                    Count = n;
                    hasBrackets = brackets.Count > 0;
                }
            }

            bool HasIsolates => (seen & (InitiatorMask | 1u << PDI)) != 0;
            int Kind(int i) => Classes[i] & 31;
            bool IsRemoved(int i) => In(RemovedMask, Classes[i] & 31);

            public int FirstStrong(int from, int to) {
                checked {
                    var depth = 0;
                    for (var i = from; i < to; i++) {
                        int kind = types[i];
                        if (In(InitiatorMask, kind)) depth++;
                        else if (kind == PDI) { if (depth > 0) depth--; }
                        else if (kind == B) return -1;
                        else if (depth == 0) {
                            if (kind == L) return 0;
                            if (kind == R || kind == AL) return 1;
                        }
                    }
                    return -1;
                }
            }

            public void Resolve(byte level) {
                checked {
                    paragraphLevel = level;
                    if ((seen & (ExplicitMask | 1u << BN)) == 0) {
                        whole = true;
                        var scratch = work;
                        work = types;
                        length = Count;
                        var direction = (byte)(level % 2 == 0 ? L : R);
                        ResolveWork(level, direction, direction);
                        Levels = work;
                        work = scratch;
                        return;
                    }
                    if (Classes.Length < Count) Classes = new byte[Math.Max(Count, Classes.Length * 2)];
                    Array.Copy(types, Classes, Count);
                    for (var b = 0; b < brackets.Count; b += 3) Classes[brackets[b]] |= (byte)(brackets[b + 2] & 96);
                    if (work.Length < Count) work = new byte[Math.Max(Count, work.Length * 2)];
                    if (sequence.Capacity < Count) sequence.Capacity = Count;
                    // The explicit levels in a scratch array: the resolved ones
                    // are written over the types, which are a unit each.
                    if (explicitScratch.Length < Count) explicitScratch = new byte[Math.Max(Count, explicitScratch.Length * 2)];
                    Levels = explicitScratch;
                    Array.Fill(Levels, level, 0, Count);
                    if (HasIsolates) MatchIsolates();
                    ExplicitLevels();
                    ResolveSequences();
                    for (var i = 0; i < Count; i++) {
                        if (IsRemoved(i)) {
                            types[i] = i == 0 ? level : types[i - 1];
                            continue;
                        }
                        types[i] = ImplicitLevel(Levels[i], types[i]);
                    }
                    Levels = types;
                }
            }

            void MatchIsolates() {
                checked {
                    if (matchingScratch.Length < Count) matchingScratch = new int[Math.Max(Count, matchingScratch.Length * 2)];
                    matching = matchingScratch;
                    Array.Fill(matching, -1, 0, Count);
                    var unmatched = sequence;
                    for (var i = 0; i < Count; i++) {
                        var kind = Kind(i);
                        if (In(InitiatorMask, kind)) {
                            matching[i] = Count;
                            unmatched.Add(i);
                        } else if (kind == PDI && unmatched.Count > 0) {
                            var initiator = unmatched[^1];
                            unmatched.RemoveAt(unmatched.Count - 1);
                            matching[initiator] = i;
                            matching[i] = initiator;
                        } else if (kind == B) {
                            unmatched.Clear();
                        }
                    }
                    unmatched.Clear();
                }
            }

            void ExplicitLevels() {
                checked {
                    if ((seen & 0x7F_C000) == 0) return;
                    var stack = sequence;
                    stack.Add(paragraphLevel);
                    int overflowIsolates = 0, overflowEmbeddings = 0, validIsolates = 0;
                    for (var i = 0; i < Count; i++) {
                        var kind = Kind(i);
                        var top = stack[^1];
                        var topLevel = (byte)(top & 0xFF);
                        if (kind == LRI || kind == RLI || kind == FSI) {
                            Levels[i] = topLevel;
                            SetOverride(i, top);
                            var rightToLeft = kind == RLI;
                            if (kind == FSI) rightToLeft = FirstStrong(i + 1, matching[i]) == 1;
                            var next = rightToLeft ? (topLevel + 1) | 1 : (topLevel + 2) & 0xFE;
                            if (next <= 125 && overflowIsolates == 0 && overflowEmbeddings == 0) {
                                validIsolates++;
                                stack.Add(next | 1024);
                            } else {
                                overflowIsolates++;
                            }
                        } else if (kind >= LRE && kind <= RLO) {
                            Levels[i] = topLevel;
                            var rightToLeft = kind == RLE || kind == RLO;
                            var next = rightToLeft ? (topLevel + 1) | 1 : (topLevel + 2) & 0xFE;
                            if (next <= 125 && overflowIsolates == 0 && overflowEmbeddings == 0) {
                                stack.Add(next | (kind == LRO ? 256 : kind == RLO ? 512 : 0));
                            } else if (overflowIsolates == 0) {
                                overflowEmbeddings++;
                            }
                        } else if (kind == PDI) {
                            if (overflowIsolates > 0) {
                                overflowIsolates--;
                            } else if (validIsolates > 0) {
                                overflowEmbeddings = 0;
                                while ((stack[^1] & 1024) == 0) stack.RemoveAt(stack.Count - 1);
                                stack.RemoveAt(stack.Count - 1);
                                validIsolates--;
                            }
                            var now = stack[^1];
                            Levels[i] = (byte)(now & 0xFF);
                            SetOverride(i, now);
                        } else if (kind == PDF) {
                            Levels[i] = topLevel;
                            if (overflowIsolates > 0) {
                            } else if (overflowEmbeddings > 0) {
                                overflowEmbeddings--;
                            } else if ((top & 1024) == 0 && stack.Count >= 2) {
                                stack.RemoveAt(stack.Count - 1);
                            }
                        } else if (kind == B) {
                            Levels[i] = paragraphLevel;
                            stack.Clear();
                            stack.Add(paragraphLevel);
                            overflowIsolates = overflowEmbeddings = validIsolates = 0;
                        } else {
                            Levels[i] = topLevel;
                            if (kind != BN) SetOverride(i, top);
                        }
                    }
                    stack.Clear();
                }
            }

            void SetOverride(int i, int entry) {
                checked {
                    if ((entry & 256) != 0) types[i] = L;
                    else if ((entry & 512) != 0) types[i] = R;
                }
            }

            void ResolveSequences() {
                checked {
                    var isolates = matching.Length > 0;
                    var i = 0;
                    while (i < Count) {
                        if (IsRemoved(i)) {
                            i++;
                            continue;
                        }
                        var skips = isolates && Kind(i) == PDI && matching[i] >= 0;
                        sequence.Clear();
                        var at = i;
                        var next = Count;
                        while (true) {
                            var runLevel = Levels[at];
                            var last = at;
                            var j = at;
                            while (j < Count) {
                                if (IsRemoved(j)) {
                                    j++;
                                    continue;
                                }
                                if (Levels[j] != runLevel) break;
                                if (!skips) sequence.Add(j);
                                last = j;
                                j++;
                            }
                            if (at == i) next = j;
                            if (skips || !isolates || !In(InitiatorMask, Kind(last)) || matching[last] >= Count) break;
                            at = matching[last];
                        }
                        if (!skips) ResolveSequence();
                        i = next;
                    }
                }
            }

            void ResolveSequence() {
                checked {
                    length = sequence.Count;
                    var first = sequence[0];
                    var last = sequence[length - 1];
                    var level = Levels[first];
                    var before = first - 1;
                    while (before >= 0 && IsRemoved(before)) before--;
                    var levelBefore = before >= 0 ? Levels[before] : paragraphLevel;
                    var sos = (byte)(Math.Max(levelBefore, level) % 2 == 0 ? L : R);
                    var levelAfter = paragraphLevel;
                    if (!In(InitiatorMask, Kind(last))) {
                        var after = last + 1;
                        while (after < Count && IsRemoved(after)) after++;
                        if (after < Count) levelAfter = Levels[after];
                    }
                    var eos = (byte)(Math.Max(levelAfter, level) % 2 == 0 ? L : R);
                    for (var k = 0; k < length; k++) work[k] = types[sequence[k]];
                    ResolveWork(level, sos, eos);
                    for (var k = 0; k < length; k++) types[sequence[k]] = work[k];
                }
            }

            int At(int k) => whole ? k : sequence[k];

            void ResolveWork(byte level, byte sos, byte eos) {
                checked {
                    var embedding = (byte)(level % 2 == 0 ? L : R);
                    var previous = sos;
                    var strong = sos;
                    for (var k = 0; k < length; k++) {
                        var type = work[k];
                        if (type == NSM) type = previous >= LRI && previous <= PDI ? (byte)ON : previous;
                        previous = type;
                        if (type == L || type == R || type == AL) strong = type;
                        else if (type == EN && strong == AL) type = AN;
                        if (type == AL) type = R;
                        work[k] = type;
                        if (k >= 2) {
                            var middle = work[k - 1];
                            if (middle == ES || middle == CS) {
                                var left = work[k - 2];
                                if (left == type && (left == EN || middle == CS && left == AN)) work[k - 1] = left;
                            }
                        }
                    }
                    strong = sos;
                    var before = sos;
                    for (var k = 0; k < length;) {
                        var type = work[k];
                        if (type == ET) {
                            var end = k + 1;
                            while (end < length && work[end] == ET) end++;
                            type = k > 0 && before == EN || end < length && work[end] == EN ? (byte)EN : (byte)ON;
                            before = type;
                            var shown = type == EN && strong == L ? (byte)L : type;
                            for (; k < end; k++) work[k] = shown;
                            continue;
                        }
                        if (type == ES || type == CS) type = ON;
                        before = type;
                        if (type == L || type == R) strong = type;
                        else if (type == EN && strong == L) type = L;
                        work[k] = type;
                        k++;
                    }
                    if (hasBrackets) ResolveBrackets(sos, embedding);
                    var leading = sos;
                    for (var k = 0; k < length;) {
                        var type = work[k];
                        if (!In(NeutralMask, type)) {
                            leading = (byte)DirectionOf(type);
                            work[k] = whole ? ImplicitLevel(level, type) : type;
                            k++;
                            continue;
                        }
                        var end = k + 1;
                        while (end < length && In(NeutralMask, work[end])) end++;
                        var trailing = end == length ? eos : DirectionOf(work[end]);
                        var resolved = leading == trailing ? leading : embedding;
                        var value = whole ? ImplicitLevel(level, resolved) : resolved;
                        for (; k < end; k++) work[k] = value;
                    }
                }
            }

            void ResolveBrackets(byte sos, byte embedding) {
                checked {
                    pairList.Clear();
                    openings.Clear();
                    var b = 0;
                    var k = -1;
                    while (true) {
                        if (whole) {
                            if (b == brackets.Count) break;
                            k = brackets[b];
                            b += 3;
                        } else {
                            k++;
                            if (k == length) break;
                            var at = sequence[k];
                            if (Classes[at] < 32) continue;
                            b = BracketEntry(at) + 3;
                        }
                        if (work[k] != ON) continue;
                        var code = brackets[b - 2];
                        if ((brackets[b - 1] & 32) != 0) {
                            if (openings.Count == 63 * 3) break;
                            openings.Add(CanonicalBracket(pairs[code]));
                            openings.Add(k);
                            openings.Add(b - 3);
                            continue;
                        }
                        var closing = CanonicalBracket(code);
                        for (var top = openings.Count - 3; top >= 0; top -= 3) {
                            if (openings[top] == closing) {
                                pairList.Add(openings[top + 1]);
                                pairList.Add(k);
                                pairList.Add(openings[top + 2]);
                                pairList.Add(b - 3);
                                openings.RemoveRange(top, openings.Count - top);
                                break;
                            }
                        }
                    }
                    if (pairList.Count == 0) return;
                    for (var i = 4; i < pairList.Count; i += 4) {
                        int opening = pairList[i], closing = pairList[i + 1], openingEntry = pairList[i + 2], closingEntry = pairList[i + 3];
                        var j = i;
                        while (j > 0 && pairList[j - 4] > opening) {
                            pairList[j] = pairList[j - 4];
                            pairList[j + 1] = pairList[j - 3];
                            pairList[j + 2] = pairList[j - 2];
                            pairList[j + 3] = pairList[j - 1];
                            j -= 4;
                        }
                        pairList[j] = opening;
                        pairList[j + 1] = closing;
                        pairList[j + 2] = openingEntry;
                        pairList[j + 3] = closingEntry;
                    }
                    for (var p = 0; p < pairList.Count; p += 4) {
                        int opening = pairList[p], closing = pairList[p + 1], openingEntry = pairList[p + 2], closingEntry = pairList[p + 3];
                        var found = ON;
                        for (k = opening + 1; k < closing; k++) {
                            var direction = DirectionOf(work[k]);
                            if (direction == embedding) {
                                found = embedding;
                                break;
                            }
                            if (direction != ON) found = direction;
                        }
                        if (found == ON) continue;
                        if (found != embedding) {
                            int context = sos;
                            for (k = opening - 1; k >= 0; k--) {
                                var direction = DirectionOf(work[k]);
                                if (direction != ON) {
                                    context = direction;
                                    break;
                                }
                            }
                            if (context != found) found = embedding;
                        }
                        SetBracket(opening, openingEntry, (byte)found);
                        SetBracket(closing, closingEntry, (byte)found);
                    }
                }
            }

            int BracketEntry(int at) {
                checked {
                    int low = 0, high = brackets.Count / 3 - 1;
                    while (low < high) {
                        var middle = (low + high) / 2;
                        if (brackets[middle * 3] < at) low = middle + 1; else high = middle;
                    }
                    return low * 3;
                }
            }

            public byte[] UnitLevels(int start, int end) {
                checked {
                    var resetting = false;
                    var after = end - start;
                    for (var k = Count - 1; k >= 0; k--) {
                        var at = after - 1;
                        if (char.IsLowSurrogate(text[start + at]) && at > 0 && char.IsHighSurrogate(text[start + at - 1])) at--;
                        var kind = whole ? ClassOf(CodePointAt(text, start + at, out _)) & 31 : Classes[k] & 31;
                        var value = Levels[k];
                        if (kind == S || kind == B) {
                            value = paragraphLevel;
                            resetting = true;
                        } else if (In(TrailingMask, kind)) {
                            value = (byte)((resetting ? paragraphLevel : value) | 128);
                        } else {
                            resetting = false;
                        }
                        while (after > at) Levels[--after] = value;
                    }
                    return Levels;
                }
            }

            void SetBracket(int k, int entry, byte direction) {
                checked {
                    work[k] = direction;
                    var j = k + 1;
                    if (whole) {
                        for (var end = j + (brackets[entry + 2] >> 7); j < end; j++) work[j] = direction;
                        return;
                    }
                    for (; j < length && Kind(sequence[j]) == NSM; j++) work[j] = direction;
                }
            }
        }

    // From here to its end, tools/unicode-tables.py writes this.
    // Bidi_Class (as Bidi.sb's classes) + 32 for an opening bracket and 64 for a closing one, as runs:
    // the first code point (5 digits of base 32, '0' to 'O') and the value (2), from Unicode 16.0.0.
    const string ClassRuns =
        "0000009000090;0000:0:0000;0;0000<0<0000=0:0000>090000L0:0000O0;000100<000110=0001305" +
        "000160=000181=000192=0001:0=0001;040001<070001=040001>070001@030001J070001K0=0002100" +
        "0002K1=0002L0=0002M2=0002N0=00031000003K1=0003L0=0003M2=0003N0=0003O09000450:0004609" +
        "0005007000510=0005205000560=0005:000005;0=0005=090005>0=0005@050005B030005D0=0005E00" +
        "0005F0=0005I030005J000005K0=00060000006G0=0006H000007G0=0007H00000EI0=000EK00000F20=" +
        "000F@00000FB0=000G000000G50=000G>00000G?0=000H008000K@00000KD0=000KF00000KN0=000KO00" +
        "000L40=000L600000L70=000L800000OF0=000OG0000143080014:00001<:0=001<;00001<=0=001<?05" +
        "001<@01001<A08001=N01001=O08001>001001>108001>301001>408001>601001>708001>801001@006" +
        "001@60=001@802001@905001@;02001@<07001@=02001@>0=001@@08001@K02001B;08001C006001C:05" +
        "001C;06001C=02001C@08001CA02001FF08001FM06001FN0=001FO08001G502001G708001G90=001G:08" +
        "001G>02001G@03001GJ02001HA08001HB02001I@08001J;02001M608001MA02001N001001O;08001OD01" +
        "001OF0=001OJ01001OM08001ON010020F080020J010020K0800214010021508002180100219080021>01" +
        "0022I080022L0100230020024@060024B020024G0800250020026:080027206002730800283000029J08" +
        "0029K000029L080029M00002:108002:900002:=08002:>00002:A08002:H00002;208002;400002<108" +
        "002<200002=L08002=M00002>108002>500002>=08002>>00002?208002?400002?B05002?D00002?K05" +
        "002?L00002?N08002?O00002@108002@300002AL08002AM00002B108002B300002B708002B900002B;08" +
        "002B>00002BA08002BB00002C@08002CB00002CE08002CF00002D108002D300002EL08002EM00002F108" +
        "002F600002F708002F900002F=08002F>00002G208002G400002GA05002GB00002GJ08002H000002H108" +
        "002H200002IL08002IM00002IO08002J000002J108002J500002J=08002J>00002JE08002JG00002K208" +
        "002K400002L208002L300002N008002N100002N=08002N>00002OC0=002OI05002OJ0=002OK000030008" +
        "0030100003040800305000031L080031M000031N080032100003260800329000032:080032>000032E08" +
        "0032G00003320800334000033H0=0033O00003410800342000035L080035M000036<080036>000037208" +
        "0037400003800800382000039K080039M00003:108003:500003:=08003:>00003;208003;400003<108" +
        "003<200003>:08003>;00003>B08003>E00003>F08003>G00003AA08003AB00003AD08003AK00003AO05" +
        "003B000003B708003B?00003EA08003EB00003ED08003EM00003F808003F?00003HH08003HJ00003IE08" +
        "003IF00003IG08003IH00003II08003IJ1=003IK2=003IL1=003IM2=003IN00003KA08003KO00003L008" +
        "003L500003L608003L800003L=08003LH00003LI08003MM00003N608003N7000041=080041A000041B08" +
        "0041H000041I080041K000041M080041O000042H080042J000042N0800431000043A080043E000044208" +
        "0044300004450800447000044=080044>000044M080044N00004JM08004K000004L@0=004LJ00005000=" +
        "0050100005D00<005D100005DK1=005DL2=005DM00005HB08005HE00005IB08005ID00005JB08005JD00" +
        "005KB08005KD00005MD08005MF00005MG08005MN00005N608005N700005N908005ND00005NK05005NL00" +
        "005NM08005NN00005O@0=005OJ00006000=0060;080060>090060?080060@00006450800647000065908" +
        "0065:0000690080069300006970800699000069B080069C000069I080069L00006:00=006:100006:40=" +
        "006:600006>N0=006@000006@G08006@I00006@K08006@L00006BF08006BG00006BH08006BO00006C008" +
        "006C100006C208006C300006C508006C=00006CC08006CM00006CO08006D000006E@08006F?00006H008" +
        "006H400006ID08006IE00006IF08006IK00006IL08006IM00006J208006J300006K;08006KD00006L008" +
        "006L200006M208006M600006M808006M:00006M;08006M>00006O608006O700006O808006O:00006O=08" +
        "006O>00006O?08006OB000071<080071D000071F080071H000076@080076C000076D0800771000077208" +
        "00779000077=080077>000077D080077E000077H080077J00007>008007@000007MM0=007MN00007MO0=" +
        "007N200007N=0=007N@00007NM0=007O000007O=0=007O@00007OM0=007OO00008000<0080;090080>00" +
        "0080?010080@0=008180<008190:0081:0>0081;0@0081<0B0081=0?0081>0A0081?070081@050081E0=" +
        "0082407008251=008262=008270=0082O0<0083009008360C008370D008380E008390F0083:090083@03" +
        "0083A000083D030083J040083L0=0083M1=0083N2=0083O0000840030084:040084<0=0084=1=0084>2=" +
        "0084?0000850050086@080087A00008800=0088200008830=0088700008880=0088:000088D0=0088E00" +
        "0088F0=0088I000088N0=0089400008950=0089600008970=0089800008990=0089:000089>050089?00" +
        "0089J0=0089L00008:00=008:500008::0=008:>00008:@0=008;000008<90=008<<00008<@0=008@B04" +
        "008@C05008@D0=008H81=008H92=008H:1=008H;2=008H<0=008I91=008I:2=008I;0=008IF00008KK0=" +
        "008LE00008LF0=0091:00009200=0092;00009300=00948030094L000097:0=009E<00009E=0=009K81=" +
        "009K92=009K:1=009K;2=009K<1=009K=2=009K>1=009K?2=009K@1=009KA2=009KB1=009KC2=009KD1=" +
        "009KE2=009KF0=009N51=009N62=009N70=009O61=009O72=009O81=009O92=009O:1=009O;2=009O<1=" +
        "009O=2=009O>1=009O?2=009O@0=00:000000:800=00:<31=00:<42=00:<51=00:<62=00:<71=00:<82=" +
        "00:<91=00:<:2=00:<;1=00:<<2=00:<=1=00:<>2=00:<?1=00:<@2=00:<A1=00:<B2=00:<C1=00:<D2=" +
        "00:<E1=00:<F2=00:<G1=00:<H2=00:<I0=00:>H1=00:>I2=00:>J1=00:>K2=00:>L0=00:?L1=00:?M2=" +
        "00:?N0=00:KD0000:KF0=00:LF0000:LG0=00;000000;750=00;7;0000;7?0800;7B0000;7I0=00;8000" +
        "00;;O0800;<00000;?00800;@00=00;A21=00;A32=00;A41=00;A52=00;A61=00;A72=00;A81=00;A92=" +
        "00;A:0=00;BE1=00;BF2=00;BG1=00;BH2=00;BI1=00;BJ2=00;BK1=00;BL2=00;BM0=00;BN0000;D00=" +
        "00;DJ0000;DK0=00;GD0000;H00=00;NF0000;O@0=00<000<00<010=00<050000<081=00<092=00<0:1=" +
        "00<0;2=00<0<1=00<0=2=00<0>1=00<0?2=00<0@1=00<0A2=00<0B0=00<0D1=00<0E2=00<0F1=00<0G2=" +
        "00<0H1=00<0I2=00<0J1=00<0K2=00<0L0=00<110000<1:0800<1>0000<1@0=00<1A0000<1F0=00<1H00" +
        "00<1M0=00<200000<4I0800<4K0=00<4M0000<500=00<510000<7K0=00<7L0000<>00=00<?60000<??0=" +
        "00<?@0000<@M0=00<@O0000<B@0=00<C00000<CL0=00<CO0000<EA0=00<F00000<F<0=00<F@0000<KG0=" +
        "00<KK0000<NN0=00<O00000<OO0=00=000000C>00=00C@0000194@0=0196700019@=0=019@@00019C?08" +
        "019CC0=019CD08019CN0=019D000019DN08019E000019G@08019GB00019H00=019I200019L80=019L900" +
        "01:020801:030001:060801:070001:0;0801:0<0001:150801:170001:180=01:1<0801:1=0001:1H05" +
        "01:1J0001:3D0=01:3H0001:640801:660001:700801:7B0001:7O0801:800001:960801:9>0001::708" +
        "01::B0001:<00801:<30001:=C0801:=D0001:=F0801:=J0001:=L0801:=N0001:?50801:?60001:A908" +
        "01:A?0001:AA0801:AC0001:AE0801:AG0001:B30801:B40001:B<0801:B=0001:CL0801:CM0001:E@08" +
        "01:EA0001:EB0801:EE0001:EG0801:EI0001:EN0801:F00001:F10801:F20001:G<0801:G>0001:GF08" +
        "01:GG0001:K:0=01:K<0001:O50801:O60001:O80801:O90001:O=0801:O>0001NHM0101NHN0801NHO01" +
        "01NI90401NI:0101NJ@0201O9N0=01O:@0201O>?0=01O>@0901O?@0201O?M0=01O@00801O@@0=01O@J00" +
        "01OA00801OA@0=01OB@0701OBA0=01OBB0701OBC0001OBD0=01OBE0701OBF0=01OBI1=01OBJ2=01OBK1=" +
        "01OBL2=01OBM1=01OBN2=01OBO0501OC00=01OC20401OC40=01OC70001OC80=01OC90501OC;0=01OC<00" +
        "01OC@0201OGO0901OH00001OH10=01OH30501OH60=01OH81=01OH92=01OH:0=01OH;0401OH<0701OH=04" +
        "01OH>0701OH@0301OHJ0701OHK0=01OI10001OIK1=01OIL0=01OIM2=01OIN0=01OJ10001OJK1=01OJL0=" +
        "01OJM2=01OJN0=01OJO1=01OK02=01OK10=01OK21=01OK32=01OK40=01OK60001OO00501OO20=01OO505" +
        "01OO70001OO80=01OO?0001OO@0901OOI0=01OON090200000020810=0208200020:00=020<=00020<@0=" +
        "020<M00020=00=020=100020?M08020?N00020G008020G103020GL00020KF08020KK0002200010228O0=" +
        "0229001022@108022@401022@508022@701022@<08022@@01022AH08022AK01022AO08022B001022G508" +
        "022G701022II0=022J0010238002023940802398020239@060239J02023:006023::01023;908023;>0=" +
        "023;?01023C006023CO01023E;08023E=01023F002023GL08023H001023I@02023J608023JA02023K@01" +
        "023L208023L6010240000024010802402000241H0802427000242B0=02436000243@080243A000243C08" +
        "0243E000243O0802442000245C080245G000245I080245K0002462080246300024800802483000249708" +
        "0249<000249=080249E00024;C08024;D00024<008024<200024=F08024=O00024>908024>=00024>?08" +
        "024>@00024A?08024AB00024AD08024AE00024AF08024AH00024AN08024AO00024B108024B200024FO08" +
        "024G000024G308024G;00024H008024H200024IK08024IM00024J008024J100024K608024K=00024K@08" +
        "024KE00024MK08024N100024N>08024N?00024N@08024NA00024NB08024NC00024O108024O3000251H08" +
        "025200002522080252500025260802527000252N080252O000255C080255I000255J080255K000255O08" +
        "025610002562080256400025=B08025=F00025=L08025=N00025=O08025>100025>L08025>N00025AC08" +
        "025AK00025AM08025AN00025AO08025B100025C00=025C=00025E;08025E<00025E=08025E>00025E@08" +
        "025EF00025EG08025EH00025HM08025HN00025HO08025I000025I208025I600025I708025I<000261?08" +
        "0261H000261I080261K000269K080269M000269N080269O00026:308026:400026>D08026>H00026>J08" +
        "026>L00026?008026?100026@108026@700026@908026@;00026AC08026AI00026AK08026AO00026B708" +
        "026B800026BA08026BG00026BI08026BL00026D:08026DG00026DH08026DJ000271@080271G000271H08" +
        "0271N000274B0802758000275:080275A000275B080275D000275E080275G000279A080279G000279J08" +
        "0279K000279L080279N000279O08027:600027:708027:800027<@08027<B00027<E08027<F00027<G08" +
        "027<H00027GC08027GE00027H008027H200027IF08027IK00027J008027J100027J208027J300027JJ08" +
        "027JK00027NE0=027NM05027O10=027OB0002=200802=210002=270802=2F0002H8N0802H9:0002H9=08" +
        "02H9@0002JG@0802JGE0002JI@0802JIG0002KJ?0802KJ@0002KL?0802KLC0002KO20=02KO30002KO408" +
        "02KO50003?4M0803?4O0003?500903?540003C000=03C6F0003C7@0303C7J0003C800=03CED0003CH008" +
        "03CI>0003CI@0803CJ70003D;70803D;:0003D;C0903D;K0803D<30003D<50803D<<0003D=:0803D=>00" +
        "03D?90=03D?;0003D@00=03DB20803DB50=03DB60003DH00=03DJG0003EF10=03EF20003EFK0=03EFL00" +
        "03EGK0=03EGL0003EHE0=03EHF0003EIE0=03EIF0003EJ?0=03EJ@0003EK?0=03EK@0003EL90=03EL:00" +
        "03EM90=03EM:0003EN30=03EN40003EN>0303F000003F@00803FAG0003FAK0803FC=0003FCE0803FCF00" +
        "03FD40803FD50003FDK0803FE00003FE10803FE@0003H000803H070003H080803H0I0003H0K0803H1200" +
        "03H130803H150003H160803H1;0003H4?0803H4@0003H9@0803H9G0003HE>0803HE?0003HG<0803HG@00" +
        "03HGO0503HH00003I7<0803I7@0003I?>0803I?@0003J000103J6@0803J6G0103J:40803J:;0103K3@02" +
        "03K600103K800203K:@0103K@00203KG@0=03KGB0203KH00103L000=03L1<0003L1@0=03L4D0003L500=" +
        "03L5?0003L5A0=03L600003L610=03L6@0003L6A0=03L7F0003L800303L8;0=03L8@0003L9?0=03L9@00" +
        "03L;:0=03L;@0003L==0=03L=>0003LC00=03LC60003LH00=03MFH0003MFL0=03MG=0003MG@0=03MGM00" +
        "03MH00=03MKG0003MKK0=03MNJ0003MO00=03MO<0003MO@0=03MOA0003N000=03N0<0003N0@0=03N2800" +
        "03N2@0=03N2J0003N300=03N480003N4@0=03N5>0003N5@0=03N5L0003N600=03N620003N800=03NBD00" +
        "03NC00=03NC>0003NC@0=03NCM0003ND00=03ND:0003ND?0=03NF70003NF>0=03NFM0003NFO0=03NG:00" +
        "03NG@0=03NGI0003NH00=03NLC0003NLD0=03NO@0303NOJ0003OON09040000005OON09060000007OON09" +
        "080000009OON090:000000;OON090<000000=OON090>000000?OON090@000000AOON090B000000COON09" +
        "0D000000EOON090F000000GOON090H000000IOON090J000000KOON090L080080L0?@090L400000MOON09" +
        "0N000000OOON09100000011OON09";
    // Each bracket and its pair (Bidi_Paired_Bracket).
    static readonly int[] BracketPairs = [
        0x0028, 0x0029, 0x0029, 0x0028, 0x005B, 0x005D, 0x005D, 0x005B, 0x007B, 0x007D, 0x007D, 0x007B,
        0x0F3A, 0x0F3B, 0x0F3B, 0x0F3A, 0x0F3C, 0x0F3D, 0x0F3D, 0x0F3C, 0x169B, 0x169C, 0x169C, 0x169B,
        0x2045, 0x2046, 0x2046, 0x2045, 0x207D, 0x207E, 0x207E, 0x207D, 0x208D, 0x208E, 0x208E, 0x208D,
        0x2308, 0x2309, 0x2309, 0x2308, 0x230A, 0x230B, 0x230B, 0x230A, 0x2329, 0x232A, 0x232A, 0x2329,
        0x2768, 0x2769, 0x2769, 0x2768, 0x276A, 0x276B, 0x276B, 0x276A, 0x276C, 0x276D, 0x276D, 0x276C,
        0x276E, 0x276F, 0x276F, 0x276E, 0x2770, 0x2771, 0x2771, 0x2770, 0x2772, 0x2773, 0x2773, 0x2772,
        0x2774, 0x2775, 0x2775, 0x2774, 0x27C5, 0x27C6, 0x27C6, 0x27C5, 0x27E6, 0x27E7, 0x27E7, 0x27E6,
        0x27E8, 0x27E9, 0x27E9, 0x27E8, 0x27EA, 0x27EB, 0x27EB, 0x27EA, 0x27EC, 0x27ED, 0x27ED, 0x27EC,
        0x27EE, 0x27EF, 0x27EF, 0x27EE, 0x2983, 0x2984, 0x2984, 0x2983, 0x2985, 0x2986, 0x2986, 0x2985,
        0x2987, 0x2988, 0x2988, 0x2987, 0x2989, 0x298A, 0x298A, 0x2989, 0x298B, 0x298C, 0x298C, 0x298B,
        0x298D, 0x2990, 0x298E, 0x298F, 0x298F, 0x298E, 0x2990, 0x298D, 0x2991, 0x2992, 0x2992, 0x2991,
        0x2993, 0x2994, 0x2994, 0x2993, 0x2995, 0x2996, 0x2996, 0x2995, 0x2997, 0x2998, 0x2998, 0x2997,
        0x29D8, 0x29D9, 0x29D9, 0x29D8, 0x29DA, 0x29DB, 0x29DB, 0x29DA, 0x29FC, 0x29FD, 0x29FD, 0x29FC,
        0x2E22, 0x2E23, 0x2E23, 0x2E22, 0x2E24, 0x2E25, 0x2E25, 0x2E24, 0x2E26, 0x2E27, 0x2E27, 0x2E26,
        0x2E28, 0x2E29, 0x2E29, 0x2E28, 0x2E55, 0x2E56, 0x2E56, 0x2E55, 0x2E57, 0x2E58, 0x2E58, 0x2E57,
        0x2E59, 0x2E5A, 0x2E5A, 0x2E59, 0x2E5B, 0x2E5C, 0x2E5C, 0x2E5B, 0x3008, 0x3009, 0x3009, 0x3008,
        0x300A, 0x300B, 0x300B, 0x300A, 0x300C, 0x300D, 0x300D, 0x300C, 0x300E, 0x300F, 0x300F, 0x300E,
        0x3010, 0x3011, 0x3011, 0x3010, 0x3014, 0x3015, 0x3015, 0x3014, 0x3016, 0x3017, 0x3017, 0x3016,
        0x3018, 0x3019, 0x3019, 0x3018, 0x301A, 0x301B, 0x301B, 0x301A, 0xFE59, 0xFE5A, 0xFE5A, 0xFE59,
        0xFE5B, 0xFE5C, 0xFE5C, 0xFE5B, 0xFE5D, 0xFE5E, 0xFE5E, 0xFE5D, 0xFF08, 0xFF09, 0xFF09, 0xFF08,
        0xFF3B, 0xFF3D, 0xFF3D, 0xFF3B, 0xFF5B, 0xFF5D, 0xFF5D, 0xFF5B, 0xFF5F, 0xFF60, 0xFF60, 0xFF5F,
        0xFF62, 0xFF63, 0xFF63, 0xFF62,
    ];
    // The brackets canonically equivalent to another, and that other.
    static readonly int[] CanonicalBrackets = [0x2329, 0x3008, 0x232A, 0x3009];
    // The end of what tools/unicode-tables.py writes.
    }
}
