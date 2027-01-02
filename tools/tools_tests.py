#!/usr/bin/env python3
"""Tests of the scripts that run the tests, with no `sable`: what
tools/library-tests.py leaves out, how it stops what hangs, and what it makes
of a unit with no tests; what tools/check-jobs.py refuses and finds different; and what
tools/conformance/drawing/run.py makes of a TIFF too large for its reader, and
of a WebP by what decodes its reference;
what tools/affected-tests.py plans and runs; what
tools/selfhost/baseline.py --hold compares, and what it takes no times of; which answers of a language server
tools/lsp-bench.py takes no times of; what tools/ci/select.py runs a change
on; what tools/process_tree.py ends; how tools/compiler-tests.py sends a console event, and makes the edits of a language server; how tools/spelling/ respells files and
a branch's commits; what tools/conformance/grpc/run.py makes of a client that ends early or not at all; how
tools/conformance/common.py starts and stops a server; what
tools/conformance/otel/run.py reads of a collector's log; what
tools/conformance/http/run.py makes of a report with nothing in it; which events
tools/conformance/clef/run.py takes for its own; which generators
tools/conformance/random/run.py passes;
where tools/conformance/pkcs12/make.py runs OpenSSL;
what tools/conformance/quic/run.py reads of its cases, and results.py of a measurement;
what tools/conformance/publickey/run.py says of a type of test it does not know;
what tools/conformance/compression/run.py makes of a compressor that fails, and
of a file whose bytes no command says, and
the conformance scripts of data that is not there;
what tools/bench/compare.py makes of a time the system measures as 0, and what
fails its comparison with a base; where tools/conformance/jsonschema/run.py
finds its suite's tests; where tools/bench/arc_overhead.py finds
nothing to measure; which text the scripts of tools/ read or write in the
system's encoding; which programs of tools/ and examples/ the lint test names; which thresholds
tools/stdlib-coverage.sh asks to be raised; what
tools/bench/sizes.py reads of a program's file, and which growth it fails; and
which files tools/fetching.py takes, and that each script's download has a
time limit.

And what the table generators and the conformance scripts do with a wrong
argument, a missing file and malformed data; which lists of tools/ci/select.py
ci.yml has too; what the shell scripts (sable-executable.sh, generate.sh of
examples/vulkan, concurrency.sh, apk.sh, install.sh) and install.ps1 do, with
stand-ins for what they run; what tools/release/notes.py,
tools/incremental/genworkspace.py and tools/startup/spawn.c make of what they
are given.

    python -I tools/tools_tests.py
"""

import sys

# The scripts are written for the Python CONTRIBUTING.md asks for: on an older
# one some of these tests fail for what it lacks, not for what a script does.
OLDEST = (3, 12)
if sys.version_info < OLDEST:
    sys.exit(f"tools/tools_tests.py: Python {'.'.join(map(str, OLDEST))} or later is needed (CONTRIBUTING.md), and this is {sys.version.split()[0]}")

import ast
import concurrent.futures
import contextlib
import gzip
import hashlib
import importlib.util
import io
import json
import os
import pathlib
import re
import socket


import shutil
import struct
import subprocess
import tarfile
import tempfile
import threading
import time
import types
import unittest
import zlib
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
affected_tests = load("affected-tests.py")
baseline = load("selfhost/baseline.py")
spent = load("bench/spent.py")
commands = load("bench/commands.py")
lsp_bench = load("lsp-bench.py")
select = load("ci/select.py")
compiler_tests = load("compiler-tests.py")
process_tree = compiler_tests.process_tree
check_jobs = load("check-jobs.py")
compare = load("bench/compare.py")
sizes = compare.sizes
arc_overhead = load("bench/arc_overhead.py")
# What each script of tools/conformance imports as `common`, so all share it.
common = load("conformance/common.py")
fetching = load("fetching.py")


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
        listed = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH", "/FO", "CSV"], capture_output=True, text=True, encoding="utf-8", errors="replace").stdout
        return f'"{pid}"' in listed
    # One that has ended and that nobody has waited for yet is no longer run.
    state = subprocess.run(["ps", "-o", "stat=", "-p", str(pid)], capture_output=True, text=True, encoding="utf-8").stdout.strip()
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


class AUnitWithNoTests(unittest.TestCase):
    """#6021: `sable test` calls a run of no test ok, and so did the script."""

    def ran(self, counts):
        said = io.TextIOWrapper(io.BytesIO(), encoding="utf-8")
        with tempfile.TemporaryDirectory() as scratch:
            sable = os.path.join(scratch, "sable.py")
            with open(sable, "w", encoding="utf-8") as f:
                f.write(f"print('running tests')\nprint('test result: ok. {counts}; finished in 119.10 µs')\n")
            runner = " ".join(f"'{part}'" for part in (sys.executable, "-I", "-X", "utf8", sable))
            with contextlib.redirect_stdout(said):
                status = library_tests.main(["--sable", runner, "--modes", "doc", "Sable.Core"])
        said.seek(0)
        return status, said.read()

    def test_it_fails_and_says_so(self):
        for counts in ("0 passed; 0 failed; 0 filtered out", "0 passed; 0 failed; 12 filtered out"):
            status, said = self.ran(counts)
            self.assertEqual(status, 1)
            self.assertIn("FAIL Sable.Core:doc", said)
            self.assertIn("Sable.Core:doc has no tests", said)

    def test_one_that_passed_or_skipped_a_test_does_not(self):
        for counts in ("10 passed; 0 failed; 0 filtered out", "0 passed; 0 failed; 10 skipped; 0 filtered out"):
            status, said = self.ran(counts)
            self.assertEqual(status, 0, said)
            self.assertIn("1 passed, 0 failed, 0 skipped of 1 units", said)

    def test_nor_does_one_whose_tests_are_named_as_left_out(self):
        with mock.patch.object(library_tests, "SKIPS", [("Sable.Core:doc", None, "a reason", ["aTest"])]):
            self.assertEqual(self.ran("0 passed; 0 failed; 1 filtered out")[0], 0)


class ChecksHeldToOneThread(unittest.TestCase):
    """tools/check-jobs.py with stand-ins for its runs of `sable check` (#6067)."""

    def held(self, *arguments, runs=()):
        """Its exit status and what it says, its runs after the first, warm, one
        ending as `runs` say: (exit status, standard output, standard error)."""
        runs = iter([(0, "", ""), *runs])
        said = io.StringIO()
        with (
            mock.patch.object(check_jobs, "run", lambda *_: (*next(runs), 0.0)),
            mock.patch.object(sys, "argv", ["check-jobs.py", "--sable", sys.executable, *arguments]),
            contextlib.redirect_stdout(said), contextlib.redirect_stderr(said),
        ):
            try:
                return check_jobs.main(), said.getvalue()
            except SystemExit as end:
                return end.code, said.getvalue()

    def test_what_checks_nothing_is_bad_usage(self):
        for arguments, why in (
            (["examples/no-such-example.sb"], "no such file or directory: examples/no-such-example.sb"),
            (["--runs", "0", "examples/01-hello.sb"], "--runs is 1 at least"),
            (["--jobs", "1", "examples/01-hello.sb"], "--jobs is 2 at least"),
            (["--timings", "examples/01-hello.sb"], "examples/01-hello.sb is no package"),
        ):
            with self.subTest(arguments):
                status, said = self.held(*arguments, runs=[(0, "", "")] * 2)
                self.assertEqual(status, 2)
                self.assertIn(why, said)

    def test_the_same_twice_passes(self):
        for end in ((0, "", ""), (1, "", "error: one\n")):
            self.assertEqual(self.held("lib", runs=[end, end])[0], 0)
        self.assertEqual(self.held("--timings", "lib", runs=[(0, "", "")] * 2)[0], 0)

    def test_an_end_that_is_no_checks_fails_though_both_are_the_same(self):
        status, said = self.held("lib", runs=[(2, "", "usage: sable\n")] * 2)
        self.assertEqual(status, 1)
        self.assertIn("lib: -j 4 exit 2, which is no end of a check:\n    usage: sable\n", said)

    def test_a_difference_shows_its_line_and_its_stream(self):
        for one, four, shown in (
            ((1, "", "a\nb\n"), (1, "", "a\nc\n"), "line 2 of standard error:\n    -j 1: 'b'\n    -j 4: 'c'\n"),
            ((1, "", "a\nb"), (1, "", "a"), "line 2 of standard error:\n    -j 1: 'b'\n    -j 4: (no such line)\n"),
            ((1, "a", ""), (1, "", "a"), "line 1 of standard output:\n    -j 1: 'a'\n    -j 4: ''\n  line 1 of standard error:"),
            ((1, "", "a\n"), (1, "", "a"), "line 2 of standard error:\n    -j 1: ''\n    -j 4: (no such line)\n"),
        ):
            status, said = self.held("lib", runs=[one, four])
            self.assertEqual(status, 1)
            self.assertIn(shown, said)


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


class WhatAChangeRuns(unittest.TestCase):
    def ran(self, *arguments, environment=None, answers=None):
        """What `affected-tests.py <arguments>` said, and each command it ran,
        with the library it ran on; git's and `sable`'s answers are 'answers',
        by the last directory each was run in and its first argument."""
        commands = []

        def run(command, cwd=None, env=None, **_):
            commands.append(([str(part) for part in command], (env or os.environ).get("SABLE_LIBRARY_SOURCE")))
            answer = (answers or {}).get((pathlib.Path(cwd).name, command[1]), "")
            return subprocess.CompletedProcess(command, 0, answer, "")

        said = io.StringIO()
        with mock.patch.object(affected_tests.subprocess, "run", run), \
                mock.patch.object(affected_tests, "SABLE", pathlib.Path(sys.executable)), \
                mock.patch.object(sys, "argv", ["affected-tests.py", *arguments]), \
                mock.patch.dict(os.environ, environment or {}), contextlib.redirect_stdout(said):
            if environment is None:
                os.environ.pop("SABLE_LIBRARY_SOURCE", None)
            self.assertEqual(affected_tests.main(), 0)
        return said.getvalue(), commands

    def test_markdown_is_run_or_said(self):
        said, _ = self.ran("--files", "docs/05-toolchain.md")
        self.assertRegex(said, r"syntax/roundtrip-corpus\.sb +<- docs/05-toolchain\.md")
        said, _ = self.ran("--files", "AGENTS.md")
        self.assertIn("Nothing to run: no test here is mapped to the change.", said)
        self.assertIn("  AGENTS.md: nothing here maps it to tests", said)

    def test_every_step_tests_the_checkouts_library(self):
        said, commands = self.ran("--files", "lib/Sable.Mediator/Mediator.sb", "--run")
        self.assertRegex(said, r"\nLibrary tests:\n  Sable\.Mediator +<- lib/Sable\.Mediator/Mediator\.sb\n")
        self.assertTrue(any("tests/lib/Sable.Mediator" in command for command, _ in commands))
        self.assertEqual({library for _, library in commands}, {str(affected_tests.ROOT)})

    def test_the_selections_are_made_with_it_too(self):
        _, commands = self.ran("--base", "HEAD", answers={(affected_tests.ROOT.name, "diff"): "lib/Sable.Mediator/Mediator.sb\0",
                                                          ("lib", "test"): '{"everything": "a test", "tests": []}'})
        selections = [library for command, library in commands if "--affected" in command]
        self.assertEqual(selections, [str(affected_tests.ROOT)] * 2)

    def test_a_library_the_caller_names_is_kept(self):
        _, commands = self.ran("--files", "lib/Sable.Mediator/Mediator.sb", "--run", environment={"SABLE_LIBRARY_SOURCE": "elsewhere"})
        self.assertEqual({library for _, library in commands}, {"elsewhere"})

    UNIT_TESTS = ["test", "compiler/fuzz", "compiler/src", "compiler/tests"]

    def test_any_file_of_the_compiler_runs_its_unit_tests(self):
        for file in ("compiler/src/Driver/Build/AffectedScopes.sb", "compiler/tests/Driver/AffectedTestsTests.sb"):
            said, commands = self.ran("--files", file, "--run")
            self.assertIn(f"  every module                 <- {file}", said)
            self.assertNotIn("Not mapped", said)
            self.assertEqual([command[-4:] for command, _ in commands].count(self.UNIT_TESTS), 1)

    def selected(self, tests):
        name = affected_tests.ROOT.name
        return self.ran("--base", "HEAD", "--run", answers={
            (name, "diff"): "compiler/src/Driver/Build/AffectedScopes.sb\0",
            ("lib", "test"): '{"everything": null, "tests": []}',
            ("compiler", "test"): json.dumps({"everything": None, "reached": [], "tests": tests})})

    def test_a_selection_says_which_unit_tests(self):
        said, commands = self.selected([{"name": "Compiler.SIL", "kind": "tests", "reason": "compiler/src/SIL/Verifier.sb"}])
        self.assertIn("  Compiler.SIL                 <- compiler/src/SIL/Verifier.sb", said)
        self.assertNotIn("every module", said)
        self.assertIn(self.UNIT_TESTS, [command[-4:] for command, _ in commands])

    def test_a_selection_without_unit_tests_runs_none(self):
        said, commands = self.selected([])
        self.assertNotIn("unit tests", said)
        self.assertNotIn(self.UNIT_TESTS, [command[-4:] for command, _ in commands])


class WhichFilesChanged(unittest.TestCase):
    """The files tools/affected-tests.py plans for, from git and as given."""

    def test_a_file_that_was_moved_is_changed_under_both_its_names(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory).resolve()
            git = ["git", "-C", str(root), "-c", "user.name=t", "-c", "user.email=t@localhost", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false"]
            subprocess.run([*git, "init", "-q"], check=True)
            for name in ("lib/Sable.IO/X.sb", "lib/Sable.IO/Y.sb"):
                (root / name).parent.mkdir(parents=True, exist_ok=True)
                (root / name).write_text(f"module {name}\n" * 9, encoding="utf-8")
            subprocess.run([*git, "add", "."], check=True)
            subprocess.run([*git, "commit", "-q", "-m", "one"], check=True)
            (root / "lib/Sable.Text").mkdir()
            os.replace(root / "lib/Sable.IO/X.sb", root / "lib/Sable.Text/X.sb")
            subprocess.run([*git, "add", "."], check=True)
            subprocess.run([*git, "commit", "-q", "-m", "two"], check=True)
            os.replace(root / "lib/Sable.IO/Y.sb", root / "lib/Sable.Text/Y.sb")
            subprocess.run([*git, "add", "."], check=True)
            (root / "a file.txt").write_text("", encoding="utf-8")
            (root / "é.txt").write_text("", encoding="utf-8")
            with mock.patch.object(affected_tests, "ROOT", root):
                self.assertEqual(affected_tests.changed_files("HEAD~1"),
                                 ["a file.txt", "lib/Sable.IO/X.sb", "lib/Sable.IO/Y.sb", "lib/Sable.Text/X.sb", "lib/Sable.Text/Y.sb", "é.txt"])

    def test_a_name_is_taken_as_a_shell_gives_it(self):
        root = affected_tests.ROOT
        spelled = [("lib/Sable.Audio/WavFile.sb", root), ("./lib/Sable.Audio/WavFile.sb", root), (str(root / "lib/Sable.Audio/WavFile.sb"), root),
                   ("../lib/Sable.Audio/WavFile.sb", root / "tests"), ("WavFile.sb", root / "lib/Sable.Audio")]
        if os.name == "nt":
            spelled.append((".\\lib\\Sable.Audio\\WavFile.sb", root))
        for name, directory in spelled:
            with self.subTest(name), contextlib.chdir(directory):
                self.assertEqual(affected_tests.repository_path(name), "lib/Sable.Audio/WavFile.sb")
        for name in ("../elsewhere.sb", "."):
            with self.assertRaisesRegex(ValueError, "is no file of the repository"), contextlib.chdir(root):
                affected_tests.repository_path(name)

    def test_one_outside_the_repository_is_an_error(self):
        said = io.StringIO()
        with mock.patch.object(sys, "argv", ["affected-tests.py", "--files", str(affected_tests.ROOT.parent / "x.sb")]), \
                contextlib.redirect_stderr(said), self.assertRaises(SystemExit) as end:
            affected_tests.main()
        self.assertEqual(end.exception.code, 2)
        self.assertIn("is no file of the repository", said.getvalue())


class WhatARuntimeFileServes(unittest.TestCase):
    index = affected_tests.Index()

    def planned(self, *files, system=sys.platform):
        with mock.patch.object(affected_tests.sys, "platform", system):
            return affected_tests.plan_for(list(files), self.index, end_to_end=False, unit_tests={})

    def test_the_modules_that_use_it_are_run(self):
        for file, modules in (("audio", {"Sable.Audio"}), ("keystore", {"Sable.Crypto", "Sable.Crypto.X509"}), ("plugins", {"Sable.Interop"}),
                              ("diagnostics", {"Sable.Diagnostics"}), ("platform_ipc_posix", {"Sable.IO.Ipc", "Sable.IO.Ports"}),
                              ("platform_posix", {"Sable.Core"}), ("sable_runtime", {"Sable.Core"})):
            self.assertEqual(set(self.planned(f"runtime/{file}.c").modules), modules, file)
        reach = affected_tests.benchmarks_for(["runtime/audio.c"], self.index)
        self.assertIsNone(reach.everything)

    def test_every_file_is_in_one_list_and_a_new_one_is_said(self):
        stems = {path.stem for pattern in ("*.c", "*.h") for path in (affected_tests.ROOT / "runtime").glob(pattern)}
        words = {affected_tests.runtime_word(stem) for stem in stems}
        self.assertEqual(words, set(affected_tests.RUNTIME_MODULES) | affected_tests.CORE_RUNTIME)
        self.assertEqual(set(affected_tests.RUNTIME_MODULES) & affected_tests.CORE_RUNTIME, set())
        self.assertRegex(self.planned("runtime/novel.c").unmapped[0], "^runtime/novel.c: neither RUNTIME_MODULES nor CORE_RUNTIME")

    def test_only_what_another_system_builds_is_left_to_ci(self):
        for system, elsewhere in (("win32", {"platform_posix", "platform_ipc_posix", "platform_wasi"}), ("linux", {"platform_win32", "platform_fs_win32", "platform_wasi"}),
                                  ("darwin", {"platform_win32", "platform_fs_win32", "platform_wasi"})):
            files = [f"runtime/{stem}.c" for stem in ("platform_posix", "platform_ipc_posix", "platform_win32", "platform_fs_win32", "platform_wasi", "net")]
            self.assertEqual(self.planned(*files, system=system).unmapped,
                             [f"{file}: only another OS builds this; CI is the check" for file in files if pathlib.Path(file).stem in elsewhere], system)


class WhatACaseReadsRunsIt(unittest.TestCase):
    index = affected_tests.Index()

    def planned(self, file):
        return affected_tests.plan_for([file], self.index, end_to_end=False, unit_tests={}).tests

    def test_a_change_to_a_file_a_case_names_runs_it(self):
        files = affected_tests.git("ls-files").splitlines()
        missing = []
        for test in self.index.tests:
            text = (affected_tests.ROOT / affected_tests.TESTS / test).read_text(encoding="utf-8")
            for path in affected_tests.paths_named(text):
                names = affected_tests.matcher(path)
                file = next((file for file in files if names.fullmatch(file)), None)
                self.assertIsNotNone(file, f"{test} names {path}, which is not there")
                plan = self.planned(file)
                if test not in plan and test.split("/")[0] not in plan:
                    missing.append(f"{test} reads {file}")
        self.assertEqual(missing, [])

    def test_a_change_to_the_library_runs_what_checks_and_lints_it(self):
        self.assertLessEqual({"packages/check-lint-tests.sb", "cli/repository-lint-tests.sb", "cli/lint-corpus-tests.sb"},
                             set(self.planned("lib/Sable.IO/File.sb")))
        self.assertIn("cli/library-tiers.sb", self.planned("lib/package.sb"))

    def test_the_paths_are_those_of_the_cases_a_pull_request_runs(self):
        text = ("//=== one\n//@ files: examples/*.sb !examples/08-traceroute.sb\n$ sable check {root}/lib/Sable.Text/A+B.sb.\n"
                "//=== two\n//@ nightly: long\n$ sable lint {root}/tests/lib/Sable.Text | grep x\n"
                "//=== three\n//@ files: **/*.sb\n$ sable lint \"{root}/lib\"\n")
        self.assertEqual(affected_tests.paths_named(text), ["examples/*.sb", "lib", "lib/Sable.Text/A+B.sb"])

    def test_a_pattern_takes_in_what_the_runners_does(self):
        one, any_depth = affected_tests.matcher("examples/*.sb"), affected_tests.matcher("examples/**/*.sb")
        self.assertTrue(one.fullmatch("examples/a.sb"))
        self.assertFalse(one.fullmatch("examples/ssg/a.sb"))
        self.assertTrue(any_depth.fullmatch("examples/a.sb") and any_depth.fullmatch("examples/ssg/src/a.sb"))
        self.assertTrue(affected_tests.matcher("lib").fullmatch("lib/Sable.IO/File.sb"))
        self.assertFalse(affected_tests.matcher("lib").fullmatch("library/File.sb"))


class WhatALibraryTestReadsRunsIt(unittest.TestCase):
    """A file out of tests/lib a test of the library reads is one a reach of
    lib/package.sb names, and its change runs the module's tests (#5958)."""

    index = affected_tests.Index()

    def modules(self, file):
        return affected_tests.plan_for([file], self.index, end_to_end=False, unit_tests={}).modules

    def test_a_reach_names_each_file_read(self):
        read = 0
        for test in sorted((affected_tests.ROOT / "tests/lib").glob("*/*.sb")):
            for path in re.findall(r'"\.\./\.\./\.\./([^"]+)"', test.read_text(encoding="utf-8")):
                if (affected_tests.ROOT / path).is_file():
                    read += 1
                    self.assertIn(test.parent.name, self.modules(path), f"{test.name} reads {path}: name it in a reach of lib/package.sb")
        self.assertGreater(read, 0)

    def test_what_a_reach_selects_is_run_and_nothing_is_unmapped(self):
        file = "tools/fuzz/targets/fuzz/FuzzDrawing.ico/regression-e2816a46"
        lib = {"tests": [{"name": "tests/lib/Sable.Drawing", "kind": "program", "reason": file}], "everything": None}
        chosen = select.choose([file], lib, {"tests": [], "reached": []}, ["Sable.Drawing", "Sable.Text"])
        self.assertEqual(chosen.library, {"Sable.Drawing": file})
        self.assertEqual(chosen.unmapped, [])
        self.assertNotIn("Sable.Drawing", self.modules("tools/fuzz/targets/fuzz/FuzzText.csv/seed"))


class TheProgramsThatAreLinted(unittest.TestCase):
    """Each program of tools/ and examples/ is named in
    tests/compiler/cli/repository-lint-tests.sb, alone or by its directory,
    or here, with why it is not (#6170)."""

    EXCEPTIONS = {
        "examples/*/package.sb": "a package's description, whose module the compiler gives it",
        "examples/jolt-falling-boxes/src/*": "with what bind-jolt.sh binds from Jolt's headers, which are not in the repository",
        "examples/jolt-falling-boxes/tests/*": "the same",
    }

    def test_none_is_left_out(self):
        import fnmatch
        root = os.path.dirname(HERE)
        with open(os.path.join(root, "tests", "compiler", "cli", "repository-lint-tests.sb"), encoding="utf-8") as f:
            named = set(re.findall(r"\{root\}/((?:tools|examples)/\S+)", f.read()))
        # Not a file this machine alone has; a new one counts before its commit.
        listed = subprocess.run(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "tools/*.sb", "examples/*.sb"],
                                cwd=root, capture_output=True, check=True).stdout.decode("utf-8")
        programs = [name for name in listed.split("\0") if name and os.path.exists(os.path.join(root, name))]
        self.assertIn("examples/01-hello.sb", programs)
        missing = [name for name in programs if name not in named and os.path.dirname(name) not in named
                   and not any(fnmatch.fnmatchcase(name, each) for each in self.EXCEPTIONS)]
        self.assertEqual(missing, [], "add each to tests/compiler/cli/repository-lint-tests.sb, or to EXCEPTIONS with the reason")
        for each in self.EXCEPTIONS:
            self.assertTrue(any(fnmatch.fnmatchcase(name, each) for name in programs), f"{each} names no program")


class WhichSystemsAChangeRunsOn(unittest.TestCase):
    def systems(self, text, was="", file="lib/Sable.Text/Some.sb"):
        """What a file that says `text` after the change, None where it is
        gone, and said `was` before it, runs on beside Linux."""
        with tempfile.TemporaryDirectory() as root, mock.patch.object(select, "ROOT", pathlib.Path(root)):
            path = pathlib.Path(root, file)
            path.parent.mkdir(parents=True)
            if text is not None:
                path.write_text(text, encoding="utf-8")
            return sorted(select.platform_sensitive([file], [], lambda _: was))

    def test_the_system_it_is_compiled_for(self):
        self.assertEqual(self.systems("fn f() {}\n"), [])
        self.assertEqual(self.systems("#if os(windows)\n#endif\n"), ["windows"])
        self.assertEqual(self.systems("#if os(macos) || os(ios)\n#endif\n"), ["macos"])
        self.assertEqual(self.systems("#if a\n  #elseif os(linux)\n#endif\n"), ["macos", "windows"])
        self.assertEqual(self.systems("#if os(wasi)\n#endif\n"), [])

    def test_the_processor_it_is_compiled_for(self):
        self.assertEqual(self.systems("#if arch(arm64)\n#elseif arch(x86_64)\n#endif\n"), ["macos"])
        self.assertEqual(self.systems("#if arch(wasm32)\n#endif\n"), [])

    def test_the_system_it_asks_for_as_it_runs(self):
        self.assertEqual(self.systems("if Platform.operatingSystem == .Windows {}\n"), ["windows"])
        self.assertEqual(self.systems("@test(skip(if: Platform.operatingSystem != .MacOS, \"\"))\n"), ["macos"])
        self.assertEqual(self.systems("if Platform.operatingSystem != .Linux {}\n"), ["macos", "windows"])
        self.assertEqual(self.systems("let system = Platform.os\n"), ["macos", "windows"])
        self.assertEqual(self.systems("if Platform.architecture == .Arm64 {}\n"), ["macos"])
        self.assertEqual(self.systems("/// Not `Platform.operatingSystem`.\n"), [])

    def test_what_the_change_takes_out(self):
        self.assertEqual(self.systems("fn f() {}\n", was="#if os(windows)\n#endif\n"), ["windows"])
        self.assertEqual(self.systems(None, was="#if arch(arm64)\n#endif\n"), ["macos"])

    def test_the_system_it_is_named_for(self):
        for name, systems in (("WindowsZoneTable", ["windows"]), ("TimeZone+Windows", ["windows"]), ("IdsOfWindowsTests", ["windows"]),
                              ("PosixTests", ["macos"]), ("fibers_darwin", ["macos"]), ("TraceIdRatioSampler", []), ("Radiosity", [])):
            self.assertEqual(self.systems("", file=f"lib/Sable.Time/{name}.sb"), systems, name)

    def test_only_that_systems_jobs_start(self):
        plan = select.Plan()
        plan.compiler_tests = {"tests/compiler/cli/cli-tests.sb": "a change"}
        plan.jobs = dict.fromkeys(select.JOBS, "a change")
        for system, runners, ios, cross in (("windows", {"ubuntu-24.04", "windows-2025"}, "false", "true"), ("macos", {"ubuntu-24.04"}, "true", "false")):
            plan.platforms = {system: "a change"}
            plan.cross_built = None
            outputs = select.matrices(plan, [])
            self.assertEqual({entry["os"] for entry in json.loads(outputs["compiler-matrix"])["include"]}, runners)
            self.assertEqual(outputs["compiler-matrix-macos"] != "", system == "macos")
            self.assertEqual((outputs["macos"], outputs["ios"], outputs["cross"]), ("true" if system == "macos" else "false", ios, cross))


class WhichJobsAChangeRuns(unittest.TestCase):
    """#6034: two lists of select.py had not what the jobs of ci.yml run."""

    WORKFLOW = pathlib.Path(HERE).parent / ".github" / "workflows" / "ci.yml"

    @classmethod
    def setUpClass(cls):
        # The repository is read once, not for each change.
        index, imports, scripts = affected_tests.Index(), select.compiler_imports(), {"affected_tests": affected_tests, "compiler_tests": compiler_tests}
        for patch in (mock.patch.object(affected_tests, "Index", lambda: index), mock.patch.object(select, "compiler_imports", lambda: imports),
                      mock.patch.object(select, "_load", lambda name, path: scripts[name])):
            patch.start()
            cls.addClassCleanup(patch.stop)

    def outputs(self, file, module=None, was=""):
        lib = {"tests": [{"name": f"tests/lib/{module}", "kind": "program", "reason": file}] if module else [], "everything": None}
        modules = ["Sable.Math.Tensors", "Sable.Security", "Sable.Text"]
        return select.matrices(select.choose([file], lib, {"tests": [], "reached": []}, modules, lambda path: was), modules)

    def test_what_a_changed_file_selects(self):
        every = set(select.JOBS)
        for file, module, was, files, modules, jobs, systems in (
                ("runtime/arrays.c", None, "", None, None, every - {"vscode-windows"}, {"macos", "windows"}),
                (".github/workflows/ci.yml", None, "", None, None, every, {"macos", "windows"}),
                ("lib/Sable.Text/Hex.sb", "Sable.Text", "", "tests/compiler/cli/repository-lint-tests.sb", "Sable.Text", {"test", "vectorized", "symbols-interface", "wasi"}, set()),
                ("lib/Sable.Text/Gone.sb", "Sable.Text", "#if os(windows)\n#endif\n", "tests/compiler/cli/repository-lint-tests.sb", "Sable.Text", {"test", "vectorized", "symbols-interface", "wasi"}, {"windows"}),
                ("lib/Sable.Security/Passkeys.sb", "Sable.Security", "", "tests/compiler/cli/repository-lint-tests.sb", "Sable.Security", {"test", "symbols-interface", "webauthn"}, set()),
                ("tools/conformance/webauthn/server.sb", None, "", "tests/compiler/cli/repository-lint-tests.sb", "", {"test", "webauthn"}, set()),
                ("tests/compiler/codegen/arc-tests.sb", None, "", "tests/compiler/codegen/arc-tests.sb", "", {"test"}, set()),
                ("tests/compiler/codegen/wasi-tests.sb", None, "", "tests/compiler/codegen/wasi-tests.sb", "", {"test", "wasi"}, {"macos", "windows"}),
                ("tests/compiler/packages/package-test-command-tests.sb", None, "", "tests/compiler/packages/package-test-command-tests.sb", "", {"test", "wasi"}, {"macos", "windows"}),
                ("examples/01-hello.sb", None, "", "tests/compiler/codegen/example-program-tests.sb", "", {"test", "wasi", "android", "cross"}, set()),
                ("compiler/src/Driver/Sysroots.sb", None, "", "tests/compiler/cli", "", {"test", "cross", "browser", "wasi", "ios", "android"}, {"macos", "windows"}),
                ("editors/vscode/src/sable.js", None, "", "", "", {"vscode", "vscode-windows"}, set()),
                ("editors/vim/syntax/sable.vim", None, "", "", "", {"vscode"}, set())):
            with self.subTest(file):
                outputs = self.outputs(file, module, was)
                self.assertEqual(outputs["full"], "true" if file.startswith(".github/") else "false")
                # No paths and no modules, where there is a matrix, are all of them.
                if files is None:
                    self.assertEqual((outputs["compiler-paths"], outputs["library-modules"]), ("", ""))
                    self.assertTrue(outputs["compiler-matrix"] and outputs["library-matrix"])
                else:
                    self.assertIn(files, outputs["compiler-paths"].split(" "))
                    self.assertEqual(outputs["library-modules"], modules)
                    self.assertEqual((outputs["compiler-matrix"] != "", outputs["library-matrix"] != ""), (files != "", modules != ""))
                found = {job for job in every if outputs[job] == "true"}
                # The compiler's unit tests are of the modules it imports, and
                # the extension's of every Sable file.
                self.assertEqual(found - {"unit-tests", "vscode"}, jobs - {"unit-tests", "vscode"})
                self.assertIn("vscode", found)
                self.assertEqual(outputs["macos"], "true" if "macos" in systems else "false")
                self.assertEqual("windows-2025" in json.loads(outputs["oses"]), "windows" in systems)
                for name in ("compiler-matrix", "library-matrix"):
                    linux, macos = ({entry["os"] for entry in json.loads(text)["include"]} if text else set() for text in (outputs[name], outputs[name + "-macos"]))
                    self.assertNotIn("macos-15", linux)
                    self.assertEqual(macos, {"macos-15"} if linux and "macos" in systems else set())
                    self.assertEqual("windows-2025" in linux, bool(linux) and "windows" in systems)
                for name in ("oses", "test-oses"):
                    self.assertNotIn("macos-15", json.loads(outputs[name]))

    def test_what_select_writes_is_what_the_workflow_reads(self):
        workflow = self.WORKFLOW.read_text(encoding="utf-8")
        written = {name: name for name in self.outputs("docs/README.md")}
        self.assertEqual(dict(re.findall(r"(?m)^      ([\w-]+): \$\{\{ steps\.select\.outputs\.([\w-]+) \}\}$", workflow)), written)
        self.assertEqual({name for name in written if f"needs.select.outputs.{name}" not in workflow}, {"full"})

    def test_the_modules_of_a_job_are_the_workflows(self):
        workflow = self.WORKFLOW.read_text(encoding="utf-8")
        for job, modules in (("wasi", select.WASI_MODULES), ("ios", select.MOBILE_MODULES), ("android", select.MOBILE_MODULES)):
            steps = re.search(rf"(?m)^  {job}:\n((?:(?:   .*| *#.*)?\n)+)", workflow)[1]
            self.assertEqual(set(re.findall(r"\btests/lib/(Sable(?:\.\w+)+)", re.sub(r"(?m)^ *#.*$", "", steps))), modules, job)

    def test_the_compiler_tests_of_the_wasi_job_are_the_workflows(self):
        workflow = self.WORKFLOW.read_text(encoding="utf-8")
        steps = re.search(r"(?m)^  wasi:\n((?:(?:   .*| *#.*)?\n)+)", workflow)[1]
        self.assertEqual(set(re.findall(r"\btests/compiler/[\w/-]+\.sb", re.sub(r"(?m)^ *#.*$", "", steps))), set(select.WASI_TESTS))

    def test_the_modules_run_at_each_width_are_the_workflows(self):
        modules = re.findall(r'(?m)^ +modules="(Sable\.[^"]+)"$', self.WORKFLOW.read_text(encoding="utf-8"))
        self.assertEqual(len(modules), 1)
        self.assertEqual(set(modules[0].split()), select.VECTOR_MODULES)
        self.assertEqual(self.outputs("lib/Sable.Math.Tensors/Tensor.sb", "Sable.Math.Tensors")["vectorized"], "true")

    def test_what_the_cross_builds_are_made_with_runs_them(self):
        for file in (*select.CROSS_EXAMPLES, *select.SYSROOTS):
            self.assertTrue((select.ROOT / file).is_file(), file)
            self.assertEqual(self.outputs(file)["cross"], "true", file)
        self.assertEqual(self.outputs("examples/03-nothing.sb")["cross"], "false")

    def test_what_is_formatted_is_checked_the_same_in_each_place(self):
        # #6035: ci.yml left out tests/lib.
        agents = (select.ROOT / "AGENTS.md").read_text(encoding="utf-8")
        said = re.search(r"fmt --check (.+)", agents)[1]
        self.assertIn(f"fmt --check {said}'", self.WORKFLOW.read_text(encoding="utf-8"))
        with mock.patch.object(affected_tests, "run_gently", side_effect=lambda command, _: steps.append(command) or 0), \
                mock.patch.object(affected_tests, "SABLE", pathlib.Path(sys.executable)), contextlib.redirect_stdout(io.StringIO()):
            steps = []
            plan = affected_tests.Plan()
            plan.fmt = True
            affected_tests.run(plan)
        self.assertEqual(" ".join(steps[0][3:]), said)
        repository = (select.ROOT / "tests/compiler/syntax/formatter-repository.sb").read_text(encoding="utf-8")
        self.assertIn("{root}/tests/lib ", repository)


class AStepOfAffectedTests(unittest.TestCase):
    """#6065: each step was started by `nice`, which Windows has not."""

    def test_it_runs_at_a_lower_priority_with_nice_or_without(self):
        with mock.patch.dict(os.environ, {"PATH": ""}):
            self.assertEqual(affected_tests.run_gently([sys.executable, "-I", "-c", "raise SystemExit(3)"], dict(os.environ)), 3)
        if os.name != "nt":
            self.assertEqual(affected_tests.run_gently([sys.executable, "-I", "-c", "raise SystemExit(4)"], dict(os.environ)), 4)

    def test_the_conformance_servers_tests_run_for_what_they_drive(self):
        index, steps = affected_tests.Index(), []
        for file, runs in (("tools/conformance/webauthn/ServerTests.sb", True), ("lib/Sable.Web/Router.sb", True), ("lib/Sable.Text/Hex.sb", False), ("tools/conformance/webauthn/README.md", False)):
            plan = affected_tests.plan_for([file], index, {})
            self.assertEqual(plan.webauthn is not None, runs, file)
        plan = affected_tests.Plan()
        plan.webauthn = "a change"
        with mock.patch.object(affected_tests, "run_gently", side_effect=lambda command, _: steps.append(command[1:]) or 0), \
                mock.patch.object(affected_tests, "SABLE", pathlib.Path(sys.executable)), contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(affected_tests.run(plan), 0)
        self.assertEqual(steps, [["test", "tools/conformance/webauthn"]])

    def test_one_that_cannot_start_fails_and_the_rest_run(self):
        plan = affected_tests.Plan()
        plan.coverage, plan.fmt = {"Sable.Text"}, True
        said = io.StringIO()
        with mock.patch.object(affected_tests, "find_bash", lambda: None), mock.patch.object(affected_tests, "run_gently", side_effect=FileNotFoundError("none")), \
                mock.patch.object(affected_tests, "SABLE", pathlib.Path(sys.executable)), contextlib.redirect_stdout(said):
            self.assertEqual(affected_tests.run(plan), 1)
        self.assertIn("there is no bash to run tools/stdlib-coverage.sh with", said.getvalue())
        self.assertIn("FAILED coverage", said.getvalue())
        self.assertIn("FAILED formatting", said.getvalue())


class ABackgroundProgramsReader(unittest.TestCase):
    """What a case's background program writes, where reading it fails (#6136)."""

    def read(self, steps):
        steps = iter(steps)

        class Stream:
            def readline(self):
                step = next(steps)
                if isinstance(step, Exception):
                    raise step
                return step

        background = object.__new__(compiler_tests.Background)
        background.lines = {"stdout": [], "stderr": []}
        background.open = {"stdout": True, "stderr": False}
        background.changed = threading.Condition()
        background.read(Stream(), "stdout")
        self.assertFalse(background.open["stdout"])
        return background

    def test_a_marked_block_is_named_by_its_heading_and_has_a_module(self):
        text = "# 1. One\n```sable whole\nlet a = 1\n```\n```sable\nlet b\n```\n```sable whole\nmodule M\n```\n## Two: it's\n```\n# no heading\n```\n```sable whole\nf()\n```\n"
        self.assertEqual(compiler_tests.marked_blocks(text, "whole"),
                         [("1.-one", "module Example\nlet a = 1\n"), ("1.-one-2", "module M\n"), ("two-it-s", "module Example\nf()\n")])

    def test_a_read_that_fails_once_loses_nothing(self):
        background = self.read([b"one\n", ValueError("no buffer"), b"two\n", b""])
        self.assertEqual(background.left(), "one\ntwo\n")

    def test_one_that_goes_on_failing_is_said_to_the_case_that_waits(self):
        background = self.read([b"one\n"] + [ValueError("no buffer")] * compiler_tests.READS)
        said, match = background.wait(re.compile("ready"), 60, time.monotonic() + 60)
        self.assertIsNone(match)
        self.assertIn("one\n(the runner could not read its stdout: ValueError: no buffer)", said)


# Starts a process that holds its output and says its own number, and hangs
# with it, or with 'leaves' ends at once.
STARTS_ANOTHER = """
import subprocess, sys, time
child = subprocess.Popen([sys.executable, "-I", "-c", "import time; time.sleep(600)"])
print(child.pid, flush=True)
if "leaves" not in sys.argv:
    time.sleep(600)
"""


class WhatNamesTheCompiler(unittest.TestCase):
    """#6022: $SABLE and --sable, a path with a space and no extension."""

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.home = pathlib.Path(scratch.name).resolve() / "sp ace"
        self.home.mkdir()
        self.file = self.home / ("sable.cmd" if os.name == "nt" else "sable")
        self.file.write_text("@echo test result: ok. 1 passed\n" if os.name == "nt" else "#!/bin/sh\necho 'test result: ok. 1 passed'\n", encoding="utf-8")
        self.file.chmod(0o755)

    def test_it_is_a_path_then_a_command_and_its_arguments(self):
        command = compiler_tests.sable_executable.command
        self.assertEqual(command(str(self.home / "sable")), [str(self.file)])
        self.assertEqual(command((self.home / "sable").as_posix()), [str(self.file)])
        with mock.patch.dict(os.environ, {"PATH": str(self.home)}):
            self.assertEqual(command("sable"), [str(self.file)])
        python = pathlib.Path(sys.executable).as_posix()
        self.assertEqual(command(f"'{python}' -I 'a script.py'"), [python, "-I", "a script.py"])
        for none in (str(self.home / "other"), "no-such-command -x", "it's", ""):
            self.assertIsNone(command(none), none)

    def test_both_scripts_run_it(self):
        test = self.home / "one.sb"
        test.write_text("//" + "@ run: check\n//" + "@ view: none\n", encoding="utf-8")
        given = str(self.home / "sable")
        for environment, option in ((given, []), ("elsewhere", ["--sable", given])):
            with mock.patch.dict(os.environ, {"SABLE": environment}):
                for script, arguments, says in ((library_tests, ["--modes", "default", "Sable.Text"], "ok   Sable.Text:default"),
                                                (compiler_tests, [str(test)], "1 passed, 0 failed, 0 skipped")):
                    said = io.TextIOWrapper(io.BytesIO(), encoding="utf-8")
                    with contextlib.redirect_stdout(said):
                        self.assertEqual(script.main([*option, *arguments]), 0)
                    said.seek(0)
                    self.assertIn(says, said.read())

    def test_a_skip_fails_the_run_where_it_is_denied(self):
        test = self.home / "two.sb"
        ran = "//=== one\n//" + "@ run: check\n//" + "@ view: none\n"
        for more, options, status in (("", ["--deny-skips"], 0), ("//=== two\n//" + "@ run: check\n//" + "@ requires: env:SABLE_NOT_SET\n", [], 0),
                                      ("//=== two\n//" + "@ run: check\n//" + "@ requires: env:SABLE_NOT_SET\n", ["--deny-skips"], 1)):
            test.write_text(ran + more, encoding="utf-8")
            said, refused = io.TextIOWrapper(io.BytesIO(), encoding="utf-8"), io.StringIO()
            with contextlib.redirect_stdout(said), contextlib.redirect_stderr(refused):
                self.assertEqual(compiler_tests.main(["--sable", str(self.home / "sable"), *options, str(test)]), status)
            said.seek(0)
            self.assertIn(f"1 passed, 0 failed, {1 if more else 0} skipped", said.read())
            self.assertEqual("--deny-skips" in refused.getvalue(), status == 1)


class TheFilesOfACase(unittest.TestCase):
    """#6017: 'files:' read and cut the whole repository to name its cases."""

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = scratch.name
        for patch in (mock.patch.object(compiler_tests, "ROOT", self.root), mock.patch.object(compiler_tests, "read_text", side_effect=self.read)):
            patch.start()
            self.addCleanup(patch.stop)
        self.was_read = []
        for name, holds in (("a.sb", b"0123456789" * 4), ("short.sb", "ab\u00e9".encode()), ("empty.sb", b""), ("bad.sb", b"\xff"),
                            ("b.md", b"```sable\nlet a\n```\n```sable whole\nf()\n```\n"), ("none.md", b"text\n")):
            with open(os.path.join(self.root, name), "wb") as f:
                f.write(holds)
        compiler_tests.file_text.cache_clear()
        compiler_tests.file_blocks.cache_clear()

    def read(self, path):
        self.was_read.append(os.path.basename(path))
        with open(path, encoding="utf-8", newline="") as f:
            return f.read()

    def cases(self, **directives):
        return compiler_tests.files_cases("t.sb", compiler_tests.Case("t.sb", "t", {"run": "check", "files": "*.sb *.md", **directives}, []))

    def test_the_cases_are_named_with_no_more_read_than_that_needs(self):
        cases = self.cases(cuts="4")
        self.assertEqual([case.name for case in cases], [
            "a.sb", "b.md#0", "b.md#1", "bad.sb", "empty.sb", "short.sb", "a.sb@1/4", "a.sb@2/4", "a.sb@3/4",
            *(f"b.md#{n}@{k}/4" for n in (0, 1) for k in (1, 2, 3)), "short.sb@2/4", "short.sb@3/4"])
        self.assertNotIn("a.sb", self.was_read)
        texts = {case.name: case.read() for case in cases if case.name != "bad.sb"}
        self.assertEqual([texts[name] for name in ("a.sb@1/4", "a.sb", "b.md#1", "b.md#1@2/4", "short.sb@2/4", "short.sb@3/4", "empty.sb")],
                         ["0123456789", "0123456789" * 4, "f()\n", "f(", "a", "ab", ""])
        self.assertEqual([case.name for case in self.cases(files="b.md", blocks="whole")], ["b.md#top"])

    def test_a_file_that_is_not_utf_8_fails_its_own_case(self):
        with tempfile.TemporaryDirectory() as directory:
            silent = os.path.join(directory, "silent.py")
            open(silent, "w", encoding="utf-8").close()
            for batch in ("0", "10"):
                cases = self.cases(files="a.sb bad.sb short.sb", view="none", batch=batch)
                results = [result for unit in compiler_tests.units(cases) for result in compiler_tests.run_unit(unit, [sys.executable, "-I", silent], False)]
                self.assertEqual({result.case.name: result.failure and result.failure.split(":")[0] for result in results},
                                 {"a.sb": None, "short.sb": None, "bad.sb": "bad.sb is not a UTF-8 text file"}, batch)


class TheShardsWeights(unittest.TestCase):
    def test_a_record_that_cannot_be_read_writes_nothing(self):
        """#6012: it was passed over, and the weights written without it."""
        with tempfile.TemporaryDirectory() as directory:
            record, out = os.path.join(directory, "r1.txt"), os.path.join(directory, "weights.txt")
            with open(record, "w", encoding="utf-8") as f:
                f.write("2.4 tests/compiler/a.sb\n")
            said = io.StringIO()
            with contextlib.redirect_stderr(said), contextlib.redirect_stdout(said):
                self.assertEqual(compiler_tests.weigh([record, record + ".gone"], out, ""), 2)
                self.assertFalse(os.path.exists(out))
                self.assertIn("r1.txt.gone cannot be read", said.getvalue())
                self.assertEqual(compiler_tests.weigh([record], out, ""), 0)
            with open(out, encoding="utf-8") as f:
                self.assertEqual(f.read(), "2 tests/compiler/a.sb\n")

    def test_what_they_do_not_weigh_is_told(self):
        """#6014: a file with none weighed the median, and nothing said so."""
        with tempfile.TemporaryDirectory() as directory:
            weights = os.path.join(directory, "weights.txt")
            with open(weights, "w", encoding="utf-8") as f:
                f.writelines(f"{n} {n}.sb\n" for n in range(1, 11))
            there = [f"{n}.sb" for n in range(1, 11)]
            told = lambda names, every, warning=True: compiler_tests.weights_told(names, every, weights, "--weigh", warning)
            self.assertEqual(told(there, there), [])
            # One in eleven is no warning, two in twelve are.
            line, = told([*there, "new.sb"], [*there, "new.sb"])
            self.assertRegex(line, r"^1 of 11 have no weight in .*weights.txt and are estimated: new.sb; --weigh renews it$")
            line, = told([*there, "a.sb", "b.sb"], [*there, "a.sb", "b.sb"])
            self.assertRegex(line, "^::warning::2 of 12 ")
            self.assertRegex(told([*there, "a.sb", "b.sb"], [*there, "a.sb", "b.sb"], False)[0], "^2 of 12 ")
            line, = told(there[:3], there[:-1])
            self.assertRegex(line, "^::warning::1 lines of .*weights.txt are of nothing there is: 10.sb;")

    def test_a_file_with_none_weighs_its_cases(self):
        """#6014: each weighed the median of all, one of 70 cases too."""
        with tempfile.TemporaryDirectory() as directory, mock.patch.object(compiler_tests, "ROOT", directory):
            for name, cases in (("a/one.sb", 1), ("a/two.sb", 2), ("a/ten.sb", 10), ("a/new.sb", 7), ("b/old.sb", 1), ("c/new.sb", 3)):
                os.makedirs(os.path.dirname(os.path.join(directory, name)), exist_ok=True)
                with open(os.path.join(directory, name), "w", encoding="utf-8") as f:
                    f.write("//=== a-case\n//@ run: run\n" * cases)
            weights = os.path.join(directory, "weights.txt")
            with open(weights, "w", encoding="utf-8") as f:
                f.write("3 a/one.sb\n8 a/two.sb\n50 a/ten.sb\n90 b/old.sb\n")
            # A case of a/ takes 3, 4 and 5 seconds; c/ has no file weighed, and a unit of the library no cases.
            self.assertEqual(compiler_tests.weights_of(["a/one.sb", "a/new.sb", "c/new.sb", "Sable.Text:doc"], weights),
                             {"a/one.sb": 3, "a/new.sb": 28, "c/new.sb": 8, "Sable.Text:doc": 8})

    def test_none_is_of_what_is_gone(self):
        tests = set(compiler_tests.test_files(compiler_tests.DEFAULT_PATHS))
        self.assertLessEqual(set(compiler_tests.read_weights([compiler_tests.WEIGHTS])), tests)
        units = {f"{module}:{mode}" for module in library_tests.modules() for mode in library_tests.MODES}
        self.assertLessEqual(set(compiler_tests.read_weights([library_tests.WEIGHTS])), units)


class AProgramAndWhatItStarted(unittest.TestCase):
    """#6007: tools/process_tree.py, which runs the cases' programs."""

    def gone(self, pid):
        for _ in range(50):  # the system may take a moment to end it
            if not runs(pid):
                return True
            time.sleep(0.1)
        return False

    def test_both_end_at_the_limit(self):
        with self.assertRaises(subprocess.TimeoutExpired) as past:
            process_tree.run([sys.executable, "-I", "-c", STARTS_ANOTHER], 10)
        self.assertTrue(self.gone(int(past.exception.output)))

    def test_what_a_program_left_holds_its_output_no_longer_once_it_is_ended(self):
        program = process_tree.Program([sys.executable, "-I", "-c", STARTS_ANOTHER, "leaves"], stdout=subprocess.PIPE)
        child = int(program.stdout.readline())
        self.assertEqual(program.wait(), 0)
        self.assertTrue(runs(child))
        program.end()
        self.assertTrue(self.gone(child))
        self.assertEqual(program.stdout.read(), b"")
        program.stdout.close()
        self.assertEqual(program.returncode, 0)

    def test_what_a_program_leaves_as_it_ends_runs_on(self):
        done = process_tree.run([sys.executable, "-I", "-c", """
import subprocess, sys
child = subprocess.Popen([sys.executable, "-I", "-c", "import time; time.sleep(600)"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
print(child.pid)
"""], 600)
        child = int(done.stdout)
        try:
            self.assertTrue(runs(child))
        finally:
            os.kill(child, 9 if os.name != "nt" else 15)

    def test_an_interrupted_script_ends_all_and_starts_no_more(self):
        program = process_tree.Program([sys.executable, "-I", "-c", "import time; time.sleep(600)"])
        with mock.patch.object(process_tree, "_stopped", False):
            process_tree.stop()
            self.assertIsNotNone(program.returncode)
            with self.assertRaisesRegex(RuntimeError, "stopped"):
                process_tree.Program([sys.executable, "-I", "-c", "import time; time.sleep(600)"])

    @unittest.skipIf(os.name == "nt", "a job object is no number that may be another's")
    def test_a_number_given_to_another_since_is_left_alone(self):
        program = process_tree.Program([sys.executable, "-I", "-c", "pass"])
        program.wait()
        program.pid = os.getpid()
        with mock.patch.object(process_tree.os, "killpg") as ended:
            program.end()
        ended.assert_not_called()


class AConsoleEventsSender(unittest.TestCase):
    def sent(self, program):
        said = io.StringIO()
        with contextlib.redirect_stderr(said):
            return compiler_tests.send_console_event(1, 0, program), said.getvalue().count("crashed")

    @unittest.skipUnless(os.name == "nt", "an exit status that is an NTSTATUS is Windows' own")
    def test_one_that_crashes_is_started_again_a_few_times(self):
        crash = "import os; os._exit(0xC0000005 - (1 << 32))"
        self.assertEqual(self.sent(crash), (f"the sender crashed {compiler_tests.SENDERS} times", compiler_tests.SENDERS))
        with tempfile.TemporaryDirectory() as directory:
            once = os.path.join(directory, "once")
            self.assertEqual(self.sent(f"import os\nif not os.path.exists({once!r}):\n    open({once!r}, 'w').close()\n    {crash[11:]}"), (None, 1))

    @unittest.skipUnless(os.name == "nt", "an exit status that is an NTSTATUS is Windows' own")
    def test_one_that_crashes_once_it_has_sent_has_done_its_work(self):
        self.assertEqual(self.sent("import os; print('sent', flush=True); os._exit(0xC0000005 - (1 << 32))"), (None, 0))

    def test_one_that_cannot_send_is_not_started_again(self):
        self.assertEqual(self.sent("import sys; sys.exit('no console')"), ("no console", 0))


class TheEditsOfALanguageServer(unittest.TestCase):
    """tools/compiler-tests.py makes those of one place in the array's order (#6010)."""

    def edited(self, text, *edits):
        places = lambda line, start, end: {"start": {"line": line, "character": start}, "end": {"line": line, "character": end}}
        return compiler_tests.lsp_edited(text, [{"range": places(*place), "newText": new} for place, new in edits], "m.sb")

    def test_inserts_at_one_place_are_in_the_arrays_order(self):
        self.assertEqual(self.edited("foo()", ((0, 0, 0), "A"), ((0, 0, 0), "B")), "ABfoo()")

    def test_an_insert_is_before_what_replaces_the_text_there(self):
        self.assertEqual(self.edited("foo()", ((0, 0, 0), "await "), ((0, 0, 3), "bar")), "await bar()")

    def test_an_insert_is_after_what_was_replaced_before_it(self):
        self.assertEqual(self.edited("foo()", ((0, 3, 3), "s"), ((0, 0, 3), "bar")), "bars()")

    def test_places_are_of_the_text_as_it_was_in_utf_16(self):
        self.assertEqual(self.edited("\U0001F600a\nbc\n", ((1, 1, 2), "X"), ((0, 2, 3), "long\n"), ((2, 0, 0), "end")), "\U0001F600long\n\nbX\nend")

    def test_edits_that_overlap_are_a_problem_of_the_case(self):
        for edits in ((((0, 0, 3), "bar"), ((0, 1, 2), "x")), (((0, 0, 3), "bar"), ((0, 0, 0), "x")), (((0, 2, 1), "x"),)):
            with self.subTest(edits=edits), self.assertRaisesRegex(compiler_tests.BadTest, "edits of m.sb overlap"):
                self.edited("foo()", *edits)


class TheCompilerHeldToTheCSharp(unittest.TestCase):
    def held(self, *rows):
        """--hold's exit code and what it says, with abc1234 checked out, of
        rows of a commit, a compiler, a measure, its milliseconds and, where
        they are known, the lines of what was checked."""
        where = f"{baseline.platform.system().lower()}-{baseline.platform.machine().lower()}"
        said = io.StringIO()
        with tempfile.TemporaryDirectory() as directory:
            history = pathlib.Path(directory) / "history.tsv"
            history.write_text(baseline.HEADER + "".join(f"2026-12-25\t{commit}\t{compiler}\t{where}\t{measure}\t{ms}\t100\t{lines[0] if lines else '-'}\n"
                                                         for commit, compiler, measure, ms, *lines in rows), encoding="utf-8")
            with mock.patch.object(baseline, "HISTORY", history), mock.patch.object(baseline, "commit", lambda tree: "abc1234+"), \
                    contextlib.redirect_stdout(said):
                return baseline.hold(0.2, 0.1), said.getvalue()

    CSHARP = [("old", "csharp-r2r", "check-A", 1000), ("old", "csharp-r2r", "check-B", 1000)]

    def test_what_this_commit_measured_is_compared(self):
        status, _ = self.held(*self.CSHARP, ("abc1234", "port-release", "check-A", 900), ("abc1234+", "port-release", "check-B", 900))
        self.assertEqual(status, 0)
        status, said = self.held(*self.CSHARP, ("abc1234", "port-release", "check-A", 900), ("abc1234", "port-release", "check-B", 1900))
        self.assertEqual(status, 1)
        self.assertIn("over csharp-r2r", said)

    def test_a_measure_this_commit_did_not_take_is_an_error(self):
        status, said = self.held(*self.CSHARP, ("old", "port-release", "check-A", 900), ("old", "port-release", "check-B", 900),
                                 ("abc1234", "port-release", "check-A", 900), ("abc1234", "port-release", "check-B.C", 900))
        self.assertEqual(status, 1)
        self.assertIn("has rows of check-B on", said)
        self.assertRegex(said, r"check-B\.C +900 +not held")

    def test_a_commit_that_was_not_measured_is_an_error(self):
        status, said = self.held(*self.CSHARP, ("old", "port-release", "check-A", 900), ("old", "port-release", "check-B", 900))
        self.assertEqual(status, 1)
        self.assertIn("no port-release rows of abc1234", said)

    def test_a_check_is_held_for_each_line_of_its_library(self):
        bar = ("old", "csharp-r2r", "check-A", 1000, 10000)
        # Half as many lines again, in half as much time again: no slower.
        status, said = self.held(bar, ("abc1234", "port-release", "check-A", 1500, 15000))
        self.assertEqual(status, 0, said)
        self.assertRegex(said, r"check-A +1500 +1500 .* 1000 ms for 10000 lines, 15000 here")
        # The same time for as many lines, or for fewer, is a slower compiler.
        for lines in (10000, 8000):
            self.assertEqual(self.held(bar, ("abc1234", "port-release", "check-A", 1500, lines))[0], 1)
        self.assertEqual(self.held(bar, ("abc1234", "port-release", "check-A", 1900, 15000))[0], 1)
        # What has no lines is held to the time itself.
        self.assertEqual(self.held(bar, ("abc1234", "port-release", "check-A", 1500))[0], 1)

    def test_what_is_recorded_says_how_long_a_library_was(self):
        rows = [line.split("\t") for line in baseline.HISTORY.read_text(encoding="utf-8").splitlines()]
        self.assertEqual("\t".join(rows[0]) + "\n", baseline.HEADER)
        self.assertEqual({len(row) for row in rows}, {len(rows[0])})
        bars = {(row[3], row[4]): row[7] for row in rows if row[2] == "csharp-r2r" and row[4].startswith("check-")}
        self.assertTrue(bars and all(lines.isdigit() for lines in bars.values()), bars)
        self.assertGreater(baseline.lines_of(baseline.ROOT, "Sable.Core"), 10000)

    def test_the_lines_of_a_module_are_those_its_check_reads(self):
        files = {"Sable.Core/A.sb": "module Sable.Core\n", "Sable.A/A.sb": "module Sable.A\n\nimport Sable.B\n",
                 "Sable.B/B.sb": "module Sable.B\npublic import Sable.B.C\nimport Sable.A\n", "Sable.B.C/C.sb": "module Sable.B.C\n\n\n", "Sable.D/D.sb": "module Sable.D\n" * 100}
        with tempfile.TemporaryDirectory() as directory:
            for name, text in files.items():
                file = pathlib.Path(directory) / "lib" / name
                file.parent.mkdir(parents=True)
                file.write_bytes(text.encode())
            self.assertEqual(baseline.lines_of(pathlib.Path(directory), "Sable.Core"), 1)
            self.assertEqual(baseline.lines_of(pathlib.Path(directory), "Sable.B.C"), 4)
            # Its own three, what it imports, what that imports, and Sable.Core.
            self.assertEqual(baseline.lines_of(pathlib.Path(directory), "Sable.A"), 3 + 3 + 3 + 1)

    def test_each_module_checked_has_a_row_of_the_csharp(self):
        rows = [line.split("\t") for line in baseline.HISTORY.read_text(encoding="utf-8").splitlines()]
        self.assertLessEqual({f"check-{module}" for module in baseline.MODULES}, {row[4] for row in rows if row[2] == "csharp-r2r"})


# A compiler that fails with status 1 at what its first argument names, 'check'
# or a file's name, and otherwise does nothing.
FAILING = """
import sys
if sys.argv[1] in " ".join(sys.argv[2:]):
    print("error: the end of what it said")
    sys.exit(1)
"""


class ACompilerThatFailsIsNoFastOne(unittest.TestCase):
    """#4226: exit code 1 was a measure."""

    def measured(self, fails_at):
        """What baseline.py's main says and exits with."""
        said = io.StringIO()
        with tempfile.TemporaryDirectory() as directory:
            script = pathlib.Path(directory) / "sable.py"
            script.write_text(FAILING, encoding="utf-8")
            real = baseline.run
            with (
                mock.patch.object(baseline, "run", lambda arguments, cwd, environment: real([sys.executable, "-I", str(script), fails_at, *arguments[1:]], cwd, environment)),
                mock.patch.object(sys, "argv", ["baseline.py", "--compiler", "sable", "--runs", "1", "check", "sil", "hello"]),
                contextlib.redirect_stdout(said), contextlib.redirect_stderr(said),
            ):
                try:
                    baseline.main()
                except SystemExit as error:
                    return said.getvalue(), error.code
        return said.getvalue(), 0

    def test_one_that_succeeds_is_measured(self):
        said, status = self.measured("nothing it is asked")
        self.assertEqual(status, 0)
        self.assertRegex(said, r"(?m)^hello-warm +\d+ ms")

    def test_a_measure_that_fails_is_named_with_the_end_of_its_output(self):
        said, status = self.measured("lib/Sable.Text")
        self.assertEqual(status, "baseline: check-Sable.Text failed with exit code 1")
        self.assertIn("error: the end of what it said", said)
        self.assertNotRegex(said, r"(?m)^check-Sable\.Text +\d+ ms")

    def test_so_is_a_build_that_fills_a_cache(self):
        said, status = self.measured("hello-prime")
        self.assertEqual(status, "baseline: the build before the warm measures failed with exit code 1")
        self.assertIn("error: the end of what it said", said)


# What tools/spelling/ makes of words, files and a branch's commits: in a file
# of their own, which is one of us.py's exceptions.
USSpelling = load("spelling/us_tests.py").USSpelling


# A language server that answers at once: with what its argument, a JSON
# object, gives for a method, and with nothing for any other.
SERVER = """
import json, sys
answers = json.loads(sys.argv[1])
def send(message):
    body = json.dumps(message).encode()
    sys.stdout.buffer.write(b"Content-Length: %d\\r\\n\\r\\n" % len(body) + body)
    sys.stdout.buffer.flush()
while True:
    length = 0
    while line := sys.stdin.buffer.readline().strip():
        length = int(line.split(b":")[1])
    message = json.loads(sys.stdin.buffer.read(length))
    method = message["method"]
    if method == answers.get("ends at"):
        sys.exit(34)
    if method == answers.get("garbles"):
        print("Content-Length: 1\\n\\n{", flush=True)
    if method == "exit":
        break
    if method == "textDocument/didOpen":
        send({"method": "textDocument/publishDiagnostics", "params": {"uri": message["params"]["textDocument"]["uri"], "diagnostics": answers.get("diagnostics", [])}})
    if "id" in message:
        send({"id": message["id"], "result": answers.get(method, [])})
"""


class ALanguageServerThatAnswersWrongly(unittest.TestCase):
    RIGHT = {
        "textDocument/completion": [{"label": name} for name in lsp_bench.NAMES],
        "textDocument/hover": {"contents": {"kind": "markdown", "value": "fn total(_ quantity: Int) -> Int"}},
        "textDocument/references": [{}, {}],
    }

    def measured(self, answers):
        """The benchmark's exit code and errors, of a server with these answers."""
        with tempfile.TemporaryDirectory() as folder:
            script = os.path.join(folder, "server.py")
            with open(script, "w", encoding="utf-8") as out:
                out.write(SERVER)

            begin = subprocess.Popen
            told = io.StringIO()
            arguments = ["--files", "2", "--sites", "1", "--asks", "2", "--pause", "0", "--server", "it"]
            with mock.patch.object(tempfile, "tempdir", folder), mock.patch.object(lsp_bench.time, "sleep"), \
                    mock.patch.object(lsp_bench.subprocess, "Popen", lambda _, **given: begin([sys.executable, "-I", script, json.dumps(answers)], **given)), \
                    contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(told):
                try:
                    status = lsp_bench.main(arguments)
                finally:
                    # However it ends, its project is gone (#6020).
                    self.assertEqual(os.listdir(os.path.join(folder, "sable-lsp-bench")), [])
                return status, told.getvalue()

    def test_one_that_ends_fails_the_run_at_once(self):
        """#6019: the run waited five minutes for a server that had crashed."""
        for method in ("initialize", "textDocument/didOpen", "textDocument/hover"):
            started = time.monotonic()
            with self.assertRaisesRegex(RuntimeError, "the server ended with exit code 34"):
                self.measured({**self.RIGHT, "ends at": method})
            self.assertLess(time.monotonic() - started, 60)

    def test_one_that_says_no_message_fails_it_too(self):
        with self.assertRaisesRegex(RuntimeError, "the server's output could not be read"):
            self.measured({**self.RIGHT, "garbles": "textDocument/hover"})

    def test_each_latency_it_reports_is_recorded(self):
        """#6018: the name of one had a space, and was passed over."""
        said = io.StringIO()
        with mock.patch.object(lsp_bench.sys, "stdout", said):
            print("first diagnostics: 12 ms after start (0 in the open file)")
            for name in baseline.LSP_REPORTS:
                lsp_bench.report(name, [1.0, 2.0])
        self.assertLessEqual({("lsp-after-dot-p50", 1.0, 0.0), ("lsp-after-dot-p95", 2.0, 0.0), ("lsp-hover-p50", 1.0, 0.0), ("lsp-first-diagnostics", 12.0, 0.0)},
                             set(baseline.lsp_results(said.getvalue())))
        source = pathlib.Path(HERE, "lsp-bench.py").read_text(encoding="utf-8")
        self.assertEqual(re.findall(r'^    report\("(.*)", ', source, re.M), list(baseline.LSP_REPORTS))
        with self.assertRaisesRegex(SystemExit, "has no line of after-dot$"):
            baseline.lsp_results(re.sub("after-dot", "after '.'", said.getvalue()))

    def test_right_answers_are_measured(self):
        self.assertNotEqual(self.measured(self.RIGHT)[0], 2)

    def test_a_server_that_answers_nothing_fails(self):
        status, said = self.measured({})
        self.assertEqual(status, 2)
        self.assertIn("a completion after 'let probe0 = o' lacks 'other'", said)
        self.assertIn("2 of 2 hovers", said)
        self.assertIn("2 of 2 references", said)

    def test_a_member_list_without_the_member_fails(self):
        names = [{"label": name} for name in lsp_bench.NAMES if name != "total"]
        status, said = self.measured({**self.RIGHT, "textDocument/completion": names})
        self.assertEqual(status, 2)
        self.assertIn("a completion after 'let probe0 = other.' lacks 'total'", said)

    def test_errors_before_the_first_edit_fail(self):
        status, said = self.measured({**self.RIGHT, "diagnostics": [{}, {}]})
        self.assertEqual(status, 2)
        self.assertIn("2 diagnostics in the open file", said)

    def test_a_name_being_declared_may_have_no_completion(self):
        statement = "let probe1 = other.total(mine + theirs)"
        self.assertIsNone(lsp_bench.expected(statement, len("let pro")))
        self.assertIsNone(lsp_bench.expected(statement, len("let probe1 =")))
        self.assertEqual(lsp_bench.expected(statement, len("let probe1 = other.to")), "total")
        self.assertEqual(lsp_bench.expected(statement, len("let probe1 = other.total(m")), "mine")

    def test_one_late_answer_is_not_the_percentile(self):
        self.assertEqual(lsp_bench.percentile([1.0] * 38 + [50.0] * 2, 95), 1.0)


class ACollectorsLogOfSignalsSentAtOnce(unittest.TestCase):
    """conformance/otel/run.py's reading of the debug exporter's text."""

    @classmethod
    def setUpClass(cls):
        cls.otel = load("conformance/otel/run.py")

    TIME = "2026-12-31T11:56:08.844Z\tinfo\t"
    END = '\t{"kind": "exporter", "name": "debug"}\n'

    def test_a_signals_text_is_found_after_anothers(self):
        log = (self.TIME + "Metrics" + self.END + self.TIME + "Traces" + self.END
               + self.TIME + "ResourceSpans #0\nSpan #0\n" + self.END
               + self.TIME + "ResourceMetrics #0\nMetric #0\n" + self.END
               + self.TIME + "Starting shutdown...\n")
        self.assertEqual(self.otel.debug_text(log, "traces"), "ResourceSpans #0\nSpan #0\n")
        self.assertEqual(self.otel.debug_text(log, "metrics"), "ResourceMetrics #0\nMetric #0\n")
        self.assertEqual(self.otel.debug_text(log, "logs"), "\n")

    def test_text_that_follows_the_head_with_no_time_of_its_own_is_read(self):
        log = self.TIME + "Logs" + self.END + "ResourceLog #0\nObservedTimestamp: 5\n" + self.END + self.TIME + "done\n"
        self.assertEqual(self.otel.debug_text(log, "logs"), "ResourceLog #0\nObservedTimestamp: 0\n")


class AGrpcClientThatEndsEarly(unittest.TestCase):
    """conformance/grpc/run.py's tally of the cases it asked for."""

    @classmethod
    def setUpClass(cls):
        cls.grpc = load("conformance/grpc/run.py")

    def said(self, output, status=0, says_ok=True, error=b""):
        with mock.patch.object(self.grpc.process_tree, "run", lambda command, limit: subprocess.CompletedProcess(command, status, output, error)):
            return self.grpc.run_case("ping_pong", ["client"], says_ok)

    def test_a_case_passes_as_its_client_says_so_and_ends_with_0(self):
        self.assertEqual(self.said(b"ok ping_pong\n"), "ok ping_pong")
        self.assertEqual(self.said(b"", says_ok=False), "ok ping_pong")

    def test_a_case_nothing_is_said_of_has_failed(self):
        for status in (0, 134):
            self.assertEqual(self.said(b"", status), f"failed ping_pong: the client ended with {status} and said nothing of it")
            self.assertEqual(self.said(b"ok empty_unary\n", status), f"failed ping_pong: the client ended with {status}: ok empty_unary")

    def test_a_case_that_failed_has_its_clients_words(self):
        self.assertEqual(self.said(b"failed ping_pong: a: b\n", 1), "failed ping_pong: a: b")
        self.assertEqual(self.said(b"one\ntwo\n", 1, says_ok=False), "failed ping_pong: the client ended with 1: two")

    def test_a_client_that_ends_badly_after_its_case_has_failed_it(self):
        self.assertEqual(self.said(b"ok ping_pong\n", 134, error=b"fatal error\n"), "failed ping_pong: the client ended with 134: fatal error")

    def test_a_case_past_its_limit_has_failed_and_the_next_runs(self):
        def run(command, limit):
            if command[-1] == "large_unary":
                raise subprocess.TimeoutExpired(command, limit)
            return subprocess.CompletedProcess(command, 0, f"ok {command[-1]}\n".encode(), b"")

        said = io.StringIO()
        with mock.patch.object(self.grpc.process_tree, "run", run), contextlib.redirect_stdout(said):
            result = self.grpc.run_client(1, None, ["empty_unary", "large_unary", "ping_pong"])
        self.assertEqual(result, 1)
        self.assertEqual(said.getvalue(), "failed large_unary: it took more than 120 s\ninterop: 2 passed, 1 failed\n")


class AServerOfASuitesScript(unittest.TestCase):
    """#6098: conformance/common.py's server, which was left running when it
    did not listen in time."""

    SLEEPS = "import time\nwhile True: time.sleep(1)"
    LISTENS = "import socket, sys, time\ns = socket.create_server(('127.0.0.1', int(sys.argv[1])))\nprint('here', flush=True)\nwhile True: time.sleep(1)"

    def served(self, program, seconds, **options):
        """What ended the script, the line it was given, and the process."""
        made, real, line = [], common.process_tree.Program, None
        [port] = common.free_ports(1)

        def start(*arguments, **given):
            made.append(real(*arguments, **given))
            return made[-1]

        with mock.patch.object(common.process_tree, "Program", start):
            try:
                with common.serving([sys.executable, "-I", "-c", program, str(port)], [port], seconds=seconds, **options) as line:
                    self.assertIsNone(made[0].poll())
                why = None
            except SystemExit as end:
                why = str(end.code).replace(str(port), "PORT")
        self.assertIsNotNone(made[0].poll())
        return why, line

    def test_one_that_does_not_listen_is_stopped(self):
        self.assertEqual(self.served(self.SLEEPS, 0.3), ("nothing listened on PORT", None))

    def test_one_that_says_nothing_is_stopped(self):
        self.assertEqual(self.served(self.SLEEPS, 0.3, says_line=True), ("the server said nothing in 0.3 s", None))

    def test_one_that_ends_is_said_to(self):
        self.assertEqual(self.served("raise SystemExit(3)", 60), ("the server ended with 3 before it listened", None))

    def test_one_that_listens_serves_and_is_stopped(self):
        self.assertEqual(self.served(self.LISTENS, 60, says_line=True), (None, "here"))

    def test_free_ports_are_each_another(self):
        self.assertEqual(len(set(common.free_ports(50))), 50)


class ATimeTheSystemMeasuresAsNothing(unittest.TestCase):
    """#6485: processor time that moves in steps longer than the benchmark."""

    # Eight samples of 6 ms, by a clock that moves every 15.6 ms.
    TICKS = [0.0, 0.0, 15_625_000.0, 0.0, 0.0, 15_625_000.0, 0.0, 0.0]

    def measured(self, sable, dotnet):
        benchmark = compare.Benchmark(pathlib.Path("library/small"))
        benchmark.ports["dotnet"] = pathlib.Path("small.cs")
        runner = compare.Runner({"sable": "sable", "dotnet": "dotnet"}, pathlib.Path("."), mock.MagicMock())
        with (
            mock.patch.object(runner, "sable", return_value=(sable, sable, (64, 1), "same")),
            mock.patch.object(runner, "port", return_value=(dotnet, dotnet, (128, None), "same")),
        ):
            runner.measure(benchmark)
        return benchmark

    def test_it_is_not_a_time_of_0(self):
        for sable, dotnet, row in (
            (self.TICKS, [8e6] * 8, ["small", "not measured", "8 ms", "—"]),
            ([8e6] * 8, self.TICKS, ["small", "8 ms", "not measured", "—"]),
            ([4e6] * 8, [8e6] * 8, ["small", "4 ms", "8 ms", "0.50×"]),
        ):
            with self.subTest(row=row):
                benchmark = self.measured(sable, dotnet)
                rows, best = compare.table([benchmark], ["dotnet"], lambda b: b.ns, compare.duration, "")
                self.assertEqual(rows[1], row)
                self.assertEqual(best, [[1]] if "0.50×" in row else [[]])
                self.assertEqual(rows[2][-1], "0.50× of 1" if "0.50×" in row else "—")

    def test_it_is_named_with_the_reason_and_its_memory_kept(self):
        benchmark = self.measured(self.TICKS, [8e6] * 8)
        self.assertEqual([language for language, _ in benchmark.unmeasured()], ["sable"])
        self.assertEqual(benchmark.bytes, {"sable": 64, "dotnet": 128})

    def test_nor_is_a_whole_process(self):
        benchmark = compare.Benchmark(pathlib.Path("library/startup"))
        runner = compare.Runner({"sable": "sable"}, pathlib.Path("."), mock.MagicMock())
        with (
            mock.patch.object(runner, "executable", return_value=["startup"]),
            mock.patch.object(compare, "run_timed", return_value=(0, 0.0)),
        ):
            runner.whole(benchmark)
        self.assertEqual(benchmark.whole, {"sable": None})
        self.assertEqual(len(list(benchmark.unmeasured())), 1)


class ABenchmarkThatHangs(unittest.TestCase):
    """#6052: one that never ended cost the run every other's numbers."""

    HANGS = [sys.executable, "-I", "-c", "import time; print('so far', flush=True); time.sleep(600)"]

    def setUp(self):
        for patch in (mock.patch.object(compare, "limit", 2), contextlib.redirect_stderr(io.StringIO())):
            self.said = patch.__enter__()
            self.addCleanup(patch.__exit__, None, None, None)

    def runner(self, *languages):
        return compare.Runner({language: language for language in ("sable", *languages)}, pathlib.Path("."), mock.MagicMock())

    def test_its_row_says_so_and_the_rest_are_measured(self):
        benchmark = compare.Benchmark(pathlib.Path("library/small"))
        benchmark.ports["rust"], benchmark.ports["c"] = pathlib.Path("small.rs"), pathlib.Path("small.c")
        runner = self.runner("rust", "c")
        with (
            mock.patch.object(runner, "sable", return_value=([8e6], [8e6], (64, 1), "same")),
            mock.patch.object(runner, "port", side_effect=lambda _, language: compare.run_command(self.HANGS) if language == "rust" else ([4e6], [4e6], (64, 1), "same")),
        ):
            runner.measure(benchmark)
        self.assertEqual(benchmark.errors, {"rust": "timed out"})
        self.assertEqual(benchmark.ns, {"sable": 8e6, "c": 4e6})
        self.assertRegex(self.said.getvalue(), r"stopped after 2 seconds: .*\n.*so far")
        rows, _ = compare.table([benchmark], ["rust", "c"], lambda b: b.ns, compare.duration, "")
        self.assertIn("timed out", rows[1])

    def test_without_sables_numbers_no_port_is_asked(self):
        benchmark = compare.Benchmark(pathlib.Path("library/small"))
        benchmark.ports["rust"] = pathlib.Path("small.rs")
        runner = self.runner("rust")
        with mock.patch.object(runner, "sable", side_effect=lambda _: compare.run_command(self.HANGS)), mock.patch.object(runner, "port") as port:
            runner.measure(benchmark)
        self.assertEqual(benchmark.errors, {"sable": "timed out"})
        port.assert_not_called()

    def test_a_whole_process_is_run_no_more_once_it_hung(self):
        benchmark = compare.Benchmark(pathlib.Path("programs/small"))
        benchmark.ports["rust"] = pathlib.Path("small.rs")
        runner = self.runner("rust")
        ran = []
        real = compare.run_timed
        with (
            mock.patch.object(runner, "executable", lambda _, language: self.HANGS if language == "rust" else [sys.executable, "-I", "-c", "sum(range(3_000_000))"]),
            mock.patch.object(compare, "run_timed", lambda command, cwd: ran.append(command is not None and "so far" in command[-1]) or real(command, cwd)),
        ):
            runner.whole(benchmark)
        self.assertEqual(benchmark.errors, {"rust": "timed out"})
        self.assertEqual((ran.count(True), ran.count(False)), (1, compare.WHOLE_RUNS))
        self.assertGreater(benchmark.whole["sable"], 0)

    def test_a_build_that_hangs_builds_nothing(self):
        real = compare.run_command
        with mock.patch.object(compare, "harness_option", return_value="--output"), mock.patch.object(compare, "run_command", lambda command, **options: real(self.HANGS)):
            self.assertIsNone(compare.build_side("sable", pathlib.Path("."), "base", pathlib.Path("library/small"), dict(os.environ)))
        self.assertIn("the base's compiler does not build library/small: timed out", self.said.getvalue())


class WhatABenchmarkScriptSaysOfItself(unittest.TestCase):
    """#6054: --help named options and did not say what they are."""

    def said(self, script, *arguments):
        return subprocess.run([sys.executable, "-I", "-X", "utf8", os.path.join(HERE, "bench", script), *arguments], capture_output=True, text=True, encoding="utf-8")

    def test_help_has_the_description_and_a_line_for_each_option(self):
        for script, module in (("compare.py", compare), ("arc_overhead.py", arc_overhead)):
            with self.subTest(script=script):
                done = self.said(script, "--help")
                self.assertEqual(done.returncode, 0, done.stderr)
                self.assertIn(module.__doc__.strip(), done.stdout)
                options = done.stdout.split("\noptions:\n")[1]
                # An option is followed by its help, on its line or the next.
                for option in re.findall(r"(?m)^  (--.+(?:\n {10,}.+)*)", options):
                    self.assertRegex(option, r"^--\S+ \S+\s{2,}\S", option)

    def test_a_measuring_option_is_refused_with_a_base(self):
        for name, value in (("--samples", "3"), ("--warm-up-ms", "0"), ("--sample-ms", "5"), ("--budget-ms", "9"), ("--require", "rust")):
            done = self.said("compare.py", "--base", "sable", name, value)
            self.assertEqual(done.returncode, 2, name)
            self.assertIn(f"error: {name} is of the comparison with other languages", done.stderr)


class EventsSeqHasAlready(unittest.TestCase):
    """#6080: conformance/clef/run.py against a stand-in for Seq, which keeps
    what every run sends, and a stand-in for events.sb."""

    WANTED = [["Information", "one", "one", "one"], ["Error", "two", "two", "two"], ["Error", "two", "two", "two"]]

    def setUp(self):
        self.clef = load("conformance/clef/run.py")
        self.stored = []

    def run_once(self, changed=lambda events: events):
        """The run's exit status and what it says, Seq given the events `changed` makes of those wanted."""
        def sent(command, **_):
            name, seq, url, *mark = command
            self.assertEqual((name, seq, url), ("events", "seq", "http://127.0.0.1:1"))
            self.stored += [{"Level": level, "RenderedMessage": message, "Run": "".join(mark)} for level, message, *_ in changed(self.WANTED)]
            return subprocess.CompletedProcess(command, 0, "".join(json.dumps(want) + "\n" for want in self.WANTED).encode())

        def opened(url, timeout):
            asked = self.clef.urllib.parse.parse_qs(self.clef.urllib.parse.urlsplit(url).query)["filter"][0]
            run = re.search(r'Run = "(\w+)"', asked)
            return io.BytesIO(json.dumps([event for event in self.stored if run is None or event["Run"] == run[1]]).encode())

        said = io.StringIO()
        with mock.patch.object(self.clef.subprocess, "run", sent), mock.patch.object(self.clef.urllib.request, "urlopen", opened), \
                mock.patch.object(self.clef.time, "sleep"), contextlib.redirect_stdout(said):
            return self.clef.run_seq("http://127.0.0.1:1/", "events"), said.getvalue()

    def test_a_wrong_event_fails_in_the_second_run_too(self):
        self.assertEqual(self.run_once()[0], 0)
        self.assertEqual(self.run_once()[0], 0)
        status, said = self.run_once(lambda events: [["Warning", *events[0][1:]], *events[1:]])
        self.assertEqual(status, 1)
        self.assertIn("FAILED Information 'one': not among the 3 events Seq has of this run", said)
        self.assertIn("FAILED Warning 'one': Seq has it, and it was not sent", said)

    def test_as_many_must_come_back_as_were_sent(self):
        self.assertEqual(self.run_once(lambda events: events[:2])[0], 1)
        self.assertEqual(self.run_once(lambda events: [*events, events[0]])[0], 1)


class AGeneratorThatWasNotTested(unittest.TestCase):
    """#6102: conformance/random/run.py with stand-ins: a program that streams
    without end, or not at all, and a PractRand that reads some of it."""

    PROGRAM = """
import sys
if sys.argv[1] == "floats":
    sys.exit("no floats")
while True:
    sys.stdout.buffer.write(bytes(65536))
"""
    # It reads 1 MB, or what there is, and says a report of the size given.
    PRACTRAND = """
import sys
read = len(sys.stdin.buffer.read(1 << 20))
print("rng=RNG_stdin64, seed=unknown\\nlength= 512 megabytes (2^29 bytes), time= 1 seconds\\n  no anomalies")
print("length= SAID, time= 2 seconds\\n  no anomalies" if read else "length= 0 bytes")
"""

    def run_script(self, *arguments, said="1 gigabyte (2^30 bytes)"):
        random, output = load("conformance/random/run.py"), io.StringIO()
        with (
            tempfile.TemporaryDirectory() as directory,
            mock.patch.object(random, "build", lambda _: "program"),
            mock.patch.object(sys, "argv", ["run.py", "RNG_test", *arguments]),
            contextlib.redirect_stdout(output), contextlib.redirect_stderr(output),
            self.assertRaises(SystemExit) as end,
        ):
            sources = {"program": self.PROGRAM, "RNG_test": self.PRACTRAND.replace("SAID", said)}
            for name, source in sources.items():
                pathlib.Path(directory, name + ".py").write_text(source, encoding="utf-8")

            def standing_in(real):
                return lambda command, **options: real([sys.executable, "-I", os.path.join(directory, pathlib.Path(command[0]).name + ".py"), *command[1:]], **options)

            # Of the script alone: `run` starts what it runs by the real `Popen`.
            its_own = types.SimpleNamespace(**{**vars(subprocess), "Popen": standing_in(subprocess.Popen), "run": standing_in(subprocess.run)})
            with mock.patch.object(random, "subprocess", its_own):
                random.main()
        return end.exception.code, output.getvalue()

    def test_one_tested_to_the_size_asked_for_passes(self):
        code, said = self.run_script("--size", "1GB", "pcg64")
        self.assertEqual(code, 0, said)
        self.assertRegex(said, r"pcg64 +1 passed +0 failed")

    def test_a_program_that_ended_first_fails_with_what_it_said(self):
        code, said = self.run_script("--size", "1GB", "floats")
        self.assertEqual(code, 1)
        self.assertIn("FAIL floats: the program ended with 1 before PractRand did, saying: no floats", said)

    def test_a_report_of_another_size_fails(self):
        code, said = self.run_script("--size", "8GB", "pcg64")
        self.assertEqual(code, 1)
        self.assertIn("FAIL pcg64: the last result is of 1073741824 bytes, not 8589934592", said)

    def test_a_name_there_is_not_is_refused(self):
        for arguments, why in ((["pcg64", "pgc64"], "no generator 'pgc64'"), (["--size", "much", "pcg64"], "'much' is no size")):
            code, said = self.run_script(*arguments)
            self.assertEqual(code, 2)
            self.assertIn(why, said)


class AnHttpReportWithNothingInIt(unittest.TestCase):
    """conformance/http/run.py's count of stand-ins for h2spec and REDbot."""

    @classmethod
    def setUpClass(cls):
        cls.http = load("conformance/http/run.py")

    def counted(self, count, run):
        said = io.StringIO()
        with mock.patch.object(self.http.subprocess, "run", run), contextlib.redirect_stdout(said):
            result = count()
        return result, said.getvalue()

    def h2spec(self, report, status=0):
        def run(command, **_):
            if report is not None:
                pathlib.Path(command[command.index("-j") + 1]).write_text(report, encoding="utf-8")
            return subprocess.CompletedProcess(command, status)
        return self.counted(lambda: self.http.h2spec("h2spec", [1, 2, 3]), run)

    def redbot(self, entries, status=0):
        reply = json.dumps({"log": {"entries": entries}}).encode()
        return self.counted(
            lambda: self.http.redbot(["redbot"], "127.0.0.1", 1, "/a.txt"), lambda command, **_: subprocess.CompletedProcess(command, status, reply, b""))

    def test_an_h2spec_report_without_a_case_fails(self):
        for report in ("<testsuites></testsuites>", "<testsuites><testsuite tests='0'/></testsuites>", None):
            result, said = self.h2spec(report, 2)
            self.assertEqual(result, 1)
            self.assertIn("it ended with 2", said)

    def test_an_h2spec_report_of_cases_is_counted(self):
        case = "<testcase package='http2/1' classname='x'>%s</testcase>"
        result, said = self.h2spec(f"<testsuites>{case % ''}{case % ''}</testsuites>")
        self.assertEqual(result, 0)
        self.assertIn("h2spec, TLS: 2 passed, 0 failed, 0 skipped", said)
        self.assertEqual(self.h2spec(f"<testsuites>{case % ''}{case % '<failure>no</failure>'}</testsuites>", 1)[0], 1)

    def test_an_answer_redbot_never_looked_at_fails(self):
        for entries in ([], [{}], [{"_red_messages": []}], [{"_red_messages": None}], [{"messages": [{"level": "GOOD"}]}]):
            result, said = self.redbot(entries)
            self.assertEqual(result, 1, entries)
            self.assertIn("REDbot: 0 answers passed", said)

    def test_an_answer_with_good_notes_passes(self):
        good = [{"_red_messages": [{"level": "GOOD", "note_id": "x"}]}]
        self.assertEqual(self.redbot(good)[0], 0)
        self.assertEqual(self.redbot(good, 1)[0], 1)
        self.assertEqual(self.redbot([{"_red_messages": [{"level": "BAD", "note_id": "x"}]}])[0], 1)


class ACompressorThatFailsAtOneLevel(unittest.TestCase):
    """#4222: conformance/compression/run.py gave the command what the command
    itself had written at the level before."""

    CODE = "import gzip, sys; sys.stdout.buffer.write(gzip.{}(sys.stdin.buffer.read() if len(sys.argv) < 2 else open(sys.argv[1], 'rb').read()))"

    def tallied(self, fails_at):
        script = load("conformance/compression/run.py")

        def question(asked, codec, source, target, level=None):
            if asked == "compress" and level == fails_at:
                return "other when decompressed"
            data = pathlib.Path(source).read_bytes()
            data = gzip.compress(data) if asked == "compress" else gzip.decompress(data)
            pathlib.Path(target).write_bytes(data)
            return str(len(data))

        tally = script.Tally()
        with (
            tempfile.TemporaryDirectory() as directory,
            contextlib.redirect_stdout(io.StringIO()),
            mock.patch.object(script, "LEVELS", {"gzip": range(0, 10)}),
            mock.patch.object(script, "READERS", {"gzip": [sys.executable, "-I", "-c", self.CODE.format("decompress")]}),
            mock.patch.object(script, "WRITERS", {"gzip": lambda level: [sys.executable, "-I", "-c", self.CODE.format("compress")]}),
            mock.patch.object(script.shutil, "which", lambda name: name if name == "gzip" else None),
        ):
            corpus = pathlib.Path(directory, "corpus.txt")
            corpus.write_bytes(b"some text, some text\n" * 9)
            script.check_commands(question, pathlib.Path(directory), tally, [str(corpus)])
        return [tally.part(part)[:2] for part in ("gzip command reads", "gzip command writes")]

    def test_the_level_is_a_failure(self):
        self.assertEqual(self.tallied(None), [[10, 0], [10, 0]])
        self.assertEqual(self.tallied(5), [[9, 1], [10, 0]])
        self.assertEqual(self.tallied(0), [[9, 1], [10, 0]])


class BytesThatWereNotCompared(unittest.TestCase):
    """#6081: conformance/compression/run.py counted a file as passed that was
    read, though no command said what it holds."""

    CODE = "import gzip, sys; data = gzip.decompress(open(sys.argv[1], 'rb').read()); sys.exit(1) if data == b'refused' else sys.stdout.buffer.write(data)"

    def tallied(self, commands, wrong=()):
        """The counts, by part, of zstd's and xz's files, here gzip's under
        those names: with these commands there, and the files of `wrong` read
        by Sable as something else."""
        script = load("conformance/compression/run.py")

        def question(asked, codec, source, target, level=None):
            if asked == "dictionary":
                return "1"
            data = pathlib.Path(source).read_bytes()
            data = gzip.compress(data) if asked == "compress" else gzip.decompress(data)
            pathlib.Path(target).write_bytes(b"something else" if pathlib.Path(source).name in wrong else data)
            return str(len(data))

        tally = script.Tally()
        with (
            tempfile.TemporaryDirectory() as directory,
            contextlib.redirect_stdout(io.StringIO()),
            mock.patch.object(script, "LEVELS", {"zstd": range(1, 3)}),
            mock.patch.object(script, "READERS", {codec: [sys.executable, "-I", "-c", self.CODE] for codec in ("zstd", "xz", "lzma", "lzip")}),
            mock.patch.object(script.shutil, "which", lambda name: name if name in commands else None),
        ):
            data = pathlib.Path(directory)
            for name, holds in (("zstd/tests/golden-decompression/a.zst", b"a"), ("zstd/tests/golden-dictionaries/d", b"d"), ("xz/tests/files/good-a.xz", b"a"),
                                ("xz/tests/files/good-b.xz", b"refused"), ("xz/tests/files/good-a.lzma", b"a"), ("xz/tests/files/good-a.lz", b"a")):
                (data / name).parent.mkdir(parents=True, exist_ok=True)
                (data / name).write_bytes(gzip.compress(holds))
            (data / "zstd/tests/golden-decompression-errors").mkdir()
            (data / "zstd/tests/golden-compression").mkdir()
            script.check_zstd(question, data, tally, data)
            script.check_xz(question, data, tally, data)
        return {part: (passed, failed, sum(skipped.values())) for part, (passed, failed, skipped) in tally.parts.items()}, tally

    def test_with_no_command_a_file_read_is_a_skip_that_says_so(self):
        counts, tally = self.tallied(())
        self.assertEqual(counts, {"zstd frames": (0, 0, 1), "xz good files": (0, 0, 2), "lzma good files": (0, 0, 1), "lzip good files": (0, 0, 1)})
        self.assertEqual(list(tally.part("lzip good files")[2]), ["read, its bytes not compared: no lzip command"])

    def test_a_command_says_what_a_file_holds(self):
        counts, tally = self.tallied(("zstd", "xz", "lzip"))
        self.assertEqual(counts, {"zstd frames": (1, 0, 0), "xz good files": (1, 0, 1), "lzma good files": (1, 0, 0), "lzip good files": (1, 0, 0)})
        self.assertEqual(list(tally.part("xz good files")[2]), ["read, its bytes not compared: xz refuses it"])
        counts, _ = self.tallied(("zstd", "xz", "lzip"), wrong=("a.zst", "good-a.lz"))
        self.assertEqual((counts["zstd frames"], counts["lzip good files"]), ((0, 1, 0), (0, 1, 0)))


def in_the_systems_encoding(source):
    """The lines of a script that read or write text and name no encoding,
    which is then the system's: Windows' is not UTF-8."""
    lines = []
    for call in ast.walk(ast.parse(source)):
        if not isinstance(call, ast.Call):
            continue
        named = {keyword.arg: keyword.value for keyword in call.keywords}
        of = ast.unparse(call.func.value) if isinstance(call.func, ast.Attribute) else ""
        name = call.func.attr if of else getattr(call.func, "id", "")
        if name == "read_text":
            text = not call.args
        elif name == "write_text":
            text = len(call.args) < 2
        elif name == "open" and of not in ("Image", "gzip", "os", "tarfile"):
            # A path's own 'open' has the mode first.
            mode = [*call.args[0 if of else 1:], named.get("mode")][0]
            text = mode is None or "b" not in ast.unparse(mode)
        else:
            text = name in ("Popen", "check_output", "run") and ("text" in named or "universal_newlines" in named)
        if text and "encoding" not in named:
            lines.append(call.lineno)
    return sorted(lines)


class TextIsUtf8(unittest.TestCase):
    def test_every_script_names_it(self):
        found = [f"{path.relative_to(HERE).as_posix()}:{line}" for path in sorted(pathlib.Path(HERE).rglob("*.py"))
                 for line in in_the_systems_encoding(path.read_text(encoding="utf-8"))]
        self.assertEqual(found, [], "these read or write text with no encoding=\"utf-8\"")

    def test_what_names_none_is_found(self):
        source = """path.read_text()
path.write_text(text)
open(path)
open(path, "w")
path.open("a")
subprocess.run(command, text=True)
path.read_text(encoding="utf-8")
path.write_text(text, "utf-8")
open(path, "rb")
path.open("wb")
subprocess.run(command, capture_output=True)
Image.open(path)
"""
        self.assertEqual(in_the_systems_encoding(source), [1, 2, 3, 4, 5, 6])


class CountsThatAreNotMeasured(unittest.TestCase):
    """What tools/bench/arc_overhead.py adds counts to, and what it ends at."""

    IR = """define internal void @sable.%s(ptr %%object) #2 {
entry:
  %%none = icmp eq ptr %%object, null
  br i1 %%none, label %%done, label %%present

present:                                          ; preds = %%entry
  %%flags = load i32, ptr %%object, align 4
  br label %%done

done:                                             ; preds = %%present, %%entry
  ret void
}
"""

    def test_both_of_the_compilers_functions_count_more(self):
        ir = arc_overhead.counting_ir(self.IR % "retain" + "\n" + self.IR % "release")
        retain, release = ir.split("define internal void @sable.release")
        self.assertEqual(retain.count("call void @sable_extra_count(ptr %object)"), 1)
        self.assertEqual(release.count("call void @sable_extra_count(ptr %object)"), 1)
        self.assertLess(release.index("%extraAlive = "), release.index("%flags = "))

    def test_the_runtimes_functions_count_more(self):
        memory = pathlib.Path(HERE).parent / "runtime" / "memory.c"
        source = arc_overhead.counting_memory(memory.read_text(encoding="utf-8"))
        self.assertEqual(source.count("sable_extra_count(pointer);"), 2)

    def test_nothing_to_add_to_is_an_error(self):
        for name, more in (("retain", arc_overhead.counting_ir), ("release", arc_overhead.counting_ir), ("sable_retain", arc_overhead.counting_memory)):
            with self.subTest(name), self.assertRaisesRegex(SystemExit, "is found 0 times, not once"):
                more({"retain": self.IR % "release", "release": self.IR % "retain"}.get(name, "int main(void);\n"))

    def test_a_program_that_made_no_extra_counts_is_an_error(self):
        said = "sable: allocations 460001, retains 307234, releases 767235\n"
        with self.assertRaisesRegex(SystemExit, "extra counts for 0 of its 307234 retains"):
            arc_overhead.extra_counts("sort", said)
        self.assertEqual(arc_overhead.extra_counts("sort", f"extra counts {614468 * arc_overhead.TIMES}\n{said}"), 614468)
        with self.assertRaisesRegex(SystemExit, "says no counts"):
            arc_overhead.extra_counts("sort", "")


class DataThatIsNotThere(unittest.TestCase):
    """#4223: a conformance script that found no case ended with 0."""

    def finished(self, tally):
        said = io.StringIO()
        with contextlib.redirect_stdout(said), self.assertRaises(SystemExit) as end:
            tally.finish()
        return end.exception.code, said.getvalue()

    def run_script(self, path, *arguments, answer=lambda line: ""):
        """A script's exit code and what it says, with no program built: each request is given `answer`'s."""
        said = io.TextIOWrapper(io.BytesIO(), encoding="utf-8", newline="\n")
        with (
            mock.patch.object(common, "build", lambda program: program),
            mock.patch.object(common, "ask", lambda program, lines: [answer(line) for line in lines]),
            mock.patch.object(sys, "argv", [path, *map(str, arguments)]),
            contextlib.redirect_stdout(said), contextlib.redirect_stderr(said),
            self.assertRaises(SystemExit) as end,
        ):
            script = load("conformance/" + path)
            # Some run as they are loaded, and end there; some are given their arguments.
            sys.exit(script.main([str(argument) for argument in arguments]) if script.main.__code__.co_argcount else script.main())
        said.seek(0)
        return end.exception.code, said.read()

    def test_a_tally_of_nothing_fails(self):
        code, said = self.finished(common.Tally())
        self.assertEqual(code, 1)
        self.assertIn("no case was found", said)

    def test_a_suite_that_is_not_there_is_named_and_is_no_case(self):
        tally, asked = common.Tally(), []
        tally.suites(asked, {"One": lambda: None, "Two": lambda: None})
        code, said = self.finished(tally)
        self.assertEqual(code, 1)
        self.assertRegex(said, r"One +0 passed +0 failed +1 skipped  \(1 not there\)\nTwo ")
        # Beside a suite that is, it is a skip like the rest.
        for there in (lambda: asked.append("a case"), lambda: tally.skip("Two", "for its size")):
            tally = common.Tally()
            tally.suites(asked, {"One": lambda: None, "Two": there})
            self.assertEqual(set(tally.parts), {"One"} | ({"Two"} if tally.count() == 2 else set()))
        self.assertEqual(self.finished(tally)[0], 0)

    def test_a_tally_whose_every_case_is_skipped_passes(self):
        tally = common.Tally()
        tally.skip("WebP", "no dwebp on PATH")
        self.assertEqual(self.finished(tally)[0], 0)

    def test_a_known_failure_is_counted_and_one_that_passes_fails(self):
        tally = common.Tally()
        tally.check("one", True, "")
        tally.known("one", False, "by design", "a")
        tally.known("two", False, "by design", "b")
        code, said = self.finished(tally)
        self.assertEqual(code, 0, said)
        self.assertRegex(said, r"(?m)^one +1 passed +0 failed +1 known to fail +0 skipped  \(1 by design\)$")
        self.assertRegex(said, r"(?m)^all +1 passed +0 failed +2 known to fail +0 skipped$")
        with contextlib.redirect_stdout(io.StringIO()) as shown:
            tally.known("two", True, "by design", "c")
        self.assertEqual(shown.getvalue(), "FAIL two: c: passes, and is listed as one that does not: by design. Take it out of the list\n")
        self.assertEqual(self.finished(tally)[0], 1)

    def test_the_yaml_script_runs_its_known_cases(self):
        with tempfile.TemporaryDirectory() as directory:
            case = pathlib.Path(directory, "2JQS")
            case.mkdir()
            for name, text in (("in.yaml", "{}"), ("===", "Twice"), ("test.event", "+STR\n-STR\n")):
                (case / name).write_text(text, encoding="utf-8")
            read = {"events": "+STR\t-STR", "emitted": "+STR\t-STR", "printed": "error twice", "stream": "other"}
            code, said = self.run_script("yaml/run.py", directory, answer=lambda line: read[line.split("\t")[0]])
            self.assertEqual(code, 0, said)
            self.assertRegex(said, r"(?m)^all +2 passed +0 failed +2 known to fail +0 skipped$")
            code, said = self.run_script("yaml/run.py", directory, answer=lambda line: {**read, "stream": "same"}[line.split("\t")[0]])
            self.assertEqual(code, 1, said)
            self.assertIn("FAIL stream: 2JQS Twice: passes, and is listed", said)

    def test_the_x509_script_runs_its_known_cases(self):
        name = "rfc5280::nc::permitted-dns-match-noncritical"
        case = {"id": name, "features": None, "extended_key_usage": [], "validation_kind": "SERVER", "validation_time": None, "max_chain_depth": None,
                "peer_certificate": "", "untrusted_intermediates": [], "trusted_certs": [], "crls": [], "expected_result": "FAILURE"}
        with tempfile.TemporaryDirectory() as directory:
            limbo = pathlib.Path(directory, "limbo.json")
            limbo.write_text(json.dumps({"testcases": [case]}), encoding="utf-8")
            for answer, arguments, wanted, line in (("valid", [], 0, "1 known to fail"), ("invalid", [], 1, f"FAIL rfc5280: {name}: passes"),
                                                    ("invalid", ["--profile", "webpki"], 0, "1 passed"), ("valid", ["--profile", "webpki"], 1, "1 failed")):
                with self.subTest(answer=answer, arguments=arguments):
                    code, said = self.run_script("x509/run.py", limbo, *arguments, answer=lambda _: answer)
                    self.assertEqual(code, wanted, said)
                    self.assertIn(line, said)

    def test_the_xslt_script_runs_its_known_cases(self):
        def case(name, compared=""):
            return (f"<test-case id='{name}'><file-path>f</file-path><scenario operation='standard'><input-file role='principal-stylesheet'>{name}.xsl</input-file>"
                    f"<input-file role='principal-data'>a.xml</input-file><output-file {compared}>o</output-file></scenario></test-case>")

        with tempfile.TemporaryDirectory() as directory:
            tests = pathlib.Path(directory, "TESTS")
            tests.mkdir()
            (tests / "catalog.xml").write_text("<s><test-catalog submitter='S'><major-path>m</major-path>"
                                               + case("sort_sort08") + case("sort_sort01") + case("sort_hand", "compare='manual'") + "</test-catalog></s>", encoding="utf-8")
            script = load("conformance/xml/xslt-run.py")

            def run(wrong, *arguments):
                asked = []

                def answers(_, requests):
                    asked.extend(re.search(r"(\w+)\.xsl", request)[1] for request in requests)
                    return ["differs" if name in wrong else "ok" for name in asked]

                said = io.TextIOWrapper(io.BytesIO(), encoding="utf-8", newline="\n")
                with mock.patch.object(script, "build"), mock.patch.object(script, "answers", answers), mock.patch.object(sys, "argv", ["xslt-run.py", directory, *arguments]), \
                        contextlib.redirect_stdout(said), self.assertRaises(SystemExit) as end:
                    script.main()
                said.seek(0)
                return end.exception.code, asked, said.read()

            code, asked, said = run({"sort_sort08"})
            self.assertEqual((code, asked), (0, ["sort_sort08", "sort_sort01"]), said)
            self.assertRegex(said, r"(?m)^all +1 passed +0 failed +1 known to fail +1 skipped$")
            self.assertNotIn("sort_sort08:", said)
            code, _, said = run(set())
            self.assertEqual(code, 1)
            self.assertIn("FAIL S standard: sort_sort08: passes, and is listed", said)
            code, asked, said = run({"sort_sort08", "sort_hand"}, "--only", "sort_")
            self.assertEqual((code, asked), (0, ["sort_sort08", "sort_sort01", "sort_hand"]), said)
            self.assertIn("sort_sort08: differs\nsort_sort01: ok\nsort_hand: differs\n", said)

    def test_the_scripts_say_so(self):
        with tempfile.TemporaryDirectory() as directory:
            nowhere, empty = pathlib.Path(directory, "nowhere"), pathlib.Path(directory, "empty")
            empty.mkdir()
            (empty / "index.json").write_text("{}", encoding="utf-8")
            (empty / "xmlconf.xml").write_text("<TESTSUITE></TESTSUITE>", encoding="utf-8")
            (empty / "TESTS").mkdir()
            # Two cases by their submitter: one the library is known not to do, one compared by hand.
            (empty / "TESTS" / "catalog.xml").write_text(
                "<s><test-catalog submitter='S'><major-path>m</major-path>" + "".join(
                    f"<test-case id='{name}'><file-path>f</file-path><scenario operation='standard'><output-file compare='manual'>o</output-file></scenario></test-case>"
                    for name in ("sort_sort08", "other")) + "</test-catalog></s>", encoding="utf-8")
            for path, *arguments in (
                ("ciphers/run.py", empty), ("crypto/run.py", nowhere), ("csv/run.py", nowhere), ("yaml/run.py", nowhere),
                ("publickey/run.py", empty), ("json/run.py", nowhere), ("jsonschema/run.py", nowhere),
                ("drawing/svg.py", nowhere), ("drawing/shape.py", nowhere),
                ("websocket/report.py", empty), ("xml/run.py", empty), ("xml/xslt-run.py", empty, "--only", "misspelled"),
            ):
                with self.subTest(script=path):
                    code, said = self.run_script(path, *arguments)
                    self.assertEqual(code, 1, said)
                    self.assertIn("no case was found", said)
            code, said = self.run_script("crypto/run.py", nowhere)
            for suite in ("ACVP", "CAVP", "Wycheproof"):
                self.assertRegex(said, rf"(?m)^{suite} .*\(1 not there\)$")
            self.assertEqual(self.run_script("xml/xslt-run.py", empty)[0], 0)
            code, _ = self.run_script("drawing/run.py", "--webp", nowhere)
            self.assertEqual(code, f"no WebP in {nowhere}")

    def test_a_file_the_script_needs_is_named(self):
        with tempfile.TemporaryDirectory() as directory:
            there = pathlib.Path(directory, "objectivec", "Tests", "golden_message")
            there.parent.mkdir(parents=True)
            there.write_bytes(b"")
            said, _ = self.run_script("protobuf/run.py", directory)
            self.assertIn("1 files of the suite are not there", said)
            self.assertIn("golden_packed_fields_message", said)
            with mock.patch.dict(sys.modules):
                said, _ = self.run_script("pqc/run.py", directory, "--only", "slhdsa")
                self.assertEqual(re.findall(r"[\w-]+(?=\.json)", said), ["SLH-DSA-keyGen-FIPS205", "SLH-DSA-sigGen-FIPS205", "SLH-DSA-sigVer-FIPS205"])
                said, _ = self.run_script("pqc/run.py", directory)
            self.assertIn("29 files of the suite are not there", said)

    # A silent frame of Layer III, MPEG-1, 128 kbit/s at 44100 Hz.
    FRAME = b"\xff\xfb\x90\x00" + bytes(413)

    def audio(self, directory, *arguments, qualities="0.5 0.5"):
        """conformance/audio/run.py, its decoder a stand-in that writes one
        silent sample of each file, and finds the Opus vectors' `qualities`."""
        def answer(line):
            kind, *words = line.split("\t")
            if kind == "opus":
                return f"ok 40 0 {qualities if 'testvector02' in words[1] else '0.0 -3.5'}"
            pathlib.Path(words[1]).write_bytes(bytes(2))
            return "ok 44100 1 1"

        with mock.patch.object(tempfile, "tempdir", str(directory)):
            return self.run_script("audio/run.py", *arguments, answer=answer)

    def test_an_audio_suite_that_is_not_there_takes_no_other_with_it(self):
        with tempfile.TemporaryDirectory() as directory:
            data = pathlib.Path(directory, "mp3 dir")
            data.mkdir()
            (data / "a.mp3").write_bytes(self.FRAME)
            (data / "a.pcm").write_bytes(bytes(2))
            nowhere = data / "nowhere"
            code, said = self.audio(directory, nowhere, "--opus", nowhere, "--vorbis", nowhere, nowhere, "--mp3", data)
            self.assertEqual(code, 0, said)
            self.assertRegex(said, r"mp3 +1 passed +0 failed +0 skipped")
            for part in ("flac", "opus", "vorbis"):
                self.assertRegex(said, rf"{part} +0 passed +0 failed +1 skipped  \(1 no .*nowhere")
            self.assertEqual([path.name for path in pathlib.Path(directory).iterdir()], ["mp3 dir"], "a run leaves nothing")
            for part in (["--opus", nowhere], ["--mp3", nowhere], ["--vorbis", nowhere, nowhere], [nowhere]):
                self.assertEqual(self.audio(directory, *part)[0], 1)

    def test_a_layer_3_stream_is_found_behind_a_large_tag_and_another_file_is_named(self):
        with tempfile.TemporaryDirectory() as directory:
            data, size = pathlib.Path(directory, "mp3"), 128 << 10
            data.mkdir()
            tag = b"ID3\3\0\0" + bytes(size >> 7 * (3 - i) & 0x7F for i in range(4)) + bytes(size)
            for name, holds in (("cover.mp3", tag + self.FRAME), ("cover.pcm", bytes(2)), ("cut.mp3", tag[:1000]), ("other.bin", b"RIFF")):
                (data / name).write_bytes(holds)
            code, said = self.audio(directory, "--mp3", data)
            self.assertEqual(code, 0, said)
            self.assertRegex(said, r"mp3 +1 passed +0 failed +2 skipped  \(2 taken for no Layer III stream")
            (data / "cover.mp3").unlink()
            self.assertEqual(self.audio(directory, "--mp3", data)[0], 1)

    def test_an_opus_vector_passes_by_a_quality_of_0_or_more(self):
        with tempfile.TemporaryDirectory() as directory:
            for vector in ("testvector01.bit", "testvector02.bit"):
                pathlib.Path(directory, vector).write_bytes(b"")
            for qualities, code in (("0.0 -7", 0), ("-0.09 -0.09", 1), ("nan nan", 1), ("length-5-not-4 1.5", 0), ("length-5-not-4 length-5-not-4", 1)):
                with self.subTest(qualities):
                    ended, said = self.audio(directory, "--opus", directory, qualities=qualities)
                    self.assertEqual(ended, code, said)
                    self.assertRegex(said, rf"opus +{4 - 2 * code} passed +{2 * code} failed")
                    if code:
                        self.assertIn(f"FAIL opus: testvector02 stereo: ok 40 0 {qualities} ", said)

    def test_crypto_and_ciphers_share_one_directory(self):
        """#6104: each ended at the first file of the other's."""
        with tempfile.TemporaryDirectory() as directory:
            data = pathlib.Path(directory)
            sha = "[L = 32]\n\nLen = 8\nMsg = d3\nMD = 28\n\n"
            gcm = f"[Keylen = 128]\n\nCount = 0\nKey = {'0' * 32}\nIV = {'0' * 24}\nCT = \nAAD = \nTag = {'1' * 32}\nPT = \n\n"
            tests = {"SHA2-256-1.0": {"testType": "AFT", "tests": [{"tcId": 1, "len": 8, "msg": "D3", "md": "28"}]},
                     "ACVP-AES-ECB-1.0": {"testType": "AFT", "direction": "encrypt", "tests": [{"tcId": 1, "key": "00", "pt": "11", "ct": "22"}]}}
            files = {"cavp/shabytetestvectors/SHA256ShortMsg.rsp": sha, "cavp/gcmtestvectors/gcmDecrypt128.rsp": gcm, "cavp/HMAC.rsp": "",
                     "cavp/KAT_AES/CBCGFSbox128.rsp": "", "cavp/KAT_AES/CFB1MCT128.rsp": "", "cavp/ccmtestvectors/DVPT128.rsp": "", "cavp/SHAKE128VariableOut.rsp": "",
                     **{f"acvp/{name}.json": json.dumps({"testGroups": [group]}) for name, group in tests.items()}}
            for name, holds in files.items():
                (data / name).parent.mkdir(parents=True, exist_ok=True)
                (data / name).write_text(holds, encoding="utf-8")
            answers = {"hash": "28", "open": "-", "mode": "22"}
            for script, parts in (("crypto/run.py", ("CAVP SHA256ShortMsg", "ACVP SHA2-256-1.0")), ("ciphers/run.py", ("CAVP gcmDecrypt128", "ACVP AES-ECB"))):
                with self.subTest(script):
                    code, said = self.run_script(script, data, answer=lambda line: answers[line.split(" ")[0]])
                    self.assertEqual(code, 0, said)
                    for part in parts:
                        self.assertRegex(said, rf"(?m)^{part} +1 passed +0 failed +0 skipped$")
                    self.assertNotIn("no script knows", said)
            (data / "cavp" / "Other.rsp").write_text(sha, encoding="utf-8")
            (data / "acvp" / "ACVP-TDES-ECB-1.0.json").write_text(json.dumps({"testGroups": [{}]}), encoding="utf-8")
            for script in ("crypto/run.py", "ciphers/run.py"):
                _, said = self.run_script(script, data, answer=lambda line: answers[line.split(" ")[0]])
                self.assertRegex(said, r"(?m)^CAVP: .*Other\.rsp is no file of these suites, by its name$")
                self.assertRegex(said, r"(?m)^ACVP: .*ACVP-TDES-ECB-1\.0\.json is no file")

    def test_a_path_with_a_space_is_one_word_of_a_request(self):
        asked = []

        def answer(line):
            asked.append(line)
            return "0 0 0 1"

        with tempfile.TemporaryDirectory() as directory:
            data = pathlib.Path(directory).resolve() / "my data"
            (data / "case").mkdir(parents=True)
            (data / "xmlconf.xml").write_text('<!ENTITY a SYSTEM "a.xml"><TESTSUITE>&a;</TESTSUITE>', encoding="utf-8")
            (data / "a.xml").write_text('<TEST TYPE="valid" ID="a" URI="a.xml">a</TEST>', encoding="utf-8")
            for name, holds in (("in.yaml", ""), ("===", "a case"), ("test.event", ""), ("error", "")):
                (data / "case" / name).write_text(holds, encoding="utf-8")
            (data / "a_b.mtx").write_text("", encoding="utf-8")
            with mock.patch.dict(sys.modules, {"matrices": types.SimpleNamespace(MATRICES={"a/b": ("", "a kind", ["lu"])})}):
                for script, wanted in (("xml/run.py", f"ns\t{data / 'a.xml'}"), ("yaml/run.py", f"events\t{data / 'case' / 'in.yaml'}"),
                                       ("sparse/run.py", f"lu\t{data / 'a_b.mtx'}")):
                    asked.clear()
                    self.run_script(script, data, answer=answer)
                    self.assertEqual(asked, [wanted])

    def test_a_suite_the_script_has_not_is_an_error(self):
        code, said = self.run_script("pqc/run.py", "--only", "mlkme", "nowhere")
        self.assertEqual(code, 2)
        self.assertIn("no algorithm 'mlkme'", said)
        code, said = self.run_script("quic/results.py", "--cases", ",", "--peers", "quinn", "nowhere.json")
        self.assertEqual(code, 2)


class WhatACommandCosts(unittest.TestCase):
    """tools/bench/spent.py and commands.py (#6586)."""

    def test_a_child_of_the_command_counts(self):
        busy = "import time\nend = time.process_time() + 0.3\nwhile time.process_time() < end: pass"
        cost = spent.run([sys.executable, "-c", f"import subprocess, sys\nprint('said')\nsys.exit(subprocess.run([sys.executable, '-c', {busy!r}]).returncode + 3)"])
        self.assertEqual((cost.code, cost.output.split()), (3, [b"said"]))
        self.assertGreaterEqual(cost.processor, 250)
        self.assertGreater(cost.peak, 1)

    def test_each_situation_is_another_edit_of_the_same_file(self):
        with tempfile.TemporaryDirectory() as directory:
            folder = pathlib.Path(directory)
            file = folder / "a.sb"
            text = "module A\n\npublic fn one() -> Int {\n    return 1\n}\n\nfn two() {\n}\n"
            file.write_text(text, encoding="utf-8", newline="\n")
            program = commands.Program(folder, file)
            for situation, holds in (("nothing", ""), ("comment", "// 2\n"), ("body", "    _ = 3\n"), ("error", 'let wrong: Int = "4"'), ("signature", "addedByTheBenchmark5()")):
                program.restore()
                program.make(situation, folder / "home")
                self.assertIn(holds, file.read_text(encoding="utf-8"))
                self.assertEqual(file.read_text(encoding="utf-8") == text, situation == "nothing")
            program.make("file", folder / "home")
            self.assertTrue(program.added.read_text(encoding="utf-8").startswith("module A\n"))
            program.restore()
            self.assertEqual(([each.name for each in folder.iterdir()], file.read_text(encoding="utf-8")), (["a.sb"], text))


def elf(symbols, sections=()):
    """An ELF object whose symbols, {name: (section, size)}, are each a run of
    zeros, with other sections of (name, size) besides."""
    kinds = {".text": 6, ".rodata": 2}
    contents = {name: b"" for name in kinds}
    strings, table = b"\0", bytes(24)
    for name, (section, size) in symbols.items():
        table += struct.pack("<IBBHQQ", len(strings), 2, 0, list(kinds).index(section) + 1, len(contents[section]), size)
        strings += name.encode() + b"\0"
        contents[section] += bytes(size)
    parts = [(name, 1, kinds[name], contents[name], 0) for name in kinds]
    parts += [(name, 1, 0, bytes(size), 0) for name, size in sections]
    parts += [(".symtab", 2, 0, table, len(parts) + 2), (".strtab", 3, 0, strings, 0), (".bss", 8, 3, bytes(0), 0)]
    names, body, headers = b"\0", b"", bytes(64)
    for name, kind, flags, content, link in [*parts, (".shstrtab", 3, 0, b"\0" + b"".join(each[0].encode() + b"\0" for each in parts) + b".shstrtab\0", 0)]:
        size = 1 << 40 if kind == 8 else len(content)
        headers += struct.pack("<IIQQQQIIQQ", len(names), kind, flags, 0, 64 + len(body), size, link, 0, 1, 0)
        names += name.encode() + b"\0"
        body += content
    count = len(parts) + 2
    return b"\x7fELF\2\1\1" + bytes(9) + struct.pack("<HHIQQQIHHHHHH", 1, 62, 1, 0, 0, 64 + len(body), 0, 64, 0, 0, 64, count, count - 1) + body + headers


class WhatAProgramIsMadeOf(unittest.TestCase):
    """tools/bench/sizes.py's readers, of files as each target has them."""

    def test_a_symbol_is_of_a_kind(self):
        for symbol, kind in (
            ("sable.$debugdescribe$Shop.Order", "$debugdescribe"),
            ("sable.$boxer$~t.TypedMaker$of$~L", "$boxer"),
            ("sable.$~B$~C$Shop.Order", "$generic$witness"),
            ("sable.$error.description$~t.ServiceError", "$error"),
            ("sable.~A.~M.~a.Equatable", "witnesses"),
            ("sable.type.any$box$of$~M", "type"),
            ("sable.~a.Optional.==$~B", "functions of Sable.Core"),
            ("sable.Shop.Order.total", "functions of Shop"),
            ("sable_release", "the C runtime"),
            (".L.trap.17", ".L.trap"),
            ("main", "other symbols"),
        ):
            self.assertEqual(sizes.kind_of(symbol), kind, symbol)

    def test_an_elf_object(self):
        data = elf({"sable.$boxer$A": (".text", 40), "sable.$boxer$B": (".text", 2), "sable.~A.A.P": (".rodata", 24)}, [(".debug_line_str", 100), (".comment", 7)])
        size = sizes.read_elf(data)
        self.assertEqual((size.groups["code"], size.groups["data"], size.groups["debug"]), (42, 24, 100))
        self.assertEqual(sum(size.groups.values()), len(data))
        self.assertEqual((size.kinds["code"]["$boxer"], size.kinds["data"]["witnesses"]), ([42, 2], [24, 1]))
        self.assertEqual(size.sections["debug"], {".debug_line_str": 100})

    def test_a_coff_object_whose_symbols_say_no_size(self):
        code, debug, long = bytes(30), bytes(9), b"sable.$boxer$Shop.Order\0"
        table = 20 + 2 * 40 + len(code) + len(debug)
        data = struct.pack("<HHIIIHH", 0x8664, 2, 0, table, 4, 0, 0)
        data += struct.pack("<8sIIIIIIHHI", b".text$mn", 0, 0, len(code), 100, 0, 0, 0, 0, 0x60000020)
        data += struct.pack("<8sIIIIIIHHI", b".debug$S", 0, 0, len(debug), 130, 0, 0, 0, 0, 0x42000040) + code + debug
        data += struct.pack("<8sIhHBB", b".text", 0, 1, 0, 3, 1) + bytes(18)  # the section's own
        data += struct.pack("<IIIhHBB", 0, 4, 0, 1, 32, 2, 0) + struct.pack("<8sIhHBB", b"main", 20, 1, 32, 2, 0)
        data += struct.pack("<I", 4 + len(long)) + long
        size = sizes.read_coff(data)
        self.assertEqual((size.groups["code"], size.groups["debug"], sum(size.groups.values())), (30, 9, len(data)))
        self.assertEqual(size.kinds["code"], {"$boxer": [20, 1], "other symbols": [10, 1]})

    def test_a_wasm_object(self):
        def section(kind, content):
            return bytes([kind, len(content)]) + content

        def text(name):
            return bytes([len(name)]) + name.encode()

        symbols = b"\x03" + b"\0\x10\0" + b"\0\0\x01" + text("sable.deinit.A") + b"\1\0" + text("sable.type.A") + b"\0\0\x05"
        data = b"\0asm\1\0\0\0" + section(2, b"\1" + text("env") + text("f") + b"\0\0") + section(10, b"\1\x06" + bytes(6))
        data += section(11, bytes(9)) + section(0, text(".debug_info") + bytes(20)) + section(0, text("linking") + b"\2\x08" + bytes([len(symbols)]) + symbols)
        size = sizes.read_wasm(data)
        self.assertEqual((size.groups["code"], size.groups["data"], size.groups["debug"], sum(size.groups.values())), (8, 9, 32, len(data)))
        self.assertEqual((size.kinds["code"], size.kinds["data"]), ({"deinit": [6, 1]}, {"type": [5, 1]}))


class AProgramThatGrows(unittest.TestCase):
    """#6556: compare.py --base's Size of programs, with the compilers' files made here."""

    BASE = {f"sable.~a.use{i}": (".text", 400) for i in range(60)} | {f"sable.type.Shop.T{i}": (".rodata", 120) for i in range(60)}

    def compared(self, branch, base=None, allowed="", name="many-types", changed=()):
        """The exit code and the page of a run in which each side makes these files; None is one that builds nothing."""
        def make(sable, folder, source, build, environment):
            made = {"base": {"": elf(self.BASE)} if base is None else base, "branch": branch}[sable] or None
            if made is None:
                raise subprocess.CalledProcessError(1, ["sable"], "", "error")
            return {file: sizes.read_elf(data) for file, data in made.items()}

        with tempfile.TemporaryDirectory() as directory:
            page, allow = pathlib.Path(directory) / "page.md", pathlib.Path(directory) / "allowed.tsv"
            allow.write_text(allowed, encoding="utf-8")
            arguments = mock.Mock(allow=allow, markdown=page, size_tolerance=1.0, jobs=2)
            with (
                mock.patch.object(sizes, "make", make),
                mock.patch.object(sizes, "links_here", return_value=True),
                mock.patch.object(compare, "two_sides", return_value={"base": ("base", {}), "branch": ("branch", {})}),
                mock.patch.object(compare, "since_base", return_value=("base", list(changed), None)),
                # "base" is no commit: git is asked for it where the directory is one of the repository's.
                mock.patch.object(compare, "allowed_at", return_value={}),
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()),
            ):
                code = compare.sizes_over_base(arguments, [name])
            return code, page.read_text(encoding="utf-8")

    def test_a_table_made_for_each_optional_type_fails(self):
        grown = self.BASE | {f"sable.$debugdescribe$Optional$Shop.T{i}": (".text", 90) for i in range(60)} | {f"sable.~A.Optional$of$Shop.T{i}.Shop.Sized": (".rodata", 40) for i in range(60)}
        code, page = self.compared({"": elf(grown)})
        self.assertEqual(code, 1)
        self.assertIn("- many-types, linux -O2: code +5,400 bytes, 24,000 → 29,400 (+22.50%)\n  - sections: `.text` +5,400\n"
                      "  - kinds of symbol: `$debugdescribe` +5,400, 0 → 60 of them\n", page)
        self.assertIn("  - kinds of symbol: `witnesses` +2,400, 0 → 60 of them\n", page)

    def test_a_text_in_the_debug_information_fails_and_names_the_section(self):
        code, page = self.compared({"": elf(self.BASE, [(".debug_line_str", 110_000)])}, {"": elf(self.BASE, [(".debug_line_str", 170)])})
        self.assertEqual(code, 1)
        self.assertIn("debug +109,830 bytes, 170 → 110,000", page)
        self.assertIn("  - sections: `.debug_line_str` +109,830\n", page)
        self.assertNotIn("kinds of symbol", page)

    def test_what_is_the_same_smaller_or_within_the_tolerance_passes(self):
        for more, shown in (({}, "| 24,000 |"), ({"sable.more": (".text", 230)}, "24,000 → 24,230 (+0.96%)")):
            code, page = self.compared({"": elf(self.BASE | more)})
            self.assertEqual(code, 0)
            self.assertIn(shown, page)
            self.assertNotIn("Programs that grew", page)
        self.assertEqual(self.compared({"": elf({})})[0], 0)

    def test_a_line_with_a_reason_allows_it(self):
        grown = {"": elf(self.BASE | {"sable.$boxer$A": (".text", 9000)})}
        # 'other' grows too, by a symbol's entry and name, which is within 256 bytes.
        for key, counter, result, allowed in (
            ("size", "*", 0, True), ("size/many-types", "code", 0, True), ("size/many-types", "data", 1, False),
            ("size/hello", "*", 1, False), ("size/many-types(linux -O2)", "code", 1, True),
        ):
            with self.subTest(key=key, counter=counter):
                code, page = self.compared(grown, allowed=f"{key}\t{counter}\tBoxes are needed\n")
                self.assertEqual(code, result)
                self.assertEqual("; Boxes are needed\n" in page, allowed)
        with self.assertRaises(SystemExit):
            self.compared(grown, allowed="size/hello\tbytes\tNo such part\n")

    def test_the_shared_library_is_a_program_of_its_own(self):
        library = "the standard library"
        code, page = self.compared({"": elf({}), library: elf(self.BASE | {"sable.$boxer$A": (".text", 9000)})}, {"": elf({}), library: elf(self.BASE)}, name="shared")
        self.assertEqual(code, 1)
        self.assertIn("- shared, the standard library, linux shared -O0 -g: code +9,000 bytes", page)

    def test_a_program_the_branch_does_not_build_fails_and_one_the_base_does_not_is_said(self):
        code, page = self.compared(None)
        self.assertEqual(code, 1)
        self.assertIn("does not build on the branch", page)
        code, page = self.compared({"": elf(self.BASE), "another file": elf({})})
        self.assertEqual(code, 0)
        self.assertIn("the base makes no such file: nothing to compare with", page)

    def test_a_base_that_builds_no_program_fails(self):
        # Of a program that is new there is nothing to compare; of another the base's compiler is broken (#4202).
        code, page = self.compared({"": elf(self.BASE)}, {})
        self.assertEqual(code, 1)
        self.assertIn(compare.NOT_ON_THE_BASE, page)
        code, page = self.compared({"": elf(self.BASE)}, {}, changed=["tools/bench/sizes.py"])
        self.assertEqual(code, 1)
        self.assertNotIn(compare.NOT_ON_THE_BASE, page)
        self.assertIn(compare.NOTHING_COMPARED, page)


class ABranchHeldToItsBase(unittest.TestCase):
    """compare.py --base, with harnesses that are not built but say these counts."""

    COUNTS = {"allocations": 1, "allocatedBytes": 64, "retains": 2, "releases": 2, "instructions": 1000}

    def held(self, *names, base_builds=(), changed=(), shard=(1, 1), branch=None, allowed="", at_base=""):
        """The exit code and the page; `base_builds` are the folders the base's compiler builds."""
        def build_side(sable, scratch, side, folder, environment):
            return None if side == "base" and folder.name not in base_builds else pathlib.Path(side)

        def run_both(pair, scratch, options):
            return {"base": self.COUNTS, "branch": self.COUNTS | (branch or {})}

        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            folders = [root / "library" / name for name in names]
            for folder in folders:
                folder.mkdir(parents=True)
                (folder / f"{folder.name}.sb").write_text("@bench\n", encoding="utf-8")
            (root / "allowed.tsv").write_text(allowed, encoding="utf-8")
            arguments = mock.Mock(allow=root / "allowed.tsv", markdown=root / "page.md", instructions_tolerance=1.0, cachegrind="", time_ab="none", jobs=2)
            affected = mock.Mock()
            affected.benchmarks_for.return_value = mock.Mock(everything=None, benchmarks={})
            with (
                mock.patch.object(compare, "build_side", build_side),
                mock.patch.object(compare, "run_both", run_both),
                mock.patch.object(compare, "listing", lambda folder, harness: [compare.Benchmark(folder, "", folder.name, harness, False)]),
                mock.patch.object(compare, "two_sides", return_value={"base": ("base", {}), "branch": ("branch", {})}),
                mock.patch.object(compare, "since_base", return_value=("base", list(changed), affected)),
                mock.patch.object(compare, "version", return_value="0"),
                mock.patch.object(compare, "allowed_at", lambda path, ref: compare.parse_allowed(at_base, path)),
                contextlib.redirect_stdout(io.StringIO()), contextlib.redirect_stderr(io.StringIO()),
            ):
                code = compare.against_base(arguments, folders, *shard)
            return code, (root / "page.md").read_text(encoding="utf-8")

    def test_the_same_counts_pass_and_a_rise_fails(self):
        self.assertEqual(self.held("map", base_builds=["map"])[0], 0)
        code, page = self.held("map", base_builds=["map"], branch={"retains": 3})
        self.assertEqual(code, 1)
        self.assertIn("- `library/map`: retains, 2 → 3", page)

    def test_a_base_that_builds_nothing_fails(self):
        code, page = self.held("map", "text")
        self.assertEqual(code, 1)
        self.assertIn(f"- `library/map`: {compare.NOT_ON_THE_BASE}\n- `library/text`: {compare.NOT_ON_THE_BASE}\n", page)
        self.assertIn(compare.NOTHING_COMPARED, page)

    def test_one_the_base_does_not_build_is_passed_over_only_where_the_change_wrote_it(self):
        code, page = self.held("map", "text", base_builds=["map"])
        self.assertEqual(code, 1)
        self.assertNotIn(compare.NOTHING_COMPARED, page)
        code, page = self.held("map", "text", base_builds=["map"], changed=["benchmarks/library/text/text.sb"])
        self.assertEqual(code, 0)
        self.assertIn("- `library/text`: new or changed, and the base does not build it", page)
        self.assertEqual(self.held("map", "text", base_builds=["map"], changed=["benchmarks/library/text-more/text-more.sb"])[0], 1)

    def test_a_run_that_compared_nothing_fails(self):
        code, page = self.held("text", changed=["benchmarks/library/text/text.sb"])
        self.assertEqual(code, 1)
        self.assertIn(compare.NOTHING_COMPARED, page)
        self.assertEqual(self.held()[0], 1)
        # A shard's share may be a program measured whole alone, with nothing to compare.
        self.assertEqual(self.held(shard=(2, 4))[0], 0)

    def test_a_line_of_this_change_allows_a_rise_and_one_of_the_base_does_not(self):
        # #4203: an old reason covered any later rise.
        old, new = "library/map\tretains\tAn old reason\n", "library/map\tretains\tA new reason\n"
        more = {"retains": 300}
        code, page = self.held("map", base_builds=["map"], branch=more, allowed=old)
        self.assertEqual(code, 0)
        self.assertIn("- `library/map`: retains, An old reason", page)
        self.assertNotIn("### Lines", page)
        code, page = self.held("map", base_builds=["map"], branch=more, allowed=old, at_base=old)
        self.assertEqual(code, 1)
        self.assertIn("### Lines of the base\n\n- `library/map`, retains: An old reason\n", page)
        code, page = self.held("map", base_builds=["map"], branch=more, allowed=new, at_base=old)
        self.assertEqual(code, 0)
        self.assertNotIn("### Lines", page)

    def test_a_line_that_was_not_needed_is_named(self):
        lines = "library/map\tretains\tNeeded\nlibrary/map\tbytes\tNot needed\nlibrary/text\t*\tNot compared\n"
        code, page = self.held("map", base_builds=["map"], branch={"retains": 3}, allowed=lines)
        self.assertEqual(code, 0)
        self.assertIn("### Lines not needed\n\n- `library/map`, bytes: Not needed\n\n", page)
        self.assertNotIn("Not compared", page.split("### Lines not needed")[1])

    def test_the_file_is_read_as_it_was_at_the_base(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory).resolve()
            git = ["git", "-C", str(root), "-c", "user.name=t", "-c", "user.email=t@localhost", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false"]
            subprocess.run([*git, "init", "-q"], check=True)
            subprocess.run([*git, "commit", "-q", "--allow-empty", "-m", "none"], check=True)
            file = root / "allowed.tsv"
            file.write_text("library/map\tretains\tWhy «»\n", encoding="utf-8", newline="\n")
            subprocess.run([*git, "add", "."], check=True)
            subprocess.run([*git, "commit", "-q", "-m", "one"], check=True)
            with mock.patch.object(compare, "ROOT", root):
                self.assertEqual(compare.allowed_at(file, "HEAD"), {("library/map", "retains"): "Why «»"})
                self.assertEqual(compare.allowed_at(file, "HEAD~1"), {})
                self.assertEqual(compare.allowed_at(pathlib.Path(HERE, "tools_tests.py"), "HEAD"), {})


class WhatTheDrawingScriptsRead(unittest.TestCase):
    """The readers that tools/conformance/drawing/ holds Sable to."""

    def test_a_first_pixel_may_be_white_space(self):
        netpbm = load("conformance/drawing/run.py").netpbm
        for first in (9, 10, 11, 12, 13, 31, 32):
            pixels = bytes([first, first, 2, 3, 4, 5])
            self.assertEqual(netpbm(b"P6\n2 1\n255\n" + pixels), (2, 1, pixels))
        self.assertEqual(netpbm(b"P5 2 1 255 \x20\x0a"), (2, 1, b"\x20" * 3 + b"\x0a" * 3))

    def test_a_tiffs_bits_are_turned_as_they_are_stored_and_the_predictor_is_lzws_and_deflates(self):
        page = load("conformance/drawing/run.py").tiff_page
        rows, sums = bytes(range(10, 90, 10)), bytes([10, 10, 10, 10, 50, 10, 10, 10])
        turned = lambda data: bytes(int(f"{b:08b}"[::-1], 2) for b in data)  # noqa: E731
        packed, deflated = b"\x07" + rows, zlib.compress(rows)
        for compression, order, predictor, stored in ((1, 2, 1, turned(rows)), (8, 2, 1, turned(deflated)), (32773, 2, 1, turned(packed)), (32773, 1, 2, packed), (1, 1, 2, rows),
                                                      (32773, 1, 3, packed), (8, 1, 2, zlib.compress(sums)), (8, 2, 2, turned(zlib.compress(sums)))):
            tags = {256: [4], 257: [2], 258: [8], 259: [compression], 262: [1], 266: [order], 273: [0], 279: [len(stored)], 317: [predictor]}
            self.assertEqual(page(stored, "<", tags)[-1][::8], rows, (compression, order, predictor))

    def test_the_macs_font_names_are_in_mac_roman(self):
        font = load("conformance/drawing/font.py")

        class Font:
            def __init__(self, table):
                self.tables = {"name": (0, len(table))}
                self.table = lambda *_: table

        raw = "Café".encode("mac_roman")
        made = Font(struct.pack(">HHH6H", 0, 1, 18, 1, 0, 0, 1, len(raw), 0) + raw)
        self.assertEqual(font.Font.read_names(made)["family"], "Café")
        made.names = {"family": "Café", "style": "Ünï Tëst"}
        name = font.names_of(made, "Aé")
        self.assertIn("Ünï Tëst".encode("mac_roman"), name)
        self.assertIn("Ünï Tëst".encode("utf-16-be"), name)

    def test_color_fonts_and_malayalam_are_asked_for(self):
        asked = []
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            for name in ("text/color-font/colrv0", "text/font-family/noto-sans-malayalam-1", "structure/svg/no-size"):
                case = root / "tests" / f"{name}.svg"
                case.parent.mkdir(parents=True, exist_ok=True)
                case.write_text("<svg/>", encoding="utf-8")
                case.with_suffix(".png").write_bytes(b"")
            code, said = DataThatIsNotThere.run_script(self, "drawing/svg.py", root, answer=lambda line: asked.append(line) or "400 1 9")
        self.assertEqual([pathlib.Path(line.split("\t")[1]).stem for line in asked], ["colrv0", "noto-sans-malayalam-1"])


class WhereOpenSslRuns(unittest.TestCase):
    """#6084: conformance/pkcs12/make.py runs OpenSSL in the directory it is
    given, so no path it gives OpenSSL may be relative to where it was run."""

    def runs(self, openssl, directory):
        make, found = load("conformance/pkcs12/make.py"), []

        def run(command, cwd, env, **_):
            found.append((command[0], pathlib.Path(cwd), pathlib.Path(env["OPENSSL_CONF"])))
            self.assertTrue(found[-1][2].is_file())
            return subprocess.CompletedProcess(command, 1, b"", b"stopped here")

        with mock.patch.object(make.subprocess, "run", run), mock.patch.object(make.sys, "argv", ["make.py", openssl, directory]):
            self.assertRaises(SystemExit, make.main)
        return found[0]

    def test_a_relative_directory_and_program_are_resolved(self):
        before = os.getcwd()
        with tempfile.TemporaryDirectory() as root:
            root = pathlib.Path(root).resolve()
            os.chdir(root)
            try:
                program, directory, configuration = self.runs(os.path.join("bin", "openssl"), os.path.join("data", "pkcs12"))
            finally:
                os.chdir(before)
            self.assertEqual(pathlib.Path(program), root / "bin" / "openssl")
            self.assertEqual(directory, root / "data" / "pkcs12")
            self.assertEqual(configuration, root / "data" / "pkcs12" / "openssl.cnf")

    def test_a_bare_name_is_left_to_the_path(self):
        with tempfile.TemporaryDirectory() as root:
            self.assertEqual(self.runs("openssl", root)[0], "openssl")


class AKindOfTestTheScriptDoesNotKnow(unittest.TestCase):
    """#6168: conformance/publickey/run.py said nothing of a type it did not
    know, as of the symmetric ones, which others have."""

    def test_it_is_named(self):
        script = pathlib.Path(HERE, "conformance", "publickey", "run.py")
        with tempfile.TemporaryDirectory() as directory:
            data = pathlib.Path(directory, "testvectors_v1")
            data.mkdir()
            groups = [{"type": kind, "tests": [{"tcId": 1}]} for kind in ("XdhCompNew", "HpkeTest", "AeadTest")]
            (data / "x_test.json").write_text(json.dumps({"testGroups": groups}), encoding="utf-8")
            said = io.StringIO()
            with (mock.patch.object(common, "build", lambda program: program), mock.patch.object(common, "ask", lambda program, lines: []),
                  mock.patch.object(sys, "argv", [str(script), directory]), contextlib.redirect_stdout(said), self.assertRaises(SystemExit)):
                load("conformance/publickey/run.py")
        self.assertRegex(said.getvalue(), r"XdhCompNew .* 1 skipped  \(1 not known to this script\)")
        self.assertRegex(said.getvalue(), r"HpkeTest .* 1 skipped  \(1 HPKE\)")
        self.assertNotIn("AeadTest", said.getvalue())


class AQuicMeasurement(unittest.TestCase):
    """#6167: conformance/quic/results.py said that one was not run."""

    def table(self, cases, **results):
        script, said = load("conformance/quic/results.py"), io.StringIO()
        with tempfile.TemporaryDirectory() as directory:
            paths = []
            for server, client in (("sable", "quinn"), ("quinn", "sable")):
                paths.append(str(pathlib.Path(directory, f"{server}.json")))
                tests = {"G": {"name": "goodput"}, "H": {"name": "handshake"}}
                pathlib.Path(paths[-1]).write_text(json.dumps({"clients": [client], "servers": [server], "tests": tests, **results}), encoding="utf-8")
            with mock.patch.object(sys, "argv", ["results.py", "--cases", cases, "--peers", "quinn", *paths]), contextlib.redirect_stdout(said):
                return script.main(), said.getvalue()

    def test_it_is_shown_with_its_rate(self):
        goodput = {"name": "goodput", "abbr": "G", "result": "succeeded", "details": "9000 (± 10) kbps"}
        handshake = {"name": "handshake", "abbr": "H", "result": "succeeded"}
        code, said = self.table("handshake,goodput", results=[[handshake]], measurements=[[goodput]])
        self.assertEqual(code, 0)
        self.assertIn("| sable | quinn | passed | passed, 9000 (± 10) kbps |\n| quinn | sable | passed | passed,", said)

    def test_one_that_failed_or_has_no_result_fails(self):
        failed = {"name": "goodput", "abbr": "G", "result": "failed", "details": ""}
        for measurements, mark in (([[failed]], "**failed**"), ([[]], "**not run**")):
            code, said = self.table("goodput", results=[[]], measurements=measurements)
            self.assertEqual(code, 1)
            self.assertIn(f"| sable | quinn | {mark} |", said)
        self.assertIn("| sable | quinn | **not run** |", self.table("goodput", results=[[]])[1])


def quic_packet(kind, payload, token=b""):
    """A long header's packet of version 1, unprotected: of no use but to be measured."""
    head = bytes([0xC0 | kind << 4, 0, 0, 0, 1, 2, 7, 7, 1, 9])
    if kind == 0:
        head += bytes([len(token)]) + token
    return head + (0x4000 | len(payload)).to_bytes(2, "big") + payload


class TheQuicScriptsOwnCases(unittest.TestCase):
    """conformance/quic/run.py's reading of a case, and its relay, with no endpoint."""

    @classmethod
    def setUpClass(cls):
        cls.quic = load("conformance/quic/run.py")

    def test_the_bytes_of_0rtt_packets_are_counted(self):
        early = quic_packet(1, b"x" * 300)
        self.assertEqual(self.quic.early_bytes(quic_packet(0, b"y" * 70, b"token") + early), len(early))
        self.assertEqual(self.quic.early_bytes(early + early), 2 * len(early))
        self.assertEqual(self.quic.early_bytes(quic_packet(2, b"y" * 70) + b"\x40short"), 0)

    def test_an_answer_waits_for_the_early_data(self):
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as server:
            server.bind(("127.0.0.1", 0))
            server.settimeout(60)
            relay = self.quic.Relay(server.getsockname()[1], 400)
            try:
                with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as first, socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as second:
                    for client in (first, second):
                        client.settimeout(60)
                        client.connect(("127.0.0.1", relay.port))
                    # The first connection's answers pass.
                    first.send(b"\x40a")
                    server.sendto(b"answer", server.recvfrom(100)[1])
                    self.assertEqual(first.recv(100), b"answer")
                    second.send(quic_packet(0, b"y" * 70) + quic_packet(1, b"x" * 300))
                    _, source = server.recvfrom(2000)
                    server.sendto(b"one", source)
                    server.sendto(b"two", source)
                    # Both are held by the time the relay has carried one more of the first's.
                    first.send(b"\x40b")
                    server.sendto(b"again", server.recvfrom(100)[1])
                    self.assertEqual(first.recv(100), b"again")
                    client = relay.clients[second.getsockname()]
                    self.assertTrue(client.holds)
                    second.send(quic_packet(1, b"x" * 300))
                    self.assertEqual([second.recv(100), second.recv(100)], [b"one", b"two"])
            finally:
                relay.close()

    def test_an_update_of_the_keys_is_looked_for_both_ways(self):
        def trace(sent, received):
            return [[{"name": f"transport:packet_{way}", "data": {"header": {"packet_type": "1RTT", "packet_number": 1, "flags": flags}, "frames": []}}
                     for way, flags in (("sent", sent), ("received", received))]]

        self.assertIsNone(self.quic.checked("keyupdate", trace(0x45, 0x44)))
        self.assertEqual(self.quic.checked("keyupdate", trace(0x41, 0x44)), "no packet sent is of the next key phase")
        self.assertEqual(self.quic.checked("keyupdate", trace(0x45, 0x40)), "no packet received is of the next key phase")

    def test_early_data_is_held_to_the_runners_limit(self):
        def packet(kind, length):
            return {"name": "transport:packet_sent", "data": {"header": {"packet_type": kind, "packet_number": 1}, "raw": {"length": length}, "frames": []}}

        with contextlib.redirect_stdout(io.StringIO()):
            self.assertIsNone(self.quic.checked("zerortt", [[packet("0RTT", 6000), packet("1RTT", 4000)], [packet("1RTT", 1000)]]))
            self.assertEqual(self.quic.checked("zerortt", [[packet("1RTT", 1001)], [packet("0RTT", 6000), packet("1RTT", 4000)]]), "more than 5000 bytes went in 1-RTT packets")
            self.assertEqual(self.quic.checked("zerortt", [[], [packet("1RTT", 50)]]), "nothing went in 0-RTT packets")

    def test_a_server_that_does_not_listen_did_not_start(self):
        real = self.quic.process_tree.Program
        for said in ("not listening on 127.0.0.1: '127.0.0.1:1' is in use", "listening on 127.0.0.1:1"):
            program = [sys.executable, "-I", "-c", f"import time\nprint({said!r}, flush=True)\nwhile True: time.sleep(1)"]
            with mock.patch.object(self.quic.process_tree, "Program", lambda _, **options: real(program, **options)):
                process, line = self.quic.start_server("endpoint", "handshake", "www", "certs", 1, 2)
            self.assertEqual(line, said)
            self.assertEqual(process is None, said.startswith("not"))
            if process:
                common.stop(process)


class AWebPAndItsReference(unittest.TestCase):
    """drawing/run.py's tally of libwebp's data by dwebp, by Pillow in its
    place, and with neither; a stand-in for each, of an image of 2 by 1."""

    PIXELS = bytes(range(8))

    def tallied(self, by):
        drawing = load("conformance/drawing/run.py")
        names = {"good.webp": b"VP8L", "other.webp": b"VP8 ", "refused.webp": b"VP8L", "taken.webp": b"VP8L", "animated.webp": b"VP8X"}

        def dwebp(command, **_):
            self.assertEqual(command[:3], ["dwebp", "-quiet", "-pam"])
            path = pathlib.Path(command[3])
            if path.stem in ("refused", "taken"):
                return subprocess.CompletedProcess(command, 1)
            pathlib.Path(command[5]).write_bytes(b"P7\nWIDTH 2\nHEIGHT 1\nDEPTH 4\nMAXVAL 255\nTUPLTYPE RGB_ALPHA\nENDHDR\n" + self.PIXELS)
            return subprocess.CompletedProcess(command, 0)

        class Opened:
            size = (2, 1)

            def __init__(self, path, formats):
                if pathlib.Path(path).stem in ("refused", "taken"):
                    raise OSError("broken")

            def __enter__(self):
                return self

            def __exit__(self, *_):
                pass

            def convert(self, mode):
                return types.SimpleNamespace(tobytes=lambda: AWebPAndItsReference.PIXELS)

        pillow = types.ModuleType("PIL")
        pillow.Image = types.SimpleNamespace(open=Opened)
        pillow.features = types.SimpleNamespace(check=lambda _: by == "Pillow", version=lambda _: "1")

        def answers(_, requests):
            replies = []
            for request in requests:
                _, path, out = request.split("\t")
                name = pathlib.Path(path).stem
                pathlib.Path(out).write_bytes(self.PIXELS if name != "other" else self.PIXELS[:-1] + b"\x0a")
                replies.append("error ImageError.Broken" if name == "refused" else "1 2 1")
            return replies

        tally = drawing.Tally()
        with tempfile.TemporaryDirectory() as directory, mock.patch.dict(sys.modules, {"PIL": pillow}), mock.patch.object(drawing, "ask", answers), \
                mock.patch.object(drawing.shutil, "which", lambda _: by == "dwebp" or None), mock.patch.object(drawing.subprocess, "run", dwebp), contextlib.redirect_stdout(io.StringIO()) as said:
            root = pathlib.Path(directory)
            (root / "data").mkdir()
            for name, kind in names.items():
                (root / "data" / name).write_bytes(b"RIFF" + bytes(4) + b"WEBP" + kind + struct.pack("<I", 4) + b"\x02" + bytes(3))
            drawing.webp(None, root / "data", tally, root)
        return tally.parts, said.getvalue()

    def test_either_decodes_the_reference(self):
        for by in ("dwebp", "Pillow"):
            with self.subTest(by=by):
                parts, said = self.tallied(by)
                self.assertEqual(parts, {"WebP lossless": [1, 0, {}], "WebP lossy": [0, 1, {}], "WebP refused as libwebp refuses": [1, 1, {}], "WebP animation": [0, 0, {"dwebp reads none": 1}]})
                self.assertIn("FAIL WebP lossy: other.webp: 1 2 1, other pixels than from", said)
                self.assertIn("by at most 3", said)
                self.assertIn(f"{by} refuses", said)

    def test_without_either_they_are_skipped(self):
        why = {"no dwebp on PATH, nor Pillow with WebP": 1}
        self.assertEqual(self.tallied(None)[0], {"WebP lossless": [0, 0, why], "WebP lossy": [0, 0, why]})


class TheJsonSchemaSuite(unittest.TestCase):
    """What tools/conformance/jsonschema/run.py takes of a suite, wherever in
    it the draft's tests are, with a stand-in for the library."""

    def test_it_reads_the_draft_wherever_the_suite_has_it(self):
        script = load("conformance/jsonschema/run.py")
        group = [{"description": "«é» → 日本", "schema": {"type": "string"}, "tests": [{"description": "a text", "data": "é", "valid": True}]}]
        for tests in ("tests/draft2020-12", "draft2020-12", "suites/draft2020-12/"):
            with self.subTest(tests=tests), tempfile.TemporaryDirectory() as directory:
                root = pathlib.Path(directory)
                for name, content in ((f"{tests}/type.json", group), (f"{tests}/optional/format/date.json", group), ("remotes/draft2020-12/other.json", {"type": "«"}),
                                      ("output-tests/draft2020-12/output-schema.json", {})):
                    (root / name).parent.mkdir(parents=True, exist_ok=True)
                    (root / name).write_text(json.dumps(content, ensure_ascii=False), encoding="utf-8")
                for optional, parts in (([], ["type"]), (["--optional"], ["optional/format/date", "type"])):
                    output = io.TextIOWrapper(io.BytesIO(), encoding="cp1252")
                    asked = []
                    with mock.patch.object(script, "build"), mock.patch.object(script, "ask", lambda _, requests: asked.extend(requests) or ["", *["invalid: «→»"] * (len(requests) - 1)]), \
                            mock.patch.object(sys, "argv", ["run.py", directory, *optional]), contextlib.redirect_stdout(output), self.assertRaises(SystemExit) as ended:
                        script.main()
                    output.flush()
                    said = output.buffer.getvalue().decode("utf-8")
                    self.assertEqual(ended.exception.code, 1)
                    self.assertEqual(re.findall(r"(?m)^FAIL (\S+): «é» → 日本 / a text: invalid: «→», not valid", said), parts)
                    self.assertEqual(json.loads(asked[0]), {"http://localhost:1234/draft2020-12/other.json": {"type": "«"}})

    def test_it_reads_the_one_set_of_tests_for_every_draft(self):
        script = load("conformance/jsonschema/run.py")
        for compatibility, has in (("", True), ("3", True), ("2020", True), ("9999", False), ("=2020", True), ("=2019", False), ("<=2019", False), ("7,<=2019", False),
                                   ("7,<=2020", True), ("=3,7", True), ("<=3,7", True), ("=3,7,<=2019", False)):
            with self.subTest(compatibility=compatibility):
                self.assertEqual(script.has_draft(compatibility), has)

        def case(name, **more):
            return {"description": name, "schema": {}, "tests": [{"description": "a text", "data": "a", "valid": True}], **more}

        files = {"type": [case("every draft"), case("an older one", compatibility="<=7")],
                 "ref": [case("another document", externalSchemas={"http://localhost:1234/tree": {"type": "string"}})],
                 "format-date": [case("noted", tags=["format-annotation"]), case("asserted", tags=["format-assertion"])],
                 "optional/bignum": [case("a big number")], "proposals/new/new": [case("proposed")]}
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            for name, tests in files.items():
                path = root / "validation/tests" / f"{name}.json"
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(json.dumps({"description": name, "tests": tests}), encoding="utf-8")
            (root / "annotations/tests").mkdir(parents=True)
            (root / "annotations/tests/core.json").write_text("{}", encoding="utf-8")
            required = [("format-date", "noted", {}, False), ("ref", "another document", {"http://localhost:1234/tree": {"type": "string"}}, False), ("type", "every draft", {}, False)]
            for optional, wanted in ((False, required), (True, [required[0], ("format-date", "asserted", {}, True), ("optional/bignum", "a big number", {}, False), *required[1:]])):
                groups = [(part, group["description"], documents, formats) for part, group, documents, formats in script.groups_of(root, optional)]
                self.assertEqual(sorted(groups, key=str), sorted(wanted, key=str))


# Windows' own bash is WSL's, which has other paths.
BASH = shutil.which("bash")
if BASH and os.name == "nt" and "system32" in BASH.lower():
    BASH = None


@unittest.skipUnless(BASH, "no bash")
class TheCoverageOfTheStandardLibrary(unittest.TestCase):
    """tools/stdlib-coverage.sh and the report made of it, over a library of
    one module whose coverage a stand-in for `sable` says."""

    THRESHOLDS = ("* 85 70\nlib/A/Grown.sb 20 0 # raise me: few tests\nlib/A/Held.sb 41 70 # raise me: few tests\n"
                  "lib/A/Branches.sb 50 10 # raise me: few tests\nlib/A/Else.sb 0 0 # run elsewhere\n")

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = pathlib.Path(directory.name)
        for name in ("lib/A", "tests/lib/A", "tools/ci"):
            (self.root / name).mkdir(parents=True)
        (self.root / "tests/lib/A/ATests.sb").write_text("module ATests\n", encoding="utf-8")
        for name in ("stdlib-coverage.sh", "sable-executable.sh", "ci/coverage-report.py"):
            shutil.copy(pathlib.Path(HERE, name), self.root / "tools" / name)

    def run_of(self, files, thresholds=THRESHOLDS):
        """The exit status, what the script said, and the report. `files`:
        for each, its lines run, lines, branches run and branches."""
        counted = "".join(f"SF:lib/A/{name}.sb\nLF:{lines}\nLH:{lines_run}\nBRF:{branches}\nBRH:{run}\nend_of_record\n"
                          for name, (lines_run, lines, run, branches) in files.items())
        for name, text in (("counted.info", counted), ("tools/stdlib-coverage.thresholds", thresholds),
                           ("sable.sh", '#!/usr/bin/env bash\nwhile [ "$1" != --lcov ]; do shift; done\ncp counted.info "$2"\n')):
            (self.root / name).write_text(text, encoding="utf-8", newline="\n")
        (self.root / "sable.sh").chmod(0o755)
        done = subprocess.run([BASH, "tools/stdlib-coverage.sh", "A"], cwd=self.root, env={**os.environ, "SABLE": "./sable.sh"},
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8")
        report = subprocess.run([sys.executable, "-I", "-X", "utf8", str(self.root / "tools/ci/coverage-report.py")], stdout=subprocess.PIPE, text=True, encoding="utf-8", check=True)
        return done.returncode, done.stdout, report.stdout

    def test_a_line_to_raise_is_named_where_its_file_is_well_over_it(self):
        code, said, report = self.run_of({"Grown": (30, 100, 0, 0), "Held": (50, 100, 0, 0), "Branches": (50, 100, 2, 10), "Else": (9, 10, 9, 10), "New": (9, 10, 9, 10)})
        self.assertEqual(code, 0, said)
        listed = said.split("raise these lines")[1].split("\n", 1)[1]
        self.assertEqual(listed, "  lib/A/Grown.sb: 30 0 (its line says 20 0)\n  lib/A/Branches.sb: 50 20 (its line says 50 10)\n")
        table = report.split("### Well over their thresholds")[1].split("### Every file")[0]
        self.assertEqual(re.findall(r"`A/(\w+)\.sb`", table), ["Grown", "Branches"])
        self.assertNotIn("❌", report)

    def test_one_that_is_under_fails_and_none_is_to_raise(self):
        code, said, report = self.run_of({"Held": (40, 100, 0, 0), "New": (9, 10, 9, 10)})
        self.assertEqual(code, 1, said)
        self.assertNotIn("raise these lines", said)
        self.assertIn("### Under their thresholds", report)
        self.assertNotIn("### Well over", report)


class AFileThatIsFetched(unittest.TestCase):
    """A download is held to the SHA-256 its script has, and ends (#6030)."""

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = pathlib.Path(directory.name)
        self.there = self.root / "there.txt"
        self.there.write_bytes(b"data")
        self.digest = hashlib.sha256(b"data").hexdigest()

    def test_one_of_its_digest_is_written_and_fetched_once(self):
        path = self.root / "a" / "b" / "here.txt"
        fetching.fetch(self.there.as_uri(), self.digest, path)
        self.assertEqual(path.read_bytes(), b"data")
        self.there.unlink()
        fetching.fetch(self.there.as_uri(), self.digest, path)

    def test_another_is_not_written(self):
        path = self.root / "here.txt"
        with self.assertRaisesRegex(SystemExit, f"SHA-256 {self.digest}, not 00"):
            fetching.fetch(self.there.as_uri(), "00", path)
        self.assertFalse(path.exists())
        path.write_bytes(b"other")
        with self.assertRaisesRegex(SystemExit, "here.txt: SHA-256"):
            fetching.fetch(self.there.as_uri(), self.digest, path)

    def test_a_server_that_says_nothing_is_given_up(self):
        with socket.create_server(("127.0.0.1", 0)) as server:
            url = f"http://127.0.0.1:{server.getsockname()[1]}/"
            with self.assertRaisesRegex(SystemExit, "could not download"):
                fetching.fetched(url, self.digest, timeout=0.2)

    def test_every_script_has_a_time_limit(self):
        unlimited = []
        for path in pathlib.Path(HERE).rglob("*.py"):
            for call in ast.walk(ast.parse(path.read_text(encoding="utf-8"))):
                if isinstance(call, ast.Call) and isinstance(call.func, ast.Attribute) and call.func.attr in ("urlopen", "urlretrieve") \
                        and not any(k.arg == "timeout" for k in call.keywords):
                    unlimited.append(f"{path.relative_to(HERE).as_posix()}:{call.lineno}")
        self.assertEqual(unlimited, [])



class AGeneratorsFile(unittest.TestCase):
    """The scripts of tools/ that write tables and fixtures."""

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = pathlib.Path(directory.name)

    def write(self, name, text):
        path = self.root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8", newline="\n")
        return path

    def test_its_lines_end_in_lf_on_every_system(self):
        found = []
        for path in sorted(pathlib.Path(HERE).rglob("*.py")):
            if path.name.endswith("tests.py"):
                continue
            for call in ast.walk(ast.parse(path.read_text(encoding="utf-8"))):
                if isinstance(call, ast.Call) and "newline" not in {keyword.arg for keyword in call.keywords}:
                    opens = ast.unparse(call.func) == "open" and any(ast.unparse(a) in ("'w'", "'a'") for a in call.args[1:])
                    if opens or isinstance(call.func, ast.Attribute) and call.func.attr == "write_text":
                        found.append(f"{path.relative_to(HERE).as_posix()}:{call.lineno}")
        self.assertEqual(found, [], "these write text with no newline=\"\\n\"")

    def test_a_check_sees_lines_that_end_in_cr_lf(self):
        script = load("float-tables.py")
        committed = pathlib.Path(HERE).parent / "lib/Sable.Core/PowersOfTen.sb"
        copy = self.root / "lib/Sable.Core/PowersOfTen.sb"
        copy.parent.mkdir(parents=True)
        with mock.patch.object(script, "__file__", str(self.root / "tools" / "float-tables.py")):
            copy.write_bytes(committed.read_bytes())
            script.main(["--check"])
            copy.write_bytes(committed.read_bytes().replace(b"\n", b"\r\n"))
            with self.assertRaisesRegex(SystemExit, "is not what tools/float-tables.py writes"):
                script.main(["--check"])
            script.main([])
            self.assertEqual(copy.read_bytes(), committed.read_bytes())

    def test_the_files_of_the_unicode_blocks_are_those_committed(self):
        script = load("web-encoding-tables.py")
        root = pathlib.Path(HERE).parent
        ranges, test = ((root / name).read_text(encoding="utf-8") for name in ("lib/Sable.Text/UnicodeRange+Blocks.sb", "tests/lib/Sable.Text/UnicodeBlocks.sb"))
        blocks = re.findall(r"/// U\+(\w+) to U\+(\w+): (.*)\.\n", ranges)
        text = f"# Blocks-{script.ucd.VERSION}.txt\n\n" + "".join(f"{first}..{last}; {name}\n" for first, last, name in blocks)
        text += "D800..DB7F; High Surrogates\n10000..1007F; Linear B Syllabary\n"
        self.assertEqual(script.blocks(self.write("Blocks.txt", text)), (ranges, test))

    def test_a_file_of_another_version_of_unicode_is_named(self):
        ucd = load("ucd.py")
        for name, head in (("Scripts.txt", "# Scripts-{}.txt\n# Date: 2024\n"), ("IdnaMappingTable.txt", "# IdnaMappingTable.txt\n# Date: 2024\n# Version: {}\n"),
                           ("emoji-data.txt", "# emoji-data.txt\n# Used with Emoji Version {} and subsequent minor revisions\n")):
            path = self.write(name, head.format("16.0" if name.startswith("emoji") else "16.0.0") + "\n0041 ; a # A\n")
            self.assertEqual(list(ucd.data_lines(path)), [["0041", "a"]])
            self.write(name, head.format("15.1.0") + "\n0041 ; a\n")
            with self.assertRaisesRegex(SystemExit, rf"{re.escape(name)} is of Unicode 15\.1\.0, and 16\.0\.0's is wanted"):
                ucd.read(path)
        with self.assertRaisesRegex(SystemExit, "IdnaMappingTable.txt does not say which version"):
            ucd.read(self.write("IdnaMappingTable.txt", "0000..10FFFF ; valid # Version: 16.0.0\n"))
        self.assertEqual(ucd.read(self.write("UnicodeData.txt", "0041;A\n")), "0041;A\n")

    def test_a_missing_data_file_leaves_the_shaping_tables_whole(self):
        script = load("shaping-tables.py")
        output = self.write("ShapingTables.sb", "the tables\n")
        self.write("IndicShapingInvalidCluster.txt", "").unlink()
        with mock.patch.object(script, "OUTPUT", output), mock.patch.object(script.ucd, "general_categories", lambda directory: ["Lu"] * 0x110000), \
                mock.patch.object(script, "indic_properties", lambda directory: {}), mock.patch.object(script, "use_properties", lambda directory: {}), \
                mock.patch.object(script, "right_to_left_scripts", lambda directory: ""):
            with self.assertRaisesRegex(SystemExit, "IndicShapingInvalidCluster.txt: no such file"):
                script.main([str(self.root)])
            self.assertEqual(output.read_text(encoding="utf-8"), "the tables\n")
            self.write("IndicShapingInvalidCluster.txt", "0905 0946 ;\n")
            with contextlib.redirect_stdout(io.StringIO()):
                script.main([str(self.root)])
            self.assertTrue(output.read_text(encoding="utf-8").endswith("let vowelConstraints: Int[] = [\n    2, 0x905, 0x946,\n]\n"))

    def test_the_committed_tables_are_the_shared_codes(self):
        tables = load("tables.py")
        for name in ("lib/Sable.Drawing/ShapingTables.sb", "lib/Sable.Net/IdnaTables.sb"):
            text = (pathlib.Path(HERE).parent / name).read_text(encoding="utf-8")
            found = 0
            for made in re.finditer(r'^// ([^\n]*)\n// \d+ records of (\d+) digits\.\nconst (\w+)Count = \d+\nconst \w+ = """\n(.*?)\n    """\n', text, re.M | re.S):
                comment, width, called, body = made[1], int(made[2]), made[3], [line[4:] for line in made[4].split("\n")]
                whole = "".join(body)
                records = [whole[i:i + width] for i in range(0, len(whole), width)]
                self.assertEqual(tables.table(called, records, width, comment, len(body[0]) // width), made[0])
                found += 1
            staged = (r'(?:^// ([^\n]*)\n)?^// \d+ blocks of (\d+) named in (\w+)Index, \d+ distinct ones in \w+, (\d) digit\(s\) a value\.\n'
                      r'const \w+ = \d+\nconst \w+ = \d+\n(const \w+Width = \d\n)?const \w+ = """\n(.*?)\n    """\nconst \w+ = """\n(.*?)\n    """\n')
            for made in re.finditer(staged, text, re.M | re.S):
                comment, size, called, width, says_width, index, blocks = made.groups()
                index, blocks = ([line[4:].replace("\\\\", "\\") for line in part.split("\n")] for part in (index, blocks))
                index, width = "".join(index), int(width)

                def number(text):
                    return sum((ord(c) - 48) << 6 * i for i, c in enumerate(text))

                values = [number(blocks[number(index[i:i + 2])][j:j + width]) for i in range(0, len(index), 2) for j in range(0, int(size) * width, width)]
                values += [0] * (0x110000 - len(values))
                self.assertEqual(tables.staged_table(called, values, comment, (int(size).bit_length() - 1,), bool(says_width)), made[0])
                found += 1
            self.assertGreater(found, 1, name)

    def test_a_range_of_unicode_data_is_one_line(self):
        ucd = load("ucd.py")
        self.write("UnicodeData.txt", "0041;LATIN CAPITAL LETTER A;Lu\n3400;<CJK Ideograph Extension A, First>;Lo\n4DBF;<CJK Ideograph Extension A, Last>;Lo\n")
        self.assertEqual([(first, last) for first, last, _ in ucd.unicode_data(self.root)], [(0x41, 0x41), (0x3400, 0x4DBF)])
        found = ucd.general_categories(self.root)
        self.assertEqual([found[c] for c in (0x41, 0x42, 0x33FF, 0x3400, 0x4000, 0x4DBF, 0x4DC0)], ["Lu", "Cn", "Cn", "Lo", "Lo", "Lo", "Cn"])
        self.assertEqual(ucd.code_range("0041"), (0x41, 0x41))
        self.assertEqual(ucd.code_range("0041..005A"), (0x41, 0x5A))

    def test_a_file_is_replaced_by_a_whole_one(self):
        tables = load("tables.py")
        path = self.write("Tables.sb", "the tables\n")
        with self.assertRaises(UnicodeEncodeError):
            tables.write(path, "half of them\n\ud800")
        self.assertEqual(path.read_bytes(), b"the tables\n")
        tables.write(path, "all of them, \u00e9\n")
        self.assertEqual(path.read_bytes(), "all of them, \u00e9\n".encode())
        self.assertEqual([file.name for file in self.root.iterdir()], ["Tables.sb"])

    def icu(self, directory, version, *endings):
        for name in ("libicudata", "libicuuc", "libicui18n"):
            for ending in endings:
                self.write(f"{directory}/{name}{ending.format(version)}", "")

    def test_icu_is_found_as_homebrew_and_distributions_lay_it_out(self):
        script = load("locale-tables.py")
        for root, version in (("arm", 77), ("intel", 78), ("intel", 9)):
            self.write(f"{root}/icu4c@{version}/LICENSE", "")
        homebrew = tuple((self.root / root).as_posix() for root in ("arm", "intel"))
        self.assertEqual(pathlib.Path(script.icu_prefix(homebrew)), self.root / "intel/icu4c@78")
        with self.assertRaisesRegex(SystemExit, "no ICU found: .*nowhere/icu4c@<version> were looked for"):
            script.icu_prefix(("nowhere",))
        self.icu("brew/lib", 78, ".{}.dylib", ".{}.1.dylib", ".dylib")
        self.icu("debian/lib/i386-linux-gnu", 74, ".so.{}")
        self.icu("debian/lib/x86_64-linux-gnu", 74, ".so.{}", ".so.{}.2", ".so")
        self.icu("fedora/lib64", 76, ".so.{}", ".so.{}.1")
        for prefix, directory, version in (("brew", "lib", "78"), ("debian", "lib/x86_64-linux-gnu", "74"), ("fedora", "lib64", "76")):
            paths, found = script.icu_libraries((self.root / prefix).as_posix(), "x86_64")
            self.assertEqual(found, version)
            self.assertEqual([pathlib.Path(path).name.split(".")[0] for path in paths], ["libicudata", "libicuuc", "libicui18n"])
            self.assertTrue(all(pathlib.Path(path).parent == self.root / prefix / directory and f".{version}" in path for path in paths), paths)
        with self.assertRaisesRegex(SystemExit, "no ICU in .*arm: .*were looked for in .*arm/lib, .*arm/lib64"):
            script.icu_libraries((self.root / "arm").as_posix())
        self.write("fedora/share/licenses/libicu/LICENSE", "")
        self.assertEqual(pathlib.Path(script.icu_license((self.root / "fedora").as_posix())), self.root / "fedora/share/licenses/libicu/LICENSE")
        with self.assertRaisesRegex(SystemExit, "pass --license <file>"):
            script.icu_license((self.root / "debian").as_posix())


class ScriptsThatTakeNoOptionTheyDoNotKnow(unittest.TestCase):
    """A misspelled option started the work, or was a file's name."""

    SCRIPTS = ["arabic-pua-tables.py", "brotli-dictionary.py", "float-tables.py", "hpack-tables.py", "hyphenation-patterns.py", "idna-tables.py", "language-tag-tables.py",
               "locale-tables.py", "lsp-bench.py", "otlp-protos.py", "parent-locales.py", "qpack-tables.py", "shaping-tables.py", "unicode-tables.py", "web-encoding-tables.py", "well-known-protos.py",
               "ziggurat-tables.py",
               *(f"conformance/{name}.py" for name in (
                   "audio/opus_excerpts", "audio/run", "clef/run", "compression/run", "compression/throughput", "drawing/canvas", "drawing/font", "drawing/ico-fixtures",
                   "drawing/jpeg-fixtures", "drawing/process", "drawing/run", "drawing/shape", "drawing/svg", "drawing/tiff-fixtures", "drawing/webp-fixtures",
                   "grpc/run", "hashing/run", "http/run", "jose/run", "json/fetch", "net/run", "openapi/fetch", "openapi/run", "otel/run", "pkcs12/make", "pqc/fetch",
                   "quic/run", "semver/run", "sparse/fetch", "sparse/run", "text/codepages",
                   "text/html", "text/run", "text/scripts", "text/vertical", "text/width", "time/fetch", "time/run", "webauthn/vectors", "xml/run", "xml/xslt-fetch", "yaml/run"))]
    # Those that take no argument, or none they must be given.
    NEEDLESS = {"text/width", "drawing/canvas", "drawing/ico-fixtures", "drawing/jpeg-fixtures", "drawing/process", "drawing/tiff-fixtures", "drawing/webp-fixtures"}

    def said(self, script, *arguments):
        done = subprocess.run([sys.executable, "-I", "-X", "utf8", os.path.join(HERE, script), *arguments], stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf-8", timeout=120)
        return done.returncode, done.stdout, done.stderr

    def test_each_says_its_usage(self):
        # None of them may come to its work: each has a parser, which is asked first.
        for script in self.SCRIPTS:
            self.assertRegex(pathlib.Path(HERE, script).read_text(encoding="utf-8"), r"argparse\.ArgumentParser\(|\bparser\(__doc__\)", script)
        with concurrent.futures.ThreadPoolExecutor(4) as pool:
            for script, (status, out, said) in zip(self.SCRIPTS, pool.map(lambda script: self.said(script, "--nonsense"), self.SCRIPTS)):
                self.assertEqual((status, out), (2, ""), script)
                self.assertRegex(said, r"(?s)^usage: .*\berror: ", script)
            for script, (status, out, said) in zip(self.SCRIPTS, pool.map(lambda script: self.said(script, "--help"), self.SCRIPTS)):
                self.assertEqual((status, said), (0, ""), script)
                self.assertTrue(out.startswith("usage: "), script)

    def test_one_told_no_data_says_its_usage(self):
        needy = [script for script in self.SCRIPTS if script.startswith("conformance/") and script.removeprefix("conformance/").removesuffix(".py") not in self.NEEDLESS]
        with concurrent.futures.ThreadPoolExecutor(4) as pool:
            for script, (status, out, said) in zip(needy, pool.map(self.said, needy)):
                self.assertEqual((status, out), (2, ""), script)
                self.assertRegex(said, r"(?s)^usage: .*\berror: ", script)

    def test_an_option_without_its_value_says_the_usage(self):
        for script, *arguments in (("drawing/run", "--gif"), ("audio/run", "--vorbis", "one"), ("drawing/svg", "tests", "--only"), ("drawing/shape", "data", "--pick"), ("drawing/shape", "data", "--pick", "out"),
                                  ("grpc/run", "self", "--tls"), ("http/run", "redbot", "--host"), ("time/run", "data", "--table"), ("time/run", "--links")):
            status, _, said = self.said(f"conformance/{script}.py", *arguments)
            self.assertEqual(status, 2, script)
            self.assertIn("error: ", said)

    def test_the_oldest_python_is_the_one_contributing_asks_for(self):
        text = pathlib.Path(HERE, "..", "CONTRIBUTING.md").read_text(encoding="utf-8")
        self.assertIn(f"Python {'.'.join(map(str, OLDEST))} or later", text)

    def test_what_does_not_go_together_says_the_usage(self):
        for script, *arguments in (("grpc/run", "self", "program"), ("grpc/run", "server"), ("grpc/run", "both"), ("http/run", "redbot"), ("http/run", "h2spec"),
                                  ("http/run", "redbot", "--host", "name"), ("quic/run", "self", "no-such-case"), ("semver/run", "fetch"), ("semver/run", "get", "data"),
                                  ("time/run", "data", "--links", "a"), ("time/run", "data", "--table", "a", "--links", "b"), ("clef/run", "seq"), ("pkcs12/make", "openssl")):
            status, out, said = self.said(f"conformance/{script}.py", *arguments)
            self.assertEqual((status, out), (2, ""), (script, arguments))
            self.assertRegex(said, r"(?s)^usage: .*\berror: ", script)
        for script in ("hpack-tables.py", "qpack-tables.py", "well-known-protos.py"):
            self.assertEqual(self.said(script)[:2], (2, ""), script)

    def test_what_they_are_told_reaches_their_work(self):
        def run(path, *arguments, **stands):
            script = load(path)
            with contextlib.ExitStack() as held, contextlib.redirect_stdout(io.StringIO()):
                held.enter_context(mock.patch.object(sys, "argv", [path, *arguments]))
                held.enter_context(mock.patch.object(common, "build", lambda program: program))
                for name, stand in stands.items():
                    held.enter_context(mock.patch.object(script, name, stand))
                return script.main()

        asked = []
        note = lambda name: lambda *given, **more: asked.append((name, *given, *more.values()))  # noqa: E731
        run("conformance/semver/run.py", "fetch", "data", fetch=note("fetch"), run=note("run"))
        run("conformance/time/run.py", "data", "--table", "tz", write_table=note("table"), add_links=note("links"))
        run("conformance/time/run.py", "--links", "tz", write_table=note("table"), add_links=note("links"))
        self.assertEqual(asked, [("fetch", pathlib.Path("data")), ("table", pathlib.Path("data"), "tz"), ("links", "tz")])

        asked = []
        serving = lambda ports, everywhere=False: contextlib.nullcontext(asked.append(everywhere) or "asset")  # noqa: E731
        for arguments in (["docker", "run", "--rm", "--host", "x"], ["--host", "name", "redbot", "-o", "har"]):
            run("conformance/http/run.py", "redbot", *arguments, serving=serving, redbot=lambda command, host, port, asset: asked.append((command, host, asset)))
        run("conformance/http/run.py", "h2spec", "path", serving=serving, h2spec=lambda path, ports: asked.append(path))
        self.assertEqual(asked, [False, (["docker", "run", "--rm", "--host", "x"], "127.0.0.1", "asset"), True, (["redbot", "-o", "har"], "name", "asset"), False, "path"])

    def test_one_imported_does_nothing(self):
        with mock.patch.dict(sys.modules):
            for script in self.SCRIPTS:
                load(script)

    def test_a_plan_of_no_shards_is_bad_usage(self):
        with contextlib.redirect_stderr(io.StringIO()):
            for count in ("0", "-1"):
                self.assertEqual(library_tests.main(["--plan", count]), 2)

    def test_a_number_that_makes_no_run_is_refused(self):
        for arguments in (["--files", "0"], ["--sites", "-1"], ["--asks", "none"], ["--pause", "-1"], ["--fils", "60"]):
            said = io.StringIO()
            with contextlib.redirect_stderr(said), self.assertRaises(SystemExit) as ended, mock.patch.object(lsp_bench, "generate", side_effect=AssertionError):
                lsp_bench.main(arguments)
            self.assertEqual(ended.exception.code, 2)


class AConformanceScriptsReason(unittest.TestCase):
    """What a conformance script ends with where something is wrong, which was
    a traceback, half a reason or none."""

    run_script = DataThatIsNotThere.run_script

    def test_what_fails_is_said_whatever_the_code_page(self):
        code = (f"import sys; sys.path.insert(0, {os.path.join(HERE, 'conformance')!r}); sys.stdout.reconfigure(encoding='ascii'); import common; "
                "tally = common.Tally(); tally.check('one', False, '\\u263a'); tally.finish()")
        done = subprocess.run([sys.executable, "-I", "-c", code], capture_output=True, timeout=120)
        self.assertIn("FAIL one: \u263a", done.stdout.decode("utf-8"))
        self.assertIn("1 failed", done.stdout.decode("utf-8"), done.stderr)

    def test_a_server_that_ends_by_itself_is_quoted(self):
        for stays, expected in (("", "the server ended with 3 by itself: the port is in use"), ("import time; time.sleep(600)", "")):
            code = f"import sys; print('one', flush=True); print('the port is in use', file=sys.stderr, flush=True); {stays or 'sys.exit(3)'}"
            said, server = io.StringIO(), []
            start = common.process_tree.Program

            def program(*arguments, **options):
                server.append(start(*arguments, **options))
                return server[0]

            with contextlib.redirect_stderr(said), mock.patch.object(common.process_tree, "Program", program):
                with common.serving([sys.executable, "-I", "-c", code], [], says_line=True, tells=True) as line:
                    self.assertEqual(line, "one")
                    if not stays:
                        server[0].wait(timeout=60)
            self.assertEqual(said.getvalue().strip(), expected)

    def test_why_the_events_were_not_sent_is_one_line(self):
        clef = load("conformance/clef/run.py")
        code = "import sys; print('[1]'); print('Seq took 0 of 8', file=sys.stderr); sys.exit(1)"
        with self.assertRaises(SystemExit) as end:
            clef.written(sys.executable, "-I", "-c", code)
        self.assertEqual(end.exception.code, "events.sb ended with 1: Seq took 0 of 8")
        self.assertEqual(clef.written(sys.executable, "-I", "-c", "print('[1]')"), [[1]])

    def test_a_codec_or_a_level_there_is_none_of_is_bad_usage(self):
        for given, why in (("snappy:1", "no codec 'snappy'; there are lz4, gzip, zstd, brotli, xz, bzip2"), ("gzip:0", "gzip has no level 0"), ("zstd:0", "zstd has no level 0"), ("xz:six", "levels are numbers")):
            code, said = self.run_script("compression/throughput.py", "--codec", given, "corpus")
            self.assertEqual(code, 2)
            self.assertIn(why, said)
        throughput, run = load("conformance/compression/throughput.py"), load("conformance/compression/run.py")
        self.assertIs(throughput.WRITERS, run.WRITERS)
        self.assertEqual(throughput.WRITERS["zstd"](-5), ["zstd", "-cq", "--fast=5"])
        self.assertTrue(throughput.has("zstd", -5))

    def test_each_case_named_to_pick_has_passed(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "in-house" / "tests").mkdir(parents=True)
            (root / "in-house" / "tests" / "a.tests").write_text("../fonts/none.ttf;;U+0061;[a]\n", encoding="utf-8")
            out = root / "cases.txt"
            out.write_text("as it was", encoding="utf-8")
            code, said = self.run_script("drawing/shape.py", root, "--pick", out, "a.tests:1", "a.tests:3")
            self.assertEqual(code, 1)
            self.assertIn("--pick a.tests:1: skipped\n--pick a.tests:3: not found\n", said)
            self.assertEqual(out.read_text(encoding="utf-8"), "as it was")

            (root / "tests" / "shapes" / "rect").mkdir(parents=True)
            for name in ("good", "bad", "bare"):
                (root / "tests" / "shapes" / "rect" / f"{name}.svg").write_text("<svg/>", encoding="utf-8")
                if name != "bare":
                    (root / "tests" / "shapes" / "rect" / f"{name}.png").write_bytes(b"")
            names = [f"shapes/rect/{name}" for name in ("good", "bad", "bare", "none")]
            answer = lambda line: "400 1 9" if "good" in line else "400 90 9"  # noqa: E731
            code, said = self.run_script("drawing/svg.py", root, "--pick", root / "picked", *names, answer=answer)
            self.assertEqual(code, 1)
            self.assertIn("--pick shapes/rect/bad: failed\n--pick shapes/rect/bare: skipped\n--pick shapes/rect/none: not found\n", said)
            self.assertEqual(sorted(path.name for path in (root / "picked").iterdir()), ["shapes--rect--good.png", "shapes--rect--good.svg"])
            (root / "tests" / "shapes" / "rect" / "bad.svg").unlink()
            self.assertEqual(self.run_script("drawing/svg.py", root, "--pick", root / "picked", names[0], answer=answer)[0], 0)


class AWidthWithAReason(unittest.TestCase):
    """#6108: text/width.py excused a wrong width of a character its reasons
    do not name."""

    def test_only_the_characters_named_are_excused(self):
        reason = load("conformance/text/width.py").reason
        for code, ours, theirs in ((0x5D0, 2, 1), (0x903, 0, 1), (0x915, 2, 1), (0x5D0, 7, -1), (0x5D0, 2, -1), (0x378, 3, -1), (0x41, 0, -1), (0x4E00, 1, -1)):
            self.assertIsNone(reason(code, ours, theirs), f"U+{code:04X} {ours} {theirs}")
        for code, ours, theirs in ((0x2630, 2, 1), (0x4DC0, 2, 1), (0x1D360, 2, 1), (0x9BE, 0, 1), (0x903, 1, 0), (0x5D0, 1, -1), (0x378, 1, -1), (0x378, 2, -1), (0, 0, -1)):
            self.assertIsNotNone(reason(code, ours, theirs), f"U+{code:04X} {ours} {theirs}")


class AFontOrACanvasThatIsNotAsItShouldBe(unittest.TestCase):
    FONT = pathlib.Path(HERE).parent / "tests" / "lib" / "Sable.Drawing" / "fonts" / "SableTestOps.otf"
    run_script = DataThatIsNotThere.run_script

    def test_an_offset_out_of_the_table_refuses_the_font(self):
        font = load("conformance/drawing/font.py")
        data = bytearray(self.FONT.read_bytes())
        at, length = font.Font(bytes(data)).tables["CFF "][:2]
        cff = font.cff if hasattr(font, "cff") else sys.modules["cff"]
        table = bytes(data[at:at + length])
        # The charset's operator is 15, after an offset of 28 and two bytes.
        operand = next(k for k in range(len(table)) if table[k] in (28, 29) and table[k + (3 if table[k] == 28 else 5)] == 15)
        glyphs = font.Font(bytes(data)).glyph_count
        for offset in (773, 30000, -5):
            size, form = (2, ">h") if table[operand] == 28 else (4, ">i")
            bad = bytearray(table)
            struct.pack_into(form, bad, operand + 1, offset)
            with self.assertRaises(cff.Bad):
                cff.Cff(bytes(bad), glyphs)
            data[at:at + length] = bad
            with tempfile.TemporaryDirectory() as directory:
                path = pathlib.Path(directory, "bad.otf")
                path.write_bytes(data)
                code, said = self.run_script("drawing/font.py", "check", path, path, answer=lambda line: "error refused")
            self.assertEqual(code, 0, said)
            self.assertRegex(said, r"refused +2 passed")
        with self.assertRaises(cff.Bad):
            cff.read_index(table, -5)
        with self.assertRaises(cff.Bad):
            cff.read_index(table, len(table) - 1)

    def test_a_font_of_bitmaps_alone_has_empty_outlines(self):
        font = load("conformance/drawing/font.py")
        path = self.FONT.with_name("NotoColorEmoji.subset.ttf")
        read = font.Font(path.read_bytes())
        lines = font.describe(read)
        glyphs = [line.split(" ") for line in lines if line.startswith("glyph ")]
        # A glyph's number, advance and side bearing, and no outline after.
        self.assertEqual([len(line) for line in glyphs], [4] * read.glyph_count)
        self.assertTrue(read.cmap)

        def answers(said):
            def answer(line):
                _, _, out = line.split("\t")
                pathlib.Path(out).write_text("\n".join(said) + "\n", encoding="utf-8")
                return "ok"

            return answer

        code, said = self.run_script("drawing/font.py", "check", path, answer=answers(lines))
        self.assertEqual(code, 0, said)
        self.assertRegex(said, rf"glyph +{read.glyph_count} passed")
        # The rest of it is compared as any other font's.
        code, said = self.run_script("drawing/font.py", "check", path, answer=answers([line.replace("family Noto", "family Nota") for line in lines]))
        self.assertEqual(code, 1, said)
        self.assertRegex(said, r"family +0 passed +1 failed")

    def test_outlines_without_loca_refuse_the_font(self):
        font = load("conformance/drawing/font.py")
        whole = self.FONT.with_name("SableTestSans.ttf").read_bytes()
        for tags in ([b"loca"], [b"loca", b"glyf"]):
            data = bytearray(whole)
            for k in range(struct.unpack_from(">H", data, 4)[0]):
                if bytes(data[12 + 16 * k:16 + 16 * k]) in tags:
                    data[12 + 16 * k:16 + 16 * k] = b"none"
            with self.assertRaisesRegex(Exception, "no loca"):
                font.Font(bytes(data))

    def test_a_malformed_glyph_is_malformed_in_the_subset(self):
        def subset(line):
            _, path, out, *_ = line.split("\t")
            data = pathlib.Path(path).read_bytes()
            pathlib.Path(out).write_bytes(data)
            pathlib.Path(out + ".map").write_text(" ".join(map(str, range(count))), encoding="utf-8")
            return "ok"

        font = load("conformance/drawing/font.py")
        read = font.Font(self.FONT.read_bytes())
        count = read.glyph_count
        self.assertIn("error", [font.outline_text(read, glyph) for glyph in range(count)])
        _, said = self.run_script("drawing/font.py", "subsets", self.FONT, answer=subset)
        # The font's own checksums are not what a whole font's are.
        self.assertRegex(said, rf"glyph +{3 * count} passed +0 failed")

    def test_a_scene_there_is_none_of_is_named(self):
        for arguments, why in ((["rect-nope"], "no scene 'rect-nope'"), (["--resvg", "rect-nope"], "no scene 'rect-nope'"), (["--chekc"], "--chekc")):
            code, said = self.run_script("drawing/canvas.py", *arguments)
            self.assertEqual(code, 2)
            self.assertIn(why, said)

    def test_a_png_is_read_as_every_type_says(self):
        png = load("conformance/drawing/png.py")

        def image(color, depth, rows, *more):
            def chunk(kind, data):
                return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
            head = struct.pack(">IIBBBBB", 2, 1, depth, color, 0, 0, 0)
            return png.SIGNATURE + b"".join(chunk(*one) for one in [(b"IHDR", head), *more, (b"IDAT", zlib.compress(rows)), (b"IEND", b"")])

        two = [(1, 2, 3, 255), (4, 5, 6, 255)]
        # The one color a tRNS of an image without a palette makes clear.
        self.assertEqual(png.decoded(image(2, 8, bytes([0, 1, 2, 3, 4, 5, 6]), (b"tRNS", bytes([0, 1, 0, 2, 0, 3])))), (2, 1, [(1, 2, 3, 0), two[1]]))
        self.assertEqual(png.decoded(image(0, 8, bytes([1, 7, 1]), (b"tRNS", bytes([0, 7])))), (2, 1, [(7, 7, 7, 0), (8, 8, 8, 255)]))
        self.assertEqual(png.decoded(image(3, 1, bytes([0, 0x40]), (b"PLTE", bytes([1, 2, 3, 4, 5, 6])), (b"tRNS", bytes([9])))), (2, 1, [(1, 2, 3, 9), two[1]]))
        self.assertEqual(png.decoded(image(2, 16, bytes([0, 1, 9, 2, 9, 3, 9, 4, 9, 5, 9, 6, 9]))), (2, 1, two))
        self.assertEqual(png.decoded(png.encoded(1, 2, two)), (1, 2, two))

    def test_a_bitmap_glyph_has_the_key_of_its_png(self):
        color = load("conformance/drawing/color.py")
        png = sys.modules["png"]
        rows = bytes([0, 1, 2, 3, 4, 5, 6])

        def chunk(kind, data):
            return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
        data = (png.SIGNATURE + chunk(b"IHDR", struct.pack(">IIBBBBB", 2, 1, 8, 2, 0, 0, 0)) + chunk(b"tRNS", bytes([0, 1, 0, 2, 0, 3]))
                + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b""))
        with mock.patch.object(color, "bitmap_paint", lambda width, height, pixels, local: pixels):
            drawer = object.__new__(color.Drawer)
            drawer.ops = []
            drawer.font = mock.Mock(units=1, base_paint=lambda glyph: None, layers_v0=lambda glyph: None, bitmap=lambda glyph, size: (data, 1, 0, 0))
            self.assertTrue(drawer.glyph(0, 0, 0, 1))
        painted = [op for op in drawer.ops if [(1, 2, 3, 0), (4, 5, 6, 255)] in op]
        self.assertEqual(len(painted), 1, drawer.ops)

    def test_an_image_of_another_size_fails(self):
        canvas = load("conformance/drawing/canvas.py")
        white = (255, 255, 255, 255)
        with tempfile.TemporaryDirectory() as directory, contextlib.redirect_stdout(io.StringIO()) as said:
            golden = pathlib.Path(directory)
            (golden / "resvg").mkdir()
            scene = {"name": "one", "width": 4, "height": 2, "background": white, "fills": []}

            def run(*arguments, sizes=((4, 2), (4, 2)), made=(4, 2)):
                for path, (width, height) in zip((golden / "one.png", golden / "resvg" / "one.png"), sizes):
                    canvas.write_png(path, width, height, [white] * (width * height))
                said.truncate(said.seek(0))
                with (mock.patch.object(canvas, "GOLDEN", golden), mock.patch.object(canvas, "ROOT", golden), mock.patch.object(canvas, "scenes", lambda: [scene]), mock.patch.object(canvas, "text_scenes", lambda: []),
                      mock.patch.object(canvas, "color_scenes", lambda: []), mock.patch.object(canvas, "render", lambda scene: [white] * 8),
                      mock.patch.object(canvas, "resvg", lambda scene, scratch: (*made, [white] * (made[0] * made[1])))):
                    return canvas.main(list(arguments)), said.getvalue()

            self.assertEqual(run("--check"), (0, "one: same\n"))
            self.assertEqual(run("--resvg", "--check")[0], 0)
            code, text = run("--check", sizes=((2, 4), (4, 2)))
            self.assertEqual((code, text), (1, "one: 2 by 4 with 8 pixels, where the scene is 4 by 2\n"))
            self.assertEqual(run("--resvg", "--check", sizes=((8, 2), (4, 2)))[0], 1)
            self.assertEqual(run("--resvg", "--check", sizes=((4, 2), (8, 2)))[0], 1)
            code, text = run("--resvg", made=(5, 2))
            self.assertEqual((code, text), (1, "one: resvg's render is 5 by 2, where the scene is 4 by 2\n"))


@unittest.skipUnless(BASH, "no bash")
class TheShellScriptsOfTools(unittest.TestCase):
    """The shell scripts, with stand-ins for what they run."""

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = pathlib.Path(scratch.name).resolve()
        self.tools = self.root / "tools"
        self.tools.mkdir()

    def script(self, path, text):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("#!/bin/sh\n" + text, encoding="utf-8", newline="\n")
        path.chmod(0o755)
        return path

    def run_shell(self, *command, cwd=None, given=None, **environment):
        with_tools = str(self.tools) + os.pathsep + os.environ["PATH"]
        left = {name: value for name, value in os.environ.items() if name not in ("SABLE", "SABLE_VERSION", "SABLE_REPOSITORY", "REQUIRE")}
        return subprocess.run([BASH, *map(str, command)], cwd=cwd or self.root, env={**left, "PATH": with_tools, **environment}, input=given,
                              stdin=None if given is not None else subprocess.DEVNULL, capture_output=True, encoding="utf-8", timeout=120)

    # sable-executable.sh (#6031).

    def helper(self, *options, cwd=None, **environment):
        code = f'root=$1; . "$root/sable-executable.sh"; sable_executable {" ".join(options)}'
        return self.run_shell("-c", code, "sh", pathlib.Path(HERE).as_posix(), cwd=cwd, **environment)

    def test_a_relative_sable_is_made_absolute(self):
        self.script(self.root / "bin" / "sable", "echo ran\n")
        done = self.helper(SABLE="bin/sable")
        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertRegex(done.stdout, r"^(/|[A-Za-z]:).*/bin/sable\n$")
        self.assertEqual(self.run_shell("-c", f"cd / && '{done.stdout.strip()}'").stdout, "ran\n")
        self.script(self.tools / "sable-here", "echo ran\n")
        self.assertRegex(self.helper(SABLE="sable-here").stdout, r"^(/|[A-Za-z]:).*/tools/sable-here\n$")

    def test_a_sable_that_is_not_there_is_named_by_both(self):
        for given in ("nosuch", "bin/nosuch"):
            done = self.helper(SABLE=given)
            self.assertEqual((done.returncode, done.stdout), (1, ""))
            with mock.patch.dict(os.environ, {"SABLE": given}), self.assertRaises(SystemExit) as end:
                compiler_tests.sable_executable.sable()
            self.assertEqual(done.stderr.strip(), end.exception.code)
            self.assertIn(f"SABLE is '{given}'", end.exception.code)
        # Where it may be missing, it is where it would be.
        self.assertRegex(self.helper("Debug", "--missing-ok", SABLE="bin/nosuch").stdout, r"^(/|[A-Za-z]:).*/bin/nosuch\n$")

    def test_the_vulkan_binding_finds_a_relative_sable(self):
        for name in ("tools/sable-executable.sh", "examples/vulkan/generate.sh"):
            (self.root / name).parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(pathlib.Path(HERE).parent / name, self.root / name)
        (self.root / "include" / "vulkan").mkdir(parents=True)
        (self.root / "include" / "vulkan" / "vulkan_core.h").write_text("", encoding="utf-8")
        self.script(self.root / "bin" / "sable", 'echo "$1" "$(basename "$PWD")"\n')
        done = self.run_shell("examples/vulkan/generate.sh", SABLE="bin/sable", VULKAN_INCLUDE=(self.root / "include").as_posix())
        self.assertEqual((done.returncode, done.stdout), (0, "bindgen vulkan\nfmt vulkan\n"), done.stderr)

    # concurrency.sh (#6051).

    def test_only_a_port_there_is_can_be_required(self):
        self.script(self.root / "sable", "echo measured\n")
        for given, arguments, why in (("golang", [], "REQUIRE names 'golang'"), ("dotnet, goo", [], "REQUIRE names 'goo'"), ("go", ["PingPong"], "REQUIRE is for the ports")):
            done = self.run_shell(pathlib.Path(HERE, "bench", "concurrency.sh").as_posix(), *arguments, SABLE="./sable", REQUIRE=given)
            self.assertEqual((done.returncode, done.stdout), (2, ""))
            self.assertIn(why, done.stderr)
        done = self.run_shell(pathlib.Path(HERE, "bench", "concurrency.sh").as_posix(), "PingPong", SABLE="./sable")
        self.assertEqual((done.returncode, done.stdout), (0, "measured\n"), done.stderr)

    # linux/test.sh (#6171, #6172): its container's script is run here, each command of it a stand-in.

    def linux_tests(self, *arguments, apt="exit 0"):
        self.script(self.tools / "docker", 'while [ "$1" != sh ]; do shift; done\nshift 2\nscript=$1\nshift\nexec sh -c "$script" "$@"\n')
        self.script(self.tools / "apt-get", f'echo "apt-get $*" >> asked\necho "no package $3"\n{apt}\n')
        self.script(self.tools / "python3", 'for each; do echo "[$each]"; done >> "asked"\n')
        for name in ("mkdir", "find", "clang", "cp"):
            self.script(self.tools / name, ":\n")
        # The container's own folders are not here.
        text = pathlib.Path(HERE, "linux", "test.sh").read_text(encoding="utf-8")
        for path, here in (("cd /work", "cd ."), ("/tmp/said", "said"), ("/source/", "none/")):
            self.assertIn(path, text)
            text = text.replace(path, here)
        (self.root / "asked").write_text("", encoding="utf-8")
        script = self.script(self.root / "linux" / "test.sh", text)
        done = self.run_shell(script.as_posix(), *arguments)
        return done, (self.root / "asked").read_text(encoding="utf-8").splitlines()

    def test_the_containers_tests_get_each_argument_as_it_was_written(self):
        given = ["--filter", "a b", "arc-tests.sb::(x)", "it's $HOME; \"q\" *", ""]
        done, asked = self.linux_tests(*given)
        self.assertEqual(done.returncode, 0, done.stderr)
        start = asked.index("[tools/compiler-tests.py]")
        self.assertEqual(asked[start:start + 3 + len(given)], ["[tools/compiler-tests.py]", "[--sable]", "[/work/target/stages/stage1/sable]", *(f"[{each}]" for each in given)])
        done, asked = self.linux_tests()
        start = asked.index("[tools/compiler-tests.py]")
        self.assertEqual(asked[start + 3:start + 5], ["[-I]", "[tools/library-tests.py]"])

    def test_the_container_has_what_cis_linux_job_tests_with(self):
        _, asked = self.linux_tests()
        installed = next(line for line in asked if line.startswith("apt-get install")).split()
        workflow = pathlib.Path(HERE).parent.joinpath(".github", "workflows", "ci.yml").read_text(encoding="utf-8")
        wanted, = re.findall(r"apt-get install -y -qq (clang.*\bgdb\b.*)", workflow)
        self.assertLessEqual({*wanted.split(), "git"}, set(installed))
        done, _ = self.linux_tests(apt='[ "$1" = update ] || exit 100')
        self.assertEqual(done.returncode, 1)
        self.assertIn("no package -qq\ntest.sh: \"apt-get install", done.stderr)

    # android/apk.sh (#6049, #6050).

    def app(self, source, log):
        """apk.sh with a stand-in of the SDK, whose device's log is `log`: what it did, and the manifest."""
        sdk, out = self.root / "sdk", self.root / "out"
        shutil.rmtree(out, ignore_errors=True)
        out.mkdir()
        (out / "debug.keystore").write_text("", encoding="utf-8")
        (out / "stage").mkdir()
        (self.root / "log").write_text(log, encoding="utf-8", newline="\n")
        host = self.run_shell("-c", "echo $(uname -s | tr A-Z a-z)-x86_64").stdout.strip()
        self.script(sdk / "ndk" / "1" / "toolchains" / "llvm" / "prebuilt" / host / "bin" / "clang", ":\n")
        for name in ("aapt2", "zipalign", "apksigner"):
            self.script(sdk / "build-tools" / "1" / name, ":\n")
        (sdk / "platforms" / "android-35").mkdir(parents=True, exist_ok=True)
        self.script(self.tools / "zip", ":\n")
        self.script(self.tools / "sleep", ":\n")
        self.script(self.root / "sable", ":\n")
        # The tag asked for is the last argument, `<tag>:I`.
        self.script(sdk / "platform-tools" / "adb", f"""
case "$*" in
    "logcat -d -s "*) tag=${{4%:I}}; grep " I $tag *: " '{(self.root / "log").as_posix()}' || true ;;
    "shell getprop ro.product.cpu.abi") echo x86_64 ;;
    "shell getprop ro.build.version.sdk") echo 35 ;;
esac
""")
        done = self.run_shell(pathlib.Path(HERE, "android", "apk.sh").as_posix(), source, out.as_posix(), ANDROID_HOME=sdk.as_posix(), ANDROID_NDK_HOME="", SABLE="./sable")
        manifest = (out / "AndroidManifest.xml")
        return done, manifest.read_text(encoding="utf-8") if manifest.exists() else ""

    def test_an_apps_status_is_not_what_it_prints(self):
        printed = "01-01 12:00:00.000  10  11 I sable   : exit status 3\n01-01 12:00:00.001  10  11 I sable   : the last line\n"
        done, manifest = self.app("hello.sb", printed + "01-01 12:00:00.002  10  12 I sable.exit: 7\n")
        self.assertEqual(done.returncode, 7, done.stderr)
        self.assertTrue(done.stdout.endswith("hello.apk\nexit status 3\nthe last line\n"), done.stdout)
        self.assertIn('package="dev.sable.hello"', manifest)
        done, _ = self.app("hello.sb", printed)
        self.assertEqual(done.returncode, 1)
        self.assertIn("dev.sable.hello did not finish", done.stderr)

    def test_an_apps_package_is_a_name_android_takes(self):
        for source, name in (("examples/01-hello.sb", "app_01_hello"), ("Hello.sb", "hello"), ("_x.sb", "app__x"), ("a.b.sb", "a_b")):
            done, manifest = self.app(source, "01-01 12:00:00.002  10  12 I sable.exit: 0\n")
            self.assertEqual(done.returncode, 0, done.stderr)
            self.assertIn(f'package="dev.sable.{name}"', manifest)
            self.assertRegex(name, r"^[a-z][a-z0-9_]*$")

    # release/install.sh (#6089, #6092, #6093).

    INSTALL = pathlib.Path(HERE, "release", "install.sh")

    def install(self, *arguments, text=None, **environment):
        self.script(self.tools / "uname", "case $1 in -s) echo Linux ;; *) echo x86_64 ;; esac\n")
        command = ["-s", "--", *arguments] if text is not None else [self.INSTALL.as_posix(), *arguments]
        return self.run_shell(*command, given=text, **{"SABLE_HOME": (self.root / "home").as_posix(), **environment})

    def archive(self, version):
        name = f"sable-{version}-linux-x64"
        with tarfile.open(self.root / f"{name}.tar.gz", "w:gz") as tar:
            content = f"#!/bin/sh\necho sable {version}\n".encode()
            entry = tarfile.TarInfo(f"{name}/sable")
            entry.size, entry.mode = len(content), 0o755
            tar.addfile(entry, io.BytesIO(content))
        return f"{name}.tar.gz"

    def test_a_directory_with_no_sable_is_replaced(self):
        toolchain = self.root / "home" / "toolchains" / "1.0.0"
        (toolchain / "cache").mkdir(parents=True)
        done = self.install("--archive", self.archive("1.0.0"), "--no-link")
        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertEqual([path.name for path in toolchain.iterdir()], ["sable"])
        self.assertEqual([path.name for path in toolchain.parent.iterdir()], ["1.0.0"])
        self.assertIn("already installed", self.install("--archive", self.archive("1.0.0"), "--no-link").stderr)
        done = self.install("--archive", self.archive(".."), "--no-link")
        self.assertEqual(done.returncode, 1)
        self.assertIn("'..' is no version", done.stderr)
        self.assertTrue((toolchain / "sable").exists())

    def test_a_version_is_named_with_a_v_or_without(self):
        self.script(self.tools / "curl", 'for last; do :; done; echo "asked $last" >&2; echo "404 $last"; exit 22\n')
        for arguments, environment in ((["--version", "v1.0.0"], {}), (["--version", "1.0.0"], {}), ([], {"SABLE_VERSION": "v1.0.0"}), ([], {"SABLE_VERSION": "1.0.0"})):
            done = self.install(*arguments, "--no-link", **environment)
            self.assertEqual(done.returncode, 1)
            self.assertIn("no sable-1.0.0-linux-x64.tar.gz in release v1.0.0 of Rikarin/Sable", done.stderr)

    def test_through_a_pipe_it_is_all_there_or_does_nothing(self):
        text = self.INSTALL.read_text(encoding="utf-8")
        help = self.install("--help")
        self.assertEqual((help.returncode, help.stderr), (0, ""))
        for name in ("SABLE_HOME", "SABLE_VERSION", "SABLE_REPOSITORY", "--archive"):
            self.assertRegex(help.stdout, rf"(?m)^    {name} ")
        self.assertEqual(self.install("--help", text=text).stdout, help.stdout)
        # Each line it may be cut after: nothing is run, or the shell says it is cut.
        archive = self.archive("1.0.0")
        lines = text.splitlines(keepends=True)
        self.assertEqual(lines[-1], 'main "$@"\n')
        for cut in (len(lines) - 1, len(lines) - 2, len(lines) - 40, len(lines) // 2):
            self.install("--archive", archive, "--no-link", text="".join(lines[:cut]))
            self.assertFalse((self.root / "home").exists(), cut)
        self.assertEqual(self.install("--archive", archive, "--no-link", text=text).returncode, 0)
        self.assertTrue((self.root / "home" / "toolchains" / "1.0.0" / "sable").exists())


@unittest.skipUnless(os.name == "nt" and os.environ.get("PROCESSOR_ARCHITECTURE") == "AMD64", "install.ps1 is for Windows on x64")
class TheWindowsInstallScript(unittest.TestCase):
    def test_a_directory_with_no_sable_is_replaced(self):
        with tempfile.TemporaryDirectory() as directory:
            root = pathlib.Path(directory)
            (root / "home" / "toolchains" / "3.0.0" / "cache").mkdir(parents=True)
            with tarfile.open(root / "sable-3.0.0-win-x64.tar.gz", "w:gz") as tar:
                entry = tarfile.TarInfo("sable-3.0.0-win-x64/sable.exe")
                entry.size = 1
                tar.addfile(entry, io.BytesIO(b"x"))
            done = subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(HERE, "release", "install.ps1"), "-Archive", str(root / "sable-3.0.0-win-x64.tar.gz"), "-NoLink"],
                                  env={**os.environ, "SABLE_HOME": str(root / "home")}, stdin=subprocess.DEVNULL, capture_output=True, timeout=300)
            self.assertEqual(done.returncode, 0, done.stderr)
            self.assertEqual([str(path.relative_to(root / "home")) for path in (root / "home").rglob("*") if path.is_file()], [os.path.join("toolchains", "3.0.0", "sable.exe")])


class TheIssuesACommitNames(unittest.TestCase):
    """#6091: what release/notes.py reads of a commit's message."""

    def test_each_is_read(self):
        issues_of = load("release/notes.py").issues_of
        for message, fixes, parts in (
            ("Fixes #1, #2 and #3", ["#1", "#2", "#3"], []), ("Fixes #1, #2, and #3", ["#1", "#2", "#3"], []), ("Fixes: #4", ["#4"], []),
            ("Part of: #5, and #6.\nFixes #7\nFixes #8", ["#7", "#8"], ["#5", "#6"]), ("Fixes the case of #9", [], []), ("Fixes #1 and the rest, #2", ["#1"], []),
        ):
            self.assertEqual(issues_of(message), (fixes, parts), message)


class TheTagsOfAReleasesImage(unittest.TestCase):
    """#6276: `latest` is the highest version released, whenever it was tagged."""

    def test_an_older_line_leaves_latest_as_it_is(self):
        tags = load("release/image_tags.py").tags
        released = ["v0.25.0", "v0.24.1", "v0.9.3", "v1.0.0-rc.1", "nightly"]
        for version, latest in (("0.24.1", False), ("0.25.0", True), ("0.25.1", True), ("0.100.0", True), ("0.9.3", False), ("1.0.0-rc.1", False), ("1.0.0", True)):
            self.assertEqual(tags("ghcr.io/o/sable", version, released), [f"ghcr.io/o/sable:{version}", *(["ghcr.io/o/sable:latest"] if latest else [])])
        self.assertEqual(tags("i", "0.1.0", []), ["i:0.1.0", "i:latest"])

    def test_the_image_waits_for_the_release(self):
        workflow = pathlib.Path(HERE).parent.joinpath(".github", "workflows", "release.yml").read_text(encoding="utf-8")
        job = re.search(r"(?ms)^  image:\n.*?(?=^  \S|\Z)", workflow)[0]
        needs = re.search(r"needs: \[(.*)\]", job)[1].split(", ")
        self.assertIn("publish", needs)
        self.assertNotIn(":latest\n", job)


class AGeneratedWorkspace(unittest.TestCase):
    """#6113, #6114: incremental/genworkspace.py."""

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = pathlib.Path(scratch.name)
        self.script = load("incremental/genworkspace.py")

    def files(self, name, *options):
        self.script.main([str(self.root / name), *options])
        return {path.relative_to(self.root / name).as_posix(): path.read_bytes() for path in (self.root / name).rglob("*") if path.is_file()}

    def refused(self, *arguments):
        said = io.StringIO()
        with contextlib.redirect_stderr(said), self.assertRaises(SystemExit) as end:
            self.script.main([str(argument) for argument in arguments])
        self.assertEqual(end.exception.code, 2)
        return said.getvalue()

    def test_the_same_options_give_the_same_workspace(self):
        (self.root / "b").mkdir()
        made = self.files("a", "--packages", "3", "--units", "2")
        self.assertEqual(made, self.files("b", "--packages", "3", "--units", "2"))
        self.assertIn("is not empty", self.refused(self.root / "a", "--packages", "3", "--units", "1"))
        self.assertEqual(made, {path.relative_to(self.root / "a").as_posix(): path.read_bytes() for path in (self.root / "a").rglob("*") if path.is_file()})

    def test_a_count_that_makes_no_sense_is_refused(self):
        for option, least in (("--packages", 1), ("--units", 1), ("--files", 1), ("--deps", 0)):
            for value in (str(least - 1), "x"):
                self.assertIn(f"is not a count of {least} or more", self.refused(self.root / "c", f"{option}={value}"))
        self.assertFalse((self.root / "c").exists())

    def test_no_dependencies_are_none(self):
        manifests = [text for name, text in self.files("d", "--packages", "3", "--units", "1", "--deps", "0").items() if re.fullmatch(r"pkg\d/package\.sb", name)]
        self.assertEqual(len(manifests), 3)
        for text in manifests:
            self.assertIn(b"dependencies: []", text)
        self.assertIn(b'"../pkg1"', self.files("e", "--packages", "3", "--units", "1", "--deps", "1")["pkg2/package.sb"])


class TheCheckOfAPort(unittest.TestCase):
    def test_its_escapes_are_undone_in_one_pass(self):
        # As support/dotnet/Program.cs writes it (#6053).
        for text in ("a\\nb", "a\nb\tc", "\\", "\\\\t\t", "C:\\new\\table\n"):
            written = text.replace("\\", "\\\\").replace("\n", "\\n").replace("\t", "\\t")
            self.assertEqual(compare.unescaped(written), text)


@unittest.skipUnless(os.name == "posix" and shutil.which(os.environ.get("CC", "cc")), "no C compiler, or no posix_spawn")
class TheTimeAProgramTakesToStart(unittest.TestCase):
    """#6095: startup/spawn.c timed a program that fails."""

    def test_one_that_fails_is_not_timed(self):
        with tempfile.TemporaryDirectory() as directory:
            spawn = os.path.join(directory, "spawn")
            subprocess.run([os.environ.get("CC", "cc"), "-Wall", "-Wextra", "-Werror", os.path.join(HERE, "startup", "spawn.c"), "-o", spawn], check=True)
            for name, text in (("three", "exit 3"), ("killed", "kill -9 $$")):
                with open(os.path.join(directory, name), "w", encoding="utf-8") as file:
                    file.write(f"#!/bin/sh\n{text}\n")
                os.chmod(file.name, 0o755)
            for program, why in (("three", "exited with 3 in run 1"), ("killed", "was ended by signal 9"), ("none", "No such file")):
                done = subprocess.run([spawn, os.path.join(directory, program)], capture_output=True, encoding="utf-8", timeout=120)
                self.assertEqual((done.returncode, done.stdout), (1, ""))
                self.assertIn(why, done.stderr)
            done = subprocess.run([spawn, shutil.which("true")], capture_output=True, encoding="utf-8", timeout=120)
            self.assertEqual(done.returncode, 0, done.stderr)
            self.assertIn("median", done.stdout)


if __name__ == "__main__":
    unittest.main()
