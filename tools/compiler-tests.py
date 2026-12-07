#!/usr/bin/env python3
"""Runs the compiler's tests: files that run a `sable` binary (#496).

    python -I tools/compiler-tests.py [--sable <binary>] [--jobs N]
                                      [--filter <text>] [--bless] [<path>...]

A test file is Sable source under tests/compiler/ with directives in `//@`
comments that say which command runs it, and its expected output in a sibling
`.out` file (or in `//!` claims beside the lines). tests/compiler/README.md
says the format. Because a test runs a binary rather than a library, the same
tests hold the C# driver and the compiler written in Sable.

Options:
    --sable <binary>  the `sable` that runs the tests (default: the C#
                      driver's Debug build, or $SABLE)
    --jobs <n>        cases run at once (default: the processor count)
    --filter <text>   only the cases whose name ('<file>::<case>') contains
                      the text; repeatable, any of them
    --bless           write what ran as the expected output, rather than
                      comparing with it
    --keep            keep each case's directory (printed) for a look
    -v, --verbose     name each case as it passes
    --times           say how long each test file's runs took, the
                      slowest first (the time of the runs, added up)

The paths are test files or directories (every .sb file under one); the
default is tests/compiler. Run from the repository root. Exits 0 when every
case passed, 1 when one failed, 2 on bad usage.
"""

import concurrent.futures
import fnmatch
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

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULT_PATHS = ["tests/compiler"]
CASE_NAME = re.compile(r"^[A-Za-z0-9_.+-]+$")
DIRECTIVE = re.compile(r"^\s*//@\s*([a-z-]+)\s*(?::\s*(.*?))?\s*$")
CLAIM = re.compile(r"//!\s*([A-Z]\d{4})(?:\s+([^/\n]*))?")
KNOWN = {"no-final-newline", "run", "view", "check", "stdin", "env", "files", "cuts", "batch", "skip", "timeout", "source"}


# ---------------------------------------------------------------------------
# Reading a test file

class Case:
    def __init__(self, test, name, directives, files, text=None, repository_file=None):
        self.test = test              # the test file, relative to the root
        self.name = name              # the case's name; the file's for a lone case
        self.directives = directives  # key -> value (list for check, env)
        self.files = files            # [(relative path, text)], the main file first
        self.text = text              # for 'files:', the text it runs on
        self.repository_file = repository_file  # ...and the repository file that is, if one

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
        if key in ("check", "env"):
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
            own = {k: (list(v) if isinstance(v, list) else v) for k, v in header.items()}
            body = read_directives(lines, start + 1, own)
            end = starts[n + 1] if n + 1 < len(starts) else len(lines)
            cases.append(Case(test, name, own, split_files(name, lines[body:end])))

    by_name = {case.name: case for case in cases}
    for case in cases:
        if "source" in case.directives:
            # Another command on an earlier case's files: its own text is empty.
            other = by_name.get(case.directives["source"])
            if other is None or other is case or "source" in other.directives:
                raise BadTest(f"{case.name}: 'source:' names no earlier case of its own text")
            if any(text.strip() for _, text in case.files):
                raise BadTest(f"{case.name}: a case with 'source:' has no text of its own")
            case.files = [(f"{case.name}.sb", other.files[0][1])] + other.files[1:]
    for case in cases:
        if "run" not in case.directives:
            raise BadTest(f"{case.name}: no '//@ run:' directive")
        if "no-final-newline" in case.directives:
            # The newline before the next case's line is not the case's.
            path, text = case.files[0]
            case.files[0] = (path, text[:-1] if text.endswith("\n") else text)

    expanded = []
    for case in cases:
        expanded.extend(files_cases(test, case) if "files" in case.directives else [case])
    return expanded


def files_cases(test, case):
    """A `files:` case as a case for each file it matches (and each prefix of it, with `cuts:`)."""
    d = case.directives
    matched = set()
    patterns = d["files"].split()
    for pattern in patterns:
        if not pattern.startswith("!"):
            matched.update(p.replace("\\", "/") for p in glob.glob(pattern, root_dir=ROOT, recursive=True)
                           if not any(part in SKIPPED for part in p.replace("\\", "/").split("/")))
    # '!<glob>' leaves out what it matches.
    matched = {p for p in matched if not any(fnmatch.fnmatchcase(p, x[1:]) for x in patterns if x.startswith("!"))}
    cases = []
    for path in sorted(matched):
        if path.endswith(".md"):
            for n, block in enumerate(markdown_blocks(read_text(os.path.join(ROOT, path)))):
                cases.append(Case(test, f"{path}#{n}", d, [], text=block))
        else:
            cases.append(Case(test, path, d, [], text=read_text(os.path.join(ROOT, path)), repository_file=path))
    cuts = int(d.get("cuts") or 0)
    for each in list(cases):
        # As an editor sees the file being typed: its text cut short.
        for k in range(1, cuts):
            at = len(each.text) * k // cuts
            if 0 < at < len(each.text):
                cases.append(Case(test, f"{each.name}@{k}/{cuts}", d, [], text=each.text[:at]))
    return cases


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


# ---------------------------------------------------------------------------
# Running a case

def units(cases):
    """The runs to make: a case each, or for `batch: N`, up to N cases of a file
    that are run alike (one file each, not on standard input) to a run."""
    found, batches = [], {}
    for case in cases:
        d = case.directives
        size = int(d.get("batch") or 0)
        if size and (case.text is not None or len(case.files) == 1) and "stdin" not in d:
            alike = tuple(sorted((k, tuple(v) if isinstance(v, list) else v) for k, v in d.items()))
            group = batches.setdefault((case.test, alike), [[]])
            if len(group[-1]) == size:
                group.append([])
            group[-1].append(case)
        else:
            found.append([case])
    for group in batches.values():
        found.extend(group)
    return found


def run_unit(unit, sable, keep):
    first = unit[0]
    d = first.directives
    if "skip" in d:
        return [Result(c, skipped=d["skip"] or "skipped") for c in unit]

    directory = tempfile.mkdtemp(prefix="sable-test-")
    slash = directory.replace("\\", "/")
    try:
        inputs = []  # (case, the path given, its text)
        if len(unit) > 1:
            # A batch: each file written out under a short name, so that
            # thousands fit on a command line.
            cwd = directory
            for n, case in enumerate(unit):
                text = case.text if case.text is not None else case.files[0][1]
                with open(os.path.join(directory, f"{n}.sb"), "w", encoding="utf-8", newline="") as f:
                    f.write(text)
                inputs.append((case, f"{n}.sb", text))
        elif first.text is not None:
            cwd = ROOT
            for n, case in enumerate(unit):
                if case.repository_file:
                    inputs.append((case, case.repository_file, case.text))
                else:
                    with open(os.path.join(directory, f"{n}.sb"), "w", encoding="utf-8", newline="") as f:
                        f.write(case.text)
                    inputs.append((case, f"{slash}/{n}.sb", case.text))
        else:
            cwd = directory
            for path, text in first.files:
                full = os.path.join(directory, *path.split("/"))
                os.makedirs(os.path.dirname(full), exist_ok=True)
                with open(full, "w", encoding="utf-8", newline="") as f:
                    f.write(text)
            inputs.append((first, first.files[0][0], first.files[0][1]))

        main, main_text = inputs[0][1], inputs[0][2]

        def substitute(text):
            return text.replace("{file}", main).replace("{case}", slash).replace("{root}", ROOT.replace("\\", "/"))

        written = shlex.split(d["run"])
        arguments = [substitute(a) for a in written]
        stdin = None
        if "stdin" in d:
            if len(unit) > 1:
                raise BadTest("a batch cannot be given on standard input")
            spec = d["stdin"].split()
            lsp = spec[:1] == ["lsp"]
            source = spec[1 if lsp else 0:]
            text = substitute(main_text if not source else dict(first.files)[source[0]])
            stdin = frame_lsp(text) if lsp else text.encode("utf-8")
        elif len(unit) > 1:
            arguments += [path for _, path, _ in inputs]
        elif not any("{file}" in a for a in written) and not any(os.path.isdir(os.path.join(cwd, a)) for a in arguments[1:]):
            # An argument that names a directory stands in place of the main
            # file: '.' the case's, with all its files ('run: check .'), or
            # one of the repository's ('run: check {root}/tests/corpus').
            arguments.append(main)

        env = dict(os.environ)
        env["NO_COLOR"] = "1"
        for pair in d.get("env", []):
            key, _, value = pair.partition("=")
            env[key] = substitute(value)

        timeout = float(d.get("timeout") or 300)
        try:
            completed = subprocess.run(
                sable + arguments, cwd=cwd, env=env, input=stdin,
                stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout)
            stdout, stderr, status = completed.stdout, completed.stderr, completed.returncode
        except subprocess.TimeoutExpired:
            return [Result(c, failure=f"timed out after {timeout:g}s") for c in unit]

        def clean(data):
            text = data.replace("\r\n", "\n")
            for path in (directory, os.path.realpath(directory)):
                text = text.replace(path, "{case}").replace(path.replace("\\", "/"), "{case}")
            return text.replace(ROOT, "{root}").replace(ROOT.replace("\\", "/"), "{root}")

        out = stdout.decode("utf-8", errors="replace")
        err = clean(stderr.decode("utf-8", errors="replace"))
        paths = [path for _, path, _ in inputs]
        sections = split_sections(out, paths) if len(unit) > 1 else [out]
        context = Context(sable, arguments, cwd, env, stdin)
        checks = d.get("check", [])
        if d.get("view", "").split()[:1] == ["file"] or ("stdin" not in d and {"fixpoint", "same-tree"} & set(checks)):
            # The output is each file as the command left it ('sable fmt'):
            # the checks run once for the whole batch too.
            context.after = {path: read_text(os.path.join(cwd, path)) for path in paths}
            if "same-tree" in checks:
                os.makedirs(os.path.join(directory, "before"), exist_ok=True)
                for _, path, text in inputs:
                    with open(os.path.join(directory, "before", path), "w", encoding="utf-8", newline="") as f:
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
            shutil.rmtree(directory, ignore_errors=True)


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


def evaluate(case, out, err, status, main, main_text, context):
    d = case.directives
    failures = []
    context.path = main
    for check in d.get("check", []):
        problem = CHECKS.get(check)
        if problem is None:
            raise BadTest(f"{case.name}: unknown check '{check}'")
        complaint = problem(out, err, status, main_text, context)
        if complaint:
            failures.append(f"check {check}: {complaint}")

    view = d.get("view", "stdout").split()
    if view[0] == "claims":
        claims = collect_claims(case, main, main_text) or []
        complaint = compare_claims(claims, out + err, main, main_text)
        if complaint:
            failures.append(complaint)
        actual = None
    elif view[0] == "none":
        actual = None
    else:
        if view[0] not in VIEWS:
            raise BadTest(f"{case.name}: unknown view '{view[0]}'")
        actual = VIEWS[view[0]](out, view[1:])
        if err:
            actual = terminated(actual) + "//--- stderr\n" + err
        if status != 0:
            actual = terminated(actual) + f"//--- exit {status}\n"
        else:
            actual = terminated(actual)
    return Result(case, failure="\n".join(failures) or None, actual=actual)


def terminated(text):
    return text if not text or text.endswith("\n") else text + "\n//--- no newline at end\n"


def read_text(path):
    with open(path, encoding="utf-8", newline="") as f:
        return f.read()


class Result:
    def __init__(self, case, failure=None, actual=None, skipped=None, stdout=None):
        self.case, self.failure, self.actual, self.skipped = case, failure, actual, skipped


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


RUNE_VALUE = re.compile(r"^((?: missing)?(?: terminates)?) value=Rune .", re.S)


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
            # A character's value is its one scalar as it is, a quote or a newline included.
            tail = RUNE_VALUE.sub(r"\1", tail, count=1)
            self.missing = find_outside_quotes(tail, " missing", 0) == 0
            self.leading = trivia_list(tail, "leading")
            self.trailing = trivia_list(tail, "trailing")
        self.full_start = self.leading[0][1] if self.leading else self.start
        self.full_end = self.trailing[-1][2] if self.trailing else self.end


LINE = re.compile(r"^ *(-|\w+ \d+\.\.\d+)( |$)|^(error|warning|info|hidden) |^  related ")


def dump_lines(out):
    """The dump's lines; a character's value is written as it is, so a line may hold a newline."""
    lines = []
    for line in out.split("\n"):
        if lines and line and not LINE.match(line):
            lines[-1] += "\n" + line
        else:
            lines.append(line)
    return lines


def read_dump(out):
    """A tree's dump as its root, its items in order, and its diagnostic lines."""
    root, stack, items, diagnostics = None, [], [], []
    for line in dump_lines(out):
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
    """The messages a language server wrote, a line of JSON each."""
    lines, data = [], out.encode("utf-8")
    while data:
        header, _, data = data.partition(b"\r\n\r\n")
        length = int(re.search(rb"Content-Length: (\d+)", header).group(1))
        body, data = data[:length], data[length:]
        lines.append(json.dumps(json.loads(body), ensure_ascii=False, sort_keys=True))
    return "".join(line + "\n" for line in lines)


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


def frame_lsp(text):
    """Each non-empty line, a JSON message, as a language server reads it."""
    data = b""
    for line in text.splitlines():
        if line.strip() and not line.lstrip().startswith("//"):
            body = json.dumps(json.loads(line), ensure_ascii=False).encode("utf-8")
            data += b"Content-Length: %d\r\n\r\n" % len(body) + body
    return data


# ---------------------------------------------------------------------------
# Checks: properties of the output, rather than its text

def check_clean(out, err, status, *_):
    lines = [l for l in (out + err).split("\n") if re.match(r"^error(\[| S\d)", l)]
    if status != 0 or lines:
        return f"exit {status}" + "".join("\n    " + l for l in lines[:5])
    return None


def check_empty(out, err, *_):
    """The command printed nothing for the file (`dump roundtrip`'s "all is well")."""
    if out or err:
        return "".join("\n    " + line for line in (out + err).splitlines()[:5])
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
    text = tree_text(items)
    # Reading a file takes one byte order mark off its start, before the lexer sees it.
    source = source[1:] if source.startswith("﻿") else source
    if text != source:
        return "the tree's text differs from the file " + first_difference(text, source)
    return None


def check_tiles(out, *_):
    """Each node's children, and each token's trivia, cover it end to end."""
    _, items, _ = read_dump(out)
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
    run = subprocess.run(sable + arguments, cwd=cwd, env=env, input=data,
                         stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=300)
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
        shutil.rmtree(directory, ignore_errors=True)


def same_tree(before, after):
    """Two trees' dumps: the same shape, tokens and comments, and no error in the second."""
    trees = []
    for name, dump in (("input", before), ("output", after)):
        root, items, diagnostics = read_dump(dump)
        if root is None:
            return f"'dump tree' of the {name} printed no tree"
        tokens = [i.text for i in items if i.token]
        comments = [t[3].rstrip() for i in items if i.token for t in i.leading + i.trailing if "Comment" in t[0]]
        trees.append((shape(root), tokens, comments, [d for d in diagnostics if d.startswith("error")]))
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
    files = [(main, main_text)] if case.text is not None else case.files
    claims = []
    for path, text in files:
        for number, line in enumerate(text.split("\n"), 1):
            for match in CLAIM.finditer(line):
                fragment = (match.group(2) or "").strip() or None
                claims.append((path, number, match.group(1), fragment))
    return claims or None


RENDERED = re.compile(r"^(error|warning)\[([A-Z]\d{4}|[a-z-]+)\]: (.*)\n\s*--> (.+?):(\d+):(\d+)", re.M)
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


def diff(expected, actual):
    import difflib
    lines = difflib.unified_diff(expected.splitlines(), actual.splitlines(), "expected", "actual", lineterm="", n=2)
    return "\n".join("    " + line for line in list(lines)[2:60])


# ---------------------------------------------------------------------------

def test_files(paths):
    found = []
    for path in paths:
        full = os.path.join(ROOT, path)
        if os.path.isdir(full):
            for directory, _, names in os.walk(full):
                found.extend(os.path.relpath(os.path.join(directory, n), ROOT) for n in names if n.endswith(".sb"))
        elif os.path.isfile(full):
            found.append(os.path.relpath(full, ROOT))
        else:
            raise BadTest(f"no such test file or directory: {path}")
    return sorted({f.replace("\\", "/") for f in found})


def default_sable():
    if os.environ.get("SABLE"):
        return os.environ["SABLE"]
    exe = ".exe" if os.name == "nt" else ""
    return os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable" + exe)


def main(argv):
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sable, jobs, filters, bless, keep, verbose, paths = default_sable(), os.cpu_count() or 4, [], False, False, False, []
    times = False
    i = 0
    try:
        while i < len(argv):
            a = argv[i]
            if a == "--sable":
                sable, i = argv[i + 1], i + 1
            elif a == "--jobs":
                jobs, i = int(argv[i + 1]), i + 1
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

    command = [os.path.abspath(sable)] if os.path.exists(sable) else shlex.split(sable)
    if not os.path.exists(command[0]) and not shutil.which(command[0]):
        print(f"compiler-tests: no such sable binary: {sable}", file=sys.stderr)
        return 2

    try:
        tests = test_files(paths or DEFAULT_PATHS)
        cases = {test: read_test(test) for test in tests}
    except BadTest as e:
        print(f"compiler-tests: {e}", file=sys.stderr)
        return 2

    selected = [c for test in tests for c in cases[test] if not filters or any(f in c.id for f in filters)]
    results = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
        def timed(unit):
            started = time.monotonic()
            done = run_unit(unit, command, keep)
            seconds[unit[0].test] = seconds.get(unit[0].test, 0) + time.monotonic() - started
            return done

        seconds = {}
        futures = {pool.submit(timed, u): u for u in units(selected)}
        for future in concurrent.futures.as_completed(futures):
            unit = futures[future]
            try:
                for result in future.result():
                    results[result.case.id] = result
            except BadTest as e:
                results.update((c.id, Result(c, failure=f"bad test: {e}")) for c in unit)
            except Exception as e:  # a crash reading output is the cases' failure, not the run's
                results.update((c.id, Result(c, failure=f"{type(e).__name__}: {e}")) for c in unit)

    passed = failed = skipped = blessed = 0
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
                if verbose:
                    print(f"skip {case.id}: {result.skipped}")
                continue
            problems = [result.failure] if result.failure else []
            if result.actual is not None:
                if bless:
                    if updated.get(key) != result.actual:
                        blessed += 1
                    updated[key] = result.actual
                elif key not in expected:
                    problems.append(f"no expected output in {os.path.relpath(out_path(test), ROOT)} (run with --bless)")
                elif expected[key] != result.actual:
                    problems.append("the output differs:\n" + diff(expected[key], result.actual))
            elif bless:
                updated.pop(key, None)
            if problems:
                failed += 1
                print(f"FAIL {case.id}")
                for problem in problems:
                    print("  " + problem.replace("\n", "\n  "))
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

    summary = f"{passed} passed, {failed} failed, {skipped} skipped"
    if bless:
        summary += f", {blessed} expected outputs written"
    print(summary)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
