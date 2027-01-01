#!/usr/bin/env python3
"""The library's generators against PractRand.

    python3 -I tools/conformance/random/run.py <RNG_test> [--size 8GB] [generator...]

One generator at a time, two threads in all: the Sable program that streams
it, and PractRand. Its report is printed, and a generator fails if PractRand
says FAIL of it, or did not test all of the size asked for, or if the program,
which streams without end, ended before it. tools/conformance/README.md says
how PractRand is built."""

import argparse
import pathlib
import re
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, build

GENERATORS = ["xoshiro256", "pcg64", "chacha", "splitmix64", "system", "floats", "xoshiro256-jumps", "xoshiro256-seeds", "pcg64-streams", "chacha-streams"]


UNITS = {"byte": 1, "kilobyte": 1 << 10, "megabyte": 1 << 20, "gigabyte": 1 << 30, "terabyte": 1 << 40, "petabyte": 1 << 50}


def size_of(text):
    """The bytes of a size as PractRand is given it: 8GB, 1TB."""
    match = re.fullmatch(r"([1-9]\d*)([KMGTP])B", text)
    if match is None:
        raise argparse.ArgumentTypeError(f"'{text}' is no size, as 8GB or 1TB is")
    return int(match[1]) << 10 * ("KMGTP".index(match[2]) + 1)


def tested(report):
    """The bytes the report's last result is of: 'length= 8 gigabytes (2^33
    bytes), time= ...'; None where it has none."""
    lengths = re.findall(r"^length= *([\d.]+) (\w+?)s?\b", report, re.M)
    return float(lengths[-1][0]) * UNITS.get(lengths[-1][1], 0) if lengths else None


def problems(done, size, ended, said):
    """Why a generator has not passed, given how PractRand ended and what it
    printed, the size asked for, and the program's exit status, None where
    it was still running as it is to be, and its standard error."""
    found = []
    if "FAIL" in done.stdout:
        found.append("PractRand says FAIL")
    if done.returncode != 0:
        found.append(f"PractRand ended with {done.returncode}")
    if ended is not None:
        found.append(f"the program ended with {ended} before PractRand did, saying: {said.strip() or 'nothing'}")
    length = tested(done.stdout)
    # A size that is no whole number of its unit is printed rounded.
    if length is None or abs(length - size) > size / 100:
        found.append("no result" if length is None else f"the last result is of {length:.0f} bytes, not {size}")
    return found


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("practrand", type=pathlib.Path)
    parser.add_argument("--size", default="8GB")
    parser.add_argument("generators", nargs="*", default=GENERATORS)
    arguments = parser.parse_args()
    try:
        size = size_of(arguments.size)
    except argparse.ArgumentTypeError as e:
        parser.error(f"--size: {e}")
    for name in arguments.generators:
        if name not in GENERATORS:
            parser.error(f"no generator '{name}': there are {', '.join(GENERATORS)}")
    program = build(pathlib.Path(__file__).resolve().parent / "stream.sb")
    tally = Tally()
    for name in arguments.generators:
        start = time.time()
        with tempfile.TemporaryFile() as errors:
            stream = subprocess.Popen([str(program), name], stdout=subprocess.PIPE, stderr=errors)
            done = subprocess.run([str(arguments.practrand.resolve()), "stdin64", "-singlethreaded", "-tlmin", "1GB", "-tlmax", arguments.size], stdin=stream.stdout, stdout=subprocess.PIPE, text=True, encoding="utf-8")
            # One that streams on is held at a write, as this end of the pipe
            # is still open; one whose end PractRand read may take a moment.
            try:
                ended = stream.wait(timeout=1)
            except subprocess.TimeoutExpired:
                ended = None
            stream.stdout.close()
            stream.kill()
            stream.wait()
            errors.seek(0)
            said = errors.read().decode("utf-8", errors="replace")
        print(f"==== {name}, {arguments.size}, {time.time() - start:.0f} s\n{done.stdout}", flush=True)
        found = problems(done, size, ended, said)
        tally.check(name, not found, "; ".join(found))
    tally.finish()


if __name__ == "__main__":
    main()
