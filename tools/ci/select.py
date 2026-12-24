#!/usr/bin/env python3
"""Chooses what a pull request's CI runs (#629, docs/05 §5.2.17): the tests
its change can reach, and the jobs and shards that run them.

    python -I tools/ci/select.py --base <commit> [--full <why>]
                                 [--sable <binary>] [--output <file>]
                                 [--summary <file>]

The change is what differs from the merge base of HEAD and the base. It is
read by `sable test --affected <base> --list --json`, run twice: in lib/,
for the standard library's tests and doc examples, and in compiler/, for the
compiler's own tests and whether the change reaches its code generator
(`reached`: the reach of compiler/package.sb whose code is the code
generator, and whose tests, run apart, are tests/compiler and the library's;
affected-tests.py's end_to_end_of). Then:

- a change that reaches the code generator, or the runtime, runs the
  end-to-end set: every file of tests/compiler, every module's tests and doc
  examples, and every platform's job;
- otherwise tests/compiler's files are tools/affected-tests.py's plan for
  the change (its layer's for a compiler file, the library's interface for a
  library file, a test file itself), the library's modules those the
  selection in lib/ reaches, and the compiler's unit tests run when the
  selection in compiler/ selects one of them, or a module the compiler
  imports is reached;
- a platform's job runs when what it runs is reached (WASI's modules, the
  mobile tests, the examples cross-built, the editors' files), and is
  skipped, not started, otherwise.

Platforms (#773): macOS and Windows run only for a change that reaches
platform-sensitive code: a file of PLATFORM_PATHS (the runtime, the
compiler's native build and link, the toolchain's discovery, the bootstrap,
the LLVM library's pin),
a source file with an '#if os(...)' or named for a system ('+Windows',
'_posix'), or a test the selection says is for some systems alone. Any other
change runs Linux's jobs only, and macOS's and Windows' are not started.

Everything runs, as on master, when --full says why (a push, a dispatch, the
'ci:full' label), when the change touches CI's own workings (.github/, the
test scripts, the bootstrap, the LLVM library's pin), when there is no merge base, and when the
selection cannot be made (no `sable`, or it fails): the reason is written.

Shards: the full run's counts on each OS, cut in proportion to the weight
(tools/ci/*-test-weights.txt) of what is selected, at least one; a job with
nothing selected has no matrix and does not start.

The outputs (`--output`, GitHub's $GITHUB_OUTPUT) are 'key=value' lines;
the summary (`--summary`, $GITHUB_STEP_SUMMARY) says what was selected, why,
and what was not run. Without --output the outputs are printed. Run from
the repository's root; it exits 0 whatever it chooses, 2 on bad usage.
"""

from __future__ import annotations

import argparse
import importlib.util
import json
import math
import os
import re
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
sys.path.append(str(ROOT / "tools"))
import git_environment  # noqa: E402

git_environment.leave_repository()

FULL_LABEL = "ci:full"

# Each OS's shards in a full run: what ci.yml's matrices had.
COMPILER_SHARDS = {"ubuntu-24.04": 3, "macos-15": 6, "windows-2025": 3}
LIBRARY_SHARDS = {"ubuntu-24.04": 4, "macos-15": 5, "windows-2025": 4}
# The Linux shard that runs the case needing clang 20, in a full run.
CLANG20_CASE = "tests/compiler/codegen/vectorization-tests.sb"

# What CI is run by: a change here runs everything.
CI_INPUTS = (".github/", "tools/ci/select.py", "tools/compiler-tests.py", "tools/library-tests.py",
             "tools/affected-tests.py", "tools/sable_executable.py", "tools/git_environment.py",
             "tools/bootstrap/", "action.yml", "tools/llvm/release.txt")

# The jobs that run only some of the library's tests, by the modules they run.
WASI_MODULES = {"Sable.Core", "Sable.Text", "Sable.IO.Hashing", "Sable.Math", "Sable.Concurrency",
                "Sable.Net", "Sable.Math.Geometry"}
MOBILE_MODULES = {"Sable.Core", "Sable.Math.Geometry"}
TSAN_MODULES = {"Sable.Collections", "Sable.Concurrency"}
VECTOR_MODULES = {"Sable.Core", "Sable.Collections", "Sable.IO.Hashing", "Sable.Math", "Sable.Text",
                  "Sable.Serialize.Csv", "Sable.Serialize.Json"}
CROSS_EXAMPLES = ("examples/01-hello.sb", "examples/02-shapes.sb")

# What is built or behaves otherwise on each system (#773): a change to one
# of these runs macOS's and Windows' jobs too. The one list of them; a
# source file is also sensitive by what it says (PLATFORM_NAME, '#if os(').
PLATFORM_PATHS = (
    "runtime/", "tools/bootstrap/", "tools/llvm/release.txt", ".github/", "tools/lldb/", "tools/gdb/", "tools/android/",
    "compiler/src/CodeGen/Native", "compiler/src/CodeGen/StaticObjects.sb", "compiler/src/CodeGen/LlvmEmitterCAbi.sb",
    "compiler/src/CodeGen/DeviceRun.sb", "compiler/src/Driver/Toolchains.sb", "compiler/src/Driver/Sysroots.sb",
    "compiler/src/Driver/MinimumOs.sb", "compiler/src/Driver/Build/CodegenPool.sb",
)
PLATFORM_NAME = re.compile(r"(^|[/_+.-])(windows|win32|macos|darwin|posix|linux|apple|ios|android)([/_+.-]|$)", re.I)
PLATFORM_CONDITION = re.compile(r"^\s*#(?:if|elseif)\b.*\bos\(", re.M)
# Each job's systems, in a full run; LINUX those it keeps otherwise.
MACOS = "macos-15"
ALL_OSES = ["ubuntu-24.04", "macos-15", "windows-2025"]
TEST_OSES = ["ubuntu-24.04", "ubuntu-24.04-arm", "macos-15", "windows-2025"]
LINUX = ("ubuntu-24.04", "ubuntu-24.04-arm")

# Each job ci.yml can skip, and what it is.
JOBS = {
    "test": "the runtime compiled, the formatting check and the steps below (Test)",
    "vectorised": "the library's vectorised code at each width (a step of Test)",
    "symbols-interface": "tests/compiler/symbols against the library's interface (a step of Test)",
    "unit-tests": "the compiler's unit tests (compiler/tests)",
    "browser": "the browser case on the compiler in Sable",
    "wasi": "WASI",
    "ios": "iOS",
    "android": "Android",
    "cross": "Linux arm64 and Windows x64, cross-built",
    "tsan": "ThreadSanitizer",
    "numpy": "NumPy conformance",
    "vscode": "the VS Code extension",
}


def _load(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def git(*args: str) -> subprocess.CompletedProcess:
    return subprocess.run(["git", *args], cwd=ROOT, capture_output=True, text=True, encoding="utf-8")


class Plan:
    """What a pull request's CI runs."""

    def __init__(self) -> None:
        self.full: str | None = None
        self.end_to_end: str | None = None
        self.changed: list[str] = []
        self.compiler_tests: dict[str, str] = {}   # a file of tests/compiler -> why
        self.library: dict[str, str] = {}          # a module -> why
        self.jobs: dict[str, str | None] = {job: None for job in JOBS}
        self.notes: list[str] = []
        self.unmapped: list[str] = []
        self.platforms: str | None = None          # why macOS and Windows run, or None


    def run_everything(self, why: str) -> None:
        self.full = why
        self.platforms = why
        self.compiler_tests = {"tests/compiler": why}
        self.end_to_end = self.end_to_end or why
        for job in JOBS:
            self.jobs[job] = why


def affected(sable: str, base: str, directory: str, doc: bool) -> dict:
    """`sable test --affected` run in a directory of the repository, its JSON;
    raises RuntimeError with what it said when it fails."""
    command = [sable, "test", "--affected", base, "--list", "--json"] + (["--doc"] if doc else [])
    env = dict(os.environ, SABLE_LIBRARY_SOURCE=str(ROOT))
    result = subprocess.run(command, cwd=ROOT / directory, capture_output=True, text=True, encoding="utf-8", env=env)
    if result.returncode != 0:
        raise RuntimeError(f"`sable test --affected` in {directory}/ failed ({result.returncode}): "
                           f"{(result.stderr or result.stdout).strip()[-2000:]}")
    start = result.stdout.find("{")
    if start < 0:
        raise RuntimeError(f"`sable test --affected` in {directory}/ wrote no JSON: {result.stdout.strip()[-2000:]}")
    return json.loads(result.stdout[start:])


def compiler_imports() -> set[str]:
    """The library's modules the compiler imports."""
    found: set[str] = set()
    for path in (ROOT / "compiler").rglob("*.sb"):
        if "target" in path.relative_to(ROOT / "compiler").parts:
            continue
        found |= set(re.findall(r"^import (Sable\.[A-Za-z0-9.]+)", path.read_text(encoding="utf-8", errors="replace"), re.M))
    return found


def platform_sensitive(changed: list[str], selections: list[dict]) -> str | None:
    """Why the change needs macOS and Windows (#773), or None."""
    for f in changed:
        if f.startswith(PLATFORM_PATHS):
            return f"{f} is built or behaves otherwise on each system"
        if f.endswith((".sb", ".c", ".h")) and PLATFORM_NAME.search(f.rsplit("/", 1)[-1].rsplit(".", 1)[0]):
            return f"{f} is named for a system"
        if f.endswith(".sb") and (ROOT / f).is_file():
            if PLATFORM_CONDITION.search((ROOT / f).read_text(encoding="utf-8", errors="replace")):
                return f"{f} has an '#if os(...)'"
    for selection in selections:
        for test in selection.get("tests", []):
            if test.get("platforms"):
                return f"{test['name']} is selected on {', '.join(test['platforms'])} alone ({test['reason']})"
    return None


def choose(changed: list[str], lib: dict, compiler: dict, modules: list[str]) -> Plan:
    """The plan for the change: 'lib' and 'compiler' are the selections
    `sable test --affected --list --json` made in lib/ and compiler/;
    'modules' the library's, as lib/package.sb lists them."""
    plan = Plan()
    plan.changed = changed
    if not changed:
        plan.notes.append("nothing changed")
        return plan
    ci = next((f for f in changed if f.startswith(CI_INPUTS)), None)
    if ci:
        plan.run_everything(f"{ci} is part of how CI runs")
    for selection, where in ((lib, "lib"), (compiler, "compiler")):
        plan.unmapped += [f"{where}/: {line}" for line in selection.get("unmapped", [])]
        if selection.get("everything") and "merge base" in selection["everything"]:
            plan.run_everything(selection["everything"])
    if plan.full:
        return plan
    plan.platforms = platform_sensitive(changed, [lib, compiler])

    # The end-to-end set: the compiler's code generator reached, or the
    # runtime, which every program built links.
    affected_tests = _load("affected_tests", ROOT / "tools" / "affected-tests.py")
    code_generator = affected_tests.end_to_end_of(compiler)
    if code_generator is not None:
        plan.end_to_end = code_generator or None
    else:
        # A release before the field: every compiler source is taken to reach it.
        source = next((f for f in changed if f.startswith("compiler/src/")), None)
        if source:
            plan.end_to_end = f"{source} (a compiler change; this sable says nothing of its code generator)"
    runtime = next((f for f in changed if f.startswith("runtime/")), None)
    if runtime and not plan.end_to_end:
        plan.end_to_end = f"{runtime} (the runtime every program links)"

    # The library's modules the selection in lib/ reaches.
    reached: dict[str, str] = {}
    for test in lib.get("tests", []):
        name = test["name"].rsplit("/", 1)[-1]
        if name in modules and name not in reached:
            reached[name] = test["reason"]
    selection = {}
    for test in lib.get("tests", []):
        if test["kind"] == "program" and test["reason"].startswith(("lib/", "tests/lib/")):
            selection.setdefault(test["name"].rsplit("/", 1)[-1], set()).add(test["reason"])
    rules = affected_tests.plan_for(changed, affected_tests.Index(), selection if lib.get("everything") is None else None,
                                    end_to_end=plan.end_to_end is not None)
    plan.unmapped += [f"tests/compiler: {line}" for line in rules.unmapped]

    if plan.end_to_end:
        why = plan.end_to_end
        plan.compiler_tests = {"tests/compiler": why}
        plan.library = {module: why for module in modules}
        for job in JOBS:
            plan.jobs[job] = why
        return plan

    for test, whys in sorted(rules.tests.items()):
        plan.compiler_tests[f"tests/compiler/{test}"] = sorted(whys)[0]
    if lib.get("everything"):
        plan.library = {module: lib["everything"] for module in modules}
    else:
        plan.library = dict(reached)
    for module, whys in sorted({**rules.modules, **rules.importers}.items()):
        if module in modules:
            plan.library.setdefault(module, sorted(whys)[0])
    plan.library = dict(sorted(plan.library.items()))

    def job(name: str, why: str | None) -> None:
        if why and not plan.jobs[name]:
            plan.jobs[name] = why

    def module_in(wanted: set[str]) -> str | None:
        hit = sorted(wanted & set(plan.library))
        return f"{hit[0]}'s tests: {plan.library[hit[0]]}" if hit else None

    def changed_under(*prefixes: str) -> str | None:
        return next((f for f in changed if f.startswith(prefixes)), None)

    def compiler_test(path: str) -> str | None:
        return next((f"{test}: {why}" for test, why in plan.compiler_tests.items()
                     if path == test or path.startswith(test + "/")), None)

    used = compiler_imports() & set(reached)
    job("unit-tests", (f"{compiler['tests'][0]['name']} of compiler/: {compiler['tests'][0]['reason']}"
                       if compiler.get("count") else None)
        or (f"{sorted(used)[0]}, which the compiler imports: {reached[sorted(used)[0]]}" if used else None))
    job("browser", compiler_test("tests/compiler/cli/browser-tests.sb"))
    job("wasi", module_in(WASI_MODULES) or compiler_test("tests/compiler/codegen/wasi-tests.sb")
        or changed_under(CROSS_EXAMPLES[0]))
    job("ios", module_in(MOBILE_MODULES) or compiler_test("tests/compiler/codegen/mobile-tests.sb"))
    job("android", module_in(MOBILE_MODULES) or compiler_test("tests/compiler/codegen/mobile-tests.sb")
        or changed_under("tools/android/", CROSS_EXAMPLES[0]))
    job("cross", changed_under(*CROSS_EXAMPLES))
    job("tsan", module_in(TSAN_MODULES) or changed_under("tools/tsan/"))
    job("vectorised", module_in(VECTOR_MODULES))
    job("symbols-interface", compiler_test("tests/compiler/symbols/core-library.sb") or changed_under("lib/"))
    job("numpy", changed_under("lib/Sable.Math.Tensors/", "tests/lib/Sable.Math.Tensors/", "tools/conformance/tensors/"))
    # The grammar's test reads every source file of the repository.
    job("vscode", changed_under("editors/") or next((f for f in changed if f.endswith(".sb")), None))
    job("test", next((f"{f} (formatting)" for f in changed if f.endswith(".sb")), None)
        or plan.jobs["vectorised"] or plan.jobs["symbols-interface"])
    return plan


def weights(path: Path) -> dict[str, float]:
    found: dict[str, float] = {}
    if path.exists():
        for line in path.read_text(encoding="utf-8").splitlines():
            parts = line.split(maxsplit=1)
            if len(parts) == 2 and not line.startswith("#"):
                try:
                    found[parts[1].strip()] = float(parts[0].rstrip("s"))
                except ValueError:
                    pass
    return found


def shard_counts(selected: list[str], every: list[str], weighed: dict[str, float], full: dict[str, int]) -> dict[str, int]:
    """Each OS's shards for 'selected' of 'every': the full run's, cut in
    proportion to their weight (a unit not weighed weighs the median)."""
    if not selected:
        return {}
    known = sorted(weighed.values())
    median = known[(len(known) - 1) // 2] if known else 1.0
    total = sum(weighed.get(unit, median) for unit in every) or 1.0
    part = sum(weighed.get(unit, median) for unit in selected)
    # No more shards than units, so that none is started empty.
    return {os_name: max(1, min(count, len(selected), math.ceil(count * part / total - 1e-9))) for os_name, count in full.items()}


def split_macos(outputs: dict[str, str], name: str, include: list[dict]) -> None:
    """A matrix as two outputs, `name` and `name`-macos: macOS's jobs are
    jobs of their own in ci.yml, as GitHub runs again every job that needs
    one it runs again, and macOS's often have to be (no runner)."""
    for key, entries in ((name, [e for e in include if e["os"] != MACOS]),
                         (f"{name}-macos", [e for e in include if e["os"] == MACOS])):
        outputs[key] = json.dumps({"include": entries}) if entries else ""


def matrices(plan: Plan, modules: list[str]) -> dict[str, str]:
    """The outputs ci.yml reads."""
    if plan.full:
        plan.library = {module: plan.full for module in modules}
    compiler_tests = _load("compiler_tests", ROOT / "tools" / "compiler-tests.py")
    every_file = compiler_tests.test_files(compiler_tests.DEFAULT_PATHS)
    whole = "tests/compiler" in plan.compiler_tests
    selected_files = every_file if whole else compiler_tests.test_files(sorted(plan.compiler_tests))
    counts = shard_counts(selected_files, every_file, weights(ROOT / "tools/ci/compiler-test-weights.txt"),
                          COMPILER_SHARDS)
    # The case needing clang 20 runs on Linux's second shard in a full run;
    # with fewer, in the shard that has its file.
    clang20 = None
    if CLANG20_CASE in selected_files and "ubuntu-24.04" in counts:
        if whole:
            clang20 = min(2, counts["ubuntu-24.04"])
        else:
            plan_of, _ = compiler_tests.shard_plan(selected_files, counts["ubuntu-24.04"])
            clang20 = plan_of[CLANG20_CASE]
    counts = {o: n for o, n in counts.items() if plan.platforms or o in LINUX}
    include = []
    for os_name, count in counts.items():
        for shard in range(1, count + 1):
            entry = {"os": os_name, "shard": shard, "shards": count}
            if os_name == "ubuntu-24.04" and shard == clang20:
                entry["clang20"] = True
            include.append(entry)
    outputs = {
        "full": "true" if plan.full else "false",
        "compiler-paths": "" if whole else " ".join(sorted(plan.compiler_tests)),
    }
    split_macos(outputs, "compiler-matrix", include)
    every_unit = [f"{m}:{mode}" for m in modules for mode in ("default", "doc")]
    selected_units = [f"{m}:{mode}" for m in plan.library for mode in ("default", "doc")]
    counts = shard_counts(selected_units, every_unit, weights(ROOT / "tools/ci/library-test-weights.txt"), LIBRARY_SHARDS)
    include = [{"os": os_name, "shard": shard, "shards": count} for os_name, count in counts.items()
               for shard in range(1, count + 1) if plan.platforms or os_name in LINUX]
    outputs["library-modules"] = "" if set(plan.library) == set(modules) else " ".join(plan.library)
    split_macos(outputs, "library-matrix", include)
    for job in JOBS:
        outputs[job] = "true" if plan.jobs[job] else "false"
    # macOS's and Windows' jobs (#773): the iOS simulator and the
    # Windows-run cross-build are theirs alone.
    if not plan.platforms:
        outputs["ios"] = "false"
        outputs["cross"] = "false"
    outputs["oses"] = json.dumps([o for o in ALL_OSES if o != MACOS and (plan.platforms or o in LINUX)])
    outputs["test-oses"] = json.dumps([o for o in TEST_OSES if o != MACOS and (plan.platforms or o in LINUX)])
    outputs["macos"] = "true" if plan.platforms else "false"
    return outputs


def summary(plan: Plan, outputs: dict[str, str], modules: list[str]) -> str:
    lines = ["## What this run tests (#629)", ""]
    if plan.full:
        lines += [f"**Everything**: {plan.full}.", ""]
    else:
        lines += [f"**A selection** of {len(plan.changed)} changed file(s), from the merge base with the base branch "
                  f"(`sable test --affected`, docs/05 §5.2.17). Label the pull request `{FULL_LABEL}` and push, "
                  "or dispatch the workflow, to run everything; master runs everything after the merge.", ""]
        lines += [f"- Platforms: {'Linux, macOS and Windows: ' + plan.platforms if plan.platforms else 'Linux alone: no change reaches platform-sensitive code (tools/ci/select.py, PLATFORM_PATHS); macOS and Windows are not started'}"]
        lines += [f"- End-to-end set (tests/compiler, every module's tests, every platform): "
                  f"{'**yes**, ' + plan.end_to_end if plan.end_to_end else 'no: no change reaches the code generator or the runtime'}"]
        compiler = [e for key in ("compiler-matrix", "compiler-matrix-macos") if outputs[key] for e in json.loads(outputs[key])["include"]]
        library = [e for key in ("library-matrix", "library-matrix-macos") if outputs[key] for e in json.loads(outputs[key])["include"]]

        def shards(include: list[dict]) -> str:
            per = {}
            for entry in include:
                per[entry["os"]] = entry["shards"]
            return ", ".join(f"{os_name} {count}" for os_name, count in per.items()) or "none: not started"

        lines += [f"- tests/compiler: {'every file' if 'tests/compiler' in plan.compiler_tests else f'{len(plan.compiler_tests)} file(s) or directories'}; shards {shards(compiler)}"]
        lines += [f"- The library's tests and doc examples: {len(plan.library)} of {len(modules)} modules; shards {shards(library)}"]
        lines += ["", "| Job | Runs | Why |", "|---|---|---|"]
        for job, what in JOBS.items():
            why = plan.jobs[job]
            if job in ("ios", "cross") and not plan.platforms:
                why = None
            lines.append(f"| {what} | {'yes' if why else 'no'} | {why.replace('|', '/') if why else 'nothing it runs is reached'} |")
        if plan.compiler_tests and "tests/compiler" not in plan.compiler_tests:
            lines += ["", "<details><summary>tests/compiler files selected</summary>", ""]
            lines += [f"- `{test}` <- {why}" for test, why in plan.compiler_tests.items()]
            lines += ["", "</details>"]
        if plan.library and len(plan.library) < len(modules):
            lines += ["", "<details><summary>Library modules selected</summary>", ""]
            lines += [f"- `{module}` <- {why}" for module, why in plan.library.items()]
            lines += ["", "</details>"]
        not_run = [m for m in modules if m not in plan.library]
        if not_run and len(not_run) < len(modules):
            lines += ["", f"Not run: the tests of {len(not_run)} module(s) no change reaches."]
    lines += ["", f"Always run: the compiler's build{' on every platform' if plan.platforms else ' on Linux'}, the syntax's generated files, the bootstrap."]
    if plan.unmapped:
        lines += ["", "<details><summary>Changed files no test is mapped to</summary>", ""]
        lines += [f"- {line}" for line in plan.unmapped]
        lines += ["", "</details>"]
    for note in plan.notes:
        lines += ["", note]
    return "\n".join(lines) + "\n"


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base", help="the base branch's commit the change is measured from")
    parser.add_argument("--full", help="run everything, for this reason")
    parser.add_argument("--sable", help="the `sable` that selects (default: $SABLE)")
    parser.add_argument("--output", help="where the outputs go ($GITHUB_OUTPUT); printed otherwise")
    parser.add_argument("--summary", help="where the summary goes ($GITHUB_STEP_SUMMARY); printed otherwise")
    args = parser.parse_args(argv)
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")

    library_tests = _load("library_tests", ROOT / "tools" / "library-tests.py")
    modules = library_tests.modules()
    plan = Plan()
    try:
        if args.full:
            plan.run_everything(args.full)
        elif not args.base:
            plan.run_everything("no base to compare with")
        elif git("merge-base", "HEAD", args.base).returncode != 0:
            plan.run_everything(f"HEAD and {args.base} have no merge base (a shallow checkout?)")
        else:
            sable = args.sable or os.environ.get("SABLE")
            if not sable:
                raise RuntimeError("no `sable` to select with (--sable or $SABLE)")
            lib = affected(sable, args.base, "lib", doc=True)
            compiler = affected(sable, args.base, "compiler", doc=False)
            plan = choose(sorted(set(lib.get("changed", [])) | set(compiler.get("changed", []))), lib, compiler, modules)
    except Exception as e:  # anything that stops the selection runs everything
        plan = Plan()
        plan.run_everything(f"the selection failed, so everything runs: {e}")

    outputs = matrices(plan, modules)
    text = summary(plan, outputs, modules)
    if args.output:
        with open(args.output, "a", encoding="utf-8", newline="\n") as f:
            f.writelines(f"{key}={value}\n" for key, value in outputs.items())
    else:
        for key, value in outputs.items():
            print(f"{key}={value}")
    if args.summary:
        with open(args.summary, "a", encoding="utf-8", newline="\n") as f:
            f.write(text)
    else:
        print()
        print(text)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
