#!/usr/bin/env python3
"""Writes tools/ci/codegen-weights.txt, the weights tools/ci/codegen-shard.sh
balances Sable.CodeGen.Tests' shards by: for each top-level test class, the
seconds its tests took, summed, in the given test results (.trx).

    gh run download <run> --pattern 'codegen-trx-*' --dir <dir>
    tools/ci/codegen-weights.py <dir>/*/*.trx

The codegen job of .github/workflows/ci.yml uploads each shard's results as
'codegen-trx-<os>-<shard>'. A class has the most any file gave it: the
shards must fit on every OS. xunit runs a class's tests one after another,
and the classes side by side on a runner's cores (CORES, macOS's being the
fewest), so a class one of whose tests takes longer than the others' share
of the shard weighs as that test on every core: its shard gets only what
fits beside it.
"""

import pathlib
import sys
import xml.etree.ElementTree as ElementTree

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
PREFIX = "Sable.CodeGen.Tests."
OUT = pathlib.Path(__file__).resolve().parent / "codegen-weights.txt"
CORES = 3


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

    summed: dict[str, float] = {}
    longest: dict[str, float] = {}
    for result in root.iterfind("t:Results/t:UnitTestResult", NS):
        name = classes.get(result.get("testId"))
        if name is not None and result.get("duration"):
            took = seconds(result.get("duration"))
            summed[name] = summed.get(name, 0.0) + took
            longest[name] = max(longest.get(name, 0.0), took)
    return {name: max(total, CORES * longest[name]) for name, total in summed.items()}


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__, file=sys.stderr)
        return 2

    weights: dict[str, float] = {}
    for argument in sys.argv[1:]:
        for name, weight in weigh(pathlib.Path(argument)).items():
            weights[name] = max(weights.get(name, 0.0), weight)

    lines = [
        "# Seconds each Sable.CodeGen.Tests class's tests took in CI, the most of",
        "# any OS (or its longest test on each of a runner's cores), by which",
        "# tools/ci/codegen-shard.sh balances the shards. Written by",
        "# tools/ci/codegen-weights.py; a class not listed weighs the median.",
    ]
    lines += [f"{name} {max(1, round(weight))}" for name, weight in sorted(weights.items(), key=lambda p: (-p[1], p[0]))]
    with open(OUT, "w", encoding="utf-8", newline="\n") as out:
        out.write("\n".join(lines) + "\n")
    print(f"{len(weights)} classes, {round(sum(weights.values()))} seconds, in {OUT}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
