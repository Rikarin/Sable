#!/usr/bin/env python3
"""Holds 'sable repl', 'debug', 'toolchain', 'target' and 'tool' of the
compiler written in Sable to the C# ones (#496).

    python -I tools/selfhost/cmdcmp.py --candidate <sable> [--reference <sable>] [<scenario>...]

Each scenario is a list of commands run in order, by the reference and then
by the candidate, each time in the same fresh directory (target/cmdcmp/work,
under the repository, where the port finds the library) with SABLE_HOME a
fresh directory beside it; standard output, standard error, exit status and
the files left in the directory are compared, after the names of temporary
directories are normalised. The REPL is given its entries on standard input;
'sable debug' is given, as LLDB, a program that prints its arguments and
exits 3, built from Sable by the reference; a toolchain to install is that
program again. Nothing is fetched from the network.

    --reference <sable>   the compiler held to (default: $SABLE_REFERENCE or
                          the C# driver's Debug build)
    --candidate <sable>   the compiler being made to agree (required)
    --keep <dir>          write each scenario's two transcripts there

Run from the repository root. Exits 0 when the two agree, 1 on a difference,
2 on bad usage.
"""

import os
import re
import shutil
import subprocess
import sys
import tarfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
BASE = os.path.join(ROOT, "target", "cmdcmp")
WORK = os.path.join(BASE, "work")
HOME = os.path.join(BASE, "home")
FIX = os.path.join(BASE, "fixtures")
EXE = ".exe" if os.name == "nt" else ""
ECHO = os.path.join(FIX, "echoargs" + EXE)

ECHO_SOURCE = """module EchoArgs

import Sable.IO

fn main() -> Int {
    let arguments = Environment.arguments()
    for argument in arguments {
        print("[\\(argument)]")
    }

    return 3
}
"""

BAD = 'fn main() { let y: Int = "s" }\n'
DBG = "module Dbg\n\nfn main() {\n    let x = 41\n    print(x + 1)\n}\n"

REPL1 = """let x = 1
x + 2
"hi"
print("a")
let s: String = 5
:foo
:help
import Nope
import Sable.Text
fn f(_ a: Int) -> Int {
    a * 2
}
f(21)
struct P { let a: Int }
P(a: 3)
[1, 2, 3]
:type x + 1
:t "s"
:type
var v = 3
v += 1
v
x
:reset
x
1 +
2
if true {
print("yes")
}
for i in 0..<3 { print(i) }
let (a, b) = (1, "b")
b
none as Int?
3.5
'c'
:quit
after quit
"""

REPL2 = """let a: Int[>..] = []
a[3]
1 / 0
fn r(_ n: Int) -> Int { r(n + 1) + 1 }
r(0)
enum E { case A, B }
E.A
import Sable.Collections
var d = Dictionary<String, Int>()
d["k"] = 1
d["k"]
func nope(
"""


def default_reference():
    if os.environ.get("SABLE_REFERENCE"):
        return os.environ["SABLE_REFERENCE"]
    return os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable" + EXE)


def fixtures(reference):
    shutil.rmtree(FIX, ignore_errors=True)
    os.makedirs(FIX)
    source = os.path.join(FIX, "echoargs.sb")
    with open(source, "w", newline="\n") as f:
        f.write(ECHO_SOURCE)
    subprocess.run([reference, "build", source, "-o", ECHO], check=True, capture_output=True)
    build = os.path.join(FIX, "build2")
    os.makedirs(build)
    shutil.copy(ECHO, os.path.join(build, "sable" + EXE))
    nobuild = os.path.join(FIX, "nobuild")
    os.makedirs(nobuild)
    with open(os.path.join(nobuild, "readme.txt"), "w") as f:
        f.write("x")
    dll = os.path.join(FIX, "dllonly")
    os.makedirs(dll)
    with open(os.path.join(dll, "sable.dll"), "w") as f:
        f.write("x")
    with tarfile.open(os.path.join(FIX, "tc3.tar"), "w") as t:
        t.add(ECHO, arcname="sable-3.0.0/sable" + EXE)
    with tarfile.open(os.path.join(FIX, "tc4.tar.gz"), "w:gz") as t:
        t.add(ECHO, arcname="sable" + EXE)
    with tarfile.open(os.path.join(FIX, "empty.tar"), "w") as t:
        t.add(os.path.join(nobuild, "readme.txt"), arcname="a/readme.txt")
    mirror = os.path.join(FIX, "mirror", "pool", "main", "g", "glibc")
    os.makedirs(mirror)
    for name in ("libc6_2.35-0ubuntu3_amd64.deb", "libc6-dev_2.35-0ubuntu3_amd64.deb"):
        with open(os.path.join(mirror, name), "wb") as f:
            f.write(b"not a deb")


def scenarios():
    s = []
    for command in ["repl", "debug", "toolchain", "target", "tool"]:
        s.append(("help-" + command, None, [([command, "--help"], None, {}), (["help", command], None, {}), ([command, "-h"], None, {})]))
    s.append(("repl1", None, [(["repl"], REPL1, {})]))
    s.append(("repl2", None, [(["repl"], REPL2, {})]))
    s.append(("repl-eof", None, [(["repl"], "let x = 10\n", {}), (["repl"], "", {})]))
    s.append(("repl-usage", None, [
        (["repl", "--bogus"], "", {}), (["repl", "--no-package", "-p", "x"], "", {}),
        (["repl", "-p", "x"], "", {}), (["repl", "--features", "a"], "", {}),
    ]))
    s.append(("repl-package", "package", [
        (["repl"], "import Pkg\ntwice(4)\n", {}), (["repl", "--no-package"], "import Pkg\n1 + 1\n", {}),
        (["repl", "-p", "pkg"], "2\n", {}), (["repl", "-p", "other"], "2\n", {}),
    ]))
    s.append(("repl-bad-package", "bad-package", [(["repl"], "1\n", {})]))
    s.append(("toolchain", None, [
        (["toolchain"], None, {}), (["toolchain", "list"], None, {}), (["toolchain", "bogus"], None, {}),
        (["toolchain", "install", "x.y"], None, {}), (["toolchain", "install", "1.0.0"], None, {}),
        (["toolchain", "uninstall", "1.0.0"], None, {}), (["toolchain", "pin"], None, {}),
        (["toolchain", "pin", "nope"], None, {}),
        (["toolchain", "install", "2.0.0", "--from", os.path.join(FIX, "build2")], None, {}),
        (["toolchain", "install", "2.0.0", "--from", os.path.join(FIX, "build2")], None, {}),
        (["toolchain", "install", "3.0.0", "--from", os.path.join(FIX, "tc3.tar")], None, {}),
        (["toolchain", "install", "4.0.0", "--from", os.path.join(FIX, "tc4.tar.gz")], None, {}),
        (["toolchain", "install", "5.0.0", "--from", os.path.join(FIX, "nobuild")], None, {}),
        (["toolchain", "install", "6.0.0", "--from", os.path.join(FIX, "empty.tar")], None, {}),
        (["toolchain", "install", "7.0.0", "--from", os.path.join(FIX, "missing")], None, {}),
        (["toolchain", "install", "1.0.0-beta.1", "--from", os.path.join(FIX, "build2")], None, {}),
        (["toolchain", "list"], None, {}),
        (["toolchain", "pin", "2.0.0"], None, {}),
        (["repl"], "1\n", {}), (["build", "x.sb"], None, {}), (["toolchain", "list"], None, {}),
        (["target", "list"], None, {}),
        (["repl"], "1\n", {"SABLE_TOOLCHAIN_ACTIVE": "2.0.0"}),
        (["toolchain", "pin", "9.9.9"], None, {}), (["repl"], "1\n", {}),
        (["toolchain", "pin", "0.9.2"], None, {}), (["repl"], "1\n", {}),
        (["toolchain", "uninstall", "3.0.0"], None, {}), (["toolchain", "list"], None, {}),
        (["toolchain", "install", "1.0.0"], None, {"SABLE_RELEASES": os.path.join(FIX, "releases")}),
    ]))
    s.append(("toolchain-default", None, [
        (["toolchain", "default"], None, {}), (["toolchain", "default", "2.0.0"], None, {}),
        (["toolchain", "default", "x/y"], None, {}), (["toolchain", "default", "a", "b"], None, {}),
        (["toolchain", "install", "2.0.0", "--from", os.path.join(FIX, "build2")], None, {}),
        (["toolchain", "default", "2.0.0"], None, {}), (["toolchain", "default"], None, {}),
        (["toolchain", "list"], None, {}), (["toolchain", "uninstall", "2.0.0"], None, {}),
        (["toolchain", "install", "3.0.0", "--from", os.path.join(FIX, "tc3.tar")], None, {}),
        (["toolchain", "install", "5.0.0", "--from", os.path.join(FIX, "dllonly")], None, {}),
        (["toolchain", "default", "5.0.0"], None, {}), (["toolchain", "default", "3.0.0"], None, {}),
        (["toolchain", "list"], None, {}), (["toolchain", "uninstall", "2.0.0"], None, {}),
        (["toolchain", "pin", "2.0.0"], None, {}), (["toolchain", "list"], None, {}),
        (["toolchain", "pin", "3.0.0"], None, {}), (["toolchain", "list"], None, {}),
    ]))
    mirror = {"SABLE_SYSROOT_MIRROR": os.path.join(FIX, "mirror")}
    s.append(("target", "sysroots", [
        (["target"], None, {}), (["target", "list"], None, {}), (["target", "bogus"], None, {}),
        (["target", "add", "nonsense"], None, {}), (["target", "add", "wasm32-wasi"], None, {}),
        (["target", "add", "riscv64-unknown-linux-gnu"], None, {}),
        (["target", "remove", "x86_64-unknown-linux-gnu"], None, {}),
        (["target", "remove", "nonsense"], None, {}),
        (["target", "add", "x86_64-unknown-linux-gnu"], None, mirror),
        (["target", "add", "aarch64-unknown-linux-gnu"], None, mirror),
        (["target", "list"], None, {}),
    ]))
    s.append(("tool", "package", [
        (["tool"], None, {}), (["tool", "list"], None, {}), (["tool", "run", "x"], None, {}),
        (["tool", "run"], None, {}), (["tool", "bogus"], None, {}),
    ]))
    s.append(("tool-no-package", None, [(["tool", "list"], None, {}), (["tool", "run", "x"], None, {})]))
    lldb = {"LLDB": ECHO}
    s.append(("debug", None, [
        (["debug"], None, lldb), (["debug", "missing.sb"], None, lldb), (["debug", "bad.sb"], None, lldb),
        (["debug", "dbg.sb", "--bogus"], None, lldb), (["debug", "dbg.sb", "other.sb"], None, lldb),
        (["debug", "dbg.sb"], None, lldb),
        (["debug", "dbg.sb", "--batch", "-o", "b dbg.sb:3", "-o", "run", "--", "a b", "c"], None, lldb),
        (["debug", "dbg.sb"], None, {"LLDB": os.path.join(FIX, "no-lldb" + EXE)}),
        (["debug", "--write-plugin", "out/p.py"], None, {}),
        (["debug", "--write-plugin"], None, {}),
    ]))
    s.append(("debug-package", "package", [
        (["debug"], None, lldb), (["debug", "-p", "pkg"], None, lldb),
        (["debug", "--bin", "pkg", "--", "x"], None, lldb), (["debug", "--frob"], None, lldb),
    ]))
    return s


def write(path, text):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", newline="\n") as f:
        f.write(text)


def setup(kind):
    shutil.rmtree(WORK, ignore_errors=True)
    shutil.rmtree(HOME, ignore_errors=True)
    os.makedirs(WORK)
    os.makedirs(HOME)
    write(os.path.join(WORK, "dbg.sb"), DBG)
    write(os.path.join(WORK, "bad.sb"), BAD)
    write(os.path.join(WORK, "x.sb"), "fn main() {}\n")
    if kind in ("package", "bad-package"):
        write(os.path.join(WORK, "sable.toml"), '[package]\nname = "pkg"\nversion = "1.0.0"\n')
        body = "{ return x * 2 }" if kind == "package" else '{ "x" }'
        write(os.path.join(WORK, "src", "lib.sb"), "module Pkg\n\npublic fn twice(_ x: Int) -> Int " + body + "\n")
        write(os.path.join(WORK, "src", "main.sb"), "module App\n\nimport Pkg\n\nfn main() { print(twice(2)) }\n")
    if kind == "sysroots":
        # A sysroot made otherwise: 'target list' says so.
        os.makedirs(os.path.join(HOME, "sysroots", "riscv64-unknown-linux-gnu", "usr"))


def normalise(data):
    text = data.decode("utf-8", "replace")
    text = re.sub(r"sable-(debug-plugin|debug|sysroot|toolchain)-[A-Za-z0-9_.]+", r"sable-\1-X", text)
    text = re.sub(r"\.tmp-[0-9a-f]+", ".tmp-X", text)
    return text


def run(driver, scenario):
    _, kind, steps = scenario
    setup(kind)
    transcript = []
    for arguments, given, variables in steps:
        environment = dict(os.environ)
        environment["SABLE_HOME"] = HOME
        environment.pop("SABLE_TOOLCHAIN_ACTIVE", None)
        environment.pop("SABLE_SYSROOT_MIRROR", None)
        environment.pop("SABLE_RELEASES", None)
        environment.update(variables)
        done = subprocess.run([driver] + arguments, cwd=WORK, input=(given or "").encode("utf-8"), capture_output=True, env=environment, timeout=1800)
        files = []
        for directory, names, found in os.walk(WORK):
            for name in found:
                files.append(os.path.relpath(os.path.join(directory, name), WORK).replace("\\", "/"))
        # What 'toolchain default' writes under SABLE_HOME: bin/ and the
        # file naming the default, with what is in them.
        home = []
        for directory, names, found in os.walk(HOME):
            for name in found:
                path = os.path.relpath(os.path.join(directory, name), HOME).replace("\\", "/")
                if path.startswith("bin/") or path == "default-toolchain":
                    with open(os.path.join(directory, name), "rb") as f:
                        home.append("%s: %r" % (path, f.read()))
        transcript.append("$ %s\n[exit %d]\n--stdout--\n%s--stderr--\n%s--files--\n%s\n--home--\n%s\n" % (
            " ".join(arguments), done.returncode, normalise(done.stdout), normalise(done.stderr), sorted(files), sorted(home)))
    return transcript


def main(argv):
    reference = default_reference()
    candidate = None
    keep = None
    only = []
    i = 0
    while i < len(argv):
        if argv[i] in ("--reference", "--candidate", "--keep") and i + 1 < len(argv):
            if argv[i] == "--reference":
                reference = argv[i + 1]
            elif argv[i] == "--candidate":
                candidate = argv[i + 1]
            else:
                keep = argv[i + 1]
            i += 2
        elif argv[i].startswith("-"):
            print(__doc__, file=sys.stderr)
            return 2
        else:
            only.append(argv[i])
            i += 1
    if candidate is None:
        print(__doc__, file=sys.stderr)
        return 2
    reference = os.path.abspath(reference)
    candidate = os.path.abspath(candidate)
    fixtures(reference)
    same = differ = 0
    for scenario in scenarios():
        if only and scenario[0] not in only:
            continue
        a = run(reference, scenario)
        b = run(candidate, scenario)
        agree = sum(1 for x, y in zip(a, b) if x == y)
        if keep:
            os.makedirs(keep, exist_ok=True)
            for suffix, transcript in (("reference", a), ("candidate", b)):
                with open(os.path.join(keep, "%s.%s.txt" % (scenario[0], suffix)), "w", encoding="utf-8", newline="") as f:
                    f.write("".join(transcript))
        print("%s: %d of %d the same" % (scenario[0], agree, len(a)))
        same += agree
        differ += len(a) - agree
    print("%d commands the same, %d differ" % (same, differ))
    return 1 if differ else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
