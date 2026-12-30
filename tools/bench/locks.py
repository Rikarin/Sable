#!/usr/bin/env python3
"""What waiting for a lock costs, in ways that repeat (#1023).

    tools/bench/locks.py [--base SABLE] [--side LOOKS-PAUSES-YIELDS ...] [--runtime REF ...]
                         [--rounds N] [--markdown FILE]

How long a thread looks at a held Mutex before it sleeps is a few numbers in
runtime/locks.c, and the best ones are the processor's. 'sable bench' can't
choose them: it measures one side for a second and then the other, and 'pipe'
jumps between two times by itself. Its two tasks hand over to each other at
every write, or the reader takes ten writes at once; which of the two they
fall into, and how far one processor is from the other, is the scheduler's
doing. So this runs a fixed number of turns of each side, in a process of its
own, the sides in turn, and gives 'pipe' two processors: the two threads of
one core, and those of two cores. It prints the processor time, and over it
the median and the quartiles of each round's ratio to the first side.

The first side is --base's, another 'sable' with the library it has in it (a
release's), or the checkout's where there is none. The checkout's follows
('this'), then 'again', the same program once more: a difference no greater
than between those two is none. Each --side is the checkout's with other
numbers: 14-256-16 looks 14 times, with up to 256 pauses between two, and
lets others run from 16 pauses on. They are the enum of the processor this
runs on.

Each --runtime is the checkout's library and runtime/ with the lock of a git
ref, as v0.16.0 (its runtime/locks.c), built by the checkout's 'sable': where
it takes the time of --base's, and the checkout's does not, the lock is what
differs, and where it takes the checkout's, the compiler, the library or the
rest of the runtime. Only the lock is the ref's: the library calls what the
checkout's runtime defines, which an older runtime/ may not.

'process-pipe' runs cat: on Windows its processor time is the benchmark's
alone, elsewhere cat's too.

SABLE names the `sable` that builds the sides (else
tools/sable_executable.py's). A system without a way to choose processors
(macOS) has 'pipe' on all of them alone.
"""

import argparse
import ctypes
import os
import pathlib
import platform
import re
import shutil
import statistics
import subprocess
import sys
import tempfile
import time

try:
    import resource
except ImportError:  # Windows
    resource = None

ROOT = pathlib.Path(__file__).resolve().parent.parent.parent
sys.path[:0] = [str(ROOT / "tools"), str(ROOT / "tools" / "bench")]

import compare  # noqa: E402
import git_environment  # noqa: E402
import sable_executable  # noqa: E402

git_environment.leave_repository()

WINDOWS = os.name == "nt"
ARM = platform.machine().lower() in ("arm64", "aarch64")
EXE = ".exe" if WINDOWS else ""

# The benchmark, its case, where it runs, and how many turns: some tenths of a second.
CASES = [
    ("mutex-threads", "MutexThreads.measure(2)", "all", 10),
    ("mutex-threads", "MutexThreads.measure(8)", "all", 10),
    ("mutex-threads", "MutexThreads.measure(100)", "all", 10),
    ("pipe", "PipeBench.measure", "one core", 30),
    ("pipe", "PipeBench.measure", "two cores", 30),
    ("pipe", "PipeBench.measure", "all", 30),
    ("channel", "ChannelBench.measure", "all", 20),
    ("channel-bounded", "ChannelBoundedBench.measure", "all", 20),
    ("rw-lock", "RwLockBench.measure", "all", 10),
    ("os-pipe", "OsPipeBench.measure", "all", 5),
    ("process-pipe", "ProcessPipeBench.measure", "all", 3),
]

NUMBERS = re.compile(r"enum \{ LOCK_SPINS = \d+, LOCK_FIRST_PAUSES = (\d+), LOCK_MOST_PAUSES = \d+, LOCK_YIELDS_FROM = \d+ \};")


def variant(numbers, into):
    """A copy of lib/ and runtime/ whose locks wait as 'numbers' says."""
    looks, pauses, yields = numbers
    for part in ("lib", "runtime"):
        shutil.copytree(ROOT / part, into / part)

    path = into / "runtime" / "locks.c"
    text = path.read_text(encoding="utf-8")
    found = list(NUMBERS.finditer(text))
    if len(found) != 2:
        sys.exit(f"locks.py: runtime/locks.c has {len(found)} lines of the lock's numbers, not ARM's and the others'")

    line = found[0 if ARM else 1]
    changed = f"enum {{ LOCK_SPINS = {looks}, LOCK_FIRST_PAUSES = {line[1]}, LOCK_MOST_PAUSES = {pauses}, LOCK_YIELDS_FROM = {yields} }};"
    path.write_text(text[: line.start()] + changed + text[line.end() :], encoding="utf-8", newline="\n")
    return into


def runtime_of(ref, into):
    """A copy of lib/ and runtime/, with the runtime/locks.c that 'ref' has."""
    for part in ("lib", "runtime"):
        shutil.copytree(ROOT / part, into / part)

    lock = subprocess.run(["git", "-C", str(ROOT), "show", f"{ref}:runtime/locks.c"], capture_output=True, check=False)
    if lock.returncode != 0:
        sys.exit(f"locks.py: git has no runtime/locks.c of '{ref}':\n{lock.stderr.decode(errors='replace')}")

    (into / "runtime" / "locks.c").write_bytes(lock.stdout)
    return into


def build(sable, source, into):
    environment = dict(os.environ)
    environment.pop("SABLE_LIBRARY_SOURCE", None)
    if source is not None:
        environment["SABLE_LIBRARY_SOURCE"] = str(source)

    into.mkdir(parents=True)
    for benchmark in dict.fromkeys(case[0] for case in CASES):
        command = [sable, "-j", "2", "bench", str(ROOT / "benchmarks" / "library" / benchmark), compare.harness_option(sable), str(into / (benchmark + EXE))]
        done = subprocess.run(command, env=environment, capture_output=True, text=True, encoding="utf-8", errors="replace")
        if done.returncode != 0:
            sys.exit(f"locks.py: {benchmark} does not build with {sable}:\n{done.stdout}{done.stderr}")


def cores():
    """The processors this may run on, by the core they are threads of."""
    if hasattr(os, "sched_getaffinity"):
        found = {}
        for processor in sorted(os.sched_getaffinity(0)):
            topology = pathlib.Path(f"/sys/devices/system/cpu/cpu{processor}/topology/thread_siblings_list")
            core = topology.read_text(encoding="utf-8").strip() if topology.exists() else str(processor)
            found.setdefault(core, []).append(processor)

        return list(found.values())

    if WINDOWS:

        class Information(ctypes.Structure):
            _fields_ = [("mask", ctypes.c_size_t), ("relationship", ctypes.c_int), ("rest", ctypes.c_ulonglong * 2)]

        size = ctypes.c_ulong(0)
        kernel = ctypes.windll.kernel32
        kernel.GetLogicalProcessorInformation(None, ctypes.byref(size))
        all_of_them = (Information * (size.value // ctypes.sizeof(Information)))()
        if kernel.GetLogicalProcessorInformation(all_of_them, ctypes.byref(size)):
            return [[bit for bit in range(64) if each.mask >> bit & 1] for each in all_of_them if each.relationship == 0]

    return []


def processors(where):
    """The processors a case is given: None for all, [] where there are none such."""
    if where == "all":
        return None

    found = cores()
    if where == "one core":
        return next((core[:2] for core in found if len(core) > 1), [])

    return [core[0] for core in found[:2]] if len(found) > 1 else []


def started(command, environment, chosen):
    if WINDOWS:
        kernel = ctypes.windll.kernel32
        kernel.GetCurrentProcess.restype = ctypes.c_void_p
        kernel.SetProcessAffinityMask.argtypes = [ctypes.c_void_p, ctypes.c_size_t]
        kernel.GetProcessAffinityMask.argtypes = [ctypes.c_void_p] + [ctypes.POINTER(ctypes.c_size_t)] * 2
        mine, every = ctypes.c_size_t(), ctypes.c_size_t()
        kernel.GetProcessAffinityMask(kernel.GetCurrentProcess(), ctypes.byref(mine), ctypes.byref(every))
        if chosen is not None:
            kernel.SetProcessAffinityMask(kernel.GetCurrentProcess(), sum(1 << each for each in chosen))

        try:
            return subprocess.Popen(command, env=environment, stdout=subprocess.PIPE, stderr=subprocess.PIPE)  # inherits them
        finally:
            kernel.SetProcessAffinityMask(kernel.GetCurrentProcess(), mine.value)

    settle = None if chosen is None else lambda: os.sched_setaffinity(0, chosen)
    return subprocess.Popen(command, env=environment, stdout=subprocess.PIPE, stderr=subprocess.PIPE, preexec_fn=settle)


def spent():
    """The processor time, in seconds, of the processes waited for so far."""
    if resource is None:
        return 0.0

    children = resource.getrusage(resource.RUSAGE_CHILDREN)
    return children.ru_utime + children.ru_stime


def run(program, case, turns, chosen):
    """Processor time, in milliseconds (on Windows, whose times are counted in
    ticks of 15.6, millions of cycles), elapsed milliseconds, and how often a
    lock was found held and slept for."""
    command = [str(program), "--exact", case, "--in-process", "--samples", str(turns), "--sample-ms", "0.000001", "--warm-up-ms", "0"]
    environment = dict(os.environ, SABLE_STATS="1")
    before, start = spent(), time.monotonic()
    process = started(command, environment, chosen)
    out, errors = process.communicate(timeout=600)
    elapsed = (time.monotonic() - start) * 1000
    if process.returncode != 0:
        sys.exit(f"locks.py: {case} ends with {process.returncode}:\n{out.decode(errors='replace')}{errors.decode(errors='replace')}")

    if WINDOWS:
        cycles = ctypes.c_ulonglong()
        ctypes.windll.kernel32.QueryProcessCycleTime(ctypes.c_void_p(int(process._handle)), ctypes.byref(cycles))
        processor = cycles.value / 1e6
    else:
        processor = (spent() - before) * 1000

    counts = re.search(rb"locks found held (\d+), slept for (\d+)", errors)
    return processor, elapsed, int(counts[1]), int(counts[2])


def quartiles(values):
    ordered = sorted(values)
    return ordered[round((len(ordered) - 1) / 4)], statistics.median(ordered), ordered[round((len(ordered) - 1) * 3 / 4)]


def processor_name():
    if pathlib.Path("/proc/cpuinfo").exists():
        found = re.search(r"model name\s*: (.*)", pathlib.Path("/proc/cpuinfo").read_text(encoding="utf-8"))
        if found:
            return found[1]

    if sys.platform == "darwin":
        return subprocess.run(["sysctl", "-n", "machdep.cpu.brand_string"], capture_output=True, text=True, encoding="utf-8").stdout.strip()

    return platform.processor()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base")
    parser.add_argument("--side", action="append", default=[])
    parser.add_argument("--runtime", action="append", default=[])
    parser.add_argument("--rounds", type=int, default=15)
    parser.add_argument("--markdown")
    options = parser.parse_args()
    for side in options.side:
        if not re.fullmatch(r"\d+-\d+-\d+", side):
            parser.error(f"--side takes LOOKS-PAUSES-YIELDS, as 14-256-16, not '{side}'")

    sable = str(pathlib.Path(sable_executable.sable("Release")).resolve())
    with tempfile.TemporaryDirectory(prefix="sable-locks-", ignore_cleanup_errors=True) as directory:
        work = pathlib.Path(directory)
        programs = {}
        if options.base:
            build(options.base, None, work / "base")
            programs["base"] = work / "base"

        build(sable, ROOT, work / "this")
        programs["this"] = programs["again"] = work / "this"
        for side in options.side:
            build(sable, variant(side.split("-"), work / f"source-{side}"), work / side)
            programs[side] = work / side

        for number, ref in enumerate(options.runtime):
            into = work / f"runtime-{number}"
            build(sable, runtime_of(ref, work / f"source-runtime-{number}"), into)
            programs[f"lock of {ref}"] = into

        unit = "Mcycles" if WINDOWS else "ms"
        lines = [
            f"### Locks: {processor_name()}, {os.cpu_count()} processors, {platform.system()}",
            "",
            f"| benchmark | processors | side | {unit} | over {next(iter(programs))} | quartiles | elapsed ms | held | slept |",
            "|:--|:--|:--|--:|--:|:--|--:|--:|--:|",
        ]
        print("\n".join(lines), flush=True)
        for benchmark, case, where, turns in CASES:
            chosen = processors(where)
            if chosen == []:
                continue

            got = {side: [] for side in programs}
            for number in range(options.rounds):
                for side in list(programs)[:: 1 if number % 2 == 0 else -1]:
                    got[side].append(run(programs[side] / (benchmark + EXE), case, turns, chosen))

            first = next(iter(got.values()))
            for side, rows in got.items():
                low, middle, high = quartiles([row[0] / other[0] for row, other in zip(rows, first)])
                processor, elapsed, held, slept = (statistics.median(column) for column in zip(*rows))
                name = benchmark + (case[case.index("(") :] if "(" in case else "")
                placed = where if chosen is None else f"{where} ({', '.join(map(str, chosen))})"
                line = f"| {name} | {placed} | {side} | {processor:.0f} | {middle:.2f} | {low:.2f}–{high:.2f} | {elapsed:.0f} | {held:.0f} | {slept:.0f} |"
                lines.append(line)
                print(line, flush=True)

        if options.markdown:
            with open(options.markdown, "a", encoding="utf-8", newline="\n") as file:
                file.write("\n".join(lines) + "\n")


if __name__ == "__main__":
    main()
