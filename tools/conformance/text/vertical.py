#!/usr/bin/env python3
"""Sable.Text's Vertical_Orientation against the Unicode Character
Database's file.

    python3 -I tools/conformance/text/vertical.py <data>

<data> holds VerticalOrientation.txt of Unicode 16.0.0, from
https://www.unicode.org/Public/16.0.0/ucd/ (SHA-256 checked below). Every
code point but the surrogates must have the value the file gives it (R
where it gives none, as its @missing line says). vertical.sb answers, built
from this repository's library."""

import hashlib
import pathlib
import subprocess
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, build, parser

SHA256 = "24ac1474554eb55c85ace5c16d551535a8c52cdc2f4c13cf68c3839214339bbe"


def expected(path):
    """Every code point's Vertical_Orientation, as the file writes it."""
    values = ["R"] * 0x110000
    for line in path.read_text(encoding="utf-8").split("\n"):
        line = line.split("#", 1)[0].strip()
        if not line:
            continue
        field, value = (f.strip() for f in line.split(";"))
        low, _, high = field.partition("..")
        low, high = int(low, 16), int(high or low, 16)
        values[low:high + 1] = [value] * (high - low + 1)
    return values


def main():
    arguments = parser(__doc__)
    arguments.add_argument("data", type=pathlib.Path, help="where VerticalOrientation.txt is")
    path = arguments.parse_args().data / "VerticalOrientation.txt"
    digest = hashlib.sha256(path.read_bytes()).hexdigest()
    if digest != SHA256:
        sys.exit(f"{path}: SHA-256 {digest}, not Unicode 16.0.0's {SHA256}")
    wanted = expected(path)
    program = build(pathlib.Path(__file__).with_name("vertical.sb"))
    lines = subprocess.run([str(program)], stdout=subprocess.PIPE, check=True).stdout.decode().split("\n")[:-1]
    starts = [(int(first), value) for first, value in (line.split(";") for line in lines)]
    tally = Tally()
    for k, (first, value) in enumerate(starts):
        end = starts[k + 1][0] if k + 1 < len(starts) else 0x110000
        for c in range(first, end):
            if 0xD800 <= c < 0xE000:
                continue
            tally.check("Vertical_Orientation", value == wanted[c], f"U+{c:04X}: {value} for {wanted[c]}")
    tally.finish()


if __name__ == "__main__":
    main()
