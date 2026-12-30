#!/usr/bin/env python3
"""Sable.Serialize.Protobuf against protobuf's golden TestAllTypes.

    python3 -I tools/conformance/protobuf/run.py <protobuf>

Each golden message must read and write back byte for byte, by
unittest.proto's descriptor and as unknown fields, and come back the same
through JSON; its JSON must hold the values protobuf's TestUtil set."""

import argparse
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build

FILES = ["objectivec/Tests/golden_message", "objectivec/Tests/golden_packed_fields_message"]

# Some of what TestUtil::SetAllFields gives the message, as JSON has it.
EXPECTED = {
    "optionalInt32": 101,
    "optionalInt64": "102",
    "optionalUint64": "104",
    "optionalSint32": 105,
    "optionalFixed32": 107,
    "optionalSfixed64": "110",
    "optionalFloat": 111.0,
    "optionalDouble": 112.0,
    "optionalBool": True,
    "optionalString": "115",
    "optionalgroup": {"a": 117},
    "optionalNestedMessage": {"bb": 118},
    "optionalNestedEnum": "BAZ",
    "optionalForeignEnum": "FOREIGN_BAZ",
    "repeatedInt32": [201, 301],
    "repeatedgroup": [{"a": 217}, {"a": 317}],
    "repeatedString": ["215", "315"],
}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("data", type=pathlib.Path)
    arguments = parser.parse_args()
    tally = Tally()
    paths = [arguments.data / name for name in FILES if (arguments.data / name).exists()]
    for name in FILES:
        if arguments.data / name not in paths:
            tally.absent("golden", f"{name} not there")
    answers = ask(build(pathlib.Path(__file__).resolve().parent / "answer.sb"), [str(path.resolve()) for path in paths])
    for path, answer in zip(paths, answers):
        passed = answer.startswith("ok ")
        if passed:
            got = json.loads(answer[3:])
            wrong = {key: got.get(key) for key, value in EXPECTED.items() if got.get(key) != value}
            passed = not wrong
            answer = f"other values: {wrong}" if wrong else answer
        tally.check("golden", passed, f"{path.name}: {answer[:300]}")
    tally.finish()


main()
