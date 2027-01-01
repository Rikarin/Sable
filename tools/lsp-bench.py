#!/usr/bin/env python3
"""Completion latency of `sable lsp` on a generated 200,000-line project
(docs/04 Phase 5's exit criterion: < 50 ms at p95).

    tools/lsp-bench.py [--files 180] [--sites 24] [--asks 40] [--pause 1.5] [--seed 1] [--keep] [--server <sable>]

It writes a multi-file, multi-module project to a temporary folder, starts
`sable lsp` as a separate process, as an editor does, opens one file and
types statements into function bodies a character at a time, asking for
completion after every keystroke, at typing speed, with pauses long enough
for the server to rebuild its compilation in the background meanwhile.
Latency is measured at the client: from writing the request to reading its
response, so framing, JSON and the pipe are in it.

'--server <sable>' is another compiler's server, such as one written in
Sable (tools/selfhost/baseline.py); by default, tools/sable_executable.py's
Release one, built.
'--asks' is how often hover and references are asked, each after an edit and
with '--pause' seconds after it: with 40, a 95th percentile leaves out the
two slowest answers.

Exits 0 when the completions' p95 is under 50 ms, 1 otherwise, and 2 when
the run failed: a server that did not answer, or did not exit after 'exit',
or one whose answers are wrong, whose times say nothing: errors in the
project before the first edit, a completion that lacks the name being typed,
or a hover or references that found nothing. It says which.
"""

import argparse
import json
import math
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import traceback
import uuid

ROOT = pathlib.Path(__file__).resolve().parents[1]
sys.path.append(str(ROOT / "tools"))
import sable_executable  # noqa: E402


def count(text):
    """A number of files, places or questions: one at least."""
    value = int(text)
    if value < 1:
        raise argparse.ArgumentTypeError(f"{text} is less than 1")
    return value


def seconds(text):
    value = float(text)
    if not 0 <= value < math.inf:
        raise argparse.ArgumentTypeError(f"{text} is no time to wait")
    return value


class Random:
    """System.Random(seed)'s sequence (.NET's seeded, subtractive generator),
    so that the pauses are those of the C# benchmark this was."""

    BIG = 2147483647

    def __init__(self, seed):
        seeds = [0] * 56
        mj = 161803398 - (2147483647 if seed == -2147483648 else abs(seed))
        seeds[55] = mj
        mk = 1
        ii = 0
        for _ in range(1, 55):
            ii += 21
            if ii >= 55:
                ii -= 55
            seeds[ii] = mk
            mk = mj - mk
            if mk < 0:
                mk += self.BIG
            mj = seeds[ii]
        for _ in range(1, 5):
            for i in range(1, 56):
                n = i + 30
                if n >= 55:
                    n -= 55
                seeds[i] -= seeds[1 + n]
                if seeds[i] < 0:
                    seeds[i] += self.BIG
        self.seeds = seeds
        self.next_index = 0
        self.next_other = 21

    def next(self, maximum):
        i = self.next_index + 1
        if i >= 56:
            i = 1
        j = self.next_other + 1
        if j >= 56:
            j = 1
        value = self.seeds[i] - self.seeds[j]
        if value == self.BIG:
            value -= 1
        if value < 0:
            value += self.BIG
        self.seeds[i] = value
        self.next_index, self.next_other = i, j
        return int(value * (1.0 / self.BIG) * maximum)


def generate(root, files):
    """A project of `files` files in modules of twenty, each module importing
    the one before it; every type refers to one in another file. About a
    thousand lines a file."""
    total = 0
    for f in range(files):
        module = f // 20
        folder = root / f"part{module:02d}"
        folder.mkdir(parents=True, exist_ok=True)

        parts = [f"module Bench.Part{module}\n"]
        if module > 0:
            parts.append(f"import Bench.Part{module - 1}\n")
        parts.append("\n")
        parts.append(f"""/// What a file's items are made of.
public union Shape{f} {{
    Circle(radius: Int)
    Rect(width: Int, height: Int)
    Empty
}}

public fn area{f}(_ shape: Shape{f}) -> Int {{
    return match shape {{
        case .Circle(let r) => 3 * r * r
        case .Rect(let w, let h) => w * h
        case .Empty => 0
    }}
}}

""")
        for t in range(34):
            index = f * 100 + t
            other = f"Item{(f - 1) * 100 + t}" if f > 0 else f"Item{index}"
            parts.append(f"""/// Item {index}: a record with a few methods.
public struct Item{index} {{
    public var id: Int
    public var name: String

    public fn describe() -> String {{
        return "item \\(id): \\(name)"
    }}

    public fn total(_ quantity: Int) -> Int {{
        var sum = 0
        var k = 0
        while k < quantity {{
            sum = sum + k * {t + 1}
            k = k + 1
        }}
        return sum
    }}

    public fn combined(_ other: {other}) -> Int {{
        let mine = total(1)
        let theirs = other.total(2)
        if mine > theirs {{
            return mine - theirs + id
        }}
        return mine + theirs + id + other.id
    }}

    public fn shape() -> Shape{f} {{
        return id > 0 ? Shape{f}.Rect(width: id, height: 2) : Shape{f}.Empty
    }}
}}

""")
        text = "".join(parts)
        total += text.count("\n")
        with open(folder / f"file{f:03d}.sb", "w", encoding="utf-8", newline="\n") as out:
            out.write(text)
    return total


def position(text, offset):
    line = text.count("\n", 0, offset)
    start = text.rfind("\n", 0, offset) + 1
    return {"line": line, "character": offset - start}


MARKER = "        let theirs = other.total(2)\n"


def body_starts(text):
    """Where a statement can be typed: the start of the line after 'let mine'
    in each 'combined'."""
    starts = []
    at = text.find(MARKER)
    while at >= 0:
        starts.append(at + len(MARKER) + 8)
        at = text.find(MARKER, at + 1)
    return starts


def percentile(samples, p):
    ordered = sorted(samples)
    rank = math.ceil(p / 100 * len(ordered)) - 1
    return ordered[min(max(rank, 0), len(ordered) - 1)]


NAMES = ["other", "total", "mine", "theirs"]


def expected(statement, end):
    """The name a completion after `statement[:end]` has to offer: the one of
    the project's being typed there, or 'total' after 'other.'. None where no
    name is certain: in one being declared, which rightly has no completion."""
    start = end
    while start > 0 and (statement[start - 1].isalnum() or statement[start - 1] == "_"):
        start -= 1
    if statement[:start].endswith("other."):
        return "total"
    if start == end or "=" not in statement[:start]:
        return None
    return next((name for name in NAMES if statement.startswith(name, start)), None)


def says(hover, name):
    """Whether a hover's answer names what is hovered over."""
    return hover is not None and name in json.dumps(hover)


def report(name, samples):
    """A line of the report; the name, which tools/selfhost/baseline.py records
    it by, has no space."""
    if samples:
        print(f"  {name:<10} n={len(samples):4}  p50 {percentile(samples, 50):6.1f} ms  p95 {percentile(samples, 95):6.1f} ms"
              f"  p99 {percentile(samples, 99):6.1f} ms  max {max(samples):6.1f} ms")


# How long the client waits for any one answer, diagnostics or exit: a server
# that never answers fails the run, saying what it waited for, rather than
# hanging it (a CI job then loses its log with the time limit).
WAIT = 300


class Client:
    """Just enough of an editor: framed JSON-RPC, requests by id, diagnostics noticed."""

    def __init__(self, process):
        self.process = process
        self.input = process.stdout
        self.output = process.stdin
        self.waiting = {}
        self.diagnostics = {}
        # How many times the server has published diagnostics: each is a compilation it rebuilt.
        self.published = 0
        # Why no more is read, once nothing is: nobody waits for an answer then.
        self.ended = None
        self.lock = threading.Lock()
        self.next = 0
        threading.Thread(target=self.read, daemon=True).start()

    def read(self):
        try:
            self.read_messages()
            try:
                why = f"the server ended with exit code {self.process.wait(5)}"
            except subprocess.TimeoutExpired:
                why = "the server closed its output"
        except Exception as error:
            why = f"the server's output could not be read: {error!r}"
        with self.lock:
            self.ended = why
            for slot in self.waiting.values():
                slot["error"] = why
                slot["done"].set()

    def read_messages(self):
        """Takes the server's messages until its output closes."""
        while True:
            length = 0
            while True:
                line = self.input.readline()
                if not line:
                    return
                line = line.decode("ascii").rstrip("\r\n")
                if not line:
                    break
                if line.lower().startswith("content-length:"):
                    length = int(line[len("Content-Length:"):].strip())
            # The pipe is unbuffered: a read gives what has arrived, which
            # for a long message (a completion's list) is less than all of it.
            body = b""
            while len(body) < length:
                part = self.input.read(length - len(body))
                if not part:
                    return
                body += part
            message = json.loads(body)
            if "id" in message and "method" not in message:
                with self.lock:
                    slot = self.waiting.pop(message["id"], None)
                if slot is not None:
                    if "error" in message:
                        slot["error"] = json.dumps(message["error"])
                    else:
                        slot["result"] = message.get("result")
                    slot["done"].set()
            elif message.get("method") == "textDocument/publishDiagnostics":
                parameters = message["params"]
                with self.lock:
                    self.diagnostics[parameters["uri"]] = len(parameters["diagnostics"])
                    self.published += 1

    def write(self, message):
        body = json.dumps(message, separators=(",", ":")).encode("utf-8")
        try:
            with self.lock:
                self.output.write(f"Content-Length: {len(body)}\r\n\r\n".encode("ascii") + body)
                self.output.flush()
        except OSError as error:
            # Its input is closed: what reads its output says why, in a moment.
            deadline = time.monotonic() + 10
            while self.ended is None and time.monotonic() < deadline:
                time.sleep(0.02)
            raise RuntimeError(f"{message['method']}: {self.ended or error}") from error

    def request(self, method, parameters):
        slot = {"done": threading.Event(), "result": None, "error": None}
        with self.lock:
            if self.ended is not None:
                raise RuntimeError(f"{method}: {self.ended}")
            self.next += 1
            id = self.next
            self.waiting[id] = slot
        self.write({"jsonrpc": "2.0", "id": id, "method": method, "params": parameters})
        if not slot["done"].wait(WAIT):
            raise RuntimeError(f"{method}: no answer in {WAIT} s")
        if slot["error"] is not None:
            raise RuntimeError(f"{method}: {slot['error']}")
        return slot["result"]

    def notify(self, method, parameters):
        self.write({"jsonrpc": "2.0", "method": method, "params": parameters})

    def diagnostics_of(self, uri):
        deadline = time.monotonic() + WAIT
        while time.monotonic() < deadline:
            with self.lock:
                if uri in self.diagnostics:
                    return self.diagnostics[uri]
                if self.ended is not None:
                    raise RuntimeError(f"no diagnostics for {uri}: {self.ended}")
            time.sleep(0.02)
        with self.lock:
            published = sorted(self.diagnostics)[:5]
        raise RuntimeError(f"no diagnostics for {uri} in {WAIT} s; published for: {published}")


def forward(stream):
    for line in stream:
        line = line.decode("utf-8", "replace").rstrip("\r\n")
        if line:
            print(line, file=sys.stderr, flush=True)


def insert(client, uri, version, text, at, typed):
    """`typed` inserted at `at`, as the editor tells the server; the text after."""
    where = position(text, at)
    client.notify("textDocument/didChange", {
        "textDocument": {"uri": uri, "version": version},
        "contentChanges": [{"range": {"start": where, "end": dict(where)}, "text": typed}],
    })
    return text[:at] + typed + text[at:]


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--files", type=count, default=180, help="how many files the project has, of about a thousand lines each")
    parser.add_argument("--sites", type=count, default=24, help="how many statements are typed")
    parser.add_argument("--asks", type=count, default=40, help="how many hovers, and how many references, are asked for")
    parser.add_argument("--pause", type=seconds, default=1.5, help="the seconds after each of these")
    parser.add_argument("--seed", type=int, default=1, help="of the pauses between the keys")
    parser.add_argument("--keep", action="store_true", help="leave the project, which is else removed however the run ends")
    parser.add_argument("--server", metavar="<sable>", help="the compiler whose server is measured")
    options = parser.parse_args(arguments)
    server_path = options.server or sable_executable.sable("Release")

    root = pathlib.Path(tempfile.gettempdir()) / "sable-lsp-bench" / uuid.uuid4().hex
    server = None
    try:
        lines = generate(root, options.files)
        print(f"project: {options.files} files, {lines:,} lines, in {root}", flush=True)
        server = subprocess.Popen([server_path, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, bufsize=0)
        return measure(server, root, options)
    finally:
        if server is not None:
            server.kill()
            server.wait()
        if not options.keep:
            shutil.rmtree(root, ignore_errors=True)
            if root.exists():
                print(f"lsp-bench: could not remove all of {root}", file=sys.stderr, flush=True)


def measure(server, root, options):
    """Measures the server, and the exit code."""
    files, sites, asks, pause = options.files, options.sites, options.asks, options.pause
    threading.Thread(target=forward, args=(server.stderr,), daemon=True).start()

    client = Client(server)
    started = time.perf_counter()
    client.request("initialize", {"processId": os.getpid(), "rootUri": root.as_uri(), "capabilities": {}})
    client.notify("initialized", {})

    # A file in the middle of the project, open in the editor.
    path = root / f"part{files // 2 // 20:02d}" / f"file{files // 2:03d}.sb"
    uri = path.as_uri()
    text = path.read_text(encoding="utf-8")
    client.notify("textDocument/didOpen", {"textDocument": {"uri": uri, "languageId": "sable", "version": 1, "text": text}})
    first = client.diagnostics_of(uri)
    published_before = client.published
    print(f"first diagnostics: {(time.perf_counter() - started) * 1000:.0f} ms after start ({first} in the open file)", flush=True)

    # Statements typed into function bodies: a member access, a call, locals.
    random = Random(options.seed)
    version = 1
    every, after_dot = [], []
    empty = missing = 0
    wrong = []
    if first:
        wrong.append(f"{first} diagnostics in the open file before the first edit, of a project that has none")
    bodies = len(body_starts(text))
    for site in range(sites + 1):
        warm_up = site == 0

        # Re-find the place: earlier sites made the text longer.
        at = body_starts(text)[(site * 7919) % bodies]
        statement = f"let probe{site} = other.total(mine + theirs)\n        "
        for i, typed in enumerate(statement):
            version += 1
            text = insert(client, uri, version, text, at + i, typed)
            if typed.isspace():
                continue

            caret = position(text, at + i + 1)
            timer = time.perf_counter()
            result = client.request("textDocument/completion", {"textDocument": {"uri": uri}, "position": caret})
            elapsed = (time.perf_counter() - timer) * 1000

            items = result.get("items") if isinstance(result, dict) else result
            labels = [item["label"] for item in items or []]
            if not labels:
                empty += 1

            dot = statement[:i + 1].endswith("other.")
            name = expected(statement, i + 1)
            if name is not None and name not in labels:
                missing += 1
                if missing == 1:
                    wrong.append(f"a completion after '{statement[:i + 1]}' lacks '{name}'")

            if not warm_up:
                every.append(elapsed)
                if dot:
                    after_dot.append(elapsed)

            # Typing speed: 40 to 120 ms between keys.
            time.sleep((40 + random.next(80)) / 1000)

        # A pause: long enough for the server to rebuild in the background,
        # which the next site's first keystrokes then race.
        time.sleep((400 + random.next(600)) / 1000)

    print()
    print(f"completion, {len(every)} requests after a warm-up site ({empty} empty, {missing} missing the name being typed),")
    print(f"while the server rebuilt its compilation {client.published - published_before} times in the background:")
    report("all", every)
    report("after-dot", after_dot)

    # A hover right after an edit, in the member after the edited one: like a
    # completion, it is answered from the newest compilation there is.
    hovers = []
    unsaid = 0
    for i in range(asks):
        at = body_starts(text)[i % (bodies - 1)]
        version += 1
        text = insert(client, uri, version, text, at, " ")
        timer = time.perf_counter()
        result = client.request("textDocument/hover", {"textDocument": {"uri": uri}, "position": position(text, text.find("other.total(2)", at) + 7)})
        hovers.append((time.perf_counter() - timer) * 1000)
        if not says(result, "total"):
            unsaid += 1
        time.sleep(pause)

    if unsaid:
        wrong.append(f"{unsaid} of {asks} hovers over 'total' do not say what it is")

    print("hover just after an edit:")
    report("hover", hovers)

    # References right after an edit inside a body: every file's uses of a
    # method, which the previous compilation can find while the edit changed
    # no declaration.
    references = []
    found = 0
    unfound = 0
    for i in range(asks):
        at = body_starts(text)[(i + asks) % (bodies - 1)]
        version += 1
        text = insert(client, uri, version, text, at, " ")
        timer = time.perf_counter()
        result = client.request("textDocument/references", {
            "textDocument": {"uri": uri},
            "position": position(text, text.find("other.total(2)", at) + 7),
            "context": {"includeDeclaration": True},
        })
        references.append((time.perf_counter() - timer) * 1000)
        found = len(result or [])
        if not found:
            unfound += 1
        time.sleep(pause)

    if unfound:
        wrong.append(f"{unfound} of {asks} references to 'total' found nothing")

    print(f"references just after an edit ({found} found; {', '.join(f'{r:.0f}' for r in references)} ms):")
    report("references", references)
    sys.stdout.flush()

    client.request("shutdown", None)
    client.notify("exit", None)
    try:
        server.wait(WAIT)
    except subprocess.TimeoutExpired:
        raise RuntimeError(f"the server did not exit in {WAIT} s after 'exit'")

    if wrong:
        print("lsp-bench: the server's answers are wrong, so its times say nothing: " + "; ".join(wrong), file=sys.stderr, flush=True)
        return 2

    return 0 if every and percentile(every, 95) < 50 else 1


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception:
        # Told apart from a p95 over the target (1), which a caller may
        # take as a measure (tools/selfhost/baseline.py).
        traceback.print_exc()
        sys.exit(2)
