#!/usr/bin/env python3
"""Compares the LLVM IR two compilers write, byte for byte (docs/05 §5.8).

A change to the emitter that is to leave what it writes as it is (a file
moved onto LlvmBuilder) is checked with

    python -I -X utf8 tools/llvm/compare-ir.py <old sable> <new sable>

from the repository root, with clang on PATH and <work>, the directory of
'--work' (default target/compare-ir), for what is written: some 10 GB. Both
compile the same sources, this checkout's, library and runtime too:

  compiler  every unit of compiler/, in dev and in release, as it is built
  modules   each library module's tests, as one program, for the host
  examples  each examples/*.sb, for every target
  targets   the modules of '--wide', whose code differs most by target (the
            processors' instructions, C's calls, atomics), for every target
  c         a program made here of C's calling conventions ('c_program'), as
            a program and as a library, for every target and those that
            differ from one of them by little else (EVERY)
  debug     with debug information: each example for every target, in
            DWARF, in CodeView for Windows and with gdb's scripts for Linux,
            and each library module's tests for the host
  plugins   a program made here (PLUGIN) as a plugin, as a program built for
            hot reload and as a patch of it, for every target but WebAssembly:
            each unit, the standard library's too, and what starts a plugin

'--only compiler,examples' runs some of them; '--keep' leaves the files of
those that agree too.

'--api <library>' compares the module the new compiler builds through LLVM's
API, with SABLE_LLVM naming that library, with the text the old one writes
(stage 6, #1171): each is read by the library, simplified ('instsimplify',
for what LLVM's builder folds as it builds) and printed, and compared by what
it defines and declares, function by function, the attribute groups and
nodes it refers to written out in the place of their numbers. Where the
library reads neither, they are compared byte for byte; where it reads only
one, that is a difference. The old and the new compiler may be the same. Exits with 1 where any differs, or where one compiler
writes IR and the other none, having said which and the first line of it.
A program that neither compiles for a target is counted apart.
"""

import argparse
import concurrent.futures
import hashlib
import os
import pathlib
import re
import shutil
import subprocess
import sys

TARGETS = ["x86_64-pc-windows-msvc", "aarch64-pc-windows-msvc", "x86_64-unknown-linux-gnu",
           "aarch64-unknown-linux-gnu", "x86_64-apple-macos", "aarch64-apple-macos", "wasm32-wasi"]
EVERY = TARGETS + ["aarch64-apple-ios", "aarch64-apple-ios-simulator", "aarch64-linux-android", "x86_64-linux-android",
                   "wasm32-browser"]
WIDE = ["Sable.Core", "Sable.Math", "Sable.Crypto", "Sable.Concurrency", "Sable.Interop", "Sable.IO.Hashing",
        "Sable.Collections"]

# What C passes by value, by how a convention may tell it from another: the
# attribute and the fields of a struct.
STRUCTS = {
    "Byte": ("", ["U8"]), "Bytes2": ("", ["I8[2]"]), "Bytes3": ("", ["I8[3]"]), "Bytes5": ("", ["I8[5]"]),
    "Bytes12": ("", ["I8[12]"]), "Bytes16": ("", ["I8[16]"]), "Bytes17": ("", ["I8[17]"]),
    "Flag": ("", ["Bool"]), "Small": ("", ["U8", "Bool", "I16"]), "Half": ("", ["I32"]), "Halves": ("", ["I32", "U32"]),
    "Halves3": ("", ["I32", "I32", "I32"]), "Word": ("", ["Int"]), "Words": ("", ["Int", "UInt"]),
    "Words3": ("", ["Int", "Int", "Int"]), "WordByte": ("", ["Int", "I8"]), "Large": ("", ["Int", "Int", "Int", "I8"]),
    "Float1": ("", ["F32"]), "Float2": ("", ["F32", "F32"]), "Float3": ("", ["F32", "F32", "F32"]),
    "Float4": ("", ["F32", "F32", "F32", "F32"]), "Float5": ("", ["F32", "F32", "F32", "F32", "F32"]),
    "Double1": ("", ["F64"]), "Double2": ("", ["F64", "F64"]), "Double3": ("", ["F64", "F64", "F64"]),
    "Double4": ("", ["F64", "F64", "F64", "F64"]), "Double5": ("", ["F64", "F64", "F64", "F64", "F64"]),
    "FloatDouble": ("", ["F32", "F64"]), "DoubleFloat": ("", ["F64", "F32"]), "FloatInt": ("", ["F32", "I32"]),
    "DoubleInt": ("", ["F64", "I32"]), "WordDouble": ("", ["Int", "F64"]), "DoubleWord": ("", ["F64", "Int"]),
    "FloatsInt": ("", ["F32", "F32", "I32"]), "IntFloats": ("", ["I32", "F32", "F32", "F32"]),
    "FloatArray": ("", ["F32[4]"]), "DoubleArray": ("", ["F64[2]"]), "DoubleArray5": ("", ["F64[5]"]),
    "IntArray": ("", ["I32[4]"]), "WordArray": ("", ["Int[3]"]), "FloatsThenInt": ("", ["F32[2]", "I32"]),
    "Wrapped": ("", ["Half"]), "WrappedDouble": ("", ["Double1"]), "WrappedTwice": ("", ["WrappedDouble"]),
    "NestedFloats": ("", ["Float2", "F32"]), "NestedMixed": ("", ["Halves", "F64"]), "NestedLarge": ("", ["Words", "Double2"]),
    "NestedArray": ("", ["Float2[2]"]), "NestedArrays": ("", ["FloatsThenInt[2]", "U8"]),
    "Packed": ("@packed", ["U8", "Int"]), "PackedFloat": ("@packed", ["U8", "F32"]), "PackedLevel": ("@packed", ["I32", "F32"]),
    "PackedLarge": ("@packed", ["U8", "Int", "Int"]), "Aligned16": ("@align(16)", ["Int"]),
    "Aligned16Words": ("@align(16)", ["Int", "Int"]), "Aligned16Floats": ("@align(16)", ["F32", "F32"]),
    "Aligned16Array": ("@align(16)", ["F32[4]"]), "Aligned16Large": ("@align(16)", ["Int", "Int", "Int"]),
    "Address": ("", ["RawPtr<U8>"]), "WrappedAddress": ("", ["Address"]),
    # C's pointer is no address of Sable's on WebAssembly: these are not there.
    "AddressWord": ("", ["RawPtr<U8>", "Int"]), "AddressDouble": ("", ["RawPtr<U8>", "F64"]),
    "AddressLarge": ("", ["RawPtr<U8>", "Int", "RawPtr<U8>"]),
}
SCALARS = {"I8": "-1", "I16": "-2", "I32": "-3", "Int": "-4", "U8": "1", "U16": "2", "U32": "3", "UInt": "4",
           "F32": "1.5", "F64": "2.5", "Bool": "true", "RawPtr<U8>": "RawPtr<U8>.null"}


def c_program(wasm):
    """Each type, alone, after others, past the registers, before '...' and
    as the result: of a C function called by its name and by its address, of
    an exported one, and of one C is given the address of."""
    structs = {name: what for name, what in STRUCTS.items()
               if not wasm or len(what[1]) == 1 or "RawPtr<U8>" not in what[1]}

    def value(type):
        if type.endswith("]"):
            element, count = type[:-1].split("[")
            return "[" + ", ".join([value(element)] * int(count)) + "]"
        if type in SCALARS:
            return SCALARS[type]
        return f"{type}(" + ", ".join(f"f{i}: {value(f)}" for i, f in enumerate(structs[type][1])) + ")"

    out = ["module CAbi", "", "import Sable.Interop", ""]
    for name, (attribute, fields) in structs.items():
        out += ([attribute] if attribute else []) + [f"struct {name} {{"] + [f"    var f{i}: {f}" for i, f in enumerate(fields)] + ["}", ""]
    main = []
    for type in list(SCALARS) + list(structs):
        calls = []
        name = "Pointer" if type == "RawPtr<U8>" else type
        shapes = {
            "alone": ([type], type),
            "taken": ([type], "()"),
            "integers": (["Int"] * 5 + [type, type, "Int", type], type),
            "floats": (["F64"] * 7 + [type, type, "F32", type], "I8"),
            "between": (["I8", type, "Bool", type, "F32", type, "U16", type, "Words", type], "Double2"),
            "large": ([type, "Large", type, "Float4", type], "Large"),
        }
        for shape, (parameters, result) in shapes.items():
            declared = ", ".join(f"_ p{i}: {p}" for i, p in enumerate(parameters))
            given = ", ".join(value(p) for p in parameters)
            called = f"{shape}_{name}"
            out += [f'@extern("c")', f"unsafe fn c_{called}({declared}) -> {result}", ""]
            out += [f'@export("c", "e_{called}")', f"fn e_{called}({declared}) -> {result} {{"]
            out += ([] if result == "()" else [f"    return {value(result)}"]) + ["}", ""]
            out += [f"fn b_{called}({declared}) -> {result} {{"]
            out += ([] if result == "()" else [f"    return {value(result)}"]) + ["}", ""]
            drop = "" if result == "()" else "_ = "
            calls += [f"{drop}c_{called}({given})", f"{drop}cFunction(b_{called}).function()({given})",
                      f"{drop}cFunction(c_{called}).function()({given})"]
        out += ['@extern("c")', f"unsafe fn c_variadic_{name}(_ p0: {type}, _ p1: Int, _ rest: CVarArg...) -> {type}", ""]
        calls += [f"_ = c_variadic_{name}({value(type)}, 1)",
                  f"_ = c_variadic_{name}({value(type)}, 1, " + ", ".join(
                      v if t.startswith("RawPtr") else f"{v} as {t}" for t, v in SCALARS.items()) + ")"]
        out += [f"unsafe fn calls_{name}() {{"] + ["    " + line for line in calls] + ["}", ""]
        main += [f"calls_{name}()"]
    if wasm:
        out += ['@extern("js", "page.draw")', "fn draw(_ at: F64, _ shown: Bool) -> I8", "", '@extern("js", "now")', "fn now() -> F64", "",
                '@export("js", "frame")', "fn frame(_ at: F64) {", "}", ""]
        main += ["_ = draw(now(), true)"]
    out += ["fn main() {", "    unsafe {"] + ["        " + line for line in main] + ["    }", "}", ""]
    return "\n".join(out)


# What a plugin, a hot program or a patch reaches of the runtime and of the
# other units: functions of every kind of result and parameter, a class, what
# a program calls by its type, globals set up at once, on first use and never,
# a task, errors, a string, and vectors in a function compiled for each width.
PLUGIN = """module Plugged

import Sable.Collections
import Sable.Text

public protocol Filter {
    fn apply(_ value: any Any) -> any Any
}

@reflectable(callable)
public struct Upper: Filter {
    public init() { }

    public fn apply(_ value: any Any) -> any Any => "\\(value)".uppercased()
}

struct Large {
    var a: Int
    var b: F64
    var c: String
    var d: Int
}

struct Refused: Error {
    let why: String
}

class Counter {
    var count: Int = 0
    weak var last: Counter? = none

    fn next(_ by: Int) -> Int {
        count += by
        return count
    }
}

class Doubled: Counter {
    override fn next(_ by: Int) -> Int => super.next(by * 2)
}

var counter = 10
var counters: Counter[>..] = []
let names: Dictionary<String, Int> = ["one": 1, "two": 2]
let table: Int[4] = [1, 2, 3, 4]

@vectorised
fn sum(_ values: I32[:]) -> Int {
    var total = 0
    for value in values {
        total += Int(value)
    }

    return total
}

@vectorised
fn doubled(_ values: SIMD<I32, 8>, _ by: Int) -> SIMD<I32, 8> => values + values

fn flag(_ value: Bool, _ small: I8, _ half: F32) -> Bool => value && small > 0 && half > 0.5

fn large(_ value: Large) -> Large => Large(a: value.d, b: value.b * 2.0, c: value.c + "!", d: value.a)

fn refuses(_ value: Int) throws(Refused) -> String {
    if value > counter {
        throw Refused(why: "\\(value)")
    }

    return "\\(names["one"] ?? 0)"
}

fn generic<T: Equatable>(_ a: T, _ b: T) -> T? => a == b ? a : none

async fn later(_ value: Int) -> Int => value + table[value & 3]

async fn main() {
    counters.append(Doubled())
    counter += counters[0].next(2)
    let add = { (n: Int) in n + counter }
    print("\\(add(1)) \\(flag(true, 1, 0.75)) \\(sum([1, 2, 3]))")
    print(large(Large(a: 1, b: 2.0, c: "three", d: 4)).c)
    print((try? refuses(100)) ?? "refused")
    print(doubled(SIMD<I32, 8>(repeating: 2), 1).reduceMax())
    print(generic("a", "a") ?? "none")
    print(await later(3))
    print(Upper().apply("upper"))
}
"""


class Library:
    """LLVM's library, sable-llvm (SABLE_LLVM), which reads IR and prints it
    as LLVM does, so that two modules differ in what is in them alone."""

    def __init__(self, path):
        import ctypes
        self.ctypes = ctypes
        c = self.c = ctypes.CDLL(path)
        p = ctypes.c_void_p
        for name, result, arguments in [
            ("LLVMContextCreate", p, []), ("LLVMContextDispose", None, [p]),
            ("LLVMCreateMemoryBufferWithMemoryRangeCopy", p, [ctypes.c_char_p, ctypes.c_size_t, ctypes.c_char_p]),
            ("LLVMParseIRInContext", ctypes.c_int, [p, p, ctypes.POINTER(p), ctypes.POINTER(ctypes.c_char_p)]),
            ("LLVMCreatePassBuilderOptions", p, []), ("LLVMDisposePassBuilderOptions", None, [p]),
            ("LLVMRunPasses", p, [p, ctypes.c_char_p, p, p]), ("LLVMPrintModuleToString", p, [p]),
            ("LLVMDisposeMessage", None, [p]), ("LLVMDisposeModule", None, [p]),
        ]:
            function = getattr(c, name)
            function.restype, function.argtypes = result, arguments

    def normalised(self, text, passes=b"function(instsimplify)"):
        """The module as LLVM prints it, after 'instsimplify' (what LLVM's
        builder folds as it builds, the text leaves to the optimiser), or none
        where LLVM does not read it, with why."""
        c, ctypes = self.c, self.ctypes
        context = c.LLVMContextCreate()
        try:
            buffer = c.LLVMCreateMemoryBufferWithMemoryRangeCopy(text, len(text), b"ir")
            module, message = ctypes.c_void_p(), ctypes.c_char_p()
            if c.LLVMParseIRInContext(context, buffer, ctypes.byref(module), ctypes.byref(message)):
                return None, (message.value or b"").decode("utf8", "replace")
            options = c.LLVMCreatePassBuilderOptions()
            c.LLVMRunPasses(module, passes, None, options)
            c.LLVMDisposePassBuilderOptions(options)
            printed = c.LLVMPrintModuleToString(module)
            result = ctypes.string_at(printed)
            c.LLVMDisposeMessage(printed)
            c.LLVMDisposeModule(module)
            return result, ""
        finally:
            c.LLVMContextDispose(context)


def type_end(line, at):
    """Where the LLVM type written at 'at' ends."""
    opening = {"{": "}", "[": "]", "<": ">"}
    if line[at] in opening:
        depth, i = 0, at
        while i < len(line):
            if line[i] in "{[<":
                depth += 1
            elif line[i] in "}]>":
                depth -= 1
                if depth == 0:
                    return i + 1
            i += 1
        raise ValueError(line)
    if line.startswith('%"', at):
        return line.index('"', at + 2) + 1
    i = at
    while i < len(line) and line[i] not in " ,":
        i += 1
    return i


def type_parts(text):
    """The types a struct, an array or a vector is made of, by index."""
    if text.startswith("<{"):
        inner = text[2:-2]
    elif text[0] in "[<":
        element = text[1:-1].split(" x ", 1)[1].strip()
        return lambda k: element
    else:
        inner = text[1:-1]
    parts, i, inner = [], 0, inner.strip()
    while i < len(inner):
        end = type_end(inner, i)
        parts.append(inner[i:end])
        i = end + 2
    return lambda k: parts[k]


STEP = re.compile(r"^(\s+)%(\S+) = (extractvalue|insertvalue) (.*)$")


def steps(text):
    """The text's 'extractvalue' and 'insertvalue' of a path of more than one
    step, an instruction a step, named as the builder over LLVM's API names
    them (LlvmBuilder.nativePart, nativeSetPart)."""
    if not re.search(rb"(?:extract|insert)value .*, \d+, \d+", text):
        return text
    lines = text.decode("utf8").split("\n")
    named = {m.group(1): m.group(2) for m in re.finditer(r"^(%\S+) = type (.*)$", "\n".join(lines), re.M)}

    def part(type, k):
        while type.startswith("%"):
            type = named[type]
        return type_parts(type)(k)

    out = []
    for line in lines:
        m = STEP.match(line)
        if not m:
            out.append(line)
            continue
        indent, final, operation, rest = m.groups()
        try:
            end = type_end(rest, 0)
            type, after = rest[:end], rest[end + 1:]
            whole, after = after.split(", ", 1)
            value_type = value = None
            if operation == "insertvalue":
                end = type_end(after, 0)
                value_type = after[:end]
                value, after = after[end + 1:].split(", ", 1)
            path, tail = [], ""
            for piece in after.split(", "):
                if not tail and piece.isdigit():
                    path.append(int(piece))
                else:
                    tail += ", " + piece
            if len(path) < 2:
                out.append(line)
                continue

            def step(kind, depth):
                return f'%"{final[1:-1]}.{kind}{depth}"' if final.startswith('"') else f"%{final}.{kind}{depth}"
            types, at = [type], whole
            for depth in range(1, len(path)):
                out.append(f"{indent}{step('e', depth)} = extractvalue {types[-1]} {at}, {path[depth - 1]}{tail}")
                types.append(part(types[-1], path[depth - 1]))
                at = step("e", depth)
            if operation == "extractvalue":
                out.append(f"{indent}%{final} = extractvalue {types[-1]} {at}, {path[-1]}{tail}")
                continue
            given_type, given = value_type, value
            for depth in range(len(path) - 1, 0, -1):
                out.append(f"{indent}{step('i', depth)} = insertvalue {types[depth]} {step('e', depth)}, {given_type} {given}, {path[depth]}{tail}")
                given_type, given = types[depth], step("i", depth)
            out.append(f"{indent}%{final} = insertvalue {type} {whole}, {given_type} {given}, {path[0]}{tail}")
        except (ValueError, KeyError, IndexError):
            out.append(line)
    return "\n".join(out).encode("utf8")


ATTRIBUTES = re.compile(rb"^attributes #(\d+) = \{ (.*) \}$", re.M)
METADATA = re.compile(rb"^!(\d+) = (.*)$", re.M)
REFERENCE = re.compile(rb"!(\d+)\b")
GROUP = re.compile(rb"#(\d+)\b")


def entities(text, depth=4):
    """A module as LLVM printed it, by what it defines or declares: each
    function, variable, alias, named type and named node, its attribute groups
    and its nodes written out (to 'depth') in the place of their numbers,
    which differ with the order they were made in."""
    # What docs/05 §5.8 explains, which the C API cannot leave out: a
    # pointer's address space and a subrange's lower bound, each 0.
    text = text.replace(b", dwarfAddressSpace: 0", b"")
    text = re.sub(rb"(!DISubrange\(count: [^,)]+), lowerBound: 0\)", rb"\1)", text)
    # And what the C API cannot give: a file's source (DWARF 5's, which
    # LLVMDIBuilderCreateFile takes none of) and a trampoline's target.
    text = re.sub(rb', source: "[^"]*"', b"", text)
    text = re.sub(rb', targetFuncName: "[^"]*"', b"", text)
    # A subprogram's empty list of what it keeps is as none.
    empty = set(re.findall(rb"^!(\d+) = !\{\}$", text, re.M))
    text = re.sub(rb", retainedNodes: !(\d+)(?=[,)])", lambda m: b"" if m.group(1) in empty else m.group(0), text)
    groups = {m.group(1): m.group(2) for m in ATTRIBUTES.finditer(text)}
    nodes = {m.group(1): m.group(2) for m in METADATA.finditer(text)}
    memo = {}

    def node(number, left, seen):
        if left == 0 or number in seen or number not in nodes:
            return b"!_"
        key = (number, left)
        if key not in memo:
            inner = seen | {number}
            memo[key] = REFERENCE.sub(lambda m: node(m.group(1), left - 1, inner), nodes[number])
        return memo[key]

    def outside(line):
        line = GROUP.sub(lambda m: b"{" + groups.get(m.group(1), m.group(0)) + b"}", line) if b"#" in line else line
        return REFERENCE.sub(lambda m: node(m.group(1), depth, frozenset()), line) if b"!" in line else line

    def written(line):
        # Not inside a string: c"...", or a name in quotes.
        if b'"' not in line:
            return outside(line)
        pieces = line.split(b'"')
        return b'"'.join(outside(p) if i % 2 == 0 else p for i, p in enumerate(pieces))

    # Each entity kept as a digest of what it is written out as, and the
    # lines it is made of, written out again where it is to be shown: a
    # module with debug information written out whole does not fit in memory.
    found, made = Entities(), {}
    lines = text.split(b"\n")
    i = 0
    while i < len(lines):
        line = lines[i]
        i += 1
        if line.startswith(b"define "):
            start = i - 1
            while i < len(lines) and lines[i] != b"}":
                i += 1
            body = range(start, i)
            i += 1
            name = re.search(rb"@(\"[^\"]*\"|[^\s(]+)\(", line)
            key = b"define " + (name.group(1) if name else line)
        elif line.startswith(b"declare "):
            name = re.search(rb"@(\"[^\"]*\"|[^\s(]+)\(", line)
            key, body = b"declare " + (name.group(1) if name else line), range(i - 1, i)
        elif line.startswith((b"@", b"%", b"$")) or (line.startswith(b"!") and not line[1:2].isdigit()):
            key, body = line.split(b" = ")[0], range(i - 1, i)
        else:
            continue
        digest = hashlib.blake2b(digest_size=16)
        for k in body:
            digest.update(written(lines[k]))
            digest.update(b"\n")
        found[key] = digest.digest()
        made[key] = body
        if len(memo) > 200000:
            memo.clear()
    found.text = lambda key: b"\n".join(written(lines[k]) for k in made[key]) if key in made else None
    return found


class Entities(dict):
    """What 'entities' finds: a digest by key, and 'text(key)' written out."""
    text = None


class Comparison:
    def __init__(self, old, new, work, keep, api=None):
        self.compilers = {"old": old, "new": new}
        self.work = work
        self.keep = keep
        self.same = self.bytes = 0
        self.different = []
        self.neither = []
        # Over LLVM's API: the library, and how many functions, variables and
        # nodes agree, and which differ, by what they are.
        self.api = api
        self.library = Library(api) if api else None
        self.alike = 0
        self.combined = 0
        self.unlike = {}

    def sable(self, side, arguments, cwd=None, home=None, **more):
        # A cache of its own: what the other's build kept would leave a unit
        # unwritten.
        environment = dict(os.environ, SABLE_HOME=str(self.work / (home or "home-" + side)),
                           SABLE_LIBRARY_SOURCE=str(pathlib.Path.cwd()), **more)
        environment.pop("SABLE_LLVM", None)
        if self.api and side == "new":
            environment["SABLE_LLVM"] = self.api
        done = subprocess.run([self.compilers[side]] + arguments, cwd=cwd, env=environment,
                              stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf8", errors="replace")
        return done.returncode, done.stdout + done.stderr

    def files(self, name, old, new, why="", but=None):
        """One program's, or unit's, two files: compared, and gone where they
        agree. 'but': what each compiler has of its own."""
        if not old.exists() and not new.exists():
            self.neither.append((name, why))
            return
        if not old.exists() or not new.exists():
            self.different.append(name)
            print(f"  {name}: only the {'old' if old.exists() else 'new'} compiler wrote IR\n{why}")
            return
        a, b = old.read_bytes(), new.read_bytes()
        if but:
            a, b = but.sub(b"", a), but.sub(b"", b)
        if self.library and a != b:
            self.apart(name, old, new, a, b)
            return
        if a == b:
            self.same += 1
            self.bytes += len(a)
            if not self.keep:
                old.unlink()
                new.unlink()
            return
        self.different.append(name)
        left, right = a.split(b"\n"), b.split(b"\n")
        at = next((i for i, (x, y) in enumerate(zip(left, right)) if x != y), min(len(left), len(right)))
        print(f"  {name}: line {at + 1}")
        for side, lines in (("old", left), ("new", right)):
            print(f"    {side}: {lines[at][:300].decode('utf8', 'replace') if at < len(lines) else '(no line)'}")

    def apart(self, name, old, new, a, b):
        """Two modules, one written as text and one built through LLVM's
        API, compared by what they define and declare."""
        a, b = steps(a), steps(b)
        # The module built through the API carries the target's layout and
        # triple; the text has them only once clang is to read it. Without
        # them LLVM would read the text by its default layout.
        for header in (b"target datalayout = ", b"target triple = "):
            if header not in a:
                line = next((l for l in b.split(b"\n") if l.startswith(header)), None)
                if line is not None:
                    a = line + b"\n" + a
        (left, why), (right, said) = self.library.normalised(a), self.library.normalised(b)
        if left is None or right is None:
            self.different.append(name)
            print(f"  {name}: LLVM reads {'neither' if left is None and right is None else 'the old' if right is None else 'the new'}"
                  f" compiler's alone: {(why or said).splitlines()[0] if (why or said) else ''}")
            return
        one, other = entities(left), entities(right)
        unlike = [key for key in sorted(one.keys() | other.keys()) if one.get(key) != other.get(key)]
        if any(key.startswith(b"define ") for key in unlike):
            # A path of more than one step is a step an instruction through
            # the C API: 'instcombine' makes the steps one again, and what
            # else it does it does to both.
            combined = [self.library.normalised(side, b"function(instsimplify,instcombine<no-verify-fixpoint>)")[0] for side in (a, b)]
            if combined[0] is not None and combined[1] is not None:
                once, twice = entities(combined[0]), entities(combined[1])
                folded = [key for key in unlike if key.startswith(b"define ") and once.get(key) == twice.get(key)]
                self.combined += len(folded)
                unlike = [key for key in unlike if key not in folded]
        self.alike += sum(1 for key in one if key not in unlike and key.startswith(b"define "))
        if not unlike:
            self.same += 1
            self.bytes += len(a)
            if not self.keep:
                old.unlink()
                new.unlink()
            return
        self.different.append(name)
        for key in unlike:
            self.unlike.setdefault(key, []).append(name)
        print(f"  {name}: {len(unlike)} unlike, as {', '.join(k.decode('utf8', 'replace')[:80] for k in unlike[:4])}")
        key = unlike[0]
        x, y = (one.text(key) or b"(none)").split(b"\n"), (other.text(key) or b"(none)").split(b"\n")
        at = next((i for i, (l, r) in enumerate(zip(x, y)) if l != r), min(len(x), len(y)))
        for side, lines in (("old", x), ("new", y)):
            print(f"    {side}: {lines[at][:300].decode('utf8', 'replace') if at < len(lines) else '(no line)'}")

    def program(self, name, arguments, output_option, but=None, **more):
        def write(side):
            written = self.work / side / (name.replace("/", "_") + ".ll")
            written.parent.mkdir(parents=True, exist_ok=True)
            written.unlink(missing_ok=True)
            code, said = self.sable(side, arguments + ["--emit", "llvm-ir", output_option, str(written)], **more)
            if code != 0:
                written.unlink(missing_ok=True)
                return written, "\n".join(said.strip().splitlines()[:6])
            return written, ""

        with concurrent.futures.ThreadPoolExecutor(2) as both:
            (old, old_why), (new, new_why) = both.map(write, ["old", "new"])
        self.files(name, old, new, old_why or new_why, but=but)

    def stand_in(self):
        """A program to give as clang, which keeps the IR it is handed."""
        stand_in = self.work / ("clang.exe" if os.name == "nt" else "clang-stand-in")
        code, said = self.sable("old", ["build", "tools/llvm/stand-in-clang.sb", "-o", str(stand_in)])
        if code != 0:
            sys.exit("tools/llvm/stand-in-clang.sb: " + said)
        return str(stand_in)

    def plugins(self):
        """The units a build of PLUGIN hands clang, in each of its forms."""
        stand_in = self.stand_in()
        source = self.work / "plugged.sb"
        source.write_text(PLUGIN, encoding="utf8", newline="\n")
        # The hash of the compiler in a manifest, and where it unpacked the library.
        own = re.compile(rb"toolchain [0-9a-f]{64}|home-plugins-(old|new)")
        for side in self.compilers:
            shutil.rmtree(self.work / ("home-plugins-" + side), ignore_errors=True)
        for target in TARGETS:
            if target.startswith("wasm32"):
                continue
            for form, options in {"plugin": ["--emit", "plugin"], "hot": ["--hot"], "patch": ["--emit", "patch"]}.items():
                for debug in [[], ["-g"]]:
                    name = f"{form}{''.join(debug)}-{target}"
                    units = {}

                    def build(side):
                        units[side] = self.work / side / name
                        shutil.rmtree(units[side], ignore_errors=True)
                        units[side].mkdir(parents=True)
                        return self.sable(side, ["build", str(source), "--target", target, "-o", str(self.work / ("plugged-" + side))] + options + debug,
                                          home="home-plugins-" + side, CC=stand_in, SABLE_IR_OUT=str(units[side]))

                    with concurrent.futures.ThreadPoolExecutor(2) as both:
                        (_, said), _ = both.map(build, ["old", "new"])
                    names = sorted({p.name for side in units.values() for p in side.iterdir()})
                    if not names:
                        self.neither.append((name, "\n".join(said.strip().splitlines()[:6])))
                    for unit in names:
                        self.files(f"{name}/{unit}", units["old"] / unit, units["new"] / unit, but=own)

    def compiler(self):
        """compiler/ is a package: its units are what its build hands clang."""
        stand_in = self.stand_in()
        for profile in ["dev", "release"]:
            units = {}
            for side in self.compilers:
                units[side] = self.work / side / ("compiler-" + profile)
                shutil.rmtree(units[side], ignore_errors=True)
                units[side].mkdir(parents=True)
                # One after the other in one place, from nothing, so that a
                # path in the IR is the same one.
                sources = self.work / "sources"
                shutil.rmtree(sources, ignore_errors=True)
                shutil.rmtree(self.work / "home", ignore_errors=True)
                for embedded in ["compiler", "lib", "runtime", "docs", "tools/lldb", "tools/gdb"]:
                    shutil.copytree(embedded, sources / embedded, ignore=shutil.ignore_patterns("target"))
                code, said = self.sable(side, ["-j", "2", "build", "--timings"] + (["--release"] if profile == "release" else []),
                                        cwd=sources / "compiler", home="home", CC=stand_in, SABLE_IR_OUT=str(units[side]))
                wrote = len(list(units[side].iterdir()))
                print(f"  compiler, {profile}, {side}: {wrote} units, exit status {code}")
                for line in said.splitlines():
                    if line.strip().startswith(("emit", "IR emitted")):
                        print("    " + line.strip())
                if wrote == 0:
                    print(said[:2000])
            names = sorted({p.name for side in units.values() for p in side.iterdir()})
            if not names:
                self.different.append("compiler-" + profile)
            for name in names:
                self.files(f"compiler-{profile}/{name}", units["old"] / name, units["new"] / name)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("old")
    parser.add_argument("new")
    parser.add_argument("--work", default="target/compare-ir")
    parser.add_argument("--only", default="compiler,modules,examples,targets,debug,c,plugins")
    parser.add_argument("--wide", default=",".join(WIDE))
    parser.add_argument("--module", action="append", help="these library modules alone")
    parser.add_argument("--keep", action="store_true")
    parser.add_argument("--api", help="LLVM's library: the new compiler builds through its API (SABLE_LLVM)")
    given = parser.parse_args()
    work = pathlib.Path(given.work).resolve()
    work.mkdir(parents=True, exist_ok=True)
    comparison = Comparison(str(pathlib.Path(given.old).resolve()), str(pathlib.Path(given.new).resolve()), work, given.keep,
                            str(pathlib.Path(given.api).resolve()) if given.api else None)
    parts = given.only.split(",")
    if "compiler" in parts:
        comparison.compiler()
    if "examples" in parts:
        for example in sorted(pathlib.Path("examples").glob("*.sb")):
            for target in TARGETS:
                comparison.program(f"{example.stem}-{target}", ["build", example.as_posix(), "--target", target], "-o")
    tests = sorted(p for p in pathlib.Path("tests/lib").iterdir() if p.is_dir() and any(p.rglob("*.sb")))
    if "modules" in parts:
        for tested in tests:
            if not given.module or tested.name in given.module:
                comparison.program(tested.name, ["test", tested.as_posix()], "--harness-out")
    if "targets" in parts:
        for tested in tests:
            if tested.name in given.wide.split(","):
                for target in TARGETS:
                    comparison.program(f"{tested.name}-{target}", ["test", tested.as_posix(), "--target", target], "--harness-out")
    if "debug" in parts:
        # Where each compiler unpacked the library, which CodeView names.
        home = re.compile(rb"home-(old|new)")
        for example in sorted(pathlib.Path("examples").glob("*.sb")):
            for target in TARGETS:
                comparison.program(f"{example.stem}-g-{target}", ["build", example.as_posix(), "--target", target, "-g"], "-o", but=home)
        for tested in tests:
            if not given.module or tested.name in given.module:
                comparison.program(tested.name + "-g", ["test", tested.as_posix(), "-g"], "--harness-out", but=home)
    if "c" in parts:
        stand_in = comparison.stand_in()
        standard = work / "standard"
        standard.mkdir(exist_ok=True)
        for target in EVERY:
            wasm = target.startswith("wasm32")
            source = work / ("c-wasm.sb" if wasm else "c.sb")
            source.write_text(c_program(wasm), encoding="utf8", newline="\n")
            comparison.program(f"c-program-{target}", ["build", str(source), "--target", target], "-o")
            if not wasm:
                # A plugin, the library whose IR is printed, and which has the
                # standard library's built and linked first: not for this
                # host's clang to do for every target.
                comparison.program(f"c-library-{target}", ["build", str(source), "--target", target, "--emit", "plugin"], "-o",
                                   CC=stand_in, SABLE_IR_OUT=str(standard))
    if "plugins" in parts:
        comparison.plugins()
    for name, why in comparison.neither:
        print(f"  {name}: neither compiler wrote IR\n    " + why.replace("\n", "\n    "))
    print(f"{comparison.same} alike, {comparison.bytes / 1e6:.0f} MB; {len(comparison.different)} different; "
          f"{len(comparison.neither)} that neither compiles")
    if comparison.library:
        # What differs, by its kind: a function's name without what makes it
        # one of many (a specialisation's types, a closure's number).
        kinds = {}
        for key, names in comparison.unlike.items():
            kind = re.sub(rb"[0-9]+|<[^>]*>", b"", key)[:60]
            kinds[kind] = kinds.get(kind, 0) + len(names)
        print(f"{comparison.alike} functions alike in modules that differ elsewhere or not at all, "
              f"{comparison.combined} of them only once 'instcombine' has run; "
              f"{sum(len(n) for n in comparison.unlike.values())} definitions or declarations unlike")
        for kind, count in sorted(kinds.items(), key=lambda kv: -kv[1])[:40]:
            print(f"  {count:6} {kind.decode('utf8', 'replace')}")
    sys.exit(1 if comparison.different or comparison.same == 0 else 0)


main()
