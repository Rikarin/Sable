#!/usr/bin/env python3
"""Writes lib/Sable.Net.Http/HpackTables.sb: HPACK's static table and
Huffman code (RFC 7541, Appendices A and B), as Sable.Net.Http's HPACK
needs them.

    tools/hpack-tables.py <rfc7541.txt>

It reads the RFC's text, from https://www.rfc-editor.org/rfc/rfc7541.txt
(not committed; downloaded by hand), and checks what it reads: 61 entries
of the static table and 257 codes, the last EOS's, of 30 bits.

- hpackStaticNames, hpackStaticValues: the static table's entries, index 1
  at position 0.
- hpackHuffmanCodes: each symbol's code, aligned to the least significant
  bit; hpackHuffmanLengths: its length in bits. Symbol 256 is EOS.
- hpackHuffmanShort, hpackHuffmanLong, hpackHuffmanSorted: what decoding
  looks a code up in (decoding_tables).
"""

import argparse
import os
import re
import sys


def decoding_tables(codes):
    """The lines of the tables that decode the codes, each (symbol, code,
    length): that they are canonical, those of a length one after another in
    their symbols' order and after all shorter ones, is checked."""
    ordered = sorted(codes, key=lambda c: (c[2], c[0]))
    code, length = 0, ordered[0][2]
    for symbol, value, bits in ordered:
        code <<= bits - length
        length = bits
        if value != code:
            sys.exit(f"the code of symbol {symbol} is not canonical")
        code += 1

    short = [0] * 256
    for symbol, value, bits in codes:
        if bits <= 8:
            first = value << 8 - bits
            for i in range(first, first + (1 << 8 - bits)):
                short[i] = bits << 8 | symbol

    rows = []
    for bits in sorted({c[2] for c in codes if c[2] > 8}):
        at = [i for i, c in enumerate(ordered) if c[2] == bits]
        first = ordered[at[0]][1]
        rows.append((bits, first + len(at) << 32 - bits, at[0] - first))

    out = []
    out.append("/// What the next eight bits begin with: a code of up to eight, its length in")
    out.append("/// the high byte and its symbol in the low one; 0 for a longer one.")
    out.append("let hpackHuffmanShort: U16[] = [")
    for i in range(0, 256, 16):
        out.append("    " + " ".join(f"{n}," for n in short[i:i + 16]))
    out.append("]")
    out.append("")
    out.append("/// For each length of the longer codes, the shortest first, three numbers: the")
    out.append("/// length; what the next 32 bits are below, where they begin with a code no")
    out.append("/// longer; and what a code of it is added to for its place in")
    out.append("/// `hpackHuffmanSorted`.")
    out.append("let hpackHuffmanLong: Int[] = [")
    for bits, limit, delta in rows:
        out.append(f"    {bits}, 0x{limit:x}, {delta},")
    out.append("]")
    out.append("")
    out.append("/// The symbols in their codes' order.")
    out.append("let hpackHuffmanSorted: U16[] = [")
    for i in range(0, 257, 16):
        out.append("    " + " ".join(f"{s}," for s, _, _ in ordered[i:i + 16]))
    out.append("]")
    out.append("")
    return out


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("rfc", metavar="<rfc7541.txt>", help="the RFC's text")

    with open(parser.parse_args().rfc, encoding="utf-8") as f:
        text = f.read()

    static = []
    appendix = text[text.rindex("Appendix A.  Static Table Definition"):]
    for m in re.finditer(r"^\s+\| (\d+)\s+\| (\S+)\s+\| (.*?)\s*\|\s*$", appendix, re.M):
        static.append((int(m.group(1)), m.group(2), m.group(3).strip()))

    if [i for i, _, _ in static] != list(range(1, 62)):
        sys.exit("the static table is not entries 1 to 61")

    codes = []
    for m in re.finditer(r"^\s+(?:'.'|EOS)?\s*\(\s*(\d+)\)\s+\|[01|]+\s+([0-9a-f]+)\s+\[\s*(\d+)\]", text, re.M):
        codes.append((int(m.group(1)), int(m.group(2), 16), int(m.group(3))))

    if [s for s, _, _ in codes] != list(range(257)):
        sys.exit("the Huffman code is not symbols 0 to 256")

    if codes[256][1:] != (0x3FFFFFFF, 30):
        sys.exit("EOS is not 0x3fffffff of 30 bits")

    out = []
    out.append("module Sable.Net.Http")
    out.append("")
    out.append("// HPACK's static table and Huffman code (RFC 7541, Appendices A and B).")
    out.append("// Written by tools/hpack-tables.py from the RFC; do not edit.")
    out.append("")
    out.append("/// The static table's names, index 1 at position 0.")
    out.append("let hpackStaticNames: String[] = [")
    for _, name, _ in static:
        out.append(f'    "{name}",')
    out.append("]")
    out.append("")
    out.append("/// The static table's values, index 1 at position 0.")
    out.append("let hpackStaticValues: String[] = [")
    for _, _, value in static:
        out.append(f'    "{value}",')
    out.append("]")
    out.append("")
    out.append("/// Each symbol's code, aligned to the least significant bit; 256 is EOS.")
    out.append("let hpackHuffmanCodes: U32[] = [")
    for i in range(0, 257, 8):
        out.append("    " + " ".join(f"0x{c:x}," for _, c, _ in codes[i:i + 8]))
    out.append("]")
    out.append("")
    out.append("/// Each symbol's code's length in bits.")
    out.append("let hpackHuffmanLengths: U8[] = [")
    for i in range(0, 257, 16):
        out.append("    " + " ".join(f"{n}," for _, _, n in codes[i:i + 16]))
    out.append("]")
    out.append("")
    out += decoding_tables(codes)

    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    path = os.path.join(root, "lib", "Sable.Net.Http", "HpackTables.sb")
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(out))


if __name__ == "__main__":
    main()
