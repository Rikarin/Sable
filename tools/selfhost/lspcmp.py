#!/usr/bin/env python3
"""Drives the C# language server and the one in Sable through the same
scripted sessions and compares their answers, byte for byte (#496).

    python -I tools/selfhost/lspcmp.py --reference <sable.exe> --port <sable.exe>
        [--positions N] [--files N] [--jobs N] [--folder DIR] [path...]

Run from the repository root. Each path (a .sb file or a directory; by
default examples/ and a few of lib/'s files) is opened alone in both servers,
started with no workspace folder and the lints off (on with --lints), and
asked the same requests: the outline, folding, selection ranges, semantic
tokens, the pulled diagnostics, code lenses (the first few resolved),
document links and formatting (whole, the first lines, on the last '}') of
the file, its inlay hints (whole, and the first lines), the code actions of
each diagnostic the C# reported and the file's source.fixAll; and, at N
names spread over it, hover, definition, declaration, type definition,
implementation, references, highlights, prepare-rename, and the call and
type hierarchies (prepared, then the incoming and outgoing calls, the
supertypes and subtypes of the C#'s items); and where it has diagnostics,
the 'sable.fixAll' command and the edit it sends. Completion is asked
first: after dots, a name's first letter, on import lines (and, after the
edit, whole names, which the library's index answers too), the first
items of each list resolved, and signature help after the '(' of calls.
Then the file is edited — a line added at its top, sent as an incremental
change — and the file's requests are asked again, against the reparsed
text, completion first, which the port answers from a speculative model
of the member over the older compilation. A workspace/symbol query ends the session, and 'shutdown' and 'exit' with
standard input left open, after which each server must have ended.

With --folder, the servers are started with that folder as the workspace
folder (its packages read, each file compiled with its package's features,
dependencies and [lints]) and say they show work done progress; each
session waits for the folder to be loaded (a workspace/symbol, which waits
for it), and ends by saying a manifest of the folder changed and comparing
the progress each server reports of reading the packages again. The
sessions then run one at a time: servers resolving the same folder at once
race on its target/resolution.txt.

Each answer is compared as the JSON text it was sent as: the result, or
the error's code and message. A method the port refuses as not ported is
counted apart, not as a difference. What differs is printed, the first
few in full.
"""

import argparse
import json
import os
import queue
import re
import subprocess
import sys
import threading
import time
from concurrent.futures import ThreadPoolExecutor

NAME = re.compile(r"[A-Za-z_][A-Za-z0-9_]*")


class Server:
    """One language server, spoken to over its standard input and output."""

    def __init__(self, exe, root):
        self.process = subprocess.Popen(
            [exe, "lsp", "--stdio"], cwd=root, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        self.messages = queue.Queue()
        self.log = []
        self.next = 1
        self.edits = []
        self.progress = []
        threading.Thread(target=self.read, daemon=True).start()
        threading.Thread(target=self.drain, daemon=True).start()

    def drain(self):
        for line in self.process.stderr:
            self.log.append(line.decode("utf-8", "replace").rstrip())

    def read(self):
        stream = self.process.stdout
        while True:
            length = -1
            while True:
                line = stream.readline()
                if not line:
                    self.messages.put(None)
                    return
                line = line.strip()
                if not line:
                    if length >= 0:
                        break
                    continue
                name, _, value = line.partition(b":")
                if name.strip().lower() == b"content-length":
                    length = int(value.strip())
            body = stream.read(length)
            self.messages.put(body.decode("utf-8"))

    def send(self, message):
        body = json.dumps(message, ensure_ascii=False).encode("utf-8")
        self.process.stdin.write(b"Content-Length: %d\r\n\r\n" % len(body) + body)
        self.process.stdin.flush()

    def notify(self, method, params):
        self.send({"jsonrpc": "2.0", "method": method, "params": params})

    timeout = 300

    def request(self, method, params, timeout=None):
        """The response's text as the server wrote it, or None if none came."""
        id = self.next
        self.next += 1
        self.send({"jsonrpc": "2.0", "id": id, "method": method, "params": params})
        deadline = time.monotonic() + (timeout or Server.timeout)
        while True:
            left = deadline - time.monotonic()
            if left <= 0:
                return None
            try:
                text = self.messages.get(timeout=left)
            except queue.Empty:
                return None
            if text is None:
                return None
            message = json.loads(text)
            if message.get("id") == id and "method" not in message:
                return text
            if message.get("method") in ("$/progress", "window/workDoneProgress/create"):
                # Work done progress, kept as its method and parameters.
                self.progress.append(json.dumps({"method": message["method"], "params": message.get("params")}, ensure_ascii=False))
            if "method" in message and "id" in message:
                # A request of the server's: an edit is kept, as its text
                # less the id, and said to be applied; any other is
                # answered with nothing.
                if message["method"] == "workspace/applyEdit":
                    start = text.find('"method":')
                    self.edits.append(text[start:] if start >= 0 else text)
                    self.send({"jsonrpc": "2.0", "id": message["id"], "result": {"applied": True}})
                else:
                    self.send({"jsonrpc": "2.0", "id": message["id"], "result": None})

    def close(self):
        """How the server ended after 'shutdown' and 'exit', its standard
        input still open: its exit code, or a word on why there is none."""
        try:
            self.request("shutdown", None, timeout=30)
            self.notify("exit", None)
            return f"exit {self.process.wait(timeout=30)}"
        except subprocess.TimeoutExpired:
            self.process.kill()
            return "still running 30 s after 'exit'"
        except Exception as e:
            self.process.kill()
            return f"failed: {e}"


def answer(text):
    """What a response says, its id left out: the result's or the error's JSON text."""
    if text is None:
        return "<no response>"
    # The id is the first member either server writes: cut it out as text,
    # so the rest is compared as it was written.
    message = json.loads(text)
    if "error" in message:
        return "error " + json.dumps(message["error"], ensure_ascii=False)
    start = text.find('"result":')
    return text[start + len('"result":'):-1] if start >= 0 else text


def utf16_position(text, offset):
    """The LSP position of a character offset of text."""
    line = text.count("\n", 0, offset)
    start = text.rfind("\n", 0, offset) + 1
    character = sum(2 if ord(c) > 0xFFFF else 1 for c in text[start:offset])
    return {"line": line, "character": character}


def uri_of(path):
    full = os.path.abspath(path).replace("\\", "/")
    if not full.startswith("/"):
        full = "/" + full
    return "file://" + full


def sources(paths):
    for path in paths:
        if os.path.isdir(path):
            for directory, names, files in os.walk(path):
                names[:] = sorted(n for n in names if n not in ("generators", "expected", "target", "bin", "obj"))
                for name in sorted(files):
                    if name.endswith(".sb") and name not in ("package.sb", "workspace.sb"):
                        yield os.path.join(directory, name)
        elif path.endswith(".sb") and os.path.isfile(path):
            yield path
        else:
            print(f"lspcmp: no file {path}", file=sys.stderr)


class Comparison:
    def __init__(self, shown):
        self.same = {}
        self.different = {}
        self.refused = {}
        self.shown = shown
        self.printed = 0
        self.lock = threading.Lock()

    def check(self, where, method, reference, port):
        with self.lock:
            self.record(where, method, reference, port)

    def record(self, where, method, reference, port):
        a, b = answer(reference), answer(port)
        if a == b:
            self.same[method] = self.same.get(method, 0) + 1
            return
        if b.startswith("error ") and "is not ported to the compiler in Sable yet" in b:
            self.refused[method] = self.refused.get(method, 0) + 1
            return
        self.different[method] = self.different.get(method, 0) + 1
        if self.printed < self.shown:
            self.printed += 1
            print(f"DIFF {where} {method}\n  C#:   {a[:600]}\n  port: {b[:600]}", flush=True)


def spread(offsets, count):
    step = max(1, len(offsets) // count) if offsets else 1
    return offsets[::step][:count]


def completion_requests(servers, comparison, path, uri, text, positions, names, whole):
    """Completion where an editor asks it — after a dot, a name's first
    letter, an import line's name, and with 'whole' a whole name — each
    list's first items resolved; and signature help just inside calls."""
    dots = [i + 1 for i in range(1, len(text) - 1)
            if text[i] == "." and (text[i - 1].isalnum() or text[i - 1] in "_)") and text[i + 1] != "."]
    calls = [i + 1 for i in range(1, len(text)) if text[i] == "(" and (text[i - 1].isalnum() or text[i - 1] == "_")]
    imports = [m.end() for m in re.finditer(r"(?m)^[ 	]*(?:public[ 	]+)?import[ 	]+[A-Za-z0-9_.]*", text)]
    at = [(o, "dot") for o in spread(dots, max(1, positions // 2))]
    at += [(o + 1, "letter") for o in spread(names, positions)]
    at += [(o, "import") for o in imports[:2]]
    if whole:
        at += [(m.end(), "name") for m in (NAME.match(text, o) for o in spread(names, max(1, positions // 2))) if m]
    for offset, what in at:
        params = {"textDocument": {"uri": uri}, "position": utf16_position(text, offset), "context": {"triggerKind": 1}}
        p = params["position"]
        where = f"{path}:{p['line'] + 1}:{p['character'] + 1} ({what})"
        answers = [server.request("textDocument/completion", params) for server in servers]
        comparison.check(where, "textDocument/completion", answers[0], answers[1])
        if answers[0] is None:
            continue
        result = json.loads(answers[0]).get("result") or {}
        for item in [i for i in result.get("items") or [] if "data" in i][:2]:
            resolved = [server.request("completionItem/resolve", item) for server in servers]
            comparison.check(f"{where} {item['label']}", "completionItem/resolve", resolved[0], resolved[1])
    for offset in spread(calls, max(1, positions // 2)):
        params = {"textDocument": {"uri": uri}, "position": utf16_position(text, offset)}
        p = params["position"]
        answers = [server.request("textDocument/signatureHelp", params) for server in servers]
        comparison.check(f"{path}:{p['line'] + 1}:{p['character'] + 1}", "textDocument/signatureHelp", answers[0], answers[1])


def file_requests(servers, comparison, path, uri, text, positions, actions, whole=False):
    names = [m.start() for m in NAME.finditer(text)]
    completion_requests(servers, comparison, path, uri, text, positions, names, whole)
    document = {"textDocument": {"uri": uri}}
    asked = [
        ("textDocument/documentSymbol", document),
        ("textDocument/foldingRange", document),
        ("textDocument/semanticTokens/full", document),
        ("textDocument/diagnostic", document),
        ("textDocument/codeLens", document),
        ("textDocument/documentLink", document),
        ("textDocument/inlayHint", dict(document, range={"start": {"line": 0, "character": 0}, "end": {"line": 100000, "character": 0}})),
        ("textDocument/inlayHint", dict(document, range={"start": {"line": 0, "character": 0}, "end": {"line": 20, "character": 0}})),
        ("textDocument/formatting", dict(document, options={"tabSize": 4, "insertSpaces": True})),
        ("textDocument/rangeFormatting", dict(document, range={"start": {"line": 0, "character": 0}, "end": {"line": 20, "character": 0}},
                                              options={"tabSize": 4, "insertSpaces": True})),
    ]
    brace = text.rfind("}")
    if brace >= 0:
        asked.append(("textDocument/onTypeFormatting", dict(document, position=utf16_position(text, brace + 1), ch="}",
                                                            options={"tabSize": 4, "insertSpaces": True})))

    step = max(1, len(names) // positions) if names else 1
    chosen = names[::step][:positions]
    asked.append(("textDocument/selectionRange", {"textDocument": {"uri": uri}, "positions": [utf16_position(text, o) for o in chosen[:8]]}))
    for offset in chosen:
        at = {"textDocument": {"uri": uri}, "position": utf16_position(text, offset)}
        for method in ("textDocument/hover", "textDocument/definition", "textDocument/declaration", "textDocument/typeDefinition",
                       "textDocument/implementation", "textDocument/documentHighlight", "textDocument/prepareRename",
                       "textDocument/prepareCallHierarchy", "textDocument/prepareTypeHierarchy"):
            asked.append((method, at))
        asked.append(("textDocument/references", dict(at, context={"includeDeclaration": True})))

    diagnostics = []
    for method, params in asked:
        where = f"{path}"
        if "position" in params:
            p = params["position"]
            where += f":{p['line'] + 1}:{p['character'] + 1}"
        answers = [server.request(method, params) for server in servers]
        comparison.check(where, method, answers[0], answers[1])
        if method == "textDocument/diagnostic" and answers[0] is not None:
            diagnostics = (json.loads(answers[0]).get("result") or {}).get("items") or []
        # The C#'s hierarchy items, asked for what is above and below them.
        followUps = {"textDocument/prepareCallHierarchy": ("callHierarchy/incomingCalls", "callHierarchy/outgoingCalls"),
                     "textDocument/prepareTypeHierarchy": ("typeHierarchy/supertypes", "typeHierarchy/subtypes")}
        if method in followUps and answers[0] is not None:
            for item in (json.loads(answers[0]).get("result") or [])[:1]:
                for follow in followUps[method]:
                    replies = [server.request(follow, {"item": item}) for server in servers]
                    comparison.check(where, follow, replies[0], replies[1])
        if method == "textDocument/codeLens" and answers[0] is not None:
            # The first few lenses the C# gave, resolved.
            for lens in (json.loads(answers[0]).get("result") or [])[:4]:
                resolved = [server.request("codeLens/resolve", lens) for server in servers]
                comparison.check(f"{where}:{lens['range']['start']['line'] + 1}", "codeLens/resolve", resolved[0], resolved[1])

    # The code actions of what the C# reported: each diagnostic's quick
    # fixes, then the whole file's source.fixAll.
    for item in diagnostics[:actions]:
        params = {"textDocument": {"uri": uri}, "range": item["range"], "context": {"diagnostics": [item]}}
        where = f"{path}:{item['range']['start']['line'] + 1}:{item['range']['start']['character'] + 1} {item.get('code')}"
        answers = [server.request("textDocument/codeAction", params) for server in servers]
        comparison.check(where, "textDocument/codeAction", answers[0], answers[1])
    if diagnostics:
        params = {"textDocument": {"uri": uri}, "range": {"start": {"line": 0, "character": 0}, "end": {"line": 0, "character": 0}},
                  "context": {"diagnostics": [], "only": ["source.fixAll"]}}
        answers = [server.request("textDocument/codeAction", params) for server in servers]
        comparison.check(path + " source.fixAll", "textDocument/codeAction", answers[0], answers[1])

        # The same fixes as a command, and the edit it asks the client to make.
        params = {"command": "sable.fixAll", "arguments": [uri]}
        for server in servers:
            server.edits = []
        answers = [server.request("workspace/executeCommand", params) for server in servers]
        comparison.check(path + " sable.fixAll", "workspace/executeCommand", answers[0], answers[1])
        edits = [json.dumps(server.edits, ensure_ascii=False) for server in servers]
        comparison.check(path + " sable.fixAll", "workspace/applyEdit", json.dumps({"result": edits[0]}), json.dumps({"result": edits[1]}))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--reference", required=True, help="the C# driver")
    parser.add_argument("--port", required=True, help="the compiler in Sable")
    parser.add_argument("--positions", type=int, default=12, help="names asked about per file")
    parser.add_argument("--files", type=int, default=0, help="at most this many files (0: all)")
    parser.add_argument("--timeout", type=int, default=900, help="seconds a request may take (the first diagnostics of a file lower it to SIL)")
    parser.add_argument("--jobs", type=int, default=1, help="sessions run at once, two servers each")
    parser.add_argument("--shown", type=int, default=20, help="differences printed in full")
    parser.add_argument("--lints", action="store_true", help="start the servers with the lints on")
    parser.add_argument("--actions", type=int, default=20, help="diagnostics asked for their code actions per file")
    parser.add_argument("--folder", help="the workspace folder the servers are started with (its packages read)")
    parser.add_argument("paths", nargs="*")
    arguments = parser.parse_args()

    root = os.getcwd()
    Server.timeout = arguments.timeout
    arguments.reference = os.path.abspath(arguments.reference)
    arguments.port = os.path.abspath(arguments.port)
    paths = arguments.paths or ["examples", "lib/Sable.Core/Int.sb", "lib/Sable.Core/Optional.sb", "lib/Sable.Text/TextBuilder.sb"]
    files = list(sources(paths))
    if arguments.files:
        files = files[:arguments.files]

    comparison = Comparison(arguments.shown)
    started = time.monotonic()
    done = [0]

    def session(path):
        with open(path, encoding="utf-8", newline="") as f:
            text = f.read()
        uri = uri_of(path)
        servers = [Server(arguments.reference, root), Server(arguments.port, root)]
        try:
            initialize = {"processId": None, "rootUri": None, "capabilities": {}, "initializationOptions": {"lints": arguments.lints}}
            if arguments.folder:
                initialize["workspaceFolders"] = [{"uri": uri_of(arguments.folder), "name": os.path.basename(arguments.folder)}]
                initialize["capabilities"] = {"window": {"workDoneProgress": True}}
            replies = [server.request("initialize", initialize, timeout=60) for server in servers]
            comparison.check(path, "initialize", replies[0], replies[1])
            for server in servers:
                server.notify("initialized", {})
            if arguments.folder:
                # Waits for the folder to be read: a workspace/symbol waits for it.
                replies = [server.request("workspace/symbol", {"query": ""}) for server in servers]
                comparison.check(path + " (loaded)", "workspace/symbol", replies[0], replies[1])
            for server in servers:
                server.notify("textDocument/didOpen", {"textDocument": {"uri": uri, "languageId": "sable", "version": 1, "text": text}})

            file_requests(servers, comparison, path, uri, text, arguments.positions, arguments.actions)

            # An edit: a line added at the top, as an incremental change.
            added = "// edited\n"
            change = {"textDocument": {"uri": uri, "version": 2},
                      "contentChanges": [{"range": {"start": {"line": 0, "character": 0}, "end": {"line": 0, "character": 0}}, "text": added}]}
            for server in servers:
                server.notify("textDocument/didChange", change)
            file_requests(servers, comparison, path + " (edited)", uri, added + text, max(1, arguments.positions // 3), arguments.actions, whole=True)

            replies = [server.request("workspace/symbol", {"query": os.path.basename(path)[:2]}) for server in servers]
            comparison.check(path, "workspace/symbol", replies[0], replies[1])

            if arguments.folder:
                # A manifest changed: the packages are read again, the
                # reading shown as progress, which ends once it is over.
                manifest = next((os.path.join(arguments.folder, n) for n in ("package.sb", "workspace.sb", "sable.toml")
                                 if os.path.isfile(os.path.join(arguments.folder, n))), None)
                if manifest:
                    for server in servers:
                        server.progress = []
                        server.notify("workspace/didChangeWatchedFiles", {"changes": [{"uri": uri_of(manifest), "type": 2}]})
                    for server in servers:
                        for _ in range(50):
                            server.request("workspace/symbol", {"query": "\u0000"})
                            if any('"kind": "end"' in p for p in server.progress):
                                break
                            time.sleep(0.1)
                    progress = [json.dumps(server.progress, ensure_ascii=False) for server in servers]
                    comparison.check(path + " (manifest changed)", "$/progress", json.dumps({"result": progress[0]}), json.dumps({"result": progress[1]}))
        finally:
            ends = [server.close() for server in servers]
            comparison.check(path, "exit", json.dumps({"result": ends[0]}), json.dumps({"result": ends[1]}))
        with comparison.lock:
            done[0] += 1
            print(f"[{done[0]}/{len(files)}] {path}", flush=True)

    jobs = 1 if arguments.folder else max(1, arguments.jobs)
    with ThreadPoolExecutor(max_workers=jobs) as pool:
        for _ in pool.map(session, files):
            pass

    print()
    methods = sorted(set(comparison.same) | set(comparison.different) | set(comparison.refused))
    print(f"{'method':40} {'same':>6} {'diff':>6} {'refused':>8}")
    for method in methods:
        print(f"{method:40} {comparison.same.get(method, 0):6} {comparison.different.get(method, 0):6} {comparison.refused.get(method, 0):8}")
    total_same = sum(comparison.same.values())
    total_different = sum(comparison.different.values())
    print(f"\n{len(files)} file(s), {total_same} answer(s) the same, {total_different} different, "
          f"{sum(comparison.refused.values())} refused as not ported, in {time.monotonic() - started:.0f} s")
    return 1 if total_different else 0


if __name__ == "__main__":
    sys.exit(main())
