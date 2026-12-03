#!/usr/bin/env python3
"""Sable.Audio against the IETF CELLAR working group's FLAC decoder testbench.

    python3 -I tools/conformance/audio/run.py <data>

<data> is the testbench's subset/ directory (README.md says which): FLAC files
of every block size, predictor, residual coding, channel layout, sample size
and rate the format's subset allows, and metadata to pass over. Each file is
decoded by the library, which checks every frame's CRCs and the MD5 of all the
samples against the one the encoder wrote; the answer gives the samples' MD5
again, worked out apart from the decoder, with how many frames, channels and
bits a sample, and whether the samples come back the same through a WAV file.
They are held to the file's STREAMINFO, read here."""

import pathlib
import sys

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


def main():
    data = pathlib.Path(sys.argv[1])
    files = sorted(data.glob("*.flac"))
    if not files:
        sys.exit(f"no .flac files in {data}")
    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    tally = Tally()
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
    tally.finish()


if __name__ == "__main__":
    main()
