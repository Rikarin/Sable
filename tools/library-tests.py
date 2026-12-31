#!/usr/bin/env python3
"""Runs the standard library's own tests: each module of lib/package.sb's
tests (tests/lib/<Module>) in AGENTS.md's modes, and its doc examples.

    python -I tools/library-tests.py [--sable <binary>] [--shard <i>/<n>]
                                     [--modes <mode,...>] [--record <file>]
                                     [--list | --plan <n>] [<Module>...]
    python -I tools/library-tests.py --weigh <record>...

A unit is a module in a mode, '<Module>:<mode>':

    default        sable test tests/lib/<Module>
    doc            sable test --doc --deny-warnings lib/<Module>: an example
                   that warns is one its reader is warned of too

Each unit is one `sable test` run (its tests side by side on the processors),
one unit after another; one that takes over LIMIT seconds is stopped, with
all it started, and has failed. `sable test` runs every test with the shared check
on (SABLE_CHECK_SHARED=1, docs/02 §2.7), so no mode sets it. A unit that cannot run is skipped and named with its
reason (SKIPS below), never passed in silence: a unit whose run had no test
at all, none passed and none skipped, has failed.

Options:
    --sable <binary>  the `sable` that runs them (default: $SABLE, else
                      compiler/target/dev/sable, else the release one's)
    --modes <list>    the modes, comma-separated (default: both)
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
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
WEIGHTS = os.path.join(ROOT, "tools", "ci", "library-test-weights.txt")
WEIGHTS_HEADER = (
    "# Seconds each unit of the library's tests ('<Module>:<mode>', one\n"
    "# 'sable test' run) took, the most of any OS, by which\n"
    "# tools/library-tests.py --shard balances the shards. Written by\n"
    "# 'tools/library-tests.py --weigh' from the records of runs (CI's shards\n"
    "# upload theirs); a unit not listed weighs the median.\n")

# The most seconds a unit may take: some six times what the longest does in
# CI, and a third of what the CI job has for all of its shard (ci.yml), so
# that a unit that hangs is named, with what it said.
LIMIT = 1200

MODES = {
    "default": {},
    "doc": {},
}

# What is not run, and why: '<Module>:<mode>' (or '<Module>:*' for every
# mode), the OS ('linux', 'macos', 'windows') when only that runner cannot
# run it, the reason, and the tests left out (their whole names), or None
# for the whole unit. Each says what would let it run. A test of tests/lib
# skips itself where a runner lacks what it needs (skip(if:)), and so does a
# doc example, by its info string ('```sable !os(windows)', '```sable
# skip(if: ...)', docs/05 §5.2): neither is named here.
# That a module has no tests is not said here: it is looked up (skips), so
# that its first test is run.
SKIPS = []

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


def has_tests(module):
    return any(name.endswith(".sb") for _, _, names in os.walk(os.path.join(ROOT, "tests", "lib", module)) for name in names)


def skips(unit):
    """What of the unit is not run on this runner: (reason, tests or None)."""
    module, mode = unit.split(":")
    if mode == "default" and not has_tests(module):
        return [(f"no tests in tests/lib/{module} yet", None)]
    return [(reason, tests) for key, os_name, reason, tests in SKIPS
            if key in (unit, f"{module}:*") and os_name in (None, this_os())]


def skipped(unit):
    """The reason the whole unit is not run on this runner, or None."""
    return next((reason for reason, tests in skips(unit) if tests is None), None)


def command(sable, unit, timeout):
    module, mode = unit.split(":")
    left_out = [test for _, tests in skips(unit) for test in tests or []]
    where = ["--doc", "--deny-warnings", f"lib/{module}"] if mode == "doc" else [f"tests/lib/{module}"]
    selection = ["--filter", " & ".join(f"!name:{test}" for test in left_out)] if left_out else []
    return [*sable, "test", *where, *selection, "--timeout", str(timeout)]


def passed(status, out):
    # 'sable test' exits 0 only when no test failed; its last line says so.
    return status == 0 and re.search(r"^test result: ok\.", out, re.M) is not None


def has_run(unit, out):
    """Whether the unit's run had a test: one that passed, or that skipped
    itself (skip(if:)), saying why. A unit whose tests SKIPS leaves out may
    have none left. `sable test` calls a run of no test ok."""
    said = "".join(re.findall(r"^test result: .*$", out, re.M))
    return bool(skips(unit)) or any(int(count) for count in re.findall(r"(\d+) (?:passed|skipped)\b", said))


def stop(process):
    """Ends a process run_unit started, and what it started."""
    if os.name == "nt":
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    else:
        try:
            os.killpg(process.pid, 9)
        except OSError:
            pass
    if process.poll() is None:
        process.kill()
    process.wait()


def run_unit(arguments, env, limit):
    """Runs a unit's command for at most so many seconds: its exit status
    (None when it was stopped) and its output. The output goes to a file, not
    a pipe, whose end would come only once all that holds it had ended."""
    with tempfile.TemporaryFile() as out:
        process = subprocess.Popen(arguments, cwd=ROOT, env=env, stdin=subprocess.DEVNULL,
                                   stdout=out, stderr=subprocess.STDOUT, start_new_session=True)
        note = ""
        try:
            status = process.wait(timeout=limit)
        except subprocess.TimeoutExpired:
            stop(process)
            status, note = None, f"\n(stopped after {limit} seconds)\n"
        except BaseException:  # Ctrl-C, which a session of its own does not get
            stop(process)
            raise
        out.seek(0)
        return status, out.read().decode("utf-8", errors="replace") + note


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
        status, out = run_unit(command(runner, unit, timeout), env, LIMIT)
        spent = seconds[unit] = time.monotonic() - started
        ok = passed(status, out)
        if ok and not has_run(unit, out):
            ok = False
            out = out.rstrip("\n") + f"\nlibrary-tests: {unit} has no tests: none passed and none was skipped (what is not run is named in SKIPS)\n"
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
