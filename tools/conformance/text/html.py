#!/usr/bin/env python3
"""Sable.Text's Html.unescape against the WHATWG HTML standard's named
character references, every one of them.

    python3 -I tools/conformance/text/html.py fetch <data>
    python3 -I tools/conformance/text/html.py run <data>

fetch downloads entities.json from https://html.spec.whatwg.org/ into <data>
(a new, empty directory), held to its SHA-256, as the standard has it at no
other address: data, read and never run, and not committed.
run builds html.sb, asks it to read each reference, and checks what it
reads as the standard's tokenizer reads it:

- named: a reference with its ';', alone and followed by 'x', is its code
  points (and the 'x'), in text and in an attribute's value;
- legacy: one of the few also named without their ';', alone and followed
  by 'x' or '=', is its code points in text; in an attribute's value only
  alone, for followed by '=' or a letter it is no reference and stays as
  it is.
"""

import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402
import fetching  # noqa: E402

SOURCE = "https://html.spec.whatwg.org/entities.json"
DIGEST = "d741d877ac77c4194c4ad526b5b4a19aef8dfe411ab840a466891cdbb9f362e6"


def fetch(data):
    fetching.fetch(SOURCE, DIGEST, data / "entities.json")
    print("fetched entities.json")


def codes(text):
    return " ".join(f"{ord(c):x}" for c in text)


def run(data):
    from common import Tally, ask, build

    table = json.loads((data / "entities.json").read_text(encoding="utf-8"))
    cases = []
    for name, entry in sorted(table.items()):
        if not (name.startswith("&") and name.isascii() and name[1:].rstrip(";").isalnum()):
            sys.exit(f"entities.json: an unexpected name {name!r}")
        characters = "".join(chr(c) for c in entry["codepoints"])
        legacy = not name.endswith(";")
        part = "legacy" if legacy else "named"
        cases.append((part, name, characters, characters))
        cases.append((part, name + "x", characters + "x", name + "x" if legacy else characters + "x"))
        if legacy:
            cases.append((part, name + "=", characters + "=", name + "="))
    program = build(pathlib.Path(__file__).with_name("html.sb"))
    answers = ask(program, [request for _, request, _, _ in cases])
    tally = Tally()
    for (part, request, as_text, as_attribute), answer in zip(cases, answers):
        text, attribute = answer.rstrip("\r").split(";")
        tally.check(part, text == codes(as_text), f"{request}: {text} for {codes(as_text)} in text")
        tally.check(part, attribute == codes(as_attribute), f"{request}: {attribute} for {codes(as_attribute)} in an attribute")
    tally.finish()


def main():
    arguments = common.parser(__doc__)
    arguments.add_argument("what", choices=["fetch", "run"])
    arguments.add_argument("data", type=pathlib.Path)
    options = arguments.parse_args()
    {"fetch": fetch, "run": run}[options.what](options.data)


if __name__ == "__main__":
    main()
