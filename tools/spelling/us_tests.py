#!/usr/bin/env python3
"""Tests of us.py and respell.py, which tools/tools_tests.py runs with the
other tools'.

    python -I tools/spelling/us_tests.py
"""

import importlib.util
import os
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
SPEC = importlib.util.spec_from_file_location("us", os.path.join(HERE, "us.py"))
us = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(us)


def in_us(text, path="lib/a.sb"):
    return us.respelled_text(path, text)


class USSpelling(unittest.TestCase):
    def test_a_word_is_found_in_a_name_and_keeps_its_case(self):
        for british, american in [
            ("isCancelled", "isCanceled"), ("colour_count", "color_count"), ("SABLE_OPTIMISED", "SABLE_OPTIMIZED"), ("JpegColour", "JpegColor"),
            ("SIMDVectorised", "SIMDVectorized"), ("unspecialised", "unspecialized"), ("Initialisers", "Initializers"), ("greyLevel", "grayLevel"),
            ("Devirtualise.sb", "Devirtualize.sb"), ("millimetres", "millimeters"), ("fulfil", "fulfill"), ("misspelt", "misspelled"), ("5 per cent", "5 percent"),
            ("tunnelled, modelling, labeller", "tunneled, modeling, labeler"), ("centred on the centre", "centered on the center"), ("analysed", "analyzed"), ("colourise", "colorize"),
        ]:
            self.assertEqual(in_us(british), american)

    def test_a_word_that_is_right_stays(self):
        for word in ["precise", "raised", "exercise", "promise", "advertised", "otherwise", "likewise", "noise", "surprised", "madvise", "four", "hour", "contour",
                     "cancellation", "cancellable", "controlled", "installed", "called", "enrolled", "fulfilled", "analyses", "towards", "dialogue",
                     "sameTree", "unmetRequirement", "genres", "programmer", "programmed", "realIsEqual", "unitIsEven", "kerberos", "spelter", "discs", "emphasis"]:
            self.assertEqual(in_us(word), word)
        for word in """advertise advise appraise apprise arise bruise chastise chemise circumcise clockwise comprise compromise concise cruise demise
                       despise devise disguise elementwise enterprise excise exercise expertise franchise guise improvise incise liaise merchandise
                       noise paradise poise praise precise premise promise raise reprise revise supervise surmise surprise televise tortoise
                       treatise turquoise valise wise""".split():
            for form in [word, word + "d", word + "s", word[:-1] + "ing", word[:-1] + "able", word[:-1] + "er"]:
                self.assertEqual(in_us(form), form)

    def test_an_escape_s_letter_is_no_part_of_the_word(self):
        self.assertEqual(in_us(r'"\ncancelled\tcolours\nnormal"'), r'"\ncanceled\tcolors\nnormal"')

    def test_analyses_is_a_verb_only_after_what_does_it(self):
        self.assertEqual(in_us("the server analyses the file"), "the server analyzes the file")
        self.assertEqual(in_us("the analyses the server keeps"), "the analyses the server keeps")

    def test_what_is_from_outside_stays(self):
        for path, text in [
            (".github/workflows/ci.yml", "if: ${{ !cancelled() }}"), ("lib/Sable.Drawing/Color+Named.sb", '"darkslategrey", "grey"'),
            ("docs/a.md", "`RequestCancelled`"), ("lib/a.sb", '"CANCELLED" H3_REQUEST_CANCELLED'), ("lib/a.sb", "America/Coral_Harbour"),
            ("tests/lib/Sable.Text/ucd/a.txt", "IDEOGRAPH CENTRE"), ("tests/lib/Sable.Drawing/svg/a.svg", 'fill="grey"'),
        ]:
            self.assertEqual(in_us(text, path), text)
        self.assertEqual(in_us("the job is cancelled", ".github/workflows/ci.yml"), "the job is canceled")

    def test_what_the_pinned_release_finds_by_its_spelling_stays_where_it_builds(self):
        self.assertEqual(in_us("@vectorised // vectorised"), "@vectorised // vectorized")
        self.assertEqual(in_us("@vectorised", "tests/compiler/codegen/a.sb"), "@vectorized")
        self.assertEqual(in_us("sable_task_is_cancelled(cancelled)", "runtime/tasks.c"), "sable_task_is_cancelled(canceled)")

    def test_each_exception_has_a_reason_and_compiles(self):
        for where, _, why in us.EXCEPTIONS:
            self.assertTrue(where and why)

    def test_doing_it_twice_changes_nothing_more(self):
        words = [form for stem in us.ISE for form in (stem + "ise", stem + "isation", stem + "isers")] + [s + "ysed" for s in us.YSE] + [*us.INSIDE, *us.WHOLE]
        once = in_us(" ".join(words))
        self.assertEqual(in_us(once), once)
        for british, american in zip(words, once.split(" ")):
            self.assertNotEqual(british, american)

    def test_bytes_that_are_no_text_and_line_endings_stay(self):
        for data in [b"colour\0", b"colour \xff", b""]:
            self.assertEqual(us.respelled_bytes("a", data), data)
        self.assertEqual(us.respelled_bytes("a", b"colour\r\ngrey\n"), b"color\r\ngray\n")

    @staticmethod
    def git(*arguments, where):
        settings = ["-c", "user.name=a", "-c", "user.email=a@example.com", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false"]
        return subprocess.run(["git", *settings, *arguments], cwd=where, check=True, capture_output=True, encoding="utf-8").stdout

    @staticmethod
    def run_tool(name, *arguments, where):
        return subprocess.run([sys.executable, "-I", "-X", "utf8", os.path.join(HERE, name), *arguments], cwd=where, capture_output=True, encoding="utf-8")

    def commit(self, where, message, **files):
        for name, text in files.items():
            with open(os.path.join(where, name), "w", encoding="utf-8", newline="") as file:
                file.write(text)
        self.git("add", "-A", where=where)
        self.git("commit", "-q", "-m", message, where=where)

    def test_a_repository_is_checked_respelled_and_renamed(self):
        with tempfile.TemporaryDirectory() as root:
            self.git("init", "-q", where=root)
            self.commit(root, "first", colour="grey\n", other="gray\n")
            checked = self.run_tool("us.py", "--check", where=root)
            self.assertEqual(checked.returncode, 1)
            self.assertEqual(checked.stdout, "colour:1: 'grey' is 'gray' in US spelling\ncolour: the file is 'color' in US spelling\n")
            self.assertEqual(self.run_tool("us.py", "--names", where=root).stdout, "colour\tcolor\n")
            self.assertEqual(self.run_tool("us.py", "--write", where=root).returncode, 0)
            self.assertEqual(self.git("ls-files", where=root), "color\nother\n")
            self.assertEqual(self.run_tool("us.py", "--check", where=root).returncode, 0)

    def test_two_files_never_become_one(self):
        with tempfile.TemporaryDirectory() as root:
            self.git("init", "-q", where=root)
            self.commit(root, "first", colour="a", color="b")
            done = self.run_tool("us.py", "--write", where=root)
            self.assertNotEqual(done.returncode, 0)
            self.assertIn("colour would become color, which there is already", done.stderr)

    def test_a_branch_respelled_goes_onto_a_history_respelled(self):
        with tempfile.TemporaryDirectory() as root:
            self.git("init", "-q", "-b", "main", where=root)
            lines = [f"colour {n}\n" for n in range(9)]
            self.commit(root, "first", colour="".join(lines))
            self.git("checkout", "-q", "-b", "branch", where=root)
            self.commit(root, "second", colour="".join(lines[:4] + ["the centre\n"] + lines[5:]))
            self.commit(root, "third", grey="labelled\n")
            self.git("checkout", "-q", "main", where=root)
            self.commit(root, "other", colour="".join(lines[:8] + ["the neighbours\n"]))
            self.run_tool("us.py", "--write", where=root)
            self.commit(root, "respelled")

            done = self.run_tool("respell.py", "main~2", "branch", where=root)
            self.assertEqual(done.returncode, 0, done.stderr)
            self.git(*done.stdout.split()[1:], where=root)
            self.assertEqual(self.git("ls-files", where=root), "color\ngray\n")
            with open(os.path.join(root, "color"), encoding="utf-8") as file:
                text = file.read()
            self.assertIn("the center\n", text)
            self.assertIn("the neighbors\n", text)
            self.assertEqual(self.git("log", "-3", "--format=%s", where=root), "third\nsecond\nrespelled\n")


if __name__ == "__main__":
    unittest.main()
