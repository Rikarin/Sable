using System.Text;

namespace Sable.Syntax;

/// <summary>
///     The Unicode properties an identifier is read with (spec/lexical.md §3):
///     XID_Start, XID_Continue and NFC. The compiler runs with invariant
///     globalization, where <see cref="string.Normalize()" /> does nothing, so
///     the data is its own (UnicodeTables.g.cs, from tools/unicode-tables.py).
/// </summary>
static partial class UnicodeTables {
    /// <summary>Whether <paramref name="scalar" /> is XID_Start.</summary>
    internal static bool IsXidStart(int scalar) => InRanges(XidStart, scalar);

    /// <summary>Whether <paramref name="scalar" /> is XID_Continue.</summary>
    internal static bool IsXidContinue(int scalar) => InRanges(XidContinue, scalar);

    /// <summary>
    ///     <paramref name="text" /> in Normalization Form C, the same instance
    ///     when it already is.
    /// </summary>
    internal static string ToNfc(string text) {
        if (IsTriviallyNfc(text)) {
            return text;
        }

        var scalars = new List<int>(text.Length);
        foreach (var rune in text.EnumerateRunes()) {
            Decompose(rune.Value, scalars);
        }

        ReorderMarks(scalars);
        Compose(scalars);

        var builder = new StringBuilder(text.Length);
        foreach (var scalar in scalars) {
            builder.Append(new Rune(scalar).ToString());
        }

        var result = builder.ToString();
        return result == text ? text : result;
    }

    // Below U+0300 nothing decomposes or combines, so such text is NFC.
    static bool IsTriviallyNfc(string text) {
        foreach (var c in text) {
            if (c >= 0x300) {
                return false;
            }
        }

        return true;
    }

    static bool InRanges(ReadOnlySpan<int> ranges, int scalar) {
        // The ranges are [first, last] pairs: the scalar is in one when the
        // last range starting at or below it ends at or above it.
        int low = 0, high = ranges.Length / 2 - 1;
        while (low <= high) {
            var middle = (low + high) >>> 1;
            if (ranges[middle * 2] <= scalar) {
                low = middle + 1;
            } else {
                high = middle - 1;
            }
        }

        return high >= 0 && scalar <= ranges[high * 2 + 1];
    }

    internal static int CombiningClass(int scalar) {
        var classes = CombiningClasses;
        int low = 0, high = classes.Length / 3 - 1;
        while (low <= high) {
            var middle = (low + high) >>> 1;
            if (classes[middle * 3] <= scalar) {
                low = middle + 1;
            } else {
                high = middle - 1;
            }
        }

        return high >= 0 && scalar <= classes[high * 3 + 1] ? classes[high * 3 + 2] : 0;
    }

    const int HangulBase = 0xAC00;
    const int HangulLeadBase = 0x1100;
    const int HangulVowelBase = 0x1161;
    const int HangulTrailBase = 0x11A7;
    const int HangulVowels = 21;
    const int HangulTrails = 28;
    const int HangulSyllables = 11172;

    static void Decompose(int scalar, List<int> into) {
        var syllable = scalar - HangulBase;
        if ((uint)syllable < HangulSyllables) {
            into.Add(HangulLeadBase + syllable / (HangulVowels * HangulTrails));
            into.Add(HangulVowelBase + syllable % (HangulVowels * HangulTrails) / HangulTrails);
            if (syllable % HangulTrails != 0) {
                into.Add(HangulTrailBase + syllable % HangulTrails);
            }

            return;
        }

        var index = DecompositionKeys.BinarySearch(scalar);
        if (index < 0) {
            into.Add(scalar);
            return;
        }

        foreach (var part in DecompositionPool[DecompositionStarts[index]..DecompositionStarts[index + 1]]) {
            into.Add(part);
        }
    }

    // The canonical ordering algorithm: a stable sort of each run of marks by
    // combining class.
    static void ReorderMarks(List<int> scalars) {
        for (var i = 1; i < scalars.Count; i++) {
            var scalar = scalars[i];
            var ccc = CombiningClass(scalar);
            if (ccc == 0) {
                continue;
            }

            var j = i;
            while (j > 0 && CombiningClass(scalars[j - 1]) > ccc) {
                scalars[j] = scalars[j - 1];
                j--;
            }

            scalars[j] = scalar;
        }
    }

    // The canonical composition algorithm (Unicode §3.11, D117).
    static void Compose(List<int> scalars) {
        var kept = 0;
        var starter = -1;
        foreach (var scalar in scalars.ToArray()) {
            var ccc = CombiningClass(scalar);
            if (starter >= 0) {
                var last = kept - 1 == starter ? -1 : CombiningClass(scalars[kept - 1]);
                if ((last == -1 || last != 0 && last < ccc) && Composite(scalars[starter], scalar) is { } composite) {
                    scalars[starter] = composite;
                    continue;
                }
            }

            if (ccc == 0) {
                starter = kept;
            }

            scalars[kept++] = scalar;
        }

        scalars.RemoveRange(kept, scalars.Count - kept);
    }

    static int? Composite(int first, int second) {
        var lead = first - HangulLeadBase;
        var vowel = second - HangulVowelBase;
        if ((uint)lead < 19 && (uint)vowel < HangulVowels) {
            return HangulBase + (lead * HangulVowels + vowel) * HangulTrails;
        }

        var syllable = first - HangulBase;
        var trail = second - HangulTrailBase;
        if ((uint)syllable < HangulSyllables && syllable % HangulTrails == 0 && trail is > 0 and < HangulTrails) {
            return first + trail;
        }

        var index = CompositionPairs.BinarySearch((long)first << 21 | (uint)second);
        return index >= 0 ? Composites[index] : null;
    }
}
