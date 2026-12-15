#!/usr/bin/env python3
"""Compares the LLVM IR two compilers write, byte for byte (docs/05 §5.8).

A change to the emitter that is to leave what it writes as it is (a file
moved onto LlvmBuilder) is checked with

    python -I -X utf8 tools/llvm/compare-ir.py <old sable> <new sable>

from the repository root, with clang on PATH and <work>, the directory of
'--work' (default target/compare-ir), for what is written: some 10 GB. Both
compile the same sources, this checkout's, library and runtime too:

  compiler  every unit of compiler/, in dev and in release, as it is built
  modules   each library module's tests, as one program, for the host
  examples  each examples/*.sb, for every target
  targets   the modules of '--wide', whose code differs most by target (the
            processors' instructions, C's calls, atomics), for every target

'--only compiler,examples' runs some of them; '--keep' leaves the files of
those that agree too. Exits with 1 where any differs, or where one compiler
writes IR and the other none, having said which and the first line of it.
A program that neither compiles for a target is counted apart.
"""

import argparse
import concurrent.futures
import os
import pathlib
import shutil
import subprocess
import sys

TARGETS = ["x86_64-pc-windows-msvc", "aarch64-pc-windows-msvc", "x86_64-unknown-linux-gnu",
           "aarch64-unknown-linux-gnu", "x86_64-apple-macos", "aarch64-apple-macos", "wasm32-wasi"]
WIDE = ["Sable.Core", "Sable.Math", "Sable.Crypto", "Sable.Concurrency", "Sable.Interop", "Sable.IO.Hashing",
        "Sable.Collections"]


class Comparison:
    def __init__(self, old, new, work, keep):
        self.compilers = {"old": old, "new": new}
        self.work = work
        self.keep = keep
        self.same = self.bytes = 0
        self.different = []
        self.neither = []

    def sable(self, side, arguments, cwd=None, home=None, **more):
        # A cache of its own: what the other's build kept would leave a unit
        # unwritten.
        environment = dict(os.environ, SABLE_HOME=str(self.work / (home or "home-" + side)),
                           SABLE_LIBRARY_SOURCE=str(pathlib.Path.cwd()), **more)
        done = subprocess.run([self.compilers[side]] + arguments, cwd=cwd, env=environment,
                              stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf8", errors="replace")
        return done.returncode, done.stdout + done.stderr

    def files(self, name, old, new, why=""):
        """One program's, or unit's, two files: compared, and gone where they agree."""
        if not old.exists() and not new.exists():
            self.neither.append((name, why))
            return
        if not old.exists() or not new.exists():
            self.different.append(name)
            print(f"  {name}: only the {'old' if old.exists() else 'new'} compiler wrote IR\n{why}")
            return
        a, b = old.read_bytes(), new.read_bytes()
        if a == b:
            self.same += 1
            self.bytes += len(a)
            if not self.keep:
                old.unlink()
                new.unlink()
            return
        self.different.append(name)
        left, right = a.split(b"\n"), b.split(b"\n")
        at = next((i for i, (x, y) in enumerate(zip(left, right)) if x != y), min(len(left), len(right)))
        print(f"  {name}: line {at + 1}")
        for side, lines in (("old", left), ("new", right)):
            print(f"    {side}: {lines[at][:300].decode('utf8', 'replace') if at < len(lines) else '(no line)'}")

    def program(self, name, arguments, output_option):
        def write(side):
            written = self.work / side / (name.replace("/", "_") + ".ll")
            written.parent.mkdir(parents=True, exist_ok=True)
            written.unlink(missing_ok=True)
            code, said = self.sable(side, arguments + ["--emit", "llvm-ir", output_option, str(written)])
            if code != 0:
                written.unlink(missing_ok=True)
                return written, "\n".join(said.strip().splitlines()[:6])
            return written, ""

        with concurrent.futures.ThreadPoolExecutor(2) as both:
            (old, old_why), (new, new_why) = both.map(write, ["old", "new"])
        self.files(name, old, new, old_why or new_why)

    def compiler(self):
        """compiler/ is a package: its units are what its build hands clang,
        here a program that keeps them."""
        stand_in = self.work / ("clang.exe" if os.name == "nt" else "clang-stand-in")
        code, said = self.sable("old", ["build", "tools/llvm/stand-in-clang.sb", "-o", str(stand_in)])
        if code != 0:
            sys.exit("tools/llvm/stand-in-clang.sb: " + said)
        for profile in ["dev", "release"]:
            units = {}
            for side in self.compilers:
                units[side] = self.work / side / ("compiler-" + profile)
                shutil.rmtree(units[side], ignore_errors=True)
                units[side].mkdir(parents=True)
                # One after the other in one place, from nothing, so that a
                # path in the IR is the same one.
                sources = self.work / "sources"
                shutil.rmtree(sources, ignore_errors=True)
                shutil.rmtree(self.work / "home", ignore_errors=True)
                for embedded in ["compiler", "lib", "runtime", "docs", "tools/lldb", "tools/gdb"]:
                    shutil.copytree(embedded, sources / embedded, ignore=shutil.ignore_patterns("target"))
                code, said = self.sable(side, ["-j", "2", "build", "--timings"] + (["--release"] if profile == "release" else []),
                                        cwd=sources / "compiler", home="home", CC=str(stand_in), SABLE_IR_OUT=str(units[side]))
                wrote = len(list(units[side].iterdir()))
                print(f"  compiler, {profile}, {side}: {wrote} units, exit status {code}")
                for line in said.splitlines():
                    if line.strip().startswith(("emit", "IR emitted")):
                        print("    " + line.strip())
                if wrote == 0:
                    print(said[:2000])
            names = sorted({p.name for side in units.values() for p in side.iterdir()})
            if not names:
                self.different.append("compiler-" + profile)
            for name in names:
                self.files(f"compiler-{profile}/{name}", units["old"] / name, units["new"] / name)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("old")
    parser.add_argument("new")
    parser.add_argument("--work", default="target/compare-ir")
    parser.add_argument("--only", default="compiler,modules,examples,targets")
    parser.add_argument("--wide", default=",".join(WIDE))
    parser.add_argument("--module", action="append", help="these library modules alone")
    parser.add_argument("--keep", action="store_true")
    given = parser.parse_args()
    work = pathlib.Path(given.work).resolve()
    work.mkdir(parents=True, exist_ok=True)
    comparison = Comparison(str(pathlib.Path(given.old).resolve()), str(pathlib.Path(given.new).resolve()), work, given.keep)
    parts = given.only.split(",")
    if "compiler" in parts:
        comparison.compiler()
    if "examples" in parts:
        for example in sorted(pathlib.Path("examples").glob("*.sb")):
            for target in TARGETS:
                comparison.program(f"{example.stem}-{target}", ["build", example.as_posix(), "--target", target], "-o")
    tests = sorted(p for p in pathlib.Path("tests/lib").iterdir() if p.is_dir() and any(p.rglob("*.sb")))
    if "modules" in parts:
        for tested in tests:
            if not given.module or tested.name in given.module:
                comparison.program(tested.name, ["test", tested.as_posix()], "--harness-out")
    if "targets" in parts:
        for tested in tests:
            if tested.name in given.wide.split(","):
                for target in TARGETS:
                    comparison.program(f"{tested.name}-{target}", ["test", tested.as_posix(), "--target", target], "--harness-out")
    for name, why in comparison.neither:
        print(f"  {name}: neither compiler wrote IR\n    " + why.replace("\n", "\n    "))
    print(f"{comparison.same} alike, {comparison.bytes / 1e6:.0f} MB; {len(comparison.different)} different; "
          f"{len(comparison.neither)} that neither compiles")
    sys.exit(1 if comparison.different or comparison.same == 0 else 0)


main()
