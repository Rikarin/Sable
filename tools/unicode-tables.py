#!/usr/bin/env python3
"""Writes lib/Sable.Core/UnicodeTables.sb from the Unicode Character Database.

    python3 -I tools/unicode-tables.py [ucd-directory]

The directory (default tools/unicode/) holds the UCD files of the version
named below, fetched by hand once, never at build time:

    UnicodeData.txt  CaseFolding.txt  SpecialCasing.txt  PropList.txt
    DerivedCoreProperties.txt  DerivedNormalizationProps.txt
    LineBreak.txt  EastAsianWidth.txt
    GraphemeBreakProperty.txt  WordBreakProperty.txt
    SentenceBreakProperty.txt  (from auxiliary/)
    emoji-data.txt  (from emoji/)
    DerivedBidiClass.txt  DerivedNumericValues.txt  (from extracted/)
    BidiBrackets.txt  BidiMirroring.txt  ArabicShaping.txt
    Scripts.txt  ScriptExtensions.txt  PropertyValueAliases.txt
    VerticalOrientation.txt

from https://www.unicode.org/Public/<version>/ucd/. They are not committed
(.gitignore); the tables made from them are. The UCD's conformance tests
(NormalizationTest.txt, and GraphemeBreakTest.txt, WordBreakTest.txt,
SentenceBreakTest.txt and LineBreakTest.txt from auxiliary/) are committed
in tests/lib/Sable.Text/ucd/, where Sable.Text's tests read them. To move to
a new Unicode version: fetch that version's files into tools/unicode/, set
tools/ucd.py's VERSION, run this, copy the five tests over, make the bidi
subset again (tools/conformance/text/run.py <data> --subset), and run the
Char, String and Sable.Text tests (tests/lib/Sable.Core/, tests/lib/Sable.Text/).

It writes four files: lib/Sable.Core/UnicodeTables.sb, the properties of a
scalar Char answers, lib/Sable.Text/UnicodeTextTables.sb, what text
segmentation, normalization, the bidirectional algorithm, scripts and
vertical orientation need (described after the first's),
lib/Sable.Text/Script.sb, the Script enum (a case for each value of
PropertyValueAliases.txt's sc), and lib/Sable.Drawing/ArabicFallbackTables.sb,
the Arabic presentation forms OpenTypeShaper falls back on (described last).
The bidirectional algorithm's conformance tests
(BidiTest.txt, BidiCharacterTest.txt) are too big to commit:
tools/conformance/text/run.py runs them, and a subset of them is committed.

Why the tables are strings. A Sable array literal is built at run time, an
append per element, and thousands of them would add seconds to every build
that reads one (#265, which would let these become constant arrays). A
string literal is one immortal object in read-only memory,
made by nothing at run time, so each table is the text of a string literal
that the lookups in Char.sb read a byte at a time ('String.utf8'). Every
number is written in base 32, five bits a character, with the digits '0' (0)
to 'O' (31): characters that need no escape in a literal and are never a
line's indentation. A table is a run of fixed-width records, RECORDS_PER_LINE
to a line, the lines joined by '\n' in a multi-line literal, so record r
starts at byte r * width + r / RECORDS_PER_LINE.

The tables:

- generalCategoryTable: the general category of every scalar, as runs. A
  record is the first code point of a run (5 digits) and the category (1
  digit, its place in tools/ucd.py's CATEGORIES); a run lasts until the next one starts.
- <property>Table (White_Space, Alphabetic, Uppercase, Lowercase,
  Case_Ignorable, Default_Ignorable_Code_Point, XID_Start, XID_Continue):
  where the property turns on and off, alternately, from off below
  the first. A record is a code point (5 digits); a scalar has the property when the number of records at or below it is odd.
- upperCase, lowerCase, foldingCase: the simple (one scalar to one) case
  mappings and case folding (C + S), staged (below): what is added to the
  code point modulo 2^16, a mapping never leaving its plane, plus 2^16 when
  the scalar is also in the special table beside it. <name>Pairs is the same
  for the scalars of two bytes of UTF-8, U+0080 to U+07FF, as the bits of the
  first byte and of the second that the mapping changes, a digit of base 64
  each; 32 and 0 for one that is special, whose mapping is not two bytes, or
  (in lowerCase) that is a capital sigma, which may be a final one.
- upperSpecialTable, lowerSpecialTable: the unconditional mappings to more
  than one scalar from SpecialCasing.txt ('ß' to "SS"). A record is the
  code point (5) and three code points of the mapping (5 each), 0 for none.
  The language-specific and context-specific ones are left out; Final_Sigma,
  the one context every language has, is String.lowercased()'s.
- titleSpecialTable: the full title-case mapping of every scalar whose
  title case is not its upper case (SpecialCasing.txt's unconditional
  mappings, else UnicodeData.txt's Simple_Titlecase_Mapping): 'ǆ' to 'ǅ',
  'ß' to "Ss", Georgian's letters to themselves. Records as the two above;
  Char.titlecased() falls back on the upper case for any other.
- fullFoldingTable: the case foldings to more than one scalar (status F of
  CaseFolding.txt, 'ß' to "ss"), as the two above: String.caseFolded()'s.
- numericTable: Numeric_Value (DerivedNumericValues.txt), as runs of scalars
  whose numbers are alike or count up. A record is the first code point of a
  run (5), how many it has (2), and the number of the first as a numerator
  plus one (2), a power of ten (1) and a denominator (2), then what each
  scalar adds to the numerator of the one before it (1, 0 or 1). A decimal
  digit's value is its place in its run of category Nd, modulo ten (the
  script checks), so has no table.

The text tables (Sable.Text):

- graphemeBreak (Grapheme_Cluster_Break, plus 16 for Extended_Pictographic,
  plus 32 times Indic_Conjunct_Break), wordBreak (Word_Break, plus 32 for
  Extended_Pictographic), sentenceBreak (Sentence_Break) and lineBreak
  (Line_Break as rule LB1 resolves it, QU split by its general category, plus
  64 for East_Asian_Width F, W or H, plus 128 for an Extended_Pictographic
  code point not yet assigned), staged. Each value's number is a constant
  written beside them.
- emoji, staged: 1 for Emoji, plus 2 for Emoji_Presentation, plus 4 for
  Emoji_Modifier_Base (emoji-data.txt).
- lineBreakProperty, staged: Line_Break as LineBreak.txt has it, before
  LB1 (its place in LINE_BREAK_PROPERTY, LineBreakClass's order), plus 64
  times East_Asian_Width (its place in EAST_ASIAN_WIDTH, EastAsianWidth's
  order): what Char.lineBreakClass and Char.eastAsianWidth answer, and what
  a tailored LineBreakIterator asks of a scalar.
- normalization, staged: Canonical_Combining_Class in the low 8 bits; then,
  for a code point with a full canonical decomposition (applied until nothing
  more decomposes; Hangul syllables are computed, not listed), where its
  scalars start in decompositionPool (13 bits) and how many there are (3);
  then a bit (24) for one that NFC changes, and a bit (25) for one that may
  compose with, or be reordered before, what comes before it, and so does
  not begin a piece of text that normalizes alone.
- compatibility, staged: the same for the code points whose compatibility
  decomposition is not their canonical one: where its scalars start (14
  bits), how many (5), and the bit (19) as normalization's 25.
- bidiClass, staged: Bidi_Class (DerivedBidiClass.txt, whose @missing lines
  give the classes of unassigned code points), plus 32 for an opening
  bracket and 64 for a closing one (Bidi_Paired_Bracket_Type, of
  BidiBrackets.txt). Each class's number is a constant (a U8) written beside it.
  bidiClassLow is the same below U+0900, a byte each, plus 48. Every
  paragraph separator (class B) is below U+0020, from U+0080 to U+00BF or
  from U+2000 to U+2FFF (the script checks), so is found from its first
  byte of UTF-8.
- bidiMirror, staged: Bidi_Mirroring_Glyph (BidiMirroring.txt), as what is
  added to the code point, plus 4096; 0 for none. A bracket's
  Bidi_Paired_Bracket is always its mirroring glyph (the script checks), so
  it is not kept apart.
- writtenAsIs, staged by fours: for a code point divided by four, a bit for
  each of the four, the lowest first, that TextEncoder may write as it is:
  every one but a control, a format character, a separator of lines or
  paragraphs, a surrogate, private use and one unassigned.
- joiningType, staged: Joining_Type (ArabicShaping.txt), its place in
  JOINING_TYPE: U (0, every code point not listed), C, D, L, R, T. A code
  point the file does not list is T if its general category is Mn, Me or
  Cf, as DerivedJoiningType.txt has it, and U otherwise.
- verticalOrientation, staged: Vertical_Orientation (VerticalOrientation.txt,
  UAX #50), its place in VERTICAL_ORIENTATION: U (0), R (1, every code point
  not listed, as its @missing line says), Tu, Tr.
- script, staged: Script (Scripts.txt; Unknown where it gives none), as
  Script's raw value: Unknown (0), Common (1), Inherited (2), then the
  others in the order of their ISO 15924 codes. scriptAbbreviations is
  those codes, four letters each, in the same order.
- scriptExtensions, staged: 0 where Script_Extensions (ScriptExtensions.txt)
  is the scalar's Script alone, else 1 + where its set starts in
  scriptExtensionSets: how many scripts (1 digit), then each (2 digits), the
  scalar's own Script first where it is one of them.
- compositionFirst, staged: for the first scalar of primary composites, where
  its pairs start in compositionPairs (10 bits) and how many there are. A
  pair is the second scalar and the composite, 3 digits of base 64 each, in
  the order of the second; Full_Composition_Exclusion is left out.

A staged table, <name>Index and <name>Blocks, is a value for every code point
in two stages. Its digits are of base 64, '0' (0) to 'o' (63), the lowest
first, so that a value is one load, a mask and shifts. The code point without
its low <name>Shift bits indexes <name>Index, two digits, sixty-four to a
line, which names a block of <name>Blocks, a line of its own; the value is
the block's record for those bits. Blocks alike are kept once, code points
past the last block that is not all zero have none (<name>Limit), and the
blocks end in a line of padding, so that eight bytes can always be read.

The Arabic fallback tables (Sable.Drawing), from UnicodeData.txt's
decompositions tagged <initial>, <medial>, <final> and <isolated>, as
HarfBuzz's gen-arabic-table.py makes its own:

- arabicFormsTable: for each letter from arabicFormsFirst (U+0621) to
  U+06D3, its four presentation forms (4 digits each, 0 for none).
- arabicLigatureTable: the ligatures of the presentation forms HarfBuzz's
  fallback makes (ARABIC_LIGATURES): a kind (0 three letters, 1 two, 2 two
  marks), three components (the third 0 for two) and the ligature, sorted
  by kind and first component.

The bidirectional algorithm's benchmark has a port in C#
(benchmarks/library/text-bidi/text-bidi.cs), as .NET has none a program can
call; its tables are written into it, between the comments that say so, so
that it is of the same Unicode version. So are the line-break benchmark's
port's (benchmarks/library/text-linebreaks/text-linebreaks.cs).

The compiler reads identifiers (spec/lexical.md section 3) with
Char.isXidStart and isXidContinue (xidStartTable and xidContinueTable above)
and NFC from Sable.Text.
"""

import argparse
import fractions
import functools
import os
import pathlib
import struct
import sys

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import tables  # noqa: E402
import ucd  # noqa: E402
from tables import digits, digits64, lines_literal, staged_table, write  # noqa: E402

ROOT = HERE.parent
RECORDS_PER_LINE = 12
TEXT_OUTPUT = ROOT / "lib/Sable.Text/UnicodeTextTables.sb"
OUTPUT = ROOT / "lib/Sable.Core/UnicodeTables.sb"
ARABIC_OUTPUT = ROOT / "lib/Sable.Drawing/ArabicFallbackTables.sb"

# A table of this file's lines.
table = functools.partial(tables.table, per_line=RECORDS_PER_LINE)


def simple_mappings(directory):
    upper, lower = {}, {}
    for fields in ucd.data_lines(os.path.join(directory, "UnicodeData.txt")):
        code = int(fields[0], 16)
        if fields[12]:
            upper[code] = int(fields[12], 16)
        if fields[13]:
            lower[code] = int(fields[13], 16)
    return upper, lower


def folding(directory):
    fold = {}
    for fields in ucd.data_lines(os.path.join(directory, "CaseFolding.txt")):
        if fields[1] in ("C", "S"):
            fold[int(fields[0], 16)] = int(fields[2], 16)
    return fold


def title_differences(directory):
    """The full title-case mapping of each scalar whose title case is not its upper case."""
    title_special, upper_special = {}, {}
    for fields in ucd.data_lines(os.path.join(directory, "SpecialCasing.txt")):
        if len(fields) > 4 and fields[4]:
            continue
        code = int(fields[0], 16)
        title_special[code] = [int(c, 16) for c in fields[2].split()]
        upper_special[code] = [int(c, 16) for c in fields[3].split()]
    differences = {}
    for fields in ucd.data_lines(os.path.join(directory, "UnicodeData.txt")):
        code = int(fields[0], 16)
        upper = upper_special.get(code) or ([int(fields[12], 16)] if fields[12] else [code])
        title = title_special.get(code) or ([int(fields[14], 16)] if fields[14] else [code])
        if title != upper:
            differences[code] = title
    return differences


def special_casing(directory):
    upper, lower = {}, {}
    for fields in ucd.data_lines(os.path.join(directory, "SpecialCasing.txt")):
        # A fifth field is a condition: a language or a context.
        if len(fields) > 4 and fields[4]:
            continue
        code = int(fields[0], 16)
        lowered = [int(c, 16) for c in fields[1].split()]
        uppered = [int(c, 16) for c in fields[3].split()]
        if lowered != [code] and len(lowered) > 1:
            lower[code] = lowered
        if uppered != [code] and len(uppered) > 1:
            upper[code] = uppered
    return upper, lower


def property_set(directory, file, name):
    members = set()
    for fields in ucd.data_lines(os.path.join(directory, file)):
        if fields[1] == name:
            low, high = ucd.code_range(fields[0])
            members.update(range(low, high + 1))
    return members


def toggles(members):
    points = []
    inside = False
    for c in range(0x110000 + 1):
        now = c in members
        if now != inside:
            points.append(c)
            inside = now
    return points


def category_runs(category):
    runs = []
    for c in range(0x110000):
        if not runs or runs[-1][1] != category[c]:
            runs.append((c, category[c]))
    return runs


def numeric_values(directory):
    """The Numeric_Value of each scalar that has one."""
    values = {}
    for fields in ucd.data_lines(os.path.join(directory, "DerivedNumericValues.txt")):
        low, high = ucd.code_range(fields[0])
        for c in range(low, high + 1):
            values[c] = fractions.Fraction(fields[3])
    return values


def numeric_digest(values):
    """The FNV-1a hash, a word at a time, of each code point that has a number
    and the bits of the number's F64, in order: what CharTests.sb holds
    Char.numericValue to over every scalar."""
    digest = 0xCBF29CE484222325
    for c in sorted(values):
        for word in (c, struct.unpack("<Q", struct.pack("<d", float(values[c])))[0]):
            digest = (digest ^ word) * 0x100000001B3 & 0xFFFFFFFFFFFFFFFF
    return digest


def numeric_table(values, category):
    """The table of the numbers of 'values', by code point."""
    start = None
    for c in range(0x110000):
        start = (c if start is None else start) if category[c] == "Nd" else None
        assert start is None or values[c] == (c - start) % 10, hex(c)

    def parts(number):
        power = 0
        while number.denominator == 1 and number != 0 and number % 10 == 0:
            number, power = number / 10, power + 1
        return number.numerator, power, number.denominator

    # Each run: the first code point, how many, the numerator, the power of
    # ten, the denominator and the step. A number is tried as itself and with
    # each lower power of ten, so that 9, 10, 11 are one run.
    runs, codes, i = [], sorted(values), 0
    while i < len(codes):
        best = None
        numerator, power, denominator = parts(values[codes[i]])
        for lower in range(power + 1):
            first, exponent = numerator * 10 ** lower, power - lower
            if first > 1000:
                break
            for step in (0, 1):
                n = 1
                while (n < 1000 and i + n < len(codes) and codes[i + n] == codes[i] + n
                       and values[codes[i + n]] == fractions.Fraction((first + step * n) * 10 ** exponent, denominator)):
                    n += 1
                if best is None or n > best[1]:
                    best = codes[i], n, first, exponent, denominator, step
        runs.append(best)
        i += best[1]
    return table(
        "numericTable",
        [digits(c, 5) + digits(n, 2) + digits(first + 1, 2) + digits(exponent, 1) + digits(denominator, 2) + digits(step, 1)
         for c, n, first, exponent, denominator, step in runs],
        13, "Numeric_Value (DerivedNumericValues.txt): runs of (first code point, how many, numerator + 1, "
            "power of ten, denominator, step).")


def emoji_table(directory):
    sets = [property_set(directory, "emoji-data.txt", name)
            for name in ("Emoji", "Emoji_Presentation", "Emoji_Modifier_Base")]
    return staged_table("emoji", [sum(1 << i for i, members in enumerate(sets) if c in members) for c in range(0x110000)],
                        "Emoji, + 2 for Emoji_Presentation, + 4 for Emoji_Modifier_Base (emoji-data.txt).")


def case_table(name, mapping, special, what):
    values = [0] * 0x110000
    for code, mapped in mapping.items():
        assert code >> 16 == mapped >> 16, code
        values[code] = (mapped - code) & 0xFFFF
    for code in special:
        values[code] |= 0x10000
    pairs = []
    for code in range(0x80, 0x800):
        mapped = mapping.get(code, code)
        if code in special or not 0x80 <= mapped < 0x800 or name == "lowerCase" and code == 0x3A3:
            pairs.append(digits64(0x20, 1) + "0")
        else:
            pairs.append(digits64((code ^ mapped) >> 6, 1) + digits64((code ^ mapped) & 63, 1))
    # One shape for the three, so that one loop reads whichever it is given.
    # A blank line between the two, where sable fmt puts one.
    return staged_table(name, values, f"{what}: what is added, modulo 2^16, + 2^16 for a special one.", shifts=(6,)) + (
        "\n// The same for U+0080 to U+07FF, as the bits of the two bytes that change.\n"
        f"const {name}Pairs = {lines_literal([''.join(pairs) + '0' * 8])}\n"
    )


# ---- Sable.Text's tables --------------------------------------------------

GRAPHEME_BREAK = ["Other", "CR", "LF", "Control", "Extend", "ZWJ", "Regional_Indicator", "Prepend",
                  "SpacingMark", "L", "V", "T", "LV", "LVT"]
INCB = ["None", "Linker", "Consonant", "Extend"]
WORD_BREAK = ["Other", "CR", "LF", "Newline", "Extend", "ZWJ", "Regional_Indicator", "Format", "Katakana",
              "Hebrew_Letter", "ALetter", "Single_Quote", "Double_Quote", "MidNumLet", "MidLetter", "MidNum",
              "Numeric", "ExtendNumLet", "WSegSpace"]
SENTENCE_BREAK = ["Other", "CR", "LF", "Extend", "Sep", "Format", "Sp", "Lower", "Upper", "OLetter",
                  "Numeric", "ATerm", "SContinue", "STerm", "Close"]
# Line_Break after LB1: AI, SG and XX are AL, SA is CM or AL, CJ is NS. QU
# is split by general category, as LB15a, LB15b and LB19a ask.
# Bidi_Class, in Idna.sb's order (tools/idna-tables.py), with the names
# DerivedBidiClass.txt's @missing lines use.
BIDI_CLASS = ["L", "R", "AL", "EN", "ES", "ET", "AN", "CS", "NSM", "BN", "B", "S", "WS", "ON",
              "LRE", "LRO", "RLE", "RLO", "PDF", "LRI", "RLI", "FSI", "PDI"]
BIDI_CLASS_NAMES = ["Left_To_Right", "Right_To_Left", "Arabic_Letter", "European_Number",
                    "European_Separator", "European_Terminator", "Arabic_Number", "Common_Separator",
                    "Nonspacing_Mark", "Boundary_Neutral", "Paragraph_Separator", "Segment_Separator",
                    "White_Space", "Other_Neutral", "Left_To_Right_Embedding", "Left_To_Right_Override",
                    "Right_To_Left_Embedding", "Right_To_Left_Override", "Pop_Directional_Format",
                    "Left_To_Right_Isolate", "Right_To_Left_Isolate", "First_Strong_Isolate",
                    "Pop_Directional_Isolate"]
LINE_BREAK = ["AL", "BK", "CR", "LF", "NL", "CM", "ZWJ", "WJ", "ZW", "GL", "SP", "B2", "BA", "BB", "HY",
              "CB", "CL", "CP", "EX", "IN", "NS", "OP", "QU", "QU_Pi", "QU_Pf", "IS", "NU", "PO", "PR",
              "SY", "EB", "EM", "H2", "H3", "HL", "ID", "JL", "JV", "JT", "RI", "AK", "AP", "AS", "VF",
              "VI"]
# Line_Break, as LineBreak.txt names it, in the order of Sable.Text's
# LineBreakClass; and East_Asian_Width, in the order of its EastAsianWidth.
LINE_BREAK_PROPERTY = ["AI", "AK", "AL", "AP", "AS", "B2", "BA", "BB", "BK", "CB", "CJ", "CL", "CM", "CP",
                       "CR", "EB", "EM", "EX", "GL", "H2", "H3", "HL", "HY", "ID", "IN", "IS", "JL", "JT",
                       "JV", "LF", "NL", "NS", "NU", "OP", "PO", "PR", "QU", "RI", "SA", "SG", "SP", "SY",
                       "VF", "VI", "WJ", "XX", "ZW", "ZWJ"]
EAST_ASIAN_WIDTH = ["A", "F", "H", "N", "Na", "W"]


def ranged(directory, file, default, field=1, where=None):
    """A value for every code point from a UCD file of ranges, 'default' where none is given."""
    values = [default] * 0x110000
    for fields in ucd.data_lines(os.path.join(directory, file)):
        if where is not None and fields[1] != where:
            continue
        low, high = ucd.code_range(fields[0])
        for c in range(low, high + 1):
            values[c] = fields[field]
    return values


def named(prefix, names, type=None):
    typed = f": {type}" if type else ""
    return "".join(f"const {prefix}{n.replace('_', '')}{typed} = {i}\n" for i, n in enumerate(names))


def unicode_data(directory):
    rows = {}
    for fields in ucd.data_lines(os.path.join(directory, "UnicodeData.txt")):
        rows[int(fields[0], 16)] = fields
    return rows


def decompositions(rows, exclusions):
    canonical, compatible = {}, {}
    for code, fields in rows.items():
        mapping = fields[5]
        if not mapping:
            continue
        if mapping.startswith("<"):
            compatible[code] = [int(c, 16) for c in mapping.split(">", 1)[1].split()]
        else:
            canonical[code] = [int(c, 16) for c in mapping.split()]

    def full(code, compat, seen=()):
        mapping = canonical.get(code) or (compatible.get(code) if compat else None)
        if mapping is None:
            return [code]
        return [s for c in mapping for s in full(c, compat)]

    full_canonical = {c: full(c, False) for c in canonical}
    full_compatible = {c: full(c, True) for c in set(canonical) | set(compatible)}
    compositions = sorted(
        (m[0], m[1], c) for c, m in canonical.items() if len(m) == 2 and c not in exclusions
    )
    return full_canonical, full_compatible, compositions


HANGUL_VOWELS = range(0x1161, 0x1176)
HANGUL_TRAILING = range(0x11A8, 0x11C3)


def recomposed(scalars, combining, pairs):
    """Canonical composition of ordered scalars (Unicode 3.11, D117)."""
    kept, starter = [], -1
    for scalar in scalars:
        if starter >= 0:
            last = -1 if len(kept) - 1 == starter else combining[kept[-1]]
            if last == -1 or last != 0 and last < combining[scalar]:
                composite = pairs.get((kept[starter], scalar))
                if composite is not None:
                    kept[starter] = composite
                    continue
        if combining[scalar] == 0:
            starter = len(kept)
        kept.append(scalar)
    return kept


def normalization_tables(combining, canonical, compatible, compositions):
    pairs = {(a, b): c for a, b, c in compositions}
    seconds = {b for _, b, _ in compositions} | set(HANGUL_VOWELS) | set(HANGUL_TRAILING)
    joins = lambda c: combining[c] != 0 or c in seconds
    pool, values = [], list(combining)
    for code, scalars in canonical.items():
        values[code] |= len(pool) << 8 | len(scalars) << 21
        assert len(pool) < 1 << 13 and len(scalars) < 8
        pool.extend(scalars)
        if recomposed(scalars, combining, pairs) != [code]:
            values[code] |= 1 << 24
    for code in range(0x110000):
        if joins(code) or code in canonical and joins(canonical[code][0]):
            values[code] |= 1 << 25
    compat = [0] * 0x110000
    for code, scalars in compatible.items():
        if scalars != canonical.get(code):
            assert len(pool) < 1 << 14 and len(scalars) < 32
            compat[code] = len(pool) | len(scalars) << 14 | int(joins(scalars[0])) << 19
            pool.extend(scalars)
    firsts, records = [0] * 0x110000, []
    for a, b, c in compositions:
        if firsts[a] == 0:
            firsts[a] = len(records)
        firsts[a] += 1 << 10
        records.append(digits64(b, 3) + digits64(c, 3))
    assert len(records) < 1 << 10
    per_line = 16
    lines = lambda rs: ["".join(rs[i:i + per_line]) for i in range(0, len(rs), per_line)] + ["0" * 8]
    return [
        staged_table("normalization", values,
                     "Canonical_Combining_Class and full canonical decompositions, as the script describes."),
        staged_table("compatibility", compat,
                     "Full compatibility decompositions where they are not the canonical ones, as the script describes."),
        f"// The scalars decompositions point into, {per_line} to a line, 3 digits of base 64 each.\n"
        f"const decompositionPool = {lines_literal(lines([digits64(s, 3) for s in pool]))}\n",
        staged_table("compositionFirst", firsts, "Where a first scalar's composites are, + 2^10 times how many."),
        f"// Primary composites: (second, composite), {per_line} to a line.\n"
        f"const compositionPairs = {lines_literal(lines(records))}\n",
    ]


def bidi_values(directory):
    """Bidi_Class with Bidi_Paired_Bracket_Type, Bidi_Mirroring_Glyph, and the brackets with their pairs."""
    classes = [0] * 0x110000
    # The @missing lines first, in order (each narrower than the one before),
    # then the classes the file gives.
    for line in ucd.read(os.path.join(directory, "DerivedBidiClass.txt")).split("\n"):
        if line.startswith("# @missing:"):
            field, name = (part.strip() for part in line[len("# @missing:"):].split(";"))
            low, high = ucd.code_range(field)
            classes[low:high + 1] = [BIDI_CLASS_NAMES.index(name)] * (high - low + 1)
    for fields in ucd.data_lines(os.path.join(directory, "DerivedBidiClass.txt")):
        low, high = ucd.code_range(fields[0])
        classes[low:high + 1] = [BIDI_CLASS.index(fields[1])] * (high - low + 1)
    mirrors = [0] * 0x110000
    for fields in ucd.data_lines(os.path.join(directory, "BidiMirroring.txt")):
        code, glyph = int(fields[0], 16), int(fields[1], 16)
        assert abs(glyph - code) < 4096, code
        mirrors[code] = glyph - code + 4096
    brackets = []
    for fields in ucd.data_lines(os.path.join(directory, "BidiBrackets.txt")):
        code, pair, kind = int(fields[0], 16), int(fields[1], 16), fields[2]
        assert mirrors[code] == pair - code + 4096, f"U+{code:04X}'s pair is not its mirroring glyph"
        assert classes[code] == BIDI_CLASS.index("ON"), code
        classes[code] += 32 if kind == "o" else 64
        brackets.append((code, pair))
    # bidiClassLow's bytes are ASCII, none a backslash.
    assert all(48 + v < 127 and 48 + v != 92 for v in classes[:BIDI_LOW])
    # String.bidiParagraphs looks for paragraph separators among these alone.
    assert all(c < 0x20 or 0x80 <= c < 0xC0 or 0x2000 <= c < 0x3000
               for c in range(0x110000) if classes[c] == BIDI_CLASS.index("B"))
    return classes, mirrors, brackets


# Joining_Type's values, in the order Sable.Text's JoiningType has them.
JOINING_TYPE = ["U", "C", "D", "L", "R", "T"]

# Vertical_Orientation's values, in the order Sable.Text's
# VerticalOrientation has them.
VERTICAL_ORIENTATION = ["U", "R", "Tu", "Tr"]


def written_as_is_table(category):
    """Which code points an encoder may write as they are, four to a value."""
    unsafe = ("Cc", "Cf", "Zl", "Zp", "Cs", "Co", "Cn")
    fours = [sum(1 << i for i in range(4) if category[c + i] not in unsafe) for c in range(0, 0x110000, 4)]
    return staged_table("writtenAsIs", fours,
                        "What TextEncoder may write as it is: four code points a value, a bit each "
                        "(not Cc, Cf, Zl, Zp, Cs, Co or Cn).")


def joining_values(directory, category):
    """Joining_Type of every code point: ArabicShaping.txt's, else T for Mn, Me and Cf, else U."""
    values = [JOINING_TYPE.index("T") if category[c] in ("Mn", "Me", "Cf") else 0 for c in range(0x110000)]
    for fields in ucd.data_lines(os.path.join(directory, "ArabicShaping.txt")):
        values[int(fields[0], 16)] = JOINING_TYPE.index(fields[2])
    return values


def bidi_tables(classes, mirrors):
    return [
        staged_table("bidiClass", classes,
                     "Bidi_Class (DerivedBidiClass.txt), + 32 for an opening bracket, + 64 for a closing one "
                     "(BidiBrackets.txt)."),
        named("bidi", BIDI_CLASS, "U8"),
        "// bidiClass's values below U+0900 (Latin to Arabic), a byte each, + 48.\n"
        f"const bidiClassLow = {lines_literal([''.join(chr(48 + v) for v in classes[:BIDI_LOW])])}\n",
        staged_table("bidiMirror", mirrors,
                     "Bidi_Mirroring_Glyph (BidiMirroring.txt): what is added to the code point, + 4096; 0 for none."),
    ]


# The code points bidiClassLow has, a byte each.
BIDI_LOW = 0x900
BIDI_PORT = ROOT / "benchmarks/library/text-bidi/text-bidi.cs"
BIDI_PORT_START = "    // From here to its end, tools/unicode-tables.py writes this.\n"
BIDI_PORT_END = "    // The end of what tools/unicode-tables.py writes.\n"


def write_bidi_port(classes, brackets, rows):
    """The bidirectional algorithm's .NET port's tables, in it: the class of
    every code point as runs, the brackets with their pairs, and those
    canonically equivalent to another."""
    runs = []
    for code in range(0x110000):
        if not runs or runs[-1][1] != classes[code]:
            runs.append((code, classes[code]))
    records = [digits(code, 5) + digits(value, 2) for code, value in runs]
    lines = ["".join(records[i:i + RECORDS_PER_LINE]) for i in range(0, len(records), RECORDS_PER_LINE)]
    canonical = []
    for code, _ in brackets:
        mapping = rows[code][5]
        if mapping and not mapping.startswith("<") and len(mapping.split()) == 1:
            canonical.append((code, int(mapping, 16)))
    text = (
        BIDI_PORT_START
        + f"    // Bidi_Class (as Bidi.sb's classes) + 32 for an opening bracket and 64 for a closing one, as runs:\n"
        + f"    // the first code point (5 digits of base 32, '0' to 'O') and the value (2), from Unicode {ucd.VERSION}.\n"
        + "    const string ClassRuns =\n"
        + "".join(f'        "{line}"' + (" +\n" if i + 1 < len(lines) else ";\n") for i, line in enumerate(lines))
        + "    // Each bracket and its pair (Bidi_Paired_Bracket).\n"
        + "    static readonly int[] BracketPairs = [\n"
        + "".join("        " + ", ".join(f"0x{c:04X}, 0x{p:04X}" for c, p in brackets[i:i + 6]) + ",\n"
                  for i in range(0, len(brackets), 6))
        + "    ];\n"
        + "    // The brackets canonically equivalent to another, and that other.\n"
        + "    static readonly int[] CanonicalBrackets = [" + ", ".join(f"0x{c:04X}, 0x{e:04X}" for c, e in canonical) + "];\n"
        + BIDI_PORT_END
    )
    with open(BIDI_PORT, encoding="utf-8") as f:
        port = f.read()
    start, end = port.index(BIDI_PORT_START), port.index(BIDI_PORT_END) + len(BIDI_PORT_END)
    write(BIDI_PORT, port[:start] + text + port[end:])
    print(f"wrote {BIDI_PORT}'s tables")


LINE_PORT = ROOT / "benchmarks/library/text-linebreaks/text-linebreaks.cs"
LINE_PORT_START = "    // From here to its end, tools/unicode-tables.py writes this.\n"
LINE_PORT_END = "    // The end of what tools/unicode-tables.py writes.\n"


def write_line_port(values):
    """The line-break benchmark's .NET port's table, in it: lineBreak's value
    of every code point as runs."""
    runs = []
    for code in range(0x110000):
        if not runs or runs[-1][1] != values[code]:
            runs.append((code, values[code]))
    records = [digits(code, 5) + digits(value, 2) for code, value in runs]
    lines = ["".join(records[i:i + RECORDS_PER_LINE]) for i in range(0, len(records), RECORDS_PER_LINE)]
    text = (
        LINE_PORT_START
        + "    // Line_Break as LB1 resolves it (as LineBreaks.sb's classes) + 64 for East_Asian_Width F, W or H and\n"
        + "    // 128 for an unassigned Extended_Pictographic code point, as runs: the first code point (5 digits of\n"
        + f"    // base 32, '0' to 'O') and the value (2), from Unicode {ucd.VERSION}.\n"
        + "    const string ClassRuns =\n"
        + "".join(f'        "{line}"' + (" +\n" if i + 1 < len(lines) else ";\n") for i, line in enumerate(lines))
        + LINE_PORT_END
    )
    with open(LINE_PORT, encoding="utf-8") as f:
        port = f.read()
    start, end = port.index(LINE_PORT_START), port.index(LINE_PORT_END) + len(LINE_PORT_END)
    write(LINE_PORT, port[:start] + text + port[end:])
    print(f"wrote {LINE_PORT}'s table")


# The code points lineBreakLow has, a byte each.
LINE_LOW = 0x900


def line_low_table(values):
    """lineBreak's values of the first code points, one load each: all
    below 64, with no flag (a digit of '0' to 'o', ASCII)."""
    low = values[:LINE_LOW]
    assert max(low) < 64, max(low)
    return ("// lineBreak's values below U+0900 (Latin to Arabic), a byte each, + 48.\n"
            f"const lineBreakLow = {lines_literal([''.join(chr(48 + v) for v in low)])}\n")


def text_tables(directory):
    rows = unicode_data(directory)
    category = ucd.general_categories(directory)
    pictographic = property_set(directory, "emoji-data.txt", "Extended_Pictographic")

    grapheme = ranged(directory, "GraphemeBreakProperty.txt", "Other")
    incb = ranged(directory, "DerivedCoreProperties.txt", "None", field=2, where="InCB")
    grapheme_values = [
        GRAPHEME_BREAK.index(grapheme[c]) + (16 if c in pictographic else 0) + 32 * INCB.index(incb[c])
        for c in range(0x110000)
    ]

    word = ranged(directory, "WordBreakProperty.txt", "Other")
    word_values = [WORD_BREAK.index(word[c]) + (32 if c in pictographic else 0) for c in range(0x110000)]

    sentence = ranged(directory, "SentenceBreakProperty.txt", "Other")
    sentence_values = [SENTENCE_BREAK.index(sentence[c]) for c in range(0x110000)]

    line = ranged(directory, "LineBreak.txt", "XX")
    width = ranged(directory, "EastAsianWidth.txt", "N")
    line_values = []
    for c in range(0x110000):
        cls = line[c]
        if cls in ("AI", "SG", "XX"):
            cls = "AL"
        elif cls == "SA":
            cls = "CM" if category[c] in ("Mn", "Mc") else "AL"
        elif cls == "CJ":
            cls = "NS"
        elif cls == "QU" and category[c] in ("Pi", "Pf"):
            cls = "QU_" + category[c]
        value = LINE_BREAK.index(cls)
        if width[c] in ("F", "W", "H"):
            value += 64
        if c in pictographic and category[c] == "Cn":
            value += 128
        line_values.append(value)
    property_values = [LINE_BREAK_PROPERTY.index(line[c]) + 64 * EAST_ASIAN_WIDTH.index(width[c])
                       for c in range(0x110000)]

    combining = [0] * 0x110000
    for code, fields in rows.items():
        combining[code] = int(fields[3])
    # UnicodeData.txt's ranges (<CJK Ideograph, First> ...) are all class 0.

    bidi_classes, bidi_mirrors, brackets = bidi_values(directory)

    exclusions = property_set(directory, "DerivedNormalizationProps.txt", "Full_Composition_Exclusion")
    full_canonical, full_compatible, compositions = decompositions(rows, exclusions)

    scripts = script_names(directory)
    script_by_point, script_extensions = script_values(directory, scripts)

    parts = [
        staged_table("graphemeBreak", grapheme_values,
                     "Grapheme_Cluster_Break (GraphemeBreakProperty.txt), + 16 for Extended_Pictographic "
                     "(emoji-data.txt), + 32 x Indic_Conjunct_Break (DerivedCoreProperties.txt)."),
        named("graphemeBreak", GRAPHEME_BREAK),
        "".join(f"const indicConjunct{n} = {i}\n" for i, n in enumerate(INCB)),
        emoji_table(directory),
        staged_table("wordBreak", word_values,
                     "Word_Break (WordBreakProperty.txt), + 32 for Extended_Pictographic."),
        named("wordBreak", WORD_BREAK),
        staged_table("sentenceBreak", sentence_values,
                     "Sentence_Break (SentenceBreakProperty.txt)."),
        named("sentenceBreak", SENTENCE_BREAK),
        staged_table("lineBreak", line_values,
                     "Line_Break (LineBreak.txt) as LB1 resolves it, QU split by general category, "
                     "+ 64 for East_Asian_Width F, W or H, + 128 for an unassigned Extended_Pictographic."),
        named("lineBreak", LINE_BREAK),
        line_low_table(line_values),
        staged_table("lineBreakProperty", property_values,
                     "Line_Break (LineBreak.txt) before LB1, as LineBreakClass, + 64 x East_Asian_Width "
                     "(EastAsianWidth.txt), as EastAsianWidth."),
        *bidi_tables(bidi_classes, bidi_mirrors),
        written_as_is_table(category),
        staged_table("joiningType", joining_values(directory, category),
                     "Joining_Type (ArabicShaping.txt; T for Mn, Me and Cf it does not list): "
                     "U, C, D, L, R, T as 0 to 5."),
        staged_table("verticalOrientation",
                     [VERTICAL_ORIENTATION.index(v) for v in ranged(directory, "VerticalOrientation.txt", "R")],
                     "Vertical_Orientation (VerticalOrientation.txt; R where it lists none): U, R, Tu, Tr as 0 to 3."),
        *script_tables(script_by_point, script_extensions, scripts),
        *normalization_tables(combining, full_canonical, full_compatible, compositions),
    ]

    header = (
        "module Sable.Text\n\n"
        f"// Generated by tools/unicode-tables.py from the Unicode Character Database\n"
        f"// {ucd.VERSION}; do not edit. To regenerate, or to move to another Unicode\n"
        "// version, see that script: it says where the files come from and how\n"
        "// these tables are laid out. UnicodeLookup.sb reads them.\n"
        "// licenses/unicode.txt has the license of the data.\n\n"
    )
    write(TEXT_OUTPUT, header + "\n".join(parts))
    print(f"wrote {TEXT_OUTPUT}: {os.path.getsize(TEXT_OUTPUT)} bytes")
    write_bidi_port(bidi_classes, brackets, rows)
    write_line_port(line_values)
    write_script_enum(scripts)


# ---- Scripts (UAX #24) ------------------------------------------------------

SCRIPT_OUTPUT = ROOT / "lib/Sable.Text/Script.sb"
SCRIPT_FIRST = ["Zzzz", "Zyyy", "Zinh"]


def script_names(directory):
    """(ISO 15924 code, long name) of every Script value, in Script's order."""
    names = {}
    for fields in ucd.data_lines(os.path.join(directory, "PropertyValueAliases.txt")):
        if fields[0] == "sc":
            names[fields[1]] = fields[2]
    order = SCRIPT_FIRST + sorted(c for c in names if c not in SCRIPT_FIRST)
    assert len(order) < 256
    return [(c, names[c]) for c in order]


def script_values(directory, scripts):
    """Every code point's Script, and its Script_Extensions where they are not that alone."""
    by_code = {c: i for i, (c, _) in enumerate(scripts)}
    by_name = {n: i for i, (_, n) in enumerate(scripts)}
    values = [by_code["Zzzz"]] * 0x110000
    for fields in ucd.data_lines(os.path.join(directory, "Scripts.txt")):
        low, high = ucd.code_range(fields[0])
        values[low:high + 1] = [by_name[fields[1]]] * (high - low + 1)
    extensions = {}
    for fields in ucd.data_lines(os.path.join(directory, "ScriptExtensions.txt")):
        low, high = ucd.code_range(fields[0])
        members = [by_code[c] for c in fields[1].split()]
        for c in range(low, high + 1):
            own = values[c]
            ordered = ([own] if own in members else []) + [m for m in members if m != own]
            if ordered != [own]:
                extensions[c] = tuple(ordered)
    return values, extensions


def script_tables(values, extensions, scripts):
    offsets, pool = {}, ""
    for c in sorted(extensions):
        members = extensions[c]
        if members not in offsets:
            offsets[members] = len(pool)
            pool += digits64(len(members), 1) + "".join(digits64(m, 2) for m in members)
    pointers = [0] * 0x110000
    for c, members in extensions.items():
        pointers[c] = offsets[members] + 1
    return [
        staged_table("script", values,
                     "Script (Scripts.txt), as Script's raw value: Unknown, Common, Inherited, then by ISO 15924 code."),
        "// Each Script's ISO 15924 code, four letters, in the order of the raw values.\n"
        f"const scriptAbbreviations = \"{''.join(c for c, _ in scripts)}\"\n",
        staged_table("scriptExtensions", pointers,
                     "Script_Extensions (ScriptExtensions.txt): 0 where it is the Script alone, else 1 + where "
                     "the set starts in scriptExtensionSets."),
        "// Sets of Script_Extensions: how many scripts (1 digit), then each (2 digits), the Script first.\n"
        f"const scriptExtensionSets = {lines_literal([pool + '0' * 8])}\n",
    ]


def write_script_enum(scripts):
    cases = []
    for code, name in scripts:
        if code == "Zzzz":
            doc = "Zzzz: of no script, as an unassigned or private-use code point."
        elif code == "Zyyy":
            doc = "Zyyy: of more than one script, as punctuation, digits and spaces."
        elif code == "Zinh":
            doc = "Zinh: of the script of the scalar it follows, as a combining mark."
        else:
            doc = f"{code}: {name.replace('_', ' ')}."
        cases.append(f"    /// {doc}\n    {name.replace('_', '')}\n")
    text = (
        "module Sable.Text\n\n"
        "// Generated by tools/unicode-tables.py from the Unicode Character Database\n"
        f"// {ucd.VERSION}; do not edit. Scripts.sb has the rest of Script.\n"
        "// licenses/unicode.txt has the license of the data.\n\n"
        "/// A writing system, as Unicode's Script property names it (UAX #24):\n"
        "/// the script a scalar is of, Common for one many scripts use and\n"
        "/// Inherited for one that takes its base's. The raw values are Unknown,\n"
        "/// Common and Inherited, then the others in the order of their ISO\n"
        "/// 15924 codes.\n"
        "///\n"
        "/// ```sable\n"
        "/// assert('a'.script == .Latin)\n"
        "/// assert('\\u{05D0}'.script == .Hebrew)\n"
        "/// assert(Script.OldItalic.abbreviation == \"Ital\")\n"
        "/// ```\n"
        "@derive(Equatable, Hashable, Debug)\n"
        "public enum Script: U8 {\n"
        + "\n".join(cases)
        + "}\n"
    )
    write(SCRIPT_OUTPUT, text)
    print(f"wrote {SCRIPT_OUTPUT}: {len(scripts)} scripts")


# ---- Sable.Drawing's Arabic fallback ----------------------------------------

# The ligatures of presentation forms HarfBuzz's Arabic fallback shaping
# makes (its gen-arabic-table.py), and the three of its own, in the Private
# Use Area, that legacy fonts have glyphs for.
ARABIC_LIGATURES = (
    0xF2EE, 0xFC08, 0xFC0E, 0xFC12, 0xFC32, 0xFC3F, 0xFC40, 0xFC41, 0xFC42,
    0xFC44, 0xFC4E, 0xFC5E, 0xFC60, 0xFC61, 0xFC62, 0xFC6A, 0xFC6D, 0xFC6F,
    0xFC70, 0xFC73, 0xFC75, 0xFC86, 0xFC8F, 0xFC91, 0xFC94, 0xFC9C, 0xFC9D,
    0xFC9E, 0xFC9F, 0xFCA1, 0xFCA2, 0xFCA3, 0xFCA4, 0xFCA8, 0xFCAA, 0xFCAC,
    0xFCB0, 0xFCC9, 0xFCCA, 0xFCCB, 0xFCCC, 0xFCCD, 0xFCCE, 0xFCCF, 0xFCD0,
    0xFCD1, 0xFCD2, 0xFCD3, 0xFCD5, 0xFCDA, 0xFCDB, 0xFCDC, 0xFCDD, 0xFD30,
    0xFD88, 0xFEF5, 0xFEF6, 0xFEF7, 0xFEF8, 0xFEF9, 0xFEFA, 0xFEFB, 0xFEFC,
    0xF201, 0xF211, 0xF2EE,
)
ARABIC_PUA_LIGATURES = [
    ["F201", "", "", "", "", "<isolated> 0644 0644 0647"],
    ["F211", "", "", "", "", "<initial> 0644 0645 062C"],
    ["F2EE", "", "", "", "", "<isolated> 0020 064B 0651"],
]
ARABIC_FORMS = ["initial", "medial", "final", "isolated"]


def arabic_fallback_tables(directory):
    """The presentation forms of each Arabic letter, and the ligatures of
    them, as HarfBuzz's gen-arabic-table.py makes them from UnicodeData.txt."""
    shapes, ligatures = {}, {}
    rows = list(ucd.data_lines(os.path.join(directory, "UnicodeData.txt"))) + ARABIC_PUA_LIGATURES
    for fields in rows:
        if not fields[5].startswith("<"):
            continue
        items = fields[5].split(" ")
        shape, items = items[0][1:-1], tuple(int(x, 16) for x in items[1:])
        c = int(fields[0], 16)
        if shape not in ARABIC_FORMS:
            continue
        if len(items) != 1:
            # A ligature of marks starts with a space and is in visual
            # order: the space dropped, the marks reversed.
            if items[0] == 0x20:
                items, shape = items[:0:-1], None
            if c not in ARABIC_LIGATURES:
                continue
            ligatures.setdefault(items, {})[shape] = c
        else:
            shapes.setdefault(items[0], {})[shape] = c

    first, last = min(shapes), max(shapes)
    forms = []
    for u in range(first, last + 1):
        forms.append("".join(digits(shapes.get(u, {}).get(shape, 0), 4) for shape in ARABIC_FORMS))

    # Kind 0: three letters; 1: two letters; 2: two marks. The components
    # are presentation forms (marks as they are), and a ligature of each
    # first component keeps the order the file gives them.
    kinds = [{}, {}, {}]
    for key, by_shape in ligatures.items():
        for shape, c in by_shape.items():
            if shape is None:
                kinds[2].setdefault(key[0], []).append((key[1], 0, c))
                continue
            if len(key) == 3:
                order = {"isolated": ("initial", "medial", "final"), "final": ("medial", "medial", "final"),
                         "initial": ("initial", "medial", "medial")}[shape]
                liga = tuple(shapes[key[k]][order[k]] for k in range(3))
                kinds[0].setdefault(liga[0], []).append((liga[1], liga[2], c))
            else:
                order = {"isolated": ("initial", "final"), "final": ("medial", "final"),
                         "initial": ("initial", "medial")}[shape]
                liga = tuple(shapes[key[k]][order[k]] for k in range(2))
                kinds[1].setdefault(liga[0], []).append((liga[1], 0, c))
    records = []
    for kind, sets in enumerate(kinds):
        for lead in sorted(sets):
            for second, third, c in sets[lead]:
                records.append(digits(kind, 1) + "".join(digits(v, 4) for v in (lead, second, third, c)))

    header = (
        "module Sable.Drawing\n\n"
        f"// Generated by tools/unicode-tables.py from the Unicode Character Database\n"
        f"// {ucd.VERSION}; do not edit. To regenerate, see that script.\n"
        "// OpenTypeFallback.sb reads them, for a font without Arabic's forms in GSUB.\n"
        "// licenses/unicode.txt has the license of the data.\n\n"
        f"// Records per line of each table: record r starts at byte r * width + r / {RECORDS_PER_LINE}.\n\n"
        f"const arabicFormsFirst = 0x{first:04X}\n\n"
    )
    parts = [
        table("arabicFormsTable", forms, 16,
              f"The presentation forms of U+{first:04X} to U+{last:04X}: initial, medial, final and isolated, "
              "0 for none."),
        table("arabicLigatureTable", records, 17,
              "The ligatures of presentation forms: a kind (0 three letters, 1 two, 2 two marks), "
              "three components (0 for none) and the ligature."),
    ]
    write(ARABIC_OUTPUT, header + "\n".join(parts))
    print(f"wrote {ARABIC_OUTPUT}: {os.path.getsize(ARABIC_OUTPUT)} bytes")


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("ucd", nargs="?", type=pathlib.Path, default=ucd.DIRECTORY, help="the directory of the database's files")
    directory = parser.parse_args(arguments).ucd
    category = ucd.general_categories(directory)
    upper, lower = simple_mappings(directory)
    fold = folding(directory)
    special_upper, special_lower = special_casing(directory)

    parts = []
    runs = category_runs(category)
    parts.append(table(
        "generalCategoryTable",
        [digits(start, 5) + digits(ucd.CATEGORIES.index(cat), 1) for start, cat in runs],
        6, "The general category: runs of (first code point, category).",
    ))

    for name, file, prop in [
        ("whiteSpaceTable", "PropList.txt", "White_Space"),
        ("alphabeticTable", "DerivedCoreProperties.txt", "Alphabetic"),
        ("uppercaseTable", "DerivedCoreProperties.txt", "Uppercase"),
        ("lowercaseTable", "DerivedCoreProperties.txt", "Lowercase"),
        ("caseIgnorableTable", "DerivedCoreProperties.txt", "Case_Ignorable"),
        ("defaultIgnorableTable", "DerivedCoreProperties.txt", "Default_Ignorable_Code_Point"),
        ("xidStartTable", "DerivedCoreProperties.txt", "XID_Start"),
        ("xidContinueTable", "DerivedCoreProperties.txt", "XID_Continue"),
    ]:
        points = toggles(property_set(directory, file, prop))
        parts.append(table(name, [digits(p, 5) for p in points], 5,
                           f"{prop} ({file}): where it turns on and off."))

    full_folding = {}
    for fields in ucd.data_lines(os.path.join(directory, "CaseFolding.txt")):
        if fields[1] == "F":
            full_folding[int(fields[0], 16)] = [int(c, 16) for c in fields[2].split()]

    for name, mapping, special, what in [
        ("upperCase", upper, special_upper, "Simple_Uppercase_Mapping (UnicodeData.txt)"),
        ("lowerCase", lower, special_lower, "Simple_Lowercase_Mapping (UnicodeData.txt)"),
        ("foldingCase", fold, full_folding, "Simple case folding, statuses C and S (CaseFolding.txt)"),
    ]:
        parts.append(case_table(name, mapping, special, what))

    for name, mapping, what in [
        ("upperSpecialTable", special_upper, "Uppercase: mappings to more than one scalar, unconditional."),
        ("lowerSpecialTable", special_lower, "Lowercase: mappings to more than one scalar, unconditional."),
        ("titleSpecialTable", title_differences(directory), "Titlecase: the full mappings that are not the upper case, unconditional."),
        ("fullFoldingTable", full_folding, "Case folding (status F of CaseFolding.txt): mappings to more than one scalar, unconditional."),
    ]:
        records = []
        for code in sorted(mapping):
            scalars = mapping[code] + [0] * (3 - len(mapping[code]))
            records.append(digits(code, 5) + "".join(digits(s, 5) for s in scalars))
        parts.append(table(name, records, 20, what))

    numbers = numeric_values(directory)
    parts.append(numeric_table(numbers, category))
    print(f"{len(numbers)} scalars have a number, of the digest {numeric_digest(numbers):#018x}")

    header = (
        "module Sable.Core\n\n"
        f"// Generated by tools/unicode-tables.py from the Unicode Character Database\n"
        f"// {ucd.VERSION}; do not edit. To regenerate, or to move to another Unicode\n"
        "// version, see that script: it says where the files come from and how\n"
        "// these tables are laid out. Char.sb reads them.\n"
        "// licenses/unicode.txt has the license of the data.\n\n"
        f'/// The version of Unicode the character properties and case mappings are from.\n'
        f'public const unicodeVersion = "{ucd.VERSION}"\n\n'
        f"// Records per line of each table: record r starts at byte r * width + r / {RECORDS_PER_LINE}.\n"
        f"const unicodeRecordsPerLine = {RECORDS_PER_LINE}\n\n"
    )
    write(OUTPUT, header + "\n".join(parts))
    size = os.path.getsize(OUTPUT)
    print(f"wrote {OUTPUT}: {size} bytes")
    text_tables(directory)
    arabic_fallback_tables(directory)


if __name__ == "__main__":
    main()
