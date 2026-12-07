#!/usr/bin/env python3
"""Compare `sable bindgen` of the C# compiler with the compiler in Sable.

Runs both on the headers the bindgen tests write (BindgenTests.cs,
CppBindgenTests.cs, CliTests.cs: their literals are read from the C#), on
tests/cpp/shelf, on the runtime's own headers and on a few system headers,
and on bad usage. Each case is run by each compiler in the same fresh
directory, so that paths in what they write are the same; standard output,
standard error, the exit status and every file written are compared byte
for byte. Only the name of a temporary directory is masked.

    python -I tools/selfhost/bindgencmp.py --ref <sable> --candidate <sable> [--work <dir>] [--keep]

Run from the repository root. The system headers are found by
--system-include (default: Windows' UCRT where it is, else /usr/include).
"""

import argparse
import glob
import os
import re
import shutil
import subprocess
import sys

ROOT = os.getcwd()

# Where the two are known to differ, and why: the port does not copy a crash.
KNOWN = {
    "unwritable": "the C# dies of an unhandled DirectoryNotFoundException; the port says 'error: cannot write' and exits 1",
}
TESTS = os.path.join(ROOT, "tests", "Sable.CodeGen.Tests")


def literal_at(src, i):
    """The C# string literal starting at or after i (whitespace skipped): its value."""
    while src[i] in " \t\r\n":
        i += 1
    if src.startswith('"""', i):
        quotes = 3
        while src[i + quotes] == '"':
            quotes += 1
        fence = '"' * quotes
        start = i + quotes
        end = src.index(fence, start)
        body = src[start:end]
        if "\n" not in body:
            return body
        # Multi-line: the first line is empty, the last is the closing
        # line's indentation, which every line loses.
        lines = body.split("\n")
        indent = lines[-1]
        out = []
        for line in lines[1:-1]:
            line = line.rstrip("\r")
            out.append(line[len(indent):] if line.startswith(indent) else line.lstrip(" "))
        return "\n".join(out)
    if src[i] == '"':
        out = []
        j = i + 1
        escapes = {"n": "\n", "t": "\t", "r": "\r", "\\": "\\", '"': '"', "0": "\0"}
        while src[j] != '"':
            if src[j] == "\\":
                out.append(escapes[src[j + 1]])
                j += 2
            else:
                out.append(src[j])
                j += 1
        return "".join(out)
    return None


def read(path):
    with open(path, encoding="utf-8", newline="") as f:
        return f.read()


def method(src, name):
    """The text of the C# method of that name, to its next [Fact] or end."""
    start = src.index(name)
    following = src.find("[Fact]", start)
    return src[start:following if following >= 0 else len(src)]


def writes(text):
    """Each fixture.Write(path, literal) in the text: path to contents."""
    files = {}
    for m in re.finditer(r'fixture\.Write\("([^"]+)",', text):
        value = literal_at(text, m.end())
        if value is not None:
            files[m.group(1)] = value
    return files


def cases(system_include):
    found = []
    bindgen = read(os.path.join(TESTS, "BindgenTests.cs"))

    # Bind(fixture, "name", literal): the binding of name.h.
    for m in re.finditer(r'Bind\(fixture, "(\w+)",', bindgen):
        header = m.group(1) + ".h"
        found.append(("bind-" + m.group(1), {header: literal_at(bindgen, m.end())}, [header]))

    library = writes(method(bindgen, "static void WriteLibrary"))
    library = {p: v for p, v in library.items() if p.startswith("include/")}
    found.append(("mylib-dynamic", library, ["include/mylib/mylib.h", "--module", "Mylib", "--bind-from", "include/mylib", "--dynamic", "MyLib"]))
    found.append(("mylib-internal", library, ["include/mylib/mylib.h", "--bind-from", "include/mylib", "--dynamic", "MyLib", "--internal", "-o", "mylib.sb"]))
    found.append(("mylib-cpp-internal", library, ["--cpp", "include/mylib/mylib.h", "--internal"]))
    found.append(("mylib-no-bind-from", library, ["include/mylib/mylib.h"]))
    found.append(("mylib-two", library, ["include/mylib/mylib_core.h", "include/other/extra.h", "--module", "Two"]))

    # --import: another module's types (#583).
    imported = {p: v for p, v in writes(method(bindgen, "ATypeOfAHeaderAnotherModuleBindsIsThatModules")).items() if p.endswith(".h")}
    found.append(("import-other", imported, ["other/other.h", "--module", "Other"]))
    found.append(("import-lib", imported, ["lib/lib.h", "--module", "Lib", "--import", "Other=other", "-o", "lib.sb", "--", "-I", "other"]))
    found.append(("import-lib-internal", imported, ["lib/lib.h", "--import", "Other=other/", "--internal", "--", "-I", "other"]))
    found.append(("import-lib-alone", imported, ["lib/lib.h", "--module", "Lib", "--", "-I", "other"]))
    found.append(("import-usage", imported, ["lib/lib.h", "--import", "other"]))
    found.append(("import-usage-empty", imported, ["lib/lib.h", "--import", "=other"]))
    found.append(("import-cpp", imported, ["--cpp", "lib/lib.h", "--import", "Other=other"]))

    gl = {p: v for p, v in writes(method(bindgen, "GlFoundByItsContextsLoader")).items() if p.startswith("include/")}
    found.append(("gl", gl, ["include/GL/gl.h", "--module", "Gl", "--bind-from", "include/KHR", "--dynamic", "GL"]))
    found.append(("egl", gl, ["include/EGL/egl.h", "--module", "Egl", "--dynamic", "EGL"]))
    found.append(("egl-static", gl, ["include/EGL/egl.h", "--module", "Egl"]))

    cli = read(os.path.join(TESTS, "CliTests.cs"))
    constants = {m.group(1): literal_at(cli, m.end()) for m in re.finditer(r"const string (\w+) = ", cli)}
    found.append(("shapes", {"shapes.h": constants["Header"]}, ["shapes.h"]))
    found.append(("shapes-dynamic", {"shapes.h": constants["Header"]}, ["shapes.h", "--dynamic", "Shapes", "--internal"]))
    found.append(("gpu", {"gpu.h": constants["GpuHeader"]}, ["gpu.h"]))
    android = {"jni.h": constants["JniHeader"], "window.h": constants["WindowHeader"]}
    found.append(("android", android, ["jni.h", "window.h", "--module", "Android", "-o", "android.sb"]))
    found.append(("objc", {"counter.h": constants["ObjCHeader"]}, ["--objc", "counter.h", "--module", "Objects"]))
    app = writes(method(cli, "BindgenOnTheCommandLine"))
    found.append(("app", app, ["app.h", "--module", "AppC", "-o", "app.sb", "--", "-I", "include"]))
    found.append(("app-missing", app, ["app.h"]))

    shelf = os.path.join(ROOT, "tests", "cpp", "shelf", "shelf.h")
    found.append(("shelf", {}, ["--cpp", shelf, "--module", "ShelfCpp", "-o", "ShelfCpp.sb", "--shim", "shim.cpp"]))
    found.append(("shelf-book", {}, ["--cpp", shelf, "--module", "ShelfCpp", "--bind", "shelf::Book", "--", "-fno-exceptions"]))
    found.append(("shelf-cli", {}, ["--cpp", shelf, "--module", "ShelfCpp", "--bind", "shelf::Book,shelf::Colour", "-o", "shelf.sb"]))
    found.append(("shelf-copied", {"shelf.h": read(shelf)}, ["--cpp", "shelf.h", "-o", "shelf.sb"]))
    found.append(("cpp-missing", {}, ["--cpp", "nothing.h"]))
    found.append(("cpp-no-such", {}, ["--cpp", "nothing"]))

    for header in sorted(glob.glob(os.path.join(ROOT, "runtime", "*.h"))):
        found.append(("runtime-" + os.path.basename(header), {}, [header]))
    for name in ["stdio.h", "math.h", "corecrt_math.h", "string.h", "stdlib.h", "time.h", "wchar.h", "ctype.h", "locale.h", "signal.h", "errno.h", "fenv.h", "float.h", "limits.h"]:
        path = os.path.join(system_include, name)
        if os.path.exists(path):
            found.append(("system-" + name, {}, [path]))
    stdio = os.path.join(system_include, "stdio.h")
    if os.path.exists(stdio):
        found.append(("system-stdio-dynamic", {}, [stdio, "--dynamic", "Stdio", "--internal", "--module", "Stdio"]))
        found.append(("system-stdio-math", {}, [stdio, os.path.join(system_include, "math.h"), "-o", "c.sb"]))

    found.append(("usage-none", {}, []))
    found.append(("usage-flag", {}, ["--bogus", "a.h"]))
    found.append(("usage-shim", {"a.h": "int a(void);\n"}, ["a.h", "--shim", "a.cpp"]))
    found.append(("usage-cpp-objc", {}, ["--cpp", "a.h", "--objc"]))
    found.append(("unwritable", {"a.h": "int a(void);\n"}, ["a.h", "-o", "no/such/dir/a.sb"]))
    return found


def snapshot(directory):
    files = {}
    for base, _, names in os.walk(directory):
        for name in names:
            path = os.path.join(base, name)
            with open(path, "rb") as f:
                files[os.path.relpath(path, directory).replace("\\", "/")] = f.read()
    return files


def run(program, directory, files, arguments):
    shutil.rmtree(directory, ignore_errors=True)
    os.makedirs(directory)
    for path, text in files.items():
        full = os.path.join(directory, path)
        os.makedirs(os.path.dirname(full), exist_ok=True)
        with open(full, "w", encoding="utf-8", newline="\n") as f:
            f.write(text)
    before = snapshot(directory)
    done = subprocess.run([program, "bindgen", *arguments], cwd=directory, capture_output=True)
    after = snapshot(directory)
    written = {p: v for p, v in after.items() if before.get(p) != v}
    errors = re.sub(rb"sable-bindgen-[A-Za-z0-9_.-]+", b"sable-bindgen-*", done.stderr)
    return done.stdout, errors, done.returncode, written


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--ref", required=True)
    parser.add_argument("--candidate", required=True)
    parser.add_argument("--work", default=os.path.join(ROOT, "target", "bindgencmp"))
    parser.add_argument("--system-include", default=None)
    parser.add_argument("--keep", action="store_true", help="keep each side's output under --work/out")
    parser.add_argument("--only", default=None, help="a regex of the cases to run")
    options = parser.parse_args()
    system = options.system_include
    if system is None:
        ucrt = sorted(glob.glob(r"C:\Program Files (x86)\Windows Kits\10\Include\*\ucrt"))
        system = ucrt[-1] if ucrt else "/usr/include"

    same = differ = known = 0
    for name, files, arguments in cases(system):
        if options.only and not re.search(options.only, name):
            continue
        directory = os.path.join(options.work, "case")
        a = run(options.ref, directory, files, arguments)
        b = run(options.candidate, directory, files, arguments)
        if options.keep:
            for side, result in (("ref", a), ("candidate", b)):
                out = os.path.join(options.work, "out", name, side)
                os.makedirs(out, exist_ok=True)
                for label, data in (("stdout", result[0]), ("stderr", result[1]), ("status", str(result[2]).encode())):
                    with open(os.path.join(out, label), "wb") as f:
                        f.write(data)
                for path, data in result[3].items():
                    full = os.path.join(out, "files", path)
                    os.makedirs(os.path.dirname(full), exist_ok=True)
                    with open(full, "wb") as f:
                        f.write(data)
        parts = []
        for label, x, y in (("stdout", a[0], b[0]), ("stderr", a[1], b[1]), ("status", a[2], b[2]), ("files", a[3], b[3])):
            if x != y:
                parts.append(label)
        lines = a[0].count(b"\n") + sum(v.count(b"\n") for v in a[3].values())
        if parts and name in KNOWN:
            known += 1
            print(f"known {name}: {', '.join(parts)}: {KNOWN[name]}")
        elif parts:
            differ += 1
            print(f"DIFF  {name}: {', '.join(parts)} (exit {a[2]} vs {b[2]})")
        else:
            same += 1
            print(f"same  {name} (exit {a[2]}, {lines} lines)")
    shutil.rmtree(os.path.join(options.work, "case"), ignore_errors=True)
    print(f"{same} same, {differ} differ, {known} known to differ")
    return 1 if differ else 0


if __name__ == "__main__":
    sys.exit(main())
