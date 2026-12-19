#!/usr/bin/env python3
"""Says whether `sable check` says the same on one thread as on several.

    python -I -X utf8 tools/check-jobs.py [--sable S] [--jobs N] [--runs R] [--timings] <target>...

Each target is a package's directory (compiler, lib) or a program's file or
directory, as `sable check` takes it. Each is checked warm (a first run,
not compared, fills the generators' caches), then with `-j 1` and with
`-j N` (default 4) in turn, R times each (default 1), each with the answer
a package's earlier check kept (target/check/) removed first, so that it
is worked out; what each run prints, and how it ends, but the time it says
it took, must be the same as the first `-j 1` run's. Binding and lowering on
threads (#861) are held to this: the same diagnostics, in the same order.

With --timings, each run is `sable check --timings`, and the phases' wall
and processor times are printed, their medians and spreads by -j; the
timings themselves are left out of the comparison.

The `sable` is --sable, else tools/sable_executable.py's ($SABLE, else
compiler/target's).
Run from the repository's root. Exits 1 if any run differs.
"""

from __future__ import annotations

import argparse
import pathlib
import re
import shutil
import statistics
import subprocess
import sys
import time

sys.path.append(str(pathlib.Path(__file__).resolve().parent))
import sable_executable  # noqa: E402

ROOT = pathlib.Path(__file__).resolve().parents[1]

# The heading of --timings' table, which ends what is printed.
HEADING = re.compile(r"^\s+Timings\s+wall\s+cpu(\s+peak)?\s*$")

# A row of it: the phase in the columns 16 to 48, then the wall and the
# processor milliseconds, and the most memory held when it ended in MB; a
# count has no 'ms', and the peak memory is in MB.
ROW = re.compile(r"^\s*(?P<wall>[0-9.]+) ms\s+(?P<cpu>[0-9.]+) ms(\s+[0-9]+ MB)?\s*$")
PEAK = re.compile(r"^\s*(?P<megabytes>[0-9]+) MB\s*$")


# The line a package's check ends with, which says how long it took.
FINISHED = re.compile(r"^\s*Finished checking in [0-9.]+s\s*$", re.MULTILINE)


def run(sable: str, target: pathlib.Path, jobs: int, timings: bool) -> tuple[int, str, str, float]:
    if target.is_dir() and (target / "package.sb").exists():
        shutil.rmtree(target / "target" / "check", ignore_errors=True)
        command, cwd = [sable, "-j", str(jobs), "check"], target
    else:
        command, cwd = [sable, "-j", str(jobs), "check", str(target)], ROOT
    if timings:
        command.append("--timings")
    started = time.monotonic()
    done = subprocess.run(command, cwd=cwd, capture_output=True, text=True, encoding="utf-8", errors="replace")
    return done.returncode, FINISHED.sub("", done.stdout), FINISHED.sub("", done.stderr), time.monotonic() - started


def split_timings(text: str) -> tuple[str, dict[str, tuple[float, float]]]:
    """The output with --timings' table taken out, and the table's wall and
    processor seconds by phase."""
    lines = text.splitlines(keepends=True)
    for at, line in enumerate(lines):
        if HEADING.match(line):
            break
    else:
        return text, {}
    phases = {}
    for line in lines[at + 1:]:
        match = ROW.match(line[48:])
        if match is not None:
            phases[line[16:48].strip()] = (float(match["wall"]) / 1000, float(match["cpu"]) / 1000)
        peak = PEAK.match(line[48:])
        if peak is not None:
            # Printed as its wall and processor 'seconds': the megabytes, twice.
            phases[line[16:48].strip() + " (MB)"] = (float(peak["megabytes"]), float(peak["megabytes"]))
    return "".join(lines[:at]), phases


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("targets", nargs="+")
    parser.add_argument("--jobs", type=int, default=4)
    parser.add_argument("--runs", type=int, default=1)
    parser.add_argument("--timings", action="store_true")
    parser.add_argument("--sable")
    options = parser.parse_args()
    sable = str(pathlib.Path(options.sable).resolve()) if options.sable else sable_executable.sable("Release")
    failed = False
    for name in options.targets:
        target = (ROOT / name).resolve()
        run(sable, target, options.jobs, False)
        expected = None
        walls: dict[int, list[float]] = {1: [], options.jobs: []}
        phases: dict[int, dict[str, list[tuple[float, float]]]] = {1: {}, options.jobs: {}}
        for _ in range(options.runs):
            for jobs in (1, options.jobs):
                code, out, err, wall = run(sable, target, jobs, options.timings)
                out, timed_out = split_timings(out)
                err, timed_err = split_timings(err)
                walls[jobs].append(wall)
                for phase, seconds in {**timed_out, **timed_err}.items():
                    phases[jobs].setdefault(phase, []).append(seconds)
                said = (code, out, err)
                if expected is None:
                    expected = said
                    print(f"{name}: exit {code}, {len(out.splitlines()) + len(err.splitlines())} lines (-j 1, {wall:.1f} s)")
                elif said != expected:
                    failed = True
                    print(f"{name}: -j {jobs} differs from -j 1 (exit {code} against {expected[0]})")
                    for i, (a, b) in enumerate(zip((expected[1] + expected[2]).splitlines(), (out + err).splitlines())):
                        if a != b:
                            print(f"  line {i + 1}:\n    -j 1: {a}\n    -j {jobs}: {b}")
                            break
                else:
                    print(f"{name}: -j {jobs} the same ({wall:.1f} s)")
        for jobs in (1, options.jobs):
            if not walls[jobs]:
                continue
            print(f"{name} -j {jobs}: wall median {statistics.median(walls[jobs]):.1f} s, {min(walls[jobs]):.1f}-{max(walls[jobs]):.1f}")
            for phase, times in phases[jobs].items():
                wall = [t[0] for t in times]
                cpu = [t[1] for t in times]
                print(f"    {phase:<32} wall {statistics.median(wall):7.2f} s ({min(wall):.2f}-{max(wall):.2f})"
                      f"  cpu {statistics.median(cpu):7.2f} s ({min(cpu):.2f}-{max(cpu):.2f})")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
