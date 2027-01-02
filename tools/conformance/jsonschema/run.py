#!/usr/bin/env python3
"""Sable.Serialize.Json's JSON Schema against the JSON Schema Test Suite, draft 2020-12.

    python3 -I tools/conformance/jsonschema/run.py <JSON-Schema-Test-Suite> [--optional] [--meta data/openapi]

Each test's data must be valid or not as the suite says, with the suite's
remotes/ served as http://localhost:1234/. The tests of optional/ — formats
asserted, ECMA-262's own regular expressions, big numbers — run only with
--optional, those of its format/ with formats checked, but for the formats the
library does not check, which are skipped. Those KNOWN lists, by the reason
they are not claimed, are to fail: one that passes is a failure, and to be
taken out of the list. The draft's directory is the suite's tests/draft2020-12, or a
draft2020-12 elsewhere in it, and what is in a directory of its own there is
optional. A suite that has one set of tests for every draft, as its main
branch does in validation/tests, is read too: of it, the cases whose
"compatibility" has the draft in it, with the documents of their own
"externalSchemas", and optional are those of optional/ and those tagged
"format-assertion", which are run with formats checked; the proposals/ are
left out. The suite does not have the draft's meta-schema, which some tests
refer to: openapi/fetch.py downloads it, and --meta names the directory it was
put in. Without that they are skipped."""

import argparse
import json
import pathlib
import re
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build

META = "https://json-schema.org/draft/2020-12/"


# The formats the library leaves an annotation (JsonSchema's comment has those
# it checks): a test that only such a one fails says nothing of it.
UNCHECKED = {"idn-email", "idn-hostname", "iri", "iri-reference", "relative-json-pointer", "uri-template"}

# Why a case is not claimed.
DRAFT = "a schema of another draft, which is refused"
CLASSES = "the classes of a pattern are Unicode's, as Regex has them"
TAKEN = "a regular expression of Regex's syntax and not of ECMA-262's, which is taken"
IDNA = "an A-label is held to the letters a host name has, and not decoded for IDNA's rules"

# The parts not claimed, and why: each case of one is run, and fails.
KNOWN_PARTS = {"optional/cross-draft": DRAFT, "optional/dependencies-compatibility": DRAFT}

# The cases not claimed, by their group, and why: each is run, and fails.
KNOWN = {
    "validation of A-label (punycode) host names": (IDNA, {
        "invalid Punycode",
        "contains illegal char U+302E Hangul single dot tone mark",
        "Begins with a Spacing Combining Mark",
        "Begins with a Nonspacing Mark",
        "Begins with an Enclosing Mark",
        "Exceptions that are DISALLOWED, right-to-left chars",
        "Exceptions that are DISALLOWED, left-to-right chars",
        "MIDDLE DOT with no preceding 'l'",
        "MIDDLE DOT with nothing preceding",
        "MIDDLE DOT with no following 'l'",
        "MIDDLE DOT with nothing following",
        "Greek KERAIA not followed by Greek",
        "Greek KERAIA not followed by anything",
        "Hebrew GERESH not preceded by Hebrew",
        "Hebrew GERESH not preceded by anything",
        "Hebrew GERSHAYIM not preceded by Hebrew",
        "Hebrew GERSHAYIM not preceded by anything",
        "KATAKANA MIDDLE DOT with no Hiragana, Katakana, or Han",
        "KATAKANA MIDDLE DOT with no other characters",
        "Arabic-Indic digits mixed with Extended Arabic-Indic digits",
        "ZERO WIDTH JOINER not preceded by Virama",
        "ZERO WIDTH JOINER not preceded by anything",
        "contains \"--\" in the 3rd and 4th position",
    }),
    "ECMA 262 regex . does not match line terminators": (CLASSES, {
        "carriage return does not match",
        "line separator does not match",
        "paragraph separator does not match",
    }),
    "ECMA 262 \\d matches ascii digits only": (CLASSES, {
        "NKO DIGIT ZERO does not match (unlike e.g. Python)",
        "NKO DIGIT ZERO (as \\u escape) does not match",
    }),
    "ECMA 262 \\D matches everything but ascii digits": (CLASSES, {
        "NKO DIGIT ZERO matches (unlike e.g. Python)",
        "NKO DIGIT ZERO (as \\u escape) matches",
    }),
    "ECMA 262 \\w matches ascii letters only": (CLASSES, {
        "latin-1 e-acute does not match (unlike e.g. Python)",
    }),
    "ECMA 262 \\W matches everything but ascii letters": (CLASSES, {
        "latin-1 e-acute matches (unlike e.g. Python)",
    }),
    "ECMA 262 \\s matches whitespace": (CLASSES, {
        "zero-width whitespace matches",
    }),
    "ECMA 262 \\S matches everything but whitespace": (CLASSES, {
        "zero-width whitespace does not match",
    }),
    "\\w in patterns matches [A-Za-z0-9_], not unicode letters": (CLASSES, {
        "literal unicode character in json string",
        "unicode character in hex format in string",
    }),
    "\\d in pattern matches [0-9], not unicode digits": (CLASSES, {
        "non-ascii digits (BENGALI DIGIT FOUR, BENGALI DIGIT TWO)",
    }),
    "\\w in patternProperties matches [A-Za-z0-9_], not unicode letters": (CLASSES, {
        "literal unicode character in json string",
        "unicode character in hex format in string",
    }),
    "\\d in patternProperties matches [0-9], not unicode digits": (CLASSES, {
        "non-ascii digits (BENGALI DIGIT FOUR, BENGALI DIGIT TWO)",
    }),
    "\\a is not an ECMA 262 control escape": (TAKEN, {
        "when used as a pattern",
    }),
    "Python-specific regular expression syntax is not valid ECMA 262": (TAKEN, {
        "Python named group (?P<name>...) is not ECMA 262",
        "inline comment group (?#...) is not ECMA 262",
    }),
    "global inline flag groups are not valid ECMA 262": (TAKEN, {
        "a single global inline flag (?i)",
        "multiple global inline flags (?ims)",
    }),
}

# What a number with a fraction or an exponent is written between on its way
# through Python, whose own float would round it.
NUMBER = re.compile(r'"\\ue000([^"\\]*)\\ue001"')


def read(path):
    """The JSON of a file, its numbers as they are written there."""
    return json.loads(path.read_text(encoding="utf-8"), parse_float=lambda text: f"\ue000{text}\ue001")


def written(value):
    """What `read` gave as a line of JSON."""
    return NUMBER.sub(r"\1", json.dumps(value, ensure_ascii=True))


def refers_to_meta(schema):
    if isinstance(schema, dict):
        for key, value in schema.items():
            if key in ("$ref", "$dynamicRef") and isinstance(value, str) and value.startswith(META):
                return True
            if key in ("$schema",) and isinstance(value, str) and not value.startswith(META):
                return False
            if refers_to_meta(value):
                return True
    if isinstance(schema, list):
        return any(refers_to_meta(item) for item in schema)
    return False


def meta_of(data):
    """The draft's meta-schema and its vocabularies, by their '$id's, from what openapi/fetch.py made."""
    found = {}
    for path in sorted(data.glob("json-schema*.json")):
        schema = read(path)
        found[schema["$id"]] = schema
    if META + "schema" not in found:
        sys.exit(f"{data} has not the meta-schema: run openapi/fetch.py first")
    return found


def tests_of(data, optional):
    """The files of the draft's tests, each with its name there."""
    # Beside the tests, a directory of that name is of the remotes, or of what a validator prints.
    others = {"remotes", "output-tests"}
    found = [path for path in sorted(data.rglob("draft2020-12")) if others.isdisjoint(path.relative_to(data).parts) and any(path.glob("*.json"))]
    files = []
    for directory in found[:1]:
        for path in sorted(directory.rglob("*.json")):
            if optional or path.parent == directory:
                files.append((path.relative_to(directory).as_posix().removesuffix(".json"), path))
    return files


def remotes_of(data):
    """The suite's documents, by the address its schemas name them by."""
    directory = next((path for path in sorted(data.rglob("remotes")) if path.is_dir()), data / "remotes")
    return {"http://localhost:1234/" + path.relative_to(directory).as_posix(): read(path) for path in sorted(directory.rglob("*.json"))}


def has_draft(compatibility, draft=2020):
    """Whether a case of the one set of tests is for the draft, by the rule of the suite's README."""
    valid = True
    for constraint in compatibility.split(",") if compatibility else []:
        number = int(constraint.lstrip("<="))
        if constraint.startswith("<="):
            valid = draft <= number
        elif constraint.startswith("="):
            valid = draft == number
        else:
            valid = draft >= number
        if draft <= number:
            break
    return valid


def groups_of(data, optional):
    """The draft's cases, each with the file it is in, the documents of its own and whether formats are checked."""
    files = tests_of(data, optional)
    if files:
        return [(part, group, {}, "format/" in part) for part, path in files for group in read(path)]
    directory = data / "validation" / "tests"
    groups = []
    for path in sorted(directory.rglob("*.json")):
        part = path.relative_to(directory).as_posix().removesuffix(".json")
        if part.startswith("proposals/") or part.startswith("optional/") and not optional:
            continue
        for group in read(path)["tests"]:
            formats = "format-assertion" in group.get("tags", [])
            if has_draft(group.get("compatibility", "")) and (optional or not formats):
                groups.append((part, group, group.get("externalSchemas", {}), formats))
    return groups


def known_of(group, test):
    """Why the case is not claimed, where it is not."""
    reason, tests = KNOWN.get(group, (None, ()))
    return reason if test in tests else None


def main():
    # A case's name may have a character the system's encoding does not.
    parser = argparse.ArgumentParser()
    parser.add_argument("data", type=pathlib.Path)
    parser.add_argument("--optional", action="store_true")
    parser.add_argument("--meta", type=pathlib.Path, help="the directory openapi/fetch.py made")
    arguments = parser.parse_args()
    remotes = remotes_of(arguments.data)
    if arguments.meta:
        remotes.update(meta_of(arguments.meta))
    tally = Tally()
    cases = []
    requests = [written(remotes)]
    for part, group, documents, formats in groups_of(arguments.data, arguments.optional):
        for test in group["tests"]:
            if not arguments.meta and refers_to_meta(group["schema"]):
                tally.skip(part, "need the draft's meta-schema")
                continue
            if formats and isinstance(group["schema"], dict) and group["schema"].get("format") in UNCHECKED:
                tally.skip(part, "of a format that is an annotation alone")
                continue
            cases.append((part, group, test))
            requests.append(written({"schema": group["schema"], "data": test["data"], "formats": formats, "documents": documents}))
    answers = ask(build(pathlib.Path(__file__).resolve().parent / "answer.sb"), requests)[1:]
    for (part, group, test), answer in zip(cases, answers):
        wanted = "valid" if test["valid"] else "invalid"
        got = answer.split(" ")[0]
        name = f"{group['description']} / {test['description']}"
        reason = KNOWN_PARTS.get(part) or known_of(group["description"], test["description"])
        if reason:
            tally.known(part, got == wanted, reason, name)
        else:
            tally.check(part, got == wanted, f"{name}: {answer[:200]}, not {wanted}")
    tally.finish()


if __name__ == "__main__":
    main()
