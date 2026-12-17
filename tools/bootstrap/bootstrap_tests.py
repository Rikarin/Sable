#!/usr/bin/env python3
"""Tests of bootstrap.py's comparison of two programs: which differences in
the branch islands of Apple's linker are none (islands_alone, #1133).

    python -I tools/bootstrap/bootstrap_tests.py
"""

import importlib.util
import os
import struct
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("bootstrap", os.path.join(HERE, "bootstrap.py"))
bootstrap = importlib.util.module_from_spec(spec)
spec.loader.exec_module(bootstrap)

BASE = 0x100000000
TEXT = 0x400
# Two functions, then 'nop's, then two islands, as offsets in the code.
FUNCTIONS = {"_f": 0x40, "_g": 0x60}
ISLANDS = [0x80, 0x84]
NOP = 0xd503201f


def branch(start, to, link=False):
    return (0x94000000 if link else 0x14000000) | ((to - start) // 4 & 0x3ffffff)


def program(order, calls=("_f", "_g"), uuid=1, constant=7, lead=None, nop=NOP):
    """A Mach-O whose code calls each of 'calls' by an island, the islands in
    the order given; 'lead' is where the islands lead, by default where
    their names say."""
    code = [nop] * 40
    lead = lead or {name: FUNCTIONS[name] for name in order}
    at = dict(zip(order, ISLANDS))
    for i, name in enumerate(calls):
        code[i] = branch(4 * i, at[name], link=True)
    for name in order:
        code[at[name] // 4] = branch(at[name], lead[name])
    text = struct.pack("<40I", *code) + struct.pack("<I", constant)

    names, symbols = b"\0", b""
    entries = [(name, offset) for name, offset in FUNCTIONS.items()] + [(f"{name}.island", at[name]) for name in order]
    for name, offset in entries:
        symbols += struct.pack("<IBBHQ", len(names), 0xe, 1, 0, BASE + TEXT + offset)
        names += name.encode() + b"\0"
    symoff = TEXT + len(text)
    sections = b"".join(struct.pack("<16s16sQQIIIIIIII", name, b"__TEXT", BASE + offset, size, offset, 2, 0, 0, 0, 0, 0, 0)
                        for name, offset, size in ((b"__text", TEXT, 160), (b"__const", TEXT + 160, 4)))
    end = symoff + len(symbols) + len(names)
    commands = [
        struct.pack("<II16sQQQQIIII", 0x19, 72 + len(sections), b"__TEXT", BASE, end, 0, end, 5, 5, 2, 0) + sections,
        struct.pack("<II16s", 0x1b, 24, bytes([uuid]) * 16),
        struct.pack("<IIIIII", 0x2, 24, symoff, len(entries), symoff + len(symbols), len(names)),
    ]
    raw = b"".join(commands)
    header = struct.pack("<IIIIIIII", 0xfeedfacf, 0x100000c, 0, 2, len(commands), len(raw), 0, 0)
    return (header + raw).ljust(TEXT, b"\0") + text + symbols + names


class IslandsAlone(unittest.TestCase):
    def compare(self, first, second, objects=(b"o", b"o")):
        with tempfile.TemporaryDirectory() as directory:
            paths = []
            for i, data in enumerate((first, second)):
                beside = os.path.join(directory, str(i))
                os.makedirs(beside)
                paths.append(os.path.join(beside, "sable"))
                with open(paths[-1], "wb") as file:
                    file.write(data)
                if objects[i] is not None:
                    os.makedirs(os.path.join(beside, "objects"))
                    with open(os.path.join(beside, "objects", "a.o"), "wb") as file:
                        file.write(objects[i])
            self.assertIsNotNone(bootstrap.same_program(*paths))
            return bootstrap.islands_alone(*paths)

    def test_islands_in_another_order_are_the_same_program(self):
        self.assertIsNone(self.compare(program(["_f", "_g"]), program(["_g", "_f"], uuid=2)))

    def test_a_call_of_another_function_is_a_difference(self):
        self.assertIn("the code differs", self.compare(program(["_f", "_g"]), program(["_g", "_f"], calls=("_g", "_f"), uuid=2)))
        self.assertIn("the code differs", self.compare(program(["_f", "_g"]), program(["_f", "_g"], calls=("_f", "_f"))))

    def test_an_island_that_leads_elsewhere_is_a_difference(self):
        self.assertIn("islands", self.compare(program(["_f", "_g"]), program(["_g", "_f"], lead={"_f": 0x40, "_g": 0x40})))

    def test_other_code_is_a_difference(self):
        self.assertIn("the code differs", self.compare(program(["_f", "_g"]), program(["_g", "_f"], nop=NOP + 1)))

    def test_other_data_is_a_difference(self):
        self.assertIn("more than the code", self.compare(program(["_f", "_g"]), program(["_g", "_f"], constant=8)))

    def test_the_objects_have_to_be_there_and_the_same(self):
        programs = program(["_f", "_g"]), program(["_g", "_f"])
        self.assertIn("a.o differs", self.compare(*programs, objects=(b"o", b"p")))
        self.assertIn("no objects", self.compare(*programs, objects=(b"o", None)))


if __name__ == "__main__":
    unittest.main()
