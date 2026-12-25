#!/usr/bin/env python3
"""Tests of the scripts that run the tests, with no `sable`: what
tools/library-tests.py leaves out, and how it stops what hangs.

    python -I tools/tools_tests.py
"""

import contextlib
import importlib.util
import io
import os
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


if __name__ == "__main__":
    unittest.main()
