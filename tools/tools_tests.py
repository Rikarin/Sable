#!/usr/bin/env python3
"""Tests of the scripts that run the tests, with no `sable`: what
tools/library-tests.py leaves out.

    python -I tools/tools_tests.py
"""

import importlib.util
import os
import sys
import tempfile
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


if __name__ == "__main__":
    unittest.main()
