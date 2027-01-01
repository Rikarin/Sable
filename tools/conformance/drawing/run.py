#!/usr/bin/env python3
"""Sable.Drawing's PNG decoder against Willem van Schaik's PngSuite, its
APNG decoder and encoder against Philip Taylor's APNG tests, its GIF
decoder and encoder against Robert Ancell's GIF test suite, its JPEG
decoder and encoder against libjpeg-turbo's test images, and its WebP
decoder and encoder against libwebp's test data.

    python3 -I tools/conformance/drawing/run.py [<data> [<apng>]] [--gif <gif>] [--jpeg <testimages>] [--webp <webp>] [--tiff <tiff>]

<gif> is the GIF suite's test-suite directory: each test's frames, delays
and loop count must be what the small GIF reader below makes of them, and
the suite's frames what its .conf names.

<data> is PngSuite unpacked (README.md says where it is from). Each image
whose name starts with "x" is corrupt and must be refused; every other one
must decode to the pixels that the small PNG reader below makes of it (with
Python's zlib), as 16-bit RGBA, and come back the same from the PNG, QOI and
BMP encoders. The reader is written from the specification, apart from
Sable's, so that the two are not wrong the same way; it does nothing with
gamma or color profiles, as the decoder does not. Each good one's ImageInfo
must give its color type, interlacing and color chunks (gAMA, cHRM, sRGB,
iCCP's name and its profile decompressed), each the first well formed
before PLTE and IDAT, and Png.imageData its IDAT chunks' data joined.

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
-baseline` writes with the same options. Each JPEG there, and each of
tests/lib/Sable.Drawing/images/, must have the ImageInfo its markers give:
its components, color (as libjpeg guesses it), Adobe transform, process,
coding and precision. testorig.ppm is also written by WebP.encode at
QuestPDF's qualities (100, 90, 75, 50, 25, 10), each smaller than the one
before; where dwebp or cwebp is on PATH, or else Pillow has libwebp, each
must decode by libwebp to exactly what WebP.decode makes of it, and be of a
PSNR at most 1 dB under, and a size at most a quarter over, libwebp's own
encoding at the quality.

<webp> is libwebp's test data (README.md says where it is from). Where
libwebp's dwebp is on PATH, or else Pillow has libwebp, each WebP, lossless
(VP8L) or lossy (VP8, with ALPH or without), simple or extended, must decode
to exactly what libwebp makes of it (fancy upsampling, as its default), and
come back the same from the WebP encoder; each that libwebp refuses must be
refused. Where a lossy one is not the same, the largest difference of a
channel is said. Without either they are skipped.

<tiff> is libtiff's test/images (README.md says where it is from). Each
TIFF, and where tiffcp is on PATH each copy tiffcp makes of those it reads
(uncompressed, PackBits, LZW and Deflate, with the predictor and without;
in strips and in tiles; chunky and planar; little- and big-endian), must
decode, page by page, to what the small TIFF reader below makes of it, and
come back the same from the TIFF encoder; what the reader refuses as
unsupported must be refused as unsupported, and what it finds broken
refused. Where tiff2rgba is on PATH, each of one page without extra
samples must also be within 1/255 of what libtiff's TIFFRGBAImage makes of
it."""

import configparser
import lzma
import math
import pathlib
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import zlib

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build, parser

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
    color type and the palette and key of the chunks, whose data is idat."""
    _, _, depth, color, _, _, interlace = struct.unpack(">IIBBBBB", chunks[b"IHDR"])
    channels = CHANNELS[color]
    bits = channels * depth
    stride = max(1, bits // 8)
    raw = zlib.decompress(idat)
    palette = chunks.get(b"PLTE", b"")
    trns = chunks.get(b"tRNS", b"")
    alphas = list(trns) if color == 3 else []
    key = struct.unpack(">%dH" % (len(trns) // 2), trns) if color in (0, 2) and trns else None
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
                if color == 3:
                    r, g, b = palette[3 * s[0]:3 * s[0] + 3]
                    a = alphas[s[0]] if s[0] < len(alphas) else 255
                    pixel = [v * 257 for v in (r, g, b, a)]
                elif depth == 16:
                    if color == 0:
                        pixel = [s[0]] * 3 + [0 if key == (s[0],) else 65535]
                    elif color == 2:
                        pixel = s + [0 if key == tuple(s) else 65535]
                    elif color == 4:
                        pixel = [s[0]] * 3 + [s[1]]
                    else:
                        pixel = s
                else:
                    if color == 0:
                        pixel = [s[0] * 255 // top * 257] * 3 + [0 if key == (s[0],) else 65535]
                    elif color == 2:
                        pixel = [v * 257 for v in s] + [0 if key == tuple(s) else 65535]
                    elif color == 4:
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
# keep to the rules, and what their last frame shows where it is one color,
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
                # Compared premultiplied: a color of no alpha is no color.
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


def lzw(raw, size, count):
    """At most count indices of the LZW codes of the code size, least
    significant bit first: fewer where the codes end first."""
    if not 1 <= size <= 11:
        raise ValueError(f"code size {size}")
    clear = 1 << size
    roots = [[i] for i in range(clear)] + [None, None]
    table, width, previous, out, at = list(roots), size + 1, None, [], 0
    bits = int.from_bytes(raw, "little")
    while len(out) < count and at + width <= len(raw) * 8:
        code = bits >> at & ((1 << width) - 1)
        at += width
        if code == clear:
            table, width, previous = list(roots), size + 1, None
            continue
        if code == clear + 1:
            break
        if previous is None:
            if code >= clear:
                raise ValueError(f"code {code} first")
            entry = table[code]
        elif code < len(table):
            entry = table[code]
            if len(table) < 4096:
                table.append(table[previous] + [entry[0]])
        elif code == len(table) < 4096:
            entry = table[previous] + [table[previous][0]]
            table.append(entry)
        else:
            raise ValueError(f"code {code} of {len(table)}")
        if len(table) == 1 << width and width < 12:
            width += 1
        out += entry
        previous = code
    return out[:count]


def interlaced_rows(height):
    return list(range(0, height, 8)) + list(range(4, height, 8)) + list(range(2, height, 4)) + list(range(1, height, 2))


def gif_reference(data):
    """A GIF's screen size, its frames as 8-bit RGBA, each frame's delay in
    hundredths of a second and how many times they play, as Gif.sb says it
    reads them (of the frames, of disposal and of looping); ValueError or
    IndexError where it is broken."""
    if data[:6] not in (b"GIF87a", b"GIF89a"):
        raise ValueError("no GIF")
    width, height, flags = struct.unpack("<HHB", data[6:11])

    def table_at(at, flags):
        n = 2 << (flags & 7)
        if at + 3 * n > len(data):
            raise IndexError("table")
        return [tuple(data[at + 3 * i:at + 3 * i + 3]) for i in range(n)], at + 3 * n

    at = 13
    table = []
    if flags & 0x80:
        table, at = table_at(at, flags)

    def blocks(at):
        found = []
        while True:
            n = data[at]
            if at + 1 + n > len(data):
                raise IndexError("block")
            found.append(data[at + 1:at + 1 + n])
            at += 1 + n
            if n == 0:
                return found, at

    images, control, plays, looped = [], (0, 0, None), 1, False
    while at < len(data) and data[at] != 0x3B:
        if data[at] == 0x21:
            label = data[at + 1]
            found, at = blocks(at + 2)
            if label == 0xF9:
                b = found[0]
                if len(b) < 4:
                    raise ValueError("graphic control")
                control = (b[0] >> 2 & 7, b[1] | b[2] << 8, b[3] if b[0] & 1 else None)
            elif label == 0xFF and found[0] in (b"NETSCAPE2.0", b"ANIMEXTS1.0") and len(found) > 1 and len(found[1]) >= 3 and found[1][0] == 1:
                repeats = found[1][1] | found[1][2] << 8
                plays, looped = (0 if repeats == 0 else repeats + 1), True
            elif label == 0x01:
                control = (0, 0, None)
        elif data[at] == 0x2C:
            left, top, w, h, f = struct.unpack("<HHHHB", data[at + 1:at + 10])
            at += 10
            local = table
            disposal, delay, clear = control
            if w * h == 0 and (at >= len(data) or data[at] == 0x3B):
                # No pixels, and the file ends before its table and data.
                images.append((left, top, w, h, False, local or [(0, 0, 0)], [], disposal, delay, clear))
                continue
            if f & 0x80:
                local, at = table_at(at, f)
            size = data[at]
            found, at = blocks(at + 1)
            images.append((left, top, w, h, bool(f & 0x40), local, lzw(b"".join(found), size, w * h), disposal, delay, clear))
            control = (0, 0, None)
        else:
            raise ValueError(f"block {data[at]}")
    blank = (0, 0, 0, 0)
    screen = [blank] * (width * height)
    if not images:
        return width, height, [screen], [0], plays
    timed = any(image[8] > 0 for image in images)
    frames, delays = [], []
    for n, (left, top, w, h, interlaced, local, indices, disposal, delay, clear) in enumerate(images):
        if not local:
            raise ValueError("no color table")
        before = list(screen)
        rows = interlaced_rows(h) if interlaced else list(range(h))
        for i, index in enumerate(indices):
            if index >= len(local):
                raise ValueError(f"color {index} of {len(local)}")
            x, y = left + i % w, top + rows[i // w]
            if index != clear and x < width and y < height:
                screen[y * width + x] = local[index] + (255,)
        if n == len(images) - 1 or (delay > 0 if timed else looped):
            frames.append(list(screen))
            delays.append(delay)
        if disposal == 2:
            for y in range(top, min(top + h, height)):
                for x in range(left, min(left + w, width)):
                    screen[y * width + x] = blank
        elif disposal == 3:
            screen = before
    return width, height, frames, delays, plays


def same_shown(a, b):
    """Whether two RGBA8 frames show the same: a color of no alpha is none."""
    return len(a) == len(b) and all(p == q or (p[3] == 0 and q[3] == 0) for p, q in zip(a, b))


# The suite's tests whose expectations it does not hold to itself: its
# runner skips the first, and the second shows no frame only because nothing
# draws plain text, though its image is drawn.
GIF_SUITE_UNCHECKED = {
    "gif87a-animation": "the suite loops a GIF87a that says nothing of looping, and its runner skips it",
    "plain-text": "the suite shows no frame for plain text, which nothing draws; its image is drawn",
}


def gif(program, data, tally, scratch):
    """Robert Ancell's GIF test suite: each test's frames against the reader
    above and against the suite's own frames."""
    names = [line.strip() for line in (data / "TESTS").read_text(encoding="utf-8").splitlines() if line.strip()]
    if not names:
        sys.exit(f"no GIF test in {data}")
    configs = []
    for name in names:
        config = configparser.ConfigParser()
        config.read(data / f"{name}.conf")
        configs.append(config)
    requests = [f"gif\t{data / c['config']['input']}\t{scratch / (name + '.gif.rgba')}" for name, c in zip(names, configs)]
    for name, config, reply in zip(names, configs, ask(program, requests)):
        c = config["config"]
        expected = [config[f] for f in c["frames"].split(",") if f]
        if name in GIF_SUITE_UNCHECKED:
            tally.skip("GIF as the suite has it", GIF_SUITE_UNCHECKED[name])
            if not reply.startswith("error"):
                count, width, height = (int(v) for v in reply.split()[:3])
                raw = (scratch / (name + ".gif.rgba")).read_bytes()
                made = [[tuple(raw[(f * width * height + i) * 4:(f * width * height + i) * 4 + 4]) for i in range(width * height)] for f in range(count)]
                rw, rh, frames, _, _ = gif_reference((data / c["input"]).read_bytes())
                tally.check("GIF against the reader", (width, height) == (rw, rh) and made == frames, f"{name}: {reply}")
            else:
                tally.check("GIF decoded", False, f"{name}: {reply}")
            continue
        if not expected:
            # The suite shows nothing: refused, or a screen of no pixels.
            empty = not reply.startswith("error") and len(reply.split()) > 2 and int(reply.split()[1]) * int(reply.split()[2]) == 0
            tally.check("GIF refused", reply.startswith("error") or empty, f"{name}: {reply}")
            continue
        if reply.startswith("error") or reply.startswith("other"):
            tally.check("GIF decoded", False, f"{name}: {reply}")
            continue
        fields = reply.split()
        count, width, height, plays = (int(v) for v in fields[:4])
        delays = [float(v) for v in fields[4:]]
        raw = (scratch / (name + ".gif.rgba")).read_bytes()
        made = [[tuple(raw[(f * width * height + i) * 4:(f * width * height + i) * 4 + 4]) for i in range(width * height)] for f in range(count)]
        rw, rh, frames, cs, rplays = gif_reference((data / c["input"]).read_bytes())
        tally.check("GIF against the reader", (width, height, plays) == (rw, rh, rplays) and made == frames and all(abs(d - r / 100) < 1e-9 for d, r in zip(delays, cs)) and len(delays) == len(cs), f"{name}: {reply}")
        loops = c["loop-count"]
        tally.check("GIF size and loops", (width, height) == (int(c["width"]), int(c["height"])) and plays == (0 if loops == "infinite" else (int(loops) + 1 if int(loops) > 0 else 1)), f"{name}: {reply}")
        shown = []
        for frame in expected:
            pixels = (data / frame["pixels"]).read_bytes()
            shown.append([tuple(pixels[4 * i:4 * i + 4]) for i in range(len(pixels) // 4)])
        tally.check("GIF last frame as the suite shows it", same_shown(made[-1], shown[-1]), f"{name}")
        if count == len(expected):
            every = all(same_shown(a, b) for a, b in zip(made, shown))
            timing = all(abs(d - int(f.get("delay", "0")) / 100) < 1e-9 for d, f in zip(delays, expected))
            tally.check("GIF frames and delays as the suite has them", every and timing, f"{name}: {reply}")
        else:
            tally.skip("GIF frames and delays as the suite has them", f"{count} frames where the suite has {len(expected)} (images without delays drawn together)")


# cjpeg's options for each variant of testorig.ppm the JPEG part makes.
VARIANTS = {
    "444": ["-sample", "1x1"], "422": ["-sample", "2x1"], "440": ["-sample", "1x2"], "420": ["-sample", "2x2"],
    "411": ["-sample", "4x1"], "410": ["-sample", "4x2"], "gray": ["-grayscale"], "rgb": ["-rgb"],
    "restart": ["-restart", "1"], "restart-blocks": ["-restart", "3B", "-sample", "2x1"],
    "optimized": ["-optimize", "-quality", "95"], "q100": ["-quality", "100", "-sample", "1x1"], "q5": ["-quality", "5"],
    "scans": ["-scans", "SCANS", "-sample", "1x1"], "scans-420": ["-scans", "SCANS"],
    "progressive": ["-progressive"], "progressive-444": ["-progressive", "-sample", "1x1"],
    "progressive-422": ["-progressive", "-sample", "2x1"], "progressive-410": ["-progressive", "-sample", "4x2"],
    "progressive-gray": ["-progressive", "-grayscale"], "progressive-rgb": ["-progressive", "-rgb"],
    "progressive-restart": ["-progressive", "-restart", "1"],
    "progressive-restart-blocks": ["-progressive", "-restart", "5B", "-sample", "2x1"],
    "progressive-q100": ["-progressive", "-quality", "100"], "progressive-q5": ["-progressive", "-quality", "5"],
    "progressive-test-scan": ["-scans", "TESTSCAN"], "progressive-test-scan-444": ["-scans", "TESTSCAN", "-sample", "1x1"],
    "progressive-bits": ["-scans", "BITS"], "progressive-bits-restart": ["-scans", "BITS", "-restart", "2"],
    "progressive-bits-gray": ["-scans", "BITS-GRAY", "-grayscale"],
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
BITS_GRAY = """0: 0 0 0 1;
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
# quality, 4:4:4 and 4:2:0 (the PGM gray), T.81's Huffman tables or ones
# made for the image, and no restart markers or one each 7 MCUs.
ENCODINGS = [(q, sampling, optimized, restart) for q in (1, 5, 25, 50, 75, 90, 95, 100)
             for sampling in ("444", "420") for optimized in (0, 1) for restart in (0, 7)]


def luma(width, height, pixels):
    """A PGM of the RGB pixels' Y, as libjpeg's rgb_gray_convert makes it."""
    gray = bytes((19595 * pixels[i] + 38470 * pixels[i + 1] + 7471 * pixels[i + 2] + 32768) >> 16 for i in range(0, width * height * 3, 3))
    return b"P5\n%d %d\n255\n" % (width, height) + gray


def encodings(program, data, tally, scratch):
    """Jpeg.encode of testorig.ppm and its luma against cjpeg."""
    width, height, pixels = netpbm((data / "testorig.ppm").read_bytes())
    gray = scratch / "testorig-gray.pgm"
    gray.write_bytes(luma(width, height, pixels))
    cases = []
    for source in (data / "testorig.ppm", gray):
        for q, sampling, optimized, restart in ENCODINGS:
            if source == gray and sampling == "444":
                continue
            options = ["-quality", str(q)] + (["-grayscale"] if source == gray else ["-sample", "1x1" if sampling == "444" else "2x2"])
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
    # Exactly one white space character ends the header: the next may be a pixel's.
    header = re.match(rb"(P[56])\s+(\d+)\s+(\d+)\s+\d+\s", data)
    magic, width, height = header[1], int(header[2]), int(header[3])
    pixels = data[header.end():]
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
        (scratch / "scans.txt").write_text("0;\n1;\n2;\n", encoding="utf-8", newline="\n")
        (scratch / "bits.txt").write_text(BITS, encoding="utf-8", newline="\n")
        (scratch / "bits-gray.txt").write_text(BITS_GRAY, encoding="utf-8", newline="\n")
        scripts = {"SCANS": scratch / "scans.txt", "TESTSCAN": data / "test.scan", "BITS": scratch / "bits.txt", "BITS-GRAY": scratch / "bits-gray.txt"}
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


def png_color(data):
    """What ImageInfo must say of a PNG's layout and color chunks, as the
    answer to pnginfo gives it, its ICC profile decompressed (empty where it
    does not decompress), and its IDAT chunks' data joined. Of each color
    chunk, the first that is well formed and comes before PLTE and IDAT
    counts (PNG §5.6), as libpng keeps it."""
    late = False
    color = interlace = 0
    gamma = chromaticities = intent = name = None
    profile = idat = b""
    for kind, body in chunks_of(data):
        if kind == b"IHDR":
            color, interlace = body[9], body[12]
        if kind in (b"PLTE", b"IDAT"):
            late = True
        if kind == b"IDAT":
            idat += body
        if late:
            continue
        if kind == b"gAMA" and gamma is None and len(body) == 4 and struct.unpack(">I", body)[0] != 0:
            gamma = struct.unpack(">I", body)[0]
        elif kind == b"cHRM" and chromaticities is None and len(body) == 32:
            chromaticities = struct.unpack(">8I", body)
        elif kind == b"sRGB" and intent is None and len(body) == 1 and body[0] <= 3:
            intent = body[0]
        elif kind == b"iCCP" and name is None and b"\0" in body:
            label, rest = body.split(b"\0", 1)
            if 1 <= len(label) <= 79 and rest[:1] == b"\0":
                name = label.decode("latin-1")
                try:
                    profile = zlib.decompress(rest[1:])
                except zlib.error:
                    profile = b""
    show = lambda v: "-" if v is None else str(v)
    answer = f"{color} {interlace} {show(gamma)} {'-' if chromaticities is None else ','.join(map(str, chromaticities))} {show(intent)} {show(name)}"
    return answer, profile, idat


def png_info(program, images, tally, scratch):
    """Each good PngSuite image's ImageInfo against png_color."""
    good = [path for path in images if not path.name.startswith("x")]
    replies = ask(program, [f"pnginfo\t{path}\t{scratch / path.stem}" for path in good])
    for path, reply in zip(good, replies):
        answer, profile, idat = png_color(path.read_bytes())
        same = reply == answer and (scratch / (path.stem + ".icc")).read_bytes() == profile and (scratch / (path.stem + ".idat")).read_bytes() == idat
        tally.check("PNG color chunks and data", same, f"{path.name}: {reply} where the chunks say {answer}")


def jpeg_color(data):
    """What ImageInfo must say of a JPEG, as the answer to jpeginfo gives it:
    its frame header's (T.81 B.2.2) components, process and precision, and
    its color as libjpeg's jdapimin.c guesses it, from JFIF's APP0, Adobe's
    APP14 and the components' identifiers."""
    at = 2
    jfif = False
    transform = None
    frame = None
    while at < len(data):
        while data[at] != 0xFF:
            at += 1
        while data[at] == 0xFF:
            at += 1
        marker = data[at]
        at += 1
        if marker == 0x01 or 0xD0 <= marker <= 0xD7:
            continue
        length = struct.unpack(">H", data[at:at + 2])[0]
        segment = data[at + 2:at + length]
        if 0xC0 <= marker <= 0xCF and marker not in (0xC4, 0xC8, 0xCC):
            frame = (marker, segment)
        elif marker == 0xE0 and segment[:5] == b"JFIF\0":
            jfif = True
        elif marker == 0xEE and len(segment) >= 12 and segment[:5] == b"Adobe" and transform is None:
            transform = segment[11]
        elif marker == 0xDA:
            break
        at += length
    marker, segment = frame
    precision, count = segment[0], segment[5]
    ids = [segment[6 + 3 * i] for i in range(count)]
    if count == 1:
        color = "Gray"
    elif count == 4:
        color = "Ycck" if transform == 2 else "Cmyk"
    elif jfif:
        color = "YCbCr"
    elif transform is not None:
        color = "Rgb" if transform == 0 else "YCbCr"
    else:
        color = "Rgb" if ids == [0x52, 0x47, 0x42] else "YCbCr"
    process = "Hierarchical" if marker & 4 else ["Baseline", "Extended", "Progressive", "Lossless"][marker & 3]
    arithmetic = marker >= 0xC9
    decodable = not arithmetic and not marker & 4 and marker & 3 != 3 and precision == 8 and count in (1, 3, 4)
    return f"{count} {color} {'-' if transform is None else transform} {process} {int(arithmetic)} {int(decodable)} {precision}"


def jpeg_info(program, paths, tally):
    """Each JPEG's ImageInfo against jpeg_color."""
    for path, reply in zip(paths, ask(program, [f"jpeginfo\t{path}" for path in paths])):
        answer = jpeg_color(path.read_bytes())
        tally.check("JPEG color and coding", reply == answer, f"{path.name}: {reply} where its markers say {answer}")


def reference_webp(path, scratch):
    """A WebP decoded by dwebp, or else by Pillow's libwebp: its size, its
    pixels as 8-bit RGBA, and which did it. Of one that is refused the size
    and the pixels are none; without either, so is the last."""
    if shutil.which("dwebp"):
        out = scratch / (path.stem + ".ref.pam")
        if subprocess.run(["dwebp", "-quiet", "-pam", str(path), "-o", str(out)], stderr=subprocess.DEVNULL).returncode != 0:
            return None, None, "dwebp"
        header, pixels = out.read_bytes().split(b"ENDHDR\n", 1)
        width, height = (int(header.split(name)[1].split()[0]) for name in (b"WIDTH ", b"HEIGHT "))
        return (width, height), pixels, "dwebp"
    try:
        from PIL import Image, features
    except ImportError:
        return None, None, None
    if not features.check("webp"):
        return None, None, None
    by = f"libwebp {features.version('webp')} through Pillow"
    try:
        with Image.open(path, formats=["WEBP"]) as image:
            return image.size, image.convert("RGBA").tobytes(), by
    except (OSError, ValueError, SyntaxError, EOFError):
        return None, None, by


def reference_encode(ppm, quality, scratch):
    """The PPM as cwebp, or else Pillow's libwebp, writes it at the quality,
    of libwebp's defaults (method 4); none without either."""
    out = scratch / f"cwebp-{quality}.webp"
    if shutil.which("cwebp"):
        subprocess.run(["cwebp", "-quiet", "-q", str(quality), str(ppm), "-o", str(out)], check=True)
        return out.read_bytes()
    try:
        from PIL import Image, features
    except ImportError:
        return None
    if not features.check("webp"):
        return None
    with Image.open(ppm) as image:
        image.save(out, "WEBP", quality=quality, method=4)
    return out.read_bytes()


def psnr(a, b):
    """Of two images of 8-bit RGBA, their color's peak signal to noise, in dB."""
    total = sum((x - y) ** 2 for i, (x, y) in enumerate(zip(a, b)) if i % 4 != 3)
    count = len(a) // 4 * 3
    return 99.0 if total == 0 else 10 * math.log10(255 * 255 * count / total)


# The qualities QuestPDF writes images of (ImageCompressionQuality).
QUALITIES = [100, 90, 75, 50, 25, 10]


def webp_lossy(program, data, tally, scratch):
    """testorig.ppm written by WebP.encode at QuestPDF's qualities: smaller
    for each lower quality; decoded by libwebp (dwebp, or Pillow's) to what
    WebP.decode makes of it; and against libwebp's own encoding at the
    quality, of a size and a PSNR near it."""
    ppm = data / "testorig.ppm"
    original = netpbm(ppm.read_bytes())
    rgba = bytes(v for i in range(0, len(original[2]), 3) for v in (*original[2][i:i + 3], 255))
    paths = [scratch / f"lossy-{q}.webp" for q in QUALITIES]
    replies = ask(program, [f"webplossy\t{ppm}\t{path}\t{q}" for path, q in zip(paths, QUALITIES)])
    sizes = []
    for q, path, reply in zip(QUALITIES, paths, replies):
        if reply != f"{original[0]} {original[1]}":
            tally.check("WebP lossy encoder", False, f"quality {q}: {reply}")
            continue
        sizes.append(path.stat().st_size)
        made = (scratch / (path.name + ".rgba")).read_bytes()
        _, decoded, by = reference_webp(path, scratch)
        if by is None:
            tally.skip("WebP lossy encoder, decoded by libwebp", "no dwebp on PATH, nor Pillow with WebP")
        else:
            tally.check("WebP lossy encoder, decoded by libwebp", decoded == made, f"quality {q}: other pixels from {by} than from WebP.decode")
        theirs = reference_encode(ppm, q, scratch)
        if theirs is None:
            tally.skip("WebP lossy encoder, against libwebp's", "no cwebp on PATH, nor Pillow with WebP")
            continue
        (scratch / "theirs.webp").write_bytes(theirs)
        _, their_pixels, _ = reference_webp(scratch / "theirs.webp", scratch)
        ours, them = psnr(made, rgba), psnr(their_pixels, rgba)
        size, their_size = path.stat().st_size, len(theirs)
        print(f"WebP quality {q}: {size} bytes, {ours:.2f} dB; libwebp's {their_size} bytes, {them:.2f} dB")
        tally.check("WebP lossy encoder, against libwebp's", ours >= them - 1.0 and size <= their_size * 1.25, f"quality {q}: {size} bytes and {ours:.2f} dB, where libwebp's are {their_size} and {them:.2f}")
    tally.check("WebP lossy encoder, smaller for a lower quality", all(a > b for a, b in zip(sizes, sizes[1:])), f"sizes {sizes} of qualities {QUALITIES}")


def webp_kind(data):
    """"lossless", "lossy" or "broken", by the image chunks the RIFF has."""
    if len(data) < 12 or data[:4] != b"RIFF" or data[8:12] != b"WEBP":
        return "broken"
    at = 12
    kinds = set()
    while at + 8 <= len(data):
        kind = data[at:at + 4]
        size = struct.unpack("<I", data[at + 4:at + 8])[0]
        if kind == b"ANMF":
            inner = at + 8 + 16
            while inner + 8 <= at + 8 + size:
                inner_kind = data[inner:inner + 4]
                inner_size = struct.unpack("<I", data[inner + 4:inner + 8])[0]
                kinds.add(inner_kind)
                inner += 8 + inner_size + (inner_size & 1)
        kinds.add(kind)
        at += 8 + size + (size & 1)
    return "lossy" if b"VP8 " in kinds else ("lossless" if b"VP8L" in kinds else "broken")


def webp(program, data, tally, scratch):
    """libwebp's test data, against libwebp (reference_webp)."""
    paths = sorted(data.glob("*.webp"))
    if not paths:
        sys.exit(f"no WebP in {data}")
    expected = {path: reference_webp(path, scratch) for path in paths}
    if expected[paths[0]][2] is None:
        tally.skip("WebP lossless", "no dwebp on PATH, nor Pillow with WebP")
        tally.skip("WebP lossy", "no dwebp on PATH, nor Pillow with WebP")
        return
    replies = ask(program, [f"webp\t{path}\t{scratch / (path.stem + '.rgba')}" for path in paths])
    for path, reply in zip(paths, replies):
        content = path.read_bytes()
        kind = webp_kind(content)
        if content[12:16] == b"VP8X" and content[20] & 2:
            tally.skip("WebP animation", "dwebp reads none")
            continue
        size, pixels, by = expected[path]
        if size is None:
            tally.check("WebP refused as libwebp refuses", reply.startswith("error ImageError."), f"{path.name}: {reply}, which {by} refuses")
            continue
        part = "WebP lossy" if kind == "lossy" else "WebP lossless"
        if reply.startswith("error") or reply.startswith("other"):
            tally.check(part, False, f"{path.name}: {reply}")
            continue
        made = (scratch / (path.stem + ".rgba")).read_bytes()[:size[0] * size[1] * 4]
        same = reply.split()[1:3] == [str(side) for side in size] and made == pixels
        worst = max((abs(a - b) for a, b in zip(made, pixels)), default=0) if len(made) == len(pixels) else "?"
        tally.check(part, same, f"{path.name}: {reply}, {'the same' if same else f'other pixels than from {by}, by at most {worst}'}")


TIFF_TYPES = {1: 1, 2: 1, 3: 2, 4: 4, 5: 8, 6: 1, 7: 1, 8: 2, 9: 4, 10: 8, 11: 4, 12: 8, 13: 4}
TIFF_COMPRESSIONS = {1, 5, 8, 32773, 32946}


class TiffRefused(Exception):
    """What the reader does not read, and whether the format allows it."""

    def __init__(self, unsupported, why):
        super().__init__(why)
        self.unsupported = unsupported


def tiff_ifds(data):
    """The byte order and each IFD's tags, as lists of values, in order of
    the chain; a chain that loops is refused."""
    order = {b"II": "<", b"MM": ">"}.get(data[:2])
    if order is None:
        raise TiffRefused(False, "no TIFF")
    magic = struct.unpack(order + "H", data[2:4])[0]
    if magic == 43:
        raise TiffRefused(True, "BigTIFF")
    offset = struct.unpack(order + "I", data[4:8])[0]
    pages, seen = [], set()
    while offset:
        if offset in seen:
            raise TiffRefused(False, "IFDs that loop")
        seen.add(offset)
        count = struct.unpack(order + "H", data[offset:offset + 2])[0]
        tags = {}
        for i in range(count):
            entry = offset + 2 + 12 * i
            tag, kind, n = struct.unpack(order + "HHI", data[entry:entry + 8])
            size = TIFF_TYPES.get(kind, 0)
            where = entry + 8 if n * size <= 4 else struct.unpack(order + "I", data[entry + 8:entry + 12])[0]
            raw = data[where:where + n * size]
            if kind in (1, 7):
                tags[tag] = list(raw)
            elif kind == 3:
                tags[tag] = list(struct.unpack(order + f"{n}H", raw))
            elif kind == 4:
                tags[tag] = list(struct.unpack(order + f"{n}I", raw))
        pages.append(tags)
        offset = struct.unpack(order + "I", data[offset + 2 + 12 * count:offset + 6 + 12 * count])[0]
    return order, pages


def tiff_lzw(data, expected):
    """TIFF's LZW, the high bit first, a code wider one early; up to
    `expected` bytes. The old kind, the low bit first, is refused."""
    if len(data) >= 2 and data[0] == 0 and data[1] & 1:
        raise TiffRefused(True, "old LZW")
    out = bytearray()
    table = [bytes([i]) for i in range(256)] + [b"", b""]
    width, bits, held, previous = 9, 0, 0, None
    for byte in data:
        bits = (bits << 8 | byte) & 0xFFFFFFFF
        held += 8
        while held >= width:
            held -= width
            code = (bits >> held) & ((1 << width) - 1)
            if code == 256:
                table = table[:258]
                width, previous = 9, None
                continue
            if code == 257 or len(out) >= expected:
                return bytes(out[:expected])
            if code < len(table):
                string = table[code]
                if previous is not None:
                    table.append(previous + string[:1])
            else:
                string = previous + previous[:1]
                table.append(string)
            out += string
            previous = string
            if len(table) + 1 >= 1 << width and width < 12:
                width += 1
    return bytes(out[:expected])


def tiff_packbits(data, expected):
    out, at = bytearray(), 0
    while at < len(data) and len(out) < expected:
        n = data[at]
        at += 1
        if n < 128:
            out += data[at:at + n + 1]
            at += n + 1
        elif n > 128:
            out += bytes([data[at]]) * (257 - n)
            at += 1
    return bytes(out[:expected])


def tiff_page(data, order, tags):
    """A page's pixels as 16-bit RGBA, big-endian, as Sable.Drawing makes
    them: samples of fewer than 8 bits scaled to 8, then each of 8 bits
    widened by 257; associated alpha divided out at 8 bits (16 at 16)."""
    def one(tag, default=None):
        return tags.get(tag, [default])[0]
    width, height = one(256), one(257)
    compression, photometric = one(259, 1), one(262)
    samples, planar = one(277, 1), one(284, 1)
    # LZW's and Deflate's alone: of other data the tag says nothing.
    predictor = one(317, 1) if compression in (5, 8, 32946) else 1
    bits = tags.get(258, [1])
    depth = bits[0]
    if compression not in TIFF_COMPRESSIONS:
        raise TiffRefused(True, f"compression {compression}")
    if one(339, 1) != 1:
        raise TiffRefused(True, f"sample format {one(339)}")
    if any(b != depth for b in bits) or depth not in (1, 2, 4, 8, 16):
        raise TiffRefused(True, f"{bits} bits")
    color = {0: 1, 1: 1, 2: 3, 3: 1, 5: 4}.get(photometric)
    if color is None:
        raise TiffRefused(True, f"photometric {photometric}")
    if predictor not in (1, 2) or (predictor == 2 and depth < 8):
        raise TiffRefused(True, f"predictor {predictor}")
    extra = tags.get(338, [])
    alpha = color if samples > color and extra and extra[0] in (1, 2) else None
    associated = alpha is not None and extra[0] == 1
    tiled = 322 in tags
    cw = one(322) if tiled else width
    ch = one(323) if tiled else min(one(278, height), height)
    per = samples if planar == 1 else 1
    planes = 1 if planar == 1 else samples
    row_bytes = (width * per * depth + 7) // 8
    chunk_row = (cw * per * depth + 7) // 8
    across, down = (width + cw - 1) // cw, (height + ch - 1) // ch
    offsets = tags[324] if tiled else tags[273]
    counts = tags[325] if tiled else tags[279]
    raw = [bytearray(row_bytes * height) for _ in range(planes)]
    for plane in range(planes):
        for c in range(across * down):
            i = plane * across * down + c
            chunk = data[offsets[i]:offsets[i] + counts[i]]
            if one(266, 1) == 2:
                # Of the bytes as they are stored, before they are unpacked.
                chunk = bytes(int(f"{b:08b}"[::-1], 2) for b in chunk)
            cx, cy = c % across * cw, c // across * ch
            rows = ch if tiled else min(ch, height - cy)
            expected = rows * chunk_row
            if compression == 1:
                made = chunk[:expected]
            elif compression == 5:
                made = tiff_lzw(chunk, expected)
            elif compression == 32773:
                made = tiff_packbits(chunk, expected)
            else:
                made = zlib.decompressobj().decompress(chunk, expected)
            if len(made) < expected:
                raise TiffRefused(False, "truncated")
            made = bytearray(made)
            if predictor == 2:
                step = per if depth == 8 else per * 2
                for r in range(rows):
                    base = r * chunk_row
                    if depth == 8:
                        for k in range(base + per, base + chunk_row):
                            made[k] = (made[k] + made[k - per]) & 0xFF
                    else:
                        fmt = order + "H"
                        for k in range(base + step, base + chunk_row - 1, 2):
                            v = struct.unpack_from(fmt, made, k)[0] + struct.unpack_from(fmt, made, k - step)[0]
                            struct.pack_into(fmt, made, k, v & 0xFFFF)
            x_byte = cx * per * depth // 8
            copied = min(chunk_row, row_bytes - x_byte)
            for r in range(rows):
                y = cy + r
                if y >= height:
                    break
                raw[plane][y * row_bytes + x_byte:y * row_bytes + x_byte + copied] = made[r * chunk_row:r * chunk_row + copied]
    maximum = (1 << depth) - 1
    color_map = tags.get(320, [])
    out = bytearray()
    wanted = color + (1 if alpha is not None else 0)

    def widen(v):
        if depth == 16:
            return v
        return (v if depth == 8 else v * 255 // maximum) * 257

    def unpre8(c, a):
        return 0 if a == 0 else min(255, (c * 255 + a // 2) // a)

    def unpre16(c, a):
        return 0 if a == 0 else min(65535, (c * 65535 + a // 2) // a)

    for y in range(height):
        for x in range(width):
            s = []
            for i in range(wanted):
                plane = 0 if planar == 1 else i
                bit = (x * per + (i if planar == 1 else 0)) * depth
                at = y * row_bytes + bit // 8
                if depth == 8:
                    s.append(raw[plane][at])
                elif depth == 16:
                    s.append(struct.unpack_from(order + "H", raw[plane], at)[0])
                else:
                    s.append(raw[plane][at] >> (8 - depth - bit % 8) & maximum)
            if photometric == 3:
                n = 1 << depth
                a = s[1] * 65535 // maximum if alpha is not None else 65535
                px = [color_map[s[0]], color_map[n + s[0]], color_map[2 * n + s[0]]]
                if associated:
                    px = [unpre16(c, a) for c in px]
                out += struct.pack(">4H", *px, a)
                continue
            if photometric in (0, 1):
                v = maximum - s[0] if photometric == 0 else s[0]
                rgb = [v, v, v]
            elif photometric == 2:
                rgb = s[:3]
            else:
                k = maximum - s[3]
                rgb = [(maximum - c) * k // maximum for c in s[:3]]
            a = s[color] if alpha is not None else maximum
            if associated and depth == 16:
                rgb = [unpre16(c, a) for c in rgb]
            elif associated:
                eight = [c if depth == 8 else c * 255 // maximum for c in rgb + [a]]
                out += struct.pack(">4H", *[unpre8(c, eight[3]) * 257 for c in eight[:3]], eight[3] * 257)
                continue
            out += struct.pack(">4H", *[widen(c) for c in rgb], widen(a))
    return width, height, bytes(out)


def tiff_reference(data):
    """Every page, as tiff_page makes it: refused where it has more than
    TIFF_READ pixels, as the reader is slow."""
    order, pages = tiff_ifds(data)
    if sum(tags.get(256, [0])[0] * tags.get(257, [0])[0] for tags in pages) > TIFF_READ:
        raise TiffTooLarge()
    return [tiff_page(data, order, tags) for tags in pages]


class TiffTooLarge(Exception):
    pass


# What the reader cannot read: what it refuses, and what is broken in ways
# it does not look for.
TIFF_REFUSED = (TiffRefused, KeyError, IndexError, struct.error, zlib.error)
TIFF_READ = 1 << 20
TIFF_COPIED = 40000


# What tiffcp writes each of libtiff's images it reads as, for --tiff: the
# name of the copy, and tiffcp's options.
TIFFCP = [(f"{c.replace(':', '')}-{layout}-{planar}-{endian}", ["-c", c, *lo, "-p", planar, en])
          for c in ("none", "packbits", "lzw", "lzw:2", "zip", "zip:2")
          for layout, lo in (("strips", ["-r", "7"]), ("tiles", ["-t", "-w", "16", "-l", "16"]))
          for planar in ("contig", "separate")
          for endian, en in (("le", "-L"), ("be", "-B"))]


def tiff(program, data, tally, scratch):
    """libtiff's test images, and tiffcp's copies of them in every
    compression, layout, planar configuration and byte order, against the
    reader above; and, where tiff2rgba is there, those of one page without
    extra samples against what libtiff's TIFFRGBAImage makes of them."""
    paths = sorted(list(data.glob("*.tif")) + list(data.glob("*.tiff")))
    if not paths:
        sys.exit(f"no TIFF in {data}")
    if shutil.which("tiffcp") is None:
        tally.skip("TIFF tiffcp copies", "no tiffcp on PATH")
    else:
        copies = scratch / "tiffcp"
        copies.mkdir()
        for path in list(paths):
            try:
                pages = tiff_reference(path.read_bytes())
            except (TiffTooLarge, *TIFF_REFUSED):
                continue
            if sum(p[0] * p[1] for p in pages) > TIFF_COPIED:
                continue
            for name, options in TIFFCP:
                target = copies / f"{path.stem}.{name}.tif"
                done = subprocess.run(["tiffcp", *options, str(path), str(target)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                if done.returncode == 0:
                    paths.append(target)
                else:
                    tally.skip("TIFF tiffcp copies", "tiffcp refuses the options")
    replies = ask(program, [f"tiff\t{path}\t{scratch / (path.stem + '.rgba16')}" for path in paths])
    for path, reply in zip(paths, replies):
        part = "TIFF tiffcp copies" if path.parent.name == "tiffcp" else "TIFF libtiff images"
        try:
            pages = tiff_reference(path.read_bytes())
        except TiffTooLarge:
            tiff_large(part, path, reply, scratch, tally)
            continue
        except TIFF_REFUSED as refused:
            kind = "Unsupported" if getattr(refused, "unsupported", False) else "error"
            tally.check(part, reply.startswith("error ImageError.") and kind in reply, f"{path.name}: refused by the reader ({refused}), by Sable: {reply}")
            continue
        if reply.startswith("error") or reply.startswith("other"):
            tally.check(part, False, f"{path.name}: {reply}")
            continue
        made = (scratch / (path.stem + ".rgba16")).read_bytes()
        want = b"".join(p[2] for p in pages)
        shape = "".join(f" {p[0]}x{p[1]}" for p in pages)
        tally.check(part, reply == f"{len(pages)}{shape}" and made == want, f"{path.name}: {reply} for {len(pages)}{shape}, {'the same' if made == want else 'other'} pixels")
        tiff_libtiff(path, reply, scratch, tally)


def tiff_large(part, path, reply, scratch, tally):
    """Sable's answer for a TIFF the reader does not read, for its size, by
    what there is to hold it to: itself, for one that does not come back the
    same, and tiff2rgba. Skipped only where that says nothing of it."""
    if reply.startswith("other"):
        tally.check(part, False, f"{path.name}: {reply}")
    elif reply.startswith("error") and shutil.which("tiff2rgba") is not None:
        tally.check(part, not tiff2rgba(path, scratch / "libtiff.tif"), f"{path.name}: {reply}, and tiff2rgba reads it")
    elif reply.startswith("error"):
        tally.skip(part, "more pixels than the reader reads, refused, and no tiff2rgba on PATH")
    elif not tiff_libtiff(path, reply, scratch, tally):
        tally.skip(part, "more pixels than the reader reads")


def tiff2rgba(path, rgba):
    """Whether tiff2rgba, which is on PATH, reads the TIFF, and so wrote it."""
    return subprocess.run(["tiff2rgba", "-c", "none", str(path), str(rgba)], stderr=subprocess.DEVNULL).returncode == 0


def tiff_libtiff(path, reply, scratch, tally):
    """Sable's pixels of a TIFF of one page without extra samples against
    tiff2rgba's, where it is on PATH; whether they were compared."""
    if shutil.which("tiff2rgba") is None:
        tally.skip("TIFF against tiff2rgba", "no tiff2rgba on PATH")
        return False
    if reply.startswith("error") or reply.startswith("other") or reply.split()[0] != "1" or 338 in tiff_ifds(path.read_bytes())[1][0]:
        return False
    rgba = scratch / "libtiff.tif"
    if not tiff2rgba(path, rgba):
        tally.skip("TIFF against tiff2rgba", "tiff2rgba refuses it")
        return False
    # tiff2rgba writes 8-bit RGBA, one strip, uncompressed: libtiff narrows
    # 16 bits to 8 by the high byte, Sable by rounding, so within 1.
    data = rgba.read_bytes()
    order, pages = tiff_ifds(data)
    tags = pages[0]
    theirs = b"".join(data[o:o + n] for o, n in zip(tags[273], tags[279]))
    made = (scratch / (path.stem + ".rgba16")).read_bytes()
    ours = struct.unpack(f">{len(made) // 2}H", made)
    worst = max((abs((a * 255 + 32767) // 65535 - b) for a, b in zip(ours, theirs)), default=0)
    tally.check("TIFF against tiff2rgba", len(ours) == len(theirs) and worst <= 1, f"{path.name}: {worst} apart")
    return True


def main():
    arguments = parser(__doc__)
    arguments.add_argument("data", nargs="?", type=pathlib.Path, help="PngSuite")
    arguments.add_argument("apng", nargs="?", type=pathlib.Path, help="the APNG tests' images")
    for name, what in (("gif", "the GIF suite's test-suite directory"), ("jpeg", "libjpeg-turbo's testimages/"), ("webp", "libwebp's test data"), ("tiff", "libtiff's test/images")):
        arguments.add_argument(f"--{name}", metavar=f"<{name}>", type=pathlib.Path, help=what)
    options = arguments.parse_args()
    data, jpeg_data = options.data, options.jpeg
    if data is options.gif is jpeg_data is options.webp is options.tiff is None:
        arguments.error("no suite is named")
    images = sorted(data.glob("*.png")) if data is not None else []
    if data is not None and not images:
        sys.exit(f"no PNG in {data}")
    program = build(pathlib.Path(__file__).with_name("answer.sb"))
    tally = Tally()
    with tempfile.TemporaryDirectory(prefix="sable-drawing-") as directory:
        scratch = pathlib.Path(directory)
        if options.gif is not None:
            gif(program, options.gif, tally, scratch)
        if options.apng is not None:
            apng(program, options.apng, tally, scratch)
        if jpeg_data is not None:
            jpeg(program, jpeg_data, tally, scratch)
            fixtures = pathlib.Path(__file__).resolve().parents[3] / "tests" / "lib" / "Sable.Drawing" / "images"
            jpeg_info(program, sorted(jpeg_data.glob("*.jpg")) + sorted(fixtures.glob("jpeg-*.jpg")), tally)
            webp_lossy(program, jpeg_data, tally, scratch)
        if options.webp is not None:
            webp(program, options.webp, tally, scratch)
        if options.tiff is not None:
            tiff(program, options.tiff, tally, scratch)
        if images:
            png_info(program, images, tally, scratch)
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


if __name__ == "__main__":
    main()
