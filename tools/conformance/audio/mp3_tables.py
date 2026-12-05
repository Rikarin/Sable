#!/usr/bin/env python3
"""Sable.Audio's MPEG audio Layer III tables, generated from the ISO
reference software and checked against minimp3.

    python3 -I tools/conformance/audio/mp3_tables.py <dist10> <minimp3.h>

<dist10> is ISO/IEC 11172-5's reference software, as dist10.tgz unpacked
(the directory holding lsf/decoder/); <minimp3.h> is minimp3's header (CC0,
https://github.com/lieff/minimp3). Both are read as text and nothing in them
is compiled or run.

The tables are taken from dist10: the Huffman decoding trees
(lsf/decoder/tables/huffdec), the scale factor bands, slen, pretab, the
MPEG-2 scale factor partitions and the alias reduction coefficients
(lsf/decoder/decode.c), and the synthesis window (tables/dewindow). Every one
is then checked against minimp3's, decoding each Huffman codeword with
minimp3's own tables and procedure, and the script fails on any difference.
MPEG-2.5 is not ISO's: its bands at 11 and 12 kHz are dist10's at 22.05 kHz
(long) and 16 kHz (short), as minimp3 has them, and at 8 kHz minimp3's,
which are the only source here. lib/Sable.Audio/Mp3Tables.sb is written."""

import math
import pathlib
import re
import sys

# Where dist10 is known to be wrong: (set, edge, dist10's value, the right
# one, why). Each is checked to be as stated, applied, and printed every run;
# any other difference from minimp3 fails.
ERRATA = [
    (1, 18, 330, 332, "MPEG-2 at 24 kHz, long band edge 18: minimp3 has bands of 54 and 62 lines there, dist10 of 52 and 64; taken as dist10's mistake, unchecked until an MPEG-2 compliance stream at 24 kHz decodes"),
]

OUT = pathlib.Path(__file__).resolve().parents[3] / "lib/Sable.Audio/Mp3Tables.sb"


def fail(message):
    sys.exit("mp3_tables: " + message)


def c_array(source, name):
    """The numbers of a C array's initializer, flattened."""
    match = re.search(r"\b" + re.escape(name) + r"\s*(\[[^=]*\])\s*=\s*\{", source)
    if not match:
        fail("no " + name)
    depth, at = 0, match.end() - 1
    for end in range(at, len(source)):
        if source[end] == "{":
            depth += 1
        elif source[end] == "}":
            depth -= 1
            if depth == 0:
                break
    body = re.sub(r"/\*.*?\*/", "", source[at : end + 1], flags=re.S)
    body = re.sub(r"(?<=[0-9.])f\b", "", body)
    numbers = re.findall(r"-?[0-9]+(?:\.[0-9]*)?(?:[eE][+-]?[0-9]+)?", body)
    return [float(n) if ("." in n or "e" in n or "E" in n) else int(n) for n in numbers]


def c_rows(source, name):
    """A two-dimensional C array's rows, each as its initializer has it."""
    match = re.search(r"\b" + re.escape(name) + r"\s*\[[^=]*\]\s*=\s*\{", source)
    if not match:
        fail("no " + name)
    end = source.index("};", match.end())
    return [[int(n) for n in re.findall(r"-?[0-9]+", row)] for row in re.findall(r"\{([^{}]*)\}", source[match.end() : end])]


# dist10 ---------------------------------------------------------------------


def huffdec(path):
    """Table number -> (treelen, xlen, ylen, linbits, pairs) from huffdec."""
    tables = {}
    current = None
    for line in path.read_text(encoding="latin-1").splitlines():
        line = line.strip()
        if not line or line.startswith("#"):
            continue
        words = line.split()
        if words[0] == ".table":
            number, treelen, xlen, ylen, linbits = map(int, words[1:6])
            current = [treelen, xlen, ylen, linbits, []]
            tables[number] = current
        elif words[0] == ".reference":
            current[4] = tables[int(words[1])][4]
        elif words[0] == ".treedata":
            pass
        elif words[0] == ".end":
            break
        else:
            values = [int(w, 16) for w in words]
            current[4].extend(values)
    result = {}
    for number, (treelen, xlen, ylen, linbits, values) in tables.items():
        if len(values) != 2 * treelen:
            fail("table %d has %d values for %d pairs" % (number, len(values), treelen))
        pairs = [(values[2 * i], values[2 * i + 1]) for i in range(treelen)]
        result[number] = (treelen, xlen, ylen, linbits, pairs)
    return result


def codewords(pairs):
    """Every codeword of a dist10 tree, as {bits: value}, walking it as
    huffman_decoder does."""
    words = {}

    def walk(point, bits):
        if len(bits) > 32:
            fail("a codeword of more than 32 bits")
        if pairs[point][0] == 0:
            words[bits] = pairs[point][1]
            return
        for bit in (0, 1):
            p = point
            while pairs[p][bit] >= 250:
                p += pairs[p][bit]
            walk(p + pairs[p][bit], bits + str(bit))

    if pairs:
        walk(0, "")
    return words


def dewindow(path):
    values = {}
    for index, value in re.findall(r"D\[\s*(\d+)\]=\s*(-?[0-9.]+)", path.read_text(encoding="latin-1")):
        values[int(index)] = float(value)
    if sorted(values) != list(range(512)):
        fail("the synthesis window is not D[0] to D[511]")
    window = []
    for i in range(512):
        units = values[i] * 65536
        if abs(units - round(units)) > 0.01:
            fail("D[%d] is not a whole multiple of 2^-16" % i)
        window.append(round(units))
    return window


# minimp3 --------------------------------------------------------------------


def minimp3_pair(tabs, offset, bits):
    """(x, y, length) minimp3 decodes from bits, a string of 0s and 1s at
    least 32 long, with table offset into tabs."""
    cache = int(bits[:32], 2)
    used = 0

    def peek(n):
        return int(bits[used : used + n].ljust(n, "0"), 2) if n else 0

    w = 5
    leaf = tabs[offset + peek(w)]
    while leaf < 0:
        used += w
        w = leaf & 7
        leaf = tabs[offset + peek(w) - (leaf >> 3)]
    used += leaf >> 8
    return leaf & 15, (leaf >> 4) & 15, used


def minimp3_quad(table, bits):
    cache = int(bits[:32], 2)
    leaf = table[cache >> 28]
    if not leaf & 8:
        leaf = table[(leaf >> 3) + (((cache << 4) & 0xFFFFFFFF) >> (32 - (leaf & 3)))]
    flags = leaf >> 4
    # minimp3's flags are v, w, x, y from the top bit down, as dist10's value.
    return flags, leaf & 7


# Sable ----------------------------------------------------------------------


def rows(values, per_line, form="%d"):
    text = [form % v for v in values]
    lines = []
    for at in range(0, len(text), per_line):
        lines.append("    " + ", ".join(text[at : at + per_line]) + ",")
    return "\n".join(lines)


def table(name, kind, values, per_line=16, form="%d", comment=None):
    head = "" if comment is None else "".join("/// " + line + "\n" if line else "///\n" for line in comment.split("\n"))
    return "%slet %s: %s[%d] = [\n%s\n]\n" % (head, name, kind, len(values), rows(values, per_line, form))


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    dist10 = pathlib.Path(sys.argv[1])
    decoder = dist10 / "lsf/decoder"
    minimp3 = pathlib.Path(sys.argv[2]).read_text(encoding="latin-1")
    decode_c = (decoder / "decode.c").read_text(encoding="latin-1")

    # Huffman trees.
    trees = huffdec(decoder / "tables/huffdec")
    if sorted(trees) != list(range(34)):
        fail("huffdec does not hold tables 0 to 33")
    tabs = c_array(minimp3, "tabs")
    tabindex = c_array(minimp3, "tabindex")
    tab32 = c_array(minimp3, "tab32")
    tab33 = c_array(minimp3, "tab33")
    linbits = c_array(minimp3, "g_linbits")
    checked = 0
    for number in range(34):
        treelen, xlen, ylen, bits, pairs = trees[number]
        words = codewords(pairs)
        if number < 32 and linbits[number] != bits:
            fail("table %d: linbits %d in dist10, %d in minimp3" % (number, bits, linbits[number]))
        if not words:
            if number not in (0, 4, 14):
                fail("table %d is empty" % number)
            continue
        kraft = sum(2.0 ** -len(w) for w in words)
        if kraft != 1.0:
            fail("table %d is not a complete code (Kraft sum %r)" % (number, kraft))
        for word, value in words.items():
            for pad in ("0" * 40, "1" * 40, "01" * 20):
                stream = word + pad
                if number < 32:
                    x, y, length = minimp3_pair(tabs, tabindex[number], stream)
                    if (x << 4 | y, length) != (value, len(word)):
                        fail("table %d, codeword %s: dist10 has %02x, minimp3 %x%x in %d bits" % (number, word, value, x, y, length))
                else:
                    flags, length = minimp3_quad(tab32 if number == 32 else tab33, stream)
                    if (flags, length) != (value, len(word)):
                        fail("table %d, codeword %s: dist10 has %x, minimp3 %x in %d bits" % (number, word, value, flags, length))
            checked += 1

    # Flattened: each node a pair of children, a child a node's index if not
    # negative, else a leaf -(1 + value). Each table's root, or -1.
    flat = []
    roots = []
    seen = {}
    for number in range(34):
        pairs = trees[number][4]
        if not pairs:
            roots.append(-1)
            continue
        if id(pairs) in seen:
            roots.append(seen[id(pairs)])
            continue
        start = len(flat) // 2

        def build(point):
            if pairs[point][0] == 0:
                return -(1 + pairs[point][1])
            at = len(flat) // 2
            flat.extend([0, 0])
            for bit in (0, 1):
                p = point
                while pairs[p][bit] >= 250:
                    p += pairs[p][bit]
                flat[2 * at + bit] = build(p + pairs[p][bit])
            return at

        root = build(0)
        if root != start:
            fail("table %d has a leaf for a root" % number)
        seen[id(pairs)] = start
        roots.append(start)
    if len(flat) // 2 > 32767:
        fail("the trees do not fit I16")
    # Two children to an I32, the 0 bit's in the low half: the compiler
    # takes a literal of fewer elements.
    packed = [(flat[2 * i] & 0xFFFF) | (flat[2 * i + 1] << 16) for i in range(len(flat) // 2)]

    # Scale factor bands: dist10's six (MPEG-2 22.05, 24, 16 kHz, then
    # MPEG-1 44.1, 48, 32 kHz), as Sable orders them: MPEG-1, MPEG-2, 2.5.
    bands = c_array(decode_c, "sfBandIndex")
    if len(bands) != 6 * 37:
        fail("sfBandIndex is not six sets of 23 and 14")
    long = [bands[37 * i : 37 * i + 23] for i in range(6)]
    for number, edge, wrong, right, why in ERRATA:
        if long[number][edge] != wrong:
            fail("the erratum in set %d no longer holds: dist10 has %d" % (number, long[number][edge]))
        long[number][edge] = right
        print("erratum: %d for %d, %s" % (right, wrong, why))
    short = [bands[37 * i + 23 : 37 * i + 37] for i in range(6)]
    scf_long = c_array(minimp3, "g_scf_long")
    scf_short = c_array(minimp3, "g_scf_short")
    scf_mixed = c_rows(minimp3, "g_scf_mixed")
    mp3_8k_long = [0]
    for width in scf_long[23:45]:
        mp3_8k_long.append(mp3_8k_long[-1] + width)
    mp3_8k_short = [0]
    for width in scf_short[40:79:3]:
        mp3_8k_short.append(mp3_8k_short[-1] + width)
    # Sable's rate index: MPEG-1 44.1, 48, 32; MPEG-2 22.05, 24, 16;
    # MPEG-2.5 11.025, 12, 8 kHz.
    sable_long = [long[3], long[4], long[5], long[0], long[1], long[2], long[0], long[0], mp3_8k_long]
    sable_short = [short[3], short[4], short[5], short[0], short[1], short[2], short[2], short[2], mp3_8k_short]
    # minimp3's row for each of Sable's rate indexes.
    minimp3_row = [5, 6, 7, 2, 3, 4, 0, 0, 1]

    def widths(bounds):
        return [bounds[i + 1] - bounds[i] for i in range(len(bounds) - 1)]

    def zeroed(row, length):
        end = row.index(0) if 0 in row else len(row)
        return row[:end]

    for rate in range(9):
        lb, sb = sable_long[rate], sable_short[rate]
        if lb[-1] != 576 or sb[-1] != 192 or len(lb) != 23 or len(sb) != 14:
            fail("rate %d: bands do not end at 576 and 192" % rate)
        row = minimp3_row[rate]
        if widths(lb) != zeroed(scf_long[23 * row : 23 * row + 23], 22):
            fail("rate %d: long bands differ from minimp3's" % rate)
        expected = [w for w in widths(sb) for _ in range(3)]
        if expected != zeroed(scf_short[40 * row : 40 * row + 40], 39):
            fail("rate %d: short bands differ from minimp3's" % rate)
        # Mixed blocks, as the decoder derives them: long bands to line 36,
        # then short windows from line 12, the band holding 12 cut there.
        mixed = []
        line = 0
        for w in widths(lb):
            if line >= 36:
                break
            mixed.append(w)
            line += w
        if line != 36:
            fail("rate %d: no long band ends at line 36" % rate)
        for i, w in enumerate(widths(sb)):
            start = sb[i]
            if start + w <= 12:
                continue
            cut = w - max(0, 12 - start)
            mixed.extend([cut] * 3)
        if mixed != zeroed(scf_mixed[row], 39):
            fail("rate %d: mixed bands differ from minimp3's: %r, %r" % (rate, mixed, zeroed(scf_mixed[row], 39)))

    # slen, pretab, the MPEG-2 partitions, the alias coefficients.
    slen = c_array(decode_c, "slen")
    scfc = c_array(minimp3, "g_scfc_decode")
    for i in range(16):
        if (slen[i], slen[16 + i]) != (scfc[i] >> 2, scfc[i] & 3):
            fail("slen for scalefac_compress %d differs from minimp3's" % i)
    pretab = c_array(decode_c, "pretab")
    preamp = c_array(minimp3, "g_preamp")
    if len(pretab) != 22 or pretab[11:21] != preamp or any(pretab[:11]) or pretab[21]:
        fail("pretab differs from minimp3's")
    blocks = c_array(decode_c, "nr_of_sfb_block")
    partitions = c_array(minimp3, "g_scf_partitions")
    # dist10's block types: long, short, mixed; minimp3's rows: long, mixed, short.
    for kind, row in ((0, 0), (1, 2), (2, 1)):
        for number in range(6):
            ours = blocks[12 * number + 4 * kind : 12 * number + 4 * kind + 4]
            theirs = partitions[28 * row + 4 + 4 * number : 28 * row + 8 + 4 * number]
            if ours != theirs:
                fail("MPEG-2 partition %d, block type %d differs from minimp3's" % (number, kind))
    ci = c_array(decode_c, "Ci")
    aa = c_array(minimp3, "g_aa")
    cs = [1 / math.sqrt(1 + c * c) for c in ci]
    ca = [c / math.sqrt(1 + c * c) for c in ci]
    for i in range(8):
        if abs(cs[i] - aa[i]) > 1e-7 or abs(-ca[i] - aa[8 + i]) > 1e-7:
            fail("alias coefficient %d differs from minimp3's" % i)

    # The synthesis window: minimp3 holds 240 of its values, reordered.
    window = dewindow(dist10 / "lsf/decoder/tables/dewindow")
    available = sorted(abs(v) for v in window)
    for v in c_array(minimp3, "g_win"):
        v = abs(int(v))
        lo, hi = 0, len(available)
        while lo < hi:
            mid = (lo + hi) // 2
            if available[mid] < v:
                lo = mid + 1
            else:
                hi = mid
        if lo == len(available) or available[lo] != v:
            fail("minimp3's synthesis window has %d, which D[] has not" % v)
        del available[lo]

    out = [
        "module Sable.Audio",
        "",
        "// MPEG audio Layer III's tables (ISO/IEC 11172-3 and 13818-3), generated by",
        "// tools/conformance/audio/mp3_tables.py from ISO's reference software, dist10,",
        "// and checked there against minimp3's. Not to be edited by hand.",
        "",
        table(
            "mp3HuffmanTree",
            "I32",
            packed,
            8,
            comment="The Huffman trees of tables 1 to 33, a node to an element: in its low 16\nbits the child for a 0 bit, in its high 16 for a 1, each signed, the index\nof the next node or a leaf -(1 + value), the value x << 4 | y, or\nv << 3 | w << 2 | x << 1 | y in tables 32 and 33.",
        ),
        table("mp3HuffmanRoot", "I16", roots, comment="Each table's root in the trees, or -1 where it has none."),
        table("mp3HuffmanLinbits", "U8", [trees[n][3] for n in range(32)], comment="How many bits each table's escape takes."),
        table(
            "mp3LongBands",
            "I16",
            [v for r in sable_long for v in r],
            23,
            comment="The long blocks' scale factor bands, 23 edges for each rate: MPEG-1 at\n44.1, 48 and 32 kHz, MPEG-2 at 22.05, 24 and 16, MPEG-2.5 at 11.025, 12 and 8.",
        ),
        table("mp3ShortBands", "I16", [v for r in sable_short for v in r], 14, comment="The short blocks' bands, 14 edges for each rate, as the long."),
        table("mp3Slen", "U8", slen, comment="MPEG-1's scale factor lengths: 16 for bands 0 to 10, then 16 for 11 to 20."),
        table("mp3Pretab", "U8", pretab, 22, comment="What preflag adds to each long band's scale factor."),
        table(
            "mp3Partitions",
            "U8",
            blocks,
            12,
            comment="MPEG-2's scale factor partitions: for each of six ways of reading them,\nand each of long, short and mixed blocks, four counts.",
        ),
        table("mp3AliasCs", "F32", cs, 8, "%.9g", comment="The alias reduction's butterflies, from Ci."),
        table("mp3AliasCa", "F32", ca, 8, "%.9g"),
        table("mp3SynthesisWindow", "I32", window, 16, comment="The synthesis window D, in units of 2^-16."),
    ]
    OUT.write_text("\n".join(out), encoding="utf-8", newline="\n")
    print("%d codewords of 31 tables, 9 rates' bands and the rest agree with minimp3; wrote %s" % (checked, OUT))


if __name__ == "__main__":
    main()
