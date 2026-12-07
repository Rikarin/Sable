#!/usr/bin/env python3
"""Holds the compiler written in Sable to the C# one, layer by layer (#496).

    tools/selfhost/compare.py <layer> --candidate <sable> [<path>...]

Runs `<compiler> dump <layer> ...` (docs/selfhost.md) with the reference
compiler and with the candidate over the corpus, and reports the first
difference: the file, the line of the dump, and both lines. Each compiler is
the path of a `sable` executable, or a command line (quoted) that takes the
dump's arguments after it.

Layers:
    tokens        the lexer's tokens and diagnostics, each file alone
    tree          green trees and syntax diagnostics, each file alone
    symbols       what declaring makes of each file: its symbols and diagnostics
    bound         each file's bodies bound, a node a line, and their diagnostics
    diagnostics   what `sable check <file>` reports of each file
    interface     each standard library module's interface
    sil           each program's SIL after every pass (--each-pass)
    ir            each program's LLVM IR
    ir-debug      each program's LLVM IR with debug information, as
                  `sable build <file> --emit llvm-ir -g` prints it
    build-ir      each program's LLVM IR as `sable build <file> --emit
                  llvm-ir` prints it: exclusivity checks off above -O0, and
                  the build's options (--target, --flag)
    build-sil     each program's SIL as `sable build <file> --emit sil`
                  prints it

Options:
    --reference <sable>   the compiler held to (default: the C# driver's
                          Debug build, or $SABLE_REFERENCE)
    --candidate <sable>   the compiler being made to agree (required)
    -O <levels>           comma-separated opt-levels for sil and ir
                          (default 0,2); for tokens, tree, symbols, bound and diagnostics, a level
                          but 0 is the files parsed as a release build's
    --generics <modes>    comma-separated SABLE_GENERICS modes for sil, ir and
                          interface (default specialised,unspecialised)
    --target <triple>     the target files are parsed and built for
    --flag <option>       ir-debug, build-ir and build-sil: one more option
                          of 'sable build' (repeatable): --flag=--deny-reflection
    --keep-going          compare everything and count, rather than stopping
                          at the first difference
    --batch <n>           files given to one run of tokens, tree, symbols, bound or diagnostics
                          (default 200)
    --jobs <n>            sil, ir and interface: how many files (modules) are
                          dumped at once, each by both compilers (default 1);
                          the report is the same

The paths are files or directories (every .sb file under one); the default
corpus is lib/, tests/, examples/, benchmarks/ and tools/fuzz/ (for interface,
every module of lib/). Run from the repository root. Exits 0 when the two
agree on everything compared, 1 on a difference, 2 on bad usage.
"""

import concurrent.futures
import os
import shlex
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
CORPUS = ["lib", "tests", "examples", "benchmarks", "tools/fuzz"]
LAYERS = ["tokens", "tree", "symbols", "bound", "diagnostics", "interface", "sil", "ir", "ir-debug", "build-ir", "build-sil"]


def default_reference():
    if os.environ.get("SABLE_REFERENCE"):
        return os.environ["SABLE_REFERENCE"]
    exe = ".exe" if os.name == "nt" else ""
    return os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable" + exe)


def command(compiler):
    """A compiler as the argument list that comes before 'dump'."""
    return [os.path.abspath(compiler)] if os.path.exists(compiler) else shlex.split(compiler)


def files_of(paths):
    found = []
    for path in paths:
        if os.path.isdir(path):
            for directory, _, names in os.walk(path):
                for name in names:
                    if name.endswith(".sb"):
                        found.append(os.path.join(directory, name).replace("\\", "/"))
        elif os.path.isfile(path):
            found.append(path.replace("\\", "/"))
        else:
            sys.exit(f"compare: no such file or directory '{path}'")
    return sorted(set(found))


def modules():
    return sorted(name for name in os.listdir(os.path.join(ROOT, "lib")) if os.path.isdir(os.path.join(ROOT, "lib", name)))


def run(compiler, arguments, generics, verb="dump"):
    environment = dict(os.environ)
    if generics and generics != "specialised":
        environment["SABLE_GENERICS"] = generics
    else:
        environment.pop("SABLE_GENERICS", None)
    done = subprocess.run(command(compiler) + [verb] + arguments, cwd=ROOT, env=environment, capture_output=True)
    # 0 is a dump, 1 a dump of what did not compile; anything else is the
    # compiler not running at all, which must not pass for agreement.
    if done.returncode not in (0, 1):
        sys.stderr.write(done.stderr.decode("utf-8", errors="replace"))
        sys.exit(f"compare: '{compiler} {verb} {' '.join(arguments[:3])} ...' failed with exit code {done.returncode}")
    return done.returncode, done.stdout, done.stderr


def split(output, names):
    """A dump of several files, by file: each is headed '=== <name>' when there are several."""
    if len(names) == 1:
        return {names[0]: output}
    pieces = {}
    current = None
    lines = []
    for line in output.split(b"\n"):
        if line.startswith(b"=== "):
            if current is not None:
                pieces[current] = b"\n".join(lines)
            current = line[4:].decode("utf-8")
            lines = []
        else:
            lines.append(line)
    if current is not None:
        pieces[current] = b"\n".join(lines)
    return pieces


def first_difference(reference, candidate):
    """The first line (1-based) where two dumps differ, and the two lines; None when they agree."""
    if reference == candidate:
        return None
    left = reference.split(b"\n")
    right = candidate.split(b"\n")
    for i in range(max(len(left), len(right))):
        a = left[i] if i < len(left) else None
        b = right[i] if i < len(right) else None
        if a != b:
            return i + 1, a, b
    return len(left), None, None


def show(line):
    if line is None:
        return "(end of output)"
    text = line.decode("utf-8", errors="replace")
    return text if len(text) <= 300 else text[:300] + " ..."


class Comparison:
    def __init__(self, keep_going):
        self.keep_going = keep_going
        self.same = 0
        self.different = []

    def check(self, what, reference, candidate):
        """Records one comparison; returns False when the caller should stop."""
        difference = first_difference(reference, candidate)
        if difference is None:
            self.same += 1
            return True
        line, a, b = difference
        self.different.append(what)
        if len(self.different) == 1 or not self.keep_going:
            print(f"first difference: {what}, line {line} of the dump")
            print(f"  reference: {show(a)}")
            print(f"  candidate: {show(b)}")
        return self.keep_going


def main(argv):
    if not argv or argv[0] in ("-h", "--help") or argv[0] not in LAYERS:
        print(__doc__)
        return 0 if argv and argv[0] in ("-h", "--help") else 2
    layer = argv[0]
    reference = default_reference()
    candidate = None
    levels = ["0", "2"]
    generics = ["specialised", "unspecialised"]
    target = []
    flags = []
    keep_going = False
    batch = 200
    jobs = 1
    paths = []
    i = 1
    while i < len(argv):
        option = argv[i]
        value = argv[i + 1] if i + 1 < len(argv) else None
        if option == "--reference" and value:
            reference, i = value, i + 1
        elif option == "--candidate" and value:
            candidate, i = value, i + 1
        elif option == "-O" and value:
            levels, i = value.split(","), i + 1
        elif option == "--generics" and value:
            generics, i = value.split(","), i + 1
        elif option == "--target" and value:
            target, i = ["--target", value], i + 1
        elif option.startswith("--flag="):
            flags.append(option[len("--flag="):])
        elif option == "--flag" and value:
            flags, i = flags + [value], i + 1
        elif option == "--batch" and value:
            batch, i = int(value), i + 1
        elif option == "--jobs" and value:
            jobs, i = max(1, int(value)), i + 1
        elif option == "--keep-going":
            keep_going = True
        elif not option.startswith("-"):
            paths.append(option)
        else:
            print(__doc__)
            return 2
        i += 1
    if candidate is None:
        print("compare: --candidate is required", file=sys.stderr)
        return 2

    comparison = Comparison(keep_going)
    going = True
    if layer in ("tokens", "tree", "symbols", "bound", "diagnostics"):
        names = files_of(paths or [p for p in CORPUS if os.path.exists(os.path.join(ROOT, p))])
        for release in [r for r in ("0", "-O") if r in {"0" if level == "0" else "-O" for level in levels}]:
            flag = [] if release == "0" else ["-O"]
            for start in range(0, len(names), batch):
                chunk = names[start:start + batch]
                arguments = [layer, *chunk, *flag, *target]
                _, a, _ = run(reference, arguments, None)
                _, b, _ = run(candidate, arguments, None)
                left, right = split(a, chunk), split(b, chunk)
                for name in chunk:
                    if not comparison.check(name + (" (-O)" if flag else ""), left.get(name, b""), right.get(name, b"")):
                        going = False
                        break
                if not going:
                    break
            if not going:
                break
    elif layer == "interface":
        cases = [(mode, module) for mode in generics for module in (paths or modules())]

        def interfaces(case):
            mode, module = case
            arguments = ["interface", module, *target]
            _, a, _ = run(reference, arguments, mode)
            _, b, _ = run(candidate, arguments, mode)
            return a, b

        # Dumped --jobs at once, reported in order.
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
            for (mode, module), (a, b) in zip(cases, pool.map(interfaces, cases)):
                if not comparison.check(f"{module} ({mode})", a, b):
                    break
    else:
        names = files_of(paths or ["examples", "tests/programs", "tests/corpus", "benchmarks"])
        cases = [(mode, level, name) for mode in generics for level in levels for name in names]

        def dumped(case):
            mode, level, name = case
            if layer == "ir-debug":
                # The C# driver's 'build --emit llvm-ir -g': no dump prints it.
                verb, arguments = "build", [name, "--emit", "llvm-ir", "-g", f"-O{level}", *target, *flags]
            elif layer in ("build-ir", "build-sil"):
                verb, arguments = "build", [name, "--emit", "llvm-ir" if layer == "build-ir" else "sil", f"-O{level}", *target, *flags]
            else:
                verb, arguments = "dump", [layer, name, f"-O{level}", *target] + (["--each-pass"] if layer == "sil" else [])
            _, a, err_a = run(reference, arguments, mode, verb)
            _, b, err_b = run(candidate, arguments, mode, verb)
            if verb == "build" and a != b:
                # The C#'s first build in a cache checks and lowers the
                # library whole (LibraryCheck), and its output has more of
                # the library than the next one's: build it again.
                _, a, err_a = run(reference, arguments, mode, verb)
            return a + b"\n--- stderr\n" + err_a, b + b"\n--- stderr\n" + err_b

        # Each case is two processes of its own: --jobs of them at once,
        # checked in order, so the report is the same however many ran.
        pool = concurrent.futures.ThreadPoolExecutor(max_workers=jobs)
        try:
            for (mode, level, name), (a, b) in zip(cases, pool.map(dumped, cases)):
                if not comparison.check(f"{name} (-O{level}, {mode})", a, b):
                    break
        finally:
            pool.shutdown(wait=True, cancel_futures=True)

    total = comparison.same + len(comparison.different)
    print(f"{layer}: {comparison.same} of {total} identical" + (f", {len(comparison.different)} different" if comparison.different else ""))
    if keep_going and comparison.different:
        for what in comparison.different[:50]:
            print(f"  differs: {what}")
    return 0 if not comparison.different else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
