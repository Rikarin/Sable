#!/usr/bin/env python3
"""Plugins and hot reload, built by the C# compiler and the compiler in Sable, run and compared (#496).

    tools/selfhost/plugincmp.py --candidate <sable> [--reference <sable>] [--only plugins|hot] [--show]

The programs are tests/Sable.CodeGen.Tests' PluginTests and HotReloadTests:
two plugins built apart with --emit plugin against a module they share
(--shared), and a program built with --plugin-host that loads, calls,
unloads and reloads them, and refuses one built against another interface;
and a program built with --hot, given a patch of its bodies, which it
applies, and one of its declarations, which it refuses. Each compiler builds
every part itself (a plugin's manifest names the compiler that built it),
and what each program prints is compared, with the build's own exit
status. Nothing depends on timing: the patches are built before the program
runs, and it applies them where it calls HotReload.applyPending().

--show prints what each case gave, the same or not. Run from the
repository root. Exits 0 when the two agree, 1 on a difference,
2 on bad usage.
"""

import os
import shlex
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
EXE = ".exe" if os.name == "nt" else ""
LIBRARY = ".dll" if os.name == "nt" else (".dylib" if sys.platform == "darwin" else ".so")

API = """module Api

public protocol Filter {
    fn name() -> String
    fn apply(_ text: String) -> String
}
"""

UPPER = """module Upper

import Api

var applied = 0

@reflectable(callable)
public final class Upper: Filter {
    public init() { }

    public fn name() -> String => "upper"

    public fn apply(_ text: String) -> String {
        applied += 1
        return "\\(text.uppercased()) (\\(applied))"
    }
}
"""

QUOTE = """module Quote

import Api

@reflectable(callable)
public struct Quote: Filter {
    public init() { }

    public fn name() -> String => "quote"

    public fn apply(_ text: String) -> String => "'\\(text)'"
}
"""

HOST = """module Host

import Api
import Sable.Interop
import Sable.IO

fn filters(_ plugin: PluginContext) throws -> (any Filter)[>..] {
    var made: (any Filter)[>..] = []
    for type in plugin.subtypes(of: (any Filter).self) {
        made.append(try type.callable("init")!.call() as! any Filter)
    }

    return made
}

fn say(_ plugin: PluginContext) throws {
    for filter in try filters(plugin) {
        print("\\(filter.name()): \\(filter.apply("text"))")
    }
}

@main
fn main() {
    let paths = Environment.arguments()
    do {
        let upper = try PluginContext.load(paths[0])
        let quote = try PluginContext.load(paths[1])
        try say(upper)
        try say(quote)
        try say(upper)
        print(upper.types.map { $0.name }.joined(separator: " "))

        var kept: (any Filter)? = try filters(upper)[0]
        do {
            try upper.unload()
            print("unloaded while in use")
        } catch .InUse(let objects, let types) {
            print("in use: \\(objects > 0) \\(types)")
        }

        print("kept: \\(kept!.name())")
        kept = none
        try upper.unload()
        print("upper unloaded: \\(!upper.isLoaded) \\(upper.types.count)")

        try quote.unload()
        let rebuilt = try PluginContext.load(paths[2])
        try say(rebuilt)
        try rebuilt.unload()
    } catch let error as PluginError {
        print("unexpected: \\(error.description())")
    } catch {
        print("unexpected \\(error)")
    }

    do {
        _ = try PluginContext.load(paths[3])
        print("loaded an incompatible plugin")
    } catch .Incompatible(_, let reason) {
        print("incompatible: \\(reason.contains("module 'Api'"))")
    } catch {
        print("unexpected \\(error.description())")
    }

    do {
        _ = try PluginContext.load(paths[4])
    } catch .NotLoaded(_, _) {
        print("not loaded")
    } catch {
        print("unexpected \\(error.description())")
    }
}
"""

HOT = """module Main

import Sable.Interop

var counter = 10

struct Greeter {
    var name: String

    fn greet() -> String => "hello, \\(name)"
}

fn value() -> Int {
    counter += 1
    return counter
}

@main
fn main() {
    let greeter = Greeter(name: "you")
    print("\\(value()) \\(greeter.greet())")
    do {
        print("replaced \\(try HotReload.applyPending())")
    } catch .Incompatible(_, let reason) {
        print("refused: \\(reason.contains("changes more than bodies"))")
    } catch {
        print("unexpected: \\(error.description())")
    }

    print("\\(value()) \\(greeter.greet())")
    print("replaced \\(try! HotReload.applyPending())")
}
"""


def command(compiler):
    return [os.path.abspath(compiler)] if os.path.exists(compiler) else shlex.split(compiler)


def write(directory, name, text):
    path = os.path.join(directory, name)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    return path


def sable(compiler, directory, *arguments):
    done = subprocess.run(command(compiler) + list(arguments), cwd=directory, capture_output=True)
    return done.returncode, done.stderr.decode("utf-8", errors="replace")


def run(program, arguments, directory, environment):
    env = dict(os.environ, SABLE_CHECK_LEAKS="1", **environment)
    done = subprocess.run([program, *arguments], cwd=directory, capture_output=True, env=env, timeout=120)
    out = done.stdout.decode("utf-8", errors="replace").replace("\r\n", "\n")
    return f"exit {done.returncode}\n--- stdout\n{out}--- stderr\n{done.stderr.decode('utf-8', errors='replace')}"


def plugins(compiler, directory, level):
    write(directory, "api.sb", API)
    write(directory, "changed.sb", API.replace("fn apply(_ text: String) -> String", "fn apply(_ text: String, times: Int) -> String"))
    write(directory, "upper.sb", UPPER)
    write(directory, "quote.sb", QUOTE)
    write(directory, "quote2.sb", QUOTE.replace("\"'\\(text)'\"", "\"<<\\(text)>>\""))
    write(directory, "bad.sb", QUOTE.replace("apply(_ text: String)", "apply(_ text: String, times: Int)"))
    write(directory, "host.sb", HOST)
    said = []
    for source, api in (("upper", "api.sb"), ("quote", "api.sb"), ("quote2", "api.sb"), ("bad", "changed.sb")):
        code, errors = sable(compiler, directory, "build", source + ".sb", "--emit", "plugin", "--shared", api, "-o", source + LIBRARY)
        said.append(f"plugin {source}: exit {code}" + ("" if code == 0 else "\n" + errors))
    host = "host" + EXE
    code, errors = sable(compiler, directory, "build", "host.sb", level, "--shared", "api.sb", "--plugin-host", "-o", host)
    said.append(f"host {level}: exit {code}" + ("" if code == 0 else "\n" + errors))
    if code == 0:
        said.append(run(os.path.join(directory, host), [os.path.join(directory, n + LIBRARY) for n in ("upper", "quote", "quote2", "bad", "missing")], directory, {}))
    return "\n".join(said)


def hot(compiler, directory):
    write(directory, "main.sb", HOT)
    write(directory, "bodies/main.sb", HOT.replace("counter += 1", "counter += 100").replace("\"hello, ", "\"hi there, "))
    write(directory, "declarations/main.sb", HOT.replace("    var name: String\n", "    var name: String\n    var times = 1\n"))
    program = "main" + EXE
    said = []
    code, errors = sable(compiler, directory, "build", "main.sb", "--hot", "-o", program)
    said.append(f"hot program: exit {code}" + ("" if code == 0 else "\n" + errors))
    for kind in ("bodies", "declarations"):
        os.makedirs(os.path.join(directory, kind, "patches"), exist_ok=True)
        code, errors = sable(compiler, os.path.join(directory, kind), "build", "main.sb", "--emit", "patch", "-o", os.path.join("patches", "1.patch"))
        said.append(f"patch {kind}: exit {code}" + ("" if code == 0 else "\n" + errors))
    if os.path.exists(os.path.join(directory, program)):
        for kind in ("bodies", "declarations", None):
            environment = {} if kind is None else {"SABLE_HOT_PATCHES": os.path.join(directory, kind, "patches")}
            said.append(f"run with {kind or 'no'} patches\n" + run(os.path.join(directory, program), [], directory, environment))
    return "\n".join(said)


def main(argv):
    reference = os.environ.get("SABLE_REFERENCE") or os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable" + EXE)
    candidate = None
    only = None
    show = False
    i = 0
    while i < len(argv):
        option = argv[i]
        value = argv[i + 1] if i + 1 < len(argv) else None
        if option == "--reference" and value:
            reference, i = value, i + 1
        elif option == "--candidate" and value:
            candidate, i = value, i + 1
        elif option == "--only" and value in ("plugins", "hot"):
            only, i = value, i + 1
        elif option == "--show":
            show = True
        else:
            print(__doc__)
            return 2
        i += 1
    if candidate is None:
        print("plugincmp: --candidate is required", file=sys.stderr)
        return 2

    cases = []
    if only in (None, "plugins"):
        cases += [(f"plugins, host at {level}", lambda c, d, level=level: plugins(c, d, level)) for level in ("-O0", "-O2")]
    if only in (None, "hot"):
        cases.append(("hot reload", hot))
    different = 0
    for name, case in cases:
        outputs = []
        for compiler in (reference, candidate):
            # Under the repository, where the compiler in Sable finds lib/.
            scratch = os.path.join(ROOT, "target")
            os.makedirs(scratch, exist_ok=True)
            with tempfile.TemporaryDirectory(prefix="sable-plugincmp-", dir=scratch) as directory:
                outputs.append(case(compiler, directory))
        if outputs[0] == outputs[1]:
            print(f"same: {name}" + ("\n" + outputs[0] if show else ""))
        else:
            different += 1
            print(f"differs: {name}\n--- reference\n{outputs[0]}\n--- candidate\n{outputs[1]}")
    print(f"plugins: {len(cases) - different} of {len(cases)} the same")
    return 0 if different == 0 else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
