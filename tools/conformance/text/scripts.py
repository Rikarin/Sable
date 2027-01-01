#!/usr/bin/env python3
"""Sable.Text's Script and Script_Extensions against the Unicode Character
Database's files.

    python3 -I tools/conformance/text/scripts.py <data>

<data> holds Scripts.txt, ScriptExtensions.txt and PropertyValueAliases.txt
of Unicode 16.0.0, from https://www.unicode.org/Public/16.0.0/ucd/. Every
code point but the surrogates must have the Script the first gives it
(Unknown where it gives none) and the Script_Extensions the second gives it
(its Script alone where it gives none), the Script first where it is one of
them. scripts.sb answers, built from this repository's library."""

import pathlib
import subprocess
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, build, parser


def data_lines(path):
    for line in path.read_text(encoding="utf-8").split("\n"):
        line = line.split("#", 1)[0].strip()
        if line:
            yield [field.strip() for field in line.split(";")]


def code_range(field):
    low, _, high = field.partition("..")
    return int(low, 16), int(high or low, 16)


def expected(data):
    """Every code point's (Script, Script_Extensions), as ISO 15924 codes."""
    codes = {}
    for fields in data_lines(data / "PropertyValueAliases.txt"):
        if fields[0] == "sc":
            codes[fields[2]] = fields[1]
    script = ["Zzzz"] * 0x110000
    for fields in data_lines(data / "Scripts.txt"):
        low, high = code_range(fields[0])
        script[low:high + 1] = [codes[fields[1]]] * (high - low + 1)
    extensions = [None] * 0x110000
    for fields in data_lines(data / "ScriptExtensions.txt"):
        low, high = code_range(fields[0])
        for c in range(low, high + 1):
            members = fields[1].split()
            own = [script[c]] if script[c] in members else []
            extensions[c] = own + [m for m in members if m != script[c]]
    return [(script[c], extensions[c] or [script[c]]) for c in range(0x110000)]


def main():
    arguments = parser(__doc__)
    arguments.add_argument("data", type=pathlib.Path, help="where the database's files are")
    wanted = expected(arguments.parse_args().data)
    program = build(pathlib.Path(__file__).with_name("scripts.sb"))
    lines = subprocess.run([str(program)], stdout=subprocess.PIPE, check=True).stdout.decode().split("\n")[:-1]
    starts = []
    for line in lines:
        first, script, extensions = line.split(";")
        starts.append((int(first), script, extensions.split()))
    tally = Tally()
    for k, (first, script, extensions) in enumerate(starts):
        end = starts[k + 1][0] if k + 1 < len(starts) else 0x110000
        for c in range(first, end):
            if 0xD800 <= c < 0xE000:
                continue
            want_script, want_extensions = wanted[c]
            tally.check("Script", script == want_script, f"U+{c:04X}: {script} for {want_script}")
            tally.check("Script_Extensions", extensions == want_extensions,
                        f"U+{c:04X}: {' '.join(extensions)} for {' '.join(want_extensions)}")
    tally.finish()


if __name__ == "__main__":
    main()
