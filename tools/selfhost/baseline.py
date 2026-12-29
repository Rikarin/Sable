#!/usr/bin/env python3
"""The compile time and memory the compiler written in Sable is held to (#496).

    tools/selfhost/baseline.py [--compiler <sable>] [--name <name>] [--tree <checkout>]
                               [--runs N] [--lsp] [--record] [name ...]
    tools/selfhost/baseline.py --hold [--tolerance T] [--memory-tolerance M]

Measures a compiler's wall time and peak memory (the process's largest
resident set, or working set on Windows) on what a user waits for:

    check-<Module>      sable check lib/<Module>: a module's own files, bound
                        and checked whole (front end only)
    sil-O0, sil-O2      sable dump sil examples/06-shop.sb: parse, bind, lower
                        and the passes, with the library known to check
    ir-O0, ir-O2        the same through to LLVM IR (no clang)
    hello-cold          sable build examples/01-hello.sb in an empty
                        SABLE_HOME, as a user's first build: a compiler
                        packaged as a release is (tools/release/package.sh)
                        takes the runtime and the library's record from its
                        cache/; any other makes them first (clang's time is
                        in it)
    hello-warm          the same again, the cache warm
    incremental-body    a function body edited in the middle package of a
                        30-package workspace (tools/incremental/genworkspace.py),
                        rebuilt
    incremental-api     a public function added to it, rebuilt
    lsp-*               with --lsp, tools/lsp-bench.py's latencies, from its
                        output (milliseconds only)

The compiler is the one given, or the release build of compiler/
(compiler/target/release/sable, `sable build --release` in compiler/; $SABLE
if it is set: tools/sable_executable.py). Each measure is run --runs times
(default 3) and the fastest kept, with its memory.

--tree measures on another checkout's lib/ and examples/ (the tools are
this one's): the C# compiler, which cannot check today's library, on its own
tag's. CI's Benchmarks workflow so measures the last C# release
(tools/selfhost/csharp-release.txt, 0.9.3) on a checkout of v0.9.3:

    git worktree add ../v0.9.3 v0.9.3
    csharp=$(python -I tools/bootstrap/bootstrap.py fetch --pin tools/selfhost/csharp-release.txt)
    python -I tools/selfhost/baseline.py --compiler "$csharp" --name csharp-r2r --tree ../v0.9.3 --record

--record appends a row per measure to benchmarks/selfhost/history.tsv: the
date, the commit measured (the tree's; `+` for uncommitted changes), which
compiler, the OS and architecture, the measure, milliseconds and peak
megabytes, and, of a check-*, the lines of the module checked and of those it
imports ("-" of any other measure, and where they are not known). The compiler's rows are compared with the C# one's of the same OS
(csharp-r2r, the C# compiler as it was released until 0.9.3, kept as the
bar): no slower and no bigger (#496, "No slower, no bigger").

--hold measures nothing: it holds the newest port-release row of each
measure in history.tsv made of this checkout's commit (by --record, before),
for this OS and architecture, to the newest csharp-r2r row of the same
measure, and exits 1 if one is slower by more than --tolerance (default
0.20, a fifth, for the runners' noise) plus 10 ms, or bigger by more than
--memory-tolerance (default 0.10) plus 16 MB. It exits 1 too where the C#
has a row of a measure this commit has none of: an older commit's number is
not this one's. A check-* is held for each line of its library: the C#'s row
is of v0.9.3's library, so its time is taken as many times over as this one's
module and those it imports have more lines, or fewer, and a library that grew
is no slower compiler. A small module's check is mostly what it imports: held
for its own lines, Sable.Serialize was over the bar for having lost four fifths
of them to other modules (#6510).
Its memory is held as it is, most of which does not grow with the module.
A measure the C# has no row of is named and not held, nor is
an OS with none of its rows (the Benchmarks workflow's `compiler` job runs
it after measuring both).
"""

import argparse
import datetime
import os
import pathlib
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.append(str(ROOT / "tools"))
import git_environment  # noqa: E402
import sable_executable  # noqa: E402

git_environment.leave_repository()

HISTORY = ROOT / "benchmarks" / "selfhost" / "history.tsv"
HEADER = "date\tcommit\tcompiler\tplatform\tmeasure\tms\tpeak_mb\tlines\n"
# Each in the C#'s library (--tree's v0.9.3) too, by this name, as its rows are.
MODULES = ["Sable.Core", "Sable.Collections", "Sable.Text", "Sable.Serialize", "Sable.Net.Http"]


def lines_of(tree, module):
    """How many lines a check of a library module reads: those of its files,
    and of the modules it imports, one through another, and Sable.Core's."""
    lines, seen, pending = 0, set(), [module, "Sable.Core"]
    while pending:
        name = pending.pop()
        if name in seen:
            continue
        seen.add(name)
        for file in (tree / "lib" / name).rglob("*.sb"):
            text = file.read_bytes()
            lines += text.count(b"\n")
            pending += [each.decode() for each in re.findall(rb"^(?:public )?import (Sable(?:\.\w+)*)", text, re.MULTILINE)]
    return lines


def commit(tree):
    head = subprocess.run(["git", "rev-parse", "--short", "HEAD"], cwd=tree, capture_output=True, text=True).stdout.strip()
    dirty = subprocess.run(["git", "status", "--porcelain", "--untracked-files=no"], cwd=tree, capture_output=True, text=True).stdout.strip()
    return head + ("+" if dirty else "")


def peak_of_windows(handle):
    import ctypes
    from ctypes import wintypes

    class Counters(ctypes.Structure):
        _fields_ = [("cb", wintypes.DWORD), ("PageFaultCount", wintypes.DWORD),
                    ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                    ("QuotaPeakPagedPoolUsage", ctypes.c_size_t), ("QuotaPagedPoolUsage", ctypes.c_size_t),
                    ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t), ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                    ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t)]

    counters = Counters()
    counters.cb = ctypes.sizeof(Counters)
    psapi = ctypes.WinDLL("psapi")
    psapi.GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.POINTER(Counters), wintypes.DWORD]
    if not psapi.GetProcessMemoryInfo(wintypes.HANDLE(int(handle)), ctypes.byref(counters), counters.cb):
        return 0.0
    return counters.PeakWorkingSetSize / (1024 * 1024)


# The longest one command may take: one that hangs fails the run, naming it,
# rather than running into the CI job's time limit, which loses the log.
LIMIT = 1200


def run(arguments, cwd, environment):
    """Runs a command to its end: (milliseconds, peak megabytes, exit code, output)."""
    print(f"  running {' '.join(str(a) for a in arguments)}", flush=True)
    start = time.perf_counter()
    process = subprocess.Popen(arguments, cwd=cwd, env=environment, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    # The output is read on a thread, so that the limit holds while the
    # command writes nothing.
    timer = threading.Timer(LIMIT, process.kill)
    timer.start()
    try:
        return finish(process, start)
    finally:
        if not timer.is_alive():
            sys.exit(f"baseline: killed after {LIMIT} s: {' '.join(str(a) for a in arguments)}")
        timer.cancel()


def finish(process, start):
    if os.name == "nt":
        output, _ = process.communicate()
        elapsed = (time.perf_counter() - start) * 1000
        return elapsed, peak_of_windows(process._handle), process.returncode, output
    # POSIX: wait4 says the child's own peak (kilobytes on Linux, bytes on macOS).
    output = process.stdout.read()
    _, status, usage = os.wait4(process.pid, 0)
    elapsed = (time.perf_counter() - start) * 1000
    process.returncode = os.waitstatus_to_exitcode(status)
    scale = 1024 * 1024 if sys.platform == "darwin" else 1024
    return elapsed, usage.ru_maxrss / scale, process.returncode, output


class Measures:
    def __init__(self, sable, runs, selected, tree=ROOT):
        self.sable = sable
        self.tree = tree
        self.runs = runs
        self.selected = selected
        self.results = []

    def wanted(self, name):
        return not self.selected or any(name.startswith(s) for s in self.selected)

    def environment(self, home):
        environment = dict(os.environ)
        environment["SABLE_HOME"] = str(home)
        environment.pop("SABLE_GENERICS", None)
        return environment

    def measure(self, name, arguments, cwd, home, prepare=None, runs=None):
        if not self.wanted(name):
            return
        best = None
        for _ in range(runs or self.runs):
            if prepare:
                prepare()
            ms, peak, code, output = run([self.sable, *arguments], cwd, self.environment(home))
            if code not in (0, 1):
                sys.stderr.write(output.decode("utf-8", errors="replace")[-4000:])
                sys.exit(f"baseline: {name} failed with exit code {code}")
            if best is None or ms < best[0]:
                best = (ms, peak)
        self.results.append((name, best[0], best[1]))
        print(f"{name:24} {best[0]:10.0f} ms {best[1]:8.0f} MB", flush=True)


def measure_all(measures, scratch, lsp):
    tree = measures.tree
    warm = scratch / "home-warm"
    # The library known to check, and the runtime built, before what is warm.
    run([measures.sable, "build", str(tree / "examples" / "01-hello.sb"), "-o", str(scratch / "hello-prime")], tree, measures.environment(warm))
    run([measures.sable, "dump", "ir", "examples/06-shop.sb", "-O2"], tree, measures.environment(warm))

    for module in MODULES:
        measures.measure(f"check-{module}", ["check", f"lib/{module}"], tree, warm)
    for level in ("0", "2"):
        measures.measure(f"sil-O{level}", ["dump", "sil", "examples/06-shop.sb", f"-O{level}"], tree, warm)
        measures.measure(f"ir-O{level}", ["dump", "ir", "examples/06-shop.sb", f"-O{level}"], tree, warm)

    cold = scratch / "home-cold"
    measures.measure("hello-cold", ["build", str(tree / "examples" / "01-hello.sb"), "-o", str(scratch / "hello-cold")], tree, cold,
                     prepare=lambda: shutil.rmtree(cold, ignore_errors=True), runs=1)
    measures.measure("hello-warm", ["build", str(tree / "examples" / "01-hello.sb"), "-o", str(scratch / "hello-warm")], tree, cold)

    if measures.wanted("incremental"):
        workspace = scratch / "workspace"
        subprocess.run([sys.executable, str(ROOT / "tools" / "incremental" / "genworkspace.py"), str(workspace), "--packages", "30"], check=True, stdout=subprocess.DEVNULL)
        app = workspace / "app"
        home = scratch / "home-incremental"
        run([measures.sable, "build"], app, measures.environment(home))
        sources = sorted((workspace / "pkg15").rglob("*.sb"))
        target = next(s for s in sources if "fn area" in s.read_text(encoding="utf-8"))
        original = target.read_text(encoding="utf-8")
        edits = iter(range(1000))

        def body():
            # A new constant in a body: the package's interface is unchanged.
            target.write_text(original.replace("case .Dot(let x) => x", f"case .Dot(let x) => x + {next(edits)}", 1), encoding="utf-8")

        def api():
            target.write_text(original + f"\npublic fn added{next(edits)}() -> Int {{ return 1 }}\n", encoding="utf-8")

        measures.measure("incremental-body", ["build"], app, home, prepare=body)
        measures.measure("incremental-api", ["build"], app, home, prepare=api)
        target.write_text(original, encoding="utf-8")

    if lsp and measures.wanted("lsp"):
        print("  running tools/lsp-bench.py", flush=True)
        done = subprocess.run([sys.executable, str(ROOT / "tools" / "lsp-bench.py"), "--files", "60", "--server", measures.sable],
                              cwd=ROOT, capture_output=True, text=True, timeout=LIMIT)
        print(done.stdout)
        # 1 is a p95 over the target, a measure like the rest; anything else
        # is a failure (2: a server that did not answer, or did not exit),
        # which says why on stderr and fails the baseline (#1130).
        if done.returncode != 0 and done.stderr.strip():
            print(done.stderr[-4000:], flush=True)
        if done.returncode not in (0, 1):
            sys.exit(f"baseline: tools/lsp-bench.py failed with exit code {done.returncode}")
        # Its report's lines: '  <name> n=<count>  p50 <ms> ms  p95 <ms> ms  p99 ...'.
        for name, p50, p95 in re.findall(r"^\s+(\S+)\s+n=\s*\d+\s+p50\s+([0-9.]+) ms\s+p95\s+([0-9.]+) ms", done.stdout, re.MULTILINE):
            measures.results.append((f"lsp-{name}-p50", float(p50), 0.0))
            measures.results.append((f"lsp-{name}-p95", float(p95), 0.0))
        first = re.search(r"first diagnostics: ([0-9]+) ms", done.stdout)
        if first:
            measures.results.append(("lsp-first-diagnostics", float(first.group(1)), 0.0))


def newest(rows, compiler, where):
    """The newest row of each measure of a compiler on a platform: measure -> (ms, peak MB, lines or none)."""
    found = {}
    for row in rows:
        if row[2] == compiler and row[3] == where:
            found[row[4]] = (float(row[5]), float(row[6]), int(row[7]) if row[7] != "-" else None)
    return found


def hold(tolerance, memory_tolerance, compiler="port-release", bar="csharp-r2r"):
    """Holds the compiler's newest rows to the C#'s of the same platform: the exit code."""
    where = f"{platform.system().lower()}-{platform.machine().lower()}"
    rows = [line.split("\t") for line in HISTORY.read_text(encoding="utf-8").splitlines()[1:] if line.strip()]
    # "+" is uncommitted changes, which recording the first row makes.
    measured = commit(ROOT).rstrip("+")
    ours = newest([row for row in rows if row[1].rstrip("+") == measured], compiler, where)
    theirs = newest(rows, bar, where)
    if not theirs:
        print(f"baseline: no {bar} rows for {where} in {HISTORY.name}: nothing to hold {compiler} to")
        return 0
    if not ours:
        print(f"baseline: no {compiler} rows of {measured} for {where} in {HISTORY.name}: measure it first, with --record")
        return 1

    over = []
    print(f"{'measure':24} {compiler + ' ms':>16} {bar + ' ms':>14} {'MB':>8} {'C# MB':>8}")
    for measure, (ms, mb, lines) in ours.items():
        if measure not in theirs:
            print(f"{measure:24} {ms:16.0f} {'not held':>14} {mb:8.0f}")
            continue
        their_ms, their_mb, their_lines = theirs[measure]
        note = ""
        if lines and their_lines:
            note = f"  {their_ms:.0f} ms for {their_lines} lines, {lines} here"
            their_ms *= lines / their_lines
        slow = ms > their_ms * (1 + tolerance) + 10
        big = their_mb > 0 and mb > their_mb * (1 + memory_tolerance) + 16
        flag = "  slower" if slow else ""
        flag += "  bigger" if big else ""
        print(f"{measure:24} {ms:16.0f} {their_ms:14.0f} {mb:8.0f} {their_mb:8.0f}{flag}{note}")
        if slow or big:
            over.append(measure)
    missing = [measure for measure in theirs if measure not in ours]
    if missing:
        print(f"baseline: {bar} has rows of {', '.join(missing)} on {where}, and {compiler} none of {measured}: measure what is compared")
    if over:
        print(f"baseline: {compiler} is over {bar} on {where} in {', '.join(over)} "
              f"(time beyond {tolerance:.0%} + 10 ms, memory beyond {memory_tolerance:.0%} + 16 MB)")
    return 1 if over or missing else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--compiler", help="the sable to measure (default: compiler/target/release/sable)")
    parser.add_argument("--name", help="what the compiler is called in the record (default: port-release, or the given file's name)")
    parser.add_argument("--tree", help="the checkout whose lib/ and examples/ are measured (default: this one)")
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--lsp", action="store_true", help="also measure the language server with tools/lsp-bench.py")
    parser.add_argument("--record", action="store_true", help="append the results to benchmarks/selfhost/history.tsv")
    parser.add_argument("--hold", action="store_true", help="measure nothing: hold history.tsv's newest port-release rows to the C#'s")
    parser.add_argument("--tolerance", type=float, default=0.20, help="with --hold, how much slower than the C# a measure may be")
    parser.add_argument("--memory-tolerance", type=float, default=0.10, help="with --hold, how much bigger than the C# a measure may be")
    parser.add_argument("names", nargs="*", help="measures to run, by prefix (default: all)")
    options = parser.parse_args()
    if options.hold:
        sys.exit(hold(options.tolerance, options.memory_tolerance))

    with tempfile.TemporaryDirectory(prefix="sable-baseline-") as directory:
        scratch = pathlib.Path(directory)
        sable = options.compiler or sable_executable.sable("Release")
        # A path given relative to this checkout, made whole: the incremental
        # measures run the compiler from a workspace of their own.
        if os.sep in sable or "/" in sable:
            sable = str(pathlib.Path(sable).resolve())
        name = options.name or ("port-release" if options.compiler is None else pathlib.Path(options.compiler).stem)
        tree = pathlib.Path(options.tree).resolve() if options.tree else ROOT
        for needed in ("examples/01-hello.sb", "examples/06-shop.sb", *(f"lib/{m}" for m in MODULES)):
            if not (tree / needed).exists():
                sys.exit(f"baseline: {tree} has no {needed}")
        measures = Measures(sable, options.runs, options.names, tree)
        measure_all(measures, scratch, options.lsp)

    if options.record:
        HISTORY.parent.mkdir(parents=True, exist_ok=True)
        new = not HISTORY.exists()
        date = datetime.date.today().isoformat()
        where = f"{platform.system().lower()}-{platform.machine().lower()}"
        lines = {f"check-{module}": lines_of(measures.tree, module) for module in MODULES}
        with HISTORY.open("a", encoding="utf-8", newline="\n") as history:
            if new:
                history.write(HEADER)
            for measure, ms, peak in measures.results:
                history.write(f"{date}\t{commit(measures.tree)}\t{name}\t{where}\t{measure}\t{ms:.0f}\t{peak:.0f}\t{lines.get(measure, "-")}\n")


if __name__ == "__main__":
    main()
