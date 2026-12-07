#!/usr/bin/env python3
"""A pass of a small ECS over Sable.Collections.Archetypes (ecs.sb) against
the same pass over Vixen's own World (Program.cs), on this machine, at 10,000
and 1,000,000 entities; #313 asks for at most 1.2 of Vixen's time.

    tools/bench/vixen-ecs/run.py <path of a Vixen checkout>

Run from the repository root, with sable built. Exits 1 past 1.2."""

import os
import re
import subprocess
import sys

sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
import sable_executable  # noqa: E402

LIMIT = 1.2


def nanoseconds(text, unit):
    return float(text) * {"ns": 1, "µs": 1e3, "us": 1e3, "ms": 1e6, "s": 1e9}[unit]


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)

    here = os.path.dirname(os.path.abspath(__file__))
    vixen = os.path.abspath(sys.argv[1])
    out = subprocess.run(
        ["dotnet", "run", "-c", "Release", "--project", here, f"-p:VixenRoot={vixen}"],
        capture_output=True, text=True, check=True,
    ).stdout
    theirs = {int(c): float(t) for c, t in re.findall(r"^(\d+)\t(\d+)", out, re.M)}

    sable = sable_executable.sable("Debug", missing_ok=True)
    out = subprocess.run([sable, "bench", os.path.join(here, "ecs.sb")], capture_output=True, text=True, encoding="utf-8", check=True).stdout
    ours = {int(c): nanoseconds(t, u) for c, t, u in re.findall(r"pass\((\d+)\) .*?median ([\d.]+) (ns|µs|us|ms|s)", out)}

    worst = 0.0
    for count in sorted(theirs):
        ratio = ours[count] / theirs[count]
        worst = max(worst, ratio)
        print(f"{count:>9} entities: Sable {ours[count] / 1e3:10.1f} us, Vixen {theirs[count] / 1e3:10.1f} us, {ratio:.2f} of Vixen's")

    sys.exit(0 if worst <= LIMIT else 1)


if __name__ == "__main__":
    main()
