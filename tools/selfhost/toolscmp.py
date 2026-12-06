#!/usr/bin/env python3
"""Holds the source tools of the compiler written in Sable to the C# ones (#496).

    tools/selfhost/toolscmp.py <tool> --candidate <sable> [<path>...]

Runs a command with the reference compiler and with the candidate and
compares what each writes to standard output and standard error, byte for
byte, and its exit status.

Tools:
    fmt          'sable fmt -' on each file of the paths (default: lib/,
                 tests/lib, examples, tools/fuzz, compiler/src), each as
                 written and with every line's indentation taken away, so
                 the formatter has work to do; then 'sable fmt --check' over
                 the paths themselves
    explain      'sable explain' of every code 'sable explain --list' gives,
                 the list itself, and of codes that have no page or are none
    completions  'sable completions <shell>' for each shell, and a bad one
    help         'sable --help', 'sable' alone, 'sable help <command>' and
                 'sable <command> --help' for every command, an unknown one
    doc          'sable doc' as HTML and with --json of each file of the
                 paths, and of the standard library (--std) with none given
                 (then examples is the path), every file written compared;
                 and its bad usages

Options:
    --reference <sable>   the compiler held to (default: $SABLE_REFERENCE or
                          the C# driver's Debug build)
    --candidate <sable>   the compiler being made to agree (required)
    --keep-going          count every difference rather than stopping at the
                          first
    --jobs <n>            how many inputs at once (default 4)

Run from the repository root. Exits 0 when the two agree, 1 on a difference,
2 on bad usage.
"""

import concurrent.futures
import os
import shutil
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
FMT_CORPUS = ["lib", "tests/lib", "examples", "tools/fuzz", "compiler/src"]


def default_reference():
    if os.environ.get("SABLE_REFERENCE"):
        return os.environ["SABLE_REFERENCE"]
    exe = ".exe" if os.name == "nt" else ""
    return os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable" + exe)


def run(compiler, arguments, given=None):
    done = subprocess.run([compiler] + arguments, input=given, capture_output=True, timeout=3600)
    return done.returncode, done.stdout, done.stderr


def run_doc(compiler, arguments):
    """'sable doc' into a directory of its own: what it says, with that
    directory's name taken out, and every file it wrote."""
    out = tempfile.mkdtemp(prefix="toolscmp-doc-")
    try:
        code, stdout, stderr = run(compiler, arguments + ["--out", out])
        written = {}
        for directory, _, names in os.walk(out):
            for name in names:
                path = os.path.join(directory, name)
                with open(path, "rb") as f:
                    written[os.path.relpath(path, out).replace("\\", "/")] = f.read()
        marker = out.encode("utf-8")
        return code, stdout.replace(marker, b"<out>"), stderr.replace(marker, b"<out>"), written
    finally:
        shutil.rmtree(out, ignore_errors=True)


def sb_files(paths):
    found = []
    for path in paths:
        if os.path.isdir(path):
            for directory, _, names in os.walk(path):
                for name in names:
                    if name.endswith(".sb"):
                        found.append(os.path.join(directory, name).replace("\\", "/"))
        elif os.path.isfile(path):
            found.append(path.replace("\\", "/"))
    return sorted(found)


def dedented(data):
    return b"\n".join(line.lstrip(b" \t") for line in data.split(b"\n"))


def first_difference(a, b):
    lines_a = a.split(b"\n")
    lines_b = b.split(b"\n")
    for i in range(max(len(lines_a), len(lines_b))):
        x = lines_a[i] if i < len(lines_a) else b"<end>"
        y = lines_b[i] if i < len(lines_b) else b"<end>"
        if x != y:
            return i + 1, x, y
    return 0, b"", b""


def cases_of(tool, reference, paths):
    """Each case: a name, the arguments and what goes to standard input."""
    cases = []
    if tool == "fmt":
        for path in sb_files(paths or FMT_CORPUS):
            with open(path, "rb") as f:
                data = f.read()
            cases.append((path, ["fmt", "-"], data))
            cases.append((path + " (dedented)", ["fmt", "-"], dedented(data)))
        cases.append(("fmt --check", ["fmt", "--check"] + (paths or FMT_CORPUS), None))
    elif tool == "explain":
        _, listed, _ = run(reference, ["explain", "--list"])
        cases.append(("--list", ["explain", "--list"], None))
        for line in listed.decode("utf-8").splitlines():
            code = line.split(" ")[0]
            cases.append((code, ["explain", code], None))
        for odd in ["s1", "3004", "E3004", " S3004 ", "S0017", "S0100", "S3037", "S9999", "S30", "x", "12345", "S-1", "--bad"]:
            cases.append((odd, ["explain", odd], None))
        cases.append(("(none)", ["explain"], None))
    elif tool == "completions":
        for shell in ["bash", "zsh", "fish", "pwsh"]:
            cases.append((shell, ["completions", shell], None))
        cases.append(("(none)", ["completions"], None))
    elif tool == "help":
        _, listed, _ = run(reference, ["--help"])
        names = []
        for line in listed.decode("utf-8").splitlines()[2:]:
            if not line.strip():
                break
            names.append(line[2:14].strip())
        for arguments in [["--help"], ["-h"], ["help"], [], ["help", "nothing"], ["nothing"]]:
            cases.append((" ".join(arguments) or "(none)", arguments, None))
        for name in names:
            cases.append(("help " + name, ["help", name], None))
            cases.append((name + " --help", [name, "--help"], None))
    elif tool == "doc":
        if not paths:
            cases.append(("--std", ["doc", "--std"], None))
            cases.append(("--std --json", ["doc", "--std", "--json"], None))
        for path in sb_files(paths or ["examples"]):
            cases.append((path, ["doc", path], None))
            cases.append((path + " --json", ["doc", path, "--json"], None))
        for arguments in [["--bad"], ["--std", "examples"], ["--std", "-p", "x"], ["-p", "x", "examples/01-hello.sb"], ["tests/programs/nothing-here"]]:
            cases.append((" ".join(arguments), ["doc"] + arguments, None))
    return cases


def main(argv):
    if not argv or argv[0] not in ("fmt", "explain", "completions", "help", "doc"):
        print(__doc__, file=sys.stderr)
        return 2
    tool = argv[0]
    reference = default_reference()
    candidate = None
    keep_going = False
    jobs = 4
    paths = []
    i = 1
    while i < len(argv):
        if argv[i] == "--reference" and i + 1 < len(argv):
            reference = argv[i + 1]
            i += 2
        elif argv[i] == "--candidate" and i + 1 < len(argv):
            candidate = argv[i + 1]
            i += 2
        elif argv[i] == "--jobs" and i + 1 < len(argv):
            jobs = int(argv[i + 1])
            i += 2
        elif argv[i] == "--keep-going":
            keep_going = True
            i += 1
        elif argv[i].startswith("-"):
            print(__doc__, file=sys.stderr)
            return 2
        else:
            paths.append(argv[i])
            i += 1
    if candidate is None:
        print(__doc__, file=sys.stderr)
        return 2

    cases = cases_of(tool, reference, paths)

    def compare(case):
        name, arguments, given = case
        if tool == "doc":
            a = run_doc(reference, arguments)
            b = run_doc(candidate, arguments)
            if a[:3] == b[:3] and a[3] != b[3]:
                for file in sorted(set(a[3]) | set(b[3])):
                    if a[3].get(file) != b[3].get(file):
                        if file not in a[3] or file not in b[3]:
                            return f"{name}: {file} written by {'the reference' if file in a[3] else 'the candidate'} alone"
                        line, left, right = first_difference(a[3][file], b[3][file])
                        return f"{name}: {file} line {line}\n  reference: {left[:400]!r}\n  candidate: {right[:400]!r}"
            a, b = a[:3], b[:3]
        else:
            a = run(reference, arguments, given)
            b = run(candidate, arguments, given)
        if a == b:
            return None
        if b[0] not in (0, 1, 2):
            return f"{name}: the candidate failed (exit {b[0]}): {b[2][-400:].decode('utf-8', 'replace')}"
        if a[0] != b[0]:
            return f"{name}: exit {a[0]} against {b[0]}"
        stream, x, y = ("stdout", a[1], b[1]) if a[1] != b[1] else ("stderr", a[2], b[2])
        line, left, right = first_difference(x, y)
        return f"{name}: {stream} line {line}\n  reference: {left!r}\n  candidate: {right!r}"

    differences = 0
    with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
        for case, report in zip(cases, pool.map(compare, cases)):
            if report is None:
                continue
            differences += 1
            print(report)
            if not keep_going:
                break
    print(f"{tool}: {len(cases)} cases, {differences} differing{'' if keep_going or not differences else ' (stopped at the first)'}")
    return 1 if differences else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
