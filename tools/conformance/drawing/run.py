#!/usr/bin/env python3
"""Sable.Drawing's PNG decoder against Willem van Schaik's PngSuite, its
APNG decoder and encoder against Philip Taylor's APNG tests, and its JPEG
decoder against libjpeg-turbo's test images.

    python3 -I tools/conformance/drawing/run.py [<data> [<apng>]] [--jpeg <testimages>]

<data> is PngSuite unpacked (README.md says where it is from). Each image
whose name starts with "x" is corrupt and must be refused; every other one
must decode to the pixels that the small PNG reader below makes of it (with
Python's zlib), as 16-bit RGBA, and come back the same from the PNG, QOI and
BMP encoders. The reader is written from the specification, apart from
Sable's, so that the two are not wrong the same way; it does nothing with
gamma or colour profiles, as the decoder does not.

<apng> holds the APNG tests' images, 000.png to 060.png. Each valid one's
frames must be what the reader, putting them together as APNG says, makes
of them, within 1.5/255, come back the same from the APNG encoder, and its
last frame be what the tests' page says it shows; each invalid one's frames
must be refused, and its default image still read.

<testimages> is libjpeg-turbo's testimages/ (README.md says which files).
testorig.jpg and testimgint.jpg must decode to exactly what libjpeg-turbo
3.2.1's `djpeg -dct int` makes of them, which jpeg/<name>.residual.xz holds
as its difference from testorig.ppm, byte by byte, modulo 256;
testimgari.jpg (arithmetic-coded) and monkey12.jpg (12-bit) must be refused
as unsupported. Where cjpeg and djpeg are on PATH, testorig.ppm is also
encoded by cjpeg in each way VARIANTS says, baseline and progressive (of
cjpeg's own scans, of test.scan's, and of the successive approximations of
BITS below), and each decoded to exactly what djpeg makes of it; and
testorig.ppm, and a PGM of its luma, are encoded by Jpeg.encode in each way
ENCODINGS says, each of which must be byte for byte what `cjpeg -dct int
-baseline` writes with the same options."""

import lzma
import pathlib
import shutil
import struct
import subprocess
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


def chunks_of(data):
    """The chunks, each its kind and its data, in order."""
    at = 8
    found = []
    while at < len(data):
        length, kind = struct.unpack(">I4s", data[at:at + 8])
        found.append((kind, data[at + 8:at + 8 + length]))
        at += 12 + length
        if kind == b"IEND":
            break
    return found


def reference(data):
    """The image's width, height and 16-bit RGBA pixels, big-endian."""
    chunks = {}
    idat = b""
    for kind, body in chunks_of(data):
        if kind == b"IDAT":
            idat += body
        else:
            chunks.setdefault(kind, body)
    width, height, _, _, _, _, _ = struct.unpack(">IIBBBBB", chunks[b"IHDR"])
    return width, height, b"".join(struct.pack(">4H", *p) for p in raster(chunks, width, height, idat))


def raster(chunks, width, height, idat):
    """The pixels, 16-bit RGBA, of an image of the size, the IHDR's depth and
    colour type and the palette and key of the chunks, whose data is idat."""
    _, _, depth, colour, _, _, interlace = struct.unpack(">IIBBBBB", chunks[b"IHDR"])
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
    return out


def over(s, d):
    """Straight-alpha source over destination, in [0, 1]."""
    sa, da = s[3], d[3]
    a = sa + da * (1 - sa)
    if a == 0:
        return [0.0, 0.0, 0.0, 0.0]
    return [(s[k] * sa + d[k] * da * (1 - sa)) / a for k in range(3)] + [a]


def animation_reference(data):
    """An APNG's frames, each the canvas as it is shown, in [0, 1], and
    their delays in seconds, its frames put
    together as APNG says, from its chunks alone (frames without acTL are
    not an animation): no rule of it is checked, as the suite's images
    that keep to them are the only ones asked of."""
    chunks = {}
    frames = []
    default = b""
    # Whether the default image is the first frame: an fcTL before IDAT.
    first = False
    for kind, body in chunks_of(data):
        if kind == b"fcTL":
            first = first or not default and not frames
            frames.append([struct.unpack(">IIIIIHHBB", body), b""])
        elif kind == b"fdAT":
            frames[-1][1] += body[4:]
        elif kind == b"IDAT":
            default += body
        else:
            chunks.setdefault(kind, body)
    if first:
        frames[0][1] = default
    width, height = struct.unpack(">II", chunks[b"IHDR"][:8])
    if b"acTL" not in chunks:
        frames = [[(0, width, height, 0, 0, 0, 0, 0, 0), default]]
    canvas = [[0.0] * 4 for _ in range(width * height)]
    shown = []
    for index, ((_, w, h, x0, y0, _, _, dispose, blend), idat) in enumerate(frames):
        pixels = raster(chunks, w, h, idat)
        before = [p[:] for p in canvas]
        for y in range(h):
            for x in range(w):
                s = [v / 65535 for v in pixels[y * w + x]]
                at = (y0 + y) * width + x0 + x
                canvas[at] = over(s, canvas[at]) if blend == 1 else s
        shown.append([p[:] for p in canvas])
        if dispose == 1 or (dispose == 2 and index == 0):
            for y in range(h):
                for x in range(w):
                    canvas[(y0 + y) * width + x0 + x] = [0.0] * 4
        elif dispose == 2:
            canvas = before
    delays = [n / (d or 100) for (_, _, _, _, _, n, d, _, _), _ in frames] if b"acTL" in chunks else [0.0]
    return width, height, shown, delays


# The APNG test images (https://philip.html5.org/tests/apng/tests.html) that
# keep to the rules, and what their last frame shows where it is one colour,
# 8-bit RGBA; none for those whose pixels the reference alone says. Each
# other one breaks a rule: its frames must be refused, and its default image
# read, which is green, but where it has none, or none of its size.
GREEN = (0, 255, 0, 255)
CLEAR = (0, 0, 0, 0)
APNG_VALID = {
    0: GREEN, 1: GREEN, 2: GREEN, 3: GREEN, 4: GREEN, 5: GREEN, 6: GREEN, 7: GREEN, 8: CLEAR, 9: GREEN,
    10: GREEN, 11: GREEN, 12: CLEAR, 13: GREEN, 14: CLEAR, 15: None, 16: GREEN, 17: GREEN, 18: CLEAR, 19: None,
    20: GREEN, 21: GREEN, 22: None, 23: None, 24: GREEN, 25: None, 26: None, 27: None, 28: None, 29: None,
    30: None, 31: None, 32: None, 33: None, 34: None, 35: None, 36: GREEN, 37: GREEN, 38: None,
}
# Frames that are read as a still image: an fcTL and fdAT without acTL.
APNG_STILL = {39}
# Invalid with no default image to show, or one of another size.
APNG_NO_DEFAULT = {45, 58}


def narrow(v):
    return (v * 255 + 32895) >> 16


def apng(program, data, tally, scratch):
    """The APNG test images against the reference above."""
    images = sorted(data.glob("[0-9][0-9][0-9].png"))
    if not images:
        sys.exit(f"no APNG test image in {data}")
    requests = []
    for path in images:
        requests.append(f"animation\t{path}\t{scratch / (path.stem + '.frames')}")
        requests.append(f"decode\t{path}\t{scratch / (path.stem + '.rgba')}")
    replies = ask(program, requests)
    for k, path in enumerate(images):
        number = int(path.stem)
        frames, default = replies[2 * k], replies[2 * k + 1]
        if number not in APNG_VALID and number not in APNG_STILL:
            tally.check("APNG broken refused", frames.startswith("error"), f"{path.name}: {frames}")
            if number in APNG_NO_DEFAULT:
                tally.check("APNG broken, default image", default.startswith("error"), f"{path.name}: {default}")
            else:
                pixels = (scratch / (path.stem + ".rgba")).read_bytes() if not default.startswith("error") else b""
                green = struct.pack(">4H", 0, 65535, 0, 65535)
                tally.check("APNG broken, default image", len(pixels) > 0 and pixels == green * (len(pixels) // 8), f"{path.name}: {default}")
            continue
        if frames.startswith("error") or frames.startswith("other"):
            tally.check("APNG frames", False, f"{path.name}: {frames}")
            continue
        count, width, height = (int(v) for v in frames.split()[:3])
        made = (scratch / (path.stem + ".frames")).read_bytes()
        if number in APNG_STILL:
            tally.check("APNG frames", count == 1 and made == struct.pack(">4H", 0, 65535, 0, 65535) * (width * height), f"{path.name}: {frames}")
            continue
        rw, rh, shown, delays = animation_reference(path.read_bytes())
        values = struct.unpack(">%dH" % (len(made) // 2), made)
        worst = 0.0
        if count != len(shown) or (width, height) != (rw, rh):
            tally.check("APNG frames", False, f"{path.name}: {frames}, where the reference has {len(shown)} of {rw} by {rh}")
            continue
        for f, canvas in enumerate(shown):
            for i, want in enumerate(canvas):
                got = [v / 65535 for v in values[(f * width * height + i) * 4:(f * width * height + i) * 4 + 4]]
                # Compared premultiplied: a colour of no alpha is no colour.
                worst = max([worst, abs(got[3] - want[3])] + [abs(got[c] * got[3] - want[c] * want[3]) for c in range(3)])
        tally.check("APNG frames", worst <= 1.5 / 255, f"{path.name}: {worst * 255:.2f} of 255 from the reference")
        read = [float(v) for v in frames.split()[4:]]
        tally.check("APNG delays", len(read) == len(delays) and all(abs(a - b) < 1e-9 for a, b in zip(read, delays)), f"{path.name}: {read} where the fcTLs say {delays}")
        expected = APNG_VALID[number]
        if expected is None:
            continue
        last = values[(count - 1) * width * height * 4:]
        solid = all(tuple(narrow(last[i * 4 + c]) for c in range(4)) == expected or (expected == CLEAR and narrow(last[i * 4 + 3]) == 0) for i in range(width * height))
        tally.check("APNG last frame as the suite says", solid, f"{path.name}: not all {expected}")


# cjpeg's options for each variant of testorig.ppm the JPEG part makes.
VARIANTS = {
    "444": ["-sample", "1x1"], "422": ["-sample", "2x1"], "440": ["-sample", "1x2"], "420": ["-sample", "2x2"],
    "411": ["-sample", "4x1"], "410": ["-sample", "4x2"], "grey": ["-grayscale"], "rgb": ["-rgb"],
    "restart": ["-restart", "1"], "restart-blocks": ["-restart", "3B", "-sample", "2x1"],
    "optimized": ["-optimize", "-quality", "95"], "q100": ["-quality", "100", "-sample", "1x1"], "q5": ["-quality", "5"],
    "scans": ["-scans", "SCANS", "-sample", "1x1"], "scans-420": ["-scans", "SCANS"],
    "progressive": ["-progressive"], "progressive-444": ["-progressive", "-sample", "1x1"],
    "progressive-422": ["-progressive", "-sample", "2x1"], "progressive-410": ["-progressive", "-sample", "4x2"],
    "progressive-grey": ["-progressive", "-grayscale"], "progressive-rgb": ["-progressive", "-rgb"],
    "progressive-restart": ["-progressive", "-restart", "1"],
    "progressive-restart-blocks": ["-progressive", "-restart", "5B", "-sample", "2x1"],
    "progressive-q100": ["-progressive", "-quality", "100"], "progressive-q5": ["-progressive", "-quality", "5"],
    "progressive-test-scan": ["-scans", "TESTSCAN"], "progressive-test-scan-444": ["-scans", "TESTSCAN", "-sample", "1x1"],
    "progressive-bits": ["-scans", "BITS"], "progressive-bits-restart": ["-scans", "BITS", "-restart", "2"],
    "progressive-bits-grey": ["-scans", "BITS-GREY", "-grayscale"],
}

# Scan scripts of every kind of scan: DC first and refined twice, AC of
# bands first and refined down to their last bit, a component at a time.
BITS = """0 1 2: 0 0 0 2;
0: 1 5 0 3;
1: 1 63 0 1;
2: 1 63 0 1;
0: 6 63 0 2;
0 1 2: 0 0 2 1;
0: 1 5 3 2;
0: 1 5 2 1;
0: 6 63 2 1;
0 1 2: 0 0 1 0;
1: 1 63 1 0;
0: 1 63 1 0;
2: 1 63 1 0;
"""
BITS_GREY = """0: 0 0 0 1;
0: 1 2 0 4;
0: 3 63 0 2;
0: 1 2 4 3;
0: 1 2 3 2;
0: 1 2 2 1;
0: 3 63 2 1;
0: 0 0 1 0;
0: 1 63 1 0;
"""


# What Jpeg.encode is asked of testorig.ppm, and of a PGM of its luma: each
# quality, 4:4:4 and 4:2:0 (the PGM grey), T.81's Huffman tables or ones
# made for the image, and no restart markers or one each 7 MCUs.
ENCODINGS = [(q, sampling, optimized, restart) for q in (1, 5, 25, 50, 75, 90, 95, 100)
             for sampling in ("444", "420") for optimized in (0, 1) for restart in (0, 7)]


def luma(width, height, pixels):
    """A PGM of the RGB pixels' Y, as libjpeg's rgb_gray_convert makes it."""
    grey = bytes((19595 * pixels[i] + 38470 * pixels[i + 1] + 7471 * pixels[i + 2] + 32768) >> 16 for i in range(0, width * height * 3, 3))
    return b"P5\n%d %d\n255\n" % (width, height) + grey


def encodings(program, data, tally, scratch):
    """Jpeg.encode of testorig.ppm and its luma against cjpeg."""
    width, height, pixels = netpbm((data / "testorig.ppm").read_bytes())
    grey = scratch / "testorig-grey.pgm"
    grey.write_bytes(luma(width, height, pixels))
    cases = []
    for source in (data / "testorig.ppm", grey):
        for q, sampling, optimized, restart in ENCODINGS:
            if source == grey and sampling == "444":
                continue
            options = ["-quality", str(q)] + (["-grayscale"] if source == grey else ["-sample", "1x1" if sampling == "444" else "2x2"])
            options += (["-optimize"] if optimized else []) + (["-restart", f"{restart}B"] if restart else [])
            name = f"encoded-{source.stem}-q{q}-{sampling}-{optimized}-{restart}"
            cases.append((source, name, options, f"encode\t{source}\t{scratch / (name + '.jpg')}\t{q}\t{sampling}\t{optimized}\t{restart}"))
    replies = ask(program, [request for _, _, _, request in cases])
    for (source, name, options, _), reply in zip(cases, replies):
        if reply != f"{width} {height}":
            tally.check("JPEG encoded as cjpeg", False, f"{name}: {reply}")
            continue
        expected = subprocess.run(["cjpeg", "-dct", "int", "-baseline", *options, str(source)], check=True, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL).stdout
        made = (scratch / (name + ".jpg")).read_bytes()
        first = next((i for i, (a, b) in enumerate(zip(made, expected)) if a != b), min(len(made), len(expected)))
        tally.check("JPEG encoded as cjpeg", made == expected, f"{name}: {len(made)} bytes where cjpeg writes {len(expected)}, the first apart at {first}")


def netpbm(data):
    """A PPM's or a PGM's width, height and pixels as 8-bit RGB."""
    magic, width, height, _, pixels = data.split(maxsplit=4)
    width, height = int(width), int(height)
    if magic == b"P5":
        pixels = bytes(v for g in pixels[:width * height] for v in (g, g, g))
    return width, height, pixels[:width * height * 3]


def narrowed(made):
    """16-bit RGBA, big-endian, as 8-bit RGB."""
    values = struct.unpack(">%dH" % (len(made) // 2), made)
    return bytes(narrow(values[i]) for i in range(len(values)) if i % 4 != 3)


def jpeg(program, data, tally, scratch):
    """libjpeg-turbo's test images, and cjpeg's variants of testorig.ppm."""
    here = pathlib.Path(__file__).with_name("jpeg")
    original = netpbm((data / "testorig.ppm").read_bytes())
    expected = {}
    for name in ("testorig", "testimgint"):
        residual = lzma.decompress((here / f"{name}.residual.xz").read_bytes())
        expected[data / f"{name}.jpg"] = (original[0], original[1], bytes((a + b) & 255 for a, b in zip(original[2], residual)))
    refused = {data / "testimgari.jpg": "arithmetic-coded", data / "monkey12.jpg": "12-bit"}
    if shutil.which("cjpeg") and shutil.which("djpeg"):
        (scratch / "scans.txt").write_text("0;\n1;\n2;\n")
        (scratch / "bits.txt").write_text(BITS)
        (scratch / "bits-grey.txt").write_text(BITS_GREY)
        scripts = {"SCANS": scratch / "scans.txt", "TESTSCAN": data / "test.scan", "BITS": scratch / "bits.txt", "BITS-GREY": scratch / "bits-grey.txt"}
        for name, options in VARIANTS.items():
            path = scratch / f"variant-{name}.jpg"
            options = [str(scripts.get(o, o)) for o in options]
            subprocess.run(["cjpeg", *options, "-outfile", str(path), str(data / "testorig.ppm")], check=True, stderr=subprocess.DEVNULL)
            decoded = subprocess.run(["djpeg", "-dct", "int", "-ppm", str(path)], check=True, stdout=subprocess.PIPE).stdout
            expected[path] = netpbm(decoded)
        encodings(program, data, tally, scratch)
    else:
        tally.skip("JPEG variants", "no cjpeg and djpeg on PATH")
        tally.skip("JPEG encoded as cjpeg", "no cjpeg and djpeg on PATH")
    paths = list(expected) + list(refused)
    replies = ask(program, [f"decode\t{path}\t{scratch / (path.stem + '.rgba')}" for path in paths])
    for path, reply in zip(paths, replies):
        part = "JPEG variants" if path.name.startswith("variant-") else "JPEG test images"
        if path in refused:
            tally.check(part, reply.startswith("error ImageError.Unsupported") and refused[path] in reply, f"{path.name}: {reply}")
            continue
        width, height, pixels = expected[path]
        if reply != f"{width} {height}":
            tally.check(part, False, f"{path.name}: {reply}")
            continue
        made = narrowed((scratch / (path.stem + ".rgba")).read_bytes())
        worst = max(abs(a - b) for a, b in zip(made, pixels))
        tally.check(part, len(made) == len(pixels) and worst == 0, f"{path.name}: {worst} from djpeg")


def main():
    arguments = sys.argv[1:]
    jpeg_data = None
    if "--jpeg" in arguments:
        at = arguments.index("--jpeg")
        jpeg_data = pathlib.Path(arguments[at + 1])
        del arguments[at:at + 2]
    sys.argv[1:] = arguments
    # Of the JPEG images alone, the PNG suites may be left out.
    data = pathlib.Path(sys.argv[1]) if len(sys.argv) > 1 else None
    images = sorted(data.glob("*.png")) if data is not None else []
    if not images and (data is not None or jpeg_data is None):
        sys.exit(f"no PNG in {data}")
    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    tally = Tally()
    with tempfile.TemporaryDirectory(prefix="sable-drawing-") as directory:
        scratch = pathlib.Path(directory)
        if len(sys.argv) > 2:
            apng(program, pathlib.Path(sys.argv[2]), tally, scratch)
        if jpeg_data is not None:
            jpeg(program, jpeg_data, tally, scratch)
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
