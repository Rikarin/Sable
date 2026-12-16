#!/usr/bin/env python3
"""Sable.Serialize.Json's JSONPath against the JSONPath Compliance Test Suite.

    python3 -I tools/conformance/jsonpath/run.py <jsonpath-compliance-test-suite>

Each test's selector must be refused when the suite marks it invalid, and
otherwise select its result — or one of its results, where RFC 9535 leaves
the order of an object's members open — with the normalized paths it gives."""

import argparse
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("data", type=pathlib.Path)
    arguments = parser.parse_args()
    tests = json.loads((arguments.data / "cts.json").read_text(encoding="utf-8"))["tests"]
    requests = [json.dumps({"selector": test["selector"], "document": test.get("document")}, ensure_ascii=True) for test in tests]
    answers = ask(build(pathlib.Path(__file__).resolve().parent / "answer.sb"), requests)
    tally = Tally()
    for test, answer in zip(tests, answers):
        part = test["name"].split(",")[0]
        if test.get("invalid_selector"):
            tally.check(part, answer.startswith("invalid "), f"{test['name']}: {test['selector']!r} selects {answer[:200]}")
            continue
        if not answer.startswith("{"):
            tally.check(part, False, f"{test['name']}: {test['selector']!r}: {answer[:200]}")
            continue
        got = json.loads(answer)
        results = [test["result"]] if "result" in test else test["results"]
        paths = [test["result_paths"]] if "result_paths" in test else test.get("results_paths", [None] * len(results))
        passed = any(same(got["values"], result) and (path is None or got["paths"] == path) for result, path in zip(results, paths))
        tally.check(part, passed, f"{test['name']}: {test['selector']!r} gives {answer[:200]}, not {json.dumps(results[0])[:200]}")
    tally.finish()


def same(a, b):
    """Equal as JSON: 1 and 1.0 alike, but true not 1."""
    if isinstance(a, bool) or isinstance(b, bool):
        return type(a) is type(b) and a == b
    if isinstance(a, (int, float)) and isinstance(b, (int, float)):
        return a == b
    if isinstance(a, list) and isinstance(b, list):
        return len(a) == len(b) and all(same(x, y) for x, y in zip(a, b))
    if isinstance(a, dict) and isinstance(b, dict):
        return a.keys() == b.keys() and all(same(a[k], b[k]) for k in a)
    return a == b


main()
