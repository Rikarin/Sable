#!/usr/bin/env python3
"""Sable.Web's WebSocket server as the Autobahn testsuite's fuzzingclient
found it: its report read, and each case's verdict tallied.

    python3 -I tools/conformance/websocket/report.py <reports/server>

The testsuite is not run here: whoever runs it runs `server.sb` and points
the fuzzingclient at it with `fuzzingclient.json` (see the README). This
reads only the `index.json` it writes. A case passes if its behavior is OK
or INFORMATIONAL (or NON-STRICT, which RFC 6455 allows), and its close
behavior OK or INFORMATIONAL; UNIMPLEMENTED cases are skipped."""

import argparse
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally

PASSING = {"OK", "INFORMATIONAL", "NON-STRICT"}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("reports", type=pathlib.Path)
    arguments = parser.parse_args()
    index = json.loads((arguments.reports / "index.json").read_text(encoding="utf-8"))
    tally = Tally()
    for agent, cases in index.items():
        for case, result in sorted(cases.items(), key=lambda item: [int(part) for part in item[0].split(".")]):
            part = case.split(".")[0]
            behavior = result.get("behavior", "")
            closing = result.get("behaviorClose", "")
            if behavior == "UNIMPLEMENTED":
                tally.skip(part, f"{agent} {case}: unimplemented")
                continue
            passed = behavior in PASSING and closing in {"OK", "INFORMATIONAL"}
            tally.check(part, passed, f"{agent} {case}: {behavior}, close {closing}")
    tally.finish()


main()
