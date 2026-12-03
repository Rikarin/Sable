#!/usr/bin/env python3
"""Sable.Audio against the IETF CELLAR working group's FLAC decoder testbench,
the Opus test vectors of RFC 6716 as RFC 8251 updates them, ISO/IEC 11172-4's
Layer III compliance streams and Xiph's Vorbis test files.

    python3 -I tools/conformance/audio/run.py [<flac>] [--opus <vectors>]
        [--mp3 <compliance>] [--vorbis <files> <references>]

<flac> is the testbench's subset/ directory (README.md says which): FLAC files
of every block size, predictor, residual coding, channel layout, sample size
and rate the format's subset allows, and metadata to pass over. Each file is
decoded by the library, which checks every frame's CRCs and the MD5 of all the
samples against the one the encoder wrote; the answer gives the samples' MD5
again, worked out apart from the decoder, with how many frames, channels and
bits a sample, and whether the samples come back the same through a WAV file.
They are held to the file's STREAMINFO, read here.

<vectors> is the directory of testvector01.bit to testvector12.bit with their
.dec and m.dec outputs (opus_testvectors-rfc8251.tar.gz). Each vector is decoded
at 48 kHz in stereo and in mono: every packet's final range must be the one the
vector gives, and the output must pass opus_compare (a quality of 0 or more,
ported into the answer) against the .dec or the m.dec output, as the RFC's
run_vectors.sh has it.

<compliance> is ISO/IEC 11172-4's streams and reference outputs, unzipped.
Every stream of Layer III in it (found by its first frame header) is decoded
by Mp3File and held to the reference output beside it of the same name (a
.wav, or raw 16-bit .pcm, .raw or .dec, read in whichever byte order matches
better, which is said): the same number of samples, none more than one
16-bit step apart. A stream with no reference beside it is skipped, saying so.

<files> is Xiph's Vorbis test files (.ogg) and <references> oggdec's WAV
decodings of them, <name>.wav: each file decoded by OggVorbisFile is held to
its WAV, every sample rounded to 16 bits within one step, a chained file's
streams one after another as oggdec writes them.

Where a directory is not there, its part is skipped, saying why; nothing is
downloaded, and nothing in the directories is run."""

import pathlib
import sys
import tempfile

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build


def stream_info(path):
    """STREAMINFO's rate, channels, bits, frames and MD5, read here."""
    data = path.read_bytes()[:42]
    if data[:4] != b"fLaC" or data[4] & 0x7F != 0:
        return None
    info = data[8:42]
    packed = int.from_bytes(info[10:18], "big")
    return packed >> 44, (packed >> 41 & 7) + 1, (packed >> 36 & 31) + 1, packed & 0xFFFFFFFFF, info[18:34].hex()


def flac(program, tally, data):
    files = sorted(data.glob("*.flac"))
    if not files:
        sys.exit(f"no .flac files in {data}")
    answers = ask(program, [str(path.resolve()) for path in files])
    for path, answer in zip(files, answers):
        info = stream_info(path)
        if info is None:
            tally.skip("flac", "no STREAMINFO first")
            continue
        rate, channels, bits, frames, md5 = info
        expected = f"ok {rate} {channels} {bits} {frames if frames else '-'} {md5} wav"
        got = answer if frames else " ".join(answer.split(" ")[:4] + ["-"] + answer.split(" ")[5:])
        tally.check("flac", got == expected, f"{path.name}: {answer}, not {expected}")


def opus(program, tally, data):
    vectors = sorted(data.glob("testvector*.bit"))
    if not vectors:
        sys.exit(f"no testvector*.bit in {data}")
    requests = []
    for channels in (2, 1):
        for bit in vectors:
            dec = bit.with_suffix(".dec")
            mdec = bit.with_name(bit.stem + "m.dec")
            requests.append((f"opus {channels} {bit.resolve()} {dec.resolve()} {mdec.resolve()}", f"{bit.stem} {'stereo' if channels == 2 else 'mono'}"))
    answers = ask(program, [request for request, _ in requests])
    for (_, name), answer in zip(requests, answers):
        words = answer.split(" ")
        passed = words[0] == "ok" and words[2] == "0" and max(float(words[3]), float(words[4])) >= 0
        tally.check("opus", passed, f"{name}: {answer} (ok, packets, wrong final ranges, quality against .dec and m.dec)")


def pcm16(data, big):
    """16-bit samples of raw bytes, in the byte order asked."""
    return [int.from_bytes(data[i : i + 2], "big" if big else "little", signed=True) for i in range(0, len(data) - 1, 2)]


def wav16(path):
    """A WAV file's samples as 16-bit, or None where it is not PCM of 16 or
    24 bits."""
    data = path.read_bytes()
    if data[:4] != b"RIFF" or data[8:12] != b"WAVE":
        return None
    at, bits, samples = 12, None, None
    while at + 8 <= len(data):
        kind, size = data[at : at + 4], int.from_bytes(data[at + 4 : at + 8], "little")
        body = data[at + 8 : at + 8 + size]
        if kind == b"fmt ":
            bits = int.from_bytes(body[14:16], "little")
        elif kind == b"data":
            if bits == 16:
                samples = pcm16(body, False)
            elif bits == 24:
                samples = [(int.from_bytes(body[i : i + 3], "little", signed=True) + 128) >> 8 for i in range(0, len(body) - 2, 3)]
        at += 8 + size + (size & 1)
    return samples


def compare(tally, part, name, ours, reference):
    """Ours against the reference, both 16-bit: the counts the same, no
    sample more than one step apart."""
    if len(ours) != len(reference):
        tally.check(part, False, f"{name}: {len(ours)} samples, the reference {len(reference)}")
        return
    worst = max((abs(a - b) for a, b in zip(ours, reference)), default=0)
    tally.check(part, worst <= 1, f"{name}: samples up to {worst} steps from the reference's")


def decoded(program, kind, files):
    """Each file decoded by the library, its samples as 16-bit, or the
    error."""
    out = pathlib.Path(tempfile.mkdtemp(prefix="sable-audio-"))
    requests = [f"{kind} {path.resolve()} {out / (str(i) + '.pcm')}" for i, path in enumerate(files)]
    answers = ask(program, requests)
    results = []
    for i, answer in enumerate(answers):
        if answer.startswith("ok"):
            results.append((answer, pcm16((out / (str(i) + ".pcm")).read_bytes(), False)))
        else:
            results.append((answer, None))
    return results


def layer3(path):
    """Whether a file's first frame, past any ID3v2 tag, is Layer III."""
    data = path.read_bytes()[:65536]
    at = 0
    if data[:3] == b"ID3" and len(data) >= 10:
        at = 10 + sum((data[6 + i] & 0x7F) << (7 * (3 - i)) for i in range(4))
    return len(data) >= at + 4 and data[at] == 0xFF and data[at + 1] & 0xE0 == 0xE0 and data[at + 1] & 6 == 2


def mp3(program, tally, data):
    if not data.is_dir():
        tally.skip("mp3", f"no {data}: ISO/IEC 11172-4's streams are not there; not checked against them, at the user's choice (#517)")
        return
    streams = sorted(path for path in data.rglob("*") if path.is_file() and path.suffix.lower() not in (".wav", ".pcm", ".raw", ".dec", ".txt", ".doc", ".pdf") and layer3(path))
    if not streams:
        tally.skip("mp3", f"no stream of Layer III in {data}")
        return
    for path, (answer, ours) in zip(streams, decoded(program, "mp3", streams)):
        if ours is None:
            tally.check("mp3", False, f"{path.name}: {answer}")
            continue
        references = [path.with_suffix(suffix) for suffix in (".wav", ".pcm", ".raw", ".dec")]
        reference = next((r for r in references if r.exists()), None)
        if reference is None:
            tally.skip("mp3", "no reference output beside the stream")
            continue
        if reference.suffix == ".wav":
            samples = wav16(reference)
            if samples is None:
                tally.skip("mp3", "a reference WAV not of 16 or 24 bits")
                continue
            compare(tally, "mp3", path.name, ours, samples)
            continue
        raw = reference.read_bytes()
        little, big = pcm16(raw, False), pcm16(raw, True)
        error = lambda samples: max((abs(a - b) for a, b in zip(ours, samples)), default=0)
        better, order = (big, "big-endian") if error(big) < error(little) else (little, "little-endian")
        print(f"{path.name}: {reference.name} read {order}, {answer}")
        compare(tally, "mp3", path.name, ours, better)


def vorbis(program, tally, files, references):
    if not files.is_dir() or not references.is_dir():
        tally.skip("vorbis", f"no {files} or {references}: Xiph's files and oggdec's decodings are not there; not checked against them, at the user's choice (#528)")
        return
    oggs = sorted(files.glob("*.ogg"))
    if not oggs:
        tally.skip("vorbis", f"no .ogg in {files}")
        return
    for path, (answer, ours) in zip(oggs, decoded(program, "vorbis", oggs)):
        reference = references / (path.stem + ".wav")
        if not reference.exists():
            tally.skip("vorbis", "no oggdec decoding of the file")
            continue
        if ours is None:
            tally.check("vorbis", False, f"{path.name}: {answer}")
            continue
        samples = wav16(reference)
        if samples is None:
            tally.skip("vorbis", "a reference WAV not of 16 or 24 bits")
            continue
        compare(tally, "vorbis", path.name, ours, samples)


def main():
    arguments = sys.argv[1:]
    opus_data = mp3_data = vorbis_data = None
    if "--opus" in arguments:
        at = arguments.index("--opus")
        opus_data = pathlib.Path(arguments[at + 1])
        del arguments[at:at + 2]
    if "--mp3" in arguments:
        at = arguments.index("--mp3")
        mp3_data = pathlib.Path(arguments[at + 1])
        del arguments[at:at + 2]
    if "--vorbis" in arguments:
        at = arguments.index("--vorbis")
        vorbis_data = (pathlib.Path(arguments[at + 1]), pathlib.Path(arguments[at + 2]))
        del arguments[at:at + 3]
    if not arguments and opus_data is None and mp3_data is None and vorbis_data is None:
        sys.exit(__doc__)
    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    tally = Tally()
    if arguments:
        flac(program, tally, pathlib.Path(arguments[0]))
    if opus_data is not None:
        opus(program, tally, opus_data)
    if mp3_data is not None:
        mp3(program, tally, mp3_data)
    if vorbis_data is not None:
        vorbis(program, tally, *vorbis_data)
    tally.finish()


if __name__ == "__main__":
    main()
