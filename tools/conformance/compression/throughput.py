#!/usr/bin/env python3
"""Sable.IO.Compression's speed against the reference commands, which are the
C libraries: each corpus file compressed and decompressed, on one thread, at
the levels asked, by both.

    python3 -I tools/conformance/compression/throughput.py [--rounds N]
        [--codec name:level,level ...] file ...

Sable's times are the fewest nanoseconds of N rounds in one process (answer.sb's
"time"); a command's are the fewest of N runs, less the fewest of N runs on an
empty file, which is what starting it costs. A file of some megabytes keeps
that small beside the work. Every command writes the frame Sable does (lz4:
linked 64 KiB blocks), so the two do the same work. Where a command is not
there, its codec is skipped and says so."""

import argparse
import pathlib
import shutil
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
from common import ask, build
from reference import COMMANDS, READERS, WRITERS, has

# The levels compared, unless --codec names others.
LEVELS = {"lz4": [1, 9], "gzip": [6], "zstd": [3, 19], "brotli": [5], "xz": [6], "bzip2": [9]}
# What makes a command write the frame Sable does, on one thread, and read on one.
WRITING = {"lz4": ["-B4", "-BD"], "gzip": ["-n"], "zstd": ["-T1"], "xz": ["-T1"]}
READING = {"xz": ["-T1"]}


def fewest(command, source, rounds, written):
    """The fewest nanoseconds of the runs of a command reading a file and
    writing another (not the null device, which brotli takes for a
    terminal)."""
    best = None
    for _ in range(rounds):
        with open(source, "rb") as given, open(written, "wb") as made:
            start = time.perf_counter_ns()
            subprocess.run(command, stdin=given, stdout=made, check=True)
            taken = time.perf_counter_ns() - start
        best = taken if best is None else min(best, taken)
    return best


def megabytes(count, nanoseconds):
    return f"{count * 1000 / max(nanoseconds, 1):8.1f}"


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--rounds", type=int, default=5, choices=range(1, 1001), metavar="N")
    parser.add_argument("--codec", action="append", default=[], help="name:level,level (lz4:1,9)")
    parser.add_argument("files", nargs="+", type=pathlib.Path)
    options = parser.parse_args()
    levels = LEVELS
    if options.codec:
        levels = {}
        for given in options.codec:
            name, _, listed = given.partition(":")
            if name not in LEVELS:
                parser.error(f"--codec {given}: no codec '{name}'; there are {', '.join(LEVELS)}")
            try:
                levels[name] = [int(level) for level in listed.split(",")] if listed else LEVELS[name]
            except ValueError:
                parser.error(f"--codec {given}: the levels are numbers, apart by commas")
            for level in levels[name]:
                if not has(name, level):
                    parser.error(f"--codec {given}: {COMMANDS[name]} has no level {level}")

    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    print(f"{'file':<16} {'codec':<10} {'size':>10} {'theirs':>10} {'MB/s in':>8} {'theirs':>8} {'MB/s out':>8} {'theirs':>8}")
    with tempfile.TemporaryDirectory(prefix="sable-throughput-") as directory:
        scratch = pathlib.Path(directory)
        empty = scratch / "empty"
        empty.write_bytes(b"")
        waste = scratch / "written"
        for source in options.files:
            count = source.stat().st_size
            for codec, wanted in levels.items():
                there = shutil.which(COMMANDS[codec]) is not None
                reader = READERS[codec] + READING.get(codec, [])
                for level in wanted:
                    writer = WRITERS[codec](level) + WRITING.get(codec, [])
                    reply = ask(program, [f"time\t{codec}\t{source}\t{level}\t{options.rounds}"])[0]
                    if reply.startswith(("error", "other")):
                        sys.exit(f"{source.name}, {codec} {level}: {reply}")
                    size, compressing, decompressing = (int(part) for part in reply.split())
                    row = f"{source.name[:16]:<16} {codec + ' ' + str(level):<10} {size:>10}"
                    if not there:
                        print(f"{row} {'(no ' + COMMANDS[codec] + ')':>10} {megabytes(count, compressing)} {'':>8} {megabytes(count, decompressing)}")
                        continue
                    packed = scratch / f"packed.{codec}"
                    with open(source, "rb") as given, open(packed, "wb") as made:
                        subprocess.run(writer, stdin=given, stdout=made, check=True)
                    starting = fewest(writer, empty, options.rounds, waste)
                    theirs = fewest(writer, source, options.rounds, waste) - starting
                    with open(empty, "rb") as given, open(scratch / "nothing", "wb") as made:
                        subprocess.run(writer, stdin=given, stdout=made, check=True)
                    reading = fewest(reader, scratch / "nothing", options.rounds, waste)
                    back = fewest(reader, packed, options.rounds, waste) - reading
                    print(f"{row} {packed.stat().st_size:>10} {megabytes(count, compressing)} {megabytes(count, theirs)} "
                          f"{megabytes(count, decompressing)} {megabytes(count, back)}")


if __name__ == "__main__":
    main()
