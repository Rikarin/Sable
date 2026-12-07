#!/usr/bin/env python3
"""Packages with source generators, built by two compilers and compared.

    python -I tools/selfhost/gencmp.py --candidate <sable> [--reference <sable>] [--keep <dir>]

Writes small packages (each a copy of a case of
tests/Sable.CodeGen.Tests/SourceGeneratorTests.cs: the package's own
generators, the library's (examples/06-shop, built twice: the
second takes what the first kept), a generator's error, a package generator with generator
inputs, an input that is missing, types resolved, a generator that
breaks the rules, attributes in the wrong places, and generator
snapshot cases, and a dependency's generators: given to the packages
that depend on it, not to theirs, its types resolved), runs the same
commands in a copy of each (in WHERE's directory of it) for each
compiler ('sable run', 'sable test', 'sable test --bless'), and compares
what each wrote to standard output and standard error, its exit status,
and the files under 'target/generated/' and 'generators/tests/'.

Left out of the comparison: the times. The reference
is the C# driver (default src/Sable.Driver/bin/Debug/net11.0/sable, or
$SABLE_REFERENCE).

The packages are written under the repository's 'target/' (or --keep),
as the port reads the library from the nearest directory at or above
the current one that has 'lib/Sable.Core'.
"""

import argparse
import os
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
TESTS = os.path.join(ROOT, "tests", "Sable.CodeGen.Tests", "SourceGeneratorTests.cs")


def constant(source, name):
    """A raw string constant of the test file, unindented as C# does."""
    found = re.search(r'const string ' + name + r' = """\n(.*?)\n\s*""";', source, re.S)
    lines = found.group(1).split("\n")
    indent = min(len(l) - len(l.lstrip()) for l in lines if l.strip())
    return "\n".join(l[indent:] for l in lines) + "\n"


def packages():
    with open(TESTS, encoding="utf-8") as f:
        source = f.read()
    describer = constant(source, "Describer")
    routes = constant(source, "Routes")
    types = constant(source, "Types")
    with open(os.path.join(ROOT, "examples", "06-shop.sb"), encoding="utf-8") as f:
        shop = f.read()

    def manifest(name, more=""):
        return '[package]\nname = "%s"\nversion = "1.0.0"\n%s' % (name, more)

    def dependents(main=None):
        """SourceGeneratorTests.Packages: 'describe', with the generator, 'app', which depends on it, and 'top', which depends on 'app'."""
        return {
            "describe/sable.toml": manifest("describe"),
            "describe/src/lib.sb": "module Describe\n\npublic fn version() -> Int { return 1 }\n",
            "describe/generators/describe.sb": describer,
            "app/sable.toml": manifest("app", '[dependencies]\ndescribe = { path = "../describe" }\n'),
            "app/src/lib.sb": "module App\n\n@describe\npublic struct Point {\n    public var x: Int\n    public var y: Int\n}\n\npublic fn origin() -> String { return Point(x: 0, y: 0).describe() }\n",
            "top/sable.toml": manifest("top", '[dependencies]\napp = { path = "../app" }\n'),
            "top/src/main.sb": main or "module Top\n\nimport App\n\nfn main() {\n    print(origin())\n}\n",
        }

    strict = 'module Strict\n\nimport Sable.Generators\n\n@generator("strict")\nfn strict(_ d: Declaration, into output: inout Output) {\n    output.error("no fields")\n}\n'
    bad = 'module Bad\n\nimport Sable.Generators\n\n@generator("bad")\nfn bad(_ d: Declaration, into output: inout Output) {\n    output.add(file: "\\(d.name).bad.sb", "fn broken() -> Int { return \\"text\\" }\\n")\n}\n'
    return {
        "own": {
            "sable.toml": manifest("own"),
            "generators/describe.sb": describer,
            "src/main.sb": 'module App\n\n@describe\nstruct Point {\n    var x: Int\n    let y: Int\n}\n\n@describe(label: "labelled")\nstruct Named {\n    var name: String\n    @hidden var secret: Int = 7\n}\n\nfn main() {\n    print(Point(x: 1, y: 2).describe())\n    print(Named(name: "a").describe())\n}\n',
        },
        "strict": {
            "sable.toml": manifest("strict"),
            "src/main.sb": "module App\n\n@strict\nstruct S { }\n\nfn main() { }\n",
            "generators/strict.sb": strict,
        },
        "inputs": {
            "sable.toml": manifest("inputs", '[generators]\ninputs = ["schemas"]\n'),
            "src/lib.sb": 'module App\n\n@route(path: "/users")\npublic fn users() { }\n\n@route(path: "/health")\npublic struct Health { }\n',
            "src/data.sb": "module App.Data\n",
            "src/main.sb": "module App\n\nimport App.Data\n\nfn main() {\n    for r in allRoutes() {\n        print(r)\n    }\n    print(schema_schemas_user())\n}\n",
            "schemas/user": "name\n",
            "schemas/item": "id\n",
            "generators/routes.sb": routes,
        },
        "missing": {
            "sable.toml": manifest("missing", '[generators]\ninputs = ["nothere"]\n'),
            "src/main.sb": 'module App\n\nfn main() { print("hi") }\n',
            "generators/routes.sb": routes,
        },
        "types": {
            "sable.toml": manifest("types"),
            "generators/types.sb": types,
            "src/main.sb": 'module App\n\n@types\npublic struct Id {\n    public var value: Int\n}\n\n@types\npublic struct User {\n    public var id: Id\n    public var tags: String[>..]\n}\n\nfn main() { print("ok") }\n',
        },
        "rules": {
            "sable.toml": manifest("rules"),
            "generators/bad.sb": 'module Bad\n\nimport Sable.IO\nimport Sable.Generators\n\n@generator("bad")\nfn bad(_ d: Declaration, into output: inout Output) { }\n',
            "src/main.sb": "module App\n\n@bad\nstruct S { }\n\nfn main() { }\n",
        },
        "misuse": {
            "sable.toml": manifest("misuse"),
            "generators/describe.sb": describer,
            "src/main.sb": "module App\n\nprotocol P {\n    @describe fn inAProtocol()\n}\n\nstruct Holder {\n    @describe var a: Int\n    @hidden var b: Int\n}\n\n@hidden\nstruct Wrong { }\n\nfn main() { }\n",
        },
        "library": {
            "sable.toml": manifest("library"),
            "src/main.sb": shop,
        },
        "snapshots": {
            "sable.toml": manifest("snapshots"),
            "generators/describe.sb": describer,
            "generators/tests/basic/model.sb": "module Model\n\n@describe\nstruct Point {\n    var x: Int\n    @hidden var y: Int\n}\n",
            "generators/tests/inputs/model.sb": "module Model\n\n@describe(label: \"in\")\nstruct Q {\n    var a: String\n}\n",
        },
        "dependents": dependents(),
        "transitive": dependents("module Top\n\nimport App\n\n@describe\nstruct Local { var a: Int }\n\nfn main() {\n    print(Local(a: 1).describe())\n}\n"),
        "dependency-types": {
            "gen/sable.toml": manifest("gen"),
            "gen/generators/types.sb": types,
            "base/sable.toml": manifest("base", '[dependencies]\ngen = { path = "../gen" }\n'),
            "base/src/lib.sb": "module Base\n\n@types\npublic struct Id {\n    public var value: Int\n}\n",
            "app/sable.toml": manifest("app", '[dependencies]\ngen = { path = "../gen" }\nbase = { path = "../base" }\n'),
            "app/src/lib.sb": "module App\n\nimport Base\n\n@types\npublic struct User {\n    public var id: Id\n}\n",
        },
        "broken-snapshot": {
            "sable.toml": manifest("broken"),
            "generators/bad.sb": bad,
            "generators/tests/one/model.sb": "module Model\n\n@bad\nstruct S { }\n",
        },
    }


COMMANDS = {
    "library": [["run"], ["run"]],
    "snapshots": [["test"], ["test", "--bless"], ["test"]],
    "broken-snapshot": [["test", "--bless"], ["test"]],
    "dependents": [["check"], ["run"]],
    "transitive": [["check"]],
    "dependency-types": [["check"]],
}

# Where a case's commands run, when not in its top directory.
WHERE = {"dependents": "top", "transitive": "top", "dependency-types": "app"}


def normalise(text):
    text = text.replace("\r\n", "\n")
    text = re.sub(r"in [0-9]+\.[0-9]+s", "in Xs", text)
    return text


def files_under(directory):
    found = {}
    for sub in ("target/generated", "generators/tests"):
        base = os.path.join(directory, sub)
        for root, _, names in os.walk(base):
            for name in names:
                path = os.path.join(root, name)
                with open(path, "rb") as f:
                    found[os.path.relpath(path, directory).replace(os.sep, "/")] = f.read()
    return found


def run(compiler, directory, arguments):
    done = subprocess.run([compiler] + arguments, cwd=directory, capture_output=True, timeout=1800)
    return (done.returncode, normalise(done.stdout.decode("utf-8", "replace")), normalise(done.stderr.decode("utf-8", "replace")))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--candidate", required=True)
    parser.add_argument("--reference", default=os.environ.get("SABLE_REFERENCE", os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable")))
    parser.add_argument("--keep", help="where to write the packages, kept after the run")
    parser.add_argument("names", nargs="*")
    options = parser.parse_args()
    os.makedirs(os.path.join(ROOT, "target"), exist_ok=True)
    scratch = options.keep or tempfile.mkdtemp(prefix="gencmp-", dir=os.path.join(ROOT, "target"))
    same = 0
    differing = 0
    for name, files in packages().items():
        if options.names and name not in options.names:
            continue
        outcomes = []
        for side, compiler in (("reference", options.reference), ("candidate", options.candidate)):
            directory = os.path.join(scratch, side, name)
            if os.path.exists(directory):
                shutil.rmtree(directory)
            for path, text in files.items():
                full = os.path.join(directory, path)
                os.makedirs(os.path.dirname(full), exist_ok=True)
                with open(full, "w", encoding="utf-8", newline="\n") as f:
                    f.write(text)
            said = []
            where = os.path.join(directory, WHERE.get(name, ""))
            for arguments in COMMANDS.get(name, [["run"]]):
                said.append((arguments, run(compiler, where, arguments)))
            outcomes.append((said, files_under(where)))
        (reference, reference_files), (candidate, candidate_files) = outcomes
        problems = []
        for (arguments, a), (_, b) in zip(reference, candidate):
            for what, x, y in (("exit status", a[0], b[0]), ("stdout", a[1], b[1]), ("stderr", a[2], b[2])):
                if x != y:
                    problems.append("'sable %s' %s:\n--- reference\n%s\n--- candidate\n%s" % (" ".join(arguments), what, x, y))
        for path in sorted(set(reference_files) | set(candidate_files)):
            if reference_files.get(path) != candidate_files.get(path):
                problems.append("%s differs (reference %s, candidate %s)" % (path, "absent" if path not in reference_files else "present", "absent" if path not in candidate_files else "present"))
        if problems:
            differing += 1
            print("%s: DIFFERS" % name)
            for problem in problems:
                print("  " + problem.replace("\n", "\n  "))
        else:
            same += 1
            print("%s: same (%d command(s), %d file(s))" % (name, len(reference), len(reference_files)))
    print("%d same, %d differ" % (same, differing))
    if not options.keep:
        shutil.rmtree(scratch, ignore_errors=True)
    return 1 if differing else 0


if __name__ == "__main__":
    sys.exit(main())
