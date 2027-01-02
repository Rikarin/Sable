#!/usr/bin/env python3
"""Sable against .NET, Rust, C and Go, where each has an equal.

    tools/bench/compare.py [--samples N] [--warm-up-ms N] [--sample-ms N] [--budget-ms N]
                           [--markdown FILE] [--require LANGUAGES] [--timeout SECONDS] [name ...]

A benchmark is a folder, benchmarks/<set>/<name>, with <name>.sb and the
ports there are of it: <name>.cs, <name>.rs, <name>.c and <name>.go. The sets are
'library', the standard library's types and functions, each ported where a
language's own standard library has an equal, and 'programs', the language.

Sable's numbers are 'sable bench's: each folder's @bench functions, built as
a harness, whose JSON is read; a @bench(arguments:) function is a benchmark
for each of its cases, and a port is asked for each by the same
name. The ports measure themselves the same way (benchmarks/README.md): in a
process of its own, warmed up, as many iterations to a sample as it takes to
last --sample-ms, and --samples of them, or as many as --budget-ms allows
once there are five. What is compared is an operation, the work without the
making of its input, in processor time, the median of the samples: that of
every thread and of the processes waited for, as it is less at the mercy of
what else the machine does, and what a program costs. (.NET's has its
collector's and its JIT's threads' in it, as they are its cost.)

What an operation allocates is a table of its own: of every thread, the bytes
and how many allocations, of which .NET says the bytes alone. Rust's and C's are
counted by a build of the port apart, so that no time has the counting in it;
Go's by its runtime (runtime.ReadMemStats), in a run of its own.

A program's whole process is a table of its own: its start-up (programs/startup,
which does nothing), and each of 'programs' run once, start to end, cold.

A folder that does not build, or is in the old format, is left out and
reported as a failure, and the rest go on. So is what has not ended after
--timeout seconds (600), a build or a program measured: it is stopped, with
all it started, and its row says 'timed out'.

A benchmark without a port in a language is a dash in its column: one of
'library' may have none, its time there to be seen. Ports must compute what
the Sable program does; one that computes something else, or does not build
or run, is reported in the tables and fails the script, after the rest have
run. One that says the system has not what it measures (.NET's ML-KEM and
ML-DSA without an OpenSSL that has them) is left out, with a line under the
tables, and fails nothing. Being slower never does. Rust and C trap on integer overflow and check
bounds, as Sable does; Go checks bounds but wraps on overflow.

A name is 'map-int', or 'library/sort' where two sets have one. SABLE names
the `sable` to use (else tools/sable_executable.py's); RUSTC, CC and GO the other
compilers. A compiler that is not there leaves its column empty, unless
--require (a comma-separated list: dotnet,rust,c,go) has it. --markdown appends
the tables to a file, as for $GITHUB_STEP_SUMMARY.

Branch over base
----------------

    tools/bench/compare.py --base SABLE [--base-ref REF] [--base-env NAME=VALUE ...]
                           [--time-ab reached|all|none] [--allow FILE]
                           [--instructions-tolerance PERCENT] [--cachegrind NAMES]
                           [--size-tolerance PERCENT]
                           [--shard I/N] [--markdown FILE] [--timeout SECONDS] [name ...]

compares Sable's benchmarks as this checkout's compiler (SABLE's) builds them
with what another compiler, the base's, makes of the same sources, on this
machine, and nothing else (no ports, no absolute tables). Each folder is built
as a program of its own on each side, as for the tables: in a program of
several, a benchmark's code depends on the others. The base compiler runs without SABLE_LIBRARY_SOURCE, so with the
library it embeds, unless --base-env gives it one (a lib/ change alone: one
compiler, two checkouts).

- Counts, of every benchmark: each side run once, briefly (one iteration to
  size a sample, one sample of one, one counted, one with --counters), both
  launched by the branch's harness in turn. Allocations, bytes, retains and
  releases are exact: any increase fails, unless --allow's file
  (benchmarks/allowed-increases.tsv) lists it with a reason. A line the file
  has at --base-ref too allows nothing, and is named, as is one that was not
  needed. Instructions, where `sable bench --counters` gives them (macOS;
  Linux with perf counters), fail beyond --instructions-tolerance percent (default 1). Counts
  that differ are taken twice more on each side; a counter a side's own runs
  disagree on is unsteady (a benchmark of threads): shown, not held to.
- Time, of the benchmarks the change can reach since --base-ref (default:
  the merge base with origin/master; tools/affected-tests.py --benchmarks)
  and of those whose counts moved; of all with --time-ab all. The two sides
  alternated over three launches each, five samples a launch, 200 ms of
  warm-up, processor time: the ratio of the medians, branch over base, and
  its spread, the lower quartiles' ratio to the upper's. Flagged only when
  the two sides' middle halves do not overlap, and then as 'placement' where
  both execute the same instructions (within 0.1%) and count the same: the
  same work, at other addresses (benchmarks/README.md); a time never fails.
- --cachegrind (folder or benchmark names, or 'all'): the instructions of the
  same brief run under valgrind's cachegrind, the whole process with its
  start-up, the same on any machine; held to the tolerance too.

- Size of the programs the compilers make (tools/bench/sizes.py): of a few
  programs, for Linux, Windows and wasm32, built unoptimized with debug
  information and optimized: the code, the data, the debug information and the
  rest, exact on any machine. A part that grew by more than --size-tolerance
  percent (default 1) fails, with the sections and the kinds of symbol that
  grew named, unless --allow's file lists it. The names 'size' and
  'size/hello' are all of them and one; 'size/shared', a program on shared
  libraries, first builds the whole standard library as one: minutes, and
  gigabytes of memory.

Exits 1 when a count or a size rose unlisted, when a benchmark does not build
or run on the branch, or not on the base though the change did not touch it,
and when nothing was compared.
"""

import argparse
import concurrent.futures
import contextlib
import importlib.util
import json
import math
import os
import pathlib
import platform
import re
import shutil
import statistics
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path += [str(ROOT / "tools"), str(ROOT / "tools" / "bench")]
import process_tree  # noqa: E402
import sable_executable  # noqa: E402
import sizes  # noqa: E402
BENCHMARKS = ROOT / "benchmarks"
DOTNET = BENCHMARKS / "support" / "dotnet"
GO_SUPPORT = BENCHMARKS / "support" / "go" / "bench.go"
LANGUAGES = {"dotnet": ".NET", "rust": "Rust", "c": "C", "go": "Go"}
SETS = {"library": "Standard library", "programs": "Programs"}
WHOLE_RUNS = 7
# Under this, an allocated size is mostly the line a benchmark returns.
LEAST_BYTES = 1024
# The seconds a build or a program measured may take (--timeout).
limit = 600


class Failure(Exception):
    """What went wrong with one side of a benchmark, as the table has it."""


def timed_out(command, error):
    """Says what did not end, and what it wrote until then; the Failure of its row."""
    said = "".join(text.decode("utf-8", errors="replace") for text in (error.stdout, error.stderr) if text)
    print(f"stopped after {error.timeout:g} seconds: {' '.join(map(str, command))}\n{said}", file=sys.stderr)
    return Failure("timed out")


def run_quietly(command, cwd):
    """Runs a program whose output is not read: the program, which has ended."""
    child = process_tree.Program(command, cwd=cwd, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL)
    try:
        child.wait(timeout=limit)
    except subprocess.TimeoutExpired as error:
        child.end()
        raise timed_out(command, error) from None
    except BaseException:
        child.end()
        raise
    child.leave()
    return child


if sys.platform == "win32":
    import ctypes
    from ctypes import wintypes

    _kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    _kernel32.GetProcessTimes.argtypes = [wintypes.HANDLE, *[ctypes.POINTER(wintypes.FILETIME)] * 4]
    _kernel32.GetProcessTimes.restype = wintypes.BOOL

    def run_timed(command, cwd):
        """The child's exit code and processor milliseconds, user and kernel: Windows has no
        getrusage, so its times are asked of its handle, which Popen keeps open after the wait."""
        child = run_quietly(command, cwd)
        created, exited, kernel, user = (wintypes.FILETIME() for _ in range(4))
        if not _kernel32.GetProcessTimes(int(child._handle), *(ctypes.byref(t) for t in (created, exited, kernel, user))):
            raise ctypes.WinError(ctypes.get_last_error())
        # In units of 100 ns, though counted by the scheduler's tick (15.6 ms by default).
        ticks = sum((t.dwHighDateTime << 32) | t.dwLowDateTime for t in (kernel, user))
        return child.returncode, ticks / 10_000

else:
    import resource

    def run_timed(command, cwd):
        """The child's exit code and processor milliseconds, user and system, as getrusage counts the children waited for."""
        before = resource.getrusage(resource.RUSAGE_CHILDREN)
        child = run_quietly(command, cwd)
        after = resource.getrusage(resource.RUSAGE_CHILDREN)
        return child.returncode, (after.ru_utime + after.ru_stime - before.ru_utime - before.ru_stime) * 1000


def build_dotnet(project, directory, name):
    command = ["dotnet", "build", str(project), "-c", "Release", "-o", str(directory), "-v", "quiet", "-nologo"]
    try:
        code = run_quietly(command, None).returncode
    except Failure as failure:
        sys.exit(f"the .NET ports' build {failure}")
    if code != 0:
        sys.exit(f"the .NET ports do not build ({code})")
    return directory / name


def run_command(command, cwd=None, env=None):
    """The program's subprocess.CompletedProcess, its output as text. One that
    fails is a subprocess.CalledProcessError, one that is stopped a Failure."""
    command = [str(part) for part in command]
    try:
        done = process_tree.run(command, limit, cwd=cwd, env=env)
    except subprocess.TimeoutExpired as error:
        raise timed_out(command, error) from None
    out, errors = (text.decode("utf-8", errors="replace").replace("\r\n", "\n") for text in (done.stdout, done.stderr))
    if done.returncode != 0:
        raise subprocess.CalledProcessError(done.returncode, command, out, errors)
    return subprocess.CompletedProcess(command, 0, out, errors)


@contextlib.contextmanager
def builders(jobs):
    """Threads that build. Where the script is interrupted, what they run is stopped, not waited for."""
    with concurrent.futures.ThreadPoolExecutor(jobs) as pool:
        try:
            yield pool
        except KeyboardInterrupt:
            pool.shutdown(wait=False, cancel_futures=True)
            process_tree.stop()
            raise


class Unsupported(Exception):
    """What a port measures and this system has not, as the port says it."""


class Benchmark:
    """One Sable benchmark, or a case of one, and the ports there are of it."""

    def __init__(self, folder, case="", harness_name="", harness=None, has_wall=False):
        self.group, self.folder, self.case = folder.parent.name, folder, case
        self.harness_name, self.harness = harness_name, harness
        # 'aes-gcm(64, 100000)', as the harness names a case.
        self.name = folder.name + case
        self.ports = {}
        for language, extension in (("dotnet", "cs"), ("rust", "rs"), ("c", "c"), ("go", "go")):
            port = folder / f"{folder.name}.{extension}"
            self.ports[language] = port if port.exists() else None
        self.ns = {}  # language -> processor nanoseconds an operation
        self.has_wall = has_wall  # tagged "wall": the time it takes is of interest too
        self.wall = {}  # language -> nanoseconds an operation by the clock
        self.bytes = {}  # language -> bytes an operation allocates
        self.allocations = {}  # language -> how many allocations those are
        self.whole = {}  # language -> processor milliseconds of the whole process
        self.errors = {}  # language -> what went wrong
        self.unsupported = {}  # language -> what its port needs and this system has not

    def unmeasured(self):
        """The languages whose time is less than the system can tell, each with which time."""
        for what, times in (("an operation", self.ns), ("the whole process", self.whole)):
            for language, time in times.items():
                if time is None:
                    yield language, f"the processor time of {what} is less than the step this system counts it in"

    @property
    def key(self):
        return f"{self.group}/{self.name}"

    @property
    def title(self):
        return self.name.replace('"', "")


def version(command, line=0):
    result = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace")
    return result.stdout.splitlines()[line].strip() if result.returncode == 0 and result.stdout else "?"


def machine():
    name = platform.processor() or platform.machine()
    try:
        with open("/proc/cpuinfo", encoding="utf-8", errors="replace") as cpus:
            name = next((line.split(":", 1)[1].strip() for line in cpus if line.startswith("model name")), name)
    except OSError:
        if sys.platform == "darwin":
            name = version(["sysctl", "-n", "machdep.cpu.brand_string"])
    return f"{name}, {os.cpu_count()} cores, {platform.system()} {platform.machine()}"


def harness_option(sable):
    """How the compiler is told where to write a harness: 0.29's and those before say '--harness-out', which a base's may be."""
    helped = subprocess.run([str(sable), "bench", "--help"], cwd=ROOT, capture_output=True, text=True, encoding="utf-8", errors="replace", check=False)
    return "--harness-out" if "--harness-out" in helped.stdout else "--output"


def build_harness(sable, scratch, folder):
    """The folder's harness, and the benchmarks it describes: a program of its own, as what the optimizer makes of one depends on what else it has in it."""
    harness = scratch / f"{folder.parent.name}-{folder.name}-harness"
    run_command([sable, "bench", folder, harness_option(sable), harness], cwd=ROOT)
    benchmarks = []
    for line in run_command([harness, "--describe"]).stdout.splitlines():
        name, *_, tags = line.split("\t")
        if name != "filtered out":
            paren = name.find("(")
            benchmarks.append(Benchmark(folder, name[paren:] if paren >= 0 else "", name, harness, "wall" in tags.split(",")))
    return benchmarks


def unescaped(text):
    """The text a port's `check` line says, its `\\n`, `\\t` and `\\\\` undone in one pass."""
    return re.sub(r"\\(.)", lambda m: {"n": "\n", "t": "\t"}.get(m[1], m[1]), text)


class Runner:
    def __init__(self, tools, scratch, arguments):
        self.tools, self.scratch = tools, scratch
        self.options = [
            "--samples", arguments.samples, "--warm-up-ms", arguments.warm_up_ms, "--sample-ms", arguments.sample_ms, "--budget-ms", arguments.budget_ms,
        ]
        self.built = {}

    def sable(self, benchmark):
        out = self.scratch / "sable.json"
        run_command([benchmark.harness, "--exact", benchmark.harness_name, "--json", out, "--metric", "processor", *self.options], cwd=self.scratch)
        (result,) = json.loads(out.read_text(encoding="utf-8"))["benchmarks"]
        # Raw memory (NativeMemory) is counted apart by the harness, and is in Sable's bytes and count here.
        allocated = result["allocatedBytes"] + result.get("nativeBytes", 0), result["allocations"] + result.get("nativeAllocations", 0)
        return result["processor"], result["wall"], allocated, result["check"]

    def executable(self, benchmark, language, counting=False):
        """The port's command, or that of it which counts: built the first time, as every case of it is one executable."""
        if language == "dotnet":
            return [self.tools["dotnet"], benchmark.key]
        # Go's runtime counts what it allocates: the one build does both.
        counting = counting and language != "go"
        path = self.scratch / f"{benchmark.group}-{benchmark.folder.name}-{language}{'-counting' if counting else ''}"
        if language == "sable":
            command = [self.tools["sable"], "build", benchmark.folder / f"{benchmark.folder.name}.sb", "-o", path]
        elif language == "rust":
            command = [self.tools["rust"], "--edition", "2021", "-C", "opt-level=3", "-C", "overflow-checks=on", "-A", "warnings", *(["--cfg", "bench_count"] if counting else []), benchmark.ports["rust"], "-o", path]
        elif language == "go":
            # The port and its harness, as files: no module is needed, but Go
            # builds named files of one directory only, so both are copied
            # into one of their own.
            sources = self.scratch / f"{path.name}-source"
            files = [sources / file.name for file in (benchmark.ports["go"], GO_SUPPORT)]
            if path not in self.built:
                sources.mkdir(exist_ok=True)
                for file, copy in zip((benchmark.ports["go"], GO_SUPPORT), files):
                    shutil.copyfile(file, copy)
            command = [self.tools["go"], "build", "-o", path, *files]
        else:
            # Math and threads are the C library's own on Windows, which has no m.lib to link.
            posix = sys.platform != "win32"
            command = [self.tools["c"], "-O2", *(["-pthread"] if posix else []), *(["-DBENCH_COUNT"] if counting else []), benchmark.ports["c"], "-o", path, *(["-lm"] if posix else [])]
        if path not in self.built:
            run_command(command)
            self.built[path] = [path]
        return self.built[path]

    def port(self, benchmark, language):
        # A case is named to a port that is not .NET's, whose executable is
        # every case's: '--case ("random")', as the harness names it.
        case = ["--case", benchmark.case] if benchmark.case and language != "dotnet" else []
        output = run_command([*self.executable(benchmark, language), "--measure", *self.options, *case], cwd=self.scratch).stdout
        samples, walls, allocated, check = [], [], None, None
        for line in output.splitlines():
            kind, *fields = line.split("\t")
            if kind == "sample":
                iterations, wall, processor = map(float, fields)
                walls.append(wall / iterations)
                samples.append(processor / iterations)
            elif kind == "unsupported":
                raise Unsupported(fields[0])
            elif kind == "allocated":
                allocated = float(fields[0]), None
            elif kind == "check":
                check = unescaped(fields[0])
        if not samples or check is None:
            raise Failure("measured nothing")
        if language in ("rust", "c", "go"):
            output = run_command([*self.executable(benchmark, language, counting=True), "--allocations", *case], cwd=self.scratch).stdout
            allocated = next((tuple(map(float, line.split("\t")[1:])) for line in output.splitlines() if line.startswith("allocated\t")), None)
            if allocated is None:
                raise Failure("counted no allocations")
        return samples, walls, allocated, check

    def measure(self, benchmark):
        expected = None
        for language in ["sable", *LANGUAGES]:
            if language not in self.tools or (language != "sable" and benchmark.ports[language] is None):
                continue
            try:
                samples, walls, allocated, check = self.sable(benchmark) if language == "sable" else self.port(benchmark, language)
                if language == "sable":
                    expected = check
                elif check.split() != expected.split():
                    print(f"{benchmark.key}, {language}: what they compute differs\n  sable: {expected!r}\n  {language}: {check!r}", file=sys.stderr)
                    raise Failure("output differs")
            except subprocess.CalledProcessError as error:
                benchmark.errors[language] = f"failed ({error.returncode})"
                print(f"{benchmark.key}, {language}: {' '.join(map(str, error.cmd))}\n{error.stdout or ''}{error.stderr or ''}", file=sys.stderr)
                if language == "sable":
                    return
                continue
            except Unsupported as missing:
                benchmark.unsupported[language] = str(missing)
                continue
            except Failure as failure:
                benchmark.errors[language] = str(failure)
                if language == "sable":
                    return
                continue
            benchmark.ns[language] = middle(samples)
            if benchmark.has_wall:
                benchmark.wall[language] = statistics.median(walls)
            if allocated is not None:
                benchmark.bytes[language], count = allocated
                if count is not None:
                    benchmark.allocations[language] = count

    def whole(self, benchmark):
        """The programs' whole processes, each language's in turn."""
        times = {}
        commands = {}
        for language in ["sable", *LANGUAGES]:
            if language not in self.tools or (language != "sable" and benchmark.ports[language] is None):
                continue
            try:
                commands[language] = self.executable(benchmark, language)
            except subprocess.CalledProcessError as error:
                benchmark.errors.setdefault(language, f"failed ({error.returncode})")
                print(f"{benchmark.key}, {language}: {' '.join(map(str, error.cmd))}\n{error.stdout or ''}{error.stderr or ''}", file=sys.stderr)
            except Failure as failure:
                benchmark.errors.setdefault(language, str(failure))
        for _ in range(WHOLE_RUNS):
            for language, command in list(commands.items()):
                try:
                    code, milliseconds = run_timed([str(part) for part in command], self.scratch)
                except Failure as failure:
                    # Not once more: each run would take as long.
                    benchmark.errors.setdefault(language, str(failure))
                    del commands[language]
                    continue
                if code != 0:
                    benchmark.errors.setdefault(language, f"failed ({code})")
                    continue
                times.setdefault(language, []).append(milliseconds)
        benchmark.whole = {language: middle(each) for language, each in times.items()}


def middle(times):
    """Their median, or None where that is 0. No work takes no processor time:
    the system then counts it in steps longer than what was timed (Windows'
    are of 15.6 ms), and says 0 of most of the runs or of them all."""
    return statistics.median(times) or None


def duration(ns):
    for scale, unit in ((1e9, "s"), (1e6, "ms"), (1e3, "µs")):
        if ns >= scale:
            return f"{ns / scale:.3g} {unit}" if ns / scale < 100 else f"{ns / scale:.0f} {unit}"
    return f"{ns:.3g} ns"


def size(count):
    for scale, unit in ((1 << 30, "GB"), (1 << 20, "MB"), (1 << 10, "KB")):
        if count >= scale:
            return f"{count / scale:.3g} {unit}" if count / scale < 100 else f"{count / scale:.0f} {unit}"
    return f"{count:.0f} B"


def count(number):
    for scale, unit in ((1e9, "G"), (1e6, "M"), (1e3, "k")):
        if number >= scale:
            return f"{number / scale:.3g}{unit}" if number / scale < 100 else f"{number / scale:.0f}{unit}"
    return f"{number:.3g}" if number < 100 else f"{number:.0f}"


def ratio(values, language):
    if values.get("sable") is not None and (values.get(language) or 0) > 0:
        return values["sable"] / values[language]
    return None


def table(benchmarks, languages, values, show, columns, extra=(), least=0):
    """Header, then a row a benchmark, then the geometric mean of each ratio.

    'values' gives a benchmark's of each language, and 'show' writes one;
    'extra' is columns more at the end, each a title and what gives its cell.
    The means are of the ratios of values over 'least'.
    """
    rows = [["benchmark", f"Sable{columns}", *(f"{LANGUAGES[x]}{columns}" for x in languages), *(f"vs {LANGUAGES[x]}" for x in languages), *(title for title, _ in extra)]]
    best = []
    for benchmark in benchmarks:
        each = values(benchmark)
        row = [benchmark.title]
        for language in ["sable", *languages]:
            if language not in each:
                row.append(benchmark.errors.get(language, "—"))
            else:
                row.append("not measured" if each[language] is None else show(each[language]))
        for language in languages:
            value = ratio(each, language)
            row.append("—" if value is None else f"{value:.2f}×")
        row += [cell(benchmark) for _, cell in extra]
        rows.append(row)
        ordered = ["sable", *languages]
        known = [value for value in each.values() if value is not None]
        fastest = min(known) if len(known) > 1 else None
        best.append([i + 1 for i, language in enumerate(ordered) if fastest is not None and each.get(language) == fastest])
    means = ["geometric mean", *[""] * (1 + len(languages))]
    for language in languages:
        each = [values(benchmark) for benchmark in benchmarks]
        ratios = [value for v in each if (value := ratio(v, language)) and min(v["sable"], v[language]) > least]
        means.append(f"{math.exp(sum(map(math.log, ratios)) / len(ratios)):.2f}× of {len(ratios)}" if ratios else "—")
    rows.append(means + [""] * len(extra))
    return rows, best


def text(rows):
    widths = [max(len(row[i]) for row in rows) for i in range(len(rows[0]))]
    return "\n".join("  ".join(c.ljust(w) if i == 0 else c.rjust(w) for i, (c, w) in enumerate(zip(row, widths))) for row in rows)


def markdown(rows, best):
    header, *body, means = rows
    lines = ["| " + " | ".join(header) + " |", "|:--" + "|--:" * (len(header) - 1) + "|"]
    for row, fastest in zip(body, best):
        cells = [f"**{c}**" if i in fastest else c for i, c in enumerate(row)]
        lines.append("| " + " | ".join(cells) + " |")
    lines.append("| " + " | ".join(f"**{c}**" if c else "" for c in means) + " |")
    return "\n".join(lines)


# Branch over base (the module's doc says what it does).

GATED = ("allocations", "bytes", "retains", "releases")
# A run as brief as the harness allows: an iteration that sizes a sample (at
# one), no warm-up, one sample, then one counted and one with counters.
BRIEF = ["--samples", "1", "--sample-ms", "0.000001", "--warm-up-ms", "0"]
SAME_WORK = 0.1  # percent the instructions of two sides that do the same may differ by
AB_LAUNCHES, AB_SAMPLES, AB_WARM_UP_MS = 3, 5, 200
ALLOWED_FORM = "benchmark<TAB>counter<TAB>reason"


def affected_tests():
    """tools/affected-tests.py, whose name is not a module's: its benchmarks_for."""
    spec = importlib.util.spec_from_file_location("affected_tests", ROOT / "tools" / "affected-tests.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def read_allowed(path):
    """{(benchmark, counter): reason}. A line is a benchmark ('library/map-int'
    for every case of it, or one case, 'library/aes-cbc(64, 100000)'), a
    counter (allocations, bytes, retains, releases, instructions, or * for
    all) and why, separated by tabs; '#' starts a comment. Of a program's
    size, 'size/shop(linux -O2)', 'size/shop' or 'size' for every program,
    the counter is code, data, debug or other."""
    return parse_allowed(path.read_text(encoding="utf-8"), path) if path.exists() else {}


def parse_allowed(text, path):
    allowed = {}
    for number, line in enumerate(text.splitlines(), 1):
        if not line.strip() or line.startswith("#"):
            continue
        fields = line.split("\t")
        counters = sizes.GROUPS if fields[0].split("/")[0] == "size" else (*GATED, "instructions")
        if len(fields) != 3 or not fields[2].strip() or fields[1] not in (*counters, "*"):
            raise SystemExit(f"{path}:{number}: not '{ALLOWED_FORM}' (a counter is one of {', '.join(counters)} or *)")
        allowed[(fields[0], fields[1])] = fields[2].strip()
    return allowed


class Allowed:
    """The rises --allow's file lists, for one run. A line is for the change
    that needs it (#4203): one the file had at the base, word for word, is of a
    change the base has, and excuses nothing."""

    def __init__(self, path, base_ref):
        lines = read_allowed(path)
        before = allowed_at(path, base_ref)
        self.old = {key: why for key, why in lines.items() if before.get(key) == why}
        self.lines = {key: why for key, why in lines.items() if key not in self.old}
        self.used = set()

    def reason(self, keys, counter):
        """Why the counter of what `keys` name may rise, or None."""
        for key in keys:
            for each in (counter, "*"):
                if (key, each) in self.lines:
                    self.used.add((key, each))
                    return self.lines[(key, each)]
        return None

    def report(self, compared):
        """The page's lines on what is to be taken out of the file: of what
        this run compared, by `compared`, {key: the counters it had}."""
        def of(lines):
            return [(key, counter) for key, counter in lines if counter in compared.get(key, ())]

        def said(each):
            return f"- `{each[0]}`, {each[1]}: {(self.old | self.lines)[each]}"

        page = []
        if old := of(self.old):
            page += ["", "### Lines of the base", "", *map(said, old), "",
                     "They were in `benchmarks/allowed-increases.tsv` at the base, so what they allowed is in it: they allow nothing here, and are to be removed."]
        if unused := [each for each in of(self.lines) if each not in self.used]:
            page += ["", "### Lines not needed", "", *map(said, unused), "",
                     "`benchmarks/allowed-increases.tsv` lists them, and nothing this run compared rose by them: they are to be removed."]
        return page


def allowed_at(path, ref):
    """read_allowed of the file as it was at a commit: nothing where it was not there, or is no file of the repository."""
    try:
        name = path.resolve().relative_to(ROOT).as_posix()
    except ValueError:
        return {}
    if ref is None:
        return {}
    git = ["git", "-C", str(ROOT)]
    if not subprocess.run([*git, "ls-tree", "--name-only", ref, "--", name], check=True, capture_output=True).stdout.strip():
        return {}
    return parse_allowed(subprocess.run([*git, "show", f"{ref}:{name}"], check=True, capture_output=True).stdout.decode("utf-8"), f"{ref}:{name}")


class Pair:
    """One benchmark on the two sides: its harnesses, counts and times."""

    def __init__(self, benchmark, base_harness, branch_harness):
        self.benchmark = benchmark
        self.harnesses = {"base": base_harness, "branch": branch_harness}
        self.counts = {"base": [], "branch": []}  # side -> runs, each {counter: value}
        self.times = {}  # side -> processor nanoseconds an operation, each sample
        self.cachegrind = {}  # side -> instructions
        self.unsteady = set()  # counters a side's own runs disagree on
        self.verdicts = {}  # counter -> ("fail" | "allowed", why)
        self.failed = None
        self.flag = ""

    @property
    def keys(self):
        """What a line of allowed-increases.tsv may name it by."""
        return self.benchmark.key, f"{self.benchmark.group}/{self.benchmark.folder.name}"


def counted(result):
    return {
        "allocations": result["allocations"] + result.get("nativeAllocations", 0),
        "bytes": result["allocatedBytes"] + result.get("nativeBytes", 0),
        "retains": result["retains"],
        "releases": result["releases"],
        "instructions": result.get("instructions"),
    }


def run_both(pair, scratch, options):
    """Both sides, launched in turn by the branch's harness ('--job name<TAB>program', as `sable bench --job` gives it)."""
    out = scratch / "base-branch.json"
    jobs = [part for side in ("base", "branch") for part in ("--job", f"{side}\t{pair.harnesses[side]}")]
    run_command([pair.harnesses["branch"], "--exact", pair.benchmark.harness_name, *jobs, *options, "--json", out], cwd=scratch)
    results = {r["job"]: r for r in json.loads(out.read_text(encoding="utf-8"))["benchmarks"]}
    if set(results) != {"base", "branch"}:
        raise Failure(f"measured on {', '.join(sorted(results)) or 'neither side'}")
    return results


def count_both(pair, scratch):
    results = run_both(pair, scratch, ["--launches", "1", *BRIEF, "--counters"])
    for side in ("base", "branch"):
        pair.counts[side].append(counted(results[side]))


def beyond(before, after, tolerance):
    return bool(before) and after is not None and (after / before - 1) * 100 > tolerance


def moved(pair, tolerance):
    """Whether the branch's first counts differ from the base's."""
    base, branch = pair.counts["base"][0], pair.counts["branch"][0]
    return any(branch[c] != base[c] for c in GATED) or beyond(base["instructions"], branch["instructions"], tolerance) or beyond(branch["instructions"], base["instructions"], tolerance)


def steadiness(pair, tolerance):
    for side in ("base", "branch"):
        runs = pair.counts[side]
        pair.unsteady |= {c for c in GATED if len({run[c] for run in runs}) > 1}
        values = [run["instructions"] for run in runs if run["instructions"]]
        if values and beyond(min(values), max(values), tolerance):
            pair.unsteady.add("instructions")


def judge(pair, allowed, tolerance):
    base, branch = pair.counts["base"][0], pair.counts["branch"][0]
    rose = [c for c in GATED if branch[c] > base[c]]
    if beyond(base["instructions"], branch["instructions"], tolerance):
        rose.append("instructions")
    if len(pair.cachegrind) == 2 and beyond(pair.cachegrind["base"], pair.cachegrind["branch"], tolerance):
        rose.append("cachegrind")
    for counter in rose:
        # Asked of an unsteady one too: its line is needed, if not by this run.
        reason = allowed.reason(pair.keys, "instructions" if counter == "cachegrind" else counter)
        if counter not in pair.unsteady:
            pair.verdicts[counter] = ("allowed", reason) if reason else ("fail", "")


def quartiles(values):
    ordered = sorted(values)
    if len(ordered) < 4:
        return ordered[0], statistics.median(ordered), ordered[-1]
    return tuple(statistics.quantiles(ordered, n=4))


def same_work(pair):
    """Whether both sides did the same: every count alike, the instructions
    within SAME_WORK percent. What then differs in time is where the code
    lies: a loop's header is a multiple of 32, so what else is in the program
    decides whether it is one of 64, and how many 64-byte lines the loop
    takes (#1153). Not where the machine gives no instructions."""
    base, branch = pair.counts["base"][0], pair.counts["branch"][0]
    if any(base[c] != branch[c] for c in GATED) or not base["instructions"] or not branch["instructions"]:
        return False
    return abs(branch["instructions"] / base["instructions"] - 1) * 100 <= SAME_WORK


def time_both(pair, scratch):
    options = ["--launches", str(AB_LAUNCHES), "--samples", str(AB_SAMPLES), "--warm-up-ms", str(AB_WARM_UP_MS), "--metric", "processor"]
    results = run_both(pair, scratch, options)
    pair.times = {side: results[side]["processor"] for side in ("base", "branch")}
    (b1, _, b3), (n1, _, n3) = quartiles(pair.times["base"]), quartiles(pair.times["branch"])
    pair.flag = "slower" if n1 > b3 else "faster" if n3 < b1 else ""
    if pair.flag and same_work(pair):
        pair.flag = f"placement ({pair.flag})"


def time_cell(pair):
    if not pair.times:
        return "—"
    (b1, b2, b3), (n1, n2, n3) = quartiles(pair.times["base"]), quartiles(pair.times["branch"])
    if not (b1 and b2 and b3):
        return "—"
    return f"{n2 / b2:.3f}× ({n1 / b3:.2f}–{n3 / b1:.2f})"


def count_cell(pair, counter, show):
    if not pair.counts["base"] or not pair.counts["branch"]:
        return "—"
    if counter == "cachegrind":
        before, after = pair.cachegrind.get("base"), pair.cachegrind.get("branch")
    else:
        before, after = pair.counts["base"][0][counter], pair.counts["branch"][0][counter]
    if before is None or after is None:
        return "—"
    if counter in ("instructions", "cachegrind"):
        cell = f"{show(after)}, {after / before:.3f}×" if before else show(after)
    else:
        cell = show(after) if before == after else f"{show(before)} → {show(after)}"
    verdict, _ = pair.verdicts.get(counter, ("", ""))
    if counter in pair.unsteady:
        return f"{cell} (unsteady)"
    return f"**{cell}**" if verdict == "fail" else f"{cell} (allowed)" if verdict == "allowed" else cell


def cachegrind_both(pair, scratch):
    """Instructions of the brief run in the harness's own process, under cachegrind (valgrind's, on the PATH)."""
    for side in ("base", "branch"):
        done = run_command(["valgrind", "--tool=cachegrind", "--cache-sim=no", f"--cachegrind-out-file={scratch / 'cachegrind.out'}",
                            pair.harnesses[side], "--exact", pair.benchmark.harness_name, "--in-process", *BRIEF], cwd=scratch)
        refs = re.search(r"I\s+refs:\s+([\d,]+)", done.stderr)
        if refs is None:
            raise Failure("cachegrind counted nothing")
        pair.cachegrind[side] = float(refs.group(1).replace(",", ""))


def build_side(sable, scratch, side, folder, environment):
    """The folder's benchmarks as one harness, by one side's compiler; None when they do not build."""
    harness = scratch / f"{side}-{folder.parent.name}-{folder.name}-harness"
    try:
        run_command([sable, "bench", folder, harness_option(sable), harness], cwd=ROOT, env=environment)
    except subprocess.CalledProcessError as error:
        print(f"the {side}'s compiler does not build {folder.parent.name}/{folder.name}:\n{error.stdout or ''}{error.stderr or ''}", file=sys.stderr)
        return None
    except Failure as failure:
        print(f"the {side}'s compiler does not build {folder.parent.name}/{folder.name}: {failure}", file=sys.stderr)
        return None
    return harness


def listing(folder, harness):
    """The folder's benchmarks in its harness: those of its module."""
    module = re.search(r"^module\s+([A-Za-z0-9_.]+)", (folder / f"{folder.name}.sb").read_text(encoding="utf-8"), re.M)
    benchmarks = []
    for line in run_command([harness, "--describe"]).stdout.splitlines():
        name, *_, tags = line.split("\t")
        if name == "filtered out" or (module and not name.startswith(module.group(1) + ".")):
            continue
        paren = name.find("(")
        benchmarks.append(Benchmark(folder, name[paren:] if paren >= 0 else "", name, harness, "wall" in tags.split(",")))
    return benchmarks


def two_sides(arguments):
    """Each side's compiler and what it runs with."""
    base_environment = {k: v for k, v in os.environ.items() if k != "SABLE_LIBRARY_SOURCE"}
    for setting in arguments.base_env:
        name, _, value = setting.partition("=")
        base_environment[name] = value
    return {"base": (arguments.base.resolve(), base_environment),
            "branch": (pathlib.Path(sable_executable.sable("Release")).resolve(), dict(os.environ))}


NOT_ON_THE_BASE = "the base does not build it, though nothing of it is new"


def sizes_over_base(arguments, names):
    """The programs' sizes, branch over base; whether one grew, or a side does not build one."""
    base_ref, changed, _ = since_base(arguments)
    allowed = Allowed(arguments.allow, base_ref)
    print(f"building {', '.join(names)} on each side, for their sizes", file=sys.stderr, flush=True)
    with tempfile.TemporaryDirectory(prefix="sable-sizes-", ignore_cleanup_errors=True) as scratch, builders(min(2, arguments.jobs)) as pool:
        found = sizes.compared(names, two_sides(arguments), pathlib.Path(scratch), allowed.reason, arguments.size_tolerance, pool)
    for program in found:
        source = sizes.PROGRAMS[program.name][0] if program.unbuilt else None
        # A program sizes.py writes itself is new where sizes.py is.
        if source and not {"tools/bench/sizes.py", *([] if callable(source) else [f"examples/{source}"])} & set(changed):
            program.failed, program.broken = NOT_ON_THE_BASE, True
    page, failing = sizes.report(found, arguments.size_tolerance, ALLOWED_FORM)
    # 'size', every program, is of all the shards' together.
    page += allowed.report({key: (*sizes.GROUPS, "*") for program in found if program.sizes for key in program.keys if key != "size" or arguments.shard == "1/1"})
    nothing = not any(program.sizes for program in found)
    if nothing:
        page += ["", NOTHING_COMPARED]
        print(NOTHING_COMPARED, file=sys.stderr)
    print("\n" + "\n".join(page))
    for each in failing:
        print(f"grew: {each}", file=sys.stderr)
    if arguments.markdown:
        with arguments.markdown.open("a", encoding="utf-8") as out:
            out.write("\n" + "\n".join(page) + "\n")
    return 1 if failing or nothing or any(program.broken for program in found) else 0


NOTHING_COMPARED = "Nothing was compared with the base, so nothing is held to it: the run fails."


def since_base(arguments):
    """What the change is since, the files it changed, and tools/affected-tests.py, which says both."""
    affected = affected_tests()
    base_ref = arguments.base_ref or affected.default_base()
    return base_ref, affected.changed_files(base_ref), affected


def against_base(arguments, folders, shard, shards):
    (base_sable, base_environment), (branch_sable, branch_environment) = two_sides(arguments).values()
    tolerance = arguments.instructions_tolerance
    folders = [f for f in folders if "@bench" in (f / f"{f.name}.sb").read_text(encoding="utf-8")]
    cachegrinding = [x for x in arguments.cachegrind.split(",") if x]

    base_ref, changed, affected = since_base(arguments)
    allowed = Allowed(arguments.allow, base_ref)
    reach = affected.benchmarks_for(changed, affected.Index())

    pairs, broken = [], []
    with tempfile.TemporaryDirectory(prefix="sable-base-") as scratch:
        scratch = pathlib.Path(scratch)
        # Each folder a program of its own, as the tables' are: in one of
        # several, what a benchmark is compiled to depends on the others (the
        # inliner takes a function's only call and weighs one of several), so
        # that a change to one, or one more, would move the rest (#1157).
        print(f"building {len(folders)} folders' benchmarks on each side, each a program", file=sys.stderr, flush=True)
        harnesses = {}  # folder -> (base's, branch's)
        with builders(arguments.jobs) as pool:
            building = [(f, pool.submit(build_side, base_sable, scratch, "base", f, base_environment),
                         pool.submit(build_side, branch_sable, scratch, "branch", f, branch_environment)) for f in folders]
            for folder, base_harness, branch_harness in building:
                base_harness, branch_harness = base_harness.result(), branch_harness.result()
                if branch_harness is None:
                    broken.append((folder, "does not build on the branch", True))
                elif base_harness is None:
                    # Only a benchmark this change wrote may be one the base
                    # has no answer to: another says the base's compiler does
                    # not work, and nothing is held to it.
                    new = any(file.startswith(f"benchmarks/{folder.parent.name}/{folder.name}/") for file in changed)
                    broken.append((folder, "new or changed, and the base does not build it: nothing to compare with" if new else NOT_ON_THE_BASE, not new))
                else:
                    harnesses[folder] = (base_harness, branch_harness)
        for folder, (base_harness, branch_harness) in harnesses.items():
            try:
                pairs += [Pair(b, base_harness, branch_harness) for b in listing(folder, branch_harness)]
            except (subprocess.CalledProcessError, Failure) as error:
                print(f"{folder.parent.name}/{folder.name}: its harness does not say its benchmarks: {error}", file=sys.stderr)
                broken.append((folder, "its harness does not say its benchmarks", True))
        pairs.sort(key=lambda p: (p.benchmark.group, p.benchmark.name))

        for pair in pairs:
            key = pair.benchmark.key
            print(f"{key}, counts", file=sys.stderr, flush=True)
            try:
                count_both(pair, scratch)
                counts_moved = moved(pair, tolerance)
                if counts_moved:
                    for _ in range(2):
                        count_both(pair, scratch)
                    steadiness(pair, tolerance)
                if "all" in cachegrinding or pair.benchmark.folder.name in cachegrinding or key in cachegrinding:
                    cachegrind_both(pair, scratch)
                judge(pair, allowed, tolerance)
                reached = reach.reaches(f"{pair.benchmark.group}/{pair.benchmark.folder.name}")
                if arguments.time_ab == "all" or (arguments.time_ab == "reached" and (reached or counts_moved)):
                    print(f"{key}, time", file=sys.stderr, flush=True)
                    time_both(pair, scratch)
            except subprocess.CalledProcessError as error:
                pair.failed = f"failed ({error.returncode})"
                print(f"{key}: {' '.join(map(str, error.cmd))}\n{error.stdout or ''}{error.stderr or ''}", file=sys.stderr)
            except Failure as failure:
                pair.failed = str(failure)

    about = f"{machine()}; base {version([str(base_sable), '--version'])}, branch {version([str(branch_sable), '--version'])}"
    timed = sum(1 for p in pairs if p.times)
    why_timed = {"all": "all of them, as asked", "none": "none, as asked"}.get(
        arguments.time_ab, f"those the change since `{(base_ref or '?')[:12]}` can reach ({'every one' if reach.everything else f'{len(reach.benchmarks)} folders'}) and those whose counts moved")
    notes = (
        f"Branch over base, both on this machine. Counts are an operation's, of one brief run of each side: allocations, bytes, retains "
        f"and releases may not rise, instructions (where the machine gives them) not by more than {tolerance:g}%; bold is a rise that "
        f"fails, '(allowed)' one `benchmarks/allowed-increases.tsv` lists, '(unsteady)' a count a side's own runs disagree on, not held to. "
        f"Time, of {timed} of {len(pairs)}, {why_timed}: processor time, the sides alternated over {AB_LAUNCHES} launches of {AB_SAMPLES} "
        "samples each; the ratio of the medians, branch over base, and in brackets the lower quartiles' ratio to the upper's. "
        "Flagged when the two middle halves do not overlap, as 'placement' where the counts are the same and the instructions within "
        f"{SAME_WORK:g}%: the same code at other addresses, not a change of it; a time never fails."
    )
    columns = [("allocations", count), ("bytes", size), ("retains", count), ("releases", count), ("instructions", count)]
    if cachegrinding:
        columns.append(("cachegrind", count))
    rows = [["benchmark", "time", "", *("instructions (cachegrind)" if c == "cachegrind" else c for c, _ in columns)]]
    for pair in pairs:
        if pair.failed:
            rows.append([pair.benchmark.title, pair.failed, "", *[""] * len(columns)])
        else:
            rows.append([pair.benchmark.title, time_cell(pair), pair.flag, *(count_cell(pair, c, show) for c, show in columns)])
    heading = "## Branch over base" + (f" ({shard} of {shards})" if shards > 1 else "")
    page = [heading, "", about, "", notes, "", "| " + " | ".join(rows[0]) + " |", "|:--" + "|--:" * (len(rows[0]) - 1) + "|"]
    page += ["| " + " | ".join(row) + " |" for row in rows[1:]]
    print(f"{about}\n{notes}\n\n{text(rows)}")

    def rise(p, c):
        if c == "cachegrind":
            before, after = p.cachegrind["base"], p.cachegrind["branch"]
        else:
            before, after = p.counts["base"][0][c], p.counts["branch"][0][c]
        return f"{before:,.0f} → {after:,.0f} (+{after - before:,.0f}, +{(after / before - 1) * 100 if before else math.inf:.2f}%)"

    failing = [(p, c) for p in pairs for c, (verdict, _) in p.verdicts.items() if verdict == "fail"]
    if failing:
        page += ["", "### Counts that rose", ""]
        page += [f"- `{p.benchmark.key}`: {c}, {rise(p, c)}" for p, c in failing]
        page += ["", f"Each fails the run; one that is meant is a line of `benchmarks/allowed-increases.tsv` ({ALLOWED_FORM})."]
        for p, c in failing:
            print(f"{p.benchmark.key}: {c} rose, {rise(p, c)}", file=sys.stderr)
    if allowed_here := [(p, c, why) for p in pairs for c, (verdict, why) in p.verdicts.items() if verdict == "allowed"]:
        page += ["", "### Increases allowed", "", *[f"- `{p.benchmark.key}`: {c}, {why}" for p, c, why in allowed_here]]
    compared = {}
    for pair in pairs:
        if not pair.failed:
            # '*' may be for the instructions, which not every machine gives.
            counters = [*GATED, *(["instructions", "*"] if pair.cachegrind or pair.counts["base"][0]["instructions"] else [])]
            for key in pair.keys:
                compared.setdefault(key, set()).update(counters)
    if to_remove := allowed.report(compared):
        page += to_remove
        print("\n".join(to_remove))
    problems = [(p.benchmark.key, p.failed) for p in pairs if p.failed] + [(f"{f.parent.name}/{f.name}", why) for f, why, _ in broken]
    if problems:
        page += ["", "### Not compared", "", *[f"- `{key}`: {why}" for key, why in problems]]
    # A shard's share may have no benchmark in it; a run of all that was named may not.
    nothing = all(p.failed for p in pairs) and (bool(folders) or shards == 1)
    if nothing:
        page += ["", NOTHING_COMPARED]
        print(NOTHING_COMPARED, file=sys.stderr)
    if arguments.markdown:
        with arguments.markdown.open("a", encoding="utf-8") as out:
            out.write("\n".join(page) + "\n")
    side_failed = any(p.failed for p in pairs) or any(fails for *_, fails in broken)
    return 1 if failing or nothing or side_failed else 0


# The options of the comparison with other languages alone: the default, and what it is.
MEASURING = {
    "--samples": (15, "samples of each benchmark"),
    "--warm-up-ms": (1000, "milliseconds each benchmark runs before it is measured: .NET's JIT needs most of it"),
    "--sample-ms": (20, "milliseconds a sample lasts at least"),
    "--budget-ms": (1000, "milliseconds after which no more samples are taken, once there are five"),
    "--require": ("", "fail where the compiler of one of these is not there: dotnet, rust, c and go, with commas between"),
}


def positive(text):
    """An option's whole number, over 0."""
    if (number := int(text)) < 1:
        raise argparse.ArgumentTypeError(f"{number} is not over 0")
    return number


def main():
    global limit
    # Text is UTF-8 throughout (the sources, the programs' output, the
    # tables' '×' and 'µ'), whatever the locale says: Windows' is a code page.
    for stream in (sys.stdout, sys.stderr):
        stream.reconfigure(encoding="utf-8", errors="replace")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for name, (default, what) in MEASURING.items():
        kind = {"--require": str, "--warm-up-ms": int}.get(name, positive)
        parser.add_argument(name, metavar="LANGUAGES" if name == "--require" else "N", help=f"{what} (default: {default or 'none'}; not with --base)", type=kind)
    parser.add_argument("--jobs", type=positive, default=min(4, os.cpu_count() or 1), metavar="N", help="how many harnesses to build at once (default: %(default)s)")
    parser.add_argument("--markdown", type=pathlib.Path, metavar="FILE", help="a file the tables are appended to, as Markdown (default: none)")
    parser.add_argument("--shard", default="1/1", metavar="I/N", help="every Nth benchmark from the Ith: one of N runners' share (default: %(default)s, all)")
    parser.add_argument("--base", type=pathlib.Path, metavar="SABLE", help="compare with this compiler, the base's, and no other language: branch over base (default: none)")
    parser.add_argument("--base-ref", metavar="REF", help="what the change is since (default: the merge base with origin/master)")
    parser.add_argument("--base-env", action="append", default=[], metavar="NAME=VALUE", help="a variable of the base compiler's environment; may be given again")
    parser.add_argument("--time-ab", choices=["reached", "all", "none"], default="reached", help="which benchmarks are timed against the base: those the change can reach, all or none (default: %(default)s)")
    parser.add_argument("--allow", type=pathlib.Path, default=BENCHMARKS / "allowed-increases.tsv", metavar="FILE", help="the increases allowed over the base, each with a reason (default: benchmarks/allowed-increases.tsv)")
    parser.add_argument("--instructions-tolerance", type=float, default=1.0, metavar="PERCENT", help="how much a benchmark's instructions may rise over the base's (default: %(default)s)")
    parser.add_argument("--size-tolerance", type=float, default=1.0, metavar="PERCENT", help="how much a part of a program may grow over the base's (default: %(default)s)")
    parser.add_argument("--cachegrind", default="", metavar="NAMES", help="instructions under cachegrind too: comma-separated names, or 'all' (default: none)")
    parser.add_argument("--timeout", type=positive, default=limit, metavar="SECONDS", help="how long a build or a program measured may take before it is stopped (default: %(default)s)")
    parser.add_argument("names", nargs="*", metavar="name", help="a benchmark, 'map-int' or 'library/map-int', or with --base a program's size, 'size/hello' (default: all)")
    arguments = parser.parse_args()
    limit = arguments.timeout
    for name, (default, _) in MEASURING.items():
        field = name[2:].replace("-", "_")
        if getattr(arguments, field) is None:
            setattr(arguments, field, default)
        elif arguments.base:
            parser.error(f"{name} is of the comparison with other languages, and has no effect with --base")
    required = [x for x in arguments.require.split(",") if x]
    try:
        shard, shards = (int(x) for x in arguments.shard.split("/"))
    except ValueError:
        parser.error(f"--shard: '{arguments.shard}' is not I/N")
    if not 1 <= shard <= shards:
        parser.error(f"--shard: {shard} is not one of 1 to {shards}")
    if unknown := [x for x in required if x not in LANGUAGES]:
        parser.error(f"--require: no language {', '.join(unknown)} (there are {', '.join(LANGUAGES)})")

    found = {
        "dotnet": shutil.which("dotnet"),
        "rust": shutil.which(os.environ.get("RUSTC", "rustc")),
        "c": shutil.which(os.environ.get("CC", "clang")),
        "go": shutil.which(os.environ.get("GO", "go")),
    }
    for language, path in found.items():
        if path is None:
            print(f"no compiler for {LANGUAGES[language]}: its column is left out", file=sys.stderr)
            if language in required:
                return 1

    folders = sorted({path.parent for group in SETS for path in (BENCHMARKS / group).glob("*/*.sb")})
    programs = list(sizes.PROGRAMS) if arguments.base else []
    if arguments.names:
        programs = [p for p in programs if "size" in arguments.names or f"size/{p}" in arguments.names]
        chosen = [f for f in folders if f.name in arguments.names or f"{f.parent.name}/{f.name}" in arguments.names]
        for name in arguments.names:
            if arguments.base and (name == "size" or name.removeprefix("size/") in sizes.PROGRAMS and name.startswith("size/")):
                continue
            if not any(name in (f.name, f"{f.parent.name}/{f.name}") for f in folders):
                parser.error(f"no benchmark '{name}'")
        folders = chosen
    # Every Nth, not a run of N: neighbors are often of one kind and cost.
    folders = folders[shard - 1 :: shards]
    programs = programs[shard - 1 :: shards]
    if arguments.base:
        failed = against_base(arguments, folders, shard, shards) if folders else 0
        return max(failed, sizes_over_base(arguments, programs) if programs else 0)

    failures = []
    with tempfile.TemporaryDirectory(prefix="sable-compare-") as scratch:
        scratch = pathlib.Path(scratch)
        tools = {language: path for language, path in found.items() if path}
        # As a path from here: the benchmarks are run from elsewhere.
        tools["sable"] = pathlib.Path(sable_executable.sable("Release"))
        if "dotnet" in tools:
            tools["dotnet"] = build_dotnet(DOTNET, scratch / "dotnet", "Benchmarks")

        runner = Runner(tools, scratch, arguments)
        measured = [f for f in folders if "@bench" in (f / f"{f.name}.sb").read_text(encoding="utf-8")]
        # What has no @bench is a program measured whole; in the library, one
        # from before there was a harness, whose main prints what it computed.
        unmeasured = [f for f in folders if f not in measured]
        old = [f for f in unmeasured if f.parent.name == "library"]
        broken = [(f, "old format: 'main' in place of '@bench' (benchmarks/README.md, \"From the old format\")") for f in old]
        for folder, why in broken:
            print(f"library/{folder.name}: {why}; left out", file=sys.stderr)
        benchmarks = []
        # The harnesses first, several at once; then nothing is built while anything is measured.
        print(f"building {len(measured)} harnesses", file=sys.stderr, flush=True)
        with builders(arguments.jobs) as pool:
            for folder, building in [(f, pool.submit(build_harness, tools["sable"], scratch, f)) for f in measured]:
                try:
                    benchmarks += building.result()
                except subprocess.CalledProcessError as error:
                    print(f"{folder.parent.name}/{folder.name}, sable: does not build; left out\n{error.stdout or ''}{error.stderr or ''}", file=sys.stderr)
                    broken.append((folder, "does not build"))
                except Failure as failure:
                    print(f"{folder.parent.name}/{folder.name}, sable: {failure}; left out", file=sys.stderr)
                    broken.append((folder, f"its harness {failure}"))
        benchmarks.sort(key=lambda b: b.group)

        for benchmark in benchmarks:
            print(benchmark.key, file=sys.stderr, flush=True)
            runner.measure(benchmark)
        programs = [b for b in benchmarks if b.group == "programs" and any(b.ports.values())]
        startup = [Benchmark(f) for f in unmeasured if f not in old]
        for benchmark in [*startup, *programs]:
            print(f"{benchmark.key}, whole", file=sys.stderr, flush=True)
            runner.whole(benchmark)

    languages = [language for language in LANGUAGES if language in tools]
    versions = {
        "dotnet": lambda: ".NET SDK " + version([found["dotnet"], "--version"]),
        "rust": lambda: version([found["rust"], "--version"]),
        "c": lambda: version([found["c"], "--version"]),
        "go": lambda: version([found["go"], "version"]),
    }
    about = [machine(), *(versions[x]() for x in languages)]
    notes = (
        f"Processor time an operation, warm: the median of up to {arguments.samples} samples of {arguments.sample_ms} ms or an iteration, "
        f"after {arguments.warm_up_ms} ms of warm-up, measured the same way in each language. 'vs' is Sable's time over the other's, "
        "so under 1 Sable is faster. "
        "A dash is a benchmark with no port in that language, or one this system has not what it needs for; "
        "'not measured' is a time shorter than the system can tell."
    )
    print("; ".join(about) + f"\n{notes}")
    heading = "## Sable against .NET, Rust, C and Go" + (f" ({shard} of {shards})" if shards > 1 else "")
    page = [heading, "", "; ".join(about), "", notes]

    for group, title in SETS.items():
        if chosen := [b for b in benchmarks if b.group == group]:
            rows, best = table(chosen, languages, lambda b: b.ns, duration, "")
            print(f"\n{title}\n{text(rows)}")
            page += ["", f"### {title}", "", markdown(rows, best)]
    if walled := [b for b in benchmarks if b.wall]:
        rows, best = table(walled, languages, lambda b: b.wall, duration, "")
        note = f"The time an operation takes by the clock, of the benchmarks tagged 'wall', whose point is to take less of it by {os.cpu_count()} processors."
        print(f"\nElapsed\n{note}\n{text(rows)}")
        page += ["", "### Elapsed", "", note, "", markdown(rows, best)]
    def allocations(language):
        return lambda b: count(b.allocations[language]) if language in b.allocations else "—"

    counted = [(title, allocations(language)) for language, title in (("sable", "Sable objects and raw blocks"), ("rust", "Rust allocations"), ("c", "C allocations"), ("go", "Go allocations")) if language in ["sable", *languages]]
    note = (
        "What an operation allocates, of every thread: bytes, and how many objects or allocations, which .NET does not say. 'vs' is Sable's bytes over the other's, "
        f"so under 1 Sable allocates less; a dash where the other allocates nothing. The means are of those where both allocate more than {size(LEAST_BYTES)}. "
        "Sable's and .NET's bytes have an object's header in them; Rust's and C's are those asked for, and C's without what its library allocates for itself; Go's are its runtime's count, goroutines' stacks not among them. Sable's objects are without their buffers, which are in the bytes alone; its raw memory's blocks (NativeMemory's), as malloc is asked for them, are in both."
    )
    for group, title in SETS.items():
        if chosen := [b for b in benchmarks if b.group == group and b.bytes]:
            rows, best = table(chosen, languages, lambda b: b.bytes, size, "", counted, LEAST_BYTES)
            print(f"\nMemory: {title}\n{note}\n{text(rows)}")
            page += ["", f"### Memory: {title}", "", note, "", markdown(rows, best)]
    if whole := [*startup, *programs]:
        rows, best = table(whole, languages, lambda b: b.whole, lambda ms: f"{ms:.1f}", " ms")
        note = f"Processor time of the process from its start to its end, cold, the median of {WHOLE_RUNS} runs; 'startup' prints a line."
        print(f"\nWhole processes\n{note}\n{text(rows)}")
        page += ["", "### Whole processes", "", note, "", markdown(rows, best)]

    for folder, why in broken:
        left_out = Benchmark(folder)
        left_out.errors["sable"] = why
        benchmarks.append(left_out)
    missing = [(b, language, what) for b in benchmarks for language, what in b.unsupported.items()]
    missing += [(b, language, what) for b in [*benchmarks, *startup] for language, what in b.unmeasured()]
    if missing:
        page += ["", "### Not measured", ""]
        print("\nNot measured")
        for b, language, what in missing:
            print(f"{b.key} ({LANGUAGES.get(language, 'Sable')}): {what}")
            page.append(f"- `{b.key}` ({LANGUAGES.get(language, 'Sable')}): {what}")
    failures = [(b, language, what) for b in [*benchmarks, *startup] for language, what in b.errors.items()]
    if failures:
        page += ["", "### Failures", ""]
        page += [f"- `{b.key}` ({LANGUAGES.get(language, 'Sable')}): {what}; see the job's log" for b, language, what in failures]
        print(f"\n{len(failures)} failed; see above", file=sys.stderr)
    if arguments.markdown:
        with arguments.markdown.open("a", encoding="utf-8") as out:
            out.write("\n".join(page) + "\n")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
