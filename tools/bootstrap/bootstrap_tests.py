#!/usr/bin/env python3
"""Tests of bootstrap.py: its comparison of two programs, which differences
in the branch islands of Apple's linker are none (islands_alone, #1133); and
fetch-llvm's pin, names, destination and unpacking (#926), two fetches at once
(#6038) and a download cut short (#6037), from loopback alone.

    python -I tools/bootstrap/bootstrap_tests.py
"""

import contextlib
import hashlib
import http.server
import importlib.util
import io
import os
import struct
import tarfile
import tempfile
import threading
import unittest
from unittest import mock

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


def tarball(path, entries):
    """A .tar.xz of entries (name, bytes for a file, None for a directory, or
    ('link', target) for a symbolic link)."""
    with tarfile.open(path, "w:xz") as tar:
        for name, content in entries:
            member = tarfile.TarInfo(name)
            if content is None:
                member.type = tarfile.DIRTYPE
                tar.addfile(member)
            elif isinstance(content, tuple):
                member.type, member.linkname = tarfile.SYMTYPE, content[1]
                tar.addfile(member)
            else:
                member.size = len(content)
                tar.addfile(member, io.BytesIO(content))


class FetchLlvm(unittest.TestCase):
    def test_the_pin_names_an_archive_for_each_platform(self):
        version, sums = bootstrap.read_pin(bootstrap.LLVM_PIN)
        self.assertRegex(version, r"^\d+\.\d+\.\d+-\d+$")
        names = {bootstrap.llvm_archive(version, rid) for rid in ("linux-arm64", "linux-x64", "osx-arm64", "win-x64")}
        self.assertEqual(set(sums), names)
        for checksum in sums.values():
            self.assertRegex(checksum, r"^[0-9a-f]{64}$")

    def test_the_archive_is_named_for_llvm_s_own_version(self):
        self.assertEqual(bootstrap.llvm_version("23.1.5-1"), "23.1.5")
        self.assertEqual(bootstrap.llvm_version("23.1.5"), "23.1.5")
        self.assertEqual(bootstrap.llvm_archive("23.1.5-12", "win-x64"), "sable-llvm-23.1.5-win-x64.tar.xz")

    def test_the_library_is_named_for_the_system(self):
        self.assertEqual(bootstrap.llvm_library("Windows"), "sable-llvm.dll")
        self.assertEqual(bootstrap.llvm_library("Darwin"), "sable-llvm.dylib")
        self.assertEqual(bootstrap.llvm_library("Linux"), "sable-llvm.so")

    def test_the_default_destination_is_under_sable_home(self):
        with mock.patch.dict(os.environ, {"SABLE_HOME": os.path.join("somewhere", "home")}):
            self.assertEqual(bootstrap.llvm_default_into("23.1.5-1"), os.path.join("somewhere", "home", "llvm", "23.1.5-1"))
        with mock.patch.dict(os.environ):
            os.environ.pop("SABLE_HOME", None)
            self.assertEqual(bootstrap.llvm_default_into("23.1.5-1"),
                             os.path.join(os.path.expanduser("~"), ".sable", "llvm", "23.1.5-1"))

    def test_an_archive_unpacks_into_its_directory(self):
        with tempfile.TemporaryDirectory() as directory:
            archive = os.path.join(directory, "a.tar.xz")
            tarball(archive, [("a", None), ("a/lib", b"library"), ("a/licenses/LLVM.txt", b"license")])
            bootstrap.unpack(archive, os.path.join(directory, "out"))
            with open(os.path.join(directory, "out", "a", "licenses", "LLVM.txt"), "rb") as file:
                self.assertEqual(file.read(), b"license")

    def test_an_archive_reaching_out_of_its_directory_is_not_unpacked(self):
        for entries in ([("../escaped", b"x")], [("a/../../escaped", b"x")], [("/escaped", b"x")],
                        [("a/link", ("link", "../../escaped"))]):
            with self.subTest(entries=entries), tempfile.TemporaryDirectory() as directory:
                archive = os.path.join(directory, "a.tar.xz")
                tarball(archive, entries)
                with mock.patch.object(bootstrap, "say"), self.assertRaises(SystemExit), \
                        mock.patch("sys.stderr", io.StringIO()):
                    bootstrap.unpack(archive, os.path.join(directory, "out", "in"))
                self.assertFalse(os.path.exists(os.path.join(directory, "escaped")))
                self.assertFalse(os.path.exists(os.path.join(directory, "out", "escaped")))

    def test_installing_replaces_only_what_the_archive_holds(self):
        library = bootstrap.llvm_library()
        with tempfile.TemporaryDirectory() as directory:
            unpacked, into = os.path.join(directory, "unpacked"), os.path.join(directory, "into")
            os.makedirs(os.path.join(unpacked, "licenses"))
            os.makedirs(os.path.join(into, "licenses"))
            for path, content in ((os.path.join(unpacked, library), "new"), (os.path.join(unpacked, "licenses", "LLVM.txt"), "license"),
                                  (os.path.join(into, library), "old"), (os.path.join(into, "licenses", "old.txt"), "old"),
                                  (os.path.join(into, "sable"), "compiler"), (os.path.join(into, ".checked"), "old sum")):
                with open(path, "w", encoding="utf-8") as file:
                    file.write(content)
            bootstrap.install_llvm(unpacked, into, "a.tar.xz")
            self.assertEqual(sorted(os.listdir(into)), sorted([library, "licenses", "sable"]))
            self.assertEqual(os.listdir(os.path.join(into, "licenses")), ["LLVM.txt"])
            with open(os.path.join(into, library), encoding="utf-8") as file:
                self.assertEqual(file.read(), "new")

    def test_a_library_already_there_and_checked_is_not_downloaded_again(self):
        version, sums = bootstrap.read_pin(bootstrap.LLVM_PIN)
        archive = bootstrap.llvm_archive(version, "linux-x64")
        with tempfile.TemporaryDirectory() as directory, \
                mock.patch.object(bootstrap, "rid", lambda what="sable": "linux-x64"), \
                mock.patch.object(bootstrap, "download", side_effect=AssertionError("downloaded")), \
                mock.patch.object(bootstrap, "say"):
            with open(os.path.join(directory, bootstrap.llvm_library()), "wb") as file:
                file.write(b"library")
            with open(os.path.join(directory, ".checked"), "w", encoding="utf-8") as file:
                file.write(sums[archive] + "\n")
            self.assertEqual(bootstrap.fetch_llvm(directory), os.path.join(directory, bootstrap.llvm_library()))
            # Checked for another archive: downloaded again.
            with open(os.path.join(directory, ".checked"), "w", encoding="utf-8") as file:
                file.write("0" * 64 + "\n")
            with self.assertRaisesRegex(AssertionError, "downloaded"):
                bootstrap.fetch_llvm(directory)


class TwoFetchesAtOnce(unittest.TestCase):
    """#6038: the slower of two fetches replaced what the other had put there,
    with a compiler running from it."""

    def twice(self, fetch, name, entries):
        """Fetches where another fetch finishes while this one downloads."""
        with tempfile.TemporaryDirectory() as directory:
            pin = os.path.join(directory, "release.txt")
            with open(pin, "w", encoding="utf-8") as file:
                file.write(f"version 1\nsha256 {'a' * 64} {name}\n")
            into, asked = os.path.join(directory, "into"), []

            def downloads(base, archive, temporary, expected, pinned_in):
                asked.append(archive)
                content = b"first"
                if len(asked) == 1:
                    there.append(fetch(into, pin))
                    # As a running compiler has it.
                    opened.enter_context(open(there[0], "rb"))
                    content = b"late"
                tarball(os.path.join(temporary, archive), [(path, content if data is ... else data) for path, data in entries])

            there = []
            with contextlib.ExitStack() as opened, mock.patch.object(bootstrap, "rid", lambda what="sable": "linux-x64"), \
                    mock.patch.object(bootstrap, "check_downloads", downloads), mock.patch.object(bootstrap, "say"):
                self.assertEqual(fetch(into, pin), there[0])
                with open(there[0], "rb") as file:
                    self.assertEqual(file.read(), b"first")
            with open(os.path.join(os.path.dirname(there[0]), ".checked"), encoding="utf-8") as file:
                self.assertEqual(file.read(), "a" * 64 + "\n")
            # And is there for the next, which downloads nothing.
            with mock.patch.object(bootstrap, "rid", lambda what="sable": "linux-x64"), mock.patch.object(bootstrap, "say"), \
                    mock.patch.object(bootstrap, "check_downloads", side_effect=AssertionError("downloaded")):
                fetch(into, pin)

    def test_the_library_of_the_first_stays(self):
        self.twice(bootstrap.fetch_llvm, "sable-llvm-1-linux-x64.tar.xz",
                   [(f"sable-llvm-1-linux-x64/{bootstrap.llvm_library()}", ...), ("sable-llvm-1-linux-x64/licenses/LLVM.txt", b"license")])

    def test_the_compiler_of_the_first_stays(self):
        self.twice(bootstrap.fetch, "sable-1-linux-x64.tar.gz", [(f"sable-1-linux-x64/sable{bootstrap.EXE}", ...)])

    def test_a_library_that_cannot_be_replaced_stays_as_it_was(self):
        library, replace = bootstrap.llvm_library(), os.replace

        def refused(source, target):
            if os.path.basename(target) == library:
                raise PermissionError("in use")
            replace(source, target)

        with tempfile.TemporaryDirectory() as directory:
            unpacked, into = os.path.join(directory, "unpacked"), os.path.join(directory, "into")
            for path, content in ((os.path.join(unpacked, library), "new"), (os.path.join(into, library), "old"), (os.path.join(into, ".checked"), "old sum\n")):
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "w", encoding="utf-8", newline="\n") as file:
                    file.write(content)
            with mock.patch.object(os, "replace", refused), self.assertRaises(PermissionError):
                bootstrap.install_llvm(unpacked, into, "a.tar.xz")
            self.assertEqual(sorted(os.listdir(into)), sorted([library, ".checked"]))
            for name, content in ((library, "old"), (".checked", "old sum\n")):
                with open(os.path.join(into, name), encoding="utf-8") as file:
                    self.assertEqual(file.read(), content)


class ADownloadCutShort(unittest.TestCase):
    """#6037: what came of a download that ended early was taken for the whole."""

    WHOLE = bytes(range(256)) * 400

    @contextlib.contextmanager
    def server(self, answers):
        """A server of the answers, one a request, the last again and again:
        each how it is sent ("length" or "chunked") and how much of it."""
        asked = []
        whole = self.WHOLE

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def do_GET(self):
                how, count = answers[min(len(asked), len(answers) - 1)]
                asked.append(self.path)
                self.send_response(200)
                if how == "chunked":
                    self.send_header("Transfer-Encoding", "chunked")
                    self.end_headers()
                    self.wfile.write(b"%x\r\n" % len(whole) + whole[:count] + (b"\r\n0\r\n\r\n" if count == len(whole) else b""))
                else:
                    self.send_header("Content-Length", str(len(whole)))
                    self.end_headers()
                    self.wfile.write(whole[:count])
                self.close_connection = True

            def log_message(self, *_):
                pass

        with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
            thread = threading.Thread(target=server.serve_forever)
            thread.start()
            try:
                yield f"http://127.0.0.1:{server.server_address[1]}/file", asked
            finally:
                server.shutdown()
                thread.join()

    def test_it_is_tried_again(self):
        for how in ("length", "chunked"):
            with self.subTest(how), tempfile.TemporaryDirectory() as directory, mock.patch.object(bootstrap.time, "sleep"), \
                    self.server([(how, 1000), (how, len(self.WHOLE))]) as (url, asked):
                path = os.path.join(directory, "file")
                bootstrap.download(url, path)
                self.assertEqual(len(asked), 2)
                with open(path, "rb") as file:
                    self.assertEqual(file.read(), self.WHOLE)

    def test_one_always_cut_fails(self):
        for how in ("length", "chunked"):
            said = io.StringIO()
            with self.subTest(how), tempfile.TemporaryDirectory() as directory, mock.patch.object(bootstrap.time, "sleep"), \
                    self.server([(how, 1000)]) as (url, asked), mock.patch("sys.stderr", said), self.assertRaises(SystemExit):
                bootstrap.download(url, os.path.join(directory, "file"))
            self.assertEqual(len(asked), 3)
            self.assertIn("could not download", said.getvalue())

    def test_an_archive_that_is_not_listed_is_said_to_be(self):
        def download(url, path):
            with open(path, "wb") as file:
                file.write(b"x")

        said = io.StringIO()
        with tempfile.TemporaryDirectory() as directory, mock.patch.object(bootstrap, "download", download), mock.patch("sys.stderr", said), self.assertRaises(SystemExit):
            bootstrap.check_downloads("http://127.0.0.1", "a.tar.gz", directory, hashlib.sha256(b"x").hexdigest(), "release.txt")
        self.assertIn("SHA256SUMS does not list a.tar.gz", said.getvalue())


if __name__ == "__main__":
    unittest.main()
