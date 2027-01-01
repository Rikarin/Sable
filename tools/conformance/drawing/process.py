#!/usr/bin/env python3
"""The golden images of Sable.Drawing's image processing: resizing, blurs,
sharpening and color adjustments.

    python3 -I tools/conformance/drawing/process.py [--check]

It makes a small RGBA test image (gradients, hard edges, an alpha ramp and
transparent pixels whose color must not show), writes it as
tests/lib/Sable.Drawing/golden/process-input.png, and writes beside it what
each operation of OPERATIONS makes of it, process-<name>.png, as the
reference below computes it. ProcessingTests.sb applies Sable's operation to
the input and compares. --check writes nothing and says which PNGs differ
from what it would write.

The reference is written apart from Sable's code, in double precision, from
the definitions: for each target pixel of a resize the source pixels within
the kernel's support (widened by the scale on a downscale) around
(i + 0.5) * scale, weighed by the kernel at their distance over the scale,
those outside the image dropped and the rest summed to 1 (as Pillow does);
for a blur the kernel at every offset, the edge pixel taken past the edges.
Each pixel is premultiplied in linear light (sRGB's exact transfer function)
or in its sRGB encoding, filtered across and then down, and written back
straight, rounded to 8 bits. Only the standard library is used."""

import argparse
import math
import pathlib
import struct
import sys
import zlib

ROOT = pathlib.Path(__file__).resolve().parents[3]
GOLDEN = ROOT / "tests" / "lib" / "Sable.Drawing" / "golden"
WIDTH, HEIGHT = 24, 16


def test_image():
    pixels = []
    for y in range(HEIGHT):
        for x in range(WIDTH):
            r = x * 255 // (WIDTH - 1)
            g = 255 - y * 255 // (HEIGHT - 1)
            b = 230 if (x // 4 + y // 4) % 2 == 0 else 20
            a = 255
            if x >= 16:
                a = (y * 17) % 256
            if 4 <= x < 8 and 10 <= y < 13:
                r, g, b, a = 255, 0, 255, 0
            pixels.append((r, g, b, a))
    return pixels


def decode(v):
    return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4


def encode(v):
    return v * 12.92 if v <= 0.0031308 else 1.055 * v ** (1 / 2.4) - 0.055


def to_work(pixels, linear):
    out = []
    for r, g, b, a in pixels:
        af = a / 255
        cs = [c / 255 for c in (r, g, b)]
        if linear:
            cs = [decode(c) for c in cs]
        out.append([c * af for c in cs] + [af])
    return out


def to_byte(v):
    return int(min(max(v, 0.0), 1.0) * 255 + 0.5)


def from_work(work, linear):
    out = []
    for p in work:
        a = min(max(p[3], 0.0), 1.0)
        if a > 0:
            cs = [min(max(c, 0.0) / a, 1.0) for c in p[:3]]
        else:
            cs = [0.0, 0.0, 0.0]
        if linear:
            cs = [encode(c) for c in cs]
        out.append(tuple(to_byte(c) for c in cs) + (to_byte(a),))
    return out


def sinc(x):
    return 1.0 if x == 0 else math.sin(math.pi * x) / (math.pi * x)


def kernel(name, x):
    x = abs(x)
    if name == "bilinear":
        return 1 - x if x < 1 else 0.0
    if name == "catmull-rom":
        if x < 1:
            return 1.5 * x ** 3 - 2.5 * x ** 2 + 1
        return -0.5 * x ** 3 + 2.5 * x ** 2 - 4 * x + 2 if x < 2 else 0.0
    if name == "mitchell":
        b = c = 1 / 3
        if x < 1:
            return ((12 - 9 * b - 6 * c) * x ** 3 + (-18 + 12 * b + 6 * c) * x ** 2 + (6 - 2 * b)) / 6
        if x < 2:
            return ((-b - 6 * c) * x ** 3 + (6 * b + 30 * c) * x ** 2 + (-12 * b - 48 * c) * x + (8 * b + 24 * c)) / 6
        return 0.0
    if name == "lanczos3":
        return sinc(x) * sinc(x / 3) if x < 3 else 0.0
    raise ValueError(name)


SUPPORT = {"bilinear": 1, "catmull-rom": 2, "mitchell": 2, "lanczos3": 3}


def resample_weights(n, m, name):
    """For each of the m targets, (source index, weight) pairs."""
    scale = n / m
    fs = max(scale, 1.0)
    support = SUPPORT[name] * fs
    rows = []
    for i in range(m):
        center = (i + 0.5) * scale
        pairs = []
        for j in range(n):
            # The pixels whose centers the support reaches, as Pillow counts.
            if math.floor(center - support + 0.5) <= j < math.floor(center + support + 0.5):
                pairs.append((j, kernel(name, (j - center + 0.5) / fs)))
        total = sum(w for _, w in pairs)
        rows.append([(j, w / total) for j, w in pairs])
    return rows


def nearest_index(i, n, m):
    return min(int(math.floor((i + 0.5) * n / m)), n - 1)


def convolve_weights(n, k):
    r = len(k) // 2
    return [[(min(max(i + t - r, 0), n - 1), k[t]) for t in range(len(k))] for i in range(n)]


def apply(work, w, h, across, down):
    """The rows weighed by `across`, then the columns by `down`."""
    m = len(across)
    mid = []
    for y in range(h):
        for i in range(m):
            acc = [0.0] * 4
            for j, wt in across[i]:
                p = work[y * w + j]
                for c in range(4):
                    acc[c] += wt * p[c]
            mid.append(acc)
    out = []
    for y in range(len(down)):
        for x in range(m):
            acc = [0.0] * 4
            for j, wt in down[y]:
                p = mid[j * m + x]
                for c in range(4):
                    acc[c] += wt * p[c]
            out.append(acc)
    return out


def resize(pixels, size, name, linear=True):
    tw, th = size
    if name == "nearest":
        return [pixels[nearest_index(y, HEIGHT, th) * WIDTH + nearest_index(x, WIDTH, tw)] for y in range(th) for x in range(tw)]
    work = to_work(pixels, linear)
    return from_work(apply(work, WIDTH, HEIGHT, resample_weights(WIDTH, tw, name), resample_weights(HEIGHT, th, name)), linear)


def gaussian(sigma):
    r = math.ceil(3 * sigma)
    k = [math.exp(-(t - r) ** 2 / (2 * sigma * sigma)) for t in range(2 * r + 1)]
    s = sum(k)
    return [v / s for v in k]


def blurred_work(pixels, k, linear):
    work = to_work(pixels, linear)
    return work, apply(work, WIDTH, HEIGHT, convolve_weights(WIDTH, k), convolve_weights(HEIGHT, k))


def blur(pixels, k, linear=True):
    return from_work(blurred_work(pixels, k, linear)[1], linear)


def sharpen(pixels, amount, sigma, linear=True):
    work, soft = blurred_work(pixels, gaussian(sigma), linear)
    return from_work([[p[c] + amount * (p[c] - q[c]) for c in range(4)] for p, q in zip(work, soft)], linear)


def adjusted(pixels, brightness, contrast, gamma):
    def change(v):
        c = min(max((v / 255 * brightness - 0.5) * contrast + 0.5, 0.0), 1.0)
        return to_byte(c ** (1 / gamma))
    return [(change(r), change(g), change(b), a) for r, g, b, a in pixels]


def grayscaled(pixels):
    out = []
    for r, g, b, a in pixels:
        # Sable's 8-bit luma: Rec. 709's weights in 8-bit fixed point.
        l = (r * 54 + g * 183 + b * 19 + 128) >> 8
        out.append((l, l, l, a))
    return out


OPERATIONS = {
    "resize-nearest-down": lambda p: (10, 7, resize(p, (10, 7), "nearest")),
    "resize-bilinear-down": lambda p: (10, 7, resize(p, (10, 7), "bilinear")),
    "resize-catmull-rom-down": lambda p: (10, 7, resize(p, (10, 7), "catmull-rom")),
    "resize-mitchell-down": lambda p: (10, 7, resize(p, (10, 7), "mitchell")),
    "resize-lanczos3-down": lambda p: (10, 7, resize(p, (10, 7), "lanczos3")),
    "resize-lanczos3-srgb-down": lambda p: (10, 7, resize(p, (10, 7), "lanczos3", linear=False)),
    "resize-bilinear-up": lambda p: (37, 29, resize(p, (37, 29), "bilinear")),
    "resize-lanczos3-up": lambda p: (37, 29, resize(p, (37, 29), "lanczos3")),
    "resize-catmull-rom-srgb-up": lambda p: (37, 29, resize(p, (37, 29), "catmull-rom", linear=False)),
    "resize-mitchell-mixed": lambda p: (40, 9, resize(p, (40, 9), "mitchell")),
    "box-blur-2": lambda p: (WIDTH, HEIGHT, blur(p, [1 / 5] * 5)),
    "gaussian-blur-1.5": lambda p: (WIDTH, HEIGHT, blur(p, gaussian(1.5))),
    "gaussian-blur-srgb-2.5": lambda p: (WIDTH, HEIGHT, blur(p, gaussian(2.5), linear=False)),
    "sharpen": lambda p: (WIDTH, HEIGHT, sharpen(p, 0.8, 1.2)),
    "adjusted": lambda p: (WIDTH, HEIGHT, adjusted(p, 1.2, 0.8, 1.4)),
    "grayscaled": lambda p: (WIDTH, HEIGHT, grayscaled(p)),
}


def png(width, height, pixels):
    """An RGBA 8-bit PNG of the straight pixels."""
    raw = bytearray()
    for y in range(height):
        raw.append(0)
        for x in range(width):
            raw.extend(pixels[y * width + x])

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    head = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", head) + chunk(b"IDAT", zlib.compress(bytes(raw), 9)) + chunk(b"IEND", b"")


def main(arguments):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--check", action="store_true", help="write nothing, and fail where an image differs")
    check = parser.parse_args(arguments).check
    source = test_image()
    outputs = {"input": (WIDTH, HEIGHT, source)}
    for name, op in OPERATIONS.items():
        outputs[name] = op(source)
    differ = 0
    for name, (w, h, pixels) in outputs.items():
        target = GOLDEN / f"process-{name}.png"
        data = png(w, h, pixels)
        if check:
            same = target.exists() and target.read_bytes() == data
            differ += not same
            print(f"{target.name}: {'same' if same else 'differs'}")
        else:
            target.write_bytes(data)
            print(f"wrote {target.relative_to(ROOT)}")
    return 1 if differ else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
