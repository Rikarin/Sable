#!/usr/bin/env python3
"""Builds programs with the C# compiler and the compiler in Sable, runs both, and compares (#496).

    tools/selfhost/buildcmp.py --candidate <sable> [options] [<path>...]

Each program with an entry point (`fn main` or `@main`) is built by
`sable build <file> -o <exe> <options>` with the reference and with the
candidate, and both executables are run from the repository root with no
arguments and no input. Their standard output, standard error and exit
status are compared; so is the build's own exit status and, when a build
fails, its standard error. A program that does not end within --timeout
seconds is killed, and said so.

Options:
    --reference <sable>   the compiler held to (default: the C# driver's
                          Debug build, or $SABLE_REFERENCE)
    --candidate <sable>   the compiler being made to agree (required)
    -O <levels>           comma-separated opt-levels (default 0,2)
    --flag <option>       one more option of 'sable build' (repeatable), as
                          --flag=-g or --flag=--deny-reflection
    --timeout <seconds>   how long a program may run (default 60)
    --printed             compare what the build itself prints (its exit
                          status, standard output and standard error), and
                          run nothing: for --flag=--vectorize-report
    --keep-going          compare everything and count, rather than stopping
                          at the first difference

The paths are files or directories (every .sb file under one); the default
is examples/, tests/programs and tests/corpus. Run from the repository root.
Exits 0 when the two agree on everything compared, 1 on a difference, 2 on
bad usage.
"""

import os
import re
import shlex
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
ENTRY = re.compile(rb"^\s*(@main\b|fn\s+main\s*\()", re.MULTILINE)


def default_reference():
    if os.environ.get("SABLE_REFERENCE"):
        return os.environ["SABLE_REFERENCE"]
    exe = ".exe" if os.name == "nt" else ""
    return os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable" + exe)


def command(compiler):
    return [os.path.abspath(compiler)] if os.path.exists(compiler) else shlex.split(compiler)


def programs(paths):
    found = []
    for path in paths:
        names = []
        if os.path.isdir(path):
            for directory, _, files in os.walk(path):
                names.extend(os.path.join(directory, f) for f in files if f.endswith(".sb"))
        elif os.path.isfile(path):
            names.append(path)
        for name in sorted(names):
            with open(name, "rb") as f:
                if ENTRY.search(f.read()):
                    found.append(name.replace("\\", "/"))
    return found


def build(compiler, program, executable, options):
    done = subprocess.run(command(compiler) + ["build", program, "-o", executable, *options], cwd=ROOT, capture_output=True)
    return done.returncode, done.stderr, done.stdout


def execute(executable, timeout):
    try:
        done = subprocess.run([executable], cwd=ROOT, stdin=subprocess.DEVNULL, capture_output=True, timeout=timeout)
        return f"exit {done.returncode}".encode() + b"\n--- stdout\n" + done.stdout + b"\n--- stderr\n" + done.stderr
    except subprocess.TimeoutExpired:
        return b"(killed: did not end in time)"


def first_difference(a, b):
    left, right = a.split(b"\n"), b.split(b"\n")
    for i in range(max(len(left), len(right))):
        x = left[i] if i < len(left) else None
        y = right[i] if i < len(right) else None
        if x != y:
            return i + 1, x, y
    return None


def show(line):
    if line is None:
        return "(end of output)"
    text = line.decode("utf-8", errors="replace")
    return text if len(text) <= 300 else text[:300] + " ..."


def main(argv):
    reference = default_reference()
    candidate = None
    levels = ["0", "2"]
    flags = []
    timeout = 60
    keep_going = False
    printed = False
    paths = []
    i = 0
    while i < len(argv):
        option = argv[i]
        value = argv[i + 1] if i + 1 < len(argv) else None
        if option in ("-h", "--help"):
            print(__doc__)
            return 0
        if option == "--reference" and value:
            reference, i = value, i + 1
        elif option == "--candidate" and value:
            candidate, i = value, i + 1
        elif option == "-O" and value:
            levels, i = value.split(","), i + 1
        elif option.startswith("--flag="):
            flags.append(option[len("--flag="):])
        elif option == "--flag" and value:
            flags, i = flags + [value], i + 1
        elif option == "--timeout" and value:
            timeout, i = int(value), i + 1
        elif option == "--keep-going":
            keep_going = True
        elif option == "--printed":
            printed = True
        elif not option.startswith("-"):
            paths.append(option)
        else:
            print(__doc__)
            return 2
        i += 1
    if candidate is None:
        print("buildcmp: --candidate is required", file=sys.stderr)
        return 2

    names = programs(paths or ["examples", "tests/programs", "tests/corpus"])
    same, different = 0, []
    suffix = ".exe" if os.name == "nt" else ""
    with tempfile.TemporaryDirectory(prefix="sable-buildcmp-") as scratch:
        for level in levels:
            for name in names:
                what = f"{name} (-O{level}{''.join(' ' + f for f in flags)})"
                options = [f"-O{level}", *flags]
                outputs = []
                for who, compiler in (("reference", reference), ("candidate", candidate)):
                    executable = os.path.join(scratch, who + suffix)
                    if os.path.exists(executable):
                        os.remove(executable)
                    code, errors, printed_out = build(compiler, name, executable, options)
                    if printed:
                        outputs.append(f"exit {code}".encode() + b"\n--- stdout\n" + printed_out + b"\n--- stderr\n" + errors)
                    elif code != 0:
                        outputs.append(f"build failed: exit {code}".encode() + b"\n" + errors)
                    else:
                        outputs.append(b"built\n" + execute(executable, timeout))
                a, b = outputs
                difference = first_difference(a, b)
                if difference is None:
                    same += 1
                    print(f"same: {what}", flush=True)
                    continue
                different.append(what)
                line, x, y = difference
                print(f"differs: {what}, line {line}")
                print(f"  reference: {show(x)}")
                print(f"  candidate: {show(y)}", flush=True)
                if not keep_going:
                    break
            if different and not keep_going:
                break

    print(f"build: {same} of {same + len(different)} the same" + (f", {len(different)} different" if different else ""))
    return 0 if not different else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
