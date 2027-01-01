#!/usr/bin/env python3
"""The released compiler that builds compiler/ (#496), and the stages after it.

    python -I tools/bootstrap/bootstrap.py fetch [--into <directory>] [--pin <file>]
    python -I tools/bootstrap/bootstrap.py pin <version> [--pin <file>]
    python -I tools/bootstrap/bootstrap.py fetch-llvm [--into <directory>] [--pin <file>]
    python -I tools/bootstrap/bootstrap.py pin-llvm <version> [--pin <file>]
    python -I tools/bootstrap/bootstrap.py stages [--bootstrap <sable>] [--stages <n>] [--release]
                                                  [--jobs <n>] [--into <directory>] [--lock <command>]
                                                  [--clean]
    python -I tools/bootstrap/bootstrap.py compare <sable> <sable>

fetch    downloads the release tools/bootstrap/release.txt pins, for this
         machine, from this repository's GitHub releases (the archives
         .github/workflows/release.yml publishes), checks it against the
         checksum release.txt holds for it and against the release's own
         SHA256SUMS, unpacks it into <directory>/sable-<version>-<rid>/
         (default target/bootstrap/ at the repository's root) and prints the
         path of its sable. A release already unpacked there and checked is
         not downloaded again, so a CI cache of <directory> saves the
         download. --pin fetches the release another file of release.txt's
         form pins instead: tools/selfhost/csharp-release.txt, the last
         release of the C# compiler, which the compiler's benchmarks
         measure as the baseline (tools/selfhost/baseline.py, #666).

pin      writes release.txt for another release: its version and the
         checksums of its archives, from its SHA256SUMS. The checksums are
         then this repository's, not only the release's: an archive
         re-uploaded to the release (release.yml uploads with --clobber) is
         refused until it is pinned again. --pin writes that file instead,
         keeping its comments.

fetch-llvm
         downloads the shared library sable-llvm that tools/llvm/release.txt
         pins, for this machine, from the release v<version> of
         SableLang/LLVM (its archive sable-llvm-<LLVM's version>-<rid>.tar.xz,
         the version without its '-<n>'), checks it as fetch checks the
         compiler, and unpacks the library (sable-llvm.dll, .so or .dylib)
         and its licenses/ into <directory> (default
         $SABLE_HOME/llvm/<version>/, SABLE_HOME being ~/.sable unless set),
         replacing only what the archive holds; it prints the library's
         path. A compiler built from compiler/ emits code through it (#926),
         and looks for it in SABLE_LLVM_LIBRARY, then beside itself, then
         in that default directory: run once, it serves every build of the
         checkout. Already there and checked, it is not downloaded again.
         The released compiler fetch gives needs none, or has its own
         beside it (tools/release/package.sh puts it in the package).

pin-llvm writes tools/llvm/release.txt for another release of
         SableLang/LLVM, as pin writes release.txt.

stages   builds compiler/ with the bootstrap compiler (stage 1; by default
         the one fetch gives), then with stage 1 (stage 2), then with stage 2
         (stage 3), each a dev build (`sable build` in compiler/), each kept
         as <directory>/stage<n>/sable (default target/stages/). Stage 2
         and stage 3 are the same source built by two builds of the same
         compiler, so they must be the same program: they are compared as
         compare compares them, and a difference fails. Each stage starts
         from no compiler/target/, deleting it (only with --clean if it is
         there before the first). --stages 1 or 2 stops early (nothing is
         compared). Stage 1 runs with SABLE_LIBRARY_SOURCE set to this
         checkout, so it builds compiler/ against the checkout's lib/ and
         runtime/, not its own; stages 2 and 3, which embed them, run
         without it. A bootstrap compiler that does not read it (0.9.2 and
         before; it is asked, by --version under a checkout that is not
         there, which one that reads it refuses) is refused before
         anything is built: against its own library compiler/ cannot
         build. --lock runs each build through a command that takes the
         build's command line after it (e.g. a machine-wide build lock; its
         paths written with forward slashes). --jobs passes -j <n> to each
         build. A stage whose link kept its objects beside it
         (compiler/target/<profile>/.sable.objects, a macOS build with
         debug information) has them moved to <directory>/stage<n>/objects,
         so that when stages 2 and 3 differ, so can theirs be compared; the
         first few that differ are copied to <directory>/differing/ (which
         ci.yml uploads with the two programs). The stages after the
         bootstrap compiler emit code through sable-llvm: stages runs
         fetch-llvm (its default directory) first, unless SABLE_LLVM_LIBRARY
         names the library, and copies the library beside each stage's
         sable, where it is found even under another SABLE_HOME (as tests
         set one).

         --release builds every stage with --release, as a release is
         built (.github/workflows/release.yml, #705): stage 1, built by the
         pinned release, builds stage 2, the compiler shipped, compiled by
         its own source (and quickly, by a compiler that is optimized);
         stage 2 builds stage 3 the same way, and the two must be the same
         program, so an optimization that miscompiles the compiler fails
         the release rather than ships.

compare  whether two builds of a program are the same program: the same
         bytes (same_program says why not), or two links of the same
         objects that differ in the order of the branch islands Apple's
         linker makes past 128 MB of code, each branch checked to end
         where the other's does (islands_alone, #1133). When they are not, what
         differs is described (explain): for a Mach-O, ELF or PE file, each
         section whose bytes differ, the header's fields and load commands
         that do, and for a Mach-O the symbol table's entries, the debug
         map's (N_SO, N_OSO with its time) among them; and where each
         program has an objects/ directory beside it (stages keeps a macOS
         dev build's, the objects its debug map names), which of those
         objects differ, and how.

The releases are Rikarin/Sable's, or SABLE_REPOSITORY's when it is set
(as tools/release/install.sh finds them); the pinned checksums hold either way.
Python's standard library only.
"""

import argparse
import collections
import hashlib
import http.client
import os
import platform
import shlex
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
PIN = os.path.join(ROOT, "tools", "bootstrap", "release.txt")
DEFAULT_INTO = os.path.join(ROOT, "target", "bootstrap")
LLVM_PIN = os.path.join(ROOT, "tools", "llvm", "release.txt")
LLVM_REPOSITORY = "SableLang/LLVM"
EXE = ".exe" if os.name == "nt" else ""


def fail(message):
    print(f"bootstrap: {message}", file=sys.stderr)
    sys.exit(1)


def say(message):
    print(message, file=sys.stderr, flush=True)


def repository():
    return os.environ.get("SABLE_REPOSITORY") or "Rikarin/Sable"


def rid(what="sable"):
    """The release's name for this machine, as install.sh and install.ps1 choose it."""
    system = platform.system()
    machine = platform.machine().lower()
    arm = machine in ("arm64", "aarch64")
    x64 = machine in ("x86_64", "amd64")
    if system == "Linux" and (arm or x64):
        return "linux-arm64" if arm else "linux-x64"
    if system == "Darwin" and arm:
        return "osx-arm64"
    if system == "Windows" and x64:
        return "win-x64"
    if what != "sable":
        fail(f"there is no release of {what} for {system} on {machine}: set SABLE_LLVM_LIBRARY to a build of your own")
    fail(f"there is no release of sable for {system} on {machine}: build compiler/ with a sable of your own (stages --bootstrap <sable>)")


def read_pin(pinned_in=PIN):
    """The pinned version and its checksums, {archive name: sha256}."""
    version, sums = None, {}
    with open(pinned_in, encoding="utf-8") as file:
        for line in file:
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            fields = line.split()
            if fields[0] == "version" and len(fields) == 2 and version is None:
                version = fields[1]
            elif fields[0] == "sha256" and len(fields) == 3:
                sums[fields[2]] = fields[1].lower()
            else:
                fail(f"{pinned_in}: cannot read '{line}'")
    if version is None:
        fail(f"{pinned_in} names no version")
    return version, sums


def download(url, path):
    """Downloads a file, tried again where it was refused or came cut short:
    a read of a given size takes an early end for the whole."""
    request = urllib.request.Request(url, headers={"User-Agent": "sable-bootstrap"})
    for attempt in range(3):
        try:
            with urllib.request.urlopen(request, timeout=120) as response, open(path, "wb") as file:
                shutil.copyfileobj(response, file, 1 << 20)
                promised, came = response.headers.get("Content-Length"), file.tell()
            if promised is not None and int(promised) != came:
                raise OSError(f"the connection ended after {came} of {promised} bytes")
            return
        except (OSError, http.client.HTTPException) as error:
            if getattr(error, "code", None) == 404 or attempt == 2:
                fail(f"could not download {url}: {error}")
            time.sleep(5 * (attempt + 1))


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as file:
        for chunk in iter(lambda: file.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def parse_sums(path):
    sums = {}
    with open(path, encoding="utf-8") as file:
        for line in file:
            fields = line.split()
            if len(fields) == 2:
                sums[fields[1].lstrip("*")] = fields[0].lower()
    return sums


def unpack(archive, into):
    """Unpacks a .tar.gz or .tar.xz into a directory, refusing a member that
    would land outside it, a link and anything but a file or a directory."""
    name = os.path.basename(archive)
    root = os.path.realpath(into)
    with tarfile.open(archive, "r:*") as tar:
        members = tar.getmembers()
        for member in members:
            where = os.path.realpath(os.path.join(root, member.name))
            try:
                inside = os.path.commonpath([root, where]) == root
            except ValueError:  # another drive
                inside = False
            if os.path.isabs(member.name) or not inside or not (member.isfile() or member.isdir()):
                fail(f"{name} holds '{member.name}': not unpacked")
        try:
            tar.extractall(into, members, filter="data")
        except TypeError:  # a Python without extraction filters
            tar.extractall(into, members)


def check_downloads(base, archive, temporary, expected, pinned_in):
    """Downloads an archive and the release's SHA256SUMS into a directory and
    checks the archive against both them and the pin."""
    download(f"{base}/{archive}", os.path.join(temporary, archive))
    download(f"{base}/SHA256SUMS", os.path.join(temporary, "SHA256SUMS"))
    published = parse_sums(os.path.join(temporary, "SHA256SUMS")).get(archive)
    actual = sha256(os.path.join(temporary, archive))
    if published is None:
        fail(f"the release's SHA256SUMS does not list {archive}: not used")
    if published != expected:
        fail(f"the release's SHA256SUMS gives {archive} {published}, but {pinned_in} pins {expected}: the release changed; pin it again if that is meant")
    if actual != expected:
        fail(f"{archive} is {actual}, not the pinned {expected}: not used")


def checked(path, marker, expected):
    """Whether the file is there and its mark has the checksum pinned."""
    if not os.path.isfile(path) or not os.path.isfile(marker):
        return False
    with open(marker, encoding="utf-8") as file:
        return file.read().strip() == expected


def mark(marker, expected):
    """Writes the mark, whole or not at all."""
    with open(marker + f".{os.getpid()}", "w", encoding="utf-8", newline="\n") as file:
        file.write(expected + "\n")
    os.replace(file.name, marker)


def fetch(into, pinned_in=PIN):
    version, pinned = read_pin(pinned_in)
    name = f"sable-{version}-{rid()}"
    archive = name + ".tar.gz"
    expected = pinned.get(archive)
    if expected is None:
        fail(f"{pinned_in} has no checksum for {archive}: run 'bootstrap.py pin {version}'")

    directory = os.path.join(into, name)
    sable = os.path.join(directory, "sable" + EXE)
    marker = os.path.join(directory, ".checked")
    if checked(sable, marker, expected):
        say(f"sable {version} is already in {directory}")
        return sable

    os.makedirs(into, exist_ok=True)
    base = f"https://github.com/{repository()}/releases/download/v{version}"
    with tempfile.TemporaryDirectory(prefix="sable-bootstrap-", dir=into) as temporary:
        say(f"Downloading {archive} from {base}")
        check_downloads(base, archive, temporary, expected, pinned_in)

        unpacked = os.path.join(temporary, "unpacked")
        unpack(os.path.join(temporary, archive), unpacked)
        if not os.path.isfile(os.path.join(unpacked, name, "sable" + EXE)):
            fail(f"{archive} has no {name}/sable{EXE} in it")
        mark(os.path.join(unpacked, name, ".checked"), expected)
        try:
            # Another fetch may have put it there meanwhile, and its compiler run.
            if not checked(sable, marker, expected):
                if os.path.lexists(directory):
                    os.replace(directory, os.path.join(temporary, "replaced"))
                os.replace(os.path.join(unpacked, name), directory)
        except OSError as error:
            if not checked(sable, marker, expected):
                if os.path.isdir(os.path.join(temporary, "replaced")) and not os.path.lexists(directory):
                    os.replace(os.path.join(temporary, "replaced"), directory)
                fail(f"could not replace {directory}, which a program may be using: {error}")

    say(f"sable {version} is in {directory}")
    return sable


def pin(version, pinned_in=PIN):
    version = version.removeprefix("v")
    write_pin(f"https://github.com/{repository()}/releases/download/v{version}", version, f"sable-{version}-", ".tar.gz", pinned_in)


def write_pin(base, version, prefix, suffix, pinned_in):
    """Writes a pin file for the release at 'base': the version and the
    checksum of each archive of its SHA256SUMS named prefix...suffix, the
    file's comments kept."""
    with tempfile.TemporaryDirectory(prefix="sable-bootstrap-") as temporary:
        download(f"{base}/SHA256SUMS", os.path.join(temporary, "SHA256SUMS"))
        sums = parse_sums(os.path.join(temporary, "SHA256SUMS"))
    archives = sorted(name for name in sums if name.startswith(prefix) and name.endswith(suffix))
    if not archives:
        fail(f"the SHA256SUMS of v{version} lists no archive")

    header = []
    if os.path.isfile(pinned_in):
        with open(pinned_in, encoding="utf-8") as file:
            header = [line for line in file if line.startswith("#")]
    with open(pinned_in, "w", encoding="utf-8", newline="\n") as file:
        file.writelines(header)
        file.write(f"version {version}\n")
        for archive in archives:
            file.write(f"sha256 {sums[archive]} {archive}\n")
    say(f"pinned {version} ({len(archives)} archives) in {pinned_in}")


def llvm_version(version):
    """LLVM's own version in a release of sable-llvm's: 23.1.5 of 23.1.5-1,
    the '-<n>' counting builds of one LLVM."""
    head, dash, build = version.rpartition("-")
    return head if dash and build.isdigit() else version


def llvm_archive(version, platform_name):
    return f"sable-llvm-{llvm_version(version)}-{platform_name}.tar.xz"


def llvm_library(system=None):
    """The library's file name on a system (platform.system()'s name)."""
    system = system or platform.system()
    if system == "Windows":
        return "sable-llvm.dll"
    if system == "Darwin":
        return "sable-llvm.dylib"
    return "sable-llvm.so"


def sable_home():
    return os.environ.get("SABLE_HOME") or os.path.join(os.path.expanduser("~"), ".sable")


def llvm_default_into(version):
    """Where the compiler looks for the library after SABLE_LLVM_LIBRARY and
    its own directory: $SABLE_HOME/llvm/<version>/."""
    return os.path.join(sable_home(), "llvm", version)


def fetch_llvm(into=None, pinned_in=LLVM_PIN):
    version, pinned = read_pin(pinned_in)
    archive = llvm_archive(version, rid("sable-llvm"))
    expected = pinned.get(archive)
    if expected is None:
        fail(f"{pinned_in} has no checksum for {archive}: run 'bootstrap.py pin-llvm {version}'")

    into = os.path.abspath(into or llvm_default_into(version))
    library = os.path.join(into, llvm_library())
    marker = os.path.join(into, ".checked")
    if checked(library, marker, expected):
        say(f"sable-llvm {version} is already in {into}")
        return library

    os.makedirs(into, exist_ok=True)
    base = f"https://github.com/{LLVM_REPOSITORY}/releases/download/v{version}"
    with tempfile.TemporaryDirectory(prefix="sable-llvm-", dir=into) as temporary:
        say(f"Downloading {archive} from {base}")
        check_downloads(base, archive, temporary, expected, pinned_in)
        unpacked = os.path.join(temporary, "unpacked")
        unpack(os.path.join(temporary, archive), unpacked)
        # Another fetch may have put it there meanwhile, and a compiler have it open.
        if not checked(library, marker, expected):
            try:
                install_llvm(os.path.join(unpacked, archive.removesuffix(".tar.xz")), into, archive)
                mark(marker, expected)
            except OSError as error:
                if not checked(library, marker, expected):
                    fail(f"could not replace {library}, which a program may be using: {error}")

    say(f"sable-llvm {version} is in {into}")
    return library


def install_llvm(unpacked, into, archive):
    """Moves what an unpacked archive's directory holds (the library and
    licenses/) into 'into', replacing those entries and nothing else there;
    the library by one rename, so that there is one at each moment. The check's
    marker is removed first, and written only once all is in; where the library
    cannot be replaced, all is left as it was."""
    if not os.path.isfile(os.path.join(unpacked, llvm_library())):
        fail(f"{archive} has no {os.path.basename(unpacked)}/{llvm_library()} in it")
    marker = os.path.join(into, ".checked")
    was = None
    if os.path.exists(marker):
        with open(marker, encoding="utf-8") as file:
            was = file.read().strip()
        os.remove(marker)
    try:
        os.replace(os.path.join(unpacked, llvm_library()), os.path.join(into, llvm_library()))
    except OSError:
        if was is not None:
            mark(marker, was)
        raise
    for name in sorted(os.listdir(unpacked)):
        target = os.path.join(into, name)
        if os.path.isdir(target) and not os.path.islink(target):
            shutil.rmtree(target)
        elif os.path.lexists(target):
            os.remove(target)
        os.replace(os.path.join(unpacked, name), target)


def pin_llvm(version, pinned_in=LLVM_PIN):
    version = version.removeprefix("v")
    write_pin(f"https://github.com/{LLVM_REPOSITORY}/releases/download/v{version}", version,
              f"sable-llvm-{llvm_version(version)}-", ".tar.xz", pinned_in)


def first_difference(a, b):
    """The first offset at which two byte strings differ (they do), found a
    block at a time."""
    block = 1 << 16
    at = 0
    while a[at:at + block] == b[at:at + block]:
        at += block
    return next(i for i in range(at, at + block) if i >= len(a) or i >= len(b) or a[i] != b[i])


def same_program(first, second):
    """None when two builds of compiler/ are the same program, else why not.

    Two builds of one program by one compiler are the same bytes (#686):
    nothing the build writes depends on where it ran, on the names of its
    temporary files or cache entries (which hash the compiler that made
    them), or on when it ran. So they must be byte for byte the same."""
    with open(first, "rb") as file:
        a = file.read()
    with open(second, "rb") as file:
        b = file.read()
    if a == b:
        return None
    if len(a) != len(b):
        return f"they differ: {len(a)} bytes and {len(b)}"
    return f"they differ, first at byte {first_difference(a, b):#x}"


# What differs between two builds, for a reader of CI's log (#686). The
# first byte to differ says little: in a Mach-O it is in LC_UUID, which
# hashes the rest.

LIMIT = 20
BLOCK = 4096

MACHO_COMMANDS = {
    0x2: "LC_SYMTAB", 0xb: "LC_DYSYMTAB", 0xc: "LC_LOAD_DYLIB", 0xe: "LC_LOAD_DYLINKER",
    0x19: "LC_SEGMENT_64", 0x1b: "LC_UUID", 0x1d: "LC_CODE_SIGNATURE",
    0x1e: "LC_SEGMENT_SPLIT_INFO", 0x22: "LC_DYLD_INFO", 0x80000022: "LC_DYLD_INFO_ONLY",
    0x26: "LC_FUNCTION_STARTS", 0x29: "LC_DATA_IN_CODE", 0x2a: "LC_SOURCE_VERSION",
    0x2b: "LC_DYLIB_CODE_SIGN_DRS", 0x2e: "LC_LINKER_OPTIMIZATION_HINT",
    0x32: "LC_BUILD_VERSION", 0x80000028: "LC_MAIN", 0x8000001c: "LC_RPATH",
    0x80000033: "LC_DYLD_EXPORTS_TRIE", 0x80000034: "LC_DYLD_CHAINED_FIXUPS",
}
# The load commands that are an offset and a size in __LINKEDIT.
MACHO_LINKEDIT_DATA = {0x1d, 0x1e, 0x26, 0x29, 0x2b, 0x2e, 0x80000033, 0x80000034}
STABS = {
    0x20: "N_GSYM", 0x22: "N_FNAME", 0x24: "N_FUN", 0x26: "N_STSYM", 0x28: "N_LCSYM",
    0x2e: "N_BNSYM", 0x3c: "N_OPT", 0x4e: "N_ENSYM", 0x64: "N_SO", 0x66: "N_OSO", 0x84: "N_SOL",
}


def u16(data, at):
    return int.from_bytes(data[at:at + 2], "little")


def u32(data, at):
    return int.from_bytes(data[at:at + 4], "little")


def u64(data, at):
    return int.from_bytes(data[at:at + 8], "little")


def c_string(data, at, end=None):
    stop = data.find(b"\0", at, len(data) if end is None else end)
    return data[at:stop if stop >= 0 else end].decode("utf-8", "replace")


def macho(data):
    """A 64-bit little-endian Mach-O's load commands, [(name, bytes,
    summary)]; its regions, [(name, offset, size)]: its header, sections,
    relocations and what __LINKEDIT holds; and its symbol table, debug map
    and all, a line for each entry."""
    commands, regions, symbols = [], [("header and load commands", 0, 32 + u32(data, 20))], []
    at = 32
    for index in range(u32(data, 16)):
        cmd, size = u32(data, at), u32(data, at + 4)
        name, summary = MACHO_COMMANDS.get(cmd, f"load command {cmd:#x}"), ""
        if cmd == 0x19:
            name = f"LC_SEGMENT_64 {c_string(data, at + 8, at + 24)}"
            summary = f"vmaddr {u64(data, at + 24):#x} vmsize {u64(data, at + 32):#x} fileoff {u64(data, at + 40):#x} filesize {u64(data, at + 48):#x}"
            for s in range(u32(data, at + 64)):
                section = at + 72 + 80 * s
                title = f"{c_string(data, section + 16, section + 32)},{c_string(data, section, section + 16)}"
                if u32(data, section + 48) and u32(data, section + 64) & 0xff not in (0x1, 0xc, 0x12):  # zero-fill has no bytes
                    regions.append((title, u32(data, section + 48), u64(data, section + 40)))
                if u32(data, section + 60):
                    regions.append((f"relocations of {title}", u32(data, section + 56), 8 * u32(data, section + 60)))
        elif cmd == 0x1b:
            summary = data[at + 8:at + 24].hex()
        elif cmd == 0x2:
            symoff, nsyms, stroff, strsize = (u32(data, at + 8 + 4 * i) for i in range(4))
            summary = f"{nsyms} symbols at {symoff:#x}, {strsize} bytes of names at {stroff:#x}"
            regions.append(("symbol table", symoff, 16 * nsyms))
            regions.append(("string table", stroff, strsize))
            for i in range(nsyms):
                entry = symoff + 16 * i
                kind, section, desc, value = data[entry + 4], data[entry + 5], u16(data, entry + 6), u64(data, entry + 8)
                text = c_string(data, stroff + u32(data, entry), stroff + strsize)
                if kind == 0x66:  # its value is the object's time
                    symbols.append(f"N_OSO time {value} {text}")
                elif kind & 0xe0:
                    symbols.append(f"{STABS.get(kind, f'stab {kind:#x}')} sect {section} desc {desc:#x} value {value:#x} {text}")
                else:
                    symbols.append(f"type {kind:#x} sect {section} desc {desc:#x} value {value:#x} {text}")
        elif cmd == 0xb:
            if u32(data, at + 60):
                regions.append(("indirect symbols", u32(data, at + 56), 4 * u32(data, at + 60)))
        elif cmd in (0x22, 0x80000022):
            for i, part in enumerate(["rebase", "bind", "weak bind", "lazy bind", "export"]):
                if u32(data, at + 12 + 8 * i):
                    regions.append((f"dyld {part} info", u32(data, at + 8 + 8 * i), u32(data, at + 12 + 8 * i)))
        elif cmd in MACHO_LINKEDIT_DATA:
            summary = f"{u32(data, at + 12)} bytes at {u32(data, at + 8):#x}"
            regions.append((name, u32(data, at + 8), u32(data, at + 12)))
        commands.append((f"{index} {name}", data[at:at + size], summary))
        at += size
    return commands, regions, symbols


def elf(data):
    """An ELF file's regions: its headers and the sections that have bytes."""
    wide, endian = data[4] == 2, "little" if data[5] == 1 else "big"

    def field(at, size):
        return int.from_bytes(data[at:at + size], endian)

    if wide:
        phoff, shoff, header = field(0x20, 8), field(0x28, 8), 64
        phsize, phnum, shsize, shnum, names = (field(at, 2) for at in (0x36, 0x38, 0x3a, 0x3c, 0x3e))
    else:
        phoff, shoff, header = field(0x1c, 4), field(0x20, 4), 52
        phsize, phnum, shsize, shnum, names = (field(at, 2) for at in (0x2a, 0x2c, 0x2e, 0x30, 0x32))
    regions = [("ELF header", 0, header), ("program headers", phoff, phsize * phnum), ("section headers", shoff, shsize * shnum)]
    sections = []
    for i in range(shnum):
        at = shoff + shsize * i
        if wide:
            sections.append((field(at, 4), field(at + 4, 4), field(at + 0x18, 8), field(at + 0x20, 8)))
        else:
            sections.append((field(at, 4), field(at + 4, 4), field(at + 0x10, 4), field(at + 0x14, 4)))
    strings = sections[names][2] if names < len(sections) else 0
    for name, kind, offset, size in sections:
        if kind not in (0, 8):  # SHT_NULL and SHT_NOBITS have no bytes
            regions.append((c_string(data, strings + name), offset, size))
    return regions


def pe(data):
    """A PE file's regions: its headers and its sections."""
    coff = u32(data, 0x3c) + 4
    count, optional = u16(data, coff + 2), u16(data, coff + 16)
    table = coff + 20 + optional
    regions = [("DOS header and stub", 0, coff - 4), ("COFF header", coff, 20),
               ("optional header", coff + 20, optional), ("section table", table, 40 * count)]
    for i in range(count):
        at = table + 40 * i
        regions.append((data[at:at + 8].rstrip(b"\0").decode("utf-8", "replace"), u32(data, at + 20), u32(data, at + 16)))
    return regions


def parts(data):
    """(format, load commands, regions, symbols) of a Mach-O, ELF or PE
    file; load commands and symbols are a Mach-O's only. Another format or
    one that cannot be read: (None, [], [], [])."""
    try:
        if data[:4] == b"\xcf\xfa\xed\xfe":
            return ("Mach-O", *macho(data))
        if data[:4] == b"\x7fELF":
            return "ELF", [], elf(data), []
        if data[:2] == b"MZ" and data[u32(data, 0x3c):u32(data, 0x3c) + 4] == b"PE\0\0":
            return "PE", [], pe(data), []
    except (IndexError, ValueError):
        pass
    return None, [], [], []


def differing_blocks(a, b):
    """How many BLOCK-byte blocks of two byte strings differ (a longer one's
    tail differs), and the first offset that does."""
    count, first = 0, None
    for at in range(0, max(len(a), len(b)), BLOCK):
        if a[at:at + BLOCK] != b[at:at + BLOCK]:
            count += 1
            if first is None:
                first = at + first_difference(a[at:at + BLOCK], b[at:at + BLOCK])
    return count, first


def by_name(regions):
    """{name: (offset, size)}, a name that repeats numbered from its second."""
    named, seen = {}, {}
    for name, offset, size in regions:
        seen[name] = seen.get(name, 0) + 1
        named[name if seen[name] == 1 else f"{name} #{seen[name]}"] = (offset, size)
    return named


def explain(first, second, show=say, indent="  "):
    """Says how two files differ, a line at a time through 'show': for a
    Mach-O, ELF or PE file, its load commands and sections, and the bytes
    in neither; for a Mach-O its symbol table too, debug map and all."""
    with open(first, "rb") as file:
        a = file.read()
    with open(second, "rb") as file:
        b = file.read()
    if a == b:
        return
    kind, commands_a, regions_a, symbols_a = parts(a)
    kind_b, commands_b, regions_b, symbols_b = parts(b)
    count, at = differing_blocks(a, b)
    show(f"{indent}{kind or 'a file'} of {len(a)} bytes and {len(b)}: {count} {BLOCK}-byte blocks differ, the first at {at:#x}")
    if kind is None or kind != kind_b:
        return

    for (name, raw_a, summary_a), (_, raw_b, summary_b) in zip(commands_a, commands_b):
        if raw_a != raw_b:
            show(f"{indent}load command {name} differs: {summary_a or raw_a[8:40].hex()} | {summary_b or raw_b[8:40].hex()}")
    if len(commands_a) != len(commands_b):
        show(f"{indent}{len(commands_a)} load commands and {len(commands_b)}")

    named_a, named_b = by_name(regions_a), by_name(regions_b)
    same = []
    for name, (offset, size) in named_a.items():
        if name not in named_b:
            show(f"{indent}{name}: only in the first ({size} bytes at {offset:#x})")
            continue
        offset_b, size_b = named_b[name]
        bytes_a, bytes_b = a[offset:offset + size], b[offset_b:offset_b + size_b]
        if bytes_a == bytes_b:
            same.append(name if offset == offset_b else f"{name} (at {offset:#x} and {offset_b:#x})")
            continue
        blocks, where = differing_blocks(bytes_a, bytes_b)
        sizes = f"{size} bytes" if size == size_b else f"{size} and {size_b} bytes"
        show(f"{indent}{name}: {sizes} at {offset:#x}, {blocks} blocks differ, the first at +{where:#x}")
    for name, (offset, size) in named_b.items():
        if name not in named_a:
            show(f"{indent}{name}: only in the second ({size} bytes at {offset:#x})")
    if same:
        show(f"{indent}the same: {', '.join(same)}")

    # What differs in no region: padding, or what the regions do not name.
    if len(a) == len(b):
        covered = [(offset, offset + size) for offset, size in named_a.values()]
        loose = []
        for start in range(0, len(a), BLOCK):
            end = min(start + BLOCK, len(a))
            if a[start:end] == b[start:end] or any(low <= start and end <= high for low, high in covered):
                continue
            for at in range(start, end):
                if a[at] != b[at] and not any(low <= at < high for low, high in covered):
                    loose.append(at)
                    break
            if len(loose) == 5:
                break
        if loose:
            show(f"{indent}bytes in no region differ, at {', '.join(f'{x:#x}' for x in loose)}")

    if symbols_a != symbols_b:
        explain_symbols(symbols_a, symbols_b, show, indent)


def explain_symbols(a, b, show, indent):
    """Two Mach-O symbol tables, debug maps and all: entry by entry where
    they have as many, else the entries one has and the other has not."""
    show(f"{indent}the symbol tables differ: {len(a)} entries and {len(b)}")
    if len(a) == len(b):
        differing = [i for i in range(len(a)) if a[i] != b[i]]
        show(f"{indent}{len(differing)} entries differ, the first {min(LIMIT, len(differing))}:")
        for i in differing[:LIMIT]:
            show(f"{indent}  [{i}] {a[i]}")
            show(f"{indent}  [{i}] {b[i]}")
    else:
        counts_a, counts_b = collections.Counter(a), collections.Counter(b)
        for label, extra in (("only in the first", counts_a - counts_b), ("only in the second", counts_b - counts_a)):
            lines = sorted(extra.elements())
            show(f"{indent}{len(lines)} entries {label}:")
            for line in lines[:LIMIT]:
                show(f"{indent}  {line}")
    objects_a = [line for line in a if line.startswith("N_OSO ")]
    objects_b = [line for line in b if line.startswith("N_OSO ")]
    if objects_a != objects_b:
        show(f"{indent}the debug maps name other objects or times (N_OSO); the first three of each:")
        for line in objects_a[:3] + objects_b[:3]:
            show(f"{indent}  {line}")


def files_under(directory):
    return sorted(os.path.relpath(os.path.join(root, name), directory)
                  for root, _, names in os.walk(directory) for name in names)


def explain_objects(first, second, show=say, keep=None, kept=5):
    """Compares the objects/ directories beside two programs, if both have
    one (stages moves a macOS build's kept objects there, which its debug
    map names), and says how the first 'kept' that differ do; with 'keep',
    copies those to keep/<the program's directory's name>/."""
    objects_a = os.path.join(os.path.dirname(first), "objects")
    objects_b = os.path.join(os.path.dirname(second), "objects")
    if not (os.path.isdir(objects_a) and os.path.isdir(objects_b)):
        return
    names_a, names_b = files_under(objects_a), files_under(objects_b)
    differing = [name for name in sorted(set(names_a) & set(names_b))
                 if same_program(os.path.join(objects_a, name), os.path.join(objects_b, name)) is not None]
    show(f"of the {len(names_a)} objects and {len(names_b)} their links kept, {len(differing)} differ")
    for label, names in (("only beside the first", set(names_a) - set(names_b)), ("only beside the second", set(names_b) - set(names_a))):
        if names:
            show(f"  {label}: {', '.join(sorted(names)[:LIMIT])}")
    for name in differing[:kept]:
        show(f"  {name}:")
        explain(os.path.join(objects_a, name), os.path.join(objects_b, name), show, indent="    ")
        if keep is not None:
            for objects in (objects_a, objects_b):
                into = os.path.join(keep, os.path.basename(os.path.dirname(objects)), name)
                os.makedirs(os.path.dirname(into), exist_ok=True)
                shutil.copy2(os.path.join(objects, name), into)
    if len(differing) > kept:
        show(f"  and {len(differing) - kept} more: {', '.join(differing[kept:kept + LIMIT])}")


# What a Mach-O's regions may hold that differs between two links that ordered
# their branch islands differently: the code itself, the islands' names, the
# header for its LC_UUID, and the signature, which hashes the rest.
ISLANDS_MOVE = {"header and load commands", "__TEXT,__text", "symbol table", "string table", "LC_CODE_SIGNATURE"}


def islands_alone(first, second):
    """None when two arm64 Mach-O programs were linked of the same objects and
    differ in the order of the linker's branch islands alone, else why not
    (#1133).

    Where a branch cannot reach its target, 128 MB away at most, Apple's
    linker branches to an island, a branch to the target, and does not order
    the islands of one place the same way each time. Nothing is taken on
    trust: the objects beside the two programs are the same, and so is every
    byte but the UUID, the signature, the islands' names and the branches,
    and each branch ends where the other program's does."""
    objects = [os.path.join(os.path.dirname(program), "objects") for program in (first, second)]
    if not all(os.path.isdir(directory) for directory in objects):
        return "no objects were kept beside them"
    names = [files_under(directory) for directory in objects]
    if not names[0] or names[0] != names[1]:
        return "their objects are not the same ones"
    for name in names[0]:
        if same_program(os.path.join(objects[0], name), os.path.join(objects[1], name)) is not None:
            return f"the object {name} differs"

    programs = []
    for program in (first, second):
        with open(program, "rb") as file:
            programs.append(file.read())
    a, b = programs
    if len(a) != len(b) or any(u32(data, 0) != 0xfeedfacf or u32(data, 4) != 0x100000c for data in programs):
        return "they are not arm64 Mach-O programs of one size"

    (commands_a, regions_a, symbols_a), (commands_b, regions_b, symbols_b) = macho(a), macho(b)
    if a[:32] != b[:32] or regions_a != regions_b or len(commands_a) != len(commands_b):
        return "their headers differ"
    for (name, raw_a, _), (_, raw_b, _) in zip(commands_a, commands_b):
        if raw_a != raw_b and not name.endswith(" LC_UUID"):
            return f"load command {name} differs"
    rest = bytearray(b)
    for name, offset, size in regions_a:
        if name in ISLANDS_MOVE:
            rest[offset:offset + size] = a[offset:offset + size]
    if rest != a:
        return f"more than the code differs, first at byte {first_difference(a, bytes(rest)):#x}"

    # The symbols are the same but for which island is at which address.
    if len(symbols_a) != len(symbols_b):
        return "their symbols differ"
    for line_a, line_b in zip(symbols_a, symbols_b):
        if line_a != line_b and not (line_a.endswith(".island") and line_b.endswith(".island")
                                     and line_a.rpartition(" ")[0] == line_b.rpartition(" ")[0]):
            return f"the symbol {line_a} is {line_b}"

    # The code's address, less its offset in the file.
    base = None
    for _, raw, _ in commands_a:
        if u32(raw, 0) == 0x19:
            for section in range(72, len(raw), 80):
                if c_string(raw, section, section + 16) == "__text" and c_string(raw, section + 16, section + 32) == "__TEXT":
                    base = u64(raw, section + 32) - u32(raw, section + 48)
    if base is None:
        return "they have no code"

    def islands_of(symbols):
        found = {}
        for line in symbols:
            if line.endswith(".island"):
                fields = line.split(" ")
                found[int(fields[fields.index("value") + 1], 16)] = fields[-1]
        return found

    def target(data, address):
        """Where the 'b' or 'bl' at an address goes, or None for another instruction."""
        word = u32(data, address - base)
        if word & 0x7c000000 != 0x14000000:
            return None
        distance = word & 0x3ffffff
        return address + 4 * (distance - 0x4000000 if distance & 0x2000000 else distance)

    def end(data, islands, address):
        """Where a branch to an address ends, through the islands there."""
        for _ in range(16):
            if address is None or address not in islands:
                return address
            address = target(data, address)
        return None

    islands_a, islands_b = islands_of(symbols_a), islands_of(symbols_b)
    reached_a, reached_b = (collections.Counter((name, end(data, islands, address)) for address, name in islands.items())
                            for data, islands in ((a, islands_a), (b, islands_b)))
    if not islands_a or reached_a != reached_b or any(to is None for _, to in reached_a):
        return "their islands do not lead to the same places"

    # Every branch is followed, not only those that differ: one that is the
    # same bytes in both may go to a place whose island is another's.
    offset, size = next((offset, size) for name, offset, size in regions_a if name == "__TEXT,__text")
    moved = {address for address in islands_a if end(a, islands_a, address) != end(b, islands_b, address)}
    code_a, code_b = (memoryview(data)[offset:offset + size // 4 * 4].cast("I") for data in (a, b))
    for index, (word_a, word_b) in enumerate(zip(code_a, code_b)):
        if word_a == word_b and word_a & 0x7c000000 != 0x14000000:
            continue
        address = base + offset + 4 * index
        if address in islands_a:
            continue
        to_a, to_b = target(a, address), target(b, address)
        if word_a == word_b and to_a not in moved:
            continue
        ends_a, ends_b = end(a, islands_a, to_a), end(b, islands_b, to_b)
        if ends_a is None or ends_a != ends_b or (word_a ^ word_b) & 0x80000000:
            return f"the code differs at byte {offset + 4 * index:#x}"
    return None


def reads_library_source(bootstrap):
    """Whether the bootstrap compiler reads SABLE_LIBRARY_SOURCE (0.9.2 and
    before do not): asked by naming a checkout that is not there, which
    such a compiler refuses before anything else, and an older one ignores."""
    environment = dict(os.environ)
    environment["SABLE_LIBRARY_SOURCE"] = os.path.join(ROOT, "target", "no-such-checkout")
    result = subprocess.run([bootstrap, "--version"], capture_output=True, text=True, encoding="utf-8", errors="replace", env=environment)
    return result.returncode != 0 and "SABLE_LIBRARY_SOURCE" in result.stderr


def c_compiler():
    """The C compiler every stage builds with ('$CC', or 'clang', as
    NativeBuild.compilerPath picks it) and the first line of its --version:
    its front end makes the runtime's bitcode, which a stage built from
    compiler/ compiles in process (it has no shipped runtime), so two
    machines' stages are the same bytes only with the same one."""
    cc = os.environ.get("CC") or "clang"
    try:
        result = subprocess.run([cc, "--version"], capture_output=True, text=True, encoding="utf-8", errors="replace")
    except OSError:
        return f"{cc} (not found)"
    lines = result.stdout.splitlines()
    return f"{cc}: {lines[0] if lines else 'no version'}"


def stages(bootstrap, count, into, lock, clean, release=False, jobs=None):
    compiler = os.path.join(ROOT, "compiler")
    target = os.path.join(compiler, "target")
    if not reads_library_source(bootstrap):
        fail(f"{bootstrap} does not read SABLE_LIBRARY_SOURCE (0.9.2 and before do not): it would build compiler/ against its own library, which lacks what compiler/ uses; pin a release that reads it (bootstrap.py pin <version>) or pass --bootstrap")
    say(f"C compiler: {c_compiler()}")
    if os.path.exists(target) and not clean:
        fail(f"{target} exists: each stage is built from nothing, which deletes it; pass --clean to let it")
    os.makedirs(into, exist_ok=True)
    # The stages built from compiler/ emit code through sable-llvm (#926),
    # found beside each of them.
    library = os.environ.get("SABLE_LLVM_LIBRARY") or fetch_llvm()
    previous = os.path.abspath(bootstrap)
    environment = dict(os.environ)
    # Only stage 1's compiler may read the checkout's library: the later
    # ones embed it.
    environment.pop("SABLE_LIBRARY_SOURCE", None)
    # compiler/ is the largest program there is to verify the SIL of, which a
    # --release build does not do unless asked; the program is the same.
    environment.setdefault("SABLE_VERIFY_PASSES", "once")
    kept = []
    for stage in range(1, count + 1):
        # Each stage from nothing: the target directory's build cache is
        # keyed by the compiler, so an earlier stage's entries are never
        # used, only kept (gigabytes of them).
        shutil.rmtree(target, ignore_errors=True)
        built = os.path.join(target, "release" if release else "dev", "sable" + EXE)
        build = [previous, *(["-j", str(jobs)] if jobs else []), "build", *(["--release"] if release else [])]
        command = shlex.split(lock) + build if lock else build
        say(f"stage {stage}: {' '.join(command)} (in compiler/)")
        started = time.monotonic()
        run_with = dict(environment)
        if stage == 1:
            run_with["SABLE_LIBRARY_SOURCE"] = ROOT
            say(f"stage 1: SABLE_LIBRARY_SOURCE={ROOT}")
        result = subprocess.run(command, cwd=compiler, env=run_with)
        seconds = time.monotonic() - started
        if result.returncode != 0 or not os.path.isfile(built):
            fail(f"stage {stage} did not build (exit status {result.returncode}, {seconds:.0f} s)")
        directory = os.path.join(into, f"stage{stage}")
        shutil.rmtree(directory, ignore_errors=True)
        os.makedirs(directory)
        previous = os.path.join(directory, "sable" + EXE)
        shutil.copy2(built, previous)
        shutil.copy2(library, os.path.join(directory, llvm_library()))
        # A macOS build with debug information keeps the objects its debug
        # map names beside it ('.sable.objects'): the next stage deletes
        # them with target/, so they move beside the program, to compare.
        objects = os.path.join(os.path.dirname(built), ".sable.objects")
        if os.path.isdir(objects):
            shutil.move(objects, os.path.join(directory, "objects"))
        kept.append(previous)
        say(f"stage {stage}: built in {seconds:.0f} s, kept as {previous}")

    if count >= 3:
        difference = same_program(kept[1], kept[2])
        if difference is not None and islands_alone(kept[1], kept[2]) is None:
            say("stage 2 and stage 3 are the same program, of the same objects: only Apple's linker ordered its branch islands differently (#1133)")
            return
        if difference is not None:
            say(f"stage 2 and stage 3 differ: {difference}")
            say(f"not in the order of the linker's branch islands alone: {islands_alone(kept[1], kept[2])}")
            explain(kept[1], kept[2])
            differing = os.path.join(into, "differing")
            shutil.rmtree(differing, ignore_errors=True)
            explain_objects(kept[1], kept[2], keep=differing)
            fail(f"stage 2 and stage 3 differ: {difference}")
        say("stage 2 and stage 3 are the same program")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    fetching = commands.add_parser("fetch")
    fetching.add_argument("--into", default=DEFAULT_INTO)
    fetching.add_argument("--pin", default=PIN)
    pinning = commands.add_parser("pin")
    pinning.add_argument("version")
    pinning.add_argument("--pin", default=PIN)
    fetching_llvm = commands.add_parser("fetch-llvm")
    fetching_llvm.add_argument("--into")
    fetching_llvm.add_argument("--pin", default=LLVM_PIN)
    pinning_llvm = commands.add_parser("pin-llvm")
    pinning_llvm.add_argument("version")
    pinning_llvm.add_argument("--pin", default=LLVM_PIN)
    staging = commands.add_parser("stages")
    staging.add_argument("--bootstrap")
    staging.add_argument("--stages", type=int, default=3, choices=[1, 2, 3])
    staging.add_argument("--into", default=os.path.join(ROOT, "target", "stages"))
    staging.add_argument("--lock", default="")
    staging.add_argument("--clean", action="store_true")
    staging.add_argument("--release", action="store_true")
    staging.add_argument("--jobs", type=int)
    comparing = commands.add_parser("compare")
    comparing.add_argument("first")
    comparing.add_argument("second")
    arguments = parser.parse_args()

    if arguments.command == "fetch":
        print(fetch(os.path.abspath(arguments.into), os.path.abspath(arguments.pin)))
    elif arguments.command == "pin":
        pin(arguments.version, os.path.abspath(arguments.pin))
    elif arguments.command == "fetch-llvm":
        print(fetch_llvm(arguments.into and os.path.abspath(arguments.into), os.path.abspath(arguments.pin)))
    elif arguments.command == "pin-llvm":
        pin_llvm(arguments.version, os.path.abspath(arguments.pin))
    elif arguments.command == "compare":
        difference = same_program(arguments.first, arguments.second)
        if difference is not None and islands_alone(arguments.first, arguments.second) is None:
            say(f"{arguments.first} and {arguments.second} are the same program, of the same objects: only Apple's linker ordered its branch islands differently (#1133)")
            return
        if difference is not None:
            say(difference)
            explain(arguments.first, arguments.second)
            explain_objects(arguments.first, arguments.second)
            fail(difference)
        say(f"{arguments.first} and {arguments.second} are the same program")
    else:
        bootstrap = os.path.abspath(arguments.bootstrap or fetch(DEFAULT_INTO))
        stages(bootstrap, arguments.stages, os.path.abspath(arguments.into), arguments.lock, arguments.clean, arguments.release, arguments.jobs)


if __name__ == "__main__":
    main()
