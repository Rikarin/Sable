#!/usr/bin/env python3
"""The released compiler that builds compiler/ (#496), and the stages after it.

    python -I tools/bootstrap/bootstrap.py fetch [--into <directory>]
    python -I tools/bootstrap/bootstrap.py pin <version>
    python -I tools/bootstrap/bootstrap.py stages [--bootstrap <sable>] [--stages <n>]
                                                  [--into <directory>] [--lock <command>] [--clean]
    python -I tools/bootstrap/bootstrap.py compare <sable> <sable>

fetch    downloads the release tools/bootstrap/release.txt pins, for this
         machine, from this repository's GitHub releases (the archives
         .github/workflows/release.yml publishes), checks it against the
         checksum release.txt holds for it and against the release's own
         SHA256SUMS, unpacks it into <directory>/sable-<version>-<rid>/
         (default target/bootstrap/ at the repository's root) and prints the
         path of its sable. A release already unpacked there and checked is
         not downloaded again, so a CI cache of <directory> saves the
         download.

pin      writes release.txt for another release: its version and the
         checksums of its archives, from its SHA256SUMS. The checksums are
         then this repository's, not only the release's: an archive
         re-uploaded to the release (release.yml uploads with --clobber) is
         refused until it is pinned again.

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
         paths written with forward slashes).

compare  whether two builds of a program are the same program: the same
         bytes, or else the same sections where the loader maps them, the
         linker's stamps of the link left out (same_program says which).

The releases are Rikarin/Sable's, or SABLE_REPOSITORY's when it is set
(as tools/release/install.sh finds them); the pinned checksums hold either way.
Python's standard library only.
"""

import argparse
import hashlib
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
EXE = ".exe" if os.name == "nt" else ""


def fail(message):
    print(f"bootstrap: {message}", file=sys.stderr)
    sys.exit(1)


def say(message):
    print(message, file=sys.stderr, flush=True)


def repository():
    return os.environ.get("SABLE_REPOSITORY") or "Rikarin/Sable"


def rid():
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
    fail(f"there is no release of sable for {system} on {machine}: build compiler/ with a sable of your own (stages --bootstrap <sable>)")


def read_pin():
    """The pinned version and its checksums, {archive name: sha256}."""
    version, sums = None, {}
    with open(PIN, encoding="utf-8") as file:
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
                fail(f"{PIN}: cannot read '{line}'")
    if version is None:
        fail(f"{PIN} names no version")
    return version, sums


def download(url, path):
    request = urllib.request.Request(url, headers={"User-Agent": "sable-bootstrap"})
    for attempt in range(3):
        try:
            with urllib.request.urlopen(request, timeout=120) as response, open(path, "wb") as file:
                shutil.copyfileobj(response, file, 1 << 20)
            return
        except OSError as error:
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


def fetch(into):
    version, pinned = read_pin()
    name = f"sable-{version}-{rid()}"
    archive = name + ".tar.gz"
    expected = pinned.get(archive)
    if expected is None:
        fail(f"{PIN} has no checksum for {archive}: run 'bootstrap.py pin {version}'")

    directory = os.path.join(into, name)
    sable = os.path.join(directory, "sable" + EXE)
    marker = os.path.join(directory, ".checked")
    if os.path.isfile(sable) and os.path.isfile(marker):
        with open(marker, encoding="utf-8") as file:
            if file.read().strip() == expected:
                say(f"sable {version} is already in {directory}")
                return sable

    os.makedirs(into, exist_ok=True)
    base = f"https://github.com/{repository()}/releases/download/v{version}"
    with tempfile.TemporaryDirectory(prefix="sable-bootstrap-", dir=into) as temporary:
        say(f"Downloading {archive} from {base}")
        download(f"{base}/{archive}", os.path.join(temporary, archive))
        download(f"{base}/SHA256SUMS", os.path.join(temporary, "SHA256SUMS"))
        published = parse_sums(os.path.join(temporary, "SHA256SUMS")).get(archive)
        actual = sha256(os.path.join(temporary, archive))
        if published != expected:
            fail(f"the release's SHA256SUMS gives {archive} {published}, but {PIN} pins {expected}: the release changed; pin it again if that is meant")
        if actual != expected:
            fail(f"{archive} is {actual}, not the pinned {expected}: not used")

        unpacked = os.path.join(temporary, "unpacked")
        with tarfile.open(os.path.join(temporary, archive), "r:gz") as tar:
            try:
                tar.extractall(unpacked, filter="data")
            except TypeError:  # a Python without extraction filters
                for member in tar.getmembers():
                    if member.name.startswith(("/", "..")) or "/../" in member.name or member.issym() or member.islnk():
                        fail(f"{archive} holds '{member.name}': not unpacked")
                tar.extractall(unpacked)
        if not os.path.isfile(os.path.join(unpacked, name, "sable" + EXE)):
            fail(f"{archive} has no {name}/sable{EXE} in it")
        with open(os.path.join(unpacked, name, ".checked"), "w", encoding="utf-8", newline="\n") as file:
            file.write(expected + "\n")
        shutil.rmtree(directory, ignore_errors=True)
        os.replace(os.path.join(unpacked, name), directory)

    say(f"sable {version} is in {directory}")
    return sable


def pin(version):
    version = version.removeprefix("v")
    base = f"https://github.com/{repository()}/releases/download/v{version}"
    with tempfile.TemporaryDirectory(prefix="sable-bootstrap-") as temporary:
        download(f"{base}/SHA256SUMS", os.path.join(temporary, "SHA256SUMS"))
        sums = parse_sums(os.path.join(temporary, "SHA256SUMS"))
    archives = sorted(name for name in sums if name.startswith(f"sable-{version}-") and name.endswith(".tar.gz"))
    if not archives:
        fail(f"the SHA256SUMS of v{version} lists no archive")

    with open(PIN, encoding="utf-8") as file:
        header = [line for line in file if line.startswith("#")]
    with open(PIN, "w", encoding="utf-8", newline="\n") as file:
        file.writelines(header)
        file.write(f"version {version}\n")
        for archive in archives:
            file.write(f"sha256 {sums[archive]} {archive}\n")
    say(f"pinned {version} ({len(archives)} archives) in {PIN}")


def u16(data, at):
    return int.from_bytes(data[at:at + 2], "little")


def u32(data, at):
    return int.from_bytes(data[at:at + 4], "little")


def u64(data, at):
    return int.from_bytes(data[at:at + 8], "little")


def elf_contents(data):
    """An ELF executable's allocated sections, but its build ID."""
    if data[4] != 2 or data[5] != 1:
        raise ValueError("not a 64-bit little-endian ELF file")
    shoff, shentsize, shnum, shstrndx = u64(data, 0x28), u16(data, 0x3A), u16(data, 0x3C), u16(data, 0x3E)
    headers = [data[shoff + i * shentsize:shoff + (i + 1) * shentsize] for i in range(shnum)]
    names = headers[shstrndx]
    names_at = u64(names, 0x18)
    sections = []
    for header in headers:
        name_at = names_at + u32(header, 0)
        name = data[name_at:data.index(b"\0", name_at)].decode()
        kind, flags, address, offset, size = u32(header, 4), u64(header, 8), u64(header, 0x10), u64(header, 0x18), u64(header, 0x20)
        SHF_ALLOC, SHT_NOTE, SHT_NOBITS = 0x2, 7, 8
        if not flags & SHF_ALLOC or kind == SHT_NOTE:
            continue
        sections.append((name, address, size, b"" if kind == SHT_NOBITS else data[offset:offset + size]))
    return sections


def pe_contents(data):
    """A PE executable's sections, with its debug directory (the link's
    time, the PDB's GUID, age and path, and the size of that record) zeroed."""
    pe = u32(data, 0x3C)
    if data[pe:pe + 4] != b"PE\0\0":
        raise ValueError("not a PE file")
    count, optional_size = u16(data, pe + 6), u16(data, pe + 20)
    optional = pe + 24
    if u16(data, optional) != 0x20B:
        raise ValueError("not a PE32+ file")
    debug_rva, debug_size = u32(data, optional + 112 + 6 * 8), u32(data, optional + 112 + 6 * 8 + 4)
    table = optional + optional_size
    headers = [(data[table + i * 40:table + i * 40 + 8].rstrip(b"\0").decode(), u32(data, table + i * 40 + 12), u32(data, table + i * 40 + 16), u32(data, table + i * 40 + 20)) for i in range(count)]
    image = bytearray(data)

    def offset_of(rva):
        for _, address, size, raw in headers:
            if address <= rva < address + size:
                return raw + rva - address
        raise ValueError(f"no section holds {rva:#x}")

    if debug_size:
        directory = offset_of(debug_rva)
        for entry in range(directory, directory + debug_size, 28):
            image[entry + 4:entry + 8] = bytes(4)  # TimeDateStamp
            size, raw = u32(data, entry + 16), u32(data, entry + 24)
            image[raw:raw + size] = bytes(size)  # the CodeView record: GUID, age, PDB path
            image[entry + 16:entry + 20] = bytes(4)  # SizeOfData: the PDB path's length varies with the linking process's id
    return [(name, address, size, bytes(image[raw:raw + size])) for name, address, size, raw in headers]


def macho_contents(data):
    """A Mach-O executable's sections: the load commands (its UUID) and
    __LINKEDIT (the symbols, the debug map naming each object file and its
    time, the code signature) left out."""
    if u32(data, 0) != 0xFEEDFACF:
        raise ValueError("not a 64-bit Mach-O file")
    count, at = u32(data, 16), 32
    sections = []
    for _ in range(count):
        command, size = u32(data, at), u32(data, at + 4)
        LC_SEGMENT_64 = 0x19
        if command == LC_SEGMENT_64:
            for i in range(u32(data, at + 64)):
                section = at + 72 + i * 80
                name = data[section + 16:section + 32].rstrip(b"\0").decode() + "," + data[section:section + 16].rstrip(b"\0").decode()
                address, length, offset, flags = u64(data, section + 32), u64(data, section + 40), u32(data, section + 48), u32(data, section + 64)
                zerofill = (flags & 0xFF) in (0x1, 0xC, 0x12)  # S_ZEROFILL, S_GB_ZEROFILL, S_THREAD_LOCAL_ZEROFILL
                sections.append((name, address, length, b"" if zerofill else data[offset:offset + length]))
        at += size
    return sections


def same_program(first, second):
    """None when two builds of compiler/ are the same program, else why not.

    Byte for byte the two never are, though the code is the same: the
    linker stamps each link with what differs between two builds of one
    program (docs/selfhost.md, "Bootstrapping"). On Windows the link's time
    and the PDB's GUID and path (the PDB is named after the process that
    linked it); on Linux the ELF symbol table names each unit by the
    temporary .ll file it was compiled from (the IR has no source_filename),
    and the build ID hashes it; on macOS the debug map names each object by
    its path in the build cache, which is keyed by the compiler that built
    it, with its time, and the UUID and code signature hash those. What is
    compared is what the loader maps: every section that is loaded, at its
    address, with those stamps zeroed (PE) or outside it (ELF, Mach-O).
    Debug information is not compared."""
    with open(first, "rb") as file:
        a = file.read()
    with open(second, "rb") as file:
        b = file.read()
    if a == b:
        return None

    if a[:4] == b"\x7fELF":
        contents = elf_contents
    elif a[:2] == b"MZ":
        contents = pe_contents
    elif a[:4] == b"\xcf\xfa\xed\xfe":
        contents = macho_contents
    else:
        return "they differ, and are of no executable format known here"
    ours, theirs = contents(a), contents(b)
    if [s[:3] for s in ours] != [s[:3] for s in theirs]:
        return f"their sections differ: {[s[:3] for s in ours]} and {[s[:3] for s in theirs]}"
    for (name, address, _, x), (_, _, _, y) in zip(ours, theirs):
        if x != y:
            at = next(i for i in range(min(len(x), len(y))) if x[i] != y[i])
            return f"section {name} differs, first at {address + at:#x}"
    return None


def reads_library_source(bootstrap):
    """Whether the bootstrap compiler reads SABLE_LIBRARY_SOURCE (0.9.2 and
    before do not): asked by naming a checkout that is not there, which
    such a compiler refuses before anything else, and an older one ignores."""
    environment = dict(os.environ)
    environment["SABLE_LIBRARY_SOURCE"] = os.path.join(ROOT, "target", "no-such-checkout")
    result = subprocess.run([bootstrap, "--version"], capture_output=True, text=True, encoding="utf-8", errors="replace", env=environment)
    return result.returncode != 0 and "SABLE_LIBRARY_SOURCE" in result.stderr


def stages(bootstrap, count, into, lock, clean):
    compiler = os.path.join(ROOT, "compiler")
    target = os.path.join(compiler, "target")
    built = os.path.join(target, "dev", "sable" + EXE)
    if not reads_library_source(bootstrap):
        fail(f"{bootstrap} does not read SABLE_LIBRARY_SOURCE (0.9.2 and before do not): it would build compiler/ against its own library, which lacks what compiler/ uses; pin a release that reads it (bootstrap.py pin <version>) or pass --bootstrap")
    if os.path.exists(target) and not clean:
        fail(f"{target} exists: each stage is built from nothing, which deletes it; pass --clean to let it")
    os.makedirs(into, exist_ok=True)
    previous = os.path.abspath(bootstrap)
    environment = dict(os.environ)
    if os.name == "nt":
        # lld-link reads options from LINK. The PDB's path is written into
        # the program, and the PDB is named after the process that linked
        # it: of another length, it moves what follows it in .rdata, and
        # the code that refers to that. A fixed name keeps the layout.
        environment["LINK"] = (environment.get("LINK", "") + " /PDBALTPATH:sable.pdb").strip()
    # Only stage 1's compiler may read the checkout's library: the later
    # ones embed it.
    environment.pop("SABLE_LIBRARY_SOURCE", None)
    kept = []
    for stage in range(1, count + 1):
        # Each stage from nothing: the target directory's build cache is
        # keyed by the compiler, so an earlier stage's entries are never
        # used, only kept (gigabytes of them).
        shutil.rmtree(target, ignore_errors=True)
        command = shlex.split(lock) + [previous, "build"] if lock else [previous, "build"]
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
        kept.append(previous)
        say(f"stage {stage}: built in {seconds:.0f} s, kept as {previous}")

    if count >= 3:
        difference = same_program(kept[1], kept[2])
        if difference is not None:
            fail(f"stage 2 and stage 3 differ: {difference}")
        say("stage 2 and stage 3 are the same program")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    fetching = commands.add_parser("fetch")
    fetching.add_argument("--into", default=DEFAULT_INTO)
    pinning = commands.add_parser("pin")
    pinning.add_argument("version")
    staging = commands.add_parser("stages")
    staging.add_argument("--bootstrap")
    staging.add_argument("--stages", type=int, default=3, choices=[1, 2, 3])
    staging.add_argument("--into", default=os.path.join(ROOT, "target", "stages"))
    staging.add_argument("--lock", default="")
    staging.add_argument("--clean", action="store_true")
    comparing = commands.add_parser("compare")
    comparing.add_argument("first")
    comparing.add_argument("second")
    arguments = parser.parse_args()

    if arguments.command == "fetch":
        print(fetch(os.path.abspath(arguments.into)))
    elif arguments.command == "pin":
        pin(arguments.version)
    elif arguments.command == "compare":
        difference = same_program(arguments.first, arguments.second)
        if difference is not None:
            fail(difference)
        say(f"{arguments.first} and {arguments.second} are the same program")
    else:
        bootstrap = os.path.abspath(arguments.bootstrap or fetch(DEFAULT_INTO))
        stages(bootstrap, arguments.stages, os.path.abspath(arguments.into), arguments.lock, arguments.clean)


if __name__ == "__main__":
    main()
