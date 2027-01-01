#!/usr/bin/env python3
"""Makes the small WebPs of tests/lib/Sable.Drawing/images/ and what
libwebp decodes them to.

    python3 -I tools/conformance/drawing/webp-fixtures.py

It needs libwebp's cwebp, dwebp, img2webp and webpmux on PATH (they were
1.6.0 when the files were made). The image is drawn here, 37 by 23 so that no
block of the transforms is whole at the right and the bottom: a gradient,
noise, hard edges and alpha. Each WebP is written as cwebp makes it with the
options below, and its pixels as `dwebp -pam` decodes them, beside it as
.pam: that is what WebPTests compares with.

webp-animated.webp is img2webp's of four frames, which it writes as
rectangles of the canvas, blended or not and disposed of or not as it
finds best; webp-animated.pam is its frames as they are shown, one under
another, each put together here from `webpmux -info` and dwebp's decoding
of `webpmux -get frame`, as WebPAnimDecoder does; webp-animated-lossy.webp
is the same frames, lossy. webp-meta.webp is webp-lossless.webp with an ICC
profile and an EXIF of orientation 6 set by webpmux.

The lossy ones (VP8) are of qualities high and low, of sharp_yuv, of the
simple loop filter and a sharpness, opaque (a simple file, no ALPH) and with
alpha, compressed as VP8L (filtered as cwebp finds best), raw, and
quantized to levels (-alpha_q).

    python3 -I tools/conformance/drawing/webp-fixtures.py --bench

writes instead the lossy WebP that benchmarks/library/webp-decode-lossy
decodes, of BENCH_WIDTH by BENCH_HEIGHT, as base64 between the markers of
its program and its .NET port."""

import argparse
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[3]
IMAGES = ROOT / "tests/lib/Sable.Drawing/images"
WIDTH, HEIGHT = 37, 23

VARIANTS = {
    "lossless": ["-lossless", "-exact", "-z", "6"],
    "lossless-z9": ["-lossless", "-exact", "-z", "9"],
    "lossless-fast": ["-lossless", "-exact", "-z", "0"],
    "opaque": ["-lossless", "-z", "9"],
    "palette16": ["-lossless", "-z", "9"],
    "palette4": ["-lossless", "-z", "9"],
    "palette2": ["-lossless", "-z", "9"],
    "lossy": ["-q", "75"],
    "lossy-q20": ["-q", "20", "-segments", "4"],
    "lossy-sharp": ["-q", "90", "-sharp_yuv"],
    "lossy-simple": ["-q", "60", "-nostrong", "-sharpness", "5", "-f", "70"],
    "lossy-opaque": ["-q", "75"],
    "lossy-raw-alpha": ["-q", "75", "-alpha_method", "0", "-alpha_filter", "none"],
    "lossy-levels": ["-q", "75", "-alpha_q", "40", "-alpha_filter", "best"],
}


def picture(kind):
    """RGBA rows of the picture of the kind."""
    state = 7
    pixels = []
    for y in range(HEIGHT):
        for x in range(WIDTH):
            state = (state * 1103515245 + 12345) & 0xFFFFFFFF
            noise = state >> 24
            if kind.startswith("palette"):
                n = int(kind[len("palette"):])
                i = (x // 3 + y // 2 + (noise & 1)) % n
                pixels.append(((i * 73) & 0xFF, (i * 151) & 0xFF, (i * 29 + 40) & 0xFF, 255))
                continue
            r = x * 7 & 0xFF
            g = y * 11 & 0xFF
            b = noise if x > 20 else (255 if (x + y) % 5 == 0 else 30)
            a = 255 if kind.endswith("opaque") else (0 if x < 3 else (128 if y > 15 else 255 - x * 3))
            if not kind.endswith("opaque") and a == 0:
                r, g, b = noise, 0, 9
            pixels.append((r, g, b, a))
    return pixels


def frame(k):
    """The animation's frame k: a box moving over a ground, and more of it
    transparent each frame."""
    pixels = []
    for y in range(HEIGHT):
        for x in range(WIDTH):
            inside = 4 * k <= x < 4 * k + 9 and 3 <= y < 12
            if inside:
                pixels.append((250, 40 * k, 20, 255 if k % 2 == 0 else 160))
            elif x >= WIDTH - 6 * k:
                pixels.append((0, 0, 0, 0))
            else:
                pixels.append((x * 6, y * 10, 120, 255))
    return pixels


def write_pam(path, pixels, width=WIDTH, height=HEIGHT):
    header = f"P7\nWIDTH {width}\nHEIGHT {height}\nDEPTH 4\nMAXVAL 255\nTUPLTYPE RGB_ALPHA\nENDHDR\n".encode()
    path.write_bytes(header + bytes(c for p in pixels for c in p))


def read_pam(path):
    data = path.read_bytes()
    end = data.index(b"ENDHDR\n") + 7
    head = data[:end].decode()
    width = int(re.search(r"WIDTH (\d+)", head).group(1))
    height = int(re.search(r"HEIGHT (\d+)", head).group(1))
    depth = int(re.search(r"DEPTH (\d+)", head).group(1))
    body = data[end:]
    pixels = []
    for i in range(width * height):
        p = body[i * depth:(i + 1) * depth]
        pixels.append(tuple(p) if depth == 4 else (p[0], p[1], p[2], 255))
    return width, height, pixels


def blend(src, dst):
    """WebPAnimDecoder's BlendPixelNonPremult."""
    sa = src[3]
    if sa == 0:
        return dst
    da = dst[3]
    factor = (da * (256 - sa)) >> 8
    alpha = sa + factor
    scale = (1 << 24) // alpha
    return tuple(((src[c] * sa + dst[c] * factor) * scale >> 24) & 0xFF for c in range(3)) + (alpha,)


def composite(animated, directory):
    """The frames of the animation as they are shown, one under another, as
    WebPAnimDecoder puts them together: a key frame on a cleared canvas, and
    another blended only where it is not opaque and the frame before did
    not clear."""
    info = subprocess.run(["webpmux", "-info", str(animated)], check=True, capture_output=True, text=True, encoding="utf-8").stdout
    rows = [line.split() for line in info.splitlines() if re.match(r"\s*\d+:", line)]
    canvas = [(0, 0, 0, 0)] * (WIDTH * HEIGHT)
    shown = []
    previous = None
    previous_key = False
    for row in rows:
        n = int(row[0].rstrip(":"))
        width, height = int(row[1]), int(row[2])
        alpha = row[3] == "yes"
        x0, y0 = int(row[4]), int(row[5])
        dispose, blending = row[7] == "background", row[8] == "yes"
        full = (width, height) == (WIDTH, HEIGHT)
        key = previous is None or ((not alpha or not blending) and full) or (
            previous[4] and ((previous[2], previous[3]) == (WIDTH, HEIGHT) or previous_key))
        if key:
            canvas = [(0, 0, 0, 0)] * (WIDTH * HEIGHT)
        single = directory / f"frame{n}.webp"
        subprocess.run(["webpmux", "-get", "frame", str(n), str(animated), "-o", str(single)], check=True, capture_output=True)
        subprocess.run(["dwebp", "-quiet", str(single), "-pam", "-o", str(single.with_suffix(".pam"))], check=True)
        w, h, pixels = read_pam(single.with_suffix(".pam"))
        assert (w, h) == (width, height)
        for y in range(h):
            for x in range(w):
                at = (y0 + y) * WIDTH + x0 + x
                p = pixels[y * w + x]
                if blending and not key and p[3] != 255:
                    px, py, pw, ph, pd = previous
                    cleared = pd and px <= x0 + x < px + pw and py <= y0 + y < py + ph
                    canvas[at] = p if cleared else blend(p, canvas[at])
                else:
                    canvas[at] = p
        shown.extend(canvas)
        if dispose:
            canvas = list(canvas)
            for y in range(h):
                for x in range(w):
                    canvas[(y0 + y) * WIDTH + x0 + x] = (0, 0, 0, 0)
        previous = (x0, y0, width, height, dispose)
        previous_key = key
    return shown, len(rows)


BENCH_WIDTH, BENCH_HEIGHT = 512, 384
BENCH = ROOT / "benchmarks/library/webp-decode-lossy"


def bench_picture():
    """Gradients, rings, hard edges and a little noise: what a photograph's
    blocks are like, of every mode."""
    state = 5
    pixels = []
    for y in range(BENCH_HEIGHT):
        for x in range(BENCH_WIDTH):
            state = (state * 1103515245 + 12345) & 0xFFFFFFFF
            noise = (state >> 30) - 2
            ring = int(((x - 300) ** 2 + (y - 170) ** 2) ** 0.5) // 16 % 2
            r = (x * 255 // BENCH_WIDTH + noise) & 0xFF
            g = (y * 255 // BENCH_HEIGHT + 40 * ring) & 0xFF
            b = 200 if (x // 64 + y // 48) % 2 == 0 else 60
            pixels.append((r, g, (b + noise) & 0xFF, 255))
    return pixels


def bench():
    import base64
    with tempfile.TemporaryDirectory() as scratch:
        source = pathlib.Path(scratch) / "bench.pam"
        write_pam(source, bench_picture(), BENCH_WIDTH, BENCH_HEIGHT)
        target = pathlib.Path(scratch) / "bench.webp"
        subprocess.run(["cwebp", "-quiet", "-q", "80", str(source), "-o", str(target)], check=True)
        text = base64.b64encode(target.read_bytes()).decode()
    lines = [text[i:i + 96] for i in range(0, len(text), 96)]
    for name, quote in [("webp-decode-lossy.sb", '"'), ("webp-decode-lossy.cs", '"')]:
        path = BENCH / name
        code = path.read_text(encoding="utf-8")
        start = code.index("// sample start\n") + len("// sample start\n")
        end = code.index("    // sample end")
        body = "".join(f"    {quote}{line}{quote},\n" for line in lines)
        path.write_text(code[:start] + body + code[end:], encoding="utf-8", newline="\n")
    print(f"wrote {len(lines)} lines of base64 to {BENCH}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--bench", action="store_true", help="write the benchmark's WebP alone")
    if parser.parse_args().bench:
        bench()
        return
    for tool in ["cwebp", "dwebp", "img2webp", "webpmux"]:
        if shutil.which(tool) is None:
            sys.exit(f"{tool} is not on PATH")
    with tempfile.TemporaryDirectory() as scratch:
        scratch = pathlib.Path(scratch)
        for name, options in VARIANTS.items():
            source = scratch / f"{name}.pam"
            write_pam(source, picture(name))
            target = IMAGES / f"webp-{name}.webp"
            subprocess.run(["cwebp", "-quiet", *options, str(source), "-o", str(target)], check=True)
            subprocess.run(["dwebp", "-quiet", str(target), "-pam", "-o", str(target.with_suffix(".pam"))], check=True)
        icc = scratch / "profile.icc"
        icc.write_bytes(bytes(range(256)) * 2)
        # TIFF, little-endian, of one IFD of one entry: orientation 6.
        exif = scratch / "orientation.exif"
        exif.write_bytes(b"II*\x00\x08\x00\x00\x00\x01\x00\x12\x01\x03\x00\x01\x00\x00\x00\x06\x00\x00\x00\x00\x00\x00\x00")
        with_icc = scratch / "icc.webp"
        subprocess.run(["webpmux", "-set", "icc", str(icc), str(IMAGES / "webp-lossless.webp"), "-o", str(with_icc)], check=True, capture_output=True)
        subprocess.run(["webpmux", "-set", "exif", str(exif), str(with_icc), "-o", str(IMAGES / "webp-meta.webp")], check=True, capture_output=True)
        for name, kind in [("webp-animated", ["-lossless", "-exact"]), ("webp-animated-lossy", ["-lossy", "-q", "70"])]:
            arguments = ["img2webp", "-loop", "3", *kind]
            for k in range(4):
                path = scratch / f"f{k}.pam"
                write_pam(path, frame(k))
                arguments += ["-d", str(70 + 10 * k), str(path)]
            animated = IMAGES / f"{name}.webp"
            subprocess.run(arguments + ["-o", str(animated)], check=True, capture_output=True)
            shown, count = composite(animated, scratch)
            write_pam(IMAGES / f"{name}.pam", shown, WIDTH, HEIGHT * count)
    print(f"wrote {len(VARIANTS) + 3} WebPs to {IMAGES}")


if __name__ == "__main__":
    main()
