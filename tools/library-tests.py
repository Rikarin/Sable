#!/usr/bin/env python3
"""Runs the standard library's own tests: each module of lib/package.sb's
tests (tests/lib/<Module>) in AGENTS.md's three modes, and its doc examples.

    python -I tools/library-tests.py [--sable <binary>] [--shard <i>/<n>]
                                     [--modes <mode,...>] [--record <file>]
                                     [--list | --plan <n>] [<Module>...]
    python -I tools/library-tests.py --weigh <record>...

A unit is a module in a mode, '<Module>:<mode>':

    default        sable test tests/lib/<Module>
    unspecialised  the same with SABLE_GENERICS=unspecialised
    shared         the same with SABLE_CHECK_SHARED=1 (docs/02 §2.7)
    doc            sable test --doc lib/<Module>

Each unit is one `sable test` run (its tests side by side on the processors),
one unit after another. A unit that cannot run is skipped and named with its
reason (SKIPS below), never passed in silence.

Options:
    --sable <binary>  the `sable` that runs them (default: $SABLE, else
                      compiler/target/dev/sable, else the release one's)
    --modes <list>    the modes, comma-separated (default: all four)
    --shard <i>/<n>   only the units of the i-th of n shards (1 to n), split
                      as tools/compiler-tests.py --shard splits its files:
                      by the units' weights (tools/ci/library-test-weights.txt),
                      the same on every machine, each unit in one shard
    --timeout <secs>  a test of a unit running longer fails (default 120)
    --record <file>   write each unit's seconds there, as --weigh reads them
    --list            name the units selected, rather than run them
    --plan <n>        each of n shards' weight and units, to choose --shard's n
    --weigh <record>...
                      write tools/ci/library-test-weights.txt from the
                      records of runs (--record): each unit's most seconds

Run from the repository root. Exits 0 when every unit selected passed or was
skipped, 1 when one failed, 2 on bad usage.
"""

import importlib.util
import os
import re
import shlex
import shutil
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
WEIGHTS = os.path.join(ROOT, "tools", "ci", "library-test-weights.txt")
WEIGHTS_HEADER = (
    "# Seconds each unit of the library's tests ('<Module>:<mode>', one\n"
    "# 'sable test' run) took, the most of any OS, by which\n"
    "# tools/library-tests.py --shard balances the shards. Written by\n"
    "# 'tools/library-tests.py --weigh' from the records of runs (CI's shards\n"
    "# upload theirs); a unit not listed weighs the median.\n")

MODES = {
    "default": {},
    "unspecialised": {"SABLE_GENERICS": "unspecialised"},
    "shared": {"SABLE_CHECK_SHARED": "1"},
    "doc": {},
}

# What is not run, and why: '<Module>:<mode>' (or '<Module>:*' for every
# mode), the OS ('linux', 'macos', 'windows') when only that runner cannot
# run it, the reason, and the tests left out (their whole names), or None
# for the whole unit. Each says what would let it run. A test of tests/lib
# skips itself where a runner lacks what it needs (skip(if:)); a doc
# example cannot, so its unit names it here.
TZ_EXAMPLES = [f"Sable.Time.doc_{name}" for name in [
    "AmbiguousOffset_1", "Disambiguation_1", "LocalDateTime_1", "zoned_1", "find_1", "TimeZone_1",
    "offsets_1", "previousTransition_1", "UtcDateTime_1", "ZonedDateTime_1", "ZoneTransition_1",
    "startOfDay_1",
]]
SKIPS = [
    # The C# TestRunnerTests.TheLibrarysOwnTestsPass took only the
    # directories of tests/lib with Sable files in them; this one has none.
    ("Sable.Generators:default", None, "no tests in tests/lib/Sable.Generators yet (its coverage thresholds say the same)", None),
    ("Sable.Generators:unspecialised", None, "no tests in tests/lib/Sable.Generators yet", None),
    ("Sable.Generators:shared", None, "no tests in tests/lib/Sable.Generators yet", None),
    # Examples of TimeZone.find, which 'try!' it: Windows has no IANA time
    # zone database where the library looks (tests/lib's skip(if:
    # !hasDatabase)). Until the examples can say so themselves.
    ("Sable.Time:doc", "windows", "there is no time zone database", TZ_EXAMPLES),
    # FileHandle.takeDescriptor is '#if !os(windows)' and so is its example's
    # declaration, but not the example: the module's examples do not build
    # on Windows. Until an example can be compiled for some systems only.
    ("Sable.Interop:doc", "windows", "the FileHandle+OwnedFd.sb example calls takeDescriptor(), which is POSIX's alone", None),
]

# tools/compiler-tests.py's shard plan and weighing, the same split.
_spec = importlib.util.spec_from_file_location("compiler_tests", os.path.join(ROOT, "tools", "compiler-tests.py"))
compiler_tests = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(compiler_tests)


def modules():
    """The modules of lib/package.sb, in its order."""
    with open(os.path.join(ROOT, "lib", "package.sb"), encoding="utf-8") as f:
        listed = re.search(r"^\s*modules: \[(.*?)^\s*\]", f.read(), re.M | re.S)
    found = re.findall(r'\.(?:core|extension)\("([^"]+)"\)', listed.group(1)) if listed else []
    if not found:
        raise SystemExit("library-tests: lib/package.sb lists no module")
    return found


def this_os():
    return {"win32": "windows", "darwin": "macos"}.get(sys.platform, "linux")


def skips(unit):
    """What of the unit is not run on this runner: (reason, tests or None)."""
    module, _ = unit.split(":")
    return [(reason, tests) for key, os_name, reason, tests in SKIPS
            if key in (unit, f"{module}:*") and os_name in (None, this_os())]


def skipped(unit):
    """The reason the whole unit is not run on this runner, or None."""
    return next((reason for reason, tests in skips(unit) if tests is None), None)


def command(sable, unit, timeout):
    module, mode = unit.split(":")
    left_out = [test for _, tests in skips(unit) for test in tests or []]
    where = ["--doc", f"lib/{module}"] if mode == "doc" else [f"tests/lib/{module}"]
    selection = ["--filter", " & ".join(f"!name:{test}" for test in left_out)] if left_out else []
    return [*sable, "test", *where, *selection, "--timeout", str(timeout)]


def passed(status, out):
    # 'sable test' exits 0 only when no test failed; its last line says so.
    return status == 0 and re.search(r"^test result: ok\.", out, re.M) is not None


def main(argv):
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sable = os.environ.get("SABLE") or compiler_tests.default_sable()
    shard, record, listing, planning, timeout = None, None, False, False, 120
    modes, names = list(MODES), []
    i = 0
    try:
        while i < len(argv):
            a = argv[i]
            if a == "--sable":
                sable, i = argv[i + 1], i + 1
            elif a == "--modes":
                modes, i = argv[i + 1].split(","), i + 1
                if any(m not in MODES for m in modes):
                    raise ValueError
            elif a == "--shard":
                index, count = (int(n) for n in argv[i + 1].split("/"))
                if not 1 <= index <= count:
                    raise ValueError
                shard, i = (index, count), i + 1
            elif a == "--timeout":
                timeout, i = int(argv[i + 1]), i + 1
            elif a == "--record":
                record, i = argv[i + 1], i + 1
            elif a == "--list":
                listing = True
            elif a == "--plan":
                planning, i = int(argv[i + 1]), i + 1
            elif a == "--weigh":
                return compiler_tests.weigh(argv[i + 1:], WEIGHTS, WEIGHTS_HEADER)
            elif a in ("-h", "--help"):
                print(__doc__)
                return 0
            elif a.startswith("-"):
                raise IndexError
            else:
                names.append(a)
            i += 1
    except (IndexError, ValueError):
        print(__doc__, file=sys.stderr)
        return 2

    known = modules()
    unknown = [n for n in names if n not in known]
    if unknown:
        print(f"library-tests: not a module of lib/package.sb: {', '.join(unknown)}", file=sys.stderr)
        return 2
    units = [f"{m}:{mode}" for m in (names or known) for mode in modes]

    if planning:
        plan, totals = compiler_tests.shard_plan(units, planning, WEIGHTS)
        for s in range(planning):
            print(f"shard {s + 1}: {totals[s]:.0f}s")
            for unit in units:
                if plan[unit] == s + 1:
                    print(f"    {unit}")
        return 0
    if shard is not None:
        plan, _ = compiler_tests.shard_plan(units, shard[1], WEIGHTS)
        units = [u for u in units if plan[u] == shard[0]]
    if listing:
        for unit in units:
            print(unit + "".join(f"  (skipped{f' {len(tests)} tests' if tests else ''}: {reason})"
                                 for reason, tests in skips(unit)))
        return 0

    runner = [os.path.abspath(sable)] if os.path.exists(sable) else shlex.split(sable)
    if not os.path.exists(runner[0]) and not shutil.which(runner[0]):
        print(f"library-tests: no such sable binary: {sable}", file=sys.stderr)
        return 2

    seconds, failures, not_run = {}, [], []
    github = os.environ.get("GITHUB_ACTIONS") == "true"
    for unit in units:
        reason = skipped(unit)
        if reason:
            not_run.append((unit, reason))
            print(f"skip {unit}: {reason}", flush=True)
            continue
        for reason, tests in skips(unit):  # the tests left out of a unit run
            not_run.append((f"{len(tests)} tests of {unit}", reason))
            print(f"skip {len(tests)} tests of {unit}: {reason}: {', '.join(tests)}", flush=True)
        env = dict(os.environ, **MODES[unit.split(":")[1]])
        started = time.monotonic()
        try:
            run = subprocess.run(command(runner, unit, timeout), cwd=ROOT, env=env, stdin=subprocess.DEVNULL,
                                 stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=3600)
            status, out = run.returncode, run.stdout.decode("utf-8", errors="replace")
        except subprocess.TimeoutExpired as e:
            status, out = None, (e.stdout or b"").decode("utf-8", errors="replace") + "\n(stopped after an hour)\n"
        spent = seconds[unit] = time.monotonic() - started
        ok = passed(status, out)
        if not ok:
            failures.append(unit)
        # A failure's output in full; a pass's in a fold on CI, and what its
        # tests skipped (skip(if:)) and its counts outside it, so that a test
        # that did not run on this runner shows.
        print(f"{'ok  ' if ok else 'FAIL'} {unit} ({spent:.0f}s, exit {status})")
        if ok:
            sys.stdout.write("".join(line for line in out.splitlines(keepends=True)
                                     if re.match(r"^test .* \.\.\. skipped|^test result:", line)))
            if github:
                print(f"::group::the output of {unit}\n{out.rstrip()}\n::endgroup::")
        else:
            sys.stdout.write(out)
        sys.stdout.flush()

    if record:
        with open(record, "w", encoding="utf-8", newline="\n") as f:
            f.writelines(f"{spent:.1f} {unit}\n" for unit, spent in sorted(seconds.items(), key=lambda t: -t[1]))
            # A unit skipped whole weighs nothing, not the median.
            f.writelines(f"0 {unit}\n" for unit, _ in not_run if unit in units)
    lines = [f"{len(seconds) - len(failures)} passed, {len(failures)} failed, {len(not_run)} skipped "
             f"of {len(units)} units ({sum(seconds.values()) / 60:.0f} min)"]
    lines += [f"- FAILED {u}" for u in failures]
    lines += [f"- skipped {u}: {r}" for u, r in not_run]
    print("\n".join(lines))
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8", newline="\n") as f:
            f.write("### The library's tests\n\n" + "\n".join(lines) + "\n")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
