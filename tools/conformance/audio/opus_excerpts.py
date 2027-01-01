#!/usr/bin/env python3
"""The excerpts of the Opus test vectors that Sable.Audio's own tests decode.

    python3 -I tools/conformance/audio/opus_excerpts.py <vectors>

<vectors> is the directory run.py's --opus takes. Each excerpt is a run of a
vector's packets, as the vector has them (a big-endian length, the encoder's
final range, the packet), written to tests/lib/Sable.Audio/opus/. The tests
hold the decoder to every packet's final range; and where an excerpt starts
the vector and is SILK alone, which the reference decodes in fixed point, to
the reference's output exactly: this prints the MD5 of that output, at 48 kHz
in stereo, for the tests to hold."""

import argparse
import hashlib
import pathlib
import struct

OUT = pathlib.Path(__file__).resolve().parents[3] / "tests/lib/Sable.Audio/opus"

# The vector, the first packet and how many: what each covers.
EXCERPTS = [
    ("celt", 1, 0, 24),  # CELT in stereo, every framing code
    ("silk-nb", 2, 0, 40),  # SILK at 8 kHz, 60 ms packets of 3 frames
    ("silk-stereo", 4, 630, 30),  # SILK at 16 kHz turning stereo
    ("hybrid", 5, 1000, 40),  # hybrid, turning stereo
    ("silk-to-celt", 8, 0, 40),  # SILK to CELT, with redundancy
    ("celt-framing", 10, 0, 60),  # CELT, mono and stereo, frames of 2.5 to 20 ms
    ("silk-to-hybrid", 12, 370, 40),  # SILK at 12 kHz to hybrid and back
]


def packets(data):
    at = 0
    while at < len(data):
        (length,) = struct.unpack(">I", data[at : at + 4])
        yield data[at : at + 8 + length]
        at += 8 + length


def main():
    arguments = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    arguments.add_argument("vectors", type=pathlib.Path, help="the directory of testvector01.bit to testvector12.bit")
    vectors = arguments.parse_args().vectors
    OUT.mkdir(parents=True, exist_ok=True)
    for name, vector, first, count in EXCERPTS:
        chosen = list(packets((vectors / f"testvector{vector:02d}.bit").read_bytes()))[first : first + count]
        (OUT / f"{name}.bit").write_bytes(b"".join(chosen))
        if first == 0 and vector in (2, 3, 4):
            # 60 ms a packet, 2880 frames of two 16-bit samples.
            reference = (vectors / f"testvector{vector:02d}.dec").read_bytes()[: count * 2880 * 4]
            print(f"{name}: {count} packets, output MD5 {hashlib.md5(reference).hexdigest()}")
        else:
            print(f"{name}: {count} packets")


if __name__ == "__main__":
    main()
