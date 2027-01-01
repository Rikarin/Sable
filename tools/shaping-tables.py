#!/usr/bin/env python3
"""Generates lib/Sable.Drawing/ShapingTables.sb, what OpenTypeShaper looks up
for every scalar it shapes, from the Unicode Character Database.

    python3 -I tools/shaping-tables.py [<ucd>]

<ucd> is a directory of the UCD's files (tools/unicode by default, where
tools/unicode-tables.py reads them; neither is committed): UnicodeData.txt,
IndicSyllabicCategory.txt, IndicPositionalCategory.txt, Blocks.txt,
Scripts.txt, PropertyValueAliases.txt, ArabicShaping.txt and
DerivedCoreProperties.txt, with
Microsoft's IndicSyllabicCategory-Additional.txt and
IndicPositionalCategory-Additional.txt (HarfBuzz's src/ms-use/, MIT) for the
Universal Shaping Engine's categories, and its IndicShapingInvalidCluster.txt
for the sequences of vowels that are given a dotted circle. tools/shaping/ derives the third
tier's categories as HarfBuzz 10.1.0's gen-indic-table.py and
gen-use-table.py do (with which their tables agree for every code point)
and compiles the syllable machines.

The table, shapingIndex and shapingBlocks, is a value for every code point in
two stages, as tools/unicode-tables.py writes Sable.Text's: digits of base
64, '0' (0) to 'o' (63), the lowest first, so that a value is one load, a
mask and shifts. The code point without its low shapingShift bits indexes
shapingIndex, two digits, sixty-four to a line, which names a block of
shapingBlocks, a line of its own; the value is the block's record for those
bits. Blocks alike are kept once, code points past the last block that is
not all zero have none (shapingLimit), and the blocks end in a line of
padding, so that eight bytes can always be read.

A value is:

- bits 0 to 4: the general category, as GeneralCategory's cases are ordered
  (Cn, unassigned, is 29).

The third tier's properties are a second table of the same shape,
syllabicIndex and syllabicBlocks, 0 for a scalar of none:

- bits 0 to 5: the Indic, Khmer and Myanmar shapers' category (HarfBuzz's
  numbers for them, tools/shaping/indic.py's INDIC_CATEGORIES);
- bits 6 to 9: the Indic shapers' position plus one (indic.py's
  POSITIONS), 0 for the end (14), a scalar of none's;
- bits 10 to 15: the Universal Shaping Engine's category (use.py's
  USE_CATEGORIES).

Each syllable machine (khmer, myanmar, indic, use) is <name>Machine, a line
for each state of the next state for each category, two digits each (0
none; the start is 1), and <name>Kinds, a digit for each state: the kind of
syllable it ends, plus one (0 none). tools/shaping/grammars.py says what the
kinds are.

isRightToLeftScript is a match of the OpenType tags of the scripts whose
letters are written right to left: the first of Bidi_Class R or AL.

vowelConstraints is each sequence of IndicShapingInvalidCluster.txt, sorted
by its first scalar and then by its length: its length and its scalars.
"""

import argparse
import os
import pathlib
import sys

HERE = pathlib.Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE / "shaping")]

import ucd  # noqa: E402
from grammars import machine  # noqa: E402
from indic import indic_properties  # noqa: E402
from use import use_properties  # noqa: E402

OUTPUT = HERE.parent / "lib/Sable.Drawing/ShapingTables.sb"

# The order GeneralCategory's cases are in.
CATEGORIES = [
    "Lu", "Ll", "Lt", "Lm", "Lo",
    "Mn", "Mc", "Me",
    "Nd", "Nl", "No",
    "Pc", "Pd", "Ps", "Pe", "Pi", "Pf", "Po",
    "Sm", "Sc", "Sk", "So",
    "Zs", "Zl", "Zp",
    "Cc", "Cf", "Cs", "Co", "Cn",
]


def general_categories(directory):
    category = [CATEGORIES.index("Cn")] * 0x110000
    first = None
    for fields in ucd.data_lines(os.path.join(directory, "UnicodeData.txt")):
        code = int(fields[0], 16)
        value = CATEGORIES.index(fields[2])
        if fields[1].endswith(", First>"):
            first = code
            continue
        if fields[1].endswith(", Last>"):
            for c in range(first, code + 1):
                category[c] = value
            continue
        category[code] = value
    return category


def digits64(value, width):
    """The value's digits of base 64, the lowest first."""
    assert 0 <= value < 64 ** width, (value, width)
    return "".join(chr(0x30 + (value >> 6 * i & 63)) for i in range(width))


def lines_literal(lines):
    return '"""\n' + "\n".join("    " + line.replace("\\", "\\\\") for line in lines) + '\n    """'


def staged_table(name, values, shifts=(4, 5, 6, 7, 8)):
    """The values of every code point in two stages, in the shape that is
    smallest, and its width in digits."""
    width = next(w for w in range(1, 6) if max(values) < 64 ** w)
    best = None
    for shift in shifts:
        blocks, index = {}, []
        size = 1 << shift
        for start in range(0, 0x110000, size):
            block = tuple(values[start:start + size])
            index.append(blocks.setdefault(block, len(blocks)))
        zero = blocks.get((0,) * size)
        while index and index[-1] == zero:
            index.pop()
        cost = len(index) * 2 + len(blocks) * size * width
        if best is None or cost < best[0]:
            best = cost, shift, index, list(blocks)
    _, shift, index, blocks = best
    entries = [digits64(i, 2) for i in index]
    index_lines = ["".join(entries[i:i + 64]) for i in range(0, len(entries), 64)]
    block_lines = ["".join(digits64(v, width) for v in block) for block in blocks] + ["0" * 8]
    return (
        f"// {len(index)} blocks of {1 << shift} named in {name}Index, "
        f"{len(blocks)} distinct ones in {name}Blocks, {width} digit(s) a value.\n"
        f"const {name}Shift = {shift}\n"
        f"const {name}Limit = {len(index)}\n"
        f"const {name}Width = {width}\n"
        f"const {name}Index = {lines_literal(index_lines)}\n"
        f"const {name}Blocks = {lines_literal(block_lines)}\n"
    )


def machine_tables(name):
    """The machine's consts: its states' rows and kinds."""
    rows, kinds = machine(name)
    lines = ["".join(digits64(t, 2) for t in row) for row in rows]
    return (
        f"// {len(rows)} states of {len(rows[0])} categories.\n"
        f"const {name}Categories = {len(rows[0])}\n"
        f"const {name}Machine = {lines_literal(lines)}\n"
        f"const {name}Kinds = \"{''.join(digits64(k, 1) for k in kinds)}\"\n"
    )


def vowel_constraints(directory):
    """The sequences that are given a dotted circle before their last
    scalar, as an Int array literal."""
    sequences = []
    for fields in ucd.data_lines(os.path.join(directory, "IndicShapingInvalidCluster.txt")):
        codes = [int(c, 16) for c in fields[0].split()]
        if codes:
            sequences.append(codes)
    sequences.sort(key=lambda codes: (codes[0], len(codes), codes))
    lines, line = [], ""
    for codes in sequences:
        item = ", ".join([str(len(codes))] + [f"0x{c:X}" for c in codes]) + ","
        if line and len(line) + len(item) > 110:
            lines.append(line)
            line = ""
        line += (" " if line else "") + item
    lines.append(line)
    return (
        f"// {len(sequences)} sequences, each its length and its scalars.\n"
        "let vowelConstraints: Int[] = [\n" + "".join("    " + l + "\n" for l in lines) + "]\n"
    )


# The scripts of an OpenType tag other than their ISO 15924 code in lower
# case, as Sable.Text's oldOpenTypeTag has them, of those right to left.
OPENTYPE_TAGS = {"Nkoo": "nko "}


def right_to_left_scripts(directory):
    """isRightToLeftScript, a function of the scripts' OpenType tags."""
    names = {}
    for fields in ucd.data_lines(os.path.join(directory, "PropertyValueAliases.txt")):
        if fields[0] == "sc":
            names[fields[2]] = fields[1]
    letters = {}
    for fields in ucd.data_lines(os.path.join(directory, "UnicodeData.txt")):
        # The ends of a range (", First>" and ", Last>") tell its script's.
        if fields[2].startswith("L"):
            letters[int(fields[0], 16)] = fields[4]
    found = {}
    for fields in ucd.data_lines(os.path.join(directory, "Scripts.txt")):
        first, _, last = fields[0].partition("..")
        for code in range(int(first, 16), int(last or first, 16) + 1):
            if code in letters:
                found.setdefault(names[fields[1]], letters[code])
    tags = sorted(OPENTYPE_TAGS.get(name, name.lower()) for name, bidi in found.items() if bidi in ("R", "AL"))
    lines = []
    for at in range(0, len(tags), 8):
        row = tags[at:at + 8]
        lines.append(", ".join(f"0x{int.from_bytes(tag.encode('ascii'), 'big'):08X}" for tag in row))
    return (
        "/// Whether the letters of the script of the OpenType tag are written right\n"
        "/// to left (Bidi_Class R or AL): " + tags[0] + " to " + tags[-1] + ", in the order of their tags.\n"
        "fn isRightToLeftScript(_ script: U32) -> Bool {\n"
        "    return match script {\n"
        "        case " + ",\n            ".join(lines) + " => true\n"
        "        case _ => false\n"
        "    }\n"
        "}\n"
    )


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("ucd", nargs="?", type=pathlib.Path, default=ucd.DIRECTORY, help="the directory of the database's files")
    directory = parser.parse_args(arguments).ucd
    values = general_categories(directory)
    # The third tier's, where a scalar has any, in a table of their own.
    syllabic = [0] * 0x110000
    for code, (category, position) in indic_properties(directory).items():
        syllabic[code] |= category | (0 if position == 14 else position + 1) << 6
    for code, category in use_properties(directory).items():
        syllabic[code] |= category << 10
    header = (
        "module Sable.Drawing\n\n"
        f"// Generated by tools/shaping-tables.py from the Unicode Character Database\n"
        f"// {ucd.VERSION}; do not edit. To regenerate, see that script, which says\n"
        "// what a value is. OpenTypeShaper reads it through shapingProperties.\n"
        "// licenses/unicode.txt has the license of the data, and licenses/harfbuzz.txt\n"
        "// that of HarfBuzz, whose grammars the machines are made from.\n\n"
    )
    parts = [staged_table("shaping", values), staged_table("syllabic", syllabic)]
    parts += [machine_tables(name) for name in ("khmer", "myanmar", "indic", "use")]
    parts += [right_to_left_scripts(directory), vowel_constraints(directory)]
    # The file is opened once all its parts are made.
    OUTPUT.write_text(header + "\n".join(parts), encoding="utf-8", newline="\n")
    print(f"wrote {OUTPUT}: {OUTPUT.stat().st_size} bytes")


if __name__ == "__main__":
    main()
