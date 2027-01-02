#!/usr/bin/env python3
"""Sable.Serialize.Json's JSON Schema against the JSON Schema Test Suite, draft 2020-12.

    python3 -I tools/conformance/jsonschema/run.py <JSON-Schema-Test-Suite> [--optional] [--meta data/openapi]

Each test's data must be valid or not as the suite says, with the suite's
remotes/ served as http://localhost:1234/. The tests of optional/ — formats
asserted, ECMA-262's own regular expressions, big numbers — run only with
--optional, those of its format/ with formats checked. The draft's directory is the suite's tests/draft2020-12, or a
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
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build

META = "https://json-schema.org/draft/2020-12/"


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
        schema = json.loads(path.read_text(encoding="utf-8"))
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
    return {"http://localhost:1234/" + path.relative_to(directory).as_posix(): json.loads(path.read_text(encoding="utf-8")) for path in sorted(directory.rglob("*.json"))}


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
        return [(part, group, {}, "format/" in part) for part, path in files for group in json.loads(path.read_text(encoding="utf-8"))]
    directory = data / "validation" / "tests"
    groups = []
    for path in sorted(directory.rglob("*.json")):
        part = path.relative_to(directory).as_posix().removesuffix(".json")
        if part.startswith("proposals/") or part.startswith("optional/") and not optional:
            continue
        for group in json.loads(path.read_text(encoding="utf-8"))["tests"]:
            formats = "format-assertion" in group.get("tags", [])
            if has_draft(group.get("compatibility", "")) and (optional or not formats):
                groups.append((part, group, group.get("externalSchemas", {}), formats))
    return groups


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
    requests = [json.dumps(remotes, ensure_ascii=True)]
    for part, group, documents, formats in groups_of(arguments.data, arguments.optional):
        for test in group["tests"]:
            if not arguments.meta and refers_to_meta(group["schema"]):
                tally.skip(part, "need the draft's meta-schema")
                continue
            cases.append((part, group, test))
            requests.append(json.dumps({"schema": group["schema"], "data": test["data"], "formats": formats, "documents": documents}, ensure_ascii=True))
    answers = ask(build(pathlib.Path(__file__).resolve().parent / "answer.sb"), requests)[1:]
    for (part, group, test), answer in zip(cases, answers):
        wanted = "valid" if test["valid"] else "invalid"
        got = answer.split(" ")[0]
        tally.check(part, got == wanted, f"{group['description']} / {test['description']}: {answer[:200]}, not {wanted}")
    tally.finish()


if __name__ == "__main__":
    main()
