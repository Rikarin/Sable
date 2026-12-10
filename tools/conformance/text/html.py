#!/usr/bin/env python3
"""Sable.Text's Html.unescape against the WHATWG HTML standard's named
character references, every one of them.

    python3 -I tools/conformance/text/html.py fetch <data>
    python3 -I tools/conformance/text/html.py run <data>

fetch downloads entities.json from https://html.spec.whatwg.org/ into <data>
(a new, empty directory): data, read and never run, and not committed.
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
import urllib.request

SOURCE = "https://html.spec.whatwg.org/entities.json"


def fetch(data):
    data.mkdir(parents=True, exist_ok=True)
    with urllib.request.urlopen(SOURCE) as response:
        (data / "entities.json").write_bytes(response.read())
    print("fetched entities.json")


def codes(text):
    return " ".join(f"{ord(c):x}" for c in text)


def run(data):
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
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
    if len(sys.argv) < 3 or sys.argv[1] not in ("fetch", "run"):
        sys.exit(__doc__)
    {"fetch": fetch, "run": run}[sys.argv[1]](pathlib.Path(sys.argv[2]))


if __name__ == "__main__":
    main()
