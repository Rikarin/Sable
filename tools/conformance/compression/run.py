#!/usr/bin/env python3
"""Sable.IO.Compression against the formats' own test data.

    python3 -I tools/conformance/compression/run.py <data> [corpus file ...]

<data> has brotli's, zstd's and xz's sources, bzip2's samples and golang/snappy's
test data, unpacked (README.md says which). Every brotli stream of its tests is
what its file has; zstd's golden frames are decompressed, or refused, as they
should be, and its other golden files are compressed and compared; xz's test
files, of xz, .lzma and lzip, are read as xz and lzip read them, or refused
(neither has the expected bytes beside it, so where the zstd, xz or lzip
command is not there, a file that is read is a skip that says so); bzip2's
samples are what their references are; snappy's raw stream is its text; and
Python's zlib and Sable's deflate read each other, by every strategy, window and
level. The corpus files, if any are given, are compressed at each level and read
by the gzip, zstd, brotli, lz4, xz, bzip2 and lzip commands, where there are
such, and what those make is read here; and 7-Zip's archives of them, by each
method, are opened and extracted. Snappy, framed and raw, and snzip read what
each other write, of sizes about its blocks and the corpus files (on Windows,
snzip in WSL). Zips 7-Zip encrypts, by AES and ZipCrypto, of the samples and
the corpus files, are read with the password, and refused with another and
where what is encrypted is changed; 7z archives encrypted are refused. Zips
7-Zip writes by each method are read, and 7-Zip reads those written here; and
zips encrypted as WinZip's description of its AES says (AE-1, which 7-Zip does
not write), made by this script, are read, and refused with another password."""

import hashlib
import hmac
import os
import pathlib
import shutil
import struct
import subprocess
import sys
import tempfile
import zlib

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build

LEVELS = {
    "gzip": range(0, 10), "zstd": [-5, -1, *range(1, 20)], "brotli": range(0, 12), "lz4": range(1, 13),
    "xz": range(0, 10), "lzma": range(0, 10), "lzip": range(0, 10), "bzip2": range(1, 10),
}
COMMANDS = {"gzip": "gzip", "zstd": "zstd", "brotli": "brotli", "lz4": "lz4", "xz": "xz", "lzma": "xz", "lzip": "lzip", "bzip2": "bzip2"}
READERS = {
    "gzip": ["gzip", "-dc"], "zstd": ["zstd", "-dcq"], "brotli": ["brotli", "-dc"], "lz4": ["lz4", "-dcq"],
    "xz": ["xz", "-dc"], "lzma": ["xz", "-dc", "--format=lzma"], "lzip": ["lzip", "-dc"], "bzip2": ["bzip2", "-dc"],
}
WRITERS = {
    "gzip": lambda level: ["gzip", "-c", f"-{max(level, 1)}"],
    "zstd": lambda level: ["zstd", "-cq", f"-{level}" if level > 0 else f"--fast={-level}"],
    "brotli": lambda level: ["brotli", "-c", "-q", str(level)],
    "lz4": lambda level: ["lz4", "-cq", f"-{level}"],
    "xz": lambda level: ["xz", "-c", f"-{level}"],
    "lzma": lambda level: ["xz", "-c", "--format=lzma", f"-{level}"],
    "lzip": lambda level: ["lzip", "-c", f"-{level}"],
    "bzip2": lambda level: ["bzip2", "-c", f"-{level}"],
}
# 7-Zip's methods, and filters before them.
SEVEN_ZIP = [["-m0=LZMA"], ["-m0=LZMA2", "-mmt=4"], ["-m0=PPMd"], ["-m0=Deflate"], ["-m0=Deflate64"], ["-m0=BZip2"], ["-m0=Copy"],
             ["-m0=BCJ2", "-m1=LZMA", "-m2=LZMA", "-m3=LZMA", "-mb0s0:1", "-mb0s1:2", "-mb0s2:3"],
             ["-m0=Delta:4", "-m1=LZMA2"], ["-m0=ARM64", "-m1=LZMA2"], ["-m0=ARMT", "-m1=LZMA2"],
             ["-m0=PPC", "-m1=LZMA2"], ["-m0=SPARC", "-m1=LZMA2"], ["-ms=off"], ["-mhc=off"]]
XZ_FILES = {".xz": "xz", ".lzma": "lzma", ".lz": "lzip"}
# The methods 7-Zip writes in a zip that are read here (LZMA with its end
# marker and without), and those written here, each of which 7-Zip reads.
ZIP_READ = ["Copy", "Deflate", "Deflate64", "BZip2", "LZMA", "LZMA:eos=off"]
ZIP_WRITTEN = ["store", "deflate", "bzip2", "lzma", "zstd", "xz"]
# Good to xz, which reads lzip as lzip 1.17 did; refused by lzip since 1.18
# (version 0) and 1.20 (trailing bytes that begin as a member), as by Sable.
LZIP_REFUSED = {"good-1-v0.lz", "good-1-v0-trailing-1.lz", "good-2-v0-v1.lz", "good-2-v1-v0.lz", "good-1-v1-trailing-2.lz"}


def samples():
    """Bytes that zlib compresses in each of its ways."""
    state = 1
    noise = bytearray()
    while len(noise) < 100_000:
        state = state * 6364136223846793005 + 1442695040888963407 & (1 << 64) - 1
        noise.append(state >> 56)
    text = " ".join(str(i * i % 9973) for i in range(40_000)).encode()
    return {
        "empty": b"", "one": b"x", "noise": bytes(noise), "zeros": bytes(200_000), "text": text,
        "mixed": text[:50_000] + bytes(noise[:50_000]) + bytes(60_000) + text[20_000:90_000],
        "far": (text[:32_768] + bytes(noise[:40])) * 4,
    }


def snzip():
    """How snzip is run: a function of its switches and the files it reads
    and writes, true where it succeeded; None if there is no snzip. It is
    $SNZIP (its words), or the snzip command, or, on Windows, snzip in WSL
    (on its path or in ~/.local/bin), given its files' WSL paths: wsl.exe
    loses the end of standard input now and then, which leaves snzip
    waiting."""
    def run(command, switches, source, target):
        with open(source, "rb") as given, open(target, "wb") as made:
            try:
                done = subprocess.run([*command, *switches], stdin=given, stdout=made, stderr=subprocess.DEVNULL, timeout=120)
            except subprocess.TimeoutExpired:
                return False
        return done.returncode == 0

    if "SNZIP" in os.environ:
        return lambda switches, source, target: run(os.environ["SNZIP"].split(), switches, source, target)
    if shutil.which("snzip"):
        return lambda switches, source, target: run(["snzip"], switches, source, target)
    if shutil.which("wsl.exe") is None:
        return None
    script = 'PATH="$HOME/.local/bin:$PATH"; i=$(wslpath "$1"); o=$(wslpath "$2"); shift 2; exec snzip "$@" < "$i" > "$o"'
    found = subprocess.run(["wsl.exe", "-e", "sh", "-c", 'PATH="$HOME/.local/bin:$PATH" exec snzip -h'],
                           stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    if b"framing2" not in found.stdout:
        return None

    def in_wsl(switches, source, target):
        try:
            done = subprocess.run(["wsl.exe", "-e", "sh", "-c", script, "snzip", str(source), str(target), *switches],
                                  stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=120)
        except subprocess.TimeoutExpired:
            return False
        return done.returncode == 0
    return in_wsl


def snappy_samples():
    """What snzip is checked with: nothing, one byte, sizes either side of
    Snappy's 64 KiB block and snzip's 32 KiB legacy one, what does not
    compress, and much."""
    made = samples()
    text, noise = made["text"], made["noise"]
    sizes = {}
    for size in (32_767, 32_768, 32_769, 65_535, 65_536, 65_537, 131_071, 131_072, 131_073, 196_609):
        sizes[f"text {size}"] = (text * (size // len(text) + 1))[:size]
        sizes[f"noise {size}"] = (noise * (size // len(noise) + 1))[:size]
    large = (made["mixed"] + made["far"]) * 40
    return {**made, **sizes, "large": large[:20_000_000]}


def check_snzip(question, scratch, tally, corpus):
    """Snappy against snzip both ways, for each format Sable has: framing2
    (snzip's default, the stream format) and raw; and the formats snzip has
    that Sable has not, skipped."""
    command = snzip()
    if command is None:
        tally.skip("snzip", "no such command")
        return
    for name in ("framing", "hadoop-snappy", "snappy-java", "snappy-in-java", "comment-43", "iwa", "snzip"):
        tally.skip(f"snzip {name}", "not a format of Sable's")
    made = scratch / "made"
    back = scratch / "back"
    inputs = [*snappy_samples().items(), *((path, pathlib.Path(path).read_bytes()) for path in corpus)]
    plain = scratch / "plain"
    for format, codec in (("framing2", "snappy"), ("raw", "snappy-raw")):
        for name, content in inputs:
            plain.write_bytes(content)
            reply = question("compress", codec, plain, made, 0)
            read = reply.isdigit() and command(["-dc", "-t", format], made, back)
            tally.check(f"snzip {format} reads", read and back.read_bytes() == content, f"{name}: {reply}, snzip {'read it' if read else 'failed'}")
            # snzip's blocks of each size; raw is one block, of the size given.
            for switches in ([], ["-b", "1000"], ["-b", "4096"], ["-b", "65536"]) if format == "framing2" else ([],):
                sized = ["-s", str(len(content))] if format == "raw" else []
                written = command(["-c", "-t", format, *sized, *switches], plain, made)
                reply = question("decompress", codec, made, back) if written else "snzip failed"
                tally.check(f"snzip {format} writes", reply.isdigit() and back.read_bytes() == content, f"{name} {' '.join(switches)}: {reply}")


def zip_entry_data(archive):
    """Where the first entry's bytes start in a zip, and how many there are,
    as its central directory says."""
    data = archive.read_bytes()
    end = data.rfind(b"PK\x05\x06")
    central = int.from_bytes(data[end + 16:end + 20], "little")
    compressed = int.from_bytes(data[central + 20:central + 24], "little")
    local = int.from_bytes(data[central + 42:central + 46], "little")
    names = int.from_bytes(data[local + 26:local + 28], "little") + int.from_bytes(data[local + 28:local + 30], "little")
    return local + 30 + names, compressed


def check_encrypted_zips(question, scratch, tally, corpus):
    """Zips 7-Zip encrypts with a password, by each of its ways (WinZip's AES
    of 128, 192 and 256 bits, and ZipCrypto), stored and deflated, of a file
    and of its standard input (whose sizes follow the bytes): read with the
    password, the same bytes; refused with another; and refused where a byte
    of what AES encrypted, or of what ZipCrypto encrypted after its header,
    is changed. And 7z archives encrypted, their names too (-mhe), refused as
    not supported."""
    if shutil.which("7z") is None:
        tally.skip("encrypted zips", "no 7z command")
        return
    plain = scratch / "secret.bin"
    archive = scratch / "secret.zip"
    out = scratch / "secret"
    inputs = [*samples().items(), *((path, pathlib.Path(path).read_bytes()) for path in corpus)]
    for name, content in inputs:
        plain.write_bytes(content)
        for encryption in ("AES128", "AES192", "AES256", "ZipCrypto"):
            for method in ("Copy", "Deflate"):
                # 7-Zip stores what it reads from its standard input by AES
                # alone.
                for streamed in (False, True) if method == "Deflate" or encryption != "ZipCrypto" else (False,):
                    archive.unlink(missing_ok=True)
                    command = ["7z", "a", "-bd", "-y", "-tzip", "-psable", f"-mem={encryption}", f"-mm={method}"]
                    with plain.open("rb") as source:
                        if streamed:
                            subprocess.run([*command, "-sisecret.bin", str(archive)], stdin=source, stdout=subprocess.DEVNULL, check=True)
                        else:
                            subprocess.run([*command, str(archive), str(plain)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, check=True)
                    what = f"{name} by {encryption}, {method}{', streamed' if streamed else ''}"
                    shutil.rmtree(out, ignore_errors=True)
                    reply = question("unzip", archive, out, "sable")
                    read = reply == "1" and (out / "secret.bin").read_bytes() == content
                    tally.check("encrypted zips read", read, f"{what}: {reply}")
                    shutil.rmtree(out, ignore_errors=True)
                    reply = question("unzip", archive, out, "Sable")
                    tally.check("encrypted zips, another password", reply.startswith("error"), f"{what}: {reply}")
                    start, count = zip_entry_data(archive)
                    if encryption == "ZipCrypto" and count <= 12:
                        continue
                    changed = bytearray(archive.read_bytes())
                    header = 12 if encryption == "ZipCrypto" else 0
                    changed[start + header + (count - header) // 2] ^= 0x5A
                    archive.write_bytes(changed)
                    shutil.rmtree(out, ignore_errors=True)
                    reply = question("unzip", archive, out, "sable")
                    tally.check("encrypted zips changed", reply.startswith("error"), f"{what}: {reply}")
        for switches in (["-psable"], ["-psable", "-mhe=on"]):
            made = scratch / "secret.7z"
            made.unlink(missing_ok=True)
            subprocess.run(["7z", "a", "-bd", "-y", *switches, str(made), str(plain)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, check=True)
            shutil.rmtree(out, ignore_errors=True)
            reply = question("archive", made, out)
            # An empty file has no stream to encrypt: only its name, with -mhe.
            if not content and len(switches) == 1:
                tally.check("encrypted 7z refused", reply == "1", f"{name} by {' '.join(switches)}, nothing encrypted: {reply}")
            else:
                tally.check("encrypted 7z refused", reply.startswith("error") and "not supported" in reply, f"{name} by {' '.join(switches)}: {reply}")
    shutil.rmtree(out, ignore_errors=True)


def check_zip_methods(question, scratch, tally, corpus):
    """Zips 7-Zip writes by each method, read here; and those written here,
    whole and in parts, plain and encrypted, which 7-Zip finds right."""
    if shutil.which("7z") is None:
        tally.skip("zip methods", "no 7z command")
        return
    listed = subprocess.run(["7z", "i"], stdout=subprocess.PIPE).stdout.decode("utf-8", "replace")
    plain = scratch / "plain.bin"
    archive = scratch / "plain.zip"
    out = scratch / "unzipped"
    for name, content in [*samples().items(), *((path, pathlib.Path(path).read_bytes()) for path in corpus)]:
        plain.write_bytes(content)
        for method in ZIP_READ:
            archive.unlink(missing_ok=True)
            subprocess.run(["7z", "a", "-bd", "-y", "-tzip", f"-mm={method}", str(archive), str(plain)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, check=True)
            shutil.rmtree(out, ignore_errors=True)
            reply = question("archive", archive, out)
            tally.check("zips by each method read", reply == "1" and (out / "plain.bin").read_bytes() == content, f"{name} by {method}: {reply}")
        for method in ZIP_WRITTEN:
            if method == "zstd" and "ZSTD" not in listed:
                tally.skip("zips by each method written", "this 7z has no Zstandard")
                continue
            # 7-Zip takes the end of an xz stream of nothing, which xz writes
            # the same, for bytes too many.
            if method == "xz" and not content:
                tally.skip("zips by each method written", "nothing by xz")
                continue
            for password in ("", "sable"):
                reply = question("zip", method, plain, archive, password)
                shutil.rmtree(out, ignore_errors=True)
                theirs = subprocess.run(["7z", "x", "-bd", "-y", f"-p{password}", f"-o{out}", str(archive)], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                right = reply == "2" and theirs.returncode == 0 and all((out / part).read_bytes() == content for part in ("whole", "parts"))
                tally.check("zips by each method written", right, f"{name} by {method}{', encrypted' if password else ''}: {reply}")
    shutil.rmtree(out, ignore_errors=True)


def winzip(name, content, password, strength, method, version=1):
    """A zip of one entry encrypted as WinZip's "AES Encryption Information"
    says: strength 1 to 3 for AES of 128, 192 and 256 bits, method 0 or 8,
    AE-1 (which keeps the CRC) or AE-2. OpenSSL is asked for AES alone."""
    size = 8 + 8 * strength
    salt = hashlib.sha256(content).digest()[:size // 2]
    keys = hashlib.pbkdf2_hmac("sha1", password, salt, 1000, 2 * size + 2)
    body = content
    if method == 8:
        packer = zlib.compressobj(9, zlib.DEFLATED, -15)
        body = packer.compress(content) + packer.flush()
    # Counter mode, the counter from one with its lowest byte first.
    counters = b"".join((i + 1).to_bytes(16, "little") for i in range((len(body) + 15) // 16))
    stream = subprocess.run(["openssl", "enc", f"-aes-{8 * size}-ecb", "-nopad", "-K", keys[:size].hex()], input=counters, stdout=subprocess.PIPE, check=True).stdout
    secret = bytes(a ^ b for a, b in zip(body, stream))
    data = salt + keys[2 * size:] + secret + hmac.new(keys[size:2 * size], secret, "sha1").digest()[:10]
    extra = struct.pack("<HHH2sBH", 0x9901, 7, version, b"AE", strength, method)
    header = struct.pack("<HHHIIIIHH", 51, 1, 99, 0x58A63905, zlib.crc32(content) if version == 1 else 0, len(data), len(content), len(name), len(extra))
    local = b"PK\3\4" + header + name + extra + data
    central = b"PK\1\2" + struct.pack("<H", 51) + header + struct.pack("<HHHII", 0, 0, 0, 0x20, 0) + name + extra
    return local + central + b"PK\5\6" + struct.pack("<HHHHIIH", 0, 0, 1, 1, len(central), len(local), 0)


def check_winzip(question, scratch, tally):
    if shutil.which("openssl") is None:
        tally.skip("WinZip's AES", "no openssl command")
        return
    archive = scratch / "winzip.zip"
    out = scratch / "winzip"
    for name, content in samples().items():
        if len(content) > 1 << 20:
            continue
        for strength in (1, 2, 3):
            for method in (0, 8):
                for version in (1, 2):
                    archive.write_bytes(winzip(b"a.bin", content, b"sable", strength, method, version))
                    what = f"{name}, strength {strength}, method {method}, AE-{version}"
                    shutil.rmtree(out, ignore_errors=True)
                    reply = question("unzip", archive, out, "sable")
                    tally.check("WinZip's AES read", reply == "1" and (out / "a.bin").read_bytes() == content, f"{what}: {reply}")
                    shutil.rmtree(out, ignore_errors=True)
                    reply = question("unzip", archive, out, "Sable")
                    tally.check("WinZip's AES, another password", reply.startswith("error"), f"{what}: {reply}")
    shutil.rmtree(out, ignore_errors=True)


def check_commands(question, scratch, tally, corpus):
    """The corpus files by each codec's command and by 7-Zip: what Sable makes
    read by the command, and what the command makes read here."""
    made = scratch / "made"
    for path in corpus:
        content = pathlib.Path(path).read_bytes()
        for codec, levels in LEVELS.items():
            if shutil.which(COMMANDS[codec]) is None:
                tally.skip(codec, "no such command")
                continue
            for level in levels:
                # Not what the command wrote at the level before: a compressor
                # that failed would pass by it.
                made.unlink(missing_ok=True)
                reply = question("compress", codec, path, made, level)
                read = None
                if reply.isdigit():
                    with made.open("rb") as source:
                        read = subprocess.run(READERS[codec], stdin=source, stdout=subprocess.PIPE).stdout
                tally.check(f"{codec} command reads", read == content, f"{path} at {level}: {reply}")
                with made.open("wb") as target:
                    subprocess.run([*WRITERS[codec](level), path], stdout=target, check=True)
                reply = question("decompress", codec, made, scratch / "back")
                tally.check(f"{codec} command writes", reply.isdigit() and (scratch / "back").read_bytes() == content, f"{path} at {level}: {reply}")
        if shutil.which("7z") is None:
            tally.skip("7z", "no such command")
            continue
        for switches in SEVEN_ZIP:
            archive = scratch / "made.7z"
            archive.unlink(missing_ok=True)
            subprocess.run(["7z", "a", "-bd", "-y", *switches, str(archive), path], stdout=subprocess.DEVNULL, check=True)
            out = scratch / "out"
            shutil.rmtree(out, ignore_errors=True)
            reply = question("archive", archive, out)
            extracted = out / pathlib.Path(path).name
            tally.check("7z archives", reply == "1" and extracted.read_bytes() == content, f"{path} by {' '.join(switches)}: {reply}")


def check_read(tally, part, name, codec, packed, reply, made):
    """A file that must be read, with no expected bytes beside it: the bytes
    read are those its command reads. Where there is no such command, or it
    refuses the file, nothing is compared, which is no pass but a skip."""
    if not reply.isdigit():
        tally.check(part, False, f"{name}: {reply}")
        return
    command = COMMANDS[codec]
    if shutil.which(command) is None:
        tally.skip(part, f"read, its bytes not compared: no {command} command")
        return
    theirs = subprocess.run([*READERS[codec], str(packed)], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    if theirs.returncode != 0:
        tally.skip(part, f"read, its bytes not compared: {command} refuses it")
        return
    tally.check(part, theirs.stdout == made.read_bytes(), f"{name}: {reply}, not the bytes {command} reads")


def check_zstd(question, scratch, tally, data):
    """Zstd's golden frames, and its golden files and dictionaries."""
    tests = next(iter(sorted(data.glob("zstd*/**/tests/golden-decompression"))), None)
    if tests is None:
        tally.absent("zstd golden")
        return
    tests = tests.parent
    made = scratch / "made"
    for packed in sorted((tests / "golden-decompression").glob("*.zst")):
        check_read(tally, "zstd frames", packed.name, "zstd", packed, question("decompress", "zstd", packed, made), made)
    for packed in sorted((tests / "golden-decompression-errors").glob("*.zst")):
        reply = question("decompress", "zstd", packed, made)
        tally.check("zstd errors", reply.startswith("error"), f"{packed.name}: {reply}")
    for plain in sorted((tests / "golden-compression").iterdir()):
        for level in LEVELS["zstd"]:
            reply = question("compress", "zstd", plain, made, level)
            if reply.isdigit() and shutil.which("zstd") is None:
                tally.skip("zstd files", "written and read here, not by zstd: no zstd command")
                continue
            read = reply.isdigit() and subprocess.run([*READERS["zstd"], str(made)], stdout=subprocess.PIPE).stdout == plain.read_bytes()
            tally.check("zstd files", read, f"{plain.name} at {level}: {reply}")
        for dictionary in sorted((tests / "golden-dictionaries").iterdir()):
            reply = question("dictionary", "zstd", dictionary, plain)
            tally.check("zstd dictionaries", reply.isdigit(), f"{dictionary.name}: {reply}")


def check_xz(question, scratch, tally, data):
    """xz's test files: the good are read as xz, or lzip, reads them, the bad
    refused; the unsupported are refused or read, and never otherwise."""
    files = next(iter(sorted(data.glob("xz*/**/tests/files"))), None)
    if files is None:
        tally.absent("xz files")
        return
    made = scratch / "made"
    for packed in sorted(files.iterdir()):
        kind = packed.name.split("-")[0]
        codec = XZ_FILES.get(packed.suffix)
        if codec is None:
            continue
        reply = question("decompress", codec, packed, made)
        if packed.name in LZIP_REFUSED:
            tally.check(f"{codec} good files", reply.startswith("error"), f"{packed.name} (refused as lzip does): {reply}")
        elif kind == "good":
            check_read(tally, f"{codec} good files", packed.name, codec, packed, reply, made)
        elif kind == "bad":
            tally.check(f"{codec} bad files", reply.startswith("error"), f"{packed.name}: {reply}")
        else:
            tally.check(f"{codec} unsupported files", reply.startswith("error") or reply.isdigit(), f"{packed.name}: {reply}")


def main():
    data = pathlib.Path(sys.argv[1])
    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    tally = Tally()
    with tempfile.TemporaryDirectory(prefix="sable-compression-") as directory:
        scratch = pathlib.Path(directory)
        made = scratch / "made"

        def question(*parts):
            return ask(program, ["\t".join(str(part) for part in parts)])[0]

        # Brotli's own streams.
        streams = sorted(data.glob("brotli*/**/tests/testdata/*.compressed*"))
        if not streams:
            tally.absent("brotli streams")
        for packed in streams:
            expected = packed.with_name(packed.name.split(".compressed")[0])
            reply = question("decompress", "brotli", packed, made)
            tally.check("brotli streams", not reply.startswith(("error", "other")) and made.read_bytes() == expected.read_bytes(), f"{packed.name}: {reply}")

        check_zstd(question, scratch, tally, data)
        check_xz(question, scratch, tally, data)

        # bzip2's samples, read and written.
        packs = sorted(data.glob("bzip2*/**/sample*.bz2"))
        if not packs:
            tally.absent("bzip2 samples")
        for packed in packs:
            reference = packed.with_suffix(".ref")
            reply = question("decompress", "bzip2", packed, made)
            tally.check("bzip2 samples", reply.isdigit() and made.read_bytes() == reference.read_bytes(), f"{packed.name}: {reply}")
            for level in LEVELS["bzip2"]:
                reply = question("compress", "bzip2", reference, made, level)
                tally.check("bzip2 samples written", reply.isdigit(), f"{reference.name} at {level}: {reply}")

        # golang/snappy's raw stream.
        streams = sorted(data.glob("snappy*/**/*.rawsnappy"))
        if not streams:
            tally.absent("snappy streams")
        for packed in streams:
            reply = question("decompress", "snappy-raw", packed, made)
            tally.check("snappy streams", reply.isdigit() and made.read_bytes() == packed.with_suffix("").read_bytes(), f"{packed.name}: {reply}")

        # Python's zlib.
        plain = scratch / "plain"
        for name, content in samples().items():
            plain.write_bytes(content)
            for strategy in (zlib.Z_DEFAULT_STRATEGY, zlib.Z_FILTERED, zlib.Z_HUFFMAN_ONLY, zlib.Z_RLE, zlib.Z_FIXED):
                for bits in (9, 12, 15):
                    for level in (0, 1, 6, 9):
                        for codec, window in (("deflate", -bits), ("zlib", bits), ("gzip", bits + 16)):
                            packer = zlib.compressobj(level, zlib.DEFLATED, window, 1 + level % 9, strategy)
                            packed = packer.compress(content[:len(content) // 2]) + packer.flush(zlib.Z_SYNC_FLUSH) + packer.compress(content[len(content) // 2:]) + packer.flush()
                            made.write_bytes(packed)
                            reply = question("decompress", codec, made, scratch / "back")
                            tally.check(f"zlib to {codec}", reply.isdigit() and (scratch / "back").read_bytes() == content, f"{name}, {strategy}, {bits}, {level}: {reply}")
            for codec, window in (("deflate", -15), ("zlib", 15), ("gzip", 31)):
                for level in range(10):
                    reply = question("compress", codec, plain, made, level)
                    tally.check(f"{codec} to zlib", reply.isdigit() and zlib.decompress(made.read_bytes(), window) == content, f"{name} at {level}: {reply}")

        check_snzip(question, scratch, tally, sys.argv[2:])
        check_encrypted_zips(question, scratch, tally, sys.argv[2:])
        check_zip_methods(question, scratch, tally, sys.argv[2:])
        check_winzip(question, scratch, tally)

        check_commands(question, scratch, tally, sys.argv[2:])
    tally.finish()


if __name__ == "__main__":
    main()
