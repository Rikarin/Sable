#!/usr/bin/env python3
"""Writes lib/Sable.Net.Http/QpackTables.sb: QPACK's static table (RFC 9204,
Appendix A), as Sable.Net.Http's QPACK needs it. Its Huffman code is
HPACK's (tools/hpack-tables.py).

    tools/qpack-tables.py <rfc9204.txt>

It reads the RFC's text, from https://www.rfc-editor.org/rfc/rfc9204.txt
(not committed; downloaded by hand), and checks what it reads: entries 0 to
98. A value the RFC's table wraps is joined with a space, but after a '-'
or a '/', where the RFC broke a word.

- qpackStaticNames, qpackStaticValues: the static table's entries, index 0
  at position 0.
"""

import argparse
import os
import re
import sys


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("rfc", metavar="<rfc9204.txt>", help="the RFC's text")

    with open(parser.parse_args().rfc, encoding="utf-8") as f:
        text = f.read()

    appendix = text[text.rindex("Appendix A.  Static Table"):]
    appendix = appendix[:appendix.index("Table 4: Static Table")]
    static = []
    for m in re.finditer(r"^\s+\| (\d*)\s*\| (.*?)\s*\| (.*?)\s*\|\s*$", appendix, re.M):
        index, name, value = m.group(1), m.group(2).strip(), m.group(3).strip()
        if index == "Index":
            continue

        if index == "":
            if not static:
                sys.exit("a row goes on before the first")

            i, n, v = static[-1]
            joiner = "" if v.endswith("-") or v.endswith("/") else " "
            static[-1] = (i, n + name, v + joiner + value)
            continue

        static.append((int(index), name, value))

    if [i for i, _, _ in static] != list(range(99)):
        sys.exit("the static table is not entries 0 to 98")

    out = []
    out.append("module Sable.Net.Http")
    out.append("")
    out.append("// QPACK's static table (RFC 9204, Appendix A).")
    out.append("// Written by tools/qpack-tables.py from the RFC; do not edit.")
    out.append("")
    out.append("/// The static table's names, index 0 at position 0.")
    out.append("let qpackStaticNames: String[] = [")
    for _, name, _ in static:
        out.append(f'    "{name}",')
    out.append("]")
    out.append("")
    out.append("/// The static table's values, index 0 at position 0.")
    out.append("let qpackStaticValues: String[] = [")
    for _, _, value in static:
        out.append(f'    "{value}",')
    out.append("]")
    out.append("")

    root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    path = os.path.join(root, "lib", "Sable.Net.Http", "QpackTables.sb")
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(out))

    print(f"wrote {path}: {len(static)} entries")


if __name__ == "__main__":
    main()
