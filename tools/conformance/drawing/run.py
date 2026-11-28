#!/usr/bin/env python3
"""Sable.Drawing's PNG decoder against Willem van Schaik's PngSuite.

    python3 -I tools/conformance/drawing/run.py <data>

<data> is PngSuite unpacked (README.md says where it is from). Each image
whose name starts with "x" is corrupt and must be refused; every other one
must decode to the pixels that the small PNG reader below makes of it (with
Python's zlib), as 16-bit RGBA, and come back the same from the PNG, QOI and
BMP encoders. The reader is written from the specification, apart from
Sable's, so that the two are not wrong the same way; it does nothing with
gamma or colour profiles, as the decoder does not."""

import pathlib
import struct
import sys
import tempfile
import zlib

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build

ADAM7 = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
CHANNELS = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}


def paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    return a if pa <= pb and pa <= pc else (b if pb <= pc else c)


def reference(data):
    """The image's width, height and 16-bit RGBA pixels, big-endian."""
    at = 8
    chunks = {}
    idat = b""
    while at < len(data):
        length, kind = struct.unpack(">I4s", data[at:at + 8])
        body = data[at + 8:at + 8 + length]
        at += 12 + length
        if kind == b"IDAT":
            idat += body
        elif kind == b"IEND":
            break
        else:
            chunks.setdefault(kind, body)
    width, height, depth, colour, _, _, interlace = struct.unpack(">IIBBBBB", chunks[b"IHDR"])
    channels = CHANNELS[colour]
    bits = channels * depth
    stride = max(1, bits // 8)
    raw = zlib.decompress(idat)
    palette = chunks.get(b"PLTE", b"")
    trns = chunks.get(b"tRNS", b"")
    alphas = list(trns) if colour == 3 else []
    key = struct.unpack(">%dH" % (len(trns) // 2), trns) if colour in (0, 2) and trns else None
    top = (1 << depth) - 1
    out = [None] * (width * height)
    pos = 0
    for x0, y0, dx, dy in (ADAM7 if interlace else [(0, 0, 1, 1)]):
        w = (width - x0 + dx - 1) // dx
        h = (height - y0 + dy - 1) // dy
        if w == 0 or h == 0:
            continue
        size = (w * bits + 7) // 8
        above = bytearray(size)
        for j in range(h):
            kind = raw[pos]
            row = bytearray(raw[pos + 1:pos + 1 + size])
            pos += 1 + size
            for i in range(size):
                left = row[i - stride] if i >= stride else 0
                corner = above[i - stride] if i >= stride else 0
                row[i] = (row[i] + [0, left, above[i], (left + above[i]) // 2, paeth(left, above[i], corner)][kind]) & 255
            above = row

            def sample(n):
                if depth == 16:
                    return row[2 * n] << 8 | row[2 * n + 1]
                if depth == 8:
                    return row[n]
                bit = n * depth
                return row[bit // 8] >> (8 - depth - bit % 8) & top

            for i in range(w):
                s = [sample(i * channels + k) for k in range(channels)]
                if colour == 3:
                    r, g, b = palette[3 * s[0]:3 * s[0] + 3]
                    a = alphas[s[0]] if s[0] < len(alphas) else 255
                    pixel = [v * 257 for v in (r, g, b, a)]
                elif depth == 16:
                    if colour == 0:
                        pixel = [s[0]] * 3 + [0 if key == (s[0],) else 65535]
                    elif colour == 2:
                        pixel = s + [0 if key == tuple(s) else 65535]
                    elif colour == 4:
                        pixel = [s[0]] * 3 + [s[1]]
                    else:
                        pixel = s
                else:
                    if colour == 0:
                        pixel = [s[0] * 255 // top * 257] * 3 + [0 if key == (s[0],) else 65535]
                    elif colour == 2:
                        pixel = [v * 257 for v in s] + [0 if key == tuple(s) else 65535]
                    elif colour == 4:
                        pixel = [s[0] * 257] * 3 + [s[1] * 257]
                    else:
                        pixel = [v * 257 for v in s]
                out[(y0 + j * dy) * width + x0 + i * dx] = pixel
    return width, height, b"".join(struct.pack(">4H", *p) for p in out)


def main():
    data = pathlib.Path(sys.argv[1])
    images = sorted(data.glob("*.png"))
    if not images:
        sys.exit(f"no PNG in {data}")
    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    tally = Tally()
    with tempfile.TemporaryDirectory(prefix="sable-drawing-") as directory:
        scratch = pathlib.Path(directory)
        requests = [f"decode\t{path}\t{scratch / (path.stem + '.rgba')}" for path in images]
        for path, reply in zip(images, ask(program, requests)):
            if path.name.startswith("x"):
                tally.check("corrupt refused", reply.startswith("error"), f"{path.name}: {reply}")
                continue
            if reply.startswith("error") or reply.startswith("other"):
                tally.check("decoded", False, f"{path.name}: {reply}")
                continue
            width, height, pixels = reference(path.read_bytes())
            made = (scratch / (path.stem + ".rgba")).read_bytes()
            tally.check("decoded", reply == f"{width} {height}" and made == pixels, f"{path.name}: {reply}, {'the same' if made == pixels else 'other'} pixels")
    tally.finish()


main()
