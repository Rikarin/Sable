#!/usr/bin/env python3
"""Writes tools/ci/codegen-weights.txt, the weights tools/ci/codegen-shard.sh
balances Sable.CodeGen.Tests' shards by: for each top-level test class, the
seconds its tests took, summed, in the given test results (.trx).

    gh run download <run> --pattern 'codegen-trx-macos-15-*' --dir <dir>
    tools/ci/codegen-weights.py <dir>/**/*.trx

The codegen job of .github/workflows/ci.yml uploads each shard's results as
'codegen-trx-<os>-<shard>'; macOS's are the ones to weigh by, its shards
being the ones nearest their time limit. A class in more than one file has
the most any gave it.
"""

import pathlib
import sys
import xml.etree.ElementTree as ElementTree

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
PREFIX = "Sable.CodeGen.Tests."
OUT = pathlib.Path(__file__).resolve().parent / "codegen-weights.txt"


def seconds(duration: str) -> float:
    hours, minutes, rest = duration.split(":")
    return int(hours) * 3600 + int(minutes) * 60 + float(rest)


def weigh(path: pathlib.Path) -> dict[str, float]:
    root = ElementTree.parse(path).getroot()
    classes = {}
    for test in root.iterfind("t:TestDefinitions/t:UnitTest", NS):
        method = test.find("t:TestMethod", NS)
        name = method.get("className", "")
        if name.startswith(PREFIX):
            # 'Outer+Inner' is in Outer's shard.
            classes[test.get("id")] = name[len(PREFIX):].split("+")[0]

    weights: dict[str, float] = {}
    for result in root.iterfind("t:Results/t:UnitTestResult", NS):
        name = classes.get(result.get("testId"))
        if name is not None and result.get("duration"):
            weights[name] = weights.get(name, 0.0) + seconds(result.get("duration"))
    return weights


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__, file=sys.stderr)
        return 2

    weights: dict[str, float] = {}
    for argument in sys.argv[1:]:
        for name, weight in weigh(pathlib.Path(argument)).items():
            weights[name] = max(weights.get(name, 0.0), weight)

    lines = [
        "# Seconds each Sable.CodeGen.Tests class's tests took on macOS in CI,",
        "# by which tools/ci/codegen-shard.sh balances the shards. Written by",
        "# tools/ci/codegen-weights.py; a class not listed weighs the median.",
    ]
    lines += [f"{name} {max(1, round(weight))}" for name, weight in sorted(weights.items(), key=lambda p: (-p[1], p[0]))]
    OUT.write_text("\n".join(lines) + "\n", encoding="utf-8", newline="\n")
    print(f"{len(weights)} classes, {round(sum(weights.values()))} seconds, in {OUT}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
