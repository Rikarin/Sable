#!/usr/bin/env python3
"""Says which tests a change can affect, and runs them.

    tools/affected-tests.py                  the plan for this branch's change
    tools/affected-tests.py --run            ...and runs it
    tools/affected-tests.py --base REF       changed since REF (default: the
                                             merge base with origin/master)
    tools/affected-tests.py --files A B ...  for these files instead (their
                                             paths from where it is run)
    tools/affected-tests.py --benchmarks     the benchmarks it can reach

A change is what differs from the base: commits, staged and unstaged edits,
and new files. Each changed file is mapped to what tests it:

- a test file of the compiler's (tests/compiler/<layer>/<name>.sb or its
  .out) to that file;
- a compiler file (compiler/src/<Layer>/...) to its layer's tests:
  tests/compiler/syntax/, symbols/, sil/ or lsp/, and codegen/, cli/ and
  packages/ for CodeGen and the Driver (compiler/src/main.sb and
  Library.sb too); to the test files of the other layers whose name shares
  a word of its file's name; and, when the change reaches the compiler's
  code generator, to a fixed set of test files that build the library and
  the examples. Whether it does is `sable test --affected <base> --list
  --json`'s `reached`, run in compiler/: the reach of compiler/package.sb
  whose tests, run apart, are tests/compiler/ and the library's (docs/05
  §5.2.17, end_to_end_of); without it, a change to the front end or the
  back end is taken to;
- a file of the compiler's (compiler/src/, its tests and its fuzz targets)
  to the compiler's unit tests, compiler/tests: the test modules that same
  selection in compiler/ has, or all of them without it. They are one
  program, so --run runs all of them where one is selected, as CI does
  (`sable test compiler/fuzz compiler/src compiler/tests`, whose build takes
  minutes);
- a runtime file to the codegen/ test files that build native code, those
  its name matches, and the library modules it serves;
- a library module's file (lib/Sable.<M>/...) to that module's tests, the
  tests of the modules that depend on it, its doc examples, its coverage and
  the test files that hold the library's interface; Sable.Core is imported
  by every module, so a change there runs Sable.Core alone. Which tests depend on it is `sable test --affected <base>
  --list --json`'s selection, run in lib/ (docs/05 §5.2.17), when a
  compiler is built and the change is a branch's; else this script's own
  scan of the library's imports;
- a file a reach of lib/package.sb names to the tests of the modules it
  names;
- a file of the FIDO2 conformance server's, or a module it is a test of
  (WEBAUTHN_MODULES) whose tests are reached, to the server's tests,
  tools/conformance/webauthn;
- a file a case of tests/compiler names, `{root}/<path>` in it or in its
  '//@ files:', itself, by a directory it is in or by a pattern, to that
  case's file (#4196); but for the cases marked nightly and the one that
  reads every file of the repository to test the parser;
- a Markdown file with a ```sable block to the test file that parses each
  such block of the repository, and docs/diagnostics/ to the one that runs its
  examples;
- examples, benchmarks, the debuggers' formatters, the tests' own programs and
  the syntax's sources to the test files that check them (PATH_TESTS).

`--benchmarks` prints instead the benchmarks (benchmarks/library/ and
programs/) the change can reach, which tools/bench/compare.py --base times
against the base (benchmarks_for): every one for a change to the compiler
(but its language server), to Sable.Core or Sable.Testing, or to a runtime
file that serves Sable.Core; else those that import a changed module, or a
module that imports it, and those whose own folder changed.

The compiler's test files run with tools/compiler-tests.py, the rest with
`sable` (tools/sable_executable.py's: $SABLE, else compiler/target/dev/sable,
else the release one's). They test this checkout's lib/ and runtime/, not
the copies the `sable` was built with: SABLE_LIBRARY_SOURCE is set to the
checkout, unless it is set already. The plan is a floor, not a ceiling: AGENTS.md still
asks for every test whose expected text a change alters (grep tests/ for the
old text), and CI runs the rest. A file nothing maps is listed, a Markdown file
too, so it is seen rather than skipped. Runs at a lower priority, one after another; exits 1 if
anything fails.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
from collections import defaultdict
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.append(str(ROOT / "tools"))
import git_environment  # noqa: E402
import sable_executable  # noqa: E402

git_environment.leave_repository()

TESTS = "tests/compiler"
# The directories of tests/compiler that test each layer of compiler/src.
LAYERS = {
    "Syntax": ["syntax"],
    "Symbols": ["symbols"],
    "SIL": ["sil"],
    "CodeGen": ["codegen", "cli", "packages"],
    "Driver": ["codegen", "cli", "packages"],
    "LanguageServer": ["lsp"],
}
SABLE = Path(sable_executable.sable("Debug", missing_ok=True))

# What every change to the front end or the back end can break: the library
# built and checked, from its source and its interface, and whole programs.
COMPILER_SMOKE = ["codegen/library-tests.sb", "codegen/example-program-tests.sb",
                  "symbols/core-library.sb", "symbols/library-source.sb",
                  "packages/build-cache-tests.sb"]
# What holds the library's interface (AGENTS.md, "The library's interface").
LIBRARY_INTERFACE = ["symbols/core-library.sb", "symbols/library-source.sb",
                     "packages/build-cache-tests.sb"]
# Test files that build and run native code, for any runtime change.
RUNTIME_SMOKE = ["codegen/native-tests.sb", "codegen/panic-tests.sb",
                 "codegen/runtime-profile-tests.sb", "codegen/library-tests.sb"]

# The library modules a runtime file serves, by the first word of its name
# (runtime_word). Those of CORE_RUNTIME serve Sable.Core.
RUNTIME_MODULES = {
    "net": ["Sable.Net"], "sockets": ["Sable.Net"],
    "ipc": ["Sable.IO.Ipc", "Sable.IO.Ports"],
    "fs": ["Sable.IO"], "files": ["Sable.IO"], "watch": ["Sable.IO"],
    "io": ["Sable.IO", "Sable.Core"],
    "terminal": ["Sable.IO"],
    "process": ["Sable.Process"],
    "tasks": ["Sable.Concurrency"], "frames": ["Sable.Concurrency"],
    "threads": ["Sable.Concurrency"], "locks": ["Sable.Concurrency"], "epochs": ["Sable.Concurrency"],
    "parallel": ["Sable.Concurrency"], "watchdog": ["Sable.Concurrency"],
    "foreign": ["Sable.Concurrency", "Sable.Interop"],
    "topology": ["Sable.Concurrency"],
    "crypto": ["Sable.Crypto"], "ciphers": ["Sable.Crypto"],
    "trust": ["Sable.Crypto.X509"], "keystore": ["Sable.Crypto", "Sable.Crypto.X509"],
    "processor": ["Sable.Core", "Sable.IO.Hashing", "Sable.Crypto"],
    "dlpack": ["Sable.Math.Tensors"],
    "audio": ["Sable.Audio"],
    "plugins": ["Sable.Interop"],
    "diagnostics": ["Sable.Diagnostics"],
}
# The runtime files that serve Sable.Core, by the same word: what every program
# has, and what the compiler calls for it.
CORE_RUNTIME = {"arrays", "console", "coverage", "exclusivity", "executors", "hashing", "inline", "internal", "leaks", "libc", "lines",
                "memory", "metadata", "objects", "page", "parent", "platform", "posix", "profile", "random", "references",
                "runtime", "session", "streams", "strings", "symbols", "traps", "wasi", "wide", "win32"}


def runtime_word(stem: str) -> str:
    """The word a runtime file is known by: its name's first, after
    'platform_' or 'sable_' ('platform_ipc_posix' -> 'ipc'; 'platform_posix' ->
    'posix')."""
    return re.sub(r"^(platform|sable)_", "", stem).split("_")[0]


def built_elsewhere(stem: str) -> bool:
    """Whether only another system than this one builds the runtime file."""
    windows = sys.platform == "win32"
    return stem.endswith("_wasi") or stem.endswith("_win32") and not windows or stem.endswith("_posix") and windows


def modules_served(stem: str) -> list[str]:
    """The library modules a runtime file serves; Sable.Core for one that is
    in neither list, which plan_for says."""
    return RUNTIME_MODULES.get(runtime_word(stem), ["Sable.Core"])

# Other paths, by prefix, to test files of tests/compiler.
PATH_TESTS = [
    ("docs/diagnostics/", ["cli/explain-tests.sb"]),
    ("lib/package.sb", ["cli/library-tiers.sb"]),
    ("compiler/src/Syntax/Syntax.xml", ["syntax"]),
    ("compiler/src/Syntax/SyntaxKinds.txt", ["syntax"]),
    ("compiler/src/Syntax/ErrorCodes.txt", ["cli/explain-tests.sb"]),
    ("tools/syntax/", ["syntax"]),
    ("examples/ssg", ["codegen/static-site-tests.sb"]),
    ("examples/browser-canvas", ["cli/browser-tests.sb"]),
    ("runtime/browser/", ["cli/browser-tests.sb"]),
    ("examples/", ["codegen/example-program-tests.sb", "symbols/example-check.sb"]),
    ("benchmarks/", ["cli/bench-runner-tests.sb"]),
    ("tools/lldb/", ["codegen/debugger-formatter-tests.sb", "codegen/debugger-tests.sb"]),
    ("tools/gdb/", ["codegen/debugger-tests.sb", "codegen/gdb-tests.sb", "cli/gdb-scripts-tests.sb"]),
    ("tests/programs/", ["codegen/json-program-tests.sb", "sil/corpus-lowering.sb"]),
    ("tests/negative/", ["symbols/negative.sb", "syntax/formatter-negative.sb"]),
    ("tests/corpus/", ["syntax/corpus.sb", "syntax/roundtrip-corpus.sb", "symbols/corpus.sb",
                       "symbols/corpus-together.sb", "sil/corpus-lowering.sb"]),
]
# The syntax's sources, from which tools/syntax/generate.sb writes its files.
SYNTAX_SOURCES = ("compiler/src/Syntax/Syntax.xml", "compiler/src/Syntax/SyntaxKinds.txt",
                  "compiler/src/Syntax/ErrorCodes.txt", "tools/syntax/")

# Words too common in test and source file names to say two things are related.
COMMON_WORDS = {"tests", "test", "lowering", "library", "more", "sable", "builder",
                "binder", "model", "kind", "check", "checker", "pass", "passes",
                "info", "data", "node", "nodes", "type", "types", "value", "values",
                "helpers", "extensions", "options", "context", "syntax", "symbol",
                "symbols", "program", "programs", "native", "build", "error", "errors",
                "platform", "posix", "win32", "wasi", "runtime", "sable_runtime", "command"}

IMPORT = re.compile(r"^import (Sable\.[A-Za-z0-9.]+)", re.M)


# A path of the repository in a case: up to what cannot be in one.
ROOTED = re.compile(r"\{root\}/([\w.+*/-]*[\w*])")


def matcher(pattern: str) -> re.Pattern:
    """A pattern of '//@ files:', or a path, which takes in what is under it."""
    regex = "".join({"**/": "(?:.*/)?", "**": ".*", "*": "[^/]*"}.get(part, re.escape(part))
                    for part in re.split(r"(\*\*/|\*\*|\*)", pattern))
    return re.compile(rf"{regex}(?:/.*)?")


def paths_named(text: str) -> list[str]:
    """The repository's paths and patterns the cases of a test file name,
    but for the nightly ones, which no pull request runs."""
    found: set[str] = set()
    for case in re.split(r"^//=== ", text, flags=re.M):
        if re.search(r"^//@ nightly\b", case, re.M):
            continue
        found.update(ROOTED.findall(case))
        for line in re.findall(r"^//@ files: (.*)$", case, re.M):
            found.update(pattern for pattern in line.split() if not pattern.startswith("!"))
    return sorted(pattern for pattern in found if not pattern.startswith("**"))


def reaches_named(manifest: str) -> list[tuple[list[re.Pattern], list[str]]]:
    """The reaches of lib/package.sb that name modules' tests: the files each
    names, and the modules (docs/05 §5.2.17)."""
    found = []
    for code, tests in re.findall(r"TestReach \{ code: \[([^\]]*)\], tests: \[([^\]]*)\] \}", manifest):
        paths = [matcher(path.removeprefix("../").rstrip("/")) for path in re.findall(r'"([^"]*)"', code)]
        found.append((paths, re.findall(r'"\.\./tests/lib/([^"/]+)', tests)))
    return found


def words(name: str) -> set[str]:
    """'StackPromotionTests' -> {'stack', 'promotion'}; 'platform_ipc_posix' -> {'ipc'};
    a plural is its singular too: 'LintsMore' -> {'lints', 'lint', 'more'}."""
    parts = re.findall(r"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[0-9]+", name.replace("_", " ").replace(".", " "))
    found = {p.lower() for p in parts if len(p) >= 3}
    found |= {p[:-1] for p in found if len(p) >= 5 and p.endswith("s") and not p.endswith("ss")}
    return found - COMMON_WORDS


def git(*args: str) -> str:
    return subprocess.run(["git", *args], cwd=ROOT, check=True, capture_output=True, text=True, encoding="utf-8").stdout


def default_base() -> str | None:
    for candidate in ("origin/master", "master"):
        try:
            return git("merge-base", "HEAD", candidate).strip()
        except subprocess.CalledProcessError:
            continue
    return None


def names(listed: str) -> set[str]:
    """The paths git lists with -z: each ended by a NUL and as it is, neither
    quoted nor escaped, whatever is in it."""
    return {path for path in listed.split("\0") if path}


def changed_files(base: str | None) -> list[str]:
    """The files that differ from the base; one that was moved under both its
    names, as the module it left has lost it."""
    if base is None:
        base = default_base()
    files = names(git("diff", "--name-only", "--no-renames", "-z", f"{base}...HEAD")) if base else set()
    files |= names(git("diff", "--name-only", "--no-renames", "-z", "HEAD"))
    files |= names(git("ls-files", "--others", "--exclude-standard", "-z"))
    return sorted(files)


def repository_path(name: str) -> str:
    """A path as a shell gives it (from the current directory, whole, with
    '\\' on Windows) as git writes it: from the repository's root, with '/'."""
    path = Path(name).resolve()
    if not path.is_relative_to(ROOT) or path == ROOT:
        raise ValueError(f"--files: {name} is no file of the repository ({ROOT})")
    return path.relative_to(ROOT).as_posix()


class Index:
    """The test files of tests/compiler, and the library's imports."""

    def __init__(self) -> None:
        # 'codegen/native-tests.sb', as tools/compiler-tests.py names them.
        self.tests: list[str] = sorted(path.relative_to(ROOT / TESTS).as_posix()
                                       for path in (ROOT / TESTS).rglob("*.sb"))
        self.named = {test: [matcher(path) for path in paths_named((ROOT / TESTS / test).read_text(encoding="utf-8", errors="replace"))]
                      for test in self.tests}
        self.imports: dict[str, set[str]] = defaultdict(set)
        self.modules = sorted(p.name for p in (ROOT / "lib").iterdir() if p.is_dir() and p.name.startswith("Sable."))
        for module in self.modules:
            for path in (ROOT / "lib" / module).rglob("*.sb"):
                for m in IMPORT.finditer(path.read_text(encoding="utf-8", errors="replace")):
                    if m.group(1) != module:
                        self.imports[module].add(m.group(1))
        self.reaches = reaches_named((ROOT / "lib/package.sb").read_text(encoding="utf-8"))

    def importers(self, module: str) -> set[str]:
        """Every module that imports `module`, directly or through another."""
        found: set[str] = set()
        frontier = {module}
        while frontier:
            nxt = {m for m in self.modules if self.imports[m] & frontier} - found - {module}
            found |= nxt
            frontier = nxt
        return found

    def naming(self, file: str) -> list[str]:
        """The test files with a case that names the file."""
        return [test for test, paths in self.named.items() if any(path.fullmatch(file) for path in paths)]

    def by_words(self, name: str, directories: list[str] | None = None) -> set[str]:
        """The test files (of the directories, or all) whose name shares a word with `name`."""
        want = words(name)
        return {t for t in self.tests
                if (directories is None or t.split("/")[0] in directories)
                and want & words(Path(t).stem)}


def library_selection(base: str | None) -> dict[str, set[str]] | None:
    """The test programs of tests/lib that `sable test --affected` selects
    for the change since `base` (docs/05 §5.2.17), each with the changed files
    of lib/ and tests/lib/ that reached it; the compiler's and the runtime's
    files, inputs of every test there, are left to this script's own rules.
    None when no compiler is built or the command fails."""
    base = base or default_base()
    if base is None or not SABLE.exists():
        return None
    result = subprocess.run([str(SABLE), "test", "--affected", base, "--list", "--json"],
                            cwd=ROOT / "lib", capture_output=True, text=True, encoding="utf-8")
    if result.returncode != 0:
        print(f"sable test --affected failed; using the library's imports instead:\n{result.stderr}", file=sys.stderr)
        return None
    selection = json.loads(result.stdout)
    if selection["everything"] is not None:
        return None
    reached: dict[str, set[str]] = defaultdict(set)
    for test in selection["tests"]:
        reason = test["reason"]
        if test["kind"] == "program" and reason.startswith(("lib/", "tests/lib/")):
            reached[test["name"].rsplit("/", 1)[-1]].add(reason)
    return reached


# Parses every ```sable block of the repository's Markdown.
MARKDOWN_BLOCKS = "syntax/roundtrip-corpus.sb"


def has_sable_block(file: str) -> bool:
    """Whether the Markdown file, as it is now, has a ```sable block."""
    path = ROOT / file
    return path.is_file() and re.search(r"^\s*```sable", path.read_text(encoding="utf-8", errors="replace"), re.M) is not None


class Plan:
    def __init__(self) -> None:
        self.unit_tests: dict[str, set[str]] = defaultdict(set)  # a test module of compiler/tests, or EVERY_UNIT_TEST
        self.tests: dict[str, set[str]] = defaultdict(set)       # a file or a directory of tests/compiler
        self.modules: dict[str, set[str]] = defaultdict(set)
        self.importers: dict[str, set[str]] = defaultdict(set)
        self.docs: set[str] = set()
        self.coverage: set[str] = set()
        self.fmt = False
        self.generated = False
        self.webauthn: str | None = None                         # why the FIDO2 server's tests run
        self.unmapped: list[str] = []

    def add_test(self, test: str, why: str) -> None:
        if (ROOT / TESTS / test).exists():
            self.tests[test].add(why)

    def add_module(self, module: str, why: str) -> None:
        if (ROOT / "tests/lib" / module).is_dir():
            self.modules[module].add(why)

    def add_importer(self, module: str, why: str) -> None:
        if (ROOT / "tests/lib" / module).is_dir():
            self.importers[module].add(why)


# The FIDO2 conformance server, whose tests drive these modules' passkeys
# from end to end.
WEBAUTHN = "tools/conformance/webauthn"
WEBAUTHN_MODULES = {"Sable.Security", "Sable.Web"}

# The compiler's unit tests, where no selection says which modules of them.
EVERY_UNIT_TEST = "compiler/tests"

# What compiler/package.sb's code generator reaches, run apart by this
# repository's tools: a reach reached whose tests take in one of these is
# the end-to-end set.
END_TO_END = ("tests/compiler/", "tests/lib/", "lib/")


def end_to_end_of(selection: dict) -> str | bool | None:
    """Why the selection of compiler/ (`--list --json`) reaches the code
    generator: the reason of a reach reached whose tests run apart take in
    END_TO_END; False when none does; None from a sable before `reached`."""
    if "reached" not in selection:
        return None
    for reach in selection["reached"]:
        if any(pattern.startswith(END_TO_END) for pattern in reach.get("apart", [])):
            return reach["reason"]
    return False


def compiler_selection(base: str | None) -> dict | None:
    """What `sable test --affected` selects in compiler/ for the change since
    `base`: its unit tests, and whether the change reaches its code generator
    (end_to_end_of). None when it is not to be had (no compiler built, a
    command without it, a failure)."""
    base = base or default_base()
    if base is None or not SABLE.exists():
        return None
    result = subprocess.run([str(SABLE), "test", "--affected", base, "--list", "--json"],
                            cwd=ROOT / "compiler", capture_output=True, text=True, encoding="utf-8")
    if result.returncode != 0 or "{" not in result.stdout:
        return None
    return json.loads(result.stdout[result.stdout.index("{"):])


def plan_for(files: list[str], index: Index, selection: dict[str, set[str]] | None = None,
             end_to_end: str | bool | None = None, unit_tests: dict[str, str] | None = None) -> Plan:
    """The plan for the changed files. `end_to_end` says whether they reach
    the compiler's code generator (compiler_selection): a reason or True,
    False, or None when that is not known and the layers decide.
    `unit_tests` is the test modules of compiler/tests they reach, each with
    why, or None when that is not known and any file of compiler/ reaches all."""
    plan = Plan()
    for module, reason in (unit_tests or {}).items():
        plan.unit_tests[module].add(reason)
    # What depends on a changed library module, from the command's selection.
    for module, reasons in (selection or {}).items():
        for reason in sorted(reasons):
            changed = re.match(r"(?:tests/)?lib/(Sable\.[A-Za-z0-9.]+?)/", reason)
            if changed and changed.group(1) not in (module, "Sable.Core"):
                plan.add_importer(module, f"{reason} (it depends on {changed.group(1)})")
    for f in files:
        path = Path(f)
        mapped = False
        if f.endswith(".sb"):
            plan.fmt = True

        for prefix, targets in PATH_TESTS:
            if f.startswith(prefix):
                for test in targets:
                    plan.add_test(test, f)
                mapped = True
        for test in index.naming(f):
            plan.add_test(test, f)
            mapped = True
        if f.endswith(".md") and has_sable_block(f):
            plan.add_test(MARKDOWN_BLOCKS, f)
            mapped = True
        if f.startswith(SYNTAX_SOURCES):
            plan.generated = True

        m = re.match(rf"{TESTS}/([a-z]+/.+)\.(sb|out)$", f)
        if m:
            plan.add_test(f"{m.group(1)}.sb", f)
            mapped = True

        if f.startswith(("compiler/src/", "compiler/tests/", "compiler/fuzz/")) or f == "compiler/package.sb":
            if unit_tests is None:
                plan.unit_tests[EVERY_UNIT_TEST].add(f)
            mapped = True

        m = re.match(r"compiler/src/(?:([A-Za-z]+)/)?(.+)\.sb$", f)
        if m:
            layer = m.group(1) if m.group(1) in LAYERS else "Driver"
            own = LAYERS[layer]
            for directory in own:
                plan.add_test(directory, f)
            others = [d for d in sorted({d for ds in LAYERS.values() for d in ds}) if d not in own]
            for test in index.by_words(path.stem, others):
                plan.add_test(test, f)
            if end_to_end is None and layer in ("Syntax", "Symbols", "SIL", "CodeGen"):
                for test in COMPILER_SMOKE:
                    plan.add_test(test, f"{f} (a compiler change)")
            mapped = True

        m = re.match(r"runtime/(.+)\.[ch]$", f)
        if m:
            name = re.sub(r"^platform_|_(posix|win32|wasi)$", "", m.group(1))
            name = re.sub(r"_(posix|win32|wasi)$", "", name)
            for test in RUNTIME_SMOKE:
                plan.add_test(test, f"{f} (a runtime change)")
            for test in index.by_words(name, ["codegen"]):
                plan.add_test(test, f)
            for module in modules_served(m.group(1)):
                plan.add_module(module, f)
            if runtime_word(m.group(1)) not in CORE_RUNTIME | set(RUNTIME_MODULES):
                plan.unmapped.append(f"{f}: neither RUNTIME_MODULES nor CORE_RUNTIME says which library modules use it; Sable.Core's tests are run")
            if built_elsewhere(m.group(1)):
                plan.unmapped.append(f"{f}: only another OS builds this; CI is the check")
            mapped = True

        m = re.match(r"lib/(Sable\.[A-Za-z0-9.]+?)/(.+)$", f)
        if m and m.group(1) in index.modules:
            module = m.group(1)
            plan.add_module(module, f)
            plan.docs.add(module)
            plan.coverage.add(module)
            if module != "Sable.Core" and selection is None:
                for other in index.importers(module):
                    plan.add_importer(other, f"{f} (it imports {module})")
            for test in LIBRARY_INTERFACE:
                plan.add_test(test, f"{f} (the library's interface)")
            for test in index.by_words(module.removeprefix("Sable."), ["codegen"]):
                plan.add_test(test, f)
            if "/generators/" in f:
                for test in index.tests:
                    if "generator" in test:
                        plan.add_test(test, f)
            mapped = True

        for paths, modules in index.reaches:
            if any(path.fullmatch(f) for path in paths):
                for module in modules:
                    plan.add_module(module, f)
                mapped = True

        m = re.match(r"tests/lib/(Sable\.[A-Za-z0-9.]+?)/", f)
        if m:
            plan.add_module(m.group(1), f)
            mapped = True

        if f.startswith(f"{WEBAUTHN}/") and f.endswith(".sb"):
            plan.webauthn = plan.webauthn or f
            mapped = True

        if f in ("tools/stdlib-coverage.sh", "tools/stdlib-coverage.thresholds"):
            mapped = True   # checked by the coverage runs the plan has, if any
        if not mapped:
            plan.unmapped.append(f"{f}: nothing here maps it to tests")
    if end_to_end:
        why = end_to_end if isinstance(end_to_end, str) else "the compiler's code generator changed"
        for test in COMPILER_SMOKE:
            plan.add_test(test, why)
    for module in list(plan.importers):
        if module in plan.modules:
            del plan.importers[module]
    for module, whys in sorted({**plan.modules, **plan.importers}.items()):
        if module in WEBAUTHN_MODULES:
            plan.webauthn = plan.webauthn or f"{module}'s tests: {sorted(whys)[0]}"
    # A file in a directory the plan runs whole needs no run of its own.
    for test in list(plan.tests):
        if "/" in test and test.split("/")[0] in plan.tests:
            del plan.tests[test]
    return plan


class Reach:
    """The benchmarks a change can reach: every one, or these, each with why."""

    def __init__(self) -> None:
        self.everything: str | None = None
        self.benchmarks: dict[str, set[str]] = defaultdict(set)

    def reaches(self, key: str) -> bool:
        return self.everything is not None or key in self.benchmarks


def benchmark_imports() -> dict[str, set[str]]:
    """Each benchmark's folder ('library/map-int') and the modules it imports."""
    found: dict[str, set[str]] = {}
    for folder in sorted({p.parent for s in ("library", "programs") for p in (ROOT / "benchmarks" / s).glob("*/*.sb")}):
        key = f"{folder.parent.name}/{folder.name}"
        found[key] = {m.group(1) for path in folder.glob("*.sb")
                      for m in IMPORT.finditer(path.read_text(encoding="utf-8", errors="replace"))}
    return found


def benchmarks_for(files: list[str], index: Index) -> Reach:
    reach = Reach()
    imports = benchmark_imports()

    def module_changed(module: str, why: str) -> None:
        if module in ("Sable.Core", "Sable.Testing"):
            reach.everything = reach.everything or f"{why} ({module}, which every benchmark uses)"
            return
        reaching = {module} | index.importers(module)
        for key, imported in imports.items():
            if imported & reaching:
                reach.benchmarks[key].add(why)

    for f in files:
        m = re.match(r"compiler/src/(?:([A-Za-z]+)/)?(.+)\.sb$", f)
        if m and m.group(1) != "LanguageServer":
            reach.everything = reach.everything or f"{f} (a compiler change)"
        m = re.match(r"runtime/(.+)\.[ch]$", f)
        if m:
            for module in modules_served(m.group(1)):
                module_changed(module, f)
        m = re.match(r"lib/(Sable\.[A-Za-z0-9.]+?)/", f)
        if m and m.group(1) in index.modules:
            module_changed(m.group(1), f)
        m = re.match(r"benchmarks/(library|programs)/([^/]+)/[^/]+\.sb$", f)
        if m and f"{m.group(1)}/{m.group(2)}" in imports:
            reach.benchmarks[f"{m.group(1)}/{m.group(2)}"].add(f)
    return reach


def show(plan: Plan) -> None:
    def section(title: str) -> None:
        print(f"\n{title}")

    if plan.tests:
        section(f"Compiler tests ({TESTS}, by tools/compiler-tests.py):")
        for test, why in sorted(plan.tests.items()):
            more = f" (+{len(why) - 1} more)" if len(why) > 1 else ""
            name = f"{test}/" if "/" not in test else test
            print(f"  {name:<40} <- {sorted(why)[0]}{more}")
    if plan.unit_tests:
        section("The compiler's unit tests (compiler/tests, one program):")
        for module, why in sorted(plan.unit_tests.items()):
            more = f" (+{len(why) - 1} more)" if len(why) > 1 else ""
            print(f"  {'every module' if module == EVERY_UNIT_TEST else module:<28} <- {sorted(why)[0]}{more}")
    if plan.modules:
        section("Library tests:")
        for module, why in sorted(plan.modules.items()):
            more = f" (+{len(why) - 1} more)" if len(why) > 1 else ""
            print(f"  {module:<28} <- {sorted(why)[0]}{more}")
    if plan.importers:
        section("Library tests of the modules importing those:")
        for module, why in sorted(plan.importers.items()):
            print(f"  {module:<28} <- {sorted(why)[0]}")
    if plan.docs:
        section("Doc examples:  " + " ".join(sorted(plan.docs)))
    if plan.coverage:
        section("Coverage:      " + " ".join(sorted(plan.coverage)))
    if plan.webauthn:
        section(f"The FIDO2 conformance server's tests ({WEBAUTHN}) <- {plan.webauthn}")
    if plan.generated:
        section("Generated:     sable run tools/syntax/generate.sb -- --check")
    if plan.fmt:
        section("Formatting:    sable fmt --check")
    if not (plan.tests or plan.unit_tests or plan.modules or plan.importers or plan.docs or plan.coverage or plan.webauthn or plan.generated or plan.fmt):
        section("Nothing to run: no test here is mapped to the change.")
    if plan.unmapped:
        section("Not mapped, or not checked here:")
        for line in plan.unmapped:
            print(f"  {line}")


def find_bash() -> str | None:
    """The bash that runs this system's own programs: on Windows not WSL's,
    which is bash.exe on every PATH, but Git's, beside its git where it is
    not on the PATH."""
    found = shutil.which("bash")
    if os.name != "nt" or found and not re.search(r"(?i)[\\/](system32|windowsapps)[\\/]", found):
        return found
    git = shutil.which("git")
    beside = Path(git).parents[1] / "bin" / "bash.exe" if git else None
    return str(beside) if beside and beside.is_file() else None


def run_gently(cmd: list[str], env: dict[str, str]) -> int:
    """Runs the command at a lower priority; its exit code."""
    if os.name == "nt":
        return subprocess.run(cmd, cwd=ROOT, env=env, creationflags=subprocess.BELOW_NORMAL_PRIORITY_CLASS).returncode
    return subprocess.run([*(["nice"] if shutil.which("nice") else []), *cmd], cwd=ROOT, env=env).returncode


def run(plan: Plan) -> int:
    results: list[tuple[str, bool]] = []

    def step(label: str, cmd: list[str], env: dict[str, str] | None = None) -> bool:
        print(f"\n==> {label}", flush=True)
        full_env = {**os.environ, **(env or {})}
        try:
            ok = run_gently(cmd, full_env) == 0
        except OSError as error:
            print(f"{cmd[0]} could not be run: {error}")
            ok = False
        results.append((label, ok))
        return ok

    if not SABLE.exists() and not SABLE.with_suffix(".exe").exists():
        print(f"no compiler at {SABLE}: build it in compiler/ (`sable build`), or set SABLE", file=sys.stderr)
        return 1
    print(f"\nThe library tested: {os.environ.get('SABLE_LIBRARY_SOURCE') or 'the one in ' + str(SABLE)}")
    if plan.tests:
        tests = [f"{TESTS}/{test}" for test in sorted(plan.tests)]
        step(f"compiler tests: {len(tests)} files or directories",
             [sys.executable, "-I", "tools/compiler-tests.py", "--sable", str(SABLE), *tests])
    if plan.unit_tests:
        # From the root, where they find their data, and not in package mode,
        # whose tests see no module's internals; as CI's job has it.
        step("the compiler's unit tests", [str(SABLE), "test", "compiler/fuzz", "compiler/src", "compiler/tests"])
    for module in sorted(plan.modules):
        step(module, [str(SABLE), "test", f"tests/lib/{module}"])
    for module in sorted(plan.importers):
        step(f"{module} (imports a changed module)", [str(SABLE), "test", f"tests/lib/{module}"])
    for module in sorted(plan.docs):
        step(f"{module} doc examples", [str(SABLE), "test", "--doc", f"lib/{module}"])
    if plan.coverage:
        if bash := find_bash():
            step("coverage", [bash, "tools/stdlib-coverage.sh", *sorted(plan.coverage)], {"SABLE": str(SABLE)})
        else:
            print("\n==> coverage\nthere is no bash to run tools/stdlib-coverage.sh with", flush=True)
            results.append(("coverage (there is no bash)", False))
    if plan.webauthn:
        step("the FIDO2 conformance server's tests", [str(SABLE), "test", WEBAUTHN])
    if plan.generated:
        step("the syntax's generated files", [str(SABLE), "run", "tools/syntax/generate.sb", "--", "--check"])
    if plan.fmt:
        step("formatting", [str(SABLE), "fmt", "--check", "lib", "tests/lib", "examples", "tools/fuzz", "compiler/src"])

    print("\nSummary:")
    for label, ok in results:
        print(f"  {'ok    ' if ok else 'FAILED'} {label}")
    return 0 if all(ok for _, ok in results) else 1


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--base", help="what the change is measured from (default: merge base with origin/master)")
    parser.add_argument("--files", nargs="+", help="these files instead of the branch's change")
    parser.add_argument("--run", action="store_true", help="run the plan")
    parser.add_argument("--benchmarks", action="store_true",
                        help="print the benchmarks the change can reach instead")
    args = parser.parse_args()

    # What `sable` embeds is the library it was built with, not the changed one.
    os.environ.setdefault("SABLE_LIBRARY_SOURCE", str(ROOT))
    try:
        files = [repository_path(name) for name in args.files] if args.files else changed_files(args.base)
    except ValueError as e:
        parser.error(str(e))
    for name in files if args.files else []:
        if not (ROOT / name).exists():
            print(f"({name} is not there: planned as a file that was removed)")
    if not files:
        print("Nothing has changed.")
        return 0
    if args.benchmarks:
        reach = benchmarks_for(files, Index())
        if reach.everything:
            print(f"Every benchmark <- {reach.everything}")
        for key, why in sorted(reach.benchmarks.items()):
            if not reach.everything:
                print(f"  {key:<40} <- {sorted(why)[0]}")
        return 0
    selection = None if args.files else library_selection(args.base)
    if selection is None and not args.files:
        print("(the library's dependents from its imports: sable test --affected was not used)")
    compiler = None if args.files else compiler_selection(args.base)
    end_to_end = end_to_end_of(compiler) if compiler else None
    unit_tests = {test["name"]: test["reason"] for test in compiler["tests"]} if compiler else None
    if end_to_end:
        print(f"(the end-to-end set: {end_to_end})")
    plan = plan_for(files, Index(), selection, end_to_end, unit_tests)
    print(f"{len(files)} changed file(s).", end="")
    show(plan)
    return run(plan) if args.run else 0


if __name__ == "__main__":
    sys.exit(main())
