#!/usr/bin/env python3
"""Sable.Serialize.Csv's CSV against max-mapper/csv-spectrum.

    python3 -I tools/conformance/csv/run.py <csv-spectrum>

Every csvs/<name>.csv must read as the records its json/<name>.json has —
read whole, read a few bytes at a time, and written and read again."""

import argparse
import json
import pathlib
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build

# Cases whose .json is not what their .csv holds, upstream.
SKIPPED = {
    "location_coordinates": "its .json has another phone number than its .csv, and is not an array",
}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("data", type=pathlib.Path)
    arguments = parser.parse_args()
    tally = Tally()
    names = []
    for csv in sorted((arguments.data / "csvs").glob("*.csv")):
        if csv.stem in SKIPPED:
            tally.skip("csv-spectrum", SKIPPED[csv.stem])
        else:
            names.append(csv.stem)
    answers = ask(build(pathlib.Path(__file__).resolve().parent / "answer.sb"),
                  [str((arguments.data / "csvs" / f"{name}.csv").resolve()) for name in names])
    for name, answer in zip(names, answers):
        expected = json.loads((arguments.data / "json" / f"{name}.json").read_text(encoding="utf-8"))
        try:
            got = json.loads(answer)
        except ValueError:
            got = answer
        tally.check("csv-spectrum", got == expected, f"{name}: {answer[:300]}, not {json.dumps(expected)[:300]}")
    tally.finish()


main()
