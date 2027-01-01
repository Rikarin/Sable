#!/usr/bin/env python3
"""Color glyphs for the canvas's golden images: golden/color.txt's lines
as scenes of canvas.py's reference renderer, which canvas.py renders to
golden/color-<name>.png.

    python3 -I tools/conformance/drawing/canvas.py [--check] [color-<name>...]

This reads the color tables itself, apart from Sable's reader, from
OpenType 1.9's chapters on COLR, CPAL, CBDT/CBLC and sbix:

  - COLR version 0: a base glyph's layer records, each a glyph's outline
    filled with its CPAL color, or the foreground color for 0xFFFF;
  - COLR version 1: the paint graph as the specification draws it, each
    node onto what is there: PaintGlyph a clip by the glyph's outline of
    what its child paints; a solid or a gradient painted everywhere the
    clips leave; a transform the child's coordinates moved; PaintComposite
    the backdrop and the source each drawn on a layer of their own, the
    source's composited onto the backdrop's by the mode and the result onto
    what is there; PaintColrGlyph the other glyph's graph, clipped to its
    clip box, a glyph already being drawn drawing nothing; the base glyph
    clipped to its clip box. A gradient's color is its color line's at t,
    the stops interpolated premultiplied, extended (pad, repeat, reflect)
    beyond the first and the last stop: t of a linear gradient the
    projection on p0 to p1 made perpendicular to p0 p2; of a radial one the
    largest t whose circle, between (c0, r0) and (c1, r1), passes through
    the point with a radius not negative; of a sweep (angle - start) / (end
    - start), the angle counter-clockwise from 0 to 360 degrees, y up (stored
    as half turns less one, so -1 is 0 degrees), and
    where the two angles are one, padded, the first color before it and
    the last from it, repeated or reflected nothing (as Firefox draws a
    color line of no length);
  - CBDT/CBLC and sbix: the strike for the size (the smallest of at least
    that many pixels to the em, else the largest), the glyph's PNG decoded
    here (any color type of 8 bits, palettes of 1 to 8) and drawn scaled
    to the size, sampled bilinear between its pixels' centers, premultiplied,
    its edges padded; placed by CBDT's bearings, or sbix's origin (its lower
    left corner from the glyph's origin).

Each glyph of a line is drawn at its pen position, the pen moved by its
advance (hmtx), as Canvas.drawGlyphs draws ShapedGlyphs given those
advances.
"""

import math
import pathlib
import struct
import zlib

ROOT = pathlib.Path(__file__).resolve().parents[3]
GOLDEN = ROOT / "tests/lib/Sable.Drawing/golden"
FONTS = ROOT / "tests/lib/Sable.Drawing/fonts"

MODES = ["clear", "copy", "destination", "source-over", "destination-over", "source-in", "destination-in",
         "source-out", "destination-out", "source-atop", "destination-atop", "xor", "lighter", "screen",
         "overlay", "darken", "lighten", "color-dodge", "color-burn", "hard-light", "soft-light", "difference",
         "exclusion", "multiply", "hue", "saturation", "color", "luminosity"]


class Bad(Exception):
    pass


def u8(d, at):
    return d[at]


def u16(d, at):
    return struct.unpack_from(">H", d, at)[0]


def i16(d, at):
    return struct.unpack_from(">h", d, at)[0]


def u24(d, at):
    return (d[at] << 16) | (d[at + 1] << 8) | d[at + 2]


def u32(d, at):
    return struct.unpack_from(">I", d, at)[0]


def i32(d, at):
    return struct.unpack_from(">i", d, at)[0]


def f2(d, at):
    return i16(d, at) / 16384.0


class ColorFont:
    def __init__(self, data, outlines):
        self.data = data
        self.outlines = outlines
        count = u16(data, 4)
        self.tables = {}
        for k in range(count):
            tag, _, offset, length = struct.unpack_from(">4sIII", data, 12 + 16 * k)
            self.tables[tag.decode("latin-1")] = (offset, length)
        head = self.tables["head"][0]
        self.units = u16(data, head + 18)
        self.glyph_count = u16(data, self.tables["maxp"][0] + 4)
        metrics = u16(data, self.tables["hhea"][0] + 34)
        hmtx = self.tables["hmtx"][0]
        self.advances = [u16(data, hmtx + 4 * min(g, metrics - 1)) for g in range(self.glyph_count)]

    def table(self, tag):
        if tag not in self.tables:
            return None
        o, n = self.tables[tag]
        return self.data[o:o + n]

    # CPAL.

    def color(self, palette, entry, foreground):
        """The entry's color, straight, 0 to 1; the foreground for 0xFFFF."""
        if entry == 0xFFFF:
            return foreground
        cpal = self.table("CPAL")
        entries, palettes = u16(cpal, 2), u16(cpal, 4)
        if entry >= entries:
            return (0.0, 0.0, 0.0, 0.0)
        first = u16(cpal, 12 + 2 * (palette if palette < palettes else 0))
        at = u32(cpal, 8) + 4 * (first + entry)
        b, g, r, a = cpal[at:at + 4]
        return (r / 255, g / 255, b / 255, a / 255)

    # COLR.

    def base_paint(self, glyph):
        colr = self.table("COLR")
        if colr is None or u16(colr, 0) < 1 or u32(colr, 14) == 0:
            return None
        lst = u32(colr, 14)
        for k in range(u32(colr, lst)):
            r = lst + 4 + 6 * k
            if u16(colr, r) == glyph:
                return lst + u32(colr, r + 2)
        return None

    def layers_v0(self, glyph):
        colr = self.table("COLR")
        if colr is None:
            return None
        bases, at, layers = u16(colr, 2), u32(colr, 4), u32(colr, 8)
        for k in range(bases):
            r = at + 6 * k
            if u16(colr, r) == glyph:
                first, n = u16(colr, r + 2), u16(colr, r + 4)
                return [(u16(colr, layers + 4 * j), u16(colr, layers + 4 * j + 2)) for j in range(first, first + n)]
        return None

    def clip_box(self, glyph):
        colr = self.table("COLR")
        if colr is None or u16(colr, 0) < 1 or u32(colr, 22) == 0:
            return None
        lst = u32(colr, 22)
        for k in range(u32(colr, lst + 1)):
            c = lst + 5 + 7 * k
            if u16(colr, c) <= glyph <= u16(colr, c + 2):
                box = lst + u24(colr, c + 4)
                return (i16(colr, box + 1), i16(colr, box + 3), i16(colr, box + 5), i16(colr, box + 7))
        return None

    def is_color(self, glyph):
        return self.base_paint(glyph) is not None or self.layers_v0(glyph) is not None or self.bitmap(glyph, 1) is not None

    # CBDT/CBLC and sbix: (png bytes, ppem, left, top) in the strike's pixels.

    def bitmap(self, glyph, size):
        found = []
        cblc, cbdt = self.table("CBLC"), self.table("CBDT")
        if cblc is not None and cbdt is not None:
            for s in range(u32(cblc, 4)):
                r = 8 + 48 * s
                got = self.cbdt_glyph(cblc, cbdt, r, glyph)
                if got:
                    found.append((cblc[r + 45], got))
        if not found:
            sbix = self.table("sbix")
            if sbix is not None:
                for s in range(u32(sbix, 4)):
                    strike = u32(sbix, 8 + 4 * s)
                    got = self.sbix_glyph(sbix, strike, glyph)
                    if got:
                        found.append((u16(sbix, strike), got))
        if not found:
            return None
        above = [f for f in found if f[0] >= size]
        return min(above, key=lambda f: f[0])[1] if above else max(found, key=lambda f: f[0])[1]

    def cbdt_glyph(self, cblc, cbdt, r, glyph):
        array, subtables = u32(cblc, r), u32(cblc, r + 8)
        ppem = cblc[r + 45]
        for k in range(subtables):
            e = array + 8 * k
            first, last = u16(cblc, e), u16(cblc, e + 2)
            if not first <= glyph <= last:
                continue
            sub = array + u32(cblc, e + 4)
            index, image, data = u16(cblc, sub), u16(cblc, sub + 2), u32(cblc, sub + 4)
            i = glyph - first
            metrics = None
            if index == 1:
                a, b = u32(cblc, sub + 8 + 4 * i), u32(cblc, sub + 12 + 4 * i)
            elif index == 3:
                a, b = u16(cblc, sub + 8 + 2 * i), u16(cblc, sub + 10 + 2 * i)
            elif index == 2:
                size = u32(cblc, sub + 8)
                a, b, metrics = size * i, size * (i + 1), cblc[sub + 12:sub + 20]
            else:
                raise Bad(f"index format {index} is not read here")
            if b <= a:
                return None
            at = data + a
            if image == 17:
                metrics, png = cbdt[at:at + 5], at + 9
                length = u32(cbdt, at + 5)
            elif image == 18:
                metrics, png = cbdt[at:at + 8], at + 12
                length = u32(cbdt, at + 8)
            elif image == 19:
                png, length = at + 4, u32(cbdt, at)
            else:
                raise Bad(f"image format {image}")
            left, top = struct.unpack_from(">bb", metrics, 2)
            return (cbdt[png:png + length], ppem, left, top)
        return None

    def sbix_glyph(self, sbix, strike, glyph, dupe=True):
        a, b = u32(sbix, strike + 4 + 4 * glyph), u32(sbix, strike + 8 + 4 * glyph)
        if b - a < 8:
            return None
        at = strike + a
        x, y = i16(sbix, at), i16(sbix, at + 2)
        kind = sbix[at + 4:at + 8]
        if kind == b"dupe" and dupe:
            return self.sbix_glyph(sbix, strike, u16(sbix, at + 8), False)
        if kind != b"png ":
            raise Bad(f"sbix graphic type {kind}")
        png = sbix[at + 8:strike + b]
        height = u32(png, 20)
        return (png, u16(sbix, strike), x, y + height)


# PNG: any color type of 8 bits, or a palette of 1, 2, 4 or 8, not
# interlaced; its pixels straight RGBA 8-bit.

def decode_png(data):
    if data[:8] != b"\x89PNG\r\n\x1a\n":
        raise Bad("not a PNG")
    at, idat, palette, alphas = 8, b"", [], b""
    while at < len(data):
        n, kind = struct.unpack_from(">I4s", data, at)
        body = data[at + 8:at + 8 + n]
        if kind == b"IHDR":
            width, height, depth, ctype, _, _, interlace = struct.unpack(">IIBBBBB", body)
        elif kind == b"PLTE":
            palette = [tuple(body[i:i + 3]) for i in range(0, len(body), 3)]
        elif kind == b"tRNS":
            alphas = body
        elif kind == b"IDAT":
            idat += body
        at += 12 + n
    if interlace or (ctype != 3 and depth != 8):
        raise Bad("an interlaced PNG, or of 16 bits")
    channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[ctype]
    bits = depth * channels
    stride = (width * bits + 7) // 8
    step = max(1, bits // 8)
    raw = zlib.decompress(idat)
    prev = bytearray(stride)
    pixels = []
    for y in range(height):
        f = raw[y * (stride + 1)]
        line = bytearray(raw[y * (stride + 1) + 1:(y + 1) * (stride + 1)])
        for i in range(stride):
            a = line[i - step] if i >= step else 0
            b = prev[i]
            c = prev[i - step] if i >= step else 0
            p = a + b - c
            pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
            paeth = a if pa <= pb and pa <= pc else (b if pb <= pc else c)
            line[i] = (line[i] + {0: 0, 1: a, 2: b, 3: (a + b) // 2, 4: paeth}[f]) & 255
        prev = line
        for x in range(width):
            if ctype == 3:
                bit = x * depth
                v = (line[bit // 8] >> (8 - depth - bit % 8)) & ((1 << depth) - 1)
                r, g, b = palette[v]
                pixels.append((r, g, b, alphas[v] if v < len(alphas) else 255))
            elif ctype == 6:
                pixels.append(tuple(line[4 * x:4 * x + 4]))
            elif ctype == 2:
                pixels.append(tuple(line[3 * x:3 * x + 3]) + (255,))
            elif ctype == 4:
                pixels.append((line[2 * x],) * 3 + (line[2 * x + 1],))
            else:
                pixels.append((line[x],) * 3 + (255,))
    return width, height, pixels


# Paints, as canvas.py's render takes them: a function of the transform the
# fill is drawn with, which gives a function of a device point to a
# premultiplied color, 0 to 1.

def premultiplied(c):
    return (c[0] * c[3], c[1] * c[3], c[2] * c[3], c[3])


def solid(c):
    p = premultiplied(c)
    return lambda device: (lambda x, y: p)


def color_line(stops, extend):
    """The color line's color at t, premultiplied: stops (offset,
    straight color) sorted, extended beyond the first and the last."""
    first, last = stops[0][0], stops[-1][0]
    pre = [(o, premultiplied(c)) for o, c in stops]

    def at(t):
        if last - first > 1e-9 and extend != 0:
            u = (t - first) / (last - first)
            if extend == 1:
                u -= math.floor(u)
            else:
                u = u % 2.0
                u = 2 - u if u > 1 else u
            t = first + u * (last - first)
        if t <= first:
            return pre[0][1]
        if t >= last:
            return pre[-1][1]
        for (a, ca), (b, cb) in zip(pre, pre[1:]):
            if a <= t < b:
                f = (t - a) / (b - a)
                return tuple(ca[k] + (cb[k] - ca[k]) * f for k in range(4))
        return pre[-1][1]
    return at


def gradient(t_of, line):
    def make(device):
        back = invert(device)

        def at(x, y):
            if back is None:
                return (0.0, 0.0, 0.0, 0.0)
            u, v = apply(back, x, y)
            t = t_of(u, v)
            return (0.0, 0.0, 0.0, 0.0) if t is None else line(t)
        return at
    return make


def linear(line, p0, p1, p2):
    nx, ny = p2[1] - p0[1], p0[0] - p2[0]
    n2 = nx * nx + ny * ny
    # Where p1 or p2 is p0, or the three are on a line, nothing is painted.
    k = ((p1[0] - p0[0]) * nx + (p1[1] - p0[1]) * ny) / n2 if n2 else 0
    dx, dy = k * nx, k * ny
    d2 = dx * dx + dy * dy
    return gradient(lambda u, v: ((u - p0[0]) * dx + (v - p0[1]) * dy) / d2 if d2 else None, line)


def radial(line, c0, r0, c1, r1):
    def t_of(u, v):
        cdx, cdy, dr = c1[0] - c0[0], c1[1] - c0[1], r1 - r0
        px, py = u - c0[0], v - c0[1]
        a = cdx * cdx + cdy * cdy - dr * dr
        b = px * cdx + py * cdy + r0 * dr
        c = px * px + py * py - r0 * r0
        if abs(a) < 1e-9:
            ts = [c / (2 * b)] if b else []
        else:
            d = b * b - a * c
            ts = sorted([(b + math.sqrt(d)) / a, (b - math.sqrt(d)) / a], reverse=True) if d >= 0 else []
        for t in ts:
            if r0 + t * dr >= 0:
                return t
        return None
    return gradient(t_of, line)


def sweep(line, extend, c, start, end):
    def t_of(u, v):
        angle = math.degrees(math.atan2(v - c[1], u - c[0])) % 360.0
        if end == start:
            # Coincident angles: padded, the first color before the angle
            # and the last from it; repeated or reflected, nothing.
            return None if extend != 0 else (-math.inf if angle < start else math.inf)
        return (angle - start) / (end - start)
    return gradient(t_of, line)


def bitmap_paint(width, height, pixels, local):
    """The image, its pixel (i, j) the square (i, j) to (i + 1, j + 1) moved
    by `local`, bilinear between pixels' centers, padded."""
    pre = [premultiplied(tuple(v / 255 for v in p)) for p in pixels]

    def texel(i, j):
        return pre[min(height - 1, max(0, j)) * width + min(width - 1, max(0, i))]

    def make(device):
        back = invert(multiply(local, device))

        def at(x, y):
            u, v = apply(back, x, y)
            u, v = u - 0.5, v - 0.5
            i, j = math.floor(u), math.floor(v)
            fx, fy = u - i, v - j
            q = [texel(i, j), texel(i + 1, j), texel(i, j + 1), texel(i + 1, j + 1)]
            w = [(1 - fx) * (1 - fy), fx * (1 - fy), (1 - fx) * fy, fx * fy]
            return tuple(sum(q[k][c] * w[k] for k in range(4)) for c in range(4))
        return at
    return make


# Matrices: row vectors, [a, b, c, d, e, f], as canvas.py's.

def multiply(a, b):
    return [a[0] * b[0] + a[1] * b[2], a[0] * b[1] + a[1] * b[3],
            a[2] * b[0] + a[3] * b[2], a[2] * b[1] + a[3] * b[3],
            a[4] * b[0] + a[5] * b[2] + b[4], a[4] * b[1] + a[5] * b[3] + b[5]]


def invert(m):
    d = m[0] * m[3] - m[1] * m[2]
    if d == 0:
        return None
    return [m[3] / d, -m[1] / d, -m[2] / d, m[0] / d, (m[2] * m[5] - m[4] * m[3]) / d, (m[4] * m[1] - m[0] * m[5]) / d]


def apply(m, x, y):
    return (x * m[0] + y * m[2] + m[4], x * m[1] + y * m[3] + m[5])


def around(m, c):
    return multiply(multiply([1, 0, 0, 1, -c[0], -c[1]], m), [1, 0, 0, 1, c[0], c[1]])


# Drawing: the ops of canvas.py's scenes, (rule, paint, data).

class Drawer:
    def __init__(self, font, width, height, palette, foreground):
        self.font = font
        self.width, self.height = width, height
        self.palette = palette
        self.foreground = foreground
        self.ops = []
        self.colr = font.table("COLR")

    def outline_data(self, glyph):
        if self.font.outlines is None:
            return ""
        parts = []
        for e in self.font.outlines.outline(glyph):
            parts.append(e[0] + "".join(f" {v!r}" for v in e[1:]))
        return " ".join(parts) or "M 0 0 Z"

    def everywhere(self, m):
        """The canvas, as path data in the coordinates `m` moves to it."""
        back = invert(m)
        corners = [apply(back, x, y) for x, y in ((0, 0), (self.width, 0), (self.width, self.height), (0, self.height))]
        return "M " + " L ".join(f"{x!r} {y!r}" for x, y in corners) + " Z"

    def fill(self, paint, m):
        if invert(m) is None:
            return
        self.ops.append(("transform", None, m))
        self.ops.append(("nonzero", paint, self.everywhere(m)))

    def clip(self, data, m):
        self.ops.append(("transform", None, m))
        self.ops.append(("clip", "nonzero", data))

    def glyph(self, g, x, y, size):
        """The glyph with its origin at (x, y): true where it is a color
        glyph and drawn."""
        s = size / self.font.units
        m = [s, 0.0, 0.0, -s, x, y]
        if self.font.base_paint(g) is not None:
            self.ops.append(("save", None, None))
            self.base(g, m, [])
            self.ops.append(("restore", None, None))
            return True
        layers = self.font.layers_v0(g)
        if layers is not None:
            for lg, entry in layers:
                self.ops.append(("transform", None, m))
                self.ops.append(("nonzero", solid(self.font.color(self.palette, entry, self.foreground)), self.outline_data(lg)))
            return True
        found = self.font.bitmap(g, size)
        if found is None:
            return False
        png, ppem, left, top = found
        w, h, pixels = decode_png(png)
        k = size / ppem
        x0, y0 = x + left * k, y - top * k
        self.ops.append(("transform", None, [1.0, 0.0, 0.0, 1.0, 0.0, 0.0]))
        self.ops.append(("nonzero", bitmap_paint(w, h, pixels, [k, 0, 0, k, x0, y0]),
                         f"M {x0!r} {y0!r} L {x0 + w * k!r} {y0!r} L {x0 + w * k!r} {y0 + h * k!r} L {x0!r} {y0 + h * k!r} Z"))
        return True

    def base(self, g, m, active):
        box = self.font.clip_box(g)
        self.ops.append(("save", None, None))
        if box is not None:
            x0, y0, x1, y1 = box
            self.clip(f"M {x0} {y0} L {x1} {y0} L {x1} {y1} L {x0} {y1} Z", m)
        self.paint(self.font.base_paint(g), m, active + [g])
        self.ops.append(("restore", None, None))

    def stop_color(self, entry, alpha):
        r, g, b, a = self.font.color(self.palette, entry, self.foreground)
        return (r, g, b, min(1.0, max(0.0, a * alpha)))

    def line(self, at, variable):
        d = self.colr
        extend, n = d[at], u16(d, at + 1)
        width = 10 if variable else 6
        stops = []
        for k in range(n):
            s = at + 3 + width * k
            stops.append((f2(d, s), self.stop_color(u16(d, s + 2), f2(d, s + 4))))
        stops.sort(key=lambda s: s[0])
        return stops, extend

    def paint(self, at, m, active):
        d = self.colr
        f = d[at]
        point = lambda o: (i16(d, o), i16(d, o + 2))
        child = lambda: at + u24(d, at + 1)
        if f == 1:
            n, first = d[at + 1], u32(d, at + 2)
            lst = u32(d, 18)
            for k in range(first, first + n):
                self.paint(lst + u32(d, lst + 4 + 4 * k), m, active)
        elif f in (2, 3):
            self.fill(solid(self.stop_color(u16(d, at + 1), f2(d, at + 3))), m)
        elif f in (4, 5, 6, 7, 8, 9):
            stops, extend = self.line(at + u24(d, at + 1), f % 2 == 1)
            if not stops:
                return
            # Stops all at one offset have no length to repeat or reflect:
            # nothing is painted.
            if len(stops) > 1 and extend != 0 and stops[0][0] == stops[-1][0]:
                return
            line = color_line(stops, extend)
            if f in (4, 5):
                p = linear(line, point(at + 4), point(at + 8), point(at + 12))
            elif f in (6, 7):
                p = radial(line, point(at + 4), u16(d, at + 8), point(at + 10), u16(d, at + 14))
            else:
                p = sweep(line, extend, point(at + 4), 180 * (f2(d, at + 8) + 1), 180 * (f2(d, at + 10) + 1))
            self.fill(p, m)
        elif f == 10:
            self.ops.append(("save", None, None))
            self.clip(self.outline_data(u16(d, at + 4)), m)
            self.paint(child(), m, active)
            self.ops.append(("restore", None, None))
        elif f == 11:
            g = u16(d, at + 1)
            if g not in active and self.font.base_paint(g) is not None:
                self.base(g, m, active)
        else:
            t = self.transform(f, at)
            if t is not None:
                self.paint(child(), multiply(t, m), active)
            elif f == 32:
                self.ops.append(("layer", "source-over", 1.0))
                self.paint(at + u24(d, at + 5), m, active)
                self.ops.append(("layer", MODES[d[at + 4]], 1.0))
                self.paint(child(), m, active)
                self.ops.append(("end", None, None))
                self.ops.append(("end", None, None))
            else:
                raise Bad(f"paint format {f}")

    def transform(self, f, at):
        d = self.colr
        center = lambda o: (i16(d, o), i16(d, o + 2))
        if f in (12, 13):
            t = at + u24(d, at + 4)
            return [i32(d, t + 4 * k) / 65536 for k in range(6)]
        if f in (14, 15):
            return [1, 0, 0, 1, i16(d, at + 4), i16(d, at + 6)]
        if f in (16, 17, 18, 19):
            m = [f2(d, at + 4), 0, 0, f2(d, at + 6), 0, 0]
            return around(m, center(at + 8)) if f >= 18 else m
        if f in (20, 21, 22, 23):
            s = f2(d, at + 4)
            return around([s, 0, 0, s, 0, 0], center(at + 6)) if f >= 22 else [s, 0, 0, s, 0, 0]
        if f in (24, 25, 26, 27):
            a = f2(d, at + 4) * math.pi
            m = [math.cos(a), math.sin(a), -math.sin(a), math.cos(a), 0, 0]
            return around(m, center(at + 6)) if f >= 26 else m
        if f in (28, 29, 30, 31):
            m = [1, math.tan(f2(d, at + 6) * math.pi), -math.tan(f2(d, at + 4) * math.pi), 1, 0, 0]
            return around(m, center(at + 8)) if f >= 30 else m
        return None


def lines():
    """golden/color.txt's lines."""
    found = []
    for line in (GOLDEN / "color.txt").read_text(encoding="utf-8").splitlines():
        if not line.strip() or line.startswith("#"):
            continue
        w = line.split()
        glyphs = []
        for part in w[10].split(","):
            a, _, b = part.partition("-")
            glyphs.extend(range(int(a), int(b or a) + 1))
        found.append({"name": w[0], "width": int(w[1]), "height": int(w[2]), "font": w[4], "size": float(w[5]),
                      "x": float(w[6]), "y": float(w[7]), "palette": int(w[8]), "foreground": w[9], "glyphs": glyphs})
    return found


def scenes(color, outlines_of):
    """The lines as scenes of canvas.py's, on white: `color` reads
    canvas.py's #rrggbbaa, `outlines_of` gives font.py's reader of a font's
    outlines, or None where it has none."""
    found = []
    for t in lines():
        data = (FONTS / t["font"]).read_bytes()
        font = ColorFont(data, outlines_of(data))
        r, g, b, a = color(t["foreground"])
        drawer = Drawer(font, t["width"], t["height"], t["palette"], (r / 255, g / 255, b / 255, a / 255))
        pen = 0
        scale = t["size"] / font.units
        for glyph in t["glyphs"]:
            x = t["x"] + pen * scale
            if not drawer.glyph(glyph, x, t["y"], t["size"]):
                drawer.ops.append(("transform", None, [scale, 0.0, 0.0, -scale, x, t["y"]]))
                drawer.ops.append(("nonzero", t["foreground"], drawer.outline_data(glyph)))
            pen += font.advances[glyph]
        found.append({"name": "color-" + t["name"], "width": t["width"], "height": t["height"],
                      "background": (255, 255, 255, 255), "fills": drawer.ops})
    return found
