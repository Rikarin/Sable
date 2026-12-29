#!/usr/bin/env python3
"""The packets of a steady tone that Sable.Audio's tests of concealment decode.

    python3 -I tools/conformance/audio/opus_tone.py <libopus>

<libopus> is the shared library of the reference implementation (libopus.so.0,
opus.dll). It codes 200 ms of a sine of 440 Hz, a quarter of full scale, at
48 kHz in one channel, in CELT packets of 20 ms, and this writes them to
tests/lib/Sable.Audio/opus/tone.bit as the test vectors have theirs: a
big-endian length, the encoder's final range, the packet."""

import ctypes
import math
import pathlib
import struct
import sys

OUT = pathlib.Path(__file__).resolve().parents[3] / "tests/lib/Sable.Audio/opus/tone.bit"
RATE, FRAMES, COUNT = 48000, 960, 10
RESTRICTED_LOWDELAY = 2051  # CELT alone
SET_BITRATE, GET_FINAL_RANGE = 4002, 4031


def main():
    opus = ctypes.CDLL(sys.argv[1])
    opus.opus_encoder_create.restype = ctypes.c_void_p
    failed = ctypes.c_int()
    encoder = ctypes.c_void_p(opus.opus_encoder_create(RATE, 1, RESTRICTED_LOWDELAY, ctypes.byref(failed)))
    if failed.value != 0:
        sys.exit(f"opus_encoder_create: {failed.value}")

    opus.opus_encoder_ctl(encoder, SET_BITRATE, ctypes.c_int(64000))
    written = b""
    for packet in range(COUNT):
        tone = [0.25 * math.sin(2 * math.pi * 440 * (packet * FRAMES + i) / RATE) for i in range(FRAMES)]
        room = ctypes.create_string_buffer(1275)
        length = opus.opus_encode_float(encoder, (ctypes.c_float * FRAMES)(*tone), FRAMES, room, len(room))
        if length < 0:
            sys.exit(f"opus_encode_float: {length}")

        final = ctypes.c_uint32()
        opus.opus_encoder_ctl(encoder, GET_FINAL_RANGE, ctypes.byref(final))
        written += struct.pack(">II", length, final.value) + room.raw[:length]

    OUT.write_bytes(written)
    print(f"tone: {COUNT} packets, {len(written)} bytes")


if __name__ == "__main__":
    main()
