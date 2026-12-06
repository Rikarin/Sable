#!/usr/bin/env python3
"""Holds the port's package commands that reach a registry to the C#'s (#496).

    python -I tools/selfhost/netpkgcmp.py --candidate <sable> [--reference <sable>] [--keep-going] [--show] [<case>...]

Writes each case's packages twice, in directories of the same shape, and
runs the same command sequence in them with the reference compiler and with
the candidate: `sable new`, `init`, `add`, `remove`, `update`, `publish`,
`yank`, `vendor`, `search`, `owner`, `login`, `logout`, `registry token`
and `registry serve`, builds of what they fetched, and `--offline`. Each
side has a $SABLE_HOME and a directory registry ($SABLE_REGISTRY) of its
own; a case may serve a registry over HTTP on loopback, with the compiler
under test. Nothing reaches the Internet.

Compared: each command's standard output, standard error and exit status;
then the files every step leaves: the case's own (manifests edited,
sable.lock, vendor/, scaffolds, byte for byte), the registry's (index,
archives, tokens), and $SABLE_HOME's cache and credentials. Normalised
only: the case's directories (<root>, <home>, <registry>), the port a
served registry listens at, times, and what is random by design: the
publishing keys and their signatures (base64 of 80 characters or more),
tokens (sbl_...) and their hashes.

Run from the repository root. Exits 0 when the two agree on every case, 1
on a difference, 2 on bad usage.
"""

import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def package_sb(name, version="0.1.0", dependencies="[]", rest=""):
    return f'import Sable.Build\n\nlet manifest = Package {{\n    name: "{name}",\n    version: "{version}",\n    edition: 2027,\n    dependencies: {dependencies},\n{rest}}}\n'


def toml(name, version="0.1.0", rest=""):
    return f'[package]\nname = "{name}"\nversion = "{version}"\n{rest}'


MYLIB = {
    "mylib/package.sb": package_sb("mylib", rest='    description: "Numbers, doubled",\n    keywords: ["math"],\n'),
    "mylib/src/lib.sb": "module Mylib\n\n/// Twice the number.\npublic fn double(_ x: Int) -> Int {\n    return x + x\n}\n",
    "mylib/README.md": "# mylib\n",
}
MYLIB2 = {
    "mylib2/package.sb": package_sb("mylib", "0.2.0", rest='    description: "Numbers, doubled",\n'),
    "mylib2/src/lib.sb": "module Mylib\n\n/// Twice the number.\npublic fn double(_ x: Int) -> Int {\n    return 2 * x\n}\n",
}
APP = {
    "app/package.sb": package_sb("app"),
    "app/src/main.sb": 'module App\n\nimport Mylib\n\nfn main() {\n    print("\\(double(21))")\n}\n',
}
BROKEN = {
    "broken/package.sb": package_sb("broken"),
    "broken/src/lib.sb": "module Broken\n\npublic fn f() -> Int {\n    return \"no\"\n}\n",
}

PUBLISH = ["publish", "--no-verify", "--allow-dirty", "--allow-untagged"]

CASES = {}


def case(name, files, steps):
    CASES[name] = (files, steps)


case("new", {"keep.txt": ""}, [
    (".", ["new", "hello"]),
    (".", ["new", "mylib", "--lib"]),
    (".", ["new", "acme/tool"]),
    (".", ["new", "hello"]),
    (".", ["new", "Bad_Name"]),
    (".", ["new"]),
    (".", ["new", "a", "b"]),
    (".", ["new", "--frob"]),
    ("hello", ["build"]),
])

case("init", {"My Project.2/keep.txt": "", "lib-dir/keep.txt": "", "9lives/keep.txt": "", "has/sable.toml": toml("has")}, [
    ("My Project.2", ["init"]),
    ("lib-dir", ["init", "--lib", "--name", "thing"]),
    ("9lives", ["init"]),
    ("has", ["init"]),
    ("My Project.2", ["init", "--frob"]),
    ("My Project.2", ["init"]),
])

case("new-in-workspace", {
    "ws/workspace.sb": 'import Sable.Build\n\nlet workspace = Workspace {\n    members: [\n        "one", // the first\n    ],\n}\n',
    "ws/one/package.sb": package_sb("one"),
    "ws/one/src/lib.sb": "module One\n",
    "flat/workspace.sb": 'import Sable.Build\n\nlet workspace = Workspace { members: ["a"] }\n',
    "flat/a/package.sb": package_sb("a"),
    "flat/a/src/lib.sb": "module A\n",
    "empty/workspace.sb": 'import Sable.Build\n\nlet workspace = Workspace {\n    members: [],\n}\n',
    "computed/workspace.sb": 'import Sable.Build\n\nfn all() -> String[>..] => ["x"]\n\nlet workspace = Workspace {\n    members: all(),\n}\n',
    "computed/x/package.sb": package_sb("x"),
    "computed/x/src/lib.sb": "module X\n",
    "tw/sable.toml": '[workspace]\nmembers = [\n    "p",  # first\n]\n',
    "tw/p/sable.toml": toml("p"),
    "tw/p/src/lib.sb": "module P\n",
    "tw2/sable.toml": '[workspace]\nresolver = "2"\n',
}, [
    ("ws", ["new", "two"]),
    ("ws", ["new", "three", "--lib"]),
    ("flat", ["new", "b"]),
    ("empty", ["new", "first"]),
    ("computed", ["new", "y"]),
    ("tw", ["new", "q"]),
    ("tw2", ["new", "r"]),
    ("ws", ["tree"]),
])

case("publish", {**MYLIB, **MYLIB2, **BROKEN,
                 "private/package.sb": package_sb("private", rest="    publish: false,\n"),
                 "private/src/lib.sb": "module Private\n",
                 "pathdep/package.sb": package_sb("pathdep", dependencies='[.path("mylib", "../mylib")]'),
                 "pathdep/src/lib.sb": "module Pathdep\n",
                 "tested/package.sb": package_sb("tested"),
                 "tested/src/lib.sb": "module Tested\n",
                 "tested/tests/t.sb": "module TestedTests\n"}, [
    ("mylib", ["publish", "--dry-run", "--no-verify", "--allow-dirty", "--allow-untagged"]),
    ("mylib", PUBLISH),
    ("mylib", PUBLISH),
    ("mylib2", ["publish"]),
    ("broken", PUBLISH),
    ("private", PUBLISH),
    ("pathdep", PUBLISH),
    ("tested", ["publish", "--allow-dirty", "--allow-untagged"]),
    ("tested", ["publish", "--no-verify", "--allow-dirty", "--allow-untagged"]),
    ("mylib2", ["publish", "--no-verify", "--allow-dirty"]),
    ("mylib", ["publish", "--frob"]),
    ("mylib", ["search", "mylib"]),
    ("mylib", ["search", "numbers", "--limit", "1"]),
    ("mylib", ["search", "nothing-like-it"]),
    ("mylib", ["search"]),
    ("mylib", ["owner"]),
    ("mylib", ["owner", "mylib", "--list"]),
    ("mylib", ["yank", "mylib@0.1.0"]),
    ("mylib", ["yank", "mylib@0.1.0", "--undo"]),
    ("mylib", ["yank", "mylib@9.9.9"]),
    ("mylib", ["yank", "mylib"]),
    ("mylib", ["owner", "mylib", "--add", "AAAA"]),
])

case("add-remove", {**MYLIB, **MYLIB2, **APP,
                    "tomlapp/sable.toml": toml("tomlapp", rest='\n[dependencies]\n# none yet\n\n[features]\ndefault = []\n'),
                    "tomlapp/src/main.sb": "module Tomlapp\n\nfn main() {}\n",
                    "lined/package.sb": 'import Sable.Build\n\nlet manifest = Package {\n    name: "lined",\n    version: "0.1.0",\n    edition: 2027,\n    dependencies: [\n        .path("other", "../other"), // kept\n    ],\n}\n',
                    "lined/src/lib.sb": "module Lined\n",
                    "other/package.sb": package_sb("other"),
                    "other/src/lib.sb": "module Other\n",
                    "nofield/package.sb": 'import Sable.Build\n\nlet manifest = Package {\n    name: "nofield",\n    version: "0.1.0",\n    edition: 2027\n}\n',
                    "nofield/src/lib.sb": "module Nofield\n"}, [
    ("mylib", PUBLISH),
    ("mylib2", PUBLISH),
    ("app", ["add", "mylib"]),
    ("app", ["run"]),
    ("app", ["add", "mylib@0.1"]),
    ("app", ["add", "mylib@9"]),
    ("app", ["add", "nosuch"]),
    ("app", ["add", "Bad"]),
    ("app", ["add", "other", "--path", "../other", "--dev"]),
    ("app", ["add", "other", "--path", "../mylib"]),
    ("app", ["tree"]),
    ("app", ["remove", "other"]),
    ("app", ["remove", "other"]),
    ("tomlapp", ["add", "mylib@^0.1"]),
    ("tomlapp", ["add", "other", "--path", "../other", "--dev"]),
    ("tomlapp", ["remove", "mylib"]),
    ("lined", ["add", "mylib"]),
    ("lined", ["remove", "other"]),
    ("nofield", ["add", "mylib", "--dev"]),
    ("nofield", ["add", "other", "--path", "../other"]),
    ("app", ["add"]),
    ("app", ["remove"]),
])

case("update-vendor", {**MYLIB, **MYLIB2, **APP}, [
    ("mylib", PUBLISH),
    ("app", ["add", "mylib@>=0.1"]),
    ("mylib2", PUBLISH),
    ("app", ["update", "--frob"]),
    ("app", ["update", "mylib"]),
    ("app", ["update"]),
    ("app", ["vendor"]),
    ("app", ["run"]),
    ("app", ["--offline", "run"]),
    ("app", ["--offline", "add", "other"]),
    ("app", ["vendor", "x"]),
])

case("offline-cache", {**MYLIB, **APP}, [
    ("mylib", PUBLISH),
    ("app", ["add", "mylib"]),
    ("app", ["build"]),
    ("app", ["--offline", "build"]),
    ("app", ["-q", "build"]),
])

case("http", {**MYLIB, **APP,
              "acme/package.sb": package_sb("acme/util"),
              "acme/src/lib.sb": "module AcmeUtil\n",
              "other/package.sb": package_sb("bob/thing"),
              "other/src/lib.sb": "module Thing\n"}, [
    (".", ["registry", "token", "--root", "{served}", "--user", "alice", "--org", "acme", "--reserved"]),
    (".", ["registry", "token", "--root", "{served}", "--user", "Bad Name"]),
    (".", ["registry", "token", "--root", "{served}"]),
    ("serve", None),
    ("mylib", ["search", "mylib", "--registry", "{url}"]),
    ("mylib", ["publish", "--no-verify", "--allow-dirty", "--allow-untagged", "--registry", "{url}"]),
    ("mylib", ["login", "--registry", "{url}", "--token", "sbl_wrong"]),
    ("mylib", ["login", "--registry", "{url}", "--token", "{token}"]),
    ("mylib", ["login", "--registry", "{registry}", "--token", "x"]),
    ("mylib", ["publish", "--no-verify", "--allow-dirty", "--allow-untagged", "--registry", "{url}"]),
    ("acme", ["publish", "--no-verify", "--allow-dirty", "--allow-untagged", "--registry", "{url}"]),
    ("other", ["publish", "--no-verify", "--allow-dirty", "--allow-untagged", "--registry", "{url}"]),
    ("mylib", ["search", "mylib", "--registry", "{url}"]),
    ("mylib", ["owner", "--registry", "{url}"]),
    ("mylib", ["yank", "mylib@0.1.0", "--registry", "{url}"]),
    ("mylib", ["yank", "mylib@0.1.0", "--undo", "--registry", "{url}"]),
    ("mylib", ["owner", "mylib", "--remove", "AAAA", "--registry", "{url}"]),
    ("app", ["add", "mylib", "--registry", "{url}"]),
    ("mylib", ["logout", "--registry", "{url}"]),
    ("mylib", ["logout", "--registry", "{url}"]),
])


def write_case(directory, files):
    for path, text in files.items():
        target = os.path.join(directory, *path.split("/"))
        os.makedirs(os.path.dirname(target), exist_ok=True)
        with open(target, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)


BASE64 = re.compile(r"(?:[A-Za-z0-9/=]|\\u002B|\+){80,}")


def normalise(text, places):
    text = text.replace("\r\n", "\n")
    for directory, name in places:
        for form in (directory, directory.replace("\\", "/"), os.path.realpath(directory), os.path.realpath(directory).replace("\\", "/")):
            text = text.replace(form, name)
    text = re.sub(r"127\.0\.0\.1:[0-9]+", "127.0.0.1:<port>", text)
    text = re.sub(r"in [0-9]+\.[0-9]+s", "in <time>", text)
    text = re.sub(r"(Finished `[^`]*` profile) \[[^\]]*\] target\(s\)", r"\1 target(s)", text)
    text = re.sub(r"sbl_[0-9a-f]{48}", "<token>", text)
    text = re.sub(r'"sha256": "[0-9a-f]{64}"', '"sha256": "<hash>"', text)
    text = BASE64.sub("<base64>", text)
    return text


def snapshot(directory, places, skip=()):
    """Every file under the directory, by relative path: text normalised, other bytes as they are."""
    files = {}
    if not os.path.isdir(directory):
        return files
    for here, dirs, names in os.walk(directory):
        relative = os.path.relpath(here, directory).replace("\\", "/")
        dirs[:] = sorted(d for d in dirs if d not in skip and not (relative == "." and d == "target") and d != "target")
        for name in sorted(names):
            path = os.path.join(here, name)
            key = os.path.normpath(os.path.relpath(path, directory)).replace("\\", "/")
            with open(path, "rb") as f:
                data = f.read()
            if name == ".sable-used":
                files[key] = "<stamp>"
                continue
            try:
                files[key] = normalise(data.decode("utf-8"), places)
            except UnicodeDecodeError:
                files[key] = data
    return files


def kept_in_home(path):
    """What of $SABLE_HOME is compared: fetched packages and credentials, not the build cache
    (keyed by each compiler's own identity), the evaluated manifests or the random key."""
    parts = path.split("/")
    if parts[0] == "manifests" or path == "key":
        return False
    if parts[0] == "cache" and len(parts) > 1 and (re.fullmatch(r"[0-9a-f]{32}", parts[1]) or parts[1] == "library-checked"):
        return False
    return True


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def run_case(compiler, name, workdir):
    files, steps = CASES[name]
    root = os.path.join(workdir, name)
    home = os.path.join(workdir, "home-" + name)
    registry = os.path.join(workdir, "registry-" + name)
    served = os.path.join(workdir, "served-" + name)
    for d in (root, home, registry, served):
        shutil.rmtree(d, ignore_errors=True)
    write_case(root, files)
    os.makedirs(os.path.join(registry, "index"), exist_ok=True)
    places = ((served, "<served>"), (registry, "<registry>"), (home, "<home>"), (root, "<root>"), (workdir, "<work>"))
    environment = dict(os.environ)
    environment["SABLE_HOME"] = home
    environment["SABLE_REGISTRY"] = registry
    environment.pop("SABLE_REFERENCE", None)
    port = free_port()
    values = {"url": f"http://127.0.0.1:{port}/", "served": served, "registry": registry, "token": ""}
    server = None
    outputs = []
    try:
        for directory, arguments in steps:
            if arguments is None:
                server = subprocess.Popen([compiler, "registry", "serve", "--root", served, "--listen", values["url"]],
                                          cwd=root, env=environment, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
                for _ in range(200):
                    try:
                        with socket.create_connection(("127.0.0.1", port), timeout=1):
                            break
                    except OSError:
                        time.sleep(0.1)
                continue
            given = [a.format(**values) for a in arguments]
            cwd = os.path.join(root, *directory.split("/"))
            shown = f"{directory}$ sable {' '.join(normalise(a, places) for a in given)}"
            try:
                done = subprocess.run([compiler, *given], cwd=cwd, env=environment, capture_output=True, timeout=1200)
                out = done.stdout.decode("utf-8", "replace")
                if given[:2] == ["registry", "token"] and done.returncode == 0 and not values["token"]:
                    values["token"] = out.strip()
                outputs.append((shown, done.returncode, normalise(out, places), normalise(done.stderr.decode("utf-8", "replace"), places)))
            except subprocess.TimeoutExpired:
                outputs.append((shown, "timeout", "", ""))
            outputs.append(("files", snapshot(root, places)))
    finally:
        if server is not None:
            server.kill()
            out, err = server.communicate()
            outputs.append(("server", normalise(out.decode("utf-8", "replace"), places), normalise(err.decode("utf-8", "replace"), places)))
    outputs.append(("registry", snapshot(registry, places)))
    outputs.append(("served", snapshot(served, places)))
    outputs.append(("home", {k: v for k, v in snapshot(home, places).items() if kept_in_home(k)}))
    return outputs


def main(argv):
    sys.stdout.reconfigure(encoding="utf-8", errors="backslashreplace")
    reference = os.environ.get("SABLE_REFERENCE", os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable"))
    candidate = None
    keep_going = False
    show = False
    names = []
    i = 0
    while i < len(argv):
        if argv[i] in ("--reference", "--candidate") and i + 1 < len(argv):
            if argv[i] == "--reference":
                reference = argv[i + 1]
            else:
                candidate = argv[i + 1]
            i += 2
        elif argv[i] == "--keep-going":
            keep_going = True
            i += 1
        elif argv[i] == "--show":
            show = True
            i += 1
        elif argv[i].startswith("-"):
            print(__doc__, file=sys.stderr)
            return 2
        else:
            names.append(argv[i])
            i += 1

    if candidate is None or any(name not in CASES for name in names):
        print(__doc__, file=sys.stderr)
        return 2

    reference = os.path.abspath(reference)
    candidate = os.path.abspath(candidate)
    names = names or list(CASES)
    # Inside the repository: the port reads the library from the nearest
    # directory above with lib/Sable.Core (docs/selfhost.md).
    os.makedirs(os.path.join(ROOT, "target"), exist_ok=True)
    scratch = tempfile.mkdtemp(prefix="netpkgcmp-", dir=os.path.join(ROOT, "target"))
    agreed = 0
    differed = []
    for name in names:
        expected = run_case(reference, name, os.path.join(scratch, "reference"))
        actual = run_case(candidate, name, os.path.join(scratch, "candidate"))
        if show:
            for step in expected:
                print(f"  {step!r}", flush=True)
        if expected == actual:
            agreed += 1
            print(f"same: {name}", flush=True)
            continue

        differed.append(name)
        print(f"DIFFERENT: {name}", flush=True)
        for e, a in zip(expected, actual):
            if e != a:
                if e[0] in ("files", "registry", "served", "home") and isinstance(e[1], dict):
                    for key in sorted(set(e[1]) | set(a[1])):
                        if e[1].get(key) != a[1].get(key):
                            print(f"  {e[0]} {key}:\n    reference: {e[1].get(key)!r}\n    candidate: {a[1].get(key)!r}")
                else:
                    print(f"  reference: {e!r}")
                    print(f"  candidate: {a!r}", flush=True)
                if not keep_going:
                    break
        if not keep_going:
            break

    print(f"{agreed} of {len(names)} cases agree" + (f"; differ: {', '.join(differed)}" if differed else ""))
    shutil.rmtree(scratch, ignore_errors=True)
    return 0 if not differed else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
