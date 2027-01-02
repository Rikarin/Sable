#!/usr/bin/env python3
"""Measures ARC overhead: docs/04 §3.8's "ARC overhead on the suite < 5% vs a
manually-managed equivalent".

    tools/bench/arc_overhead.py [--runs N]

A manually-managed program frees what it allocates, and runs whatever
destroys an object's contents, just as ARC's last release does; what it does
not do is keep counts. So the overhead is the count traffic: every retain,
and every release that does not free. It is measured by doing more of that
traffic: each retain, and each release that leaves an object alive, first
calls a function that does TIMES times what a count does on the object's
header (up and down again, so twice a count's store), and in another build
none. The difference, over TIMES, is what the traffic costs. Overhead = cost /
(time - cost), the time that of the benchmark as it is. Both builds have the
call, as one more in a retain has it inlined in fewer places, which alone is
several percent; and one more count for each, not TIMES, is less than the
noise of any machine.

Compiled code counts by functions of its own, @sable.retain and @sable.release
in its LLVM IR, and the runtime's C by sable_retain and sable_release: the call
is put in both. The script ends with an error where it does not find one of
them as it knows it, and where the program, run once with SABLE_STATS=1, made
fewer extra counts than it should have for its retains.

The hand-written C ports in benchmarks/programs are timed beside it, for the whole
gap to manual C: allocation, layout and code generation included. They are
POSIX's (benchmarks/support/c/bench.h), so not on Windows.
"""

import argparse
import os
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import time

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.append(str(ROOT / "tools"))
import sable_executable  # noqa: E402
BENCHMARKS = ["binary-trees", "nbody", "shapes", "sort", "words", "orders"]

TIMES = 32

# As the runtime's own: atomic for a shared object, and counted where
# SABLE_STATS asks, of which the program says how many as it ends.
EXTRA = """
static int64_t extra_counts;

static void say_extra_counts(void) {
    fprintf(stderr, "extra counts %lld\\n", (long long)extra_counts);
}

__attribute__((noinline)) void sable_extra_count(void *pointer) {
    SableObject *object = pointer;
    __asm__ volatile("" ::: "memory");
    for (int i = 0; i < SABLE_EXTRA_TIMES; i++) {
        if (object == NULL) {
            return;
        }

        uint32_t flags = object_flags(object);
        if (flags & SABLE_IMMORTAL) {
            return;
        }

        if (flags & SABLE_SHARED) {
            __atomic_fetch_add(&object->strong, 1, __ATOMIC_RELAXED);
            __atomic_fetch_sub(&object->strong, 1, __ATOMIC_ACQ_REL);
        } else {
            object->strong++;
            __asm__ volatile("" ::: "memory");
            object->strong--;
        }

        __asm__ volatile("" ::: "memory");
        if (__builtin_expect(sable_counting, 0) && __atomic_fetch_add(&extra_counts, 1, __ATOMIC_RELAXED) == 0) {
            atexit(say_extra_counts);
        }
    }
}
"""
RETAIN, RELEASE = "void sable_retain(void *pointer) {\n", "void sable_release(void *pointer) {\n"

# What each of the compiler's two functions does first of an object that is
# there: the block the call is put at the start of.
PRESENT = r"(?ms)^(define [^\n]*@sable\.%s\(ptr %%object\)[^\n]*\{\n(?:(?!^\}).)*?^present:[^\n]*\n)"
RETAIN_MORE = "  call void @sable_extra_count(ptr %object)\n"
# Before the release, as another thread may free the object after it.
RELEASE_MORE = """  %extraField = getelementptr inbounds { ptr, i32, i32 }, ptr %object, i32 0, i32 1
  %extraStrong = load i32, ptr %extraField, align 4
  %extraAlive = icmp ugt i32 %extraStrong, 1
  br i1 %extraAlive, label %extra, label %presentOnce

extra:
  call void @sable_extra_count(ptr %object)
  br label %presentOnce

presentOnce:
"""


def with_after(text, before, more, what):
    """The text with `more` after the one place the regular expression's group is."""
    text, count = re.subn(before, lambda match: match[1] + more, text)
    if count != 1:
        sys.exit(f"arc_overhead: {what} is found {count} times, not once: its counts cannot be added to")
    return text


def counting_ir(ir):
    """A program's LLVM IR, its own retain and release calling sable_extra_count."""
    ir = with_after(ir, PRESENT % "retain", RETAIN_MORE, "@sable.retain in the program's IR")
    ir = with_after(ir, PRESENT % "release", RELEASE_MORE, "@sable.release in the program's IR")
    return ir + "\ndeclare void @sable_extra_count(ptr)\n"


def counting_memory(source):
    """The runtime's memory.c, its retain and release calling sable_extra_count."""
    source = with_after(source, f"(?m)^({re.escape(RETAIN)})", "    sable_extra_count(pointer);\n", "sable_retain in runtime/memory.c")
    source = with_after(source, f"(?m)^({re.escape(RELEASE)})",
                        "    if (pointer != NULL && ((SableObject *)pointer)->strong > 1) {\n        sable_extra_count(pointer);\n    }\n", "sable_release in runtime/memory.c")
    return source.replace(RETAIN, EXTRA + "\n" + RETAIN, 1)


def counting_runtime(directory):
    """The runtime copied into 'directory', retain and release calling sable_extra_count; the file to compile."""
    shutil.copytree(ROOT / "runtime", directory)
    memory = directory / "memory.c"
    memory.write_text(counting_memory(memory.read_text(encoding="utf-8")), encoding="utf-8", newline="\n")
    return directory / "sable_runtime.c"


def extra_counts(name, said):
    """How many counts a program made extra ones for, TIMES for each, by what
    it says with SABLE_STATS=1; the script's end where they are fewer than its
    retains."""
    stats = re.search(r"^sable: allocations \d+, retains (\d+), releases \d+", said, re.M)
    if stats is None:
        sys.exit(f"arc_overhead: {name} says no counts with SABLE_STATS=1")
    extra = re.search(r"^extra counts (\d+)", said, re.M)
    extra, retains = int(extra[1]) // TIMES if extra else 0, int(stats[1])
    if extra < retains:
        sys.exit(f"arc_overhead: {name} made extra counts for {extra} of its {retains} retains: its count traffic is not measured")
    return extra


def best(executables, runs):
    """The least time of each, run in turns: what else the machine does falls on all of them."""
    times = [[] for _ in executables]
    for _ in range(runs):
        for executable, each in zip(executables, times):
            start = time.perf_counter()
            subprocess.run([executable], stdout=subprocess.DEVNULL, check=True)
            each.append((time.perf_counter() - start) * 1000)
    return [min(each) for each in times]


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--runs", type=int, default=11, metavar="N", help="how often each program is run; the fastest counts (default: %(default)s)")
    arguments = parser.parse_args()

    libraries = [] if os.name == "nt" else ["-lm"]
    with tempfile.TemporaryDirectory(prefix="sable-arc-") as scratch:
        scratch = pathlib.Path(scratch)
        compiler = sable_executable.sable("Release")
        counting = counting_runtime(scratch / "counting-runtime")

        total, manual_total = 0.0, 0.0
        print(f"{'benchmark':<13} {'ms':>7} {'cost':>7} {'counts':>10} {'overhead':>8} {'C ms':>7} {'vs C':>6}")
        for name in BENCHMARKS:
            ir, ir_counting = scratch / f"{name}.ll", scratch / f"{name}-counting.ll"
            subprocess.run([compiler, "build", ROOT / "benchmarks" / "programs" / name / f"{name}.sb", "--emit", "llvm-ir", "-o", ir], check=True, stderr=subprocess.DEVNULL)
            ir_counting.write_text(counting_ir(ir.read_text(encoding="utf-8")), encoding="utf-8", newline="\n")
            plain, none, more, c = (scratch / f"{name}{kind}.exe" for kind in ("", "-none", "-more", "-c"))
            subprocess.run(["clang", "-O2", "-Wno-override-module", ir, ROOT / "runtime" / "sable_runtime.c", "-o", plain, *libraries], check=True)
            for times, executable in ((0, none), (TIMES, more)):
                subprocess.run(["clang", "-O2", "-Wno-override-module", f"-DSABLE_EXTRA_TIMES={times}", ir_counting, counting, "-o", executable, *libraries], check=True)
            programs = [plain, none, more]
            if os.name != "nt":
                subprocess.run(["clang", "-O2", ROOT / "benchmarks" / "programs" / name / f"{name}.c", "-o", c, *libraries], check=True)
                programs.append(c)

            counted = subprocess.run([more], stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, env={**os.environ, "SABLE_STATS": "1"}, check=True)
            counts = extra_counts(name, counted.stderr.decode("utf-8", errors="replace"))
            ms, ms_none, ms_more, *ms_c = best(programs, arguments.runs)
            manual = f"{ms_c[0]:7.1f} {ms / ms_c[0]:5.2f}x" if ms_c else f"{'—':>7} {'—':>6}"
            cost = max(ms_more - ms_none, 0.0) / TIMES
            total += ms
            manual_total += ms - cost
            print(f"{name:<13} {ms:7.1f} {cost:7.2f} {counts:10,} {100 * cost / (ms - cost):7.2f}% {manual}", flush=True)

        print(f"\nsuite: ARC overhead {100 * (total - manual_total) / manual_total:.2f}%")


if __name__ == "__main__":
    sys.exit(main())
