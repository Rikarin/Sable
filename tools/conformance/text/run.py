#!/usr/bin/env python3
"""Sable.Text's bidirectional algorithm against the Unicode Character
Database's conformance tests of UAX #9.

    python3 -I tools/conformance/text/run.py <data> [--subset]

<data> holds BidiTest.txt and BidiCharacterTest.txt of Unicode 16.0.0
(README.md says where from). Every case of both is asked of BidiParagraph:
BidiCharacterTest.txt's as they are, BidiTest.txt's of Bidi_Class values
as text of a scalar of each class (none of them a bracket), at each
paragraph level its bitset names (auto, left to right, right to left). Each
must give the levels, after L1, of a line of the whole paragraph ('x' for
what X9 removes) and the order the scalars are shown in; BidiCharacterTest's
also the paragraph's level.

--subset writes the committed subset, tests/lib/Sable.Text/ucd/BidiTest.txt
and BidiCharacterTest.txt, which BidiTests.sb reads: every case of
BidiCharacterTest.txt's sections before its permutations, a case in every
60 of those, and a case in every 400 of BidiTest.txt with
its @Levels and @Reorder lines, each file headed by the original's."""

import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import ROOT, Tally, ask, build, parser

# A scalar of each Bidi_Class, for BidiTest.txt: none is a bracket.
SCALARS = {
    "L": 0x61, "R": 0x5D0, "AL": 0x627, "EN": 0x31, "ES": 0x2B, "ET": 0x24, "AN": 0x660,
    "CS": 0x2C, "NSM": 0x300, "BN": 0xAD, "B": 0x2029, "S": 0x09, "WS": 0x20, "ON": 0x21,
    "LRE": 0x202A, "LRO": 0x202D, "RLE": 0x202B, "RLO": 0x202E, "PDF": 0x202C,
    "LRI": 0x2066, "RLI": 0x2067, "FSI": 0x2068, "PDI": 0x2069,
}
# BidiTest.txt's bitset: auto, left to right, right to left.
DIRECTIONS = [(1, "2"), (2, "0"), (4, "1")]


def header(lines):
    """The comment lines a file starts with."""
    head = []
    for line in lines:
        if not line.startswith("#"):
            break
        head.append(line)
    return head


def bidi_test(lines):
    """BidiTest.txt's cases: (line, direction, classes, levels, order)."""
    levels, order = [], []
    for number, line in enumerate(lines, 1):
        data = line.split("#", 1)[0].strip()
        if not data:
            continue
        if data.startswith("@Levels:"):
            levels = data[len("@Levels:"):].split()
        elif data.startswith("@Reorder:"):
            order = data[len("@Reorder:"):].split()
        elif not data.startswith("@"):
            classes, bits = data.split(";")
            for bit, direction in DIRECTIONS:
                if int(bits, 16) & bit:
                    yield number, direction, classes.split(), levels, order


def character_test(lines):
    """BidiCharacterTest.txt's cases: (line, direction, scalars, level, levels, order)."""
    for number, line in enumerate(lines, 1):
        data = line.split("#", 1)[0].strip()
        if not data:
            continue
        scalars, direction, level, levels, order = data.split(";")
        yield number, direction.strip(), scalars.split(), level.strip(), levels.split(), order.split()


def subset(bidi, character):
    out = ROOT / "tests/lib/Sable.Text/ucd"
    note = "# A subset of this file, made by tools/conformance/text/run.py --subset."
    kept = [note] + header(bidi)
    data = 0
    current = {"@Levels:": None, "@Reorder:": None}
    written = dict(current)
    for line in bidi[len(kept) - 1:]:
        if line.startswith("@"):
            for name in current:
                if line.startswith(name):
                    current[name] = line
            continue
        if line.startswith("#") or not line.strip():
            continue
        data += 1
        if data % 400 == 1:
            for name in current:
                if current[name] != written[name]:
                    kept.append(current[name])
                    written[name] = current[name]
            kept.append(line)
    (out / "BidiTest.txt").write_text("\n".join(kept) + "\n", encoding="utf-8", newline="\n")
    kept = [note] + header(character)
    generated = False
    data = 0
    for line in character[len(kept) - 1:]:
        if line.startswith("#"):
            # The sections of chosen cases come first; the permutations
            # after them are many and alike.
            generated = generated or line.startswith("# Permutations")
            continue
        if not line.strip():
            continue
        data += 1
        if not generated or data % 60 == 1:
            kept.append(line)
    (out / "BidiCharacterTest.txt").write_text("\n".join(kept) + "\n", encoding="utf-8", newline="\n")
    print(f"wrote {out}/BidiTest.txt and BidiCharacterTest.txt")


def main():
    arguments = parser(__doc__)
    arguments.add_argument("data", type=pathlib.Path, help="where BidiTest.txt and BidiCharacterTest.txt are")
    arguments.add_argument("--subset", action="store_true", help="write the committed subset")
    options = arguments.parse_args()
    data = options.data
    bidi = (data / "BidiTest.txt").read_text(encoding="utf-8").split("\n")
    character = (data / "BidiCharacterTest.txt").read_text(encoding="utf-8").split("\n")
    if options.subset:
        subset(bidi, character)
        return
    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    tally = Tally()

    cases = list(bidi_test(bidi))
    questions = [direction + " " + " ".join(f"{SCALARS[c]:X}" for c in classes)
                 for _, direction, classes, _, _ in cases]
    for (number, direction, classes, levels, order), got in zip(cases, ask(program, questions)):
        _, got_levels, got_order = got.split(";")
        passed = got_levels.split() == levels and got_order.split() == order
        tally.check("BidiTest", passed, f"line {number}, direction {direction}, {' '.join(classes)}: "
                    f"levels {got_levels} for {' '.join(levels)}, order {got_order} for {' '.join(order)}")

    cases = list(character_test(character))
    questions = [direction + " " + " ".join(scalars) for _, direction, scalars, _, _, _ in cases]
    for (number, direction, scalars, level, levels, order), got in zip(cases, ask(program, questions)):
        got_level, got_levels, got_order = got.split(";")
        passed = got_level == level and got_levels.split() == levels and got_order.split() == order
        tally.check("BidiCharacterTest", passed, f"line {number}: level {got_level} for {level}, "
                    f"levels {got_levels} for {' '.join(levels)}, order {got_order} for {' '.join(order)}")
    tally.finish()


if __name__ == "__main__":
    main()
