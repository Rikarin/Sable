#!/usr/bin/env python3
"""Sable.Serialize.Json's JSON Schema against the JSON Schema Test Suite, draft 2020-12.

    python3 -I tools/conformance/jsonschema/run.py <JSON-Schema-Test-Suite> [--optional]

Each test's data must be valid or not as the suite says, with the suite's
remotes/ served as http://localhost:1234/. The tests of optional/ — formats
asserted, ECMA-262's own regular expressions, big numbers — run only with
--optional. A test that refers to the draft's meta-schema, which the suite
does not have, is skipped."""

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


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("data", type=pathlib.Path)
    parser.add_argument("--optional", action="store_true")
    arguments = parser.parse_args()
    remotes = {}
    for path in sorted((arguments.data / "remotes").rglob("*.json")):
        remotes["http://localhost:1234/" + path.relative_to(arguments.data / "remotes").as_posix()] = json.loads(path.read_text(encoding="utf-8"))
    tests_directory = arguments.data / "tests" / "draft2020-12"
    files = sorted(tests_directory.glob("*.json"))
    if arguments.optional:
        files += sorted((tests_directory / "optional").rglob("*.json"))
    tally = Tally()
    cases = []
    for path in files:
        part = path.relative_to(tests_directory).as_posix().removesuffix(".json")
        for group in json.loads(path.read_text(encoding="utf-8")):
            for test in group["tests"]:
                if refers_to_meta(group["schema"]):
                    tally.skip(part, "need the draft's meta-schema")
                    continue
                cases.append((part, group, test))
    requests = [json.dumps(remotes, ensure_ascii=True)] + [json.dumps({"schema": group["schema"], "data": test["data"]}, ensure_ascii=True) for _, group, test in cases]
    answers = ask(build(pathlib.Path(__file__).resolve().parent / "answer.sb"), requests)[1:]
    for (part, group, test), answer in zip(cases, answers):
        wanted = "valid" if test["valid"] else "invalid"
        got = answer.split(" ")[0]
        tally.check(part, got == wanted, f"{group['description']} / {test['description']}: {answer[:200]}, not {wanted}")
    tally.finish()


main()
