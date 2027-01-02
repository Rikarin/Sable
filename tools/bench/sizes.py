"""The size of the programs the compiler makes, branch over base (#6556).

tools/bench/compare.py --base builds each program of PROGRAMS with both
compilers, for Linux, Windows and wasm32 from whichever machine it runs on,
and holds each part of what is made to the base's: the code, the data, the
debug information, and the rest (symbols, relocations and headers). Most
builds are objects ('--emit obj'), which need no linker, no C library and no
more than seconds, and are the same on every machine.

What is read here is ELF, COFF, PE and wasm, by hand: a runner has not each
target's tools. The symbols say what kind of thing grew, by their
names (docs/05 §5.4, "Symbols"): '$debugdescribe', '$boxer', 'witnesses'.
"""

import collections
import contextlib
import os
import pathlib
import platform
import re
import struct
import subprocess
import sys
import threading

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.append(str(ROOT / "tools"))
import process_tree  # noqa: E402
GROUPS = ("code", "data", "debug", "other")
# What a part may grow by: --size-tolerance percent, or this many bytes
# where that is more, as one check more in 'print' is not 1% of any program
# but the smallest.
LEAST_RISE = 256
MOST_KINDS = 6  # named of a part that grew

LINUX, WINDOWS, WASM = "x86_64-unknown-linux-gnu", "x86_64-pc-windows-msvc", "wasm32-wasi"
# How each program is built: a name for it, and the arguments.
BUILDS = {
    "linux -O0 -g": ["--emit", "obj", "--target", LINUX, "-O0", "-g"],
    "linux -O2": ["--emit", "obj", "--target", LINUX, "-O2"],
    "linux -Os": ["--emit", "obj", "--target", LINUX, "-Os"],
    "windows -O0 -g": ["--emit", "obj", "--target", WINDOWS, "-O0", "-g"],
    "windows -O2": ["--emit", "obj", "--target", WINDOWS, "-O2"],
    "wasm32 -O0 -g": ["--emit", "obj", "--target", WASM, "-O0", "-g"],
    "wasm32 -O2": ["--emit", "obj", "--target", WASM, "-O2"],
    # With the C runtime, which no object has.
    "linux linked -O2": ["--target", LINUX, "-O2"],
    # Linked, though it is the program's own part that is looked at: that is
    # what the library, linked, does not export (#6630).
    "linux shared -O0 -g": ["--shared-libraries", "--target", LINUX, "-O0", "-g"],
}
LINKED = ("linux linked -O2", "linux shared -O0 -g")
# The seconds a build may take: several times what the whole standard library's does.
LIMIT = 1800
# The whole standard library, compiled at once by every thread there is.
ONE_AT_A_TIME = threading.Lock()
OBJECTS = [build for build in BUILDS if build not in LINKED]


def many_types(count=60):
    """A program that names many types, each as an optional, in an array and
    in a generic type, and casts them to a protocol every optional is one of:
    a table made for each such type is a few bytes in a program of few, and
    made one of many half as large again (#6537)."""
    lines = ["module Examples.ManyTypes", "", "protocol Sized {", "    fn sized() -> Int", "}", "",
             "extension Optional: Sized {", "    fn sized() -> Int {", "        if let _ = self {", "            return 1", "        }", "", "        return 0", "    }", "}", "",
             "struct Pair<A, B> {", "    let first: A", "    let second: B", "}", "",
             "extension Pair: Sized {", "    fn sized() -> Int => 2", "}", "",
             "@inline(never)", "fn sizeOf(_ value: any Any) -> Int => (value as? any Sized)?.sized() ?? -1", ""]
    for i in range(count):
        lines += [f"struct Point{i} {{", "    let x: Int", "    let y: String", "}", "",
                  f"union Choice{i} {{", "    Nothing", f"    Held(Point{i})", "}", "",
                  f"fn use{i}() -> Int {{", f'    let point = Point{i}(x: {i}, y: "{i}")', f"    let maybe: Point{i}? = point",
                  f"    let choice: Choice{i}? = .Held(point)", "    let pair = Pair(first: maybe, second: [point])",
                  "    return sizeOf(maybe) + sizeOf([point]) + sizeOf(choice) + sizeOf(pair) + sizeOf([pair])", "}", ""]
    lines += ["fn main() {", "    var sum = 0", *(f"    sum += use{i}()" for i in range(count)), "    print(sum)", "}"]
    return "\n".join(lines) + "\n"


# Each program: its source, a file of examples/ or what makes it, and its
# builds. A larger example (12-mediator, 09-todo-api) takes a minute a build.
PROGRAMS = {
    "hello": ("01-hello.sb", [*OBJECTS, "linux linked -O2"]),
    "memory-tiers": ("03-memory-tiers.sb", OBJECTS),
    "many-types": (many_types, OBJECTS),
    # hello again, and the shared library it is linked against, of all the
    # standard library: minutes, where the others take seconds. The fourth of
    # them, so that compare.py's fourth shard of four, the shortest, has it.
    "shared": ("01-hello.sb", ["linux shared -O0 -g"]),
    "shop": ("06-shop.sb", ["linux -O0 -g", "linux -O2", "linux -Os", "windows -O2", "wasm32 -O2"]),
}


class Size:
    """What a file is made of: the bytes of each group, and in each those of
    its sections, and the bytes and number of its symbols by their kind."""

    def __init__(self, total):
        self.groups = dict.fromkeys(GROUPS, 0)
        self.sections = {group: collections.Counter() for group in GROUPS}
        self.kinds = {group: collections.defaultdict(lambda: [0, 0]) for group in GROUPS}
        self.total = total

    def section(self, group, name, size):
        self.groups[group] += size
        self.sections[group][name] += size

    def symbol(self, group, name, size):
        kind = self.kinds[group][kind_of(name)]
        kind[0] += size
        kind[1] += 1

    def finish(self):
        """What is in no section: the headers, and in COFF the symbols."""
        rest = self.total - sum(self.groups.values())
        if rest > 0:
            self.section("other", "headers and tables", rest)
        return self


def words():
    """The words and modules a symbol is shortened by: compiler/src/CodeGen/SymbolNames.sb's own."""
    text = (ROOT / "compiler" / "src" / "CodeGen" / "SymbolNames.sb").read_text(encoding="utf-8")
    return dict(re.findall(r"\(code: '(\w)', text: \"([\w.]+)\"\)", text))


WORDS = words()


def kind_of(symbol):
    """The kind of thing a symbol names: '$debugdescribe' of 'sable.$debugdescribe$Shop.Order',
    'witnesses' of 'sable.~A.~a.Int.~a.Equatable', and of a function its module."""
    if not symbol.startswith("sable."):
        if symbol.startswith("sable_"):
            return "the C runtime"
        found = re.match(r"\.L\.?[A-Za-z]+", symbol)
        return found.group() if found else "other symbols"
    name = re.sub(r"~(\w)", lambda each: WORDS.get(each.group(1), each.group()), symbol[len("sable."):])
    if name.startswith("$"):
        found = re.match(r"(?:\$[a-z]+\b)+", name)
        return found.group() if found else "$"
    parts = re.match(r"\w*(?:\.\w+)?", name).group().split(".")
    if parts[0][:1].islower():
        return parts[0]
    return "functions of " + (".".join(parts) if parts[0] == "Sable" else parts[0] or "types")


def text_at(data, offset):
    return data[offset:data.index(b"\0", offset)].decode("utf-8", "replace")


def is_debug(name):
    return name.startswith((".debug", ".zdebug", ".gdb_index", "__debug"))


def read_elf(data):
    size = Size(len(data))
    if data[4] != 2 or data[5] != 1:
        raise ValueError("not a 64-bit little-endian ELF file")
    table, = struct.unpack_from("<Q", data, 40)
    entry, count, names_at = struct.unpack_from("<HHH", data, 58)
    # name, type, flags, address, offset, size, link, info, alignment, entry size
    headers = [struct.unpack_from("<IIQQQQIIQQ", data, table + at * entry) for at in range(count or 1)]
    if count == 0:  # more than 65,279 sections: the first header has the numbers
        count = headers[0][5]
        headers = [struct.unpack_from("<IIQQQQIIQQ", data, table + at * entry) for at in range(count)]
    if names_at == 0xFFFF:
        names_at = headers[0][6]
    names = [text_at(data, headers[names_at][4] + header[0]) for header in headers]
    groups = []
    for header, name in zip(headers, names):
        kind, flags = header[1], header[2]
        if is_debug(name):
            group = "debug"
        elif flags & 2 and kind in (4, 9):  # SHT_RELA, SHT_REL: what the loader reads
            group = "data"
        elif flags & 2:
            group = "code" if flags & 4 else "data"
        else:
            group = "other"
        groups.append(group)
        if kind not in (0, 8):  # SHT_NULL, SHT_NOBITS: no bytes of the file
            size.section(group, re.match(r"(?:\.rela)?\.(?:data\.rel\.ro|\w+)|.*", name).group(), header[5])
    for index, header in enumerate(headers):
        if header[1] == 2:  # SHT_SYMTAB
            strings = headers[header[6]][4]
            more = next((each[4] for each in headers if each[1] == 18 and each[6] == index), None)  # SHT_SYMTAB_SHNDX
            for number in range(header[5] // 24):
                name, info, _, section, _, length = struct.unpack_from("<IBBHQQ", data, header[4] + number * 24)
                if section == 0xFFFF and more is not None:
                    section, = struct.unpack_from("<I", data, more + number * 4)
                if length and 0 < section < count and info & 15 in (0, 1, 2, 10) and headers[section][1] != 8:
                    size.symbol(groups[section], text_at(data, strings + name), length)
    return size.finish()


def read_coff(data, start=0, image=False):
    size = Size(len(data))
    if not image and data[:4] == b"\0\0\xff\xff":  # /bigobj, of more sections
        count, table, symbols = struct.unpack_from("<III", data, 44)
        at, record, number = 56, 20, "<i"
    else:
        count, _, table, symbols, optional = struct.unpack_from("<HIIIH", data, start + 2)
        at, record, number = start + 20 + optional, 18, "<h"
    strings = table + symbols * record
    sections = []
    for index in range(count):
        raw, virtual, _, length = struct.unpack_from("<8sIII", data, at + index * 40)
        flags, = struct.unpack_from("<I", data, at + index * 40 + 36)
        name = raw.rstrip(b"\0").decode("utf-8", "replace")
        if re.fullmatch(r"/\d+", name):
            name = text_at(data, strings + int(name[1:]))
        name = name if is_debug(name) else name.split("$")[0]
        if image:  # rounded up to a page of the file
            length = min(length, virtual)
        if flags & 0x80:  # no bytes of the file
            length = 0
        group = "debug" if is_debug(name) else "code" if flags & 0x20 else "other" if flags & 0xA00 else "data"
        sections.append((group, length))
        size.section(group, name, length)
    found = collections.defaultdict(list)
    index = 0
    while index < symbols:
        entry = table + index * record
        name = data[entry:entry + 8]
        value, = struct.unpack_from("<I", data, entry + 8)
        section, = struct.unpack_from(number, data, entry + 12)
        storage, more = data[entry + record - 2], data[entry + record - 1]
        # External or static; a static one with more after it is the section's own.
        if 0 < section <= count and (storage == 2 or storage == 3 and not (value == 0 and more)):
            zeroes, offset = struct.unpack("<II", name)
            found[section].append((value, text_at(data, strings + offset) if not zeroes else name.rstrip(b"\0").decode("utf-8", "replace")))
        index += 1 + more
    # COFF says no symbol's size: it is as far as the next one in its section.
    for section, symbols_in in found.items():
        group, length = sections[section - 1]
        symbols_in.sort()
        for (value, name), after in zip(symbols_in, [each[0] for each in symbols_in[1:]] + [length]):
            if after > value:
                size.symbol(group, name, after - value)
    return size.finish()


def read_wasm(data):
    size = Size(len(data))
    at = 8

    def number():
        nonlocal at
        value = shift = 0
        while True:
            byte = data[at]
            at += 1
            value |= (byte & 127) << shift
            shift += 7
            if byte < 128:
                return value

    def text():
        nonlocal at
        length = number()
        at += length
        return data[at - length:at].decode("utf-8", "replace")

    def limits():
        flags = number()
        number()
        if flags & 1:
            number()

    imported, bodies = 0, []
    while at < len(data):
        kind = number()
        length = number()
        end = at + length
        if kind == 0:
            name = text()
            size.section("debug" if is_debug(name) else "other", name, length)
            if name == "linking":
                number()
                while at < end:
                    part = number()
                    part_end = number() + at
                    for _ in range(number() if part == 8 else 0):  # the symbol table
                        what, flags = number(), number()
                        defined, named = not flags & 0x10, flags & 0x40
                        if what == 1:  # data
                            name = text()
                            if defined:
                                number(), number()
                                size.symbol("data", name, number())
                        elif what == 3:  # a section
                            number()
                        else:  # a function, a global, a tag or a table
                            index = number()
                            name = text() if defined or named else ""
                            if what == 0 and defined and imported <= index < imported + len(bodies):
                                size.symbol("code", name, bodies[index - imported])
                    at = part_end
        else:
            group = {10: "code", 11: "data"}.get(kind, "other")
            size.section(group, {2: "imports", 3: "functions", 9: "elements", 10: "code", 11: "data"}.get(kind, f"section {kind}"), length)
            if kind == 2:
                for _ in range(number()):
                    text(), text()
                    what = number()
                    if what == 0:
                        imported += 1
                        number()
                    elif what == 1:
                        number()
                        limits()
                    elif what == 2:
                        limits()
                    else:  # a global's type and whether it changes, a tag's
                        number(), number()
            elif kind == 10:
                for _ in range(number()):
                    body = number()
                    bodies.append(body)
                    at += body
        at = end
    return size.finish()


def read(path):
    data = pathlib.Path(path).read_bytes()
    if data[:4] == b"\x7fELF":
        return read_elf(data)
    if data[:4] == b"\0asm":
        return read_wasm(data)
    if data[:2] == b"MZ":
        header, = struct.unpack_from("<I", data, 60)
        return read_coff(data, header + 4, image=True)
    if data[:2] == b"\x64\x86" or data[:4] == b"\0\0\xff\xff":
        return read_coff(data)
    raise ValueError(f"{path} is of no format this reads")


class Program:
    """One program built one way, on the two sides."""

    def __init__(self, name, build):
        self.name, self.build = name, build
        self.sizes = {}  # side -> Size
        self.verdicts = {}  # group -> ("fail" | "allowed", why)
        self.failed = None  # why it was not compared
        self.broken = False  # and whether that fails the run
        self.unbuilt = False  # whether that is that the base does not build it

    @property
    def key(self):
        return f"size/{self.name}({self.build})"

    @property
    def keys(self):
        """What a line of allowed-increases.tsv may name it by."""
        return self.key, f"size/{self.name}", "size"

    def grew(self, group):
        return self.sizes["branch"].groups[group] - self.sizes["base"].groups[group]

    def rises(self, tolerance):
        """The groups that grew by more than they may."""
        return [group for group in GROUPS if self.grew(group) > max(LEAST_RISE, self.sizes["base"].groups[group] * tolerance / 100)]

    def causes(self, group):
        """What of the group grew, the most first: its sections, and the kinds of its symbols."""
        base, branch = self.sizes["base"], self.sizes["branch"]
        sections = [(branch.sections[group][name] - base.sections[group][name], f"`{name}`") for name in branch.sections[group]]
        kinds = []
        for name, (size, count) in branch.kinds[group].items():
            before, number = base.kinds[group].get(name, (0, 0))
            kinds.append((size - before, f"`{name}`", f", {number:,} → {count:,} of them" if number != count else ""))
        said = []
        for each in (sections, kinds):
            rose = sorted((one for one in each if one[0] > 0), key=lambda one: -one[0])
            said.append([f"{name} +{size:,}{''.join(more)}" for size, name, *more in rose[:MOST_KINDS]])
        return said

    def cell(self, group):
        base, branch = self.sizes["base"].groups[group], self.sizes["branch"].groups[group]
        if base == branch:
            return f"{branch:,}"
        change = f"{base:,} → {branch:,}" + (f" ({(branch / base - 1) * 100:+.2f}%)" if base else "")
        verdict = self.verdicts.get(group, ("",))[0]
        return f"**{change}**" if verdict == "fail" else f"{change} (allowed)" if verdict == "allowed" else change


def links_here():
    """Whether a program for x86-64 Linux can be linked on this machine."""
    own = sys.platform == "linux" and platform.machine() == "x86_64"
    home = pathlib.Path(os.environ.get("SABLE_HOME") or pathlib.Path.home() / ".sable")
    return own or (home / "sysroots" / LINUX).is_dir()


def programs(names):
    """The builds of the programs named, those that can be made here."""
    return [Program(name, build) for name in names for build in PROGRAMS[name][1] if build not in LINKED or links_here()]


def make(sable, folder, source, build, environment):
    """The files one build of a program makes, by what each is called: '' is the program."""
    folder.mkdir(parents=True)
    output = folder / "program"
    with ONE_AT_A_TIME if "--shared-libraries" in BUILDS[build] else contextlib.nullcontext():
        command = [str(sable), "build", str(source), *BUILDS[build], "-o", str(output)]
        try:
            done = process_tree.run(command, LIMIT, cwd=ROOT, env=environment)
        except subprocess.TimeoutExpired:
            raise subprocess.CalledProcessError(1, command, "", f"stopped after {LIMIT} seconds\n") from None
    if done.returncode:
        raise subprocess.CalledProcessError(done.returncode, command, *(text.decode("utf-8", errors="replace") for text in (done.stdout, done.stderr)))
    made = next(path for path in (output, output.with_suffix(".o"), output.with_suffix(".obj")) if path.is_file())
    files = {"": read(made)}
    # Its name has a key in it, which is another for each compiler.
    for library in folder.glob("libsable-std-*.so"):
        files["the standard library"] = read(library)
    return files


def judge(program, allowance, tolerance):
    for group in program.rises(tolerance):
        reason = allowance(program.keys, group)
        program.verdicts[group] = ("allowed", reason) if reason else ("fail", "")


def compared(names, sides, scratch, allowance, tolerance, pool):
    """Each build of each program named, made by both sides and judged.
    'sides' is each side's compiler and environment, 'allowance' the reason a
    line of allowed-increases.tsv has for (keys, group), or None."""
    sources = {}
    for name in names:
        source = PROGRAMS[name][0]
        if callable(source):
            sources[name] = scratch / f"{name}.sb"
            sources[name].write_text(source(), encoding="utf-8", newline="\n")
        else:
            sources[name] = ROOT / "examples" / source
    building = []
    for number, program in enumerate(programs(names)):
        # The folders' names are as long as each other: a path may be in what is made.
        building.append((program, {side: pool.submit(make, sable, scratch / f"{at}-{number}", sources[program.name], program.build, environment)
                                   for at, (side, (sable, environment)) in enumerate(sides.items())}))
    found = []
    for program, makes in building:
        print(f"{program.key}, size", file=sys.stderr, flush=True)
        made = {}
        for side, making in makes.items():
            try:
                made[side] = making.result()
            except subprocess.CalledProcessError as error:
                print(f"the {side}'s compiler does not build {program.key}:\n{error.stdout or ''}{error.stderr or ''}", file=sys.stderr)
        if "branch" not in made:
            program.failed, program.broken = "does not build on the branch", True
            found.append(program)
            continue
        if "base" not in made:
            program.failed, program.unbuilt = "the base does not build it: nothing to compare with", True
            found.append(program)
            continue
        for file in made["branch"]:
            each = program if not file else Program(f"{program.name}, {file}", program.build)
            if file not in made["base"]:
                each.failed = "the base makes no such file: nothing to compare with"
            else:
                each.sizes = {side: files[file] for side, files in made.items()}
                judge(each, allowance, tolerance)
            found.append(each)
    return found


def report(found, tolerance, form):
    """The page's lines, and what is to be said of each that fails."""
    page = ["### Size of programs", "",
            f"Bytes of what each compiler makes of the same program, exact on any machine: an object, or a linked program where the build says so. No part may grow by more "
            f"than {tolerance:g}% (or {LEAST_RISE} bytes, where that is more); bold is a rise that fails, '(allowed)' one `benchmarks/allowed-increases.tsv` lists. "
            "'other' is symbols, relocations and headers.", "",
            "| program | build | " + " | ".join(GROUPS) + " |", "|:--|:--|" + "--:|" * len(GROUPS)]
    for program in found:
        cells = [program.failed, *[""] * (len(GROUPS) - 1)] if program.failed else [program.cell(group) for group in GROUPS]
        page.append(f"| {program.name} | {program.build} | " + " | ".join(cells) + " |")
    failing = []
    for verdict, title in (("fail", "Programs that grew"), ("allowed", "Growth allowed")):
        chosen = [(program, group, why) for program in found for group, (said, why) in program.verdicts.items() if said == verdict]
        if not chosen:
            continue
        page += ["", f"### {title}", ""]
        for program, group, why in chosen:
            base = program.sizes["base"].groups[group]
            line = f"{program.name}, {program.build}: {group} +{program.grew(group):,} bytes, {base:,} → {program.sizes['branch'].groups[group]:,}" + (f" (+{program.grew(group) / base * 100:.2f}%)" if base else "")
            sections, kinds = program.causes(group)
            lines = [line + (f"; {why}" if why else "")]
            if sections:
                lines.append("  sections: " + "; ".join(sections))
            if kinds:
                lines.append("  kinds of symbol: " + "; ".join(kinds))
            page += [f"- {lines[0]}", *(f"  - {each.strip()}" for each in lines[1:])]
            if verdict == "fail":
                failing.append("\n".join(lines))
        if verdict == "fail":
            page += ["", f"Each fails the run; one that is meant is a line of `benchmarks/allowed-increases.tsv` ({form}), "
                     f"its benchmark `size/hello({next(iter(BUILDS))})`, `size/hello` for its every build or `size` for every program, its counter {', '.join(GROUPS)} or *."]
    return page, failing
