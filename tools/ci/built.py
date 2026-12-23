#!/usr/bin/env python3
"""Leaves out of CI's matrices the systems whose compiler was not built, so
that no test job waits for a runner (macOS's are the scarce ones) only to
find no compiler to download. The run is red all the same: the build is.

    python -I tools/ci/built.py --artifacts <file> [--output <file>]
                                [--summary <file>]

`--artifacts` names a file with the names of the run's artifacts, a line
each: a system is built when 'compiler-in-sable-release-<system>' is there
(.github/actions/build-port). The matrices are select.py's, as it wrote them,
in the environment: COMPILER_MATRIX and LIBRARY_MATRIX (a JSON object with
'include', or empty), OSES and TEST_OSES (JSON lists). Written to `--output`
(GitHub's $GITHUB_OUTPUT, or printed) are the same without the others, empty
where nothing is left, and 'macos', whether its compiler was built.
"""

from __future__ import annotations

import argparse
import json
import os
import sys
from pathlib import Path

PREFIX = "compiler-in-sable-release-"


def artifact(system: str) -> str:
    """The artifact the compiler built on a runner is uploaded as."""
    names = {"ubuntu": "Linux", "macos": "macOS", "windows": "Windows"}
    return PREFIX + names[system.split("-")[0]] + ("-ARM64" if system.endswith("-arm") else "")


def outputs(built: set[str], compiler: str, library: str, oses: str, test_oses: str) -> dict[str, str]:
    def include(matrix: str) -> str:
        left = [e for e in json.loads(matrix)["include"] if artifact(e["os"]) in built] if matrix else []
        return json.dumps({"include": left}) if left else ""

    def systems(listed: str) -> str:
        left = [s for s in json.loads(listed) if artifact(s) in built] if listed else []
        return json.dumps(left) if left else ""

    return {
        "compiler-matrix": include(compiler),
        "library-matrix": include(library),
        "oses": systems(oses),
        "test-oses": systems(test_oses),
        "macos": "true" if artifact("macos-15") in built else "",
    }


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--artifacts", type=Path, required=True)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--summary", type=Path)
    options = parser.parse_args(argv)
    built = set(options.artifacts.read_text(encoding="utf-8").split())
    environment = os.environ
    given = environment.get("TEST_OSES", "")
    result = outputs(built, environment.get("COMPILER_MATRIX", ""), environment.get("LIBRARY_MATRIX", ""),
                     environment.get("OSES", ""), given)
    text = "".join(f"{key}={value}\n" for key, value in result.items())
    if options.output:
        with options.output.open("a", encoding="utf-8", newline="\n") as file:
            file.write(text)
    else:
        print(text, end="")

    missing = [s for s in (json.loads(given) if given else []) if artifact(s) not in built]
    said = f"No compiler was built on {', '.join(missing)}: its tests are not started.\n" if missing else "Every compiler was built.\n"
    if options.summary:
        with options.summary.open("a", encoding="utf-8", newline="\n") as file:
            file.write(said)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
