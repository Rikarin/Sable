#!/usr/bin/env python3
"""Holds the port's package model to the C#'s (#496).

    python -I tools/selfhost/packagecmp.py --candidate <sable> [--reference <sable>] [--keep-going] [--show] [--jobs <n>] [<case>...]

Writes each case's packages (manifests, sources, workspaces) twice, in
directories of the same shape, and runs the same package commands in them
with the reference compiler and with the candidate: `sable tree`, `sable
build`, `sable run`, `lint`, `fix`, `publish --dry-run` and the rest, with
the options each case gives. Compared: each
command's standard output, standard error and exit status (the directory
the case is in written as <root> and the one above it as <work>, the
build's time and its profile's settings left out), the lock files each
command leaves, the sources after `sable fix`, and the canonical TOML each compiler made of the cases'
package.sb manifests (in a $SABLE_HOME of its own). The registry is one
that is not there, so a case that needs one fails the same way in both.

--show prints what the reference gave in each case; --jobs runs that many
cases at once (default 1), the report the same. Run from the repository
root. Exits 0 when the two agree on every case, 1 on a difference, 2 on
bad usage.
"""

import concurrent.futures
import os
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


def package(name, version, rest="", files=None):
    """A package's sable.toml with [package] and the rest given, and its files (PackageFixture.Package)."""
    result = {"sable.toml": f'[package]\nname = "{name}"\nversion = "{version}"\n{rest}'}
    for path, text in (files or {}).items():
        result[path] = text
    return result


def under(directory, files):
    return {f"{directory}/{path}": text for path, text in files.items()}


UTIL = package("util", "0.3.0", "", {
    "src/lib.sb": "module Util\n\n/// Twice the number.\npublic fn double(_ x: Int) -> Int {\n    return twice(x)\n}\n",
    "src/arithmetic.sb": "module Util\n\nfn twice(_ x: Int) -> Int {\n    return x + x\n}\n",
})


def app(util_path="../util"):
    return package("app", "1.0.0", f'[dependencies]\nutil = {{ path = "{util_path}" }}\n', {
        "src/main.sb": 'module App\n\nimport Sable.IO\nimport Util\n\nfn main() {\n    print(greeting())\n    print("\\(double(21))")\n}\n',
        "src/greeting.sb": 'module App\n\nfn greeting() -> String {\n    return "hello from a package"\n}\n',
    })


EXTRA = package("extra", "1.0.0", "", {"src/lib.sb": "module Extra\n\npublic fn extraValue() -> Int {\n    return 7\n}\n"})
SHAPES = package("shapes", "1.0.0", '[dependencies]\nextra = { path = "../extra", optional = true }\n\n[features]\ndefault = ["fancy"]\nfancy = []\nmore = ["dep:extra", "fancy"]\n', {
    "src/lib.sb": 'module Shapes\n\npublic fn describe() -> String {\n#if feature(fancy)\n    return "fancy"\n#else\n    return "plain"\n#endif\n}\n',
})


def shapes_app(dependency):
    return package("app", "1.0.0", f"[dependencies]\nshapes = {dependency}\n", {
        "src/main.sb": "module App\n\nimport Sable.IO\nimport Shapes\n\nfn main() {\n    print(describe())\n}\n",
    })


MAIN = {"src/main.sb": "module App\nfn main() {}\n"}
LIB = {"src/lib.sb": "module Lib\n"}

# Each case: its files, and the commands run in order: (directory, arguments).
CASES = {}


def case(name, files, steps):
    CASES[name] = (files, steps)


case("path-dependency", {**under("util", UTIL), **under("app", app())}, [("app", ["tree"]), ("app", ["run"]), ("app", ["build"])])
case("tree-repeated", {
    **under("a", package("a", "0.1.0", '[dependencies]\nb = { path = "../b" }\nc = { path = "../c" }\n', LIB)),
    **under("b", package("b", "0.2.0", '[dependencies]\nc = { path = "../c" }\n', {"src/lib.sb": "module B\n"})),
    **under("c", package("c", "0.3.0", '[dependencies]\nd = { path = "../d" }\n', {"src/lib.sb": "module C\n"})),
    **under("d", package("d", "0.4.0", "", {"src/lib.sb": "module D\n"})),
}, [("a", ["tree"]), ("a", ["build"])])
case("workspace", {
    "ws/sable.toml": '[workspace]\nmembers = ["crates/*"]\nexclude = ["crates/scratch"]\n',
    **under("ws/crates/util", UTIL),
    **under("ws/crates/app", app()),
    **under("ws/crates/scratch", package("scratch", "0.0.1", "", {"src/lib.sb": "module Scratch\n"})),
}, [("ws/crates/app/src", ["tree"]), ("ws", ["tree"]), ("ws", ["tree", "-p", "util"]), ("ws", ["tree", "-p", "nobody"]),
    ("ws", ["build", "-p", "util"]), ("ws", ["run"]), ("ws/crates/app", ["run", "--bin", "app"]), ("ws", ["run", "--bin", "nothing"])])
case("features-default", {**under("extra", EXTRA), **under("shapes", SHAPES), **under("app", shapes_app('{ path = "../shapes" }'))},
     [("app", ["tree"]), ("app", ["run"])])
case("features-off", {**under("extra", EXTRA), **under("shapes", SHAPES), **under("app", shapes_app('{ path = "../shapes", default-features = false }'))},
     [("app", ["tree"]), ("app", ["run"])])
case("features-more", {**under("extra", EXTRA), **under("shapes", SHAPES), **under("app", shapes_app('{ path = "../shapes", default-features = false, features = ["more"] }'))},
     [("app", ["tree"]), ("app", ["run"])])
case("weak-feature", {
    **under("extra", package("extra", "1.0.0", "[features]\nvalidation = []\n", {"src/lib.sb": "module Extra\n"})),
    **under("app", package("app", "1.0.0", '[dependencies]\nextra = { path = "../extra", optional = true }\n\n[features]\ndebug = ["extra?/validation"]\nwith-extra = ["dep:extra"]\n', MAIN)),
}, [("app", ["build", "--features", "debug"]), ("app", ["build", "--features", "debug,with-extra"]), ("app", ["build", "-F", "with-extra"]),
    ("app", ["build", "--all-features"]), ("app", ["build", "--features=absent"])])
case("root-features", {
    **under("app", package("app", "1.0.0", "[features]\nloud = []\n", {
        "src/main.sb": 'module App\n\nimport Sable.IO\n\nfn main() {\n#if feature(loud)\n    print("LOUD")\n#else\n    print("quiet")\n#endif\n}\n'})),
}, [("app", ["run", "--features", "loud"]), ("app", ["run"]), ("app", ["run", "--no-default-features", "--features", "loud"])])
case("warnings", {**under("app", package("app", "1.0.0", 'flavour = "mint"\n[badges]\nx = 1\n[profile.dev]\ndebug = 1\nturbo = true\ncodegen-units = 4\n', LIB))},
     [("app", ["build"])])
case("library-only", {**under("lib", package("lib", "1.0.0", "", {"src/lib.sb": "module Lib\n\npublic fn one() -> Int {\n    return 1\n}\n"}))},
     [("lib", ["build"]), ("lib", ["run"])])
case("library-error", {**under("util", UTIL), **under("app", app()),
                       "util/src/arithmetic.sb": "module Util\n\nfn twice(_ x: Int) -> Int {\n    return x + true\n}\n"},
     [("app", ["build"]), ("util", ["build"])])
case("wrong-name", {**under("util", UTIL), **under("app", package("app", "1.0.0", '[dependencies]\nutils = { path = "../util" }\n', MAIN))},
     [("app", ["tree"])])
case("missing-path", {**under("app", package("app", "1.0.0", '[dependencies]\nutil = { path = "../nowhere" }\n', MAIN))}, [("app", ["tree"])])
case("cycle", {
    **under("a", package("a", "0.1.0", '[dependencies]\nb = { path = "../b" }\n', MAIN)),
    **under("b", package("b", "0.1.0", '[dependencies]\na = { path = "../a" }\n', {"src/lib.sb": "module B\n"})),
}, [("a", ["tree"])])
case("version-conflict", {
    **under("util", UTIL),
    **under("app", package("app", "1.0.0", '[dependencies]\nutil = { path = "../util", version = "^1.0" }\n', MAIN)),
}, [("app", ["tree"])])
case("registry-unavailable", {**under("app", package("app", "1.0.0", '[dependencies]\nserde = "1.0"\n', MAIN))}, [("app", ["tree"]), ("app", ["build"])])

case("no-manifest", {"empty/readme.txt": "nothing\n"}, [("empty", ["tree"]), ("empty", ["build"])])
case("dev-and-build-dependencies", {
    **under("util", UTIL),
    **under("extra", EXTRA),
    **under("app", package("app", "1.0.0", '[dependencies]\nutil = { path = "../util" }\n[dev-dependencies]\nextra = { path = "../extra" }\n', MAIN)),
}, [("app", ["tree"]), ("app", ["build"])])
case("lock-kept", {
    **under("util", UTIL), **under("app", app()),
    "app/sable.lock": '# This file is written by sable. Do not edit it by hand.\nversion = 1\n\n[[package]]\nname = "app"\nversion = "1.0.0"\n\n[[package]]\nname = "util"\nversion = "0.3.0"\nsource = "path+../util"\n',
}, [("app", ["tree"]), ("app", ["build", "--locked"])])
case("locked-refused", {**under("util", UTIL), **under("app", app())}, [("app", ["build", "--locked"])])
case("several-binaries", {
    **under("app", package("app", "1.0.0", '[[bin]]\nname = "one"\npath = "src/one.sb"\n\n[[bin]]\nname = "two"\npath = "src/two.sb"\n', {
        "src/one.sb": 'module One\n\nimport Sable.IO\n\nfn main() {\n    print("one")\n}\n',
        "src/two.sb": 'module Two\n\nimport Sable.IO\n\nfn main() {\n    print("two")\n}\n'})),
}, [("app", ["run"]), ("app", ["run", "--bin", "two"]), ("app", ["build", "--bin", "three"])])
case("src-bin", {
    **under("app", package("app", "1.0.0", "", {
        "src/main.sb": 'module App\n\nimport Sable.IO\n\nfn main() {\n    print("main")\n}\n',
        "src/bin/extra.sb": 'module Extra\n\nimport Sable.IO\n\nfn main() {\n    print("extra")\n}\n'})),
}, [("app", ["run", "--bin", "extra"]), ("app", ["run", "--bin", "app"])])
case("build-script-refused", {**under("app", package("app", "1.0.0", '[build]\nscript = "build.sb"\n', MAIN)), "app/build.sb": "fn main() {}\n"}, [("app", ["tree"])])

case("package-sb-full", {
    "a/package.sb": """import Sable.Build

// The design document's example.
let manifest = Package {
    name: "render-engine",
    version: "0.4.2",
    authors: ["A. \\"Quoted\\" Person"],
    license: "MIT OR Apache-2.0",
    targets: [.library(path: "src/lib.sb"), .executable("render", path: "src/main.sb")],
    dependencies: [
        .registry("sable-math", "1.2"),
        .registry("image", "0.6", features: ["png", "jpeg"], defaultFeatures: false),
        .path("platform", "../platform"),
        .registry("vulkan-sys", "1", optional: true),
        .registry("metal-sys", "1", optional: true, when: .os(.MacOS)),
    ],
    devDependencies: [.registry("bench-harness", "0.3")],
    features: [
        "default": ["vulkan"],
        "vulkan": ["dep:vulkan-sys"],
        "metal": ["dep:metal-sys"],
    ],
    profiles: [.release(optLevel: 3, lto: .fat, exclusivity: .off), .dev(leakCheck: true)],
    lints: ["unused_import": "deny"],
    build: .script("build.sb", allowExec: ["pkg-config"], allowWrite: ["$OUT_DIR"]),
}
""",
    "a/src/main.sb": "module App\nfn main() {}\n",
    **under("platform", package("platform", "0.1.0", "", {"src/lib.sb": "module Platform\n"})),
}, [("a", ["tree"])])

# Manifests that are not ones: each reported by `sable tree`.
BAD_MANIFESTS = {
    "toml-unterminated-string": '[package]\nname = "a\nversion = "1.0.0"\n',
    "toml-duplicate-key": '[package]\nname = "a"\nname = "b"\nversion = "1.0.0"\n',
    "toml-duplicate-table": '[package]\nname = "a"\nversion = "1.0.0"\n[package]\n',
    "toml-bad-value": '[package]\nname = "a"\nversion = 1.0.0\n',
    "toml-bad-escape": '[package]\nname = "a\\q"\nversion = "1.0.0"\n',
    "toml-inline-newline": '[package]\nname = "a"\nversion = "1.0.0"\n[dependencies]\nb = { path = "../b",\n }\n',
    "toml-multiline": '[package]\nname = "a"\nversion = "1.0.0"\ndescription = """\nline one\\\n   two"""\nlicense = \'\'\'\nMIT\'\'\'\n',
    "toml-dates": '[package]\nname = "a"\nversion = "1.0.0"\n[package.metadata]\nwhen = 1979-05-27T07:32:00Z\nday = 1979-05-27\nat = 07:32:00\nlocal = 1979-05-27T00:32:00.999999\n',
    "toml-numbers": '[package]\nname = "a"\nversion = "1.0.0"\n[package.metadata]\nhex = 0xDEAD_beef\noct = 0o755\nbin = 0b1101\nf = 6.626e-34\ninf = -inf\nbig = 9223372036854775808\n',
    "toml-array-of-tables-clash": '[package]\nname = "a"\nversion = "1.0.0"\n[[bin]]\nname = "x"\npath = "src/main.sb"\n[bin]\nname = "y"\n',
    "bad-name": '[package]\nname = "Bad Name"\nversion = "1.0.0"\n',
    "bad-version": '[package]\nname = "a"\nversion = "1.0"\n',
    "missing-version": '[package]\nname = "a"\n',
    "bad-requirement": '[package]\nname = "a"\nversion = "1.0.0"\n[dependencies]\nb = "^^1"\n',
    "bad-dependency": '[package]\nname = "a"\nversion = "1.0.0"\n[dependencies]\nb = { version = "1", path = "../b", git = "https://example.com/b.git" }\nc = 3\nd = { features = "x" }\n',
    "bad-features": '[package]\nname = "a"\nversion = "1.0.0"\n[features]\ndefault = ["nothing"]\nx = ["dep:absent"]\ny = "z"\n',
    "bad-profile": '[package]\nname = "a"\nversion = "1.0.0"\n[profile.release]\nlto = "medium"\ncodegen-units = 0\nstrip = 3\npanic = "retry"\nrpath = "yes"\n',
    "bad-workspace": '[workspace]\nmembers = "crates/*"\n',
    "bad-include": '[package]\nname = "a"\nversion = "1.0.0"\ninclude = ["../x", "C:/y", "a\\\\b", ""]\n',
    "bad-lib": '[package]\nname = "a"\nversion = "1.0.0"\n[lib]\nkind = "shared-ish"\npath = 3\n',
    "bad-bin": '[package]\nname = "a"\nversion = "1.0.0"\n[[bin]]\npath = "src/main.sb"\n[[bin]]\nname = "Bad Name"\n',
    "bad-lints": '[package]\nname = "a"\nversion = "1.0.0"\n[lints]\nunused_local = "loud"\nnot_a_lint = "deny"\n',
    "bad-platforms": '[package]\nname = "a"\nversion = "1.0.0"\n[platforms]\nmacos = "eleven"\ntoaster = "1"\n',
    "bad-targets": '[package]\nname = "a"\nversion = "1.0.0"\n[targets."not-a-triple"]\nruntime = "huge"\n',
    "virtual-workspace-member": '[workspace]\nmembers = []\n',
}
for name, text in BAD_MANIFESTS.items():
    case(name, {"a/sable.toml": text, "a/src/main.sb": "module App\nfn main() {}\n"}, [("a", ["tree"])])

# package.sb manifests, evaluated into canonical TOML (compared too).
case("package-sb", {
    "util/package.sb": 'import Sable.Build\n\nlet manifest = Package {\n    name: "util",\n    version: "0.3.0",\n    authors: ["A. \\"Quoted\\" Person"],\n    license: "MIT",\n}\n',
    "util/src/lib.sb": UTIL["src/lib.sb"], "util/src/arithmetic.sb": UTIL["src/arithmetic.sb"],
    "app/package.sb": 'import Sable.Build\n\nlet manifest = Package {\n    name: "app",\n    version: "1.0.0",\n    dependencies: [\n        .path("util", "../util"),\n    ],\n    profiles: [.dev(leakCheck: true)],\n    lints: ["unused_import": "deny"],\n}\n',
    "app/src/main.sb": app()["src/main.sb"], "app/src/greeting.sb": app()["src/greeting.sb"],
}, [("app", ["tree"]), ("app", ["run"])])
case("package-sb-error", {
    "a/package.sb": 'import Sable.Build\n\nlet manifest = 3\n',
    "a/src/main.sb": "module App\nfn main() {}\n",
}, [("a", ["tree"])])
case("package-sb-effects", {
    "a/package.sb": 'import Sable.Build\n\nfn name() -> String {\n    print("hi")\n    return "a"\n}\n\nlet manifest = Package { name: name(), version: "1.0.0" }\n',
    "a/src/main.sb": "module App\nfn main() {}\n",
}, [("a", ["tree"])])
case("both-manifests", {
    "a/package.sb": 'import Sable.Build\n\nlet manifest = Package { name: "a", version: "1.0.0" }\n',
    "a/sable.toml": '[package]\nname = "a"\nversion = "1.0.0"\n',
    "a/src/main.sb": "module App\nfn main() {}\n",
}, [("a", ["tree"])])
case("workspace-sb", {
    "ws/workspace.sb": 'import Sable.Build\n\nlet workspace = Workspace {\n    members: ["*"],\n    exclude: ["scratch"],\n}\n',
    **under("ws/scratch", package("scratch", "0.0.1", "", {"src/lib.sb": "module Scratch\n"})),
    **under("ws/util", UTIL),
    **under("ws/app", app()),
}, [("ws", ["tree"]), ("ws", ["run"])])


# A package's lints and fixes (LintCommand.LintPackage, PackageBuilder.Fix).
LINTED = 'module App\n\nimport Sable.IO\n\nfn main() {\n    let spare = 1\n    print(helper())\n}\n'
LINTED_LIB = 'module App\n\nimport Sable.Text\n\npublic fn helper() -> Int {\n    var result = 2\n    result = result\n    return result\n}\n'
case("lint-package", {**under("util", UTIL), **under("app", package("app", "1.0.0", '[dependencies]\nutil = { path = "../util" }\n', {"src/main.sb": LINTED, "src/lib.sb": LINTED_LIB}))},
     [("app", ["lint"]), ("app", ["lint", "--error", "unused_local"]), ("app", ["lint", "--allow", "unused_local", "--allow", "unused_import"]), ("app", ["lint", "-p", "app"]), ("app", ["lint", "-p", "nobody"])])
case("lint-levels", {**under("app", package("app", "1.0.0", '[lints]\nunused_local = "error"\n', {"src/main.sb": LINTED, "src/lib.sb": LINTED_LIB}))},
     [("app", ["lint"]), ("app", ["lint", "--warn", "unused_local"]), ("app", ["check"])])
case("lint-broken", {**under("app", package("app", "1.0.0", "", {"src/main.sb": 'module App\n\nfn main() {\n    let x: Int = "no"\n}\n'}))}, [("app", ["lint"]), ("app", ["fix"])])
case("fix-package", {**under("app", package("app", "1.0.0", "", {"src/main.sb": LINTED, "src/lib.sb": LINTED_LIB}))},
     [("app", ["fix", "--check"]), ("app", ["fix"]), ("app", ["fix"]), ("app", ["lint"]), ("app", ["check"])])
case("fix-levels", {**under("app", package("app", "1.0.0", '[lints]\nunused_import = "allow"\n', {"src/lib.sb": LINTED_LIB}))}, [("app", ["fix"]), ("app", ["fix", "--check"])])
case("fix-features", {**under("app", package("app", "1.0.0", '[features]\nfancy = []\n', {"src/lib.sb": 'module App\n\npublic fn value() -> Int {\n#if feature(fancy)\n    var fancy = 3\n    return fancy\n#else\n    return 1\n#endif\n}\n'}))},
     [("app", ["fix", "--check"]), ("app", ["fix", "--features", "fancy", "--check"]), ("app", ["fix", "-F", "fancy"]), ("app", ["fix", "--features"])])

# '[lib] kind': the library built as one C links (BuildNativeLibrary).
NATIVE_LIB = {"src/lib.sb": 'module Native\n\n@export("c", "native_answer")\npublic fn nativeAnswer() -> Int {\n    return 42\n}\n'}
case("native-static", {**under("native", package("native-lib", "1.0.0", '[lib]\nkind = "static"\n', NATIVE_LIB))}, [("native", ["build"]), ("native", ["build"])])
case("native-dynamic", {**under("native", package("native-lib", "1.0.0", '[lib]\nkind = "dynamic"\n', {**NATIVE_LIB, "src/main.sb": "module Native\n\nimport Sable.IO\n\nfn main() {\n    print(nativeAnswer())\n}\n"}))},
     [("native", ["build"]), ("native", ["run"]), ("native", ["build", "--bin", "native-lib"])])
case("native-error", {**under("native", package("native-lib", "1.0.0", '[lib]\nkind = "static"\n', {"src/lib.sb": 'module Native\n\npublic fn broken() -> Int {\n    return "no"\n}\n'}))}, [("native", ["build"])])

# Build scripts (BuildScripts, docs/05 §5.6).
GENERATOR = 'module Build\n\nimport Sable.IO\n\nfn main() {\n    let outDir = Environment.variable("OUT_DIR")!\n    let table = try! File.read("data/table.txt")\n    var code = "module Generated\\n\\n"\n    for line in table.split(\'\\n\') {\n        let parts = line.split(\'=\')\n        if parts.count == 2 {\n            code = code + "public fn \\(parts[0])() -> Int {\\n    return \\(parts[1])\\n}\\n\\n"\n        }\n    }\n    try! File.write(Path.join(outDir, "generated.sb"), code)\n    print("sable:warning=profile \\(Environment.variable("SABLE_PROFILE")!) features \\(Environment.variable("SABLE_FEATURES")!) home \\(Environment.variable("HOME") == none ? "hidden" : "seen")")\n}\n'
GENERATED_MAIN = "module Main\n\nimport Generated\nimport Sable.IO\n\nfn main() {\n    print(answer() + seven())\n}\n"
def generated(build, script=GENERATOR, more=None):
    return package("gen", "0.1.0", f'[build]\nscript = "build.sb"\n{build}', {"build.sb": script, "data/table.txt": "answer=42\nseven=7\n", "src/main.sb": GENERATED_MAIN, **(more or {})})
case("build-script", {**under("gen", generated('allow-read = ["data/"]\n[features]\ndefault = ["fast"]\nfast = []\n'))},
     [("gen", ["check"]), ("gen", ["check"]), ("gen", ["run"]), ("gen", ["run", "--release"])])
case("build-script-read-denied", {**under("gen", generated(""))}, [("gen", ["build"])])
case("build-script-write-denied", {**under("gen", generated('allow-read = ["data/"]\n', 'module Build\n\nimport Sable.IO\n\nfn main() {\n    try! File.write("src/sneaky.sb", "module Sneaky\\n")\n}\n'))}, [("gen", ["check"])])
case("build-script-directives", {**under("gen", generated("", 'module Build\n\nfn main() {\n    print("sable:link-search=native")\n    print("ordinary output")\n    print("sable:rerun-if-changed=data/table.txt")\n    print("sable:frobnicate=yes")\n}\n'))}, [("gen", ["check"])])
case("build-script-errors", {**under("gen", generated("", 'module Build\n\nfn main() {\n    let x: Int = "no"\n}\n')), **under("gen2", package("gen2", "0.1.0", '[build]\nscript = "build.sb"\n', {"build.sb": 'module Build\n\nfn main() {\n    fatalError("stopped")\n}\n', "src/lib.sb": "module Gen2\n"})), **under("gen3", package("gen3", "0.1.0", '[build]\nscript = "missing.sb"\n', LIB))},
     [("gen", ["check"]), ("gen2", ["check"]), ("gen3", ["check"])])
case("build-dependencies", {
    **under("helpers", package("helpers", "1.0.0", "", {"src/lib.sb": 'module Helpers\n\npublic fn constant(_ name: String, _ value: Int) -> String {\n    return "public fn \\(name)() -> Int {\\n    return \\(value)\\n}\\n"\n}\n'})),
    **under("gen", package("gen", "0.1.0", '[build]\nscript = "build.sb"\n[build-dependencies]\nhelpers = { path = "../helpers" }\n', {
        "build.sb": 'module Build\n\nimport Helpers\nimport Sable.IO\n\nfn main() {\n    let outDir = Environment.variable("OUT_DIR")!\n    try! File.write(Path.join(outDir, "generated.sb"), "module Generated\\n\\n" + constant("answer", 42) + constant("seven", 7))\n}\n',
        "src/main.sb": GENERATED_MAIN})),
}, [("gen", ["tree"]), ("gen", ["run"])])

# The tests run before publishing (PackageOperations.Test).
TESTED = {"src/lib.sb": "module Tested\n\npublic fn double(_ x: Int) -> Int {\n    return x * 2\n}\n", "tests/double.sb": "module TestedTests\n\nimport Sable.Testing\nimport Tested\n\n@test\nfn doubles() {\n    expect(double(2) == 4)\n}\n"}
FAILING = {**TESTED, "tests/double.sb": "module TestedTests\n\nimport Sable.Testing\nimport Tested\n\n@test\nfn doubles() {\n    expect(double(2) == 5)\n}\n"}
PUBLISH = ["publish", "--dry-run", "--allow-dirty", "--allow-untagged"]
case("publish-tests", {**under("tested", package("tested", "1.0.0", 'description = "d"\nlicense = "MIT"\n', TESTED)), **under("failing", package("failing", "1.0.0", 'description = "d"\nlicense = "MIT"\n', FAILING)),
                       **under("broken", package("broken", "1.0.0", 'description = "d"\nlicense = "MIT"\n', {**TESTED, "tests/double.sb": "module BrokenTests\n\n@test\nfn doubles() {\n    let x: Int = \"no\"\n}\n"}))},
     [("tested", PUBLISH), ("failing", PUBLISH), ("failing", [*PUBLISH, "--no-verify"]), ("broken", PUBLISH)])

# Git dependencies (GitSource), from repositories on disk: each directory
# GIT_REPOSITORIES names is made a repository, committed and tagged v1.0.0
# at a fixed time, so that both compilers see the same commit; a file's
# {ROOT_URL} is the case's directory as a file:// URL.
GIT_REPOSITORIES = {}


def git_case(name, files, repositories, steps):
    GIT_REPOSITORIES[name] = repositories
    case(name, files, steps)


git_case("git-dependency", {**under("repo", UTIL), **under("app", app().copy() | {"sable.toml": '[package]\nname = "app"\nversion = "1.0.0"\n[dependencies]\nutil = { git = "{ROOT_URL}/repo" }\n'})},
         ["repo"], [("app", ["tree"]), ("app", ["run"]), ("app", ["build"]), ("app", ["lint"])])
git_case("git-reference", {**under("repo", UTIL), **under("app", app().copy() | {"sable.toml": '[package]\nname = "app"\nversion = "1.0.0"\n[dependencies]\nutil = { git = "{ROOT_URL}/repo", tag = "v1.0.0" }\n'}),
                           **under("other", app().copy() | {"sable.toml": '[package]\nname = "other"\nversion = "1.0.0"\n[dependencies]\nutil = { git = "{ROOT_URL}/repo", branch = "main" }\n'})},
         ["repo"], [("app", ["tree"]), ("other", ["tree"])])
git_case("git-in-workspace", {**under("repo", {"sable.toml": '[workspace]\nmembers = ["util"]\n', **under("util", UTIL)}), **under("app", app().copy() | {"sable.toml": '[package]\nname = "app"\nversion = "1.0.0"\n[dependencies]\nutil = { git = "{ROOT_URL}/repo" }\n'})},
         ["repo"], [("app", ["tree"]), ("app", ["build"])])
git_case("git-errors", {**under("repo", UTIL),
                        **under("wrong", package("wrong", "1.0.0", '[dependencies]\nother = { git = "{ROOT_URL}/repo" }\n', MAIN)),
                        **under("tagless", package("tagless", "1.0.0", '[dependencies]\nutil = { git = "{ROOT_URL}/repo", tag = "v9" }\n', MAIN)),
                        **under("nowhere", package("nowhere", "1.0.0", '[dependencies]\nutil = { git = "{ROOT_URL}/missing" }\n', MAIN))},
         ["repo"], [("wrong", ["tree"]), ("tagless", ["tree"]), ("nowhere", ["tree"])])


def write_case(directory, files):
    url = "file:///" + directory.replace("\\", "/").lstrip("/")
    for path, text in files.items():
        text = text.replace("{ROOT_URL}", url)
        target = os.path.join(directory, *path.split("/"))
        os.makedirs(os.path.dirname(target), exist_ok=True)
        with open(target, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)


def normalise(text, root, home=None):
    text = text.replace("\r\n", "\n")
    for directory, name in ((root, "<root>"), (os.path.dirname(root), "<work>"), *(((home, "<home>"),) if home else ())):
        for form in (directory, directory.replace("\\", "/"), os.path.realpath(directory), os.path.realpath(directory).replace("\\", "/")):
            text = text.replace(form, name)
    text = re.sub(r"(Finished `[^`]*` profile) \[[^\]]*\] target\(s\) in [0-9.]+s", r"\1 target(s)", text)
    text = re.sub(r"Finished checking in [0-9.]+s", "Finished checking", text)
    # A test run's times (publish's tests).
    text = re.sub(r" \([0-9.]+ ?(ns|µs|us|ms|s)\)", " (<time>)", text)
    text = re.sub(r"finished in [0-9.]+ ?(ns|µs|us|ms|s)", "finished in <time>", text)
    # A git repository's directory in the cache is named with a hash of its URL, which has the case's directory in it.
    text = re.sub(r"-[0-9a-f]{16}([\\/])", r"-<hash>\1", text)
    return text


def run_case(compiler, name, workdir):
    files, steps = CASES[name]
    root = os.path.join(workdir, name)
    home = os.path.join(workdir, "home-" + name)
    if name in GIT_REPOSITORIES:
        # Short, as a checkout's paths are long and Windows' are not.
        home = tempfile.mkdtemp(prefix="sg")
    shutil.rmtree(root, ignore_errors=True)
    shutil.rmtree(home, ignore_errors=True)
    write_case(root, files)
    for repository in GIT_REPOSITORIES.get(name, []):
        where = os.path.join(root, repository)
        fixed = dict(os.environ, GIT_AUTHOR_NAME="sable", GIT_AUTHOR_EMAIL="sable@localhost", GIT_COMMITTER_NAME="sable", GIT_COMMITTER_EMAIL="sable@localhost",
                     GIT_AUTHOR_DATE="2026-01-01T00:00:00Z", GIT_COMMITTER_DATE="2026-01-01T00:00:00Z")
        for command in (["init", "-q", "-b", "main"], ["add", "-A"], ["commit", "-q", "-m", "first"], ["tag", "v1.0.0"]):
            subprocess.run(["git", "-c", "core.autocrlf=false", *command], cwd=where, env=fixed, check=True, capture_output=True)
    environment = dict(os.environ)
    environment["SABLE_HOME"] = home
    environment["SABLE_REGISTRY"] = os.path.join(workdir, "no-registry")
    environment.pop("SABLE_REFERENCE", None)
    outputs = []
    for directory, arguments in steps:
        cwd = os.path.join(root, *directory.split("/"))
        try:
            done = subprocess.run([compiler, *arguments], cwd=cwd, env=environment, capture_output=True, timeout=1200)
            outputs.append((f"{directory}$ sable {' '.join(arguments)}", done.returncode,
                            normalise(done.stdout.decode("utf-8", "replace"), root, home), normalise(done.stderr.decode("utf-8", "replace"), root, home)))
        except subprocess.TimeoutExpired:
            outputs.append((f"{directory}$ sable {' '.join(arguments)}", "timeout", "", ""))
        locks = {}
        for here, _, names in os.walk(root):
            if "target" in os.path.relpath(here, root).split(os.sep):
                continue
            for file in names:
                if file == "sable.lock":
                    path = os.path.join(here, file)
                    with open(path, encoding="utf-8", newline="") as f:
                        locks[os.path.relpath(path, root).replace("\\", "/")] = normalise(f.read(), root)
        outputs.append(("lock files", locks))
        # What 'sable fix' changed: the sources, but what a build wrote.
        if arguments[:1] == ["fix"]:
            sources = {}
            for here, _, names in os.walk(root):
                if "target" in os.path.relpath(here, root).split(os.sep):
                    continue
                for file in names:
                    if file.endswith(".sb"):
                        path = os.path.join(here, file)
                        with open(path, encoding="utf-8", newline="") as f:
                            sources[os.path.relpath(path, root).replace("\\", "/")] = f.read()
            outputs.append(("sources", sources))
    manifests = []
    cached = os.path.join(home, "manifests")
    if os.path.isdir(cached):
        for file in sorted(os.listdir(cached)):
            if file.endswith(".toml"):
                with open(os.path.join(cached, file), encoding="utf-8", newline="") as f:
                    manifests.append(f.read())
    outputs.append(("package.sb manifests", sorted(manifests)))
    return outputs


def main(argv):
    sys.stdout.reconfigure(encoding="utf-8", errors="backslashreplace")
    reference = os.environ.get("SABLE_REFERENCE", os.path.join(ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable"))
    candidate = None
    keep_going = False
    show = False
    jobs = 1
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
        elif argv[i] == "--jobs" and i + 1 < len(argv) and argv[i + 1].isdigit():
            jobs = max(1, int(argv[i + 1]))
            i += 2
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
    scratch = tempfile.mkdtemp(prefix="packagecmp-", dir=os.path.join(ROOT, "target"))
    agreed = 0
    differed = []

    def both(name):
        return (run_case(reference, name, os.path.join(scratch, "reference")),
                run_case(candidate, name, os.path.join(scratch, "candidate")))

    # Each case in directories of its own, so several run at once; the
    # report is in the order of the cases.
    with concurrent.futures.ThreadPoolExecutor(max_workers=jobs) as pool:
        for name, (expected, actual) in zip(names, pool.map(both, names)):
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
                    print(f"  reference: {e!r}")
                    print(f"  candidate: {a!r}", flush=True)
                    break
            if not keep_going:
                pool.shutdown(wait=True, cancel_futures=True)
                break

    print(f"{agreed} of {len(names)} cases agree" + (f"; differ: {', '.join(differed)}" if differed else ""))
    shutil.rmtree(scratch, ignore_errors=True)
    return 0 if not differed else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
