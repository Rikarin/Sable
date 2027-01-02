#!/usr/bin/env python3
"""The packets with forward error correction that Sable.Audio's tests recover
lost ones from.

    python3 -I tools/conformance/audio/opus_recovery.py <libopus>

<libopus> is the shared library of the reference implementation (libopus.so.0,
opus.dll). It codes a made-up voice as SILK at 16 kHz with in-band forward
error correction, for a loss of 30 %, and this writes the packets to
tests/lib/Sable.Audio/opus/recovery-<name>.bit as the test vectors have theirs:
a big-endian length, the encoder's final range, the packet. Then the library
decodes them with every third packet lost, each recovered from the packet
after it (decode_fec), at 48 kHz in the packets' channels: this prints the MD5
of that output as 16-bit little-endian samples, for the tests to hold."""

import ctypes
import hashlib
import math
import pathlib
import struct
import sys

OUT = pathlib.Path(__file__).resolve().parents[3] / "tests/lib/Sable.Audio/opus"
RATE = 48000
VOIP, SIGNAL_VOICE, BANDWIDTH_WIDEBAND = 2048, 3001, 1103
SET_BITRATE, SET_BANDWIDTH, SET_FEC, SET_LOSS, SET_SIGNAL, GET_FINAL_RANGE = 4002, 4008, 4012, 4014, 4024, 4031

# The name, the channels, the milliseconds a packet, how many and the bitrate.
STREAMS = [("mono", 1, 20, 30, 32000), ("stereo", 2, 40, 7, 80000)]


def voice(at, channel):
    """Harmonics of a pitch that wanders, louder and less loud but never still,
    so that each frame has a copy, one side later."""
    t = at / RATE - 0.003 * channel
    phase = 2 * math.pi * (140 * t + 3 * math.sin(2 * math.pi * 1.7 * t))
    loud = (0.9 + 0.1 * math.sin(2 * math.pi * 2.3 * t + 0.4)) * (1 - 0.3 * channel)
    return loud * sum(0.12 / k * math.sin(k * phase + k * k) for k in range(1, 18))


def code(opus, channels, milliseconds, count, bitrate):
    """The packets, each with the encoder's final range."""
    frames = RATE * milliseconds // 1000
    failed = ctypes.c_int()
    encoder = ctypes.c_void_p(opus.opus_encoder_create(RATE, channels, VOIP, ctypes.byref(failed)))
    if failed.value != 0:
        sys.exit(f"opus_encoder_create: {failed.value}")

    for option, value in [(SET_BITRATE, bitrate), (SET_BANDWIDTH, BANDWIDTH_WIDEBAND), (SET_SIGNAL, SIGNAL_VOICE), (SET_FEC, 1), (SET_LOSS, 30)]:
        opus.opus_encoder_ctl(encoder, option, ctypes.c_int(value))
    packets = []
    for packet in range(count):
        samples = [voice(packet * frames + i, c) for i in range(frames) for c in range(channels)]
        room = ctypes.create_string_buffer(4000)
        length = opus.opus_encode_float(encoder, (ctypes.c_float * len(samples))(*samples), frames, room, len(room))
        if length < 0:
            sys.exit(f"opus_encode_float: {length}")

        final = ctypes.c_uint32()
        opus.opus_encoder_ctl(encoder, GET_FINAL_RANGE, ctypes.byref(final))
        packets.append((room.raw[:length], final.value))
    return packets


def recover(opus, packets, channels, milliseconds):
    """The library's output, every third packet recovered."""
    frames = RATE * milliseconds // 1000
    failed = ctypes.c_int()
    decoder = ctypes.c_void_p(opus.opus_decoder_create(RATE, channels, ctypes.byref(failed)))
    output = b""
    for i in range(len(packets) - 1):
        lost = i % 3 == 2
        packet = packets[i + 1 if lost else i][0]
        room = (ctypes.c_int16 * (frames * channels))()
        got = opus.opus_decode(decoder, packet, len(packet), room, frames, 1 if lost else 0)
        if got != frames:
            sys.exit(f"opus_decode: {got}")

        output += bytes(room)
    return output


def main():
    opus = ctypes.CDLL(sys.argv[1])
    opus.opus_encoder_create.restype = ctypes.c_void_p
    opus.opus_decoder_create.restype = ctypes.c_void_p
    for name, channels, milliseconds, count, bitrate in STREAMS:
        packets = code(opus, channels, milliseconds, count, bitrate)
        copies = sum(opus.opus_packet_has_lbrr(packet, len(packet)) for packet, _ in packets)
        written = b"".join(struct.pack(">II", len(packet), final) + packet for packet, final in packets)
        (OUT / f"recovery-{name}.bit").write_bytes(written)
        output = recover(opus, packets, channels, milliseconds)
        print(f"{name}: {count} packets, {copies} with a copy, {len(written)} bytes, output MD5 {hashlib.md5(output).hexdigest()}")


if __name__ == "__main__":
    main()
