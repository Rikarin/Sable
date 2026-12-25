#!/usr/bin/env python3
"""Tests of the scripts that run the tests, with no `sable`: what
tools/library-tests.py leaves out, and how it stops what hangs; and what
tools/conformance/drawing/run.py makes of a TIFF too large for its reader.

    python -I tools/tools_tests.py
"""

import contextlib
import importlib.util
import io
import os
import pathlib
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))


def load(path):
    """A script of tools/ as a module, whatever its file is called."""
    name = os.path.splitext(os.path.basename(path))[0].replace("-", "_")
    spec = importlib.util.spec_from_file_location(name, os.path.join(HERE, path))
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    spec.loader.exec_module(module)
    return module


library_tests = load("library-tests.py")


class WhatTheLibrarysTestsLeaveOut(unittest.TestCase):
    def test_a_module_is_skipped_for_want_of_tests_only_while_it_has_none(self):
        with tempfile.TemporaryDirectory() as root, mock.patch.object(library_tests, "ROOT", root):
            tests = os.path.join(root, "tests", "lib", "Sable.New")
            self.assertEqual(library_tests.skipped("Sable.New:default"), "no tests in tests/lib/Sable.New yet")
            self.assertIsNone(library_tests.skipped("Sable.New:doc"))
            os.makedirs(tests)
            self.assertIsNotNone(library_tests.skipped("Sable.New:default"))
            with open(os.path.join(tests, "NewTests.sb"), "w", encoding="utf-8"):
                pass
            self.assertIsNone(library_tests.skipped("Sable.New:default"))

    def test_the_generators_tests_are_run(self):
        self.assertEqual(library_tests.skips("Sable.Generators:default"), [])


# A `sable` whose `test` of one module says a line, starts a process that
# holds its output and says its own number, and hangs with it.
HANGING = """
import subprocess, sys, time
if "tests/lib/Sable.Core" not in sys.argv:
    print("test result: ok. 1 passed", flush=True)
    sys.exit(0)
child = subprocess.Popen([sys.executable, "-I", "-c", "import time; time.sleep(600)"])
print(f"started {child.pid}", flush=True)
time.sleep(600)
"""


def runs(pid):
    if os.name == "nt":
        listed = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH", "/FO", "CSV"], capture_output=True, text=True).stdout
        return f'"{pid}"' in listed
    # One that has ended and that nobody has waited for yet is no longer run.
    state = subprocess.run(["ps", "-o", "stat=", "-p", str(pid)], capture_output=True, text=True).stdout.strip()
    return state != "" and not state.startswith("Z")


class AUnitThatHangs(unittest.TestCase):
    def test_it_is_stopped_with_what_it_started_and_the_next_unit_runs(self):
        said = io.TextIOWrapper(io.BytesIO(), encoding="utf-8")
        with tempfile.TemporaryDirectory() as scratch:
            sable = os.path.join(scratch, "sable.py")
            with open(sable, "w", encoding="utf-8") as f:
                f.write(HANGING)
            runner = " ".join(f"'{part}'" for part in (sys.executable, "-I", sable))
            # Long enough for the two to have started, on a slow machine too.
            with mock.patch.object(library_tests, "LIMIT", 10), contextlib.redirect_stdout(said):
                status = library_tests.main(["--sable", runner, "--modes", "default", "Sable.Core", "Sable.Text"])
        said.seek(0)
        text = said.read()
        self.assertEqual(status, 1)
        self.assertIn("FAIL Sable.Core:default", text)
        self.assertIn("(stopped after 10 seconds)", text)
        self.assertIn("ok   Sable.Text:default", text)
        child = int(text.split("started ")[1].split()[0])
        for _ in range(50):  # the system may take a moment to end it
            if not runs(child):
                break
            time.sleep(0.1)
        self.assertFalse(runs(child))


class ATiffTooLargeForTheReader(unittest.TestCase):
    """drawing/run.py's tally of one, by Sable's answer and by whether
    tiff2rgba reads it, None where it is not on PATH."""

    @classmethod
    def setUpClass(cls):
        cls.drawing = load("conformance/drawing/run.py")

    def tallied(self, reply, tiff2rgba, extra=()):
        # An IFD of a width of 2000 and a height of 1000, and no more: neither
        # the reader nor the stand-in for tiff2rgba gets to its pixels.
        tags = [(256, 2000), (257, 1000), *extra]
        image = b"II*\0" + struct.pack("<IH", 8, len(tags)) + b"".join(struct.pack("<HHII", tag, 4, 1, value) for tag, value in tags) + bytes(4)
        # What tiff2rgba writes, and Sable: one white pixel.
        written = b"II*\0" + struct.pack("<IH", 12, 2) + b"".join(struct.pack("<HHII", tag, 4, 1, value) for tag, value in ((273, 8), (279, 4))) + bytes(4)
        written = written[:8] + b"\xff" * 4 + written[8:]

        def run(command, **_):
            self.assertEqual(command[0], "tiff2rgba")
            if tiff2rgba:
                pathlib.Path(command[-1]).write_bytes(written)
            return subprocess.CompletedProcess(command, 0 if tiff2rgba else 1)

        tally = self.drawing.Tally()
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(io.StringIO()), \
                mock.patch.object(self.drawing, "ask", lambda *_: [reply]), \
                mock.patch.object(self.drawing.subprocess, "run", run), \
                mock.patch.object(self.drawing.shutil, "which", lambda name: name if name == "tiff2rgba" and tiff2rgba is not None else None):
            data = pathlib.Path(directory)
            (data / "large.tif").write_bytes(image)
            (data / "large.rgba16").write_bytes(b"\xff" * 8)
            self.drawing.tiff("answer", data, tally, data)
        return [(passed, failed, sum(skipped.values())) for passed, failed, skipped in
                (tally.part("TIFF libtiff images"), tally.part("TIFF against tiff2rgba"))]

    def test_refused_by_sable_alone_is_a_failure(self):
        self.assertEqual(self.tallied("error ImageError.Truncated", True), [(0, 1, 0), (0, 0, 0)])

    def test_refused_by_both_passes(self):
        self.assertEqual(self.tallied("error ImageError.Truncated", False), [(1, 0, 0), (0, 0, 0)])

    def test_refused_with_nothing_to_ask_is_skipped(self):
        self.assertEqual(self.tallied("error ImageError.Truncated", None), [(0, 0, 1), (0, 0, 0)])

    def test_one_that_does_not_come_back_the_same_is_a_failure_always(self):
        for tiff2rgba in (True, False, None):
            self.assertEqual(self.tallied("other when encoded as TIFF", tiff2rgba), [(0, 1, 0), (0, 0, 0)])

    def test_one_that_is_compared_is_not_skipped(self):
        self.assertEqual(self.tallied("1 2000x1000", True), [(0, 0, 0), (1, 0, 0)])

    def test_one_that_nothing_compares_is_skipped(self):
        self.assertEqual(self.tallied("1 2000x1000", None), [(0, 0, 1), (0, 0, 1)])
        self.assertEqual(self.tallied("1 2000x1000", True, extra=[(338, 1)]), [(0, 0, 1), (0, 0, 0)])


if __name__ == "__main__":
    unittest.main()
