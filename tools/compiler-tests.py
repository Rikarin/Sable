#!/usr/bin/env python3
"""Runs the compiler's tests: files that run a `sable` binary (#496).

    python -I tools/compiler-tests.py [--sable <binary>] [--jobs N]
                                      [--filter <text>] [--bless] [<path>...]
    python -I tools/compiler-tests.py --weigh <record>...

A test file is Sable source under tests/compiler/ with directives in `//@`
comments that say which command runs it, and its expected output in a sibling
`.out` file (or in `//!` claims beside the lines). tests/compiler/README.md
says the format. A test runs a binary rather than a library: the compiler
written in Sable, as built or released.

Options:
    --sable <binary>  the `sable` that runs the tests: a path, a command on
                      PATH, or a command with arguments (default: $SABLE, else
                      compiler/target/dev/sable, else the release one's:
                      tools/sable_executable.py)
    --jobs <n>        cases run at once, 1 or more (default: the processor count)
    --filter <text>   only the cases whose name ('<file>::<case>') contains
                      the text; repeatable, any of them. One that selects no
                      case is an error, but with --shard or --nightly
    --bless           write what ran as the expected output, rather than
                      comparing with it; a case that fails keeps its own
    --keep            keep each case's directory (printed) for a look
    -v, --verbose     name each case as it passes
    --times           say how long each test file's runs took, the
                      slowest first (the time of the runs, added up)
    --record <file>   write those times to the file, as --weigh reads them
    --shard <i>/<n>   only the test files of the i-th of n shards (1 to n):
                      each file in one shard, the same on every machine,
                      the shards balanced by the files' weights
                      (tools/ci/compiler-test-weights.txt)
    --nightly <skip|only>
                      leave out the cases marked '//@ nightly', or run only
                      them (default: every case)
    --deny-skips      a case that is skipped fails the run: for a job whose
                      machine is made to have what its cases require
    --list            name the cases selected, rather than run them
    --weigh <record>...
                      write tools/ci/compiler-test-weights.txt from the
                      records of runs (--record): each file's most seconds

The paths are test files or directories (every .sb file under one); the
default is tests/compiler. Run from the repository root. The last lines say
why cases were skipped, how many for each reason, and the counts. Exits 0 when every
case passed, 1 when one failed (or was skipped, with --deny-skips), 2 on bad usage: a path or a --filter that
gives no case is one (with --shard or --nightly, which may leave none, it is
not).
"""

import concurrent.futures
import fnmatch
import functools
import glob
import json
import os
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import time
import unicodedata

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.append(os.path.join(ROOT, "tools"))
import git_environment  # noqa: E402
import process_tree  # noqa: E402
import sable_executable  # noqa: E402

git_environment.leave_repository()

DEFAULT_PATHS = ["tests/compiler"]
CASE_NAME = re.compile(r"^[A-Za-z0-9_.+-]+$")
DIRECTIVE = re.compile(r"^\s*//@\s*([a-z-]+)\s*(?::\s*(.*?))?\s*$")
CLAIM = re.compile(r"//!\s*([A-Z]\d{4})(?:\s+([^/\n]*))?")
KNOWN = {"no-final-newline", "run", "agree", "agree-env", "view", "check", "stdin", "env", "files", "blocks", "cuts", "batch", "skip", "requires", "timeout", "source",
         "nightly", "stderr", "no-file", "steps"}
WEIGHTS = os.path.join(ROOT, "tools", "ci", "compiler-test-weights.txt")
RECORDED = re.compile(r"^\s*(\d+(?:\.\d*)?)s?\s+(\S+)\s*$")
CASE_START = re.compile(r"(?m)^//=== ")


# ---------------------------------------------------------------------------
# Reading a test file

class Case:
    def __init__(self, test, name, directives, files, read=None, repository_file=None):
        self.test = test              # the test file, relative to the root
        self.name = name              # the case's name; the file's for a lone case
        self.directives = directives  # key -> value (list for check, env)
        self.files = files            # [(relative path, text)], the main file first
        self.read = read              # for 'files:', gives the text it runs on, as it is run
        self.repository_file = repository_file  # ...and the repository file that is, if one
        self.file_name = name         # for 'files:', the name without its case's

    @property
    def id(self):
        return f"{self.test}::{self.name}"


class BadTest(Exception):
    pass


def read_directives(lines, start, into):
    """Reads the `//@` lines from `start`; returns the first line that is not one."""
    i = start
    while i < len(lines):
        match = DIRECTIVE.match(lines[i])
        if not match:
            break
        key, value = match.group(1), match.group(2) or ""
        if key not in KNOWN:
            raise BadTest(f"line {i + 1}: unknown directive '{key}'")
        if key in ("check", "env", "agree-env", "requires"):
            into[key] = into.get(key, []) + value.split()
        else:
            into[key] = value
        i += 1
    return i


def split_files(name, lines):
    """A case's text into its files: the main one, then each `//--- <path>`."""
    files = [[f"{name}.sb", []]]
    for line in lines:
        if line.startswith("//--- "):
            path = line[6:].strip()
            if not path or path.startswith("/") or ".." in path.split("/"):
                raise BadTest(f"bad file name '{path}'")
            files.append([path, []])
        else:
            files[-1][1].append(line)
    return [(path, expand("".join(text))) for path, text in files]


REPEAT = re.compile(r'\{\{repeat (\d+) "((?:[^"\\]|\\.)*)"\}\}')


def expand(text):
    """`{{repeat N "text"}}` as the text N times (with `\\n`, `\\"` and `\\\\` in it)."""
    def repeated(match):
        piece = re.sub(r"\\(.)", lambda m: "\n" if m.group(1) == "n" else m.group(1), match.group(2))
        return piece * int(match.group(1))
    return REPEAT.sub(repeated, text)


def read_test(test):
    with open(os.path.join(ROOT, test), encoding="utf-8", newline="") as f:
        lines = f.read().splitlines(keepends=True)

    stem = os.path.splitext(os.path.basename(test))[0]
    header = {}
    starts = [i for i, line in enumerate(lines) if line.startswith("//=== ")]
    cases = []
    if not starts:
        body = read_directives(lines, 0, header)
        cases.append(Case(test, stem, header, split_files(stem, lines[body:])))
    else:
        read_directives(lines, 0, header)
        seen = set()
        for n, start in enumerate(starts):
            name = lines[start][6:].strip()
            if not CASE_NAME.match(name) or name in seen:
                raise BadTest(f"line {start + 1}: bad or repeated case name '{name}'")
            seen.add(name)
            given = {}
            body = read_directives(lines, start + 1, given)
            for line in lines[body:starts[n + 1] if n + 1 < len(starts) else len(lines)]:
                if not line.startswith("//"):
                    break
                if DIRECTIVE.match(line):
                    raise BadTest(f"{name}: a '//@' line after a comment is not read; directives come first")
            own = {k: (list(v) if isinstance(v, list) else v) for k, v in header.items()}
            if "run" in given and "agree" not in given:
                # The file's 'agree:' is for the cases that run its 'run:'.
                own.pop("agree", None)
                own.pop("agree-env", None)
            if "steps" in given:
                # A script of its own: the file's command is not its.
                for key in ("run", "agree", "agree-env", "batch", "check", "stdin"):
                    own.pop(key, None)
            for key, value in given.items():
                own[key] = own.get(key, []) + value if isinstance(value, list) else value
            end = starts[n + 1] if n + 1 < len(starts) else len(lines)
            cases.append(Case(test, name, own, split_files(name, lines[body:end])))
    for case in cases:
        if not case.directives.get("agree", "x").strip():
            # 'agree:' with nothing after it: the file's is not this case's.
            case.directives.pop("agree")

    by_name = {case.name: case for case in cases}
    for case in cases:
        if "source" in case.directives:
            # Another command on an earlier case's files: its own text is empty.
            other = by_name.get(case.directives["source"])
            if other is None or other is case or "source" in other.directives:
                raise BadTest(f"{case.name}: 'source:' names no earlier case of its own text")
            if "steps" in case.directives and not case.directives["steps"].strip():
                # Steps of its own (its text) on the earlier case's files, without its script.
                script = "steps" in other.directives and not other.directives["steps"].strip()
                case.files = case.files[:1] + (other.files[1:] if script else other.files)
                continue
            if any(line.strip() and not line.lstrip().startswith("//") for _, text in case.files for line in text.split("\n")):
                raise BadTest(f"{case.name}: a case with 'source:' has no text of its own, but comments")
            case.files = [(f"{case.name}.sb", other.files[0][1])] + other.files[1:]
    for case in cases:
        d = case.directives
        for need in d.get("requires", []):
            problem = bad_need(need)
            if problem:
                raise BadTest(f"{case.name}: 'requires: {need}': {problem}")
        if "steps" in d:
            if "run" in d or "agree" in d or "check" in d or "batch" in d or "stdin" in d or "files" in d:
                raise BadTest(f"{case.name}: a case of 'steps' has no 'run:', 'agree:', 'check:', 'batch:', 'stdin' or 'files:'")
            continue
        if "run" not in d:
            raise BadTest(f"{case.name}: no '//@ run:' directive")
        if "no-final-newline" in case.directives:
            # The newline before the next case's line is not the case's.
            path, text = case.files[0]
            case.files[0] = (path, text[:-1] if text.endswith("\n") else text)

    expanded = []
    for case in cases:
        # In a file of several cases, a 'files:' case's names start with its
        # own: two cases may run on the same files.
        prefix = case.name + "/" if starts else ""
        expanded.extend(files_cases(test, case, prefix) if "files" in case.directives else [case])
    return expanded


def files_cases(test, case, prefix=""):
    """A `files:` case as a case for each file it matches (and each prefix of it, with `cuts:`)."""
    d = case.directives
    matched = set()
    patterns = d["files"].split()
    for pattern in patterns:
        if not pattern.startswith("!"):
            files = [p for p in (p.replace("\\", "/") for p in glob.glob(pattern, root_dir=ROOT, recursive=True))
                     if not any(part in SKIPPED for part in p.split("/"))]
            if not files:
                # Its directory moved or renamed: the case would run on less, or on nothing, without a word.
                raise BadTest(f"{case.name}: 'files: {pattern}' matches no file")
            matched.update(files)
    # '!<glob>' leaves out what it matches.
    matched = {p for p in matched if not any(fnmatch.fnmatchcase(p, x[1:]) for x in patterns if x.startswith("!"))}
    cases = []
    for path in sorted(matched):
        try:
            blocks = file_blocks(path, d.get("blocks")) if path.endswith(".md") else None
        except (UnicodeDecodeError, OSError):
            blocks = None  # its own case fails, as it is run
        if blocks is None:
            cases.append(Case(test, path, d, [], read=functools.partial(file_text, path), repository_file=path))
        else:
            cases.extend(Case(test, f"{path}#{name}", d, [], read=functools.partial(block_text, path, d.get("blocks"), name)) for name in blocks)
    if not cases:
        raise BadTest(f"{case.name}: 'files: {d['files']}' gives no case")
    cuts = int(d.get("cuts") or 0)
    for each in list(cases):
        # As an editor sees the file being typed: its text cut short.
        cases.extend(Case(test, f"{each.name}@{k}/{cuts}", d, [], read=functools.partial(cut_text, each.read, k, cuts)) for k in cut_places(each, cuts))
    for each in cases:
        each.file_name = each.name
        each.name = prefix + each.name
    return cases


# What gives the text of a 'files:' case. Only its name is needed to select
# it, so the repository's files are read as their cases are run, a few kept for
# the cases that follow on the same one; but for a Markdown file, whose blocks
# are cases each.

@functools.lru_cache(maxsize=32)
def file_text(path):
    return read_text(os.path.join(ROOT, path))


@functools.lru_cache(maxsize=32)
def file_blocks(path, mark):
    """The ```sable blocks of a Markdown file by the names of their cases:
    their numbers, or with 'blocks: <mark>' their headings'."""
    text = file_text(path)
    return dict(marked_blocks(text, mark)) if mark is not None else {str(n): block for n, block in enumerate(markdown_blocks(text))}


def block_text(path, mark, name):
    return file_blocks(path, mark)[name]


def cut_text(read, k, cuts):
    text = read()
    return text[:len(text) * k // cuts]


def cut_places(case, cuts):
    """Which of a case's cuts at k/cuts, k from 1, leave out some of its text
    and not all: every one, but of a text shorter than the cuts are many. A
    file of 4 bytes for each cut has a character for each."""
    if cuts < 2:
        return []
    try:
        if case.repository_file and os.path.getsize(os.path.join(ROOT, case.repository_file)) >= 4 * cuts:
            return range(1, cuts)
        length = len(case.read())
    except (UnicodeDecodeError, OSError):
        return []
    return [k for k in range(1, cuts) if 0 < length * k // cuts < length]


PACKAGE_MANIFESTS = ("package.sb", "workspace.sb")

SKIPPED = {".git", ".claude", "node_modules", "bin", "obj", "target", "artifacts", "TestResults"}


def markdown_blocks(markdown):
    """The ```sable blocks of a Markdown file, in order, however indented."""
    lines, blocks, i = markdown.replace("\r\n", "\n").split("\n"), [], 0
    while i < len(lines):
        if lines[i].lstrip().startswith("```sable"):
            end = next((j for j in range(i + 1, len(lines)) if lines[j].strip() == "```"), -1)
            if end < 0:
                break
            blocks.append("\n".join(lines[i + 1:end]) + "\n")
            i = end
        i += 1
    return blocks


def marked_blocks(markdown, mark):
    """The ```sable blocks whose info string has the word `mark`, each with a
    name: its heading's, counted from the second under one heading. One that
    does not say its module is given one."""
    lines, blocks, counts, heading, i = markdown.replace("\r\n", "\n").split("\n"), [], {}, "top", 0
    while i < len(lines):
        if lines[i].startswith("#"):
            heading = re.sub(r"[^a-z0-9.]+", "-", lines[i].lower()).strip("-")
        elif lines[i].lstrip().startswith("```"):
            end = next((j for j in range(i + 1, len(lines)) if lines[j].strip() == "```"), len(lines))
            info = lines[i].strip()[3:].split()
            if info[:1] == ["sable"] and mark in info[1:]:
                counts[heading] = counts.get(heading, 0) + 1
                name = heading if counts[heading] == 1 else f"{heading}-{counts[heading]}"
                text = "\n".join(lines[i + 1:end]) + "\n"
                blocks.append((name, text if re.search(r"^module ", text, re.M) else "module Example\n" + text))
            i = end
        i += 1
    return blocks


# ---------------------------------------------------------------------------
# Running a case

# How many characters of paths one run of a batch is given: Windows refuses a
# command line of more than 32767, and a repository file is written at its
# path, which may be long.
BATCH_LINE = 24000


def takes_files(case):
    """Whether the case's file goes at the end of its command line, where a
    batch's go: not where the line says what it runs on, its own file or a
    folder (`run: check .`), nor with `no-file`."""
    if "no-file" in case.directives:
        return False
    folders = {".", "./"} | {path[:at] for path, _ in case.files for at in range(len(path)) if path[at] == "/"}
    for argument in shlex.split(case.directives.get("run", ""))[1:]:
        if "{file}" in argument or "{case}" in argument or argument in folders or os.path.isdir(argument.replace("{root}", ROOT)):
            return False
    return True


def units(cases):
    """The runs to make: a case each, or for `batch: N`, up to N cases of a file
    that are run alike (one file each, at the end of the command line, not on
    standard input) to a run, and no more than fit on a command line."""
    found, batches, lengths = [], {}, {}  # lengths: of the paths of each file's last run
    for case in cases:
        d = case.directives
        size = int(d.get("batch") or 0)
        if size and (case.read is not None or len(case.files) == 1) and "stdin" not in d and takes_files(case):
            alike = tuple(sorted((k, tuple(v) if isinstance(v, list) else v) for k, v in d.items()))
            group = batches.setdefault((case.test, alike), [[]])
            length = len(case_path(case)) + 3  # with its quotes and a space
            if group[-1] and (len(group[-1]) == size or lengths[id(group)] + length > BATCH_LINE):
                group.append([])
                lengths[id(group)] = 0
            group[-1].append(case)
            lengths[id(group)] = lengths.get(id(group), 0) + length
        else:
            found.append([case])
    for group in batches.values():
        found.extend(group)
    return found


def writable(function, name, _):
    """rmtree's onerror: a repository's objects are read-only on Windows,
    and removed once they are made writable."""
    os.chmod(name, 0o700)
    function(name)


def remove_tree(directory):
    """A case's directory removed whole, its repositories' read-only objects
    too (#935): what cannot be removed even so is left."""
    try:
        shutil.rmtree(directory, onerror=writable)
    except OSError:
        shutil.rmtree(directory, ignore_errors=True)


def run_unit(unit, sable, keep):
    first = unit[0]
    d = first.directives
    if "skip" in d:
        return [Result(c, skipped=d["skip"] or "skipped") for c in unit]
    lacking = missing(d.get("requires", []), sable[0])
    if lacking:
        return [Result(c, skipped=f"this machine lacks {lacking}") for c in unit]
    texts, unreadable = {}, []
    for case in unit:
        try:
            texts[case.id] = case.read() if case.read is not None else case.files[0][1]
        except (UnicodeDecodeError, OSError) as e:
            # A file that is not UTF-8 fails its own case, not the others run with it.
            unreadable.append(Result(case, failure=f"{case.file_name} is not a UTF-8 text file: {e}"))
    if unreadable:
        rest = [c for c in unit if c.id in texts]
        return unreadable + (run_unit(rest, sable, keep) if rest else [])
    if "agree" in d:
        # The same output from a second command (the interpreter, for a
        # program 'run' builds natively): each run on its own copy of the case.
        def alike(case, run):
            own = {k: v for k, v in case.directives.items() if k not in ("agree", "agree-env")}
            if run is not None:
                own["run"] = run
                # 'agree-env:' after 'env:', so that it wins.
                own["env"] = own.get("env", []) + case.directives.get("agree-env", [])
            return Case(case.test, case.name, own, case.files, case.read, case.repository_file)
        results = run_unit([alike(c, None) for c in unit], sable, keep)
        others = run_unit([alike(c, d["agree"]) for c in unit], sable, keep)
        for result, other in zip(results, others):
            problems = [p for p in (result.failure, other.failure and f"'{d['agree']}': {other.failure}") if p]
            if result.actual != other.actual:
                problems.append(f"'{d['agree']}' gives other output:\n" + diff(result.actual or "", other.actual or ""))
            elif d.get("view", "").split()[:1] == ["none"] and result.stdout != other.stdout:
                # Nothing is kept to compare with: the two say the same, whole.
                problems.append(f"'{d['agree']}' says other things:\n" + diff(result.stdout or "", other.stdout or ""))
            result.failure = "\n".join(problems) or None
            # Each command's own, by its command line.
            result.hidden = [(line, status, said) for line, each in ((d["run"], result), (d["agree"], other)) for _, status, said in each.hidden]
        return results

    directory = tempfile.mkdtemp(prefix="sable-test-")
    slash = directory.replace("\\", "/")
    try:
        inputs = []  # (case, the path given, its text)
        if "steps" in d:
            return [run_steps(first, sable, directory)]
        if len(unit) > 1 or (first.read is not None and not first.repository_file):
            # A batch, a file cut short or a Markdown block: each file written
            # out under its case's name, relative to the directory, so that
            # thousands fit on a command line, and a case's output is the
            # same whatever else is run with it.
            cwd = directory
            for case in unit:
                text = texts[case.id]
                path = case_path(case)
                full = os.path.join(directory, *path.split("/"))
                os.makedirs(os.path.dirname(full), exist_ok=True)
                with open(full, "w", encoding="utf-8", newline="") as f:
                    f.write(text)
                inputs.append((case, path, text))
        elif first.read is not None:
            cwd = ROOT
            inputs.append((first, first.repository_file, texts[first.id]))
        else:
            cwd = directory
            # An editor's session ('stdin: lsp') is no file of the case's.
            for path, text in first.files[1 if d.get("stdin", "").strip() == "lsp" else 0:]:
                full = os.path.join(directory, *path.split("/"))
                os.makedirs(os.path.dirname(full), exist_ok=True)
                with open(full, "w", encoding="utf-8", newline="") as f:
                    f.write(text)
            inputs.append((first, first.files[0][0], first.files[0][1]))

        main, main_text = inputs[0][1], inputs[0][2]

        def substitute(text):
            return text.replace("{file}", main).replace("{case}", slash).replace("{root}", ROOT.replace("\\", "/")).replace("{sable}", sable[0].replace("\\", "/"))

        written = shlex.split(d["run"])
        arguments = [substitute(a) for a in written]
        stdin = None
        session = None
        if d.get("stdin", "").split()[:1] == ["lsp"]:
            if len(unit) > 1:
                raise BadTest("a batch cannot be given on standard input")
            source = d["stdin"].split()[1:]
            session = main_text if not source else dict(first.files)[source[0]]
        elif "stdin" in d:
            if len(unit) > 1:
                raise BadTest("a batch cannot be given on standard input")
            source = d["stdin"].split()
            text = substitute(main_text if not source else dict(first.files)[source[0]])
            stdin = text.encode("utf-8")
        elif len(unit) > 1:
            arguments += [path for _, path, _ in inputs]
        elif "no-file" not in d and not any("{file}" in a for a in written) and not any(os.path.isdir(os.path.join(cwd, a)) for a in arguments[1:]) \
                and not any(p in PACKAGE_MANIFESTS for p, _ in first.files):
            # An argument that names a directory stands in place of the main
            # file: '.' the case's, with all its files ('run: check .'), or
            # one of the repository's ('run: check {root}/tests/corpus'); a
            # package's case runs on the package in its directory.
            arguments.append(main)

        env = dict(os.environ)
        env["NO_COLOR"] = "1"
        for pair in d.get("env", []):
            key, _, value = pair.partition("=")
            env[key] = substitute(value)

        timeout = float(d.get("timeout") or 300)
        if session is not None:
            # An editor's session with a language server: what it was
            # answered, masked; the server's log is not compared.
            masks = Masks(directory)
            out, problems, status = LspSession(sable + arguments, cwd, env, masks).run(substitute(masks.substitute(session)), timeout)
            result = evaluate(first, out, "", status, main, main_text, Context(sable, arguments, cwd, env, None))
            if problems:
                result.failure = "\n".join(filter(None, [result.failure, *problems]))
            return [result]
        try:
            # A case given no input reads none: not the runner's own, which
            # may be a pipe left open that a read would wait on (#763).
            completed = process_tree.run(sable + arguments, timeout, input=stdin, cwd=cwd, env=env)
            stdout, stderr, status = completed.stdout, completed.stderr, completed.returncode
        except subprocess.TimeoutExpired:
            return [Result(c, failure=f"timed out after {timeout:g}s") for c in unit]

        def clean(data):
            return cleaned(data, directory)

        out = stdout.decode("utf-8", errors="replace")
        err = clean(stderr.decode("utf-8", errors="replace"))
        paths = [path for _, path, _ in inputs]
        sections = split_sections(out, paths) if len(unit) > 1 else [out]
        context = Context(sable, arguments, cwd, env, stdin)
        context.directory = directory
        checks = d.get("check", [])
        if d.get("view", "").split() == ["file"] or ("stdin" not in d and {"fixpoint", "same-tree"} & set(checks)):
            # The output is each file as the command left it ('sable fmt'):
            # the checks run once for the whole batch too.
            context.after = {path: read_text(os.path.join(cwd, path)) for path in paths}
            if "same-tree" in checks:
                for _, path, text in inputs:
                    before = os.path.join(directory, "before", *path.split("/"))
                    os.makedirs(os.path.dirname(before), exist_ok=True)
                    with open(before, "w", encoding="utf-8", newline="") as f:
                        f.write(text)
                befores = ["before/" + path for path in paths]
                dumped = again(sable, ["dump", "tree", *befores], directory, env, None)
                before = split_sections(dumped, befores) if len(paths) > 1 else [dumped]
                dumped = again(sable, ["dump", "tree", *paths], cwd, env, None)
                after = split_sections(dumped, paths) if len(paths) > 1 else [dumped]
                context.trees = dict(zip(paths, zip(before, after)))
            if "fixpoint" in checks:
                again(sable, arguments, cwd, env, None)
                context.again = {path: read_text(os.path.join(cwd, path)) for path in paths}
            sections = [context.after[path] for path in paths]
        # A file is compared as it is; what a command printed, with its paths named.
        return [evaluate(case, section if context.after is not None else clean(section), err, status, path, text, context)
                for (case, path, text), section in zip(inputs, sections)]
    finally:
        if keep:
            print(f"kept {first.id}: {directory}", file=sys.stderr)
        else:
            remove_tree(directory)


def cleaned(data, directory):
    """What a command printed, with '\n' for newlines and the case's
    directory and the repository named `{case}` and `{root}`."""
    text = data.replace("\r\n", "\n")
    # The resolved path first: on macOS the directory given, /var/folders/…,
    # is inside the one a command's working directory resolves to,
    # /private/var/folders/…, and replacing it first would leave '/private'.
    for path in dict.fromkeys([os.path.realpath(directory), directory]):
        text = text.replace(path, "{case}").replace(path.replace("\\", "/"), "{case}")
    text = text.replace(ROOT, "{root}").replace(ROOT.replace("\\", "/"), "{root}")
    # The port the system chose for a web server, in the line that logs it.
    text = LISTENING.sub(r"\1{port}", text)
    # A path under them as Windows writes it, with '\': as the others do.
    return SEPARATED.sub(lambda m: m.group(1) + m.group(2).replace("\\", "/"), text)


def case_path(case):
    """The path a case's main file is written at in its directory: `<name>.sb`;
    a repository file's path; a Markdown block's or a cut file's name, with
    `@k-n` for `@k/n`, and `.sb`."""
    if case.read is None:
        return case.files[0][0]
    if case.repository_file:
        return case.repository_file
    name = re.sub(r"@(\d+)/(\d+)$", r"@\1-\2", case.file_name)
    return name if name.endswith(".sb") else name + ".sb"


def outside_quotes(text, needle):
    """Where the last `needle` outside quotes ('...' or "...") is in the text, or -1."""
    found, quote, i = -1, None, 0
    while i < len(text):
        c = text[i]
        if quote:
            if c == "\\" and quote == '"':
                i += 1
            elif c == quote:
                quote = None
        elif c in "'\"":
            quote = c
        elif text.startswith(needle, i):
            found = i
        i += 1
    return found


def note_hidden(hidden, step, status, said):
    """Keeps what a command that failed said where its case leaves it out
    (`| -`, `stderr: none`), in the list that is its Result's `hidden`: shown
    with the case's failure, never compared, so that a run that ends
    otherwise than expected (a signal, a link's error) says why."""
    if status != 0 and said.strip():
        hidden.append((step, status, said))


def stderr_kept(case, err):
    """What of standard error is compared: all of it, or as `stderr:` says,
    'none' or 'grep [-o] <regex>' as the view; of each command, in a case of
    `steps`."""
    how = case.directives.get("stderr")
    if how is None:
        return err
    how = how.strip()
    if how != "none" and not how.startswith("grep "):
        raise BadTest(f"{case.name}: stderr is 'none' or 'grep [-o] <regex>'")
    return "" if how == "none" else grepped(case, how[len("grep "):], err)


def run_steps(case, sable, directory):
    """A case of `steps`: its script's commands run in turn in the case's
    directory, each command's output headed by its line."""
    hidden = []
    result = run_script(case, sable, directory, hidden)
    result.hidden = hidden
    return result


def run_script(case, sable, directory, hidden):
    d = case.directives
    source = d["steps"].strip()
    files = case.files if source else case.files[1:]
    script = dict(case.files).get(source) if source else case.files[0][1]
    if script is None:
        raise BadTest(f"{case.name}: 'steps: {source}' names no file of the case")
    lines = [line.strip() for line in script.splitlines()]
    lines = [line for line in lines if line and not line.startswith("//")]
    lacking = unsendable(lines)
    if lacking:
        return Result(case, skipped=lacking)
    for path, text in files:
        full = os.path.join(directory, *path.split("/"))
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8", newline="") as f:
            f.write(text)
    slash = directory.replace("\\", "/")
    main = case.files[0][0] if source else None
    # What a 'wait' took of a line: '{name}' for each named group of its pattern.
    taken = {}
    running = {}  # the programs started in the background, by name
    pids = {}  # their process ids, kept once they end: '{<name>.pid}'

    def substitute(text):
        if main is not None:
            text = text.replace("{file}", main)
        for key, value in taken.items():
            text = text.replace("{" + key + "}", value)
        for key, pid in pids.items():
            text = text.replace("{" + key + ".pid}", str(pid))
        text = text.replace("{python}", sys.executable.replace(chr(92), "/"))
        return text.replace("{case}", slash).replace("{root}", ROOT.replace("\\", "/")).replace("{sable}", sable[0].replace("\\", "/"))

    def path(relative):
        given = substitute(relative)
        # '{root}/...' is the repository's; anything else the case's.
        return os.path.normpath(given) if os.path.isabs(given) else os.path.join(directory, *given.split("/"))

    def here(relative):
        # A path as a view gives it: from the current directory.
        given = substitute(relative)
        return os.path.normpath(given) if os.path.isabs(given) else os.path.join(cwd, *given.split("/"))

    def program_of(word, rest):
        arguments = [substitute(a) for a in shlex.split(rest)]
        if word == "sable":
            return sable + arguments
        if not arguments:
            raise BadTest(f"{case.name}: '$' names no program")
        found = arguments[0]
        if os.path.isabs(found):
            pass
        elif "/" in found or found.startswith("."):
            found = os.path.join(cwd, *found.split("/"))
            if os.name == "nt" and not os.path.exists(found) and os.path.exists(found + ".exe"):
                found += ".exe"
        else:
            found = shutil.which(found) or found
        return [found] + arguments[1:]

    def command_and_view(rest):
        bar = outside_quotes(rest, " | ")
        return (rest[:bar], rest[bar + 3:].strip()) if bar >= 0 else (rest, d.get("view", "stdout"))

    env = dict(os.environ)
    env["NO_COLOR"] = "1"
    for pair in d.get("env", []):
        key, _, value = pair.partition("=")
        env[key] = substitute(value)
    cwd = directory
    timeout = float(d.get("timeout") or 300)
    deadline = time.monotonic() + timeout
    patience = max(BACKGROUND_PATIENCE, float(d.get("timeout") or 0) / 2)
    out = []

    def said():
        # What a 'wait' took ('{url}', '{token}') is written so wherever it
        # was said, the longest first: a port or a token is the run's own.
        text = "".join(out)
        for key, value in sorted(taken.items(), key=lambda kv: -len(kv[1])):
            if value:
                text = text.replace(value, "{" + key + "}")
        return text

    def named(rest):
        name, _, more = rest.partition(" ")
        if name not in running:
            raise BadTest(f"{case.name}: no program '{name}' was started")
        return running[name], more.strip()

    try:
        for text in lines:
            word, _, rest = text.partition(" ")
            rest = rest.strip()
            if word == "cd":
                cwd = path(rest)
                if not os.path.isdir(cwd):
                    raise BadTest(f"{case.name}: 'cd {rest}': no such directory of the case")
            elif word == "env":
                for pair in shlex.split(rest):
                    key, _, value = pair.partition("=")
                    env[key] = substitute(value)
            elif word == "write":
                if rest[:1] in ("'", '"'):
                    # A quoted path, which may hold spaces.
                    close = rest.find(rest[0], 1)
                    name, content = rest[1:close], rest[close + 1:].strip()
                else:
                    name, _, content = rest.partition(" ")
                os.makedirs(os.path.dirname(path(name)), exist_ok=True)
                with open(path(name), "w", encoding="utf-8", newline="") as f:
                    f.write(substitute(json.loads(content)))
            elif word == "delete":
                target = path(rest)
                if os.path.isdir(target):
                    # A repository's objects are read-only on Windows.
                    shutil.rmtree(target, onerror=writable)
                else:
                    os.remove(target)
            elif word == "copy":
                source_path, target = (path(p) for p in shlex.split(rest))
                os.makedirs(os.path.dirname(target), exist_ok=True)
                if os.path.isdir(source_path):
                    shutil.copytree(source_path, target, dirs_exist_ok=True)
                else:
                    shutil.copyfile(source_path, target)
            elif word in ("file", "files"):
                # Files a command left, as the view of that name shows them,
                # then through the view after '|' if one is given.
                bar = outside_quotes(rest, " | ")
                listed, view = (rest[:bar], rest[bar + 3:].strip()) if bar >= 0 else (rest, "stdout")
                out.append(f"//--- {text}\n")
                out.append(shown(case, view, files_shown(case, word, shlex.split(listed), (here, directory)), "", 0, (here, directory)))
            elif word in ("sable", "$", "until"):
                ready = None
                if word == "until":
                    # 'until <regex> -- <command>': the command run again, a
                    # bounded number of times, until its output (standard
                    # output, then error) has a match; for what another
                    # process does in its own time.
                    expression, dashes, rest = rest.partition(" -- ")
                    word, _, rest = rest.strip().partition(" ")
                    if not dashes or word not in ("sable", "$"):
                        raise BadTest(f"{case.name}: 'until <regex> -- sable ...' or 'until <regex> -- $ ...', not '{text}'")
                    try:
                        ready = re.compile(substitute(expression.strip()), re.MULTILINE)
                    except re.error as e:
                        raise BadTest(f"{case.name}: '{text}': {e}")
                command, view = command_and_view(rest)
                program = program_of(word, command)
                tries = 0
                while True:
                    left = deadline - time.monotonic()
                    try:
                        completed = process_tree.run(program, max(left, 1), cwd=cwd, env=env)
                    except subprocess.TimeoutExpired:
                        return Result(case, failure=f"timed out after {timeout:g}s in '{text}'")
                    except OSError as e:
                        return Result(case, failure=f"'{text}': {e}")
                    stdout = cleaned(completed.stdout.decode("utf-8", errors="replace"), directory)
                    stderr = cleaned(completed.stderr.decode("utf-8", errors="replace"), directory)
                    tries += 1
                    if ready is None or ready.search(stdout + stderr):
                        break
                    if tries >= UNTIL_TRIES or time.monotonic() > deadline:
                        out.append(f"//--- {text}\n")
                        return Result(case, failure=f"'{text}': no line matched after {tries} tries; the last said:\n{stdout}{stderr}", actual=said())
                    time.sleep(UNTIL_PAUSE)
                out.append(f"//--- {text}\n")
                # A program that aborts is 134 to Windows and to a shell, and the
                # signal, -6, to subprocess elsewhere.
                status = 134 if completed.returncode == -6 else completed.returncode
                if view == "-":
                    if status != 0:
                        note_hidden(hidden, text, status, stdout + stderr)
                        out.append(f"//--- exit {status}\n")
                else:
                    kept = stderr_kept(case, stderr)
                    if kept != stderr:
                        note_hidden(hidden, text, status, stderr)
                    out.append(shown(case, view, stdout, kept, status, (here, directory)))
            elif word == "start":
                # A program in the background, named for the steps that drive it.
                name, _, more = rest.partition(" ")
                kind, _, command = more.strip().partition(" ")
                if not CASE_NAME.match(name) or kind not in ("sable", "$"):
                    raise BadTest(f"{case.name}: 'start <name> sable ...' or 'start <name> $ <program> ...', not '{text}'")
                if name in running:
                    raise BadTest(f"{case.name}: '{name}' is started already")
                command, view = command_and_view(command.strip())
                try:
                    running[name] = Background(program_of(kind, command), cwd, env, view)
                    pids[name] = running[name].process.pid
                except OSError as e:
                    return Result(case, failure=f"'{text}': {e}")
            elif word == "send":
                program, content = named(rest)
                problem = program.send(substitute(json.loads(content)))
                if problem:
                    return Result(case, failure=f"'{text}': {problem}")
            elif word == "signal":
                program, signal_name = named(rest)
                problem = program.signal(signal_name)
                if problem:
                    return Result(case, failure=f"'{text}': {problem}")
            elif word == "wait" and named(rest)[1].startswith("file "):
                # A file the program writes, for one that prints nothing
                # when it is ready: looked for until it is there, bounded.
                program, more = named(rest)
                place = here(more[5:].strip())
                out.append(f"//--- {text}\n")
                until = min(deadline, time.monotonic() + patience)
                while not os.path.exists(place):
                    if program.process.poll() is not None:
                        return Result(case, failure=f"'{text}': it ended, and the file is not there; it wrote:\n{program.left()}", actual=said())
                    if time.monotonic() > until:
                        return Result(case, failure=f"'{text}': the file was not there within {patience:g}s", actual=said())
                    time.sleep(UNTIL_PAUSE)
                out.append(f"{more[5:].strip()} is there\n")
            elif word == "wait":
                program, expression = named(rest)
                try:
                    pattern = re.compile(expression)
                except re.error as e:
                    raise BadTest(f"{case.name}: '{text}': {e}")
                line, match = program.wait(pattern, patience, deadline)
                out.append(f"//--- {text}\n")
                if match is None:
                    return Result(case, failure=f"'{text}': {line}", actual=said())
                # Each named group's text is '{name}' in the line and in the steps after it.
                masked, at = [], 0
                for key, value in sorted(match.groupdict().items(), key=lambda kv: match.start(kv[0])):
                    if value is None:
                        continue
                    taken[key] = value
                    masked.append(line[at:match.start(key)] + "{" + key + "}")
                    at = match.end(key)
                out.append(cleaned("".join(masked) + line[at:], directory) + "\n")
            elif word in ("end", "ended", "kill"):
                program, more = named(rest)
                if more:
                    raise BadTest(f"{case.name}: '{word} <name>' takes nothing more")
                del running[rest]
                if word == "kill":
                    program.kill()
                    continue
                stdout, stderr, status = program.end(deadline, close=word == "end")
                out.append(f"//--- {text}\n")
                if status is None:
                    still = "" if word == "end" else ", its input open"
                    return Result(case, failure=f"'{text}': it did not end within {timeout:g}s{still}", actual=said())
                stdout, stderr = cleaned(stdout, directory), cleaned(stderr, directory)
                out.append(shown(case, program.view, stdout, stderr_kept(case, stderr), status, (here, directory)) if program.view != "-"
                           else f"//--- exit {status}\n" if status != 0 else "")
            else:
                raise BadTest(f"{case.name}: unknown step '{text}'")
        if running:
            return Result(case, failure=f"still running when the steps ended: {', '.join(running)} (end or kill each)", actual=said())
        return Result(case, actual=said())
    finally:
        for program in running.values():
            program.kill()


READS = 3  # times a background program's output is read where reading it fails
BACKGROUND_PATIENCE = 60  # seconds a 'wait' waits for its line or file, or half the 'timeout:' a case states if that is more
UNTIL_TRIES = 300  # times 'until' runs its command at most
UNTIL_PAUSE = 0.1  # seconds between them, and between looks for a file
SIGNALS = ("HUP", "INT", "QUIT", "KILL", "USR1", "USR2", "TERM")
# What a console can be told on Windows: Ctrl+C an interrupt, Ctrl+Break the
# runtime's quit (runtime/platform_process_win32.c).
WINDOWS_EVENTS = {"INT": 0, "QUIT": 1}


def unsendable(lines):
    """Why the steps cannot run here, or None: a signal with no meaning on
    this system (on Windows, all but INT and QUIT, which are Ctrl+C and
    Ctrl+Break)."""
    for line in lines:
        word, _, rest = line.partition(" ")
        if word != "signal":
            continue
        name = rest.split()[-1] if rest.split() else ""
        if name not in SIGNALS:
            raise BadTest(f"'{line}': a signal is one of {', '.join(SIGNALS)}")
        if os.name == "nt" and name not in WINDOWS_EVENTS:
            return f"signal {name} has no meaning on Windows"
    return None


# Sends a console's Ctrl+C or Ctrl+Break to the programs of the console of
# the process given: attached to that console alone, it raises the event
# for every program on it but itself. It says "sent" once it has, and leaves
# at once: the event comes to it too, on a thread of its own, which runs
# Python while the interpreter would be taken down.
WINDOWS_SENDER = """
import ctypes, os, sys
kernel = ctypes.WinDLL("kernel32", use_last_error=True)
kernel.FreeConsole()
if not kernel.AttachConsole(int(sys.argv[1])):
    sys.exit(f"cannot attach to its console: error {ctypes.get_last_error()}")
# Deaf to the event itself, Ctrl+Break as well as Ctrl+C.
deaf = ctypes.WINFUNCTYPE(ctypes.c_int, ctypes.c_uint)(lambda event: 1)
kernel.SetConsoleCtrlHandler(deaf, True)
if not kernel.GenerateConsoleCtrlEvent(int(sys.argv[2]), 0):
    sys.exit(f"cannot raise the event: error {ctypes.get_last_error()}")
print("sent", flush=True)
os._exit(0)
"""
# How often a sender that crashed before it sent anything is started, all told.
SENDERS = 3


def send_console_event(pid, event, sender=WINDOWS_SENDER):
    """Raises a console event for the process's console; why it could not,
    or None. A sender that crashes (seen under load, #5950: an exit status
    that is an NTSTATUS) has done its work if it said so, and is otherwise
    started again, which is said."""
    for attempt in range(1, SENDERS + 1):
        sent = subprocess.run([sys.executable, "-I", "-c", sender, str(pid), str(event)],
                              stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                              creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        said = sent.stdout.decode("utf-8", errors="replace").strip()
        if sent.returncode == 0 or said == "sent":
            return None
        if sent.returncode & 0xC0000000 != 0xC0000000:
            return said or f"the sender exited {sent.returncode}"
        print(f"the sender of a console event crashed ({sent.returncode & 0xFFFFFFFF:#010x}), {attempt} of {SENDERS}", file=sys.stderr, flush=True)
    return f"the sender crashed {SENDERS} times"


class Background:
    """A program a case's steps started in the background: its standard
    input open for 'send', each line of its standard output and error kept
    as it comes, for 'wait' to take and 'end' to show what is left. It is
    ended with what it started (process_tree.py). On POSIX
    it is a session of its own, so that a signal goes to it alone; on
    Windows it has a console of its own (hidden), so that a console's event
    goes to it and what it starts, not to the runner."""

    def __init__(self, program, cwd, env, view):
        import threading
        self.view = view
        options = {}
        if os.name == "nt":
            startup = subprocess.STARTUPINFO()
            startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
            startup.wShowWindow = 0
            options = {"creationflags": subprocess.CREATE_NEW_CONSOLE, "startupinfo": startup}
            # A process inherits whether it ignores Ctrl+C, and the runner
            # may have been started ignoring it (a shell's background job):
            # the program is to be told.
            import ctypes
            ctypes.WinDLL("kernel32").SetConsoleCtrlHandler(None, False)
        self.process = process_tree.Program(program, cwd=cwd, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, **options)
        self.lines = {"stdout": [], "stderr": []}  # [text, taken]
        self.open = {"stdout": True, "stderr": True}
        self.changed = threading.Condition()
        self.readers = [threading.Thread(target=self.read, args=(stream, name), daemon=True)
                        for stream, name in ((self.process.stdout, "stdout"), (self.process.stderr, "stderr"))]
        for reader in self.readers:
            reader.start()

    def read(self, stream, name):
        """Reads a stream to its end. A read that fails is tried again, as
        Python's own has failed on a loaded machine (#6136: 'ValueError:
        PyMemoryView_FromBuffer()'); one that goes on failing is said among
        the lines, so that the case fails for what happened, not for a line
        that never came."""
        failures = 0
        while True:
            try:
                raw = stream.readline()
            except Exception as e:
                failures += 1
                if failures < READS:
                    continue
                raw = None
                said = f"(the runner could not read its {name}: {type(e).__name__}: {e})\n"
            if raw == b"":
                break
            with self.changed:
                self.lines[name].append([said if raw is None else raw.decode("utf-8", errors="replace"), False])
                self.changed.notify_all()
            if raw is None:
                break
        with self.changed:
            self.open[name] = False
            self.changed.notify_all()

    def send(self, text):
        try:
            self.process.stdin.write(text.encode("utf-8"))
            self.process.stdin.flush()
        except OSError as e:
            return f"its standard input is closed ({e})"
        return None

    def signal(self, name):
        if os.name != "nt":
            import signal as signals
            try:
                os.kill(self.process.pid, getattr(signals, "SIG" + name))
            except OSError as e:
                return str(e)
            return None
        return send_console_event(self.process.pid, WINDOWS_EVENTS[name])

    def wait(self, pattern, patience, deadline):
        """The first line of its output not taken yet that the pattern
        matches (standard output's before standard error's), taken, and the
        match; or why there is none: it ended, or wrote none in time."""
        until = min(deadline, time.monotonic() + patience)
        with self.changed:
            while True:
                for name in ("stdout", "stderr"):
                    for line in self.lines[name]:
                        if not line[1]:
                            text = line[0].rstrip("\r\n")
                            match = pattern.search(text)
                            if match:
                                line[1] = True
                                return text, match
                if not any(self.open.values()):
                    return "it ended without such a line, having written:\n" + self.left(), None
                left = until - time.monotonic()
                if left <= 0:
                    return f"no such line within {patience:g}s; it has written:\n" + self.left(), None
                self.changed.wait(left)

    def left(self, name=None):
        """What it wrote that no 'wait' took: of one stream, or of both."""
        if name is None:
            return self.left("stdout") + self.left("stderr")
        return "".join(text for text, taken in self.lines[name] if not taken)

    def end(self, deadline, close=True):
        """Its standard input closed (unless not to be: 'ended') and its end
        waited for: what it wrote that no 'wait' took, and its exit status
        (None if it did not end)."""
        if close:
            try:
                self.process.stdin.close()
            except OSError:
                pass
        try:
            status = self.process.wait(timeout=max(deadline - time.monotonic(), 1))
        except subprocess.TimeoutExpired:
            self.kill()
            return self.left("stdout"), self.left("stderr"), None
        for reader in self.readers:
            reader.join(max(deadline - time.monotonic(), 1))
        self.process.leave()
        with self.changed:
            return self.left("stdout"), self.left("stderr"), status

    def kill(self):
        """Ends it, if it still runs, and what it started."""
        self.process.end()
        for reader in self.readers:
            reader.join(process_tree.ENDING)
        reading = [reader.is_alive() for reader in self.readers]
        for stream, held in zip((self.process.stdin, self.process.stdout, self.process.stderr), (False, *reading)):
            if held:
                continue  # by one that left the tree: closing it would wait for the reader
            try:
                stream.close()
            except OSError:
                pass


def grepped(case, argument, text):
    """`grep <regex>`: the lines of `text` the regular expression matches;
    `grep -o <regex>`: each distinct text it matches, a line each, in the
    order first found (the expression's words joined by single spaces).
    Of LLVM IR, with its metadata numbered as `renumbered` says."""
    argument = argument.strip()
    only = argument == "-o" or argument.startswith("-o ")
    expression = " ".join(argument.split()[1:]) if only else argument
    try:
        pattern = re.compile(expression)
    except re.error as e:
        raise BadTest(f"{case.name}: 'grep {argument}': {e}")
    if only:
        found = {}
        for match in pattern.finditer(text):
            found.setdefault(match.group(0), None)
        shown = "".join(line + "\n" for line in found)
    else:
        shown = "".join(line + "\n" for line in text.split("\n") if line and pattern.search(line))
    return renumbered(shown) if METADATA.search(text) else shown


# A line of LLVM IR that defines a numbered metadata node.
METADATA = re.compile(r"^!\d+ = ", re.MULTILINE)


def renumbered(shown):
    """The lines a view shows of LLVM IR with the numbers of their metadata
    (`!99`) counted from 0 in the order they first show one: two nodes stay
    two and a node named twice one, and what else the module has, a new
    global of the library say, moves none."""
    numbers = {}
    return re.sub(r"(?<![\w$!])!\d+\b", lambda m: f"!{numbers.setdefault(m.group(0), len(numbers))}", shown)


def counted(case, argument, text):
    """`grep -c <regex>`: how many lines of the text the regular expression matches."""
    expression = argument.strip()[2:].strip()
    try:
        pattern = re.compile(expression)
    except re.error as e:
        raise BadTest(f"{case.name}: 'grep {argument}': {e}")
    count = sum(1 for line in text.split("\n") if line and pattern.search(line))
    return f"{count}\n"


def files_shown(case, name, arguments, place):
    """`file <path>...`: each file as the command left it, its text as a
    command's output is written (`{case}`, `{root}`, `\n`), headed
    `=== <path>` when there are several; `files <dir> [<glob>...]`: the
    files under the directory, a line each by its path from there, with `/`,
    in ordinal order (those a glob matches, when given). The paths are the
    command's directory's ('{root}/...' the repository's); one that is not
    there is said to be absent."""
    if place is None:
        raise BadTest(f"{case.name}: 'view: {name} <path>' needs a command run in a directory")
    resolve, directory = place
    if name == "files":
        if not arguments:
            raise BadTest(f"{case.name}: 'files' needs a directory: 'files .', 'files target/generated'")
        top = resolve(arguments[0])
        if not os.path.isdir(top):
            return f"{arguments[0]}: no such directory\n"
        found = []
        for parent, directories, names in os.walk(top):
            directories.sort()
            for each in names:
                relative = os.path.relpath(os.path.join(parent, each), top).replace("\\", "/")
                if len(arguments) == 1 or any(fnmatch.fnmatchcase(relative, g) for g in arguments[1:]):
                    found.append(relative)
        return "".join(path + "\n" for path in sorted(found))
    if not arguments:
        raise BadTest(f"{case.name}: 'file' needs a path: 'file package.sb'")
    pieces = []
    for given in arguments:
        full = resolve(given)
        if os.path.isdir(full):
            text = f"{given}: a directory, not a file\n"
        elif not os.path.exists(full):
            text = f"{given}: no such file\n"
        else:
            with open(full, "rb") as f:
                text = cleaned(f.read().decode("utf-8", errors="replace"), directory)
        pieces.append((f"=== {given}\n" if len(arguments) > 1 else "") + (terminated(text) if len(arguments) > 1 else text))
    return "".join(pieces)


def shown(case, view, out, err, status, place=None):
    """The output compared: standard output through the view, then standard
    error and the exit status where they are not empty or 0. `grep`'s view
    takes the lines of both that match (`grep -c`, their count); `grep -o`'s,
    the matches in standard output alone. `file <path>...` and `files <dir>`
    show files of `place`: a function that gives a path's full path, and the
    case's directory, which is written `{case}`."""
    name, _, argument = view.strip().partition(" ")
    if name == "grep" and (argument.strip() == "-c" or argument.strip().startswith("-c ")):
        actual = counted(case, argument, out + err)
        err = ""
    elif name == "grep" and not (argument.strip() == "-o" or argument.strip().startswith("-o ")):
        actual = grepped(case, argument, out + err)
        err = ""
    elif name == "grep":
        actual = grepped(case, argument, out)
    elif name in ("file", "files") and (argument.strip() or name == "files"):
        actual = files_shown(case, name, shlex.split(argument), place)
    elif name in VIEWS:
        actual = VIEWS[name](out, argument.split())
    else:
        raise BadTest(f"{case.name}: unknown view '{name}'")
    if err:
        actual = terminated(actual) + "//--- stderr\n" + err
    if status != 0:
        return terminated(actual) + f"//--- exit {status}\n"
    return terminated(actual)


SYSTEMS = ("linux", "macos", "windows")
ARCHITECTURES = ("x64", "arm64")
# The needs that are written '<kind>:<value>'; 'lldb' is one alone too.
NEEDS = ("os", "arch", "env", "target", "links", "llvm", "lldb")


def bad_need(need):
    """What is wrong with a `requires:` that no machine meets, whatever it
    has, or None. A word with no ':' that is none of `missing`'s own is a
    program's name, which may be any."""
    kind, colon, value = need.partition(":")
    if not colon:
        return f"'{kind}:' needs a value" if kind in NEEDS and kind != "lldb" else None
    if kind not in NEEDS:
        return f"no such kind of need: it is one of {', '.join(f'{name}:' for name in NEEDS)}"
    known = {"os": SYSTEMS, "arch": ARCHITECTURES, "lldb": ("python",)}.get(kind)
    if known and any(each not in known for each in value.split("|")):
        return f"'{kind}:' takes {', '.join(known)}"
    return None if value else f"'{kind}:' needs a value"


def missing(requirements, sable):
    """The first of a case's `requires:` this machine lacks, or None: a
    program on PATH (`gdb`), `os:<linux|macos|windows>`, `arch:<x64|arm64>`,
    `env:<NAME>` (a variable set, as CI sets one for what it installs), or
    `target:<triple>` (that compiler writes objects for the triple: Apple's
    has no WebAssembly, LLVM's own has every target), or `links:<triple>`
    (it links a program for it too: the triple's C library and, for Windows,
    compiler-rt's builtins are there), or `libfuzzer` (that
    compiler links `-fsanitize=fuzzer`, as `sable fuzz` asks: Apple's has no
    libFuzzer, and Ubuntu's clang has it with libclang-rt-<n>-dev), or
    `sanitizers` (what it links with `-fsanitize=address,undefined` runs, as
    `sable fuzz --replay` needs), or `llvm:<symbol>` (the sable-llvm the
    compiler loads exports the symbol: a function of tools/llvm/shim.cpp a
    release of the library may not have yet, #1233), or `ipv6` (this
    machine has IPv6's loopback address, ::1), or `pseudoterminal` (it has
    those: Windows from 10 1809 on), or `unprivileged` (the user is not root,
    who may write a read-only file), or `unelevated` (nor an administrator
    on Windows, who lists a folder it is denied). Two
    programs must also work, not only be there: `lldb` start (`lldb:python`
    run its Python too, which the plugin is written in), and `clang++` (CXX
    or clang++, as bindgen --cpp runs it) read the C++ library's <string>.
    A Windows runner has had both on PATH and neither working: an lldb
    built for a Python it does not find, and an MSVC library newer than its
    clang accepts (STL1000). The need is named with why it is lacking."""
    import platform
    systems = {"linux": "linux", "darwin": "macos", "win32": "windows"}
    machine = platform.machine().lower()
    arch = "arm64" if machine in ("arm64", "aarch64") else "x64" if machine in ("x86_64", "amd64") else machine
    for need in requirements:
        kind, _, value = need.partition(":")
        if kind == "os" and value:
            ok = systems.get(sys.platform, sys.platform) in value.split("|")
        elif kind == "arch" and value:
            ok = arch in value.split("|")
        elif kind == "env" and value:
            ok = bool(os.environ.get(value))
        elif kind == "target" and value:
            problem = target_problem(value)
            if problem:
                return f"{need} ({problem})"
            continue
        elif kind == "links" and value:
            problem = target_problem(value, links=True)
            if problem:
                return f"{need} ({problem})"
            continue
        elif kind == "lldb":
            problem = lldb_problem(value == "python")
            if problem:
                return f"{need} ({problem})"
            continue
        elif kind == "llvm" and value:
            problem = llvm_problem(value, sable)
            if problem:
                return f"{need} ({problem})"
            continue
        elif need in ("libfuzzer", "sanitizers"):
            problem = libfuzzer_problem() if need == "libfuzzer" else sanitizers_problem()
            if problem:
                return f"{need} ({problem})"
            continue
        elif need == "ipv6":
            ok = has_ipv6()
        elif need == "pseudoterminal":
            ok = has_pseudoterminal()
        elif need == "unprivileged":
            ok = os.name == "nt" or os.geteuid() != 0
        elif need == "unelevated":
            if os.name == "nt":
                import ctypes
                ok = not ctypes.windll.shell32.IsUserAnAdmin()
            else:
                ok = os.geteuid() != 0
        elif need == "clang++":
            problem = cxx_problem()
            if problem:
                return f"{need} ({problem})"
            continue
        else:
            ok = shutil.which(need) is not None
        if not ok:
            return need
    return None


@functools.cache
def has_ipv6():
    """Whether a socket can listen at ::1, as in some containers none can."""
    import socket
    try:
        with socket.socket(socket.AF_INET6, socket.SOCK_STREAM) as s:
            s.bind(("::1", 0))
        return True
    except OSError:
        return False


@functools.cache
def has_pseudoterminal():
    """Whether this machine makes a pseudoterminal (Runtime.ptyOpen)."""
    if os.name == "nt":
        return sys.getwindowsversion().build >= 17763
    try:
        import pty
        for descriptor in pty.openpty():
            os.close(descriptor)
        return True
    except (ImportError, OSError):
        return False


@functools.cache
def lldb_problem(python):
    """Why lldb cannot be used here, or None: it is not on PATH, does not
    start, or (with `python`) does not run a line of Python."""
    lldb = shutil.which("lldb")
    if lldb is None:
        return "not on PATH"
    arguments = ["--batch", "-o", "script print('python' + ' here')"] if python else ["--version"]
    try:
        done = subprocess.run([lldb, *arguments], capture_output=True, text=True, errors="replace", timeout=120, encoding="utf-8")
    except (OSError, subprocess.TimeoutExpired) as e:
        return f"it does not run: {e}"
    if done.returncode != 0:
        return f"it exits with {done.returncode}"
    if python and "python here" not in done.stdout:
        return "it runs no Python"
    return None


@functools.cache
def cxx_problem():
    """Why the C++ compiler bindgen --cpp runs (CXX or clang++) cannot read
    the C++ library here, or None: its first error."""
    compiler = os.environ.get("CXX") or "clang++"
    with tempfile.TemporaryDirectory(prefix="sable-cpp-probe-") as directory:
        source = os.path.join(directory, "probe.cpp")
        with open(source, "w", encoding="utf-8", newline="\n") as f:
            f.write("#include <string>\n#include <vector>\n")
        try:
            done = subprocess.run([compiler, "-std=c++17", "-fsyntax-only", source], capture_output=True, text=True, errors="replace", timeout=120, encoding="utf-8")
        except (OSError, subprocess.TimeoutExpired) as e:
            return f"'{compiler}' does not run: {e}"
    if done.returncode == 0:
        return None
    error = next((line.strip() for line in done.stderr.splitlines() if "error" in line), "it fails")
    return f"'{compiler}' cannot read the C++ library: {error}"


@functools.cache
def libfuzzer_problem():
    """Why the C compiler (CC or clang) cannot link a libFuzzer target here,
    or None: its first error. With ASan, as `sable fuzz` links it: on
    Windows libFuzzer does not link without it."""
    compiler = os.environ.get("CC") or "clang"
    with tempfile.TemporaryDirectory(prefix="sable-libfuzzer-probe-") as directory:
        source = os.path.join(directory, "probe.c")
        with open(source, "w", encoding="utf-8", newline="\n") as f:
            f.write("#include <stddef.h>\n#include <stdint.h>\nint LLVMFuzzerTestOneInput(const uint8_t *d, size_t n) { return 0; }\n")
        try:
            done = subprocess.run([compiler, "-fsanitize=fuzzer,address", source, "-o", os.path.join(directory, "probe.exe")], capture_output=True, text=True, errors="replace", timeout=120, encoding="utf-8")
        except (OSError, subprocess.TimeoutExpired) as e:
            return f"'{compiler}' does not run: {e}"
    if done.returncode == 0:
        return None
    error = next((line.strip() for line in done.stderr.splitlines() if "error" in line), "it fails")
    return f"'{compiler}' cannot link libFuzzer: {error}"


@functools.cache
def sanitizers_problem():
    """Why a program the C compiler (CC or clang) links with ASan and UBSan
    does not run here, or None. On Windows ASan's runtime is a DLL of
    clang's, which `sable fuzz` puts beside what it builds: so here too."""
    compiler = os.environ.get("CC") or "clang"
    with tempfile.TemporaryDirectory(prefix="sable-sanitizers-probe-") as directory:
        source, probe = os.path.join(directory, "probe.c"), os.path.join(directory, "probe.exe")
        with open(source, "w", encoding="utf-8", newline="\n") as f:
            f.write("int main(void) { return 0; }\n")
        try:
            done = subprocess.run([compiler, "-fsanitize=address,undefined", source, "-o", probe], capture_output=True, text=True, errors="replace", timeout=120, encoding="utf-8")
            if done.returncode == 0 and sys.platform == "win32":
                import platform
                machine = "aarch64" if platform.machine().lower() in ("arm64", "aarch64") else "x86_64"
                name = f"clang_rt.asan_dynamic-{machine}.dll"
                found = subprocess.run([compiler, f"--print-file-name={name}"], capture_output=True, text=True, errors="replace", timeout=120, encoding="utf-8").stdout.strip()
                if not os.path.isfile(found):
                    return f"'{compiler}' has no {name}, ASan's runtime"
                shutil.copy(found, directory)
            if done.returncode == 0:
                done = subprocess.run([probe], capture_output=True, text=True, errors="replace", timeout=120, encoding="utf-8")
        except (OSError, subprocess.TimeoutExpired) as e:
            return f"'{compiler}' or what it made does not run: {e}"
    if done.returncode == 0:
        return None
    error = next((line.strip() for line in done.stderr.splitlines() if "error" in line), f"exit code {done.returncode}")
    return f"a program of '{compiler}' with ASan does not run: {error}"


@functools.cache
def llvm_problem(symbol, sable):
    """Why the sable-llvm the compiler under test, `sable`, loads does not
    export the symbol, or None: the library is looked for where that compiler
    looks (compiler/src/CodeGen/LlvmLibrary.sb): $SABLE_LLVM_LIBRARY, beside
    the compiler, then $SABLE_HOME/llvm/<the pinned version>/, and its bytes are
    searched for the symbol's name, which its export table holds."""
    names = {"win32": "sable-llvm.dll", "darwin": "sable-llvm.dylib"}
    name = names.get(sys.platform, "sable-llvm.so")
    candidates = []
    if os.environ.get("SABLE_LLVM_LIBRARY"):
        candidates.append(os.environ["SABLE_LLVM_LIBRARY"])
    candidates.append(os.path.join(os.path.dirname(os.path.realpath(shutil.which(sable) or sable)), name))
    version = None
    pin = os.path.join(os.path.dirname(os.path.abspath(__file__)), "llvm", "release.txt")
    if os.path.isfile(pin):
        with open(pin, encoding="utf-8") as f:
            for line in f:
                if line.startswith("version "):
                    version = line.split()[1]
    home = os.environ.get("SABLE_HOME") or os.path.join(os.path.expanduser("~"), ".sable")
    if version:
        candidates.append(os.path.join(home, "llvm", version, name))
    for path in candidates:
        if os.path.isfile(path):
            with open(path, "rb") as f:
                found = symbol.encode() in f.read()
            return None if found else f"{os.path.basename(path)} has no {symbol}"
    return f"no {name} found"


def target_problem(triple, links=False):
    """Why the C compiler (CC or clang) cannot write an object for a triple
    here, or with `links` a program, or None: which targets it has is how it
    was built, and Apple's has no WebAssembly ("No available targets are
    compatible"). The program divides 128 bits, which calls compiler-rt."""
    compiler = os.environ.get("CC") or "clang"
    with tempfile.TemporaryDirectory(prefix="sable-target-probe-") as directory:
        source = os.path.join(directory, "probe.c")
        with open(source, "w", encoding="utf-8", newline="\n") as f:
            f.write("unsigned __int128 a, b = 1;\nint main(void) { return (int)(a / b); }\n" if links else "int probe(void) { return 0; }\n")
        how = ["-c"] if not links else ["-fuse-ld=lld", "--rtlib=compiler-rt"] if "windows" in triple else ["-fuse-ld=lld"]
        try:
            done = subprocess.run([compiler, f"--target={triple}", *how, source, "-o", os.path.join(directory, "probe.o")], capture_output=True, text=True, errors="replace", timeout=120, encoding="utf-8")
        except (OSError, subprocess.TimeoutExpired) as e:
            return f"'{compiler}' does not run: {e}"
    if done.returncode == 0:
        return None
    error = next((line.strip() for line in done.stderr.splitlines() if "error" in line), "it fails")
    return f"'{compiler}' cannot build for it: {error}"


LISTENING = re.compile(r"(\bSable\.Web: listening address=\S*:)\d+\b")
SEPARATED = re.compile(r"(\{case\}|\{root\})((?:[\\/][^\s\\/:'\"`]+)*\\[^\s\\:'\"`]+(?:[\\/][^\s\\/:'\"`]+)*)")


def split_sections(out, paths):
    """A dump of several files, at its '=== <file>' lines, in the order of the paths."""
    found, current, wanted = {}, None, set(paths)
    for line in out.splitlines(keepends=True):
        if line.startswith("=== ") and line[4:].rstrip("\r\n") in wanted:
            current = found.setdefault(line[4:].rstrip("\r\n"), [])
        elif current is not None:
            current.append(line)
    return ["".join(found.get(path, [])) for path in paths]


class Context:
    """What a check needs to run the command again."""

    def __init__(self, sable, arguments, cwd, env, stdin):
        self.sable, self.arguments, self.cwd, self.env, self.stdin = sable, arguments, cwd, env, stdin
        # With 'view: file': each file after the command, after a second
        # run, and its trees before and after ('dump tree'), by path.
        self.after, self.again, self.trees, self.path = None, None, None, None
        # The case's directory, written '{case}' in a file shown ('view: file <path>').
        self.directory = None

    def place(self):
        """Where 'view: file <path>' and 'files <dir>' find their paths: the
        command's directory, and the case's to write '{case}'."""
        def resolve(given):
            given = given.replace("{case}", self.directory or self.cwd).replace("{root}", ROOT)
            return os.path.normpath(given) if os.path.isabs(given) else os.path.join(self.cwd, *given.split("/"))
        return resolve, self.directory or self.cwd


def evaluate(case, out, err, status, main, main_text, context):
    d = case.directives
    failures, hidden = [], []
    context.path = main
    for check in d.get("check", []):
        problem = CHECKS.get(check)
        if problem is None:
            raise BadTest(f"{case.name}: unknown check '{check}'")
        complaint = problem(out, err, status, main_text, context)
        if complaint:
            failures.append(f"check {check}: {complaint}")

    view = d.get("view", "stdout").split()
    if not view:
        raise BadTest(f"{case.name}: an empty view")
    if view[0] == "claims":
        claims = collect_claims(case, main, main_text) or []
        failures.extend(filter(None, (compare_claims(claims, out + err, main, main_text), claims_ended(out + err, status))))
        actual = None
    elif view[0] == "none":
        actual = None
    else:
        kept = stderr_kept(case, err)
        if kept != err:
            note_hidden(hidden, "the run", status, err)
        actual = shown(case, d.get("view", "stdout"), out, kept, status, context.place())
    # What the command said, whole: with 'view: none', what 'agree:' compares.
    return Result(case, failure="\n".join(failures) or None, actual=actual, stdout=out + err + f"//--- exit {status}\n", hidden=hidden)


def terminated(text):
    return text if not text or text.endswith("\n") else text + "\n//--- no newline at end\n"


def read_text(path):
    with open(path, encoding="utf-8", newline="") as f:
        return f.read()


class Result:
    def __init__(self, case, failure=None, actual=None, skipped=None, stdout=None, hidden=None):
        self.case, self.failure, self.actual, self.skipped, self.stdout = case, failure, actual, skipped, stdout
        # What commands that failed said and the case leaves out: [(the step, its exit status, the text)].
        self.hidden = hidden or []


# ---------------------------------------------------------------------------
# The dump's text, read back (sable dump tree/tokens; Sable.Syntax's SyntaxDump)

def unquote(text, i):
    """The string quoted at text[i] ('"'); returns (value, index after it)."""
    assert text[i] == '"', text[i:]
    out = []
    i += 1
    while text[i] != '"':
        c = text[i]
        if c == "\\":
            n = text[i + 1]
            if n == "u":
                end = text.index("}", i)
                out.append(chr(int(text[i + 3:end], 16)))
                i = end + 1
                continue
            out.append({"n": "\n", "r": "\r", "t": "\t"}.get(n, n))
            i += 2
            continue
        out.append(c)
        i += 1
    return "".join(out), i + 1


SPAN = re.compile(r"(\w+) (\d+)\.\.(\d+)")


def trivia_list(text, key):
    """The trivia after 'key=[' in a token's line: [(kind, start, end, text)]."""
    found = []
    i = 0
    while True:
        # Outside quotes only: a trivia's text may hold the word.
        i = find_outside_quotes(text, key + "=[", i)
        if i < 0:
            return found
        i += len(key) + 2
        while text[i] != "]":
            match = SPAN.match(text, i)
            value, i = unquote(text, match.end() + 1)
            found.append((match.group(1), int(match.group(2)), int(match.group(3)), value))
            if text.startswith(", ", i):
                i += 2
        return found


def find_outside_quotes(text, needle, start):
    i, quoted = start, False
    while i < len(text):
        c = text[i]
        if quoted:
            if c == "\\":
                i += 2
                continue
            if c == '"':
                quoted = False
        elif c == '"':
            quoted = True
        elif text.startswith(needle, i):
            return i
        i += 1
    return -1


class Item:
    """A line of the tree's dump: a node, a token or an empty slot ('-')."""

    def __init__(self, depth, line):
        self.depth, self.children = depth, []
        self.kind, self.token, self.missing, self.text = None, False, False, ""
        self.start = self.end = self.full_start = self.full_end = 0
        self.leading, self.trailing = [], []
        if line == "-":
            return
        match = SPAN.match(line)
        if not match:
            raise ValueError(f"not a line of a tree's dump: {line!r}")
        self.kind = match.group(1)
        self.start, self.end = int(match.group(2)), int(match.group(3))
        rest = line[match.end():]
        if rest.startswith(' "'):
            self.token = True
            self.text, after = unquote(rest, 1)
            tail = rest[after:]
            self.missing = find_outside_quotes(tail, " missing", 0) == 0
            self.leading = trivia_list(tail, "leading")
            self.trailing = trivia_list(tail, "trailing")
        self.full_start = self.leading[0][1] if self.leading else self.start
        self.full_end = self.trailing[-1][2] if self.trailing else self.end


def read_dump(out):
    """A tree's dump as its root, its items in order, and its diagnostic lines."""
    root, stack, items, diagnostics = None, [], [], []
    for line in out.split("\n"):
        if not line:
            continue
        if diagnostics or re.match(r"^(error|warning|info|hidden) ", line):
            diagnostics.append(line)
            continue
        if line.startswith("=== "):
            raise ValueError("a dump of several files")
        depth = (len(line) - len(line.lstrip(" "))) // 2
        item = Item(depth, line.strip())
        items.append(item)
        while stack and stack[-1].depth >= depth:
            stack.pop()
        if stack:
            stack[-1].children.append(item)
        else:
            root = item
        stack.append(item)
    return root, items, diagnostics


NOISE = {"OpenParenToken", "CloseParenToken", "OpenBracketToken", "CloseBracketToken",
         "OpenBraceToken", "CloseBraceToken", "CommaToken", "ColonToken", "EndOfFile"}


def kind_name(kind):
    return kind[:-len("Expression")] if kind.endswith("Expression") and kind != "Expression" else kind


# The walks below keep their own stacks: a tree thousands of levels deep (the
# parser's nesting limit) is deeper than Python's recursion.

def flattened(item):
    """An item's children, a list's children taken in its place."""
    found, stack = [], list(reversed(item.children))
    while stack:
        child = stack.pop()
        if child.kind == "List":
            stack.extend(reversed(child.children))
        elif child.kind is not None:
            found.append(child)
    return found


def shape(item):
    if item.token:
        return "<missing>" if item.missing else item.text
    # Each node is opened, then its parts follow, then it is closed.
    parts, stack = [], [("open", item)]
    while stack:
        what, node = stack.pop()
        if what == "close":
            parts.append(")")
        elif node.token:
            parts.append(" " + ("<missing>" if node.missing else node.text))
        else:
            parts.append(("(" if node is item else " (") + kind_name(node.kind))
            stack.append(("close", node))
            for child in reversed(flattened(node)):
                if not (child.token and child.kind in NOISE):
                    stack.append(("open", child))
    return "".join(parts)


def outermost(item, kind):
    found, stack = [], [item]
    while stack:
        node = stack.pop()
        if node.kind == kind:
            found.append(node)
        else:
            stack.extend(reversed(node.children))
    return found


# ---------------------------------------------------------------------------
# Views: what of the output is compared

def view_stdout(out, _):
    return out


def view_shape(out, arguments):
    """The tree's dump as S-expressions, then its diagnostics.

    With no argument, the whole tree on one line; with a kind, each outermost
    node of that kind, a line each; with 'Kind/*', the nodes inside each
    outermost node of that kind (a list's elements in its place), a line each.
    """
    root, _, diagnostics = read_dump(out)
    lines = []
    if root is not None:
        if not arguments:
            lines.append(shape(root))
        else:
            kind, _, children = arguments[0].partition("/")
            for node in outermost(root, kind):
                if children == "*":
                    lines.extend(shape(c) for c in flattened(node) if not c.token)
                else:
                    lines.append(shape(node))
    return "".join(line + "\n" for line in lines + diagnostics)


DIAGNOSTIC = re.compile(r"^(error|warning|info|hidden) ")


def view_diagnostics(out, _):
    """Only the dump's diagnostics (and their related places), which follow what it dumped."""
    if out.startswith(("body ", "initializer ", "#")) or "\nbody " in out or "\ninitializer " in out:
        # 'dump bound' or 'dump symbols': a line a node or a symbol, none of them a diagnostic's.
        lines = out.split("\n")
        start = next((i for i, line in enumerate(lines) if DIAGNOSTIC.match(line)), len(lines))
        return "".join(line + "\n" for line in lines[start:] if line)
    _, _, diagnostics = read_dump(out)
    return "".join(line + "\n" for line in diagnostics)


def view_last(out, kinds):
    """For 'dump bound': the line of the first child of the last node of a kind, without its indentation.

    The kinds are tried in order, and the first whose last node has a child
    gives the line: `last LocalDeclaration ExpressionStatement` is the last
    local's initializer, or else the last expression statement's expression,
    with its type and what it settled.
    """
    lines = [line for line in out.split("\n") if line.startswith("  ")]
    for kind in kinds:
        for i in range(len(lines) - 1, -1, -1):
            line = lines[i]
            depth = len(line) - len(line.lstrip(" "))
            if line.lstrip(" ").split(" ", 1)[0] != kind:
                continue
            following = lines[i + 1] if i + 1 < len(lines) else ""
            if len(following) - len(following.lstrip(" ")) == depth + 2:
                return following.strip() + "\n"
            break
    return ""


def view_lsp(out, _):
    """What an editor's session ('stdin: lsp') was answered: written a line each already."""
    return out


SIL_ITEM = re.compile(r"^(sil\w*) [@$\"]?([^\s\"]+)")


def view_sil(out, arguments):
    """Of a SIL dump (`dump sil`), the items whose names a glob matches.

    An item is a declaration at the start of a line, `sil @<name>` (a
    function, to its closing brace), `sil_global @<name>`, `sil_class <name>`,
    `sil_witness_table $<type>` and the rest, named by the word after its
    keyword; a glob of the form `<keyword>:<glob>` matches that kind of item
    only (`sil:M.*`, the module's functions). `--each-pass`'s `// after
    <pass>` lines are kept, so each pass's items follow the pass's name;
    `after=<pass>` keeps that pass's section alone (`after=lowering`, the SIL
    as lowered), and may be given more than once.
    """
    passes = [a[6:] for a in arguments if a.startswith("after=")]
    arguments = [a for a in arguments if not a.startswith("after=")]
    if not arguments:
        raise BadTest("view sil needs a glob of the items to keep: 'view: sil M.*'")
    globs = [a.partition(":")[::2] if ":" in a else ("", a) for a in arguments]
    lines, keeping, section = [], False, True
    for line in out.splitlines(keepends=True):
        if line.startswith("// after "):
            section = not passes or line[9:].strip() in passes
            if section:
                lines.append(line)
            keeping = False
            continue
        if not section:
            continue
        match = SIL_ITEM.match(line)
        if match:
            keyword, name = match.group(1), match.group(2)
            keeping = any((not k or k == keyword) and fnmatch.fnmatchcase(name, g) for k, g in globs)
        elif not line.strip():
            if keeping and lines and lines[-1].rstrip("\n") == "}":
                lines.append(line)
            keeping = False
            continue
        if keeping:
            lines.append(line)
    return "".join(lines)


VIEWS = {"file": view_stdout, "stdout": view_stdout, "shape": view_shape, "diagnostics": view_diagnostics, "last": view_last,
         "lsp": view_lsp, "sil": view_sil}


# ---------------------------------------------------------------------------
# An editor's session with a language server ('stdin: lsp'): the runner is the
# client, and sends each line of the session in turn, waiting for what it
# says to wait for, so that what it is answered does not depend on timing.

LSP_PATIENCE = 60  # seconds a request's answer, a 'wait' or a 'log' is waited for
LSP_TRIES = 300    # times an 'until' request is asked, a tenth of a second apart


class Masks:
    """The case's directory, the repository and the temporary directory, as
    paths and as file URIs, and what each is written as in the output."""

    def __init__(self, directory):
        import pathlib
        self.pairs = []
        for path, name in ((directory, "case"), (ROOT, "root"), (tempfile.gettempdir(), "temp")):
            # The resolved path first, as cleaned() does.
            for each in dict.fromkeys([os.path.realpath(path), path]):
                uri = pathlib.Path(each).as_uri()
                self.pairs += [(uri, "{" + name + "-uri}"), (each, "{" + name + "}"), (each.replace("\\", "/"), "{" + name + "}")]
        self.uris = {"{case-uri}": pathlib.Path(directory).as_uri(), "{root-uri}": pathlib.Path(ROOT).as_uri()}

    def substitute(self, text):
        for name, uri in self.uris.items():
            text = text.replace(name, uri)
        return text

    def mask(self, value):
        """A message as the output shows it: in every string (keys too), each
        directory written as its name; then, on Windows, '\\' as '/' in a string
        that named one, so that a path reads the same on every platform."""
        if isinstance(value, dict):
            return {self.mask(k): self.mask(v) for k, v in value.items()}
        if isinstance(value, list):
            return [self.mask(v) for v in value]
        if not isinstance(value, str):
            return value
        masked = value
        for found, name in self.pairs:
            masked = masked.replace(found, name)
        if masked != value and os.name == "nt":
            masked = masked.replace("\\", "/")
        return masked


def lsp_matches(pattern, value):
    """Whether a message has what a pattern says: an object, its keys (null
    for a key absent or null); an array of patterns, an element matching each
    ('[]': an empty array); anything else, itself."""
    if isinstance(pattern, dict):
        return isinstance(value, dict) and all(
            value.get(k) is None if p is None else lsp_matches(p, value.get(k)) for k, p in pattern.items())
    if isinstance(pattern, list):
        if not isinstance(value, list):
            return False
        return value == [] if pattern == [] else all(any(lsp_matches(p, v) for v in value) for p in pattern)
    return type(pattern) is type(value) and pattern == value


SELECTOR = re.compile(r'"([^"]*)"|([^.\[\]()"\s]+)|\[([^\]]*)\]|\(([^)]*)\)|(\.)')


def lsp_select(value, selector):
    """The part of a message a selector names: 'a.b' a key's value, '[]' each
    element's, '[n]' the n-th, '[key=v1,v2]' the elements whose key is one of
    the values, '(a,b)' an object of those keys alone; a key may be quoted."""
    steps = []
    for quoted, name, index, keys, dot in SELECTOR.findall(selector):
        if quoted or name:
            steps.append(("key", quoted or name))
        elif keys:
            steps.append(("keys", [k.strip() for k in keys.split(",")]))
        elif not dot:
            steps.append(("index", index))

    def apply(value, steps):
        if not steps:
            return value
        (kind, argument), rest = steps[0], steps[1:]
        if kind == "key":
            return apply(value.get(argument) if isinstance(value, dict) else None, rest)
        if kind == "keys":
            return apply({k: value[k] for k in argument if k in value} if isinstance(value, dict) else None, rest)
        if not isinstance(value, list):
            return None
        if argument == "":
            return [apply(v, rest) for v in value]
        if argument.lstrip("-").isdigit():
            n = int(argument)
            return apply(value[n] if -len(value) <= n < len(value) else None, rest)
        key, _, wanted = argument.partition("=")
        wanted = {w.strip() for w in wanted.split(",")}
        text = lambda v: v if isinstance(v, str) else json.dumps(v)
        return apply([v for v in value if isinstance(v, dict) and text(v.get(key.strip())) in wanted], rest)

    return apply(value, steps)


def lsp_edited(text, edits, name):
    """The text of the file named with an array of edits made, each a place in
    the text as it was: those of one place in the array's order, of which only
    the last may replace anything, as the protocol says. Edits that overlap
    are a problem of the case."""
    lines = text.split("\n")

    def offset(position):
        before = sum(len(line) + 1 for line in lines[:position["line"]])
        line = lines[position["line"]] if position["line"] < len(lines) else ""
        return before + len(line.encode("utf-16-le")[:position["character"] * 2].decode("utf-16-le"))

    made, done = [], 0
    for start, end, new in sorted(((offset(e["range"]["start"]), offset(e["range"]["end"]), e["newText"]) for e in edits), key=lambda e: e[0]):
        if start < done or end < start:
            raise BadTest(f"session: the server's edits of {name} overlap, at character {start}, where it writes {json.dumps(new, ensure_ascii=False)}")
        made += [text[done:start], new]
        done = end
    return "".join(made) + text[done:]


class LspSession:
    """A language server, and the client the runner plays."""

    def __init__(self, command, cwd, env, masks):
        import threading
        self.cwd, self.masks = cwd, masks
        self.sable, self.env = command[0], env
        # A copy of the case's directory with the last workspace edit made.
        self.edited = None
        self.process = process_tree.Program(command, cwd=cwd, env=env, stdin=subprocess.PIPE,
                                            stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.received, self.taken, self.log, self.logged = [], set(), [], set()
        # The server's requests the session answers itself, by their methods.
        self.held = set()
        self.changed = threading.Condition()
        self.writing = threading.Lock()
        self.ended = False
        for target in (self.read_messages, self.read_log):
            threading.Thread(target=target, daemon=True).start()

    def read_messages(self):
        stream = self.process.stdout
        try:
            while True:
                length = None
                while True:
                    line = stream.readline()
                    if not line:
                        return
                    if line in (b"\r\n", b"\n"):
                        break
                    name, _, value = line.decode("ascii", "replace").partition(":")
                    if name.strip().lower() == "content-length":
                        length = int(value.strip())
                message = json.loads(stream.read(length or 0).decode("utf-8"))
                if isinstance(message, dict) and "method" in message and "id" in message and message["method"] not in self.held:
                    # A request of the server's (to watch files, to show
                    # progress, to apply an edit) is agreed to, as an editor would.
                    self.write({"jsonrpc": "2.0", "id": message["id"], "result": None})
                with self.changed:
                    self.received.append(message)
                    self.changed.notify_all()
        except (OSError, ValueError):
            pass
        finally:
            with self.changed:
                self.ended = True
                self.changed.notify_all()

    def read_log(self):
        for line in self.process.stderr:
            with self.changed:
                self.log.append(line.decode("utf-8", "replace").rstrip("\r\n"))
                self.changed.notify_all()

    def write(self, message=None, raw=None):
        data = raw if raw is not None else json.dumps(message, ensure_ascii=False).encode("utf-8")
        if raw is None:
            data = b"Content-Length: %d\r\n\r\n" % len(data) + data
        with self.writing:
            try:
                self.process.stdin.write(data)
                self.process.stdin.flush()
            except OSError:
                pass

    def take(self, wanted, patience=LSP_PATIENCE):
        """The first message received and not yet taken that is wanted, once there is one."""
        deadline = time.monotonic() + patience
        with self.changed:
            while True:
                for n, message in enumerate(self.received):
                    if n not in self.taken and wanted(message):
                        self.taken.add(n)
                        return message
                left = deadline - time.monotonic()
                if left <= 0 or self.ended:
                    return None
                self.changed.wait(left)

    def ask(self, message):
        self.write(message)
        return self.take(lambda m: "method" not in m and m.get("id") == message["id"])

    def shown(self, value, selector):
        value = self.masks.mask(value)
        text = json.dumps(value if selector is None else lsp_select(value, selector), ensure_ascii=False, sort_keys=True)
        return text if selector is None else f"{selector} = {text}"

    def path_of(self, uri):
        """Where a file of the case, by its URI, is under the case's directory."""
        from urllib.parse import unquote
        home = unquote(self.masks.uris["{case-uri}"]).lower()
        name = unquote(uri)
        if not name.lower().startswith(home + "/"):
            raise BadTest(f"session: an edit of a file that is not the case's: {uri}")
        return name[len(home) + 1:]

    def apply(self, edit, moves):
        """Makes a workspace edit, and then the moves asked about, in a copy
        of the case's directory, and checks the program there: the lines that
        say what changed and what the check found."""
        import difflib
        if self.edited is None:
            broken = [line for line in self.checked(self.cwd) if line != "after: checked"]
            if broken:
                raise BadTest("session: the program is wrong before anything is changed: " + "; ".join(broken))
            self.edited = self.cwd.rstrip("\\/") + "-edited"
        shutil.rmtree(self.edited, ignore_errors=True)
        shutil.copytree(self.cwd, self.edited, ignore=shutil.ignore_patterns("target"))

        def at(uri):
            return os.path.join(self.edited, *self.path_of(uri).split("/"))

        def read(uri):
            with open(at(uri), encoding="utf-8", newline="") as f:
                return f.read()

        out, texts, order = [], {}, []

        def changed(uri, edits):
            name = self.path_of(uri)
            if name not in texts:
                texts[name] = read(uri)
                order.append(name)
            text = lsp_edited(read(uri), edits, name)
            with open(at(uri), "w", encoding="utf-8", newline="") as f:
                f.write(text)
            if any("annotationId" in each for each in edits):
                out.append(f"{name}: to be confirmed")

        def moved(old, new):
            before, after = self.path_of(old), self.path_of(new)
            os.makedirs(os.path.dirname(at(new)), exist_ok=True)
            os.replace(at(old), at(new))
            out.append(f"{before} moved to {after}")
            # Of a folder, each file in it.
            for name in [n for n in order if n == before or n.startswith(before + "/")]:
                texts[after + name[len(before):]] = texts.pop(name)
                order[order.index(name)] = after + name[len(before):]

        for step in (edit or {}).get("documentChanges", []):
            kind = step.get("kind")
            if kind == "create":
                os.makedirs(os.path.dirname(at(step["uri"])), exist_ok=True)
                with open(at(step["uri"]), "x", encoding="utf-8", newline="\n"):
                    pass
            elif kind == "rename":
                moved(step["oldUri"], step["newUri"])
            elif kind == "delete":
                os.remove(at(step["uri"]))
            else:
                changed(step["textDocument"]["uri"], step["edits"])
        for uri, edits in (edit or {}).get("changes", {}).items():
            changed(uri, edits)
        for move in moves:
            moved(move["oldUri"], move["newUri"])
        for name in sorted(order):
            with open(os.path.join(self.edited, *name.split("/")), encoding="utf-8", newline="") as f:
                after = f.read()
            out.append(f"--- {name}")
            for line in difflib.unified_diff(texts[name].splitlines(), after.splitlines(), lineterm="", n=2):
                if not line.startswith(("---", "+++")):
                    out.append("@@" if line.startswith("@@") else line.rstrip())
            # The diff does not tell line endings.
            if "\r" in texts[name] or "\r" in after:
                feeds = after.count("\n")
                returns = after.count("\r\n")
                out.append(f"lines end with CRLF: {'all' if returns == feeds else f'{returns} of {feeds}'}")
        out.extend(self.checked(self.edited))
        return out

    def command(self, directory, *arguments):
        return process_tree.run([self.sable, *arguments], 300, cwd=directory, env=self.env)

    def checked(self, directory, *options):
        """The errors of the program in a directory, or that it has none."""
        done = self.command(directory, "check", "-q", "--message-format", "json", *options) if any(os.path.exists(os.path.join(directory, f"{name}.sb")) for name in ("package", "workspace")) else \
            self.command(directory, "check", "-q", "--message-format", "json", *options, *sorted(n for n in os.listdir(directory) if n.endswith(".sb")))
        errors = []
        for line in (done.stdout + done.stderr).decode("utf-8", "replace").splitlines():
            try:
                message = json.loads(line)
            except ValueError:
                continue
            if message.get("type") == "diagnostic" and message["severity"] == "error":
                errors.append(f"after: {message.get('file')}:{message.get('line')}: error {message.get('code')}: {message['message']}")
        if done.returncode != 0 and not errors:
            errors.append((done.stdout + done.stderr).decode("utf-8", "replace"))
        return errors or ["after: checked"]

    def run(self, script, timeout):
        """Plays the session; returns the output, the problems found and the exit status."""
        out, problems, exited, alone = [], [], False, False
        decoder = json.JSONDecoder()

        def tail(rest):
            # '<json> [until <pattern>] [| <selector>]'
            rest, until, selector = rest.strip(), None, None
            if rest.startswith("until"):
                until, end = decoder.raw_decode(rest[5:].strip())
                rest = rest[5:].strip()[end:].strip()
            if rest.startswith("|"):
                selector = rest[1:].strip()
            elif rest:
                raise BadTest(f"session: cannot read '{rest}'")
            return until, selector

        def show(value, selector):
            if selector != "-":
                out.append(self.shown(value, selector))

        answers, asked, refactored, ran = {}, {}, 0, None

        def answered(value):
            # '"{{<id>:<selector>}}"': that part of the answer to request <id>.
            if isinstance(value, dict):
                return {k: answered(v) for k, v in value.items()}
            if isinstance(value, list):
                return [answered(v) for v in value]
            reference = re.fullmatch(r"\{\{([^:{}]+):(.*)\}\}", value) if isinstance(value, str) else None
            if reference is None:
                return value
            key = reference.group(1).strip()
            key = int(key) if key.lstrip("-").isdigit() else key
            if key not in answers:
                raise BadTest(f"session: no answer to request {key} yet")
            return lsp_select(answers[key], reference.group(2).strip())

        def path(relative):
            return os.path.join(self.cwd, *relative.split("/"))

        if "{ended-process}" in script:
            # Held until the session is over, so that Windows gives its id to no other.
            gone = subprocess.Popen([self.sable, "--version"], env=self.env, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            gone.wait()
            script = script.replace("{ended-process}", str(gone.pid))
        started = time.monotonic()
        try:
            for line in script.splitlines():
                text = line.strip()
                if not text or text.startswith("//"):
                    continue
                if time.monotonic() - started > timeout:
                    problems.append(f"session: timed out after {timeout:g}s")
                    break
                word, _, rest = text.partition(" ")
                if text.startswith("{"):
                    message, end = decoder.raw_decode(text)
                    until, selector = tail(text[end:])
                    message = answered(message)
                    message.setdefault("jsonrpc", "2.0")
                    if "id" not in message or "method" not in message:
                        self.write(message)
                        exited |= message.get("method") == "exit"
                        continue
                    for attempt in range(LSP_TRIES if until is not None else 1):
                        answer = self.ask(message)
                        if answer is None or until is None or lsp_matches(until, answer):
                            break
                        time.sleep(0.1)
                    if answer is None:
                        problems.append(f"session: no answer to {message['method']} (id {message['id']})")
                        break
                    answers[message["id"]], asked[message["id"]] = answer, message
                    if until is not None and not lsp_matches(until, answer):
                        problems.append(f"session: {message['method']} never answered {json.dumps(until)}")
                    show(answer, selector)
                elif word == "wait":
                    pattern, end = decoder.raw_decode(rest)
                    _, selector = tail(rest[end:])
                    found = self.take(lambda m: lsp_matches(pattern, m))
                    if found is None:
                        problems.append(f"session: nothing matched {json.dumps(self.masks.mask(pattern))}")
                        break
                    show(found, selector)
                elif word == "none":
                    pattern = json.loads(rest)
                    found = self.take(lambda m: lsp_matches(pattern, m), patience=0)
                    if found is not None:
                        problems.append(f"session: unexpected {json.dumps(self.masks.mask(found))}")
                elif word == "log":
                    wanted = json.loads(rest)
                    deadline = time.monotonic() + LSP_PATIENCE
                    with self.changed:
                        while True:
                            n = next((n for n in range(len(self.log)) if n not in self.logged and wanted in self.log[n]), None)
                            if n is not None or time.monotonic() > deadline or self.ended:
                                break
                            self.changed.wait(deadline - time.monotonic())
                    if n is None:
                        problems.append(f"session: the server logged nothing with {json.dumps(wanted)}")
                        break
                    self.logged.add(n)
                    logged = self.masks.mask(self.log[n])
                    out.append("log " + re.sub(r"\b\d+ ms\b", "{n} ms", logged[logged.find(wanted):]))
                elif word == "open":
                    with open(path(rest), encoding="utf-8", newline="") as f:
                        self.write({"jsonrpc": "2.0", "method": "textDocument/didOpen", "params": {"textDocument": {
                            "uri": self.masks.uris["{case-uri}"] + "/" + rest, "languageId": "sable", "version": 1, "text": f.read()}}})
                elif word == "write":
                    name, _, content = rest.partition(" ")
                    os.makedirs(os.path.dirname(path(name)), exist_ok=True)
                    with open(path(name), "w", encoding="utf-8", newline="") as f:
                        f.write(json.loads(content))
                elif word == "delete":
                    shutil.rmtree(path(rest)) if os.path.isdir(path(rest)) else os.remove(path(rest))
                elif word == "copy":
                    source, target = rest.split()
                    shutil.copytree(source, path(target)) if os.path.isdir(source) else shutil.copy(source, path(target))
                elif word == "refactor":
                    # 'refactor <path> <line>:<character>[-<line>:<character>] <id> [<options>]'
                    name, place, refactoring, options = (rest.split(None, 3) + [""])[:4]
                    first, _, last = place.partition("-")
                    start, end = ([int(n) for n in each.split(":")] for each in (first, last or first))
                    refactored += 1
                    answer = self.ask({"jsonrpc": "2.0", "id": f"refactor-{refactored}", "method": "sable/refactor", "params": {
                        "textDocument": {"uri": self.masks.uris["{case-uri}"] + "/" + name}, "id": refactoring,
                        "range": {"start": {"line": start[0], "character": start[1]}, "end": {"line": end[0], "character": end[1]}},
                        **({"options": json.loads(options)} if options else {})}})
                    if answer is None:
                        problems.append(f"session: no answer to '{text}'")
                        break
                    out.append(f"{refactoring} at {name} {place}")
                    out.extend(["refused: " + self.masks.mask(answer["error"]["message"])] if "error" in answer else self.apply(answer["result"], []))
                elif word == "apply":
                    key = int(rest) if rest.isdigit() else rest
                    if key not in answers:
                        raise BadTest(f"session: no answer to request {key} yet")
                    moves = asked[key]["params"].get("files", []) if asked[key]["method"] == "workspace/willRenameFiles" else []
                    if "error" in answers[key]:
                        problems.append(f"session: request {key} was refused: {answers[key]['error']['message']}")
                        break
                    result = answers[key].get("result") or {}
                    out.extend(self.apply(result.get("edit", result), moves))
                elif word == "run":
                    # The program as it was and as it is: what each prints.
                    if ran is None:
                        ran = self.command(self.cwd, "run", "-q")
                    before, after = ran, self.command(self.edited, "run", "-q")
                    if (before.stdout, before.returncode) == (after.stdout, after.returncode):
                        out.append("run: the same output")
                    else:
                        out.append("run: other output: " + self.masks.mask((after.stdout + after.stderr).decode("utf-8", "replace")))
                elif word == "check":
                    # The program as it is, for another target.
                    out.extend(line.replace("after:", f"for {rest}:", 1) for line in self.checked(self.edited, "--target", rest))
                elif word == "hold":
                    self.held.add(rest.strip())
                elif word == "send":
                    self.write({"jsonrpc": "2.0", **json.loads(rest)})
                elif word == "ended":
                    # The server ends by itself, its input still open.
                    try:
                        out.append(f"the server ended with status {self.process.wait(timeout=LSP_PATIENCE)}")
                    except subprocess.TimeoutExpired:
                        problems.append("session: the server did not end")
                    alone = True
                    break
                elif word == "raw":
                    self.write(raw=json.loads(rest).encode("utf-8"))
                else:
                    raise BadTest(f"session: unknown line '{text}'")
            else:
                if not exited:
                    # Ended as an editor ends it.
                    if self.ask({"jsonrpc": "2.0", "id": "end", "method": "shutdown"}) is None:
                        problems.append("session: no answer to shutdown")
                    self.write({"jsonrpc": "2.0", "method": "exit"})
            try:
                self.process.stdin.close()
            except OSError:
                pass
            # What an 'ended' shows is not shown again.
            status = 0 if alone else self.process.wait(timeout=30)
        except subprocess.TimeoutExpired:
            problems.append("session: the server did not exit")
            status = None
        finally:
            if self.process.poll() is None:
                self.process.end()
                status = self.process.returncode
            self.process.leave()
            if self.edited is not None:
                shutil.rmtree(self.edited, ignore_errors=True)
        if (problems or status) and self.log:
            problems.append("the server logged:\n" + "\n".join(self.log[-30:]))
        return "".join(line + "\n" for line in out), problems, status


# ---------------------------------------------------------------------------
# Checks: properties of the output, rather than its text

def check_clean(out, err, status, *_):
    lines = [l for l in (out + err).split("\n") if re.match(r"^error(\[| S\d)", l)]
    if status != 0 or lines:
        if not lines:
            # Nothing says why: the end of standard error does, which the
            # case's view (view: none) would otherwise hide.
            lines = [l for l in err.rstrip("\n").split("\n") if l.strip()][-8:]
        return f"exit {status}" + "".join("\n    " + l for l in lines[:8])
    return None


def check_empty(out, err, status, *_):
    """The command printed nothing for the file and exited 0 (`dump roundtrip`'s "all is well")."""
    if out or err or status != 0:
        return f"exit {status}" + "".join("\n    " + line for line in (out + err).splitlines()[:5])
    return None


def tree_text(items):
    """The text a tree's tokens and trivia spell, in order."""
    pieces = []
    for item in items:
        if item.token:
            pieces.extend(t[3] for t in item.leading)
            pieces.append(item.text)
            pieces.extend(t[3] for t in item.trailing)
    return "".join(pieces)


def first_difference(a, b):
    at = next((i for i, (x, y) in enumerate(zip(a, b)) if x != y), min(len(a), len(b)))
    return f"at character {at}: {a[at:at + 30]!r} against {b[at:at + 30]!r}"


def check_roundtrip(out, err, status, source, *_):
    _, items, _ = read_dump(out)
    if not items:
        return f"exit {status}, and no tree"
    text = tree_text(items)
    if text != source:
        return "the tree's text differs from the file " + first_difference(text, source)
    return None


def check_tiles(out, err, status, *_):
    """Each node's children, and each token's trivia, cover it end to end."""
    _, items, _ = read_dump(out)
    if not items:
        return f"exit {status}, and no tree"
    problems = []
    for item in items:
        if item.kind is None:
            continue
        if item.token:
            at = item.full_start
            for _, start, end, _ in item.leading:
                if start != at:
                    problems.append(f"{item.kind} {item.start}: leading trivia at {start}, expected {at}")
                at = end
            if item.start != at:
                problems.append(f"{item.kind} at {item.start}, expected {at}")
            continue
        at = item.start
        for child in item.children:
            if child.kind is None:
                continue
            start, end = (child.full_start, child.full_end) if child.token else (child.start, child.end)
            if start != at:
                problems.append(f"{item.kind} {item.start}..{item.end}: {child.kind} at {start}, expected {at}")
            at = end
        if item.children and at != item.end:
            problems.append(f"{item.kind} {item.start}..{item.end}: its children end at {at}")
    return "\n    ".join(problems[:5]) or None


def again(sable, arguments, cwd, env, data):
    run = process_tree.run(sable + arguments, 300, input=data, cwd=cwd, env=env)
    return run.stdout.decode("utf-8", errors="replace").replace("\r\n", "\n")


def check_fixpoint(out, err, status, source, c):
    """The command, given its own output as the input, gives it back."""
    if c.again is not None:
        second = c.again[c.path]
    elif c.stdin is None:
        return "fixpoint needs the case on standard input (//@ stdin) or 'view: file'"
    else:
        second = again(c.sable, c.arguments, c.cwd, c.env, out.encode("utf-8"))
    if second != out:
        return f"a second run changed the output:\n{diff(out, second)}"
    return None


def check_same_tree(out, err, status, source, c):
    """The output, parsed, is the input's tree: its shape, its tokens and its comments."""
    if c.trees is not None:
        return same_tree(*c.trees[c.path])
    if c.stdin is None:
        return "same-tree needs the case on standard input (//@ stdin) or 'view: file'"
    directory = tempfile.mkdtemp(prefix="sable-test-")
    try:
        dumps = []
        for name, text in (("before.sb", c.stdin.decode("utf-8")), ("after.sb", out)):
            with open(os.path.join(directory, name), "w", encoding="utf-8", newline="") as f:
                f.write(text)
            dumps.append(again(c.sable, ["dump", "tree", name], directory, c.env, None))
        return same_tree(*dumps)
    finally:
        remove_tree(directory)


def same_tree(before, after):
    """Two trees' dumps: the same shape, tokens and comments, and no error in
    the second. A ';' and the empty statement of one alone are not compared:
    the formatter takes out what a line's end makes redundant (#1569)."""
    trees = []
    for name, dump in (("input", before), ("output", after)):
        root, items, diagnostics = read_dump(dump)
        if root is None:
            return f"'dump tree' of the {name} printed no tree"
        tokens = [i.text for i in items if i.token and i.text != ";"]
        comments = [t[3].rstrip() for i in items if i.token for t in i.leading + i.trailing if "Comment" in t[0]]
        statements = shape(root).replace(" (EmptyStatement ;)", "").replace(" ;", "")
        trees.append((statements, tokens, comments, [d for d in diagnostics if d.startswith("error")]))
    (shape_before, tokens_before, comments_before, _), (shape_after, tokens_after, comments_after, errors) = trees
    if errors:
        return "the output does not parse:\n    " + "\n    ".join(errors[:5])
    if tokens_before != tokens_after:
        return "the tokens changed " + first_difference(" ".join(tokens_before), " ".join(tokens_after))
    if shape_before != shape_after:
        return "the tree changed " + first_difference(shape_before, shape_after)
    if comments_before != comments_after:
        return "the comments changed " + first_difference("\n".join(comments_before), "\n".join(comments_after))
    return None


CHECKS = {"clean": check_clean, "roundtrip": check_roundtrip, "tiles": check_tiles, "fixpoint": check_fixpoint,
          "same-tree": check_same_tree, "empty": check_empty}


# ---------------------------------------------------------------------------
# Claims: `//! S1234 fragment` on the line a diagnostic is reported on

def collect_claims(case, main, main_text):
    """[(file, line, code, fragment)], or None when the case makes no claim."""
    files = [(main, main_text)] if case.read is not None else case.files
    claims = []
    for path, text in files:
        for number, line in enumerate(text.split("\n"), 1):
            for match in CLAIM.finditer(line):
                fragment = (match.group(2) or "").strip() or None
                claims.append((path, number, match.group(1), fragment))
    return claims or None


RENDERED = re.compile(r"^(error|warning)\[([A-Z]\d{4}|[a-z-]+)\]: (.*)\n\s*--> (.+?):(\d+):(\d+)", re.M)
PLACELESS = re.compile(r"^error(?:\[[^\]\n]*\])?: .*$(?!\n\s*--> )", re.M)
DUMPED = re.compile(r"^(error|warning) ([A-Z]\d{4}) (\d+)\.\.(\d+) (\".*\")$", re.M)


def reported(output, main, main_text):
    """[(file, line, code, message)] from rendered diagnostics or a dump's."""
    found = []
    for match in RENDERED.finditer(output):
        found.append((match.group(4).replace("\\", "/"), int(match.group(5)), match.group(2), match.group(3)))
    data = main_text.encode("utf-8")
    for match in DUMPED.finditer(output):
        line = data[:int(match.group(3))].count(b"\n") + 1
        found.append((main, line, match.group(2), unquote(match.group(5), 0)[0]))
    return found


def compare_claims(claims, output, main, main_text):
    remaining = reported(output, main, main_text)
    missing = []
    for path, line, code, fragment in claims:
        index = next((i for i, (p, l, c, m) in enumerate(remaining)
                      if same_file(p, path) and l == line and c == code and (fragment is None or fragment in m)), None)
        if index is None:
            missing.append(f"  expected but not reported: {path}:{line}: {code}" + (f' "{fragment}"' if fragment else ""))
        else:
            remaining.pop(index)
    extra = [f"  reported but not expected: {p}:{l}: {c}: {m}" for p, l, c, m in remaining]
    return "\n".join(missing + extra) or None


def claims_ended(output, status):
    """What a claim cannot say of a run, and no claimed run has: an end that is
    neither 0 nor that of reported errors (a crash), a 0 beside a rendered
    error (a dump that writes an error down as its text exits 0), and an error
    of no place in the source."""
    problems = [f"  an error without a place: {match.group(0)}" for match in PLACELESS.finditer(output)]
    errors = any(match.group(1) == "error" for match in RENDERED.finditer(output))
    if status not in (0, 1):
        problems.append(f"  exit {status}, which is no end of a command that reports")
    elif status == 0 and errors:
        problems.append("  exit 0, though it reported an error")
    return "\n".join(problems) or None


def same_file(reported_path, claimed_path):
    return reported_path == claimed_path or reported_path.endswith("/" + claimed_path)


# ---------------------------------------------------------------------------
# Expected output: '<test>.out', a section a case ('//=== <name>') when the
# test file has several

def out_path(test):
    return os.path.join(ROOT, os.path.splitext(test)[0] + ".out")


def read_expected(test, several):
    path = out_path(test)
    if not os.path.exists(path):
        return None
    text = read_text(path)
    if not several:
        return {None: text}
    sections, name = {}, None
    for line in text.splitlines(keepends=True):
        if line.startswith("//=== "):
            name = line[6:].strip()
            sections[name] = ""
        elif name is not None:
            sections[name] += line
    return sections


def write_expected(test, several, sections, order):
    path = out_path(test)
    if not sections:
        if os.path.exists(path):
            os.remove(path)
        return
    if several:
        text = "".join(f"//=== {name}\n{sections[name]}" for name in order if name in sections)
    else:
        text = sections[None]
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)


def visible(line):
    """A line with what does not show in it written as an escape: a carriage
    return as `\\r`, a byte order mark as `\\ufeff`."""
    return "".join(c.encode("unicode_escape").decode("ascii") if unicodedata.category(c) in ("Cc", "Cf", "Zl", "Zp") else c for c in line)


def lines_of(text):
    """The lines of a text, which end at a line feed alone; a last one
    without it is followed by a line that says so."""
    lines = text.split("\n")
    if lines[-1]:
        return lines + ["//--- no newline at end"]
    return lines[:-1]


def diff(expected, actual):
    """How the texts differ, a line each; all that differs shows."""
    import difflib
    lines = list(difflib.unified_diff(lines_of(expected), lines_of(actual), "expected", "actual", lineterm="", n=2))[2:]
    if len(lines) > 58:
        # Its end too: a hunk's '+' lines follow all its '-' lines, so a
        # run cut short ('fatal error: out of memory' where a dump was)
        # would show only the dump it did not make.
        lines = lines[:40] + [f"... {len(lines) - 58} lines left out ..."] + lines[-18:]
    return "\n".join("    " + visible(line) for line in lines)


# ---------------------------------------------------------------------------

def relative_to_root(path):
    """The path from the repository's root, or the path itself where it is on
    another drive (Windows), which no relative path reaches."""
    try:
        return os.path.relpath(path, ROOT)
    except ValueError:
        return os.path.abspath(path)


def test_files(paths):
    found = []
    for path in paths:
        full = os.path.join(ROOT, path)
        if os.path.isdir(full):
            for directory, _, names in os.walk(full):
                found.extend(relative_to_root(os.path.join(directory, n)) for n in names if n.endswith(".sb"))
        elif os.path.isfile(full):
            found.append(relative_to_root(full))
        else:
            raise BadTest(f"no such test file or directory: {path}")
    return sorted({f.replace("\\", "/") for f in found})


def read_weights(paths):
    """Seconds by test file, from lines '<seconds>[s] <file>' ('#' a comment):
    the most of any line, as the shards must fit on every machine."""
    weights = {}
    for path in paths:
        if not os.path.exists(path):
            continue
        for line in read_text(path).splitlines():
            match = RECORDED.match(line)
            if match and not line.lstrip().startswith("#"):
                weights[match.group(2)] = max(weights.get(match.group(2), 0.0), float(match.group(1)))
    return weights


def median(values):
    """The lower of the two in the middle; 1 of none."""
    return sorted(values)[(len(values) - 1) // 2] if values else 1.0


def weights_of(names, weights=WEIGHTS):
    """What each name weighs: its seconds in the weights, and where it has
    none, for a test file of tests/compiler its cases by what one takes in the
    median file of its directory; for anything else the median of all."""
    listed = read_weights([weights])

    def cases(name):
        path = os.path.join(ROOT, name)
        return max(1, len(CASE_START.findall(read_text(path)))) if name.endswith(".sb") and os.path.isfile(path) else 0

    per_case = {}
    for directory in {os.path.dirname(name) for name in names if name not in listed and cases(name)}:
        taken = [spent / cases(name) for name, spent in listed.items() if os.path.dirname(name) == directory and cases(name)]
        if taken:
            per_case[directory] = median(taken)
    otherwise = median(listed.values())
    return {name: listed[name] if name in listed else
            per_case[os.path.dirname(name)] * cases(name) if os.path.dirname(name) in per_case and cases(name) else otherwise
            for name in names}


def shard_plan(tests, count, weights=WEIGHTS):
    """Each test file's shard (1..count), and each shard's weight. A file
    weighs its seconds in the weights (tools/ci/compiler-test-weights.txt),
    or what `weights_of` takes it for when it is not; the heaviest goes first,
    each to the shard weighing least so far (the first of those that tie).
    So the assignment depends on the files and the weights alone, the same
    on every machine, and each file is in exactly one shard.
    tools/library-tests.py splits the library's tests with it too."""
    weight = weights_of(tests, weights)
    totals, plan = [0.0] * count, {}
    for test in sorted(tests, key=lambda t: (-weight[t], t)):
        best = min(range(count), key=lambda s: (totals[s], s))
        totals[best] += weight[test]
        plan[test] = best + 1
    return plan, totals


# How much of what is split may have no weight before CI warns of it.
UNWEIGHED = 0.1


def weights_told(names, every, weights, renew, warning):
    """What is out of date in the weights, a line for each: how many of the
    names split have none, and which lines are of none there is. GitHub shows
    a line as a warning where it is asked to, and more than a tenth has no
    weight or a line is of nothing."""
    listed = read_weights([weights])
    unweighed = [name for name in names if name not in listed]
    gone = sorted(set(listed) - set(every))
    told = []
    if unweighed:
        text = f"{len(unweighed)} of {len(names)} have no weight in {relative_to_root(weights)} and are estimated: {', '.join(unweighed[:5])}"
        told.append((text + (", ..." if len(unweighed) > 5 else ""), len(unweighed) > UNWEIGHED * len(names)))
    if gone:
        told.append((f"{len(gone)} lines of {relative_to_root(weights)} are of nothing there is: {', '.join(gone[:5])}" + (", ..." if len(gone) > 5 else ""), True))
    return [f"::warning::{text}; {renew} renews it" if late and warning else f"{text}; {renew} renews it" for text, late in told]


def say_weights(names, every, weights, renew, shard):
    # Each shard has the same to say: the first one's line is the warning.
    for line in weights_told(names, every, weights, renew, shard == 1 and os.environ.get("GITHUB_ACTIONS") == "true"):
        print(line, flush=True)


WEIGHTS_HEADER = (
    "# Seconds each test file's cases took in CI (their runs added up), the\n"
    "# most of any OS, by which tools/compiler-tests.py --shard balances the\n"
    "# shards. Written by 'tools/compiler-tests.py --weigh' from the records\n"
    "# CI's shards upload; a file not listed weighs its cases by\n"
    "# what one takes in the median file of its directory.\n")


def weigh(records, out=WEIGHTS, header=WEIGHTS_HEADER):
    """The weights (tools/ci/compiler-test-weights.txt) from the records of
    runs: each name's most seconds. With a record that cannot be read nothing
    is written: the weights would be those of some machines alone."""
    for record in records:
        try:
            read_text(record)
        except (OSError, UnicodeDecodeError) as e:
            print(f"compiler-tests: the record {record} cannot be read: {e}", file=sys.stderr)
            return 2
    weights = read_weights(records)
    if not weights:
        print("compiler-tests: the records name no test file", file=sys.stderr)
        return 2
    with open(out, "w", encoding="utf-8", newline="\n") as f:
        f.write(header)
        for test, spent in sorted(weights.items(), key=lambda t: (-t[1], t[0])):
            f.write(f"{round(spent)} {test}\n")
    print(f"{len(weights)} weighed into {relative_to_root(out)}")
    return 0


def default_sable():
    return sable_executable.sable("Debug", missing_ok=True)


def same_temporary_directory():
    """The temporary directory the runner makes its cases' in, the one the
    programs it runs use too: Python passes over a TMPDIR, TEMP or TMP that
    names no directory, where a `sable` it runs would fail to make one
    (#840)."""
    temp = tempfile.gettempdir()
    for name in ("TMPDIR", "TEMP", "TMP"):
        if name in os.environ and not os.path.isdir(os.environ[name]):
            os.environ[name] = temp


def main(argv):
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    same_temporary_directory()
    # The SIL of everything the cases build is verified, at every level: an
    # optimized build's is not unless asked for (docs/05 §5.4, "When the SIL
    # is verified"). A case of a build as a user's is writes
    # 'env: SABLE_VERIFY_PASSES='.
    os.environ.setdefault("SABLE_VERIFY_PASSES", "once")
    sable, jobs, filters, bless, keep, verbose, paths = default_sable(), os.cpu_count() or 4, [], False, False, False, []
    times, record, shard, nightly, listing, weighing, deny_skips = False, None, None, None, False, None, False
    i = 0
    try:
        while i < len(argv):
            a = argv[i]
            if a == "--sable":
                sable, i = argv[i + 1], i + 1
            elif a == "--jobs":
                jobs, i = int(argv[i + 1]), i + 1
                if jobs < 1:
                    raise ValueError
            elif a == "--filter":
                filters.append(argv[i + 1])
                i += 1
            elif a == "--bless":
                bless = True
            elif a == "--keep":
                keep = True
            elif a in ("-v", "--verbose"):
                verbose = True
            elif a == "--times":
                times = True
            elif a == "--record":
                record, i = argv[i + 1], i + 1
            elif a == "--shard":
                index, count = (int(n) for n in argv[i + 1].split("/"))
                if not 1 <= index <= count:
                    raise ValueError
                shard, i = (index, count), i + 1
            elif a == "--nightly":
                nightly, i = argv[i + 1], i + 1
                if nightly not in ("skip", "only"):
                    raise ValueError
            elif a == "--deny-skips":
                deny_skips = True
            elif a == "--list":
                listing = True
            elif a == "--weigh":
                weighing = argv[i + 1:]
                break
            elif a in ("-h", "--help"):
                print(__doc__)
                return 0
            elif a.startswith("-"):
                raise IndexError
            else:
                paths.append(a)
            i += 1
    except (IndexError, ValueError):
        print(__doc__, file=sys.stderr)
        return 2
    if weighing is not None:
        return weigh(weighing)

    command = sable_executable.command(sable)
    if not listing and command is None:
        print(f"compiler-tests: no such sable binary: {sable}", file=sys.stderr)
        return 2

    try:
        tests = test_files(paths or DEFAULT_PATHS)
        if shard is not None:
            if not listing:
                # A file from outside the repository is none that is weighed.
                every = test_files(DEFAULT_PATHS)
                say_weights([test for test in tests if test in every], every, WEIGHTS, "tools/compiler-tests.py --weigh", shard[0])
            plan, _ = shard_plan(tests, shard[1])
            tests = [test for test in tests if plan[test] == shard[0]]
    except BadTest as e:
        print(f"compiler-tests: {e}", file=sys.stderr)
        return 2
    cases, bad = {}, []
    for test in tests:
        try:
            cases[test] = read_test(test)
        except (BadTest, OSError, UnicodeDecodeError) as e:
            bad.append(f"compiler-tests: {test}: {e}")
    if bad:
        # All of them at once, and none is run.
        print("\n".join(bad), file=sys.stderr)
        return 2

    selected = [c for test in tests for c in cases[test] if not filters or any(f in c.id for f in filters)]
    if shard is None and nightly is None:
        # A shard, or one kind of the cases, may rightly hold none; a run of
        # all that was named that runs nothing was given a wrong name.
        unused = [f for f in filters if not any(f in c.id for c in selected)]
        if unused or not selected:
            print("compiler-tests: " + (f"no case's name contains '{unused[0]}'" if unused else "no test file there"), file=sys.stderr)
            return 2
    if nightly is not None:
        # The cases too long for every push, which a nightly run takes.
        left = [c for c in selected if ("nightly" in c.directives) == (nightly == "only")]
        if nightly == "skip" and len(left) < len(selected) and not listing:
            print(f"{len(selected) - len(left)} cases marked nightly left out")
        selected = left
    if listing:
        for case in selected:
            print(case.id)
        return 0
    results = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
        def timed(unit):
            started = time.monotonic()
            done = run_unit(unit, command, keep)
            seconds[unit[0].test] = seconds.get(unit[0].test, 0) + time.monotonic() - started
            return done

        seconds = {}
        futures = {pool.submit(timed, u): u for u in units(selected)}
        try:
            for future in concurrent.futures.as_completed(futures):
                unit = futures[future]
                try:
                    for result in future.result():
                        results[result.case.id] = result
                except BadTest as e:
                    results.update((c.id, Result(c, failure=f"bad test: {e}")) for c in unit)
                except Exception as e:  # a crash reading output is the cases' failure, not the run's
                    results.update((c.id, Result(c, failure=f"{type(e).__name__}: {e}")) for c in unit)
        except KeyboardInterrupt:
            # Those not begun are dropped, and what the others run is ended.
            pool.shutdown(wait=False, cancel_futures=True)
            process_tree.stop()
            raise

    passed = failed = skipped = blessed = 0
    reasons = {}  # why cases were skipped, and how many for each
    for test in tests:
        several = len(cases[test]) > 1 or any(c.name != os.path.splitext(os.path.basename(test))[0] for c in cases[test])
        expected = read_expected(test, several) or {}
        updated = dict(expected)
        for case in cases[test]:
            result = results.get(case.id)
            if result is None:
                continue
            key = case.name if several else None
            if result.skipped:
                skipped += 1
                reasons[result.skipped] = reasons.get(result.skipped, 0) + 1
                if verbose:
                    print(f"skip {case.id}: {result.skipped}")
                continue
            problems = [result.failure] if result.failure else []
            if bless and result.failure:
                # What a failing run printed is not what the case expects:
                # its section, if it has one, is kept as it was.
                problems.append("its expected output is kept as it was" if key in expected else "it has no expected output, and none is written")
            elif result.actual is not None:
                if bless:
                    if updated.get(key) != result.actual:
                        blessed += 1
                    updated[key] = result.actual
                elif key not in expected:
                    problems.append(f"no expected output in {relative_to_root(out_path(test))} (run with --bless)")
                elif expected[key] != result.actual:
                    problems.append("the output differs:\n" + diff(expected[key], result.actual))
            elif bless:
                updated.pop(key, None)
            if problems:
                failed += 1
                print(f"FAIL {case.id}")
                for problem in problems:
                    print("  " + problem.replace("\n", "\n  "))
                for step, status, said in result.hidden:
                    print(f"  '{step}' (exit {status}) said, which the case does not compare:\n    " + said.rstrip().replace("\n", "\n    "))
            else:
                passed += 1
                if verbose:
                    print(f"ok   {case.id}")
        if bless:
            names = [c.name if several else None for c in cases[test]]
            # A section of a case that no longer exists goes; one not run stays.
            write_expected(test, several, {k: v for k, v in updated.items() if k in names}, names)

    if times:
        for test, spent in sorted(seconds.items(), key=lambda t: -t[1]):
            print(f"{spent:8.1f}s  {test}")
    if record:
        with open(record, "w", encoding="utf-8", newline="\n") as f:
            f.writelines(f"{spent:.1f} {test}\n" for test, spent in sorted(seconds.items(), key=lambda t: -t[1]))

    for reason, count in sorted(reasons.items(), key=lambda r: (-r[1], r[0])):
        print(f"{count} skipped: {reason}")
    summary = f"{passed} passed, {failed} failed, {skipped} skipped"
    if bless:
        summary += f", {blessed} expected outputs written"
    print(summary)
    if deny_skips and skipped:
        print("compiler-tests: no case may be skipped here (--deny-skips)", file=sys.stderr)
        return 1
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
