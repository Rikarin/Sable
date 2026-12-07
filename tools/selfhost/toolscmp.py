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
    lint         'sable lint' of each path given whole, of each directory
                 directly under it (lib/Sable.Core, ...) and, with --each,
                 of each file; --list, levels and bad usages
                 (default paths: examples, tests/negative)
    fix          'sable fix' and 'sable fix --check' on a copy of each file
                 of the paths that 'sable lint' finds anything in, the
                 files it leaves compared (default: examples)
    diag         'sable diag' usages, a pid nothing listens at, and
                 'analyze' of dumps written for it; with $TOOLSCMP_DIAG_PID,
                 counters, tasks and heap of that idle program
    options      the global options (-q, -v, --color, --message-format,
                 -j, --offline) on build, fmt and lint cases

Options:
    --reference <sable>   the compiler held to (default: $SABLE_REFERENCE or
                          the C# driver's Debug build)
    --candidate <sable>   the compiler being made to agree (required)
    --keep-going          count every difference rather than stopping at the
                          first
    --jobs <n>            how many inputs at once (default 4)
    --each                lint: each file too, not only the directories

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


LINT_CORPUS = ["examples", "tests/negative"]

# A dump as 'sable diag dump' writes it, and dumps with odd sections.
DIAG_DUMPS = {
    "full": (
        "sable-dump 1\npid 4242\ntime 2026-12-06T10:20:30.1234567+00:00\n"
        "== counters\nclock.microseconds 99\nmemory.allocations 1234567\nmemory.alive -12\ntasks.spawned 3\nbad line\nx +5\n"
        "== threads\nthread\t1\nframe\tmain + 12\nframe\tstart\nthread\t2\nframe\twait\n"
        "== tasks\ntask\t-1\t-2\trunning\t-2\t0\ntask\t1\t-1\twaiting\t2\t1\ncall\t1\tfetch\t3\ncall\t1\tmain\t0\n"
        "task\t2\t1\tready\t-2\t0\ntask\t7\t99\tready\t-1\t0\n"
        "== heap-retained\ntype\t10\tFoo\ntype\t2000\tBar\nbytes\tFoo\t1234\nbytes\tBar\t64000\n"
        "retainer\t123456\t32\tFoo\t\tBar\tnext\tBaz\n"
    ),
    "unavailable": "sable-dump 1\npid 1\n== counters\n== threads\n== tasks\n== heap-retained\nunavailable\n",
    "empty": "sable-dump 1\n",
    "not": "not a dump\n",
}


def cases_of(tool, reference, paths, each=False):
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
    elif tool == "lint":
        cases.append(("--list", ["lint", "--list"], None))
        for arguments in [["--bad"], ["--allow"], ["--allow", "nothing", "examples/01-hello.sb"],
                          ["-p", "x", "examples/01-hello.sb"], ["tests/programs/nothing-here"], ["--list", "examples"]]:
            cases.append(("lint " + " ".join(arguments), ["lint"] + arguments, None))
        for path in paths or LINT_CORPUS:
            cases.append((path, ["lint", path], None))
            if os.path.isdir(path):
                for name in sorted(os.listdir(path)):
                    inner = os.path.join(path, name).replace("\\", "/")
                    if os.path.isdir(inner):
                        cases.append((inner, ["lint", inner], None))
            if each:
                for file in sb_files([path]):
                    cases.append((file, ["lint", file], None))
                    cases.append((file + " (levels)", ["lint", file, "--error", "unused_local", "--allow", "unused_parameter", "--warn", "var_never_mutated"], None))
    elif tool == "diag":
        for arguments in [[], ["counters"], ["counters", "x"], ["counters", "-1"], ["counters", "12", "--bad", "1"], ["heap", "12", "--refresh", "1"],
                          ["tasks", "12", "--retained"], ["dump", "12", "--all-threads"], ["counters", "12", "--refresh", "x"], ["nothing", "12"],
                          ["analyze"], ["analyze", "nothing.sabledump"], ["analyze", "examples"], ["counters", "999999999999999999999"],
                          ["counters", "1"], ["heap", "1"], ["heap", "1", "--retained"], ["tasks", "1"], ["dump", "1", "-o", "nothing.sabledump"]]:
            cases.append(("diag " + " ".join(arguments), ["diag"] + arguments, None))
        # A program run with SABLE_DIAGNOSTICS=1 (and SABLE_CHECK_LEAKS=1)
        # that stays idle while it is asked, if its pid is given.
        live = os.environ.get("TOOLSCMP_DIAG_PID")
        if live:
            for arguments in [["counters", live], ["tasks", live], ["heap", live], ["heap", live, "--retained"]]:
                cases.append(("diag " + " ".join(arguments), ["diag"] + arguments, None))
    elif tool == "options":
        file = "examples/01-hello.sb"
        bad = "tests/negative/" + sorted(n for n in os.listdir("tests/negative") if n.endswith(".sb"))[0]
        for options in [["-q"], ["--quiet"], ["-v"], ["--color", "always"], ["--color", "never"], ["--color=always"], ["--message-format", "json"],
                        ["--message-format=json"], ["-j", "4"], ["-j4"], ["--offline"], ["--color", "always", "--message-format", "json"]]:
            # 'sable check' is not ported: 'build' stands in for it. Run
            # with --jobs 1: the builds of one file write the same program.
            for name, arguments in [("build", ["build", file]), ("fmt", ["fmt", "--check", file]),
                                    ("fmt bad", ["fmt", "--check", bad]), ("lint bad", ["lint", bad]),
                                    ("build bad", ["build", bad]), ("explain", ["explain", "S3004"])]:
                cases.append((" ".join(options) + " " + name, options + arguments, None))
                cases.append((name + " " + " ".join(options), arguments + options, None))
        for options in [["--color"], ["--color", "sometimes"], ["--message-format", "xml"], ["-j", "x"], ["-j", "0"], ["-j"], ["--message-format"]]:
            cases.append((" ".join(options), options + ["build", bad], None))
    return cases


def run_fix(compiler, file, check):
    """'sable fix' on a copy of the file: what it says, with the copy's
    directory taken out, and the copy as it leaves it."""
    out = tempfile.mkdtemp(prefix="toolscmp-fix-")
    try:
        copy = os.path.join(out, os.path.basename(file))
        shutil.copyfile(file, copy)
        code, stdout, stderr = run(compiler, ["fix", copy] + (["--check"] if check else []))
        with open(copy, "rb") as f:
            written = f.read()
        # The copy's directory as given, and as the compiler writes it
        # relative to the working directory (..\..\Temp\toolscmp-fix-…).
        for marker in [out, out.replace("\\", "/"), os.path.basename(out)]:
            stdout = stdout.replace(marker.encode("utf-8"), b"<out>")
            stderr = stderr.replace(marker.encode("utf-8"), b"<out>")
        return code, stdout, stderr, {"file": written}
    finally:
        shutil.rmtree(out, ignore_errors=True)


def run_diag_analyze(compiler, name):
    out = tempfile.mkdtemp(prefix="toolscmp-diag-")
    try:
        path = os.path.join(out, name + ".sabledump")
        with open(path, "wb") as f:
            f.write(DIAG_DUMPS[name].encode("utf-8"))
        code, stdout, stderr = run(compiler, ["diag", "analyze", path])
        marker = out.encode("utf-8")
        return code, stdout.replace(marker, b"<out>"), stderr.replace(marker, b"<out>"), {}
    finally:
        shutil.rmtree(out, ignore_errors=True)


def main(argv):
    if not argv or argv[0] not in ("fmt", "explain", "completions", "help", "doc", "lint", "fix", "diag", "options"):
        print(__doc__, file=sys.stderr)
        return 2
    tool = argv[0]
    reference = default_reference()
    candidate = None
    keep_going = False
    each = False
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
        elif argv[i] == "--each":
            each = True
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

    cases = cases_of(tool, reference, paths, each)
    if tool == "fix":
        # The files the lints find something in (whatever they find).
        files = sb_files(paths or ["examples"])
        with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as survey:
            linted = list(survey.map(lambda file: run(reference, ["lint", file]), files))
        for file, (code, stdout, _) in zip(files, linted):
            if code == 0 and stdout:
                cases.append((file, ("fix", file, False), None))
                cases.append((file + " --check", ("fix", file, True), None))
    elif tool == "diag":
        for name in DIAG_DUMPS:
            cases.append(("analyze " + name, ("analyze", name), None))

    def compare(case):
        name, arguments, given = case
        if tool in ("doc", "fix") or isinstance(arguments, tuple):
            if isinstance(arguments, tuple) and arguments[0] == "fix":
                a = run_fix(reference, arguments[1], arguments[2])
                b = run_fix(candidate, arguments[1], arguments[2])
            elif isinstance(arguments, tuple):
                a = run_diag_analyze(reference, arguments[1])
                b = run_diag_analyze(candidate, arguments[1])
            else:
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
