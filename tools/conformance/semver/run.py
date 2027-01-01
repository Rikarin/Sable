#!/usr/bin/env python3
"""Version and VersionRequirement.parse(npm:) against node-semver's own test
fixtures.

    python3 -I tools/conformance/semver/run.py fetch <data>
    python3 -I tools/conformance/semver/run.py run <data>

fetch downloads into <data> (a new, empty directory) the files FILES of
node-semver's test/fixtures/ at COMMIT, each held to its SHA-256. They are JavaScript: run reads
the array of literal tuples in each as data with the parser below (strings,
'a'.repeat(n) and '+' of strings, numbers, booleans, null, NaN, arrays,
objects, regular expressions as objects, comments), never runs them, and
asks answer.sb about every case it can:

- valid-versions, invalid-versions: whether Version.parse reads the text,
  and the numbers and identifiers it reads;
- comparisons, equality: Version's order of the two, both ways;
- range-include, range-exclude: whether VersionRequirement.parse(npm:)
  matches the version (a range or version node-semver cannot read
  excludes);
- range-parse (its `ranges`, those without options): that the range and
  node-semver's canonical form of it match alike each of the versions
  about those they name (probes), or, where the canonical form is null,
  that parse(npm:) refuses the range;
- range-intersection, comparator-intersection: whether the two
  requirements' intersection isEmpty.

The leading 'v' and the white space around a version that node-semver's
SemVer takes off are taken off before Version.parse is asked. Sable has no
`loose` mode and no `includePrerelease`: a case with either is skipped and
counted, but a loose one whose versions are all strict (STRICT) is asked,
loose changing nothing of them. A tuple written as code is skipped, and so
are the ranges of DIFFERS, which parse(npm:) reads otherwise on purpose.
"""

import pathlib
import re
import subprocess
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402

# The commit of node-semver's v7.8.6.
COMMIT = "b37b033b585ad5e575afeccadb426ea41bc6cea4"
SOURCE = f"https://raw.githubusercontent.com/npm/node-semver/{COMMIT}/test/fixtures/"
FILES = {
    "valid-versions.js": "958aa77d9e3e95ed945230d404916fabec453c584fd037175b9b27f43a05f2aa",
    "invalid-versions.js": "e2286a9de1554e3373d2589a930c68d826ba20bbf13a43f5ffa7089fa97e798e",
    "comparisons.js": "bd632ee8a596cd04fae4752a290322a5e27e0c143356001bde4bc9e66b717509",
    "equality.js": "ffc7ef18180a0f89ace2df1c89893774b22620743271be7fafd72e0ecdb8dac4",
    "range-include.js": "7dfe7676a3d2f4f2ee79ef5063f8bfa2c6b2eacff1a6c1184c2cca9b2c380537",
    "range-exclude.js": "c1bc56bd6de0f9d086ce7e93b5b59f2964338a05f28828e9835629b21477fcd2",
    "range-parse.js": "2035bb7735f61c42c5ba23156930d238908606638b9e3852df6218b34d193d96",
    "range-intersection.js": "5ef5471db2ced9ec09856e30cb234d9724a83f9fe27a124a137e4af3ea98b08f",
    "comparator-intersection.js": "d110d0166026538ce995752c4ab8cc30bb57a007bd5c52cd3fd60485627dae07",
}


class RegExp:
    """A regular expression literal of a fixture: an object, never a string."""

    def __init__(self, text):
        self.text = text


class Literal:
    """A reader of the JavaScript literals the fixtures are made of."""

    def __init__(self, text):
        self.text = text
        self.at = 0

    def fail(self, what):
        line = self.text.count("\n", 0, self.at) + 1
        raise ValueError(f"line {line}: {what} at {self.text[self.at:self.at + 40]!r}")

    def space(self):
        while self.at < len(self.text):
            c = self.text[self.at]
            if c in " \t\r\n":
                self.at += 1
            elif self.text.startswith("//", self.at):
                end = self.text.find("\n", self.at)
                self.at = len(self.text) if end < 0 else end
            elif self.text.startswith("/*", self.at):
                end = self.text.find("*/", self.at + 2)
                if end < 0:
                    self.fail("an unclosed comment")
                self.at = end + 2
            else:
                return

    def expect(self, word):
        self.space()
        if not self.text.startswith(word, self.at):
            self.fail(f"not {word!r}")
        self.at += len(word)

    def string(self):
        quote = self.text[self.at]
        self.at += 1
        out = []
        while True:
            if self.at >= len(self.text):
                self.fail("an unclosed string")
            c = self.text[self.at]
            self.at += 1
            if c == quote:
                return "".join(out)
            if c == "\n":
                self.fail("a line feed in a string")
            if c != "\\":
                out.append(c)
                continue
            e = self.text[self.at]
            self.at += 1
            simple = {"n": "\n", "t": "\t", "r": "\r", "b": "\b", "f": "\f", "v": "\v", "0": "\0"}
            if e in simple:
                out.append(simple[e])
            elif e == "u" and self.text[self.at] == "{":
                end = self.text.index("}", self.at)
                out.append(chr(int(self.text[self.at + 1:end], 16)))
                self.at = end + 1
            elif e == "u":
                out.append(chr(int(self.text[self.at:self.at + 4], 16)))
                self.at += 4
            elif e == "x":
                out.append(chr(int(self.text[self.at:self.at + 2], 16)))
                self.at += 2
            elif e == "\n":
                pass
            else:
                out.append(e)

    def text_expression(self):
        """A string, or strings joined by '+', each maybe repeated a number
        of times by '.repeat(n)': the one expression the fixtures write
        long text with, worked out here, not run."""
        done = ""
        term = self.string()
        while True:
            self.space()
            if self.text.startswith(".repeat(", self.at):
                self.at += len(".repeat(")
                self.space()
                count = self.word()
                if not count.isdigit():
                    self.fail("a repeat of no number")
                self.expect(")")
                term *= int(count)
            elif self.text.startswith("+", self.at):
                self.at += 1
                self.space()
                if self.at >= len(self.text) or self.text[self.at] not in "'\"":
                    self.fail("a '+' of no string")
                done += term
                term = self.string()
            else:
                return done + term

    def word(self):
        start = self.at
        while self.at < len(self.text) and (self.text[self.at].isalnum() or self.text[self.at] in "_$.+-"):
            self.at += 1
        return self.text[start:self.at]

    def value(self):
        self.space()
        if self.at >= len(self.text):
            self.fail("the end")
        c = self.text[self.at]
        if c in "'\"":
            return self.text_expression()
        if c == "`":
            # A template without substitutions is a string; one with them is code.
            end = self.text.index("`", self.at + 1)
            body = self.text[self.at + 1:end]
            if "${" in body or "\\" in body:
                self.fail("a template with substitutions")
            self.at = end + 1
            return body
        if c == "[":
            self.at += 1
            items = []
            while True:
                self.space()
                if self.text[self.at] == "]":
                    self.at += 1
                    return items
                items.append(self.value())
                self.space()
                if self.text[self.at] == ",":
                    self.at += 1
                elif self.text[self.at] != "]":
                    self.fail("not ',' or ']'")
        if c == "{":
            self.at += 1
            items = {}
            while True:
                self.space()
                if self.text[self.at] == "}":
                    self.at += 1
                    return items
                key = self.string() if self.text[self.at] in "'\"" else self.word()
                if not key:
                    self.fail("no key")
                self.space()
                if self.text[self.at] == ":":
                    self.at += 1
                    items[key] = self.value()
                else:
                    self.fail("a shorthand property")
                self.space()
                if self.text[self.at] == ",":
                    self.at += 1
                elif self.text[self.at] != "}":
                    self.fail("not ',' or '}'")
        if c == "/":
            # A regular expression literal: kept as its text, an object.
            end = self.at + 1
            while self.text[end] != "/":
                if self.text[end] in "\\\n":
                    self.fail("a regular expression with an escape")
                end += 1
            body = self.text[self.at + 1:end]
            self.at = end + 1
            self.word()
            return RegExp(body)
        word = self.word()
        if word == "NaN":
            return float("nan")
        if word in ("true", "false"):
            return word == "true"
        if word in ("null", "undefined"):
            return None
        try:
            return int(word, 0)
        except ValueError:
            pass
        try:
            return float(word)
        except ValueError:
            self.at -= len(word)
            self.fail("not a literal")




class Code:
    """A fixture's element written as code (a call, a template with
    substitutions, a function): not data, so its case is skipped."""


def skip_element(reader):
    """Past the element at the reader's place, to the ',' or ']' that ends it."""
    depth = 0
    text = reader.text
    while reader.at < len(text):
        c = text[reader.at]
        if c in "'\"`":
            end = reader.at + 1
            while text[end] != c:
                end += 2 if text[end] == "\\" else 1
            reader.at = end + 1
            continue
        if c in "([{":
            depth += 1
        elif c in ")]}":
            if depth == 0:
                return
            depth -= 1
        elif c == "," and depth == 0:
            return
        reader.at += 1
    reader.fail("the end in an element")


def read_fixture(path, anchor="module.exports ="):
    """The array of tuples after the anchor in a fixture file (`module.exports
    = [...]`, or range-parse.js's `const ranges = [...]`); nothing else of the
    file is read. An element of a tuple written as code (a call, an
    expression, a template with substitutions) is Code."""
    reader = Literal(path.read_text(encoding="utf-8"))
    reader.at = reader.text.index(anchor) + len(anchor)
    reader.expect("[")
    cases = []
    while True:
        reader.space()
        if reader.text[reader.at] == "]":
            return cases
        reader.expect("[")
        tuple_ = []
        while True:
            reader.space()
            if reader.text[reader.at] == "]":
                reader.at += 1
                break
            start = reader.at
            try:
                element = reader.value()
                reader.space()
                if reader.text[reader.at] not in ",]":
                    reader.fail("more after a literal")
            except (ValueError, IndexError):
                reader.at = start
                skip_element(reader)
                element = Code()
            tuple_.append(element)
            reader.space()
            if reader.text[reader.at] == ",":
                reader.at += 1
        cases.append(tuple_)
        reader.space()
        if reader.text[reader.at] == ",":
            reader.at += 1


def truthy(value):
    return not (value is None or value is False or value == 0 or value == "" or (isinstance(value, float) and value != value))


def options(case, at):
    """node-semver's parseOptions of the case's element 'at': (loose,
    includePrerelease). Not an object and truthy is loose."""
    value = case[at] if len(case) > at else None
    if isinstance(value, Code):
        return None
    if isinstance(value, dict):
        return truthy(value.get("loose")), truthy(value.get("includePrerelease"))
    if isinstance(value, RegExp) or not truthy(value):
        return False, False
    return True, False


def plain(text):
    """The version as node-semver's SemVer reads it strictly: white space
    around it and a leading 'v' are not SemVer's, and are taken off."""
    text = text.strip()
    return text[1:] if text.startswith("v") else text


def fetch(data):
    import fetching

    for file, digest in FILES.items():
        fetching.fetch(SOURCE + file, digest, data / file)
        print(f"fetched {SOURCE + file}")


def escape(field):
    return field.replace("\\", "\\\\").replace("\t", "\\t").replace("\n", "\\n").replace("\r", "\\r")


# node-semver's strict version, as its README and internal/re.js define it
# (FULL): a leading 'v', and white space around, are taken off by its SemVer.
NUMBER = r"(?:0|[1-9]\d*)"
IDENTIFIER = r"(?:0|[1-9]\d*|\d*[A-Za-z-][0-9A-Za-z-]*)"
STRICT = re.compile(rf"v?{NUMBER}\.{NUMBER}\.{NUMBER}(?:-{IDENTIFIER}(?:\.{IDENTIFIER})*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?")

# Ranges of range-parse.js that VersionRequirement.parse(npm:) reads
# otherwise on purpose, each with why: what node-semver's regular
# expressions let through and its README's grammar does not have.
DIFFERS = {
    "~ +build 1": "build metadata alone, before the version, is no partial",
    "~> +build 1": "build metadata alone, before the version, is no partial",
    "^ +build 1": "build metadata alone, before the version, is no partial",
    ">= 1 +build < 2": "build metadata alone, apart from its version, is no partial",
    "vvv1": "the grammar has no 'v'; parse(npm:) takes one, as node-semver's SemVer does",
    ">= vvv1": "the grammar has no 'v'; parse(npm:) takes one, as node-semver's SemVer does",
}


def strict(text):
    return isinstance(text, str) and STRICT.fullmatch(text.strip()) is not None


def run(data):
    from common import Tally, ask, build

    tally = Tally()
    cases = []  # (part, description, [(request fields, check of the answer)])

    def wanted(part, case, at, versions=()):
        """Whether to ask the case: options Sable has no equivalent of are
        skipped, but loose is no matter when every version is strict."""
        found = options(case, at)
        if found is None:
            tally.skip(part, "options written as code")
            return False
        loose, include = found
        if include:
            tally.skip(part, "includePrerelease")
            return False
        if loose and not (versions and all(strict(v) for v in versions)):
            tally.skip(part, "loose")
            return False
        return True

    def is_text(part, *values):
        if any(isinstance(v, Code) for v in values):
            tally.skip(part, "written as code")
            return False
        if not all(isinstance(v, str) for v in values):
            tally.skip(part, "not a string")
            return False
        return True

    for case in read_fixture(data / "valid-versions.js"):
        text, major, minor, patch, pre, build_ = case[:6]
        if not is_text("valid-versions", text) or not wanted("valid-versions", case, 6, [text]):
            continue
        want = f"ok {major} {minor} {patch} {'.'.join(map(str, pre)) or '-'} {'.'.join(map(str, build_)) or '-'}"
        cases.append(("valid-versions", f"{text!r} is {want!r}", [(["version", plain(text)], lambda a, w=want: a == w)]))

    for case in read_fixture(data / "invalid-versions.js"):
        if not is_text("invalid-versions", case[0]) or not wanted("invalid-versions", case, 2):
            continue
        cases.append(("invalid-versions", f"{case[0]!r} ({case[1]}) is no version", [(["version", plain(case[0])], lambda a: a == "error")]))

    for name, want in (("comparisons", ("1", "-1")), ("equality", ("0", "0"))):
        for case in read_fixture(data / f"{name}.js"):
            if not is_text(name, case[0], case[1]) or not wanted(name, case, 2, case[:2]):
                continue
            a, b = plain(case[0]), plain(case[1])
            cases.append((name, f"{a} {'>' if name == 'comparisons' else '=='} {b}", [
                (["compare", a, b], lambda x, w=want[0]: x == w),
                (["compare", b, a], lambda x, w=want[1]: x == w),
            ]))

    for name, included in (("range-include", True), ("range-exclude", False)):
        for case in read_fixture(data / f"{name}.js"):
            if not is_text(name, case[0]) or not wanted(name, case, 2):
                continue
            if not isinstance(case[1], str):
                tally.skip(name, "not a string")
                continue
            version = plain(case[1])
            if included:
                check = lambda x: x == "true"
            else:
                # node-semver's satisfies() is false for a range or a version it cannot read.
                check = lambda x: x in ("false", "badrange", "badversion")
            cases.append((name, f"{case[0]!r} {'includes' if included else 'excludes'} {version!r}", [(["range", case[0], version], check)]))

    # range-parse: the range and node-semver's canonical form of it must
    # match the same of the probes; a canonical null is a range to refuse.
    # Its cases are those without options (the file asks each in four).
    for case in read_fixture(data / "range-parse.js", "const ranges ="):
        if not is_text("range-parse", case[0]):
            continue
        if isinstance(case[1], Code):
            tally.skip("range-parse", "written as code")
            continue
        if case[0] in DIFFERS:
            tally.skip("range-parse", "read otherwise on purpose")
            continue
        if case[1] is None:
            cases.append(("range-parse", f"{case[0]!r} is no range", [(["range", case[0], "0.0.0"], lambda x: x == "badrange")]))
            continue
        asked = [(["same", case[0], case[1], probe], lambda x: x == "same") for probe in probes(case[0] + " " + case[1])]
        cases.append(("range-parse", f"{case[0]!r} is {case[1]!r}", asked))

    for name in ("range-intersection", "comparator-intersection"):
        for case in read_fixture(data / f"{name}.js"):
            if not is_text(name, case[0], case[1]):
                continue
            if len(case) > 3 and truthy(case[3]):
                tally.skip(name, "includePrerelease")
                continue
            want = "true" if case[2] else "false"
            verb = "intersect" if case[2] else "do not intersect"
            cases.append((name, f"{case[0]!r} and {case[1]!r} {verb}", [(["intersects", case[0], case[1]], lambda x, w=want: x == w)]))

    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    lines = ["\t".join(escape(field) for field in fields) for _, _, asked in cases for fields, _ in asked]
    answers = iter(ask(program, lines))
    for part, describe, asked in cases:
        wrong = []
        for fields, check in asked:
            answer = next(answers)
            if not check(answer):
                wrong.append(f"{fields[-1]!r}: {answer!r}" if fields[0] == "same" else repr(answer))
        tally.check(part, not wrong, f"{describe}, answered {', '.join(wrong[:3])}")
    tally.finish()


def probes(text):
    """Versions about those the text names, where a range and its canonical
    form would differ if they differed: each, its first pre-release, the
    next and previous of each number, 0.0.0 and its first pre-release."""
    found = {(0, 0, 0)}
    named = set()
    for numbers, pre in re.findall(r"(\d+(?:\.\d+){0,2})(-[0-9A-Za-z.-]+)?", text):
        parts = [int(n) for n in numbers.split(".")] + [0, 0]
        major, minor, patch = parts[:3]
        if max(major, minor, patch) > 10**15:
            continue
        for v in ((major, minor, patch), (major, minor, patch + 1), (major, minor + 1, 0), (major + 1, 0, 0),
                  (major, minor, patch - 1), (major, minor - 1, 0), (major - 1, 0, 0)):
            if min(v) >= 0:
                found.add(v)
        if pre:
            named.add(f"{major}.{minor}.{patch}{pre}")
    result = set(named)
    for major, minor, patch in found:
        result.add(f"{major}.{minor}.{patch}")
        result.add(f"{major}.{minor}.{patch}-0")
        result.add(f"{major}.{minor}.{patch}-zzz")
    return sorted(result)


def main():
    parser = common.parser(__doc__)
    parser.add_argument("command", choices=["fetch", "run"])
    parser.add_argument("data", type=pathlib.Path)
    options = parser.parse_args()
    {"fetch": fetch, "run": run}[options.command](options.data)


if __name__ == "__main__":
    main()
