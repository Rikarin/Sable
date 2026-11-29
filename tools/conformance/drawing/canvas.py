#!/usr/bin/env python3
"""The golden images of Sable.Drawing's canvas, made from
tests/lib/Sable.Drawing/golden/scenes.txt.

    python3 -I tools/conformance/drawing/canvas.py [--resvg] [--check] [<scene>...]

With no option it renders each scene with the reference renderer below and
writes <scene>.png beside scenes.txt. --resvg renders each with resvg instead
(an SVG of the scene, through the `resvg` on PATH or $RESVG), which is what
#250 asks the canvas to agree with; --check compares the renders with the
PNGs already there and writes nothing, printing the worst pixel of each.

The reference renderer is written apart from Sable's, so that the two are not
wrong the same way: it reads the path data itself, flattens curves to 1/100
of a pixel, draws SVG's arcs on the ellipse itself rather than as cubics, and
finds coverage by 256 scanlines a pixel row, each cut exactly at its
crossings, the fill rule applied to the winding number between crossings.
Its coverage is off the true area by 1/512 at most. Colours are composited as
the canvas does: source-over, premultiplied, in their sRGB encoding, each fill
rounded to 8 bits.

A stroke is drawn as SVG defines it, not as the canvas outlines it: the path
made lines, cut into dashes by length along it, and each scanline cut exactly
by the union of the pieces the stroke is made of (a rectangle for each
segment, a disc for each round join and cap, the miter or bevel polygon for
each other join, a rectangle for each square cap), so that where pieces
overlap they count once.
"""

import math
import os
import pathlib
import shutil
import struct
import subprocess
import sys
import tempfile
import zlib

ROOT = pathlib.Path(__file__).resolve().parents[3]
GOLDEN = ROOT / "tests/lib/Sable.Drawing/golden"
ROWS = 256
FLAT = 0.01


def scenes():
    """Each scene: name, width, height, background, and its fills (rule,
    colour, path data) and strokes (a dictionary of the stroke), in order."""
    found = []
    for line in (GOLDEN / "scenes.txt").read_text().splitlines():
        words = line.split(None, 3)
        if not words or words[0].startswith("#"):
            continue
        if words[0] == "scene":
            name, size = words[1], line.split()
            found.append({"name": name, "width": int(size[2]), "height": int(size[3]),
                          "background": colour(size[4]), "fills": []})
        elif words[0] == "fill":
            found[-1]["fills"].append((words[1], words[2], words[3]))
        elif words[0] == "stroke":
            w = line.split(None, 8)
            found[-1]["fills"].append(("stroke", w[1], {
                "width": float(w[2]), "cap": w[3], "join": w[4], "limit": float(w[5]),
                "dash": [] if w[6] == "-" else [float(v) for v in w[6].split(",")],
                "offset": float(w[7]), "data": w[8]}))
    return found


def colour(text):
    v = int(text[1:], 16)
    return ((v >> 24) & 255, (v >> 16) & 255, (v >> 8) & 255, v & 255)


# Path data, read to contours of points.

def tokens(data):
    i, n = 0, len(data)
    while i < n:
        c = data[i]
        if c in " ,\t\r\n":
            i += 1
        elif c.isalpha() and c not in "eE":
            yield c
            i += 1
        else:
            j = i + 1 if c in "+-" else i
            while j < n and (data[j].isdigit() or data[j] == "."):
                if data[j] == "." and "." in data[i:j]:
                    break
                j += 1
            if j < n and data[j] in "eE":
                j += 1
                if j < n and data[j] in "+-":
                    j += 1
                while j < n and data[j].isdigit():
                    j += 1
            yield float(data[i:j])
            i = j


def contours(data, strokes=False):
    """The path data as closed polygons; or, for `strokes`, as each
    contour's points and whether it is closed, a contour of only a move
    left out."""
    out, poly = [], []
    drew = False
    toks = list(tokens(data))
    i, cmd = 0, None
    cx = cy = sx = sy = 0.0
    last_ctrl = None
    last_cmd = None

    def take(k):
        nonlocal i
        vals = toks[i:i + k]
        i += k
        return vals

    def flush(closed=False):
        nonlocal poly, drew
        if strokes:
            if poly and (drew or closed):
                out.append((poly, closed))
        elif len(poly) > 1:
            out.append(poly)
        poly = []
        drew = False

    while i < len(toks):
        if isinstance(toks[i], str):
            cmd = toks[i]
            i += 1
        elif cmd in "Mm":
            cmd = "L" if cmd == "M" else "l"
        rel = cmd.islower()
        ox, oy = (cx, cy) if rel else (0.0, 0.0)
        up = cmd.upper()
        if up == "M":
            x, y = take(2)
            flush()
            cx, cy = x + ox, y + oy
            sx, sy = cx, cy
            poly = [(cx, cy)]
            last_cmd = up
            continue
        elif up == "Z":
            flush(True)
            cx, cy = sx, sy
            poly = [(cx, cy)]
        elif up in "LHV":
            if up == "L":
                x, y = take(2)
                cx, cy = x + ox, y + oy
            elif up == "H":
                cx = take(1)[0] + ox
            else:
                cy = take(1)[0] + oy
            poly.append((cx, cy))
        elif up in "CS":
            if up == "C":
                x1, y1, x2, y2, x, y = take(6)
                c1 = (x1 + ox, y1 + oy)
            else:
                x2, y2, x, y = take(4)
                c1 = (2 * cx - last_ctrl[0], 2 * cy - last_ctrl[1]) if last_cmd in ("C", "S") else (cx, cy)
            c2 = (x2 + ox, y2 + oy)
            end = (x + ox, y + oy)
            p0 = (cx, cy)
            n = segments(p0, c1, c2, end)
            for k in range(1, n + 1):
                t = k / n
                u = 1 - t
                poly.append((u ** 3 * p0[0] + 3 * u * u * t * c1[0] + 3 * u * t * t * c2[0] + t ** 3 * end[0],
                             u ** 3 * p0[1] + 3 * u * u * t * c1[1] + 3 * u * t * t * c2[1] + t ** 3 * end[1]))
            last_ctrl = c2
            cx, cy = end
        elif up in "QT":
            if up == "Q":
                x1, y1, x, y = take(4)
                c = (x1 + ox, y1 + oy)
            else:
                x, y = take(2)
                c = (2 * cx - last_ctrl[0], 2 * cy - last_ctrl[1]) if last_cmd in ("Q", "T") else (cx, cy)
            end = (x + ox, y + oy)
            p0 = (cx, cy)
            n = segments(p0, c, c, end)
            for k in range(1, n + 1):
                t = k / n
                u = 1 - t
                poly.append((u * u * p0[0] + 2 * u * t * c[0] + t * t * end[0],
                             u * u * p0[1] + 2 * u * t * c[1] + t * t * end[1]))
            last_ctrl = c
            cx, cy = end
        elif up == "A":
            rx, ry, phi, large, sweep, x, y = take(7)
            end = (x + ox, y + oy)
            poly.extend(arc((cx, cy), rx, ry, math.radians(phi), large != 0, sweep != 0, end))
            cx, cy = end
        else:
            sys.exit(f"path data has '{cmd}'")
        if up != "Z":
            drew = True
        last_cmd = up
    flush()
    return out


def segments(p0, c1, c2, p1):
    """Enough lines for a curve to be within FLAT of them."""
    dd = max(math.hypot(p0[0] - 2 * c1[0] + c2[0], p0[1] - 2 * c1[1] + c2[1]),
             math.hypot(c1[0] - 2 * c2[0] + p1[0], c1[1] - 2 * c2[1] + p1[1]))
    return max(1, math.ceil(math.sqrt(0.75 * dd / FLAT)))


def arc(p0, rx, ry, phi, large, sweep, p1):
    """SVG's arc (its implementation notes, F.6.5), as points on the ellipse
    itself."""
    if p0 == p1:
        return []
    rx, ry = abs(rx), abs(ry)
    if rx == 0 or ry == 0:
        return [p1]
    c, s = math.cos(phi), math.sin(phi)
    hx, hy = (p0[0] - p1[0]) / 2, (p0[1] - p1[1]) / 2
    x1, y1 = c * hx + s * hy, -s * hx + c * hy
    lam = x1 * x1 / (rx * rx) + y1 * y1 / (ry * ry)
    if lam > 1:
        rx, ry = rx * math.sqrt(lam), ry * math.sqrt(lam)
    num = rx * rx * ry * ry - rx * rx * y1 * y1 - ry * ry * x1 * x1
    den = rx * rx * y1 * y1 + ry * ry * x1 * x1
    coef = math.sqrt(max(0.0, num / den)) * (-1 if large == sweep else 1)
    cx1, cy1 = coef * rx * y1 / ry, -coef * ry * x1 / rx
    cx = c * cx1 - s * cy1 + (p0[0] + p1[0]) / 2
    cy = s * cx1 + c * cy1 + (p0[1] + p1[1]) / 2
    ux, uy = (x1 - cx1) / rx, (y1 - cy1) / ry
    vx, vy = (-x1 - cx1) / rx, (-y1 - cy1) / ry
    start = math.atan2(uy, ux)
    delta = math.atan2(ux * vy - uy * vx, ux * vx + uy * vy)
    if not sweep and delta > 0:
        delta -= 2 * math.pi
    elif sweep and delta < 0:
        delta += 2 * math.pi
    n = max(4, math.ceil(abs(delta) / (2 * math.acos(max(-1.0, 1 - FLAT / max(rx, ry))))))
    points = []
    for k in range(1, n + 1):
        a = start + delta * k / n
        ex, ey = rx * math.cos(a), ry * math.sin(a)
        points.append((cx + c * ex - s * ey, cy + s * ex + c * ey))
    points[-1] = p1
    return points


# Coverage.

def coverage(polys, rule, width, height):
    """Each pixel's covered fraction: a row is ROWS scanlines, each cut at
    its crossings, the spans the rule fills added to the pixels exactly."""
    edges = []
    for poly in polys:
        for k in range(len(poly)):
            (x0, y0), (x1, y1) = poly[k], poly[(k + 1) % len(poly)]
            if y0 != y1:
                edges.append((x0, y0, x1, y1))
    cover = [[0.0] * width for _ in range(height)]
    for row in range(height):
        line = cover[row]
        for k in range(ROWS):
            y = row + (k + 0.5) / ROWS
            hits = []
            for x0, y0, x1, y1 in edges:
                if (y0 <= y < y1) or (y1 <= y < y0):
                    x = x0 + (y - y0) * (x1 - x0) / (y1 - y0)
                    hits.append((x, 1 if y1 > y0 else -1))
            hits.sort()
            winding = 0
            for j in range(len(hits) - 1):
                winding += hits[j][1]
                inside = winding != 0 if rule == "nonzero" else winding % 2 != 0
                if inside:
                    span(line, hits[j][0], hits[j + 1][0], width, 1 / ROWS)
    return cover


def span(line, a, b, width, weight):
    a, b = max(a, 0.0), min(b, float(width))
    if b <= a:
        return
    ia, ib = int(math.floor(a)), int(math.floor(b))
    if ia == ib:
        line[ia] += (b - a) * weight
        return
    line[ia] += (ia + 1 - a) * weight
    for x in range(ia + 1, min(ib, width)):
        line[x] += weight
    if ib < width:
        line[ib] += (b - ib) * weight


# Strokes.

def distinct(points):
    out = []
    for p in points:
        if not out or math.hypot(p[0] - out[-1][0], p[1] - out[-1][1]) > 1e-9:
            out.append(p)
    return out


def unit(a, b):
    dx, dy = b[0] - a[0], b[1] - a[1]
    n = math.hypot(dx, dy)
    return (dx / n, dy / n) if n > 0 else (1.0, 0.0)


def dashed(points, closed, dash, offset):
    """The contour cut into dashes by length: each an open polyline and the
    direction it starts in; a closed contour whose start and end are in one
    dash has that dash run on across its start; one never cut is itself."""
    if closed:
        points = points + [points[0]]
    if any(d < 0 for d in dash) or sum(dash) <= 0 or math.isinf(sum(dash)):
        dash = []
    if not dash:
        return [(points, closed, unit(points[0], points[1]) if len(points) > 1 else (1.0, 0.0))]
    if len(dash) % 2:
        dash = dash * 2
    total = sum(dash)
    at = [0.0]
    for a, b in zip(points, points[1:]):
        at.append(at[-1] + math.hypot(b[0] - a[0], b[1] - a[1]))
    length = at[-1]

    def point(s):
        for k in range(1, len(points)):
            if s <= at[k] or k == len(points) - 1:
                a, b = points[k - 1], points[k]
                span = at[k] - at[k - 1]
                t = 0 if span == 0 else (s - at[k - 1]) / span
                return (a[0] + (b[0] - a[0]) * t, a[1] + (b[1] - a[1]) * t), unit(a, b)

    def between(s, e):
        line = [point(s)[0]]
        line += [points[k] for k in range(len(points)) if s < at[k] < e]
        line.append(point(e)[0])
        return line

    # The dashes, as lengths along the contour, from where the offset puts
    # the pattern's start.
    phase = offset % total
    start = -phase
    pieces = []
    k = 0
    while start < length:
        end = start + dash[k]
        if k % 2 == 0 and (end > 0 or start == 0):
            pieces.append((max(start, 0.0), min(end, length)))
        start = end
        k = (k + 1) % len(dash)
    if closed and len(pieces) == 1 and pieces[0] == (0.0, length):
        return [(points[:-1], True, unit(points[0], points[1]))]
    out = []
    for s, e in pieces:
        out.append((between(s, e), False, point(s)[1]))
    if closed and len(pieces) > 1 and pieces[0][0] == 0.0 and pieces[-1][1] == length:
        first = out.pop(0)
        last = out.pop()
        out.append((last[0] + first[0][1:], False, last[2]))
    return out


def stroke_pieces(points, closed, facing, stroke, h):
    """The pieces of the stroke of one contour: ("poly", points) for convex
    polygons and ("disc", centre) for discs of radius h."""
    pieces = []
    cap, join = stroke["cap"], stroke["join"]
    points = distinct(points)
    if closed and len(points) > 1 and points[0] == points[-1]:
        points = points[:-1]
    if len(points) == 1:
        c = points[0]
        if cap == "round":
            pieces.append(("disc", c))
        elif cap == "square":
            dx, dy = facing
            nx, ny = -dy, dx
            pieces.append(("poly", [(c[0] + (dx + nx) * h, c[1] + (dy + ny) * h), (c[0] + (dx - nx) * h, c[1] + (dy - ny) * h),
                                    (c[0] - (dx + nx) * h, c[1] - (dy + ny) * h), (c[0] - (dx - nx) * h, c[1] - (dy - ny) * h)]))
        return pieces
    n = len(points)
    segs = list(zip(points, points[1:] + [points[0]])) if closed else list(zip(points, points[1:]))
    for a, b in segs:
        dx, dy = unit(a, b)
        nx, ny = -dy * h, dx * h
        pieces.append(("poly", [(a[0] + nx, a[1] + ny), (b[0] + nx, b[1] + ny), (b[0] - nx, b[1] - ny), (a[0] - nx, a[1] - ny)]))
    corners = range(n) if closed else range(1, n - 1)
    for i in corners:
        c = points[i]
        u = unit(points[i - 1], c)
        v = unit(c, points[(i + 1) % n])
        if abs(u[0] * v[1] - u[1] * v[0]) < 1e-9 and u[0] * v[0] + u[1] * v[1] > 0:
            continue
        if join == "round":
            pieces.append(("disc", c))
            continue
        # The outer normals: away from where the contour turns.
        na = (-u[1], u[0])
        if na[0] * v[0] + na[1] * v[1] > 0:
            na = (-na[0], -na[1])
        nb = (-v[1], v[0])
        if nb[0] * u[0] + nb[1] * u[1] < 0:
            nb = (-nb[0], -nb[1])
        pa = (c[0] + na[0] * h, c[1] + na[1] * h)
        pb = (c[0] + nb[0] * h, c[1] + nb[1] * h)
        interior = math.acos(max(-1.0, min(1.0, -(u[0] * v[0] + u[1] * v[1]))))
        ratio = 1 / math.sin(interior / 2) if interior > 1e-9 else math.inf
        if join == "miter" and ratio <= stroke["limit"]:
            mx, my = na[0] + nb[0], na[1] + nb[1]
            m = math.hypot(mx, my)
            tip = (c[0] + mx / m * h * ratio, c[1] + my / m * h * ratio)
            pieces.append(("poly", [c, pa, tip, pb]))
        else:
            pieces.append(("poly", [c, pa, pb]))
    if not closed:
        for c, d in ((points[-1], unit(points[-2], points[-1])), (points[0], unit(points[1], points[0]))):
            if cap == "round":
                pieces.append(("disc", c))
            elif cap == "square":
                nx, ny = -d[1] * h, d[0] * h
                ex, ey = d[0] * h, d[1] * h
                pieces.append(("poly", [(c[0] + nx, c[1] + ny), (c[0] + nx + ex, c[1] + ny + ey), (c[0] - nx + ex, c[1] - ny + ey), (c[0] - nx, c[1] - ny)]))
    return pieces


def stroke_coverage(stroke, width, height):
    """Each pixel's covered fraction of the stroke: a row is ROWS scanlines,
    each cut by every piece, the union of the cuts added exactly. A stroke
    narrower than a pixel is drawn a pixel wide; its alpha says how faint."""
    h = max(stroke["width"], 1.0) / 2
    pieces = []
    for points, closed in contours(stroke["data"], strokes=True):
        for line, shut, facing in dashed(points, closed, stroke["dash"], stroke["offset"]):
            pieces += stroke_pieces(line, shut, facing, stroke, h)
    bounded = []
    for kind, shape in pieces:
        if kind == "disc":
            bounded.append((shape[1] - h, shape[1] + h, kind, shape))
        else:
            ys = [p[1] for p in shape]
            bounded.append((min(ys), max(ys), kind, shape))
    cover = [[0.0] * width for _ in range(height)]
    for row in range(height):
        line = cover[row]
        near = [b for b in bounded if b[0] < row + 1 and b[1] > row]
        if not near:
            continue
        for k in range(ROWS):
            y = row + (k + 0.5) / ROWS
            cuts = []
            for y0, y1, kind, shape in near:
                if not (y0 <= y <= y1):
                    continue
                if kind == "disc":
                    d = h * h - (y - shape[1]) ** 2
                    if d > 0:
                        r = math.sqrt(d)
                        cuts.append((shape[0] - r, shape[0] + r))
                else:
                    xs = []
                    for j in range(len(shape)):
                        (ax, ay), (bx, by) = shape[j], shape[(j + 1) % len(shape)]
                        if (ay <= y < by) or (by <= y < ay):
                            xs.append(ax + (y - ay) * (bx - ax) / (by - ay))
                    if len(xs) >= 2:
                        cuts.append((min(xs), max(xs)))
            cuts.sort()
            run = None
            for a, b in cuts:
                if run and a <= run[1]:
                    run[1] = max(run[1], b)
                else:
                    if run:
                        span(line, run[0], run[1], width, 1 / ROWS)
                    run = [a, b]
            if run:
                span(line, run[0], run[1], width, 1 / ROWS)
    return cover


def render(scene):
    """The scene's pixels, premultiplied 8-bit, as the canvas composites."""
    w, h = scene["width"], scene["height"]
    bg = premultiply(scene["background"])
    pixels = [list(bg) for _ in range(w * h)]
    for rule, text, data in scene["fills"]:
        if rule == "stroke":
            r, g, b, a = colour(text)
            faint = min(1.0, data["width"])
            src = premultiply((r, g, b, int(a * faint + 0.5)))
            cover = stroke_coverage(data, w, h) if data["width"] > 0 else [[0.0] * w for _ in range(h)]
        else:
            src = premultiply(colour(text))
            cover = coverage(contours(data), rule, w, h)
        for y in range(h):
            for x in range(w):
                c = min(1.0, cover[y][x])
                if c <= 0:
                    continue
                d = pixels[y * w + x]
                keep = 1 - src[3] / 255 * c
                pixels[y * w + x] = [min(255, int(src[i] * c + d[i] * keep + 0.5)) for i in range(4)]
    return pixels


def premultiply(rgba):
    r, g, b, a = rgba
    return (int(r * a / 255 + 0.5), int(g * a / 255 + 0.5), int(b * a / 255 + 0.5), a)


def straight(p):
    r, g, b, a = p
    if a == 0:
        return (0, 0, 0, 0)
    return tuple(min(255, int(v * 255 / a + 0.5)) for v in (r, g, b)) + (a,)


# PNG, RGBA 8-bit only.

def write_png(path, width, height, pixels):
    raw = bytearray()
    for y in range(height):
        raw.append(0)
        for x in range(width):
            raw.extend(straight(pixels[y * width + x]))
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    head = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", head) + chunk(b"IDAT", zlib.compress(bytes(raw), 9)) + chunk(b"IEND", b""))


def read_png(path):
    """An RGBA 8-bit PNG without interlacing, as resvg and this script write
    them, premultiplied."""
    data = path.read_bytes()
    at, idat, width, height = 8, b"", 0, 0
    while at < len(data):
        n, kind = struct.unpack(">I4s", data[at:at + 8])
        body = data[at + 8:at + 8 + n]
        if kind == b"IHDR":
            width, height, depth, kind_, _, _, interlace = struct.unpack(">IIBBBBB", body)
            if depth != 8 or kind_ != 6 or interlace:
                sys.exit(f"{path}: only RGBA 8-bit PNGs without interlacing are read")
        elif kind == b"IDAT":
            idat += body
        at += 12 + n
    raw = zlib.decompress(idat)
    stride = width * 4
    rows, prev = [], bytearray(stride)
    for y in range(height):
        f = raw[y * (stride + 1)]
        line = bytearray(raw[y * (stride + 1) + 1:(y + 1) * (stride + 1)])
        for i in range(stride):
            a = line[i - 4] if i >= 4 else 0
            b = prev[i]
            c = prev[i - 4] if i >= 4 else 0
            p = {0: 0, 1: a, 2: b, 3: (a + b) // 2, 4: paeth(a, b, c)}[f]
            line[i] = (line[i] + p) & 255
        rows.append(line)
        prev = line
    pixels = []
    for line in rows:
        for x in range(width):
            pixels.append(list(premultiply(tuple(line[x * 4:x * 4 + 4]))))
    return width, height, pixels


def paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    return a if pa <= pb and pa <= pc else (b if pb <= pc else c)


# resvg.

def svg(scene):
    w, h = scene["width"], scene["height"]
    r, g, b, a = scene["background"]
    parts = [f'<svg xmlns="http://www.w3.org/2000/svg" width="{w}" height="{h}" viewBox="0 0 {w} {h}">']
    if a:
        parts.append(f'<rect width="{w}" height="{h}" fill="#{r:02x}{g:02x}{b:02x}" fill-opacity="{a / 255}"/>')
    for rule, text, data in scene["fills"]:
        r, g, b, a = colour(text)
        if rule == "stroke":
            dash = ",".join(str(v) for v in data["dash"]) or "none"
            parts.append(f'<path fill="none" stroke="#{r:02x}{g:02x}{b:02x}" stroke-opacity="{a / 255}" stroke-width="{data["width"]}" '
                         f'stroke-linecap="{data["cap"]}" stroke-linejoin="{data["join"]}" stroke-miterlimit="{data["limit"]}" '
                         f'stroke-dasharray="{dash}" stroke-dashoffset="{data["offset"]}" d="{data["data"]}"/>')
            continue
        parts.append(f'<path fill-rule="{rule}" fill="#{r:02x}{g:02x}{b:02x}" fill-opacity="{a / 255}" d="{data}"/>')
    parts.append("</svg>")
    return "\n".join(parts)


def resvg(scene, scratch):
    tool = os.environ.get("RESVG") or shutil.which("resvg")
    if not tool:
        sys.exit("resvg is not installed (or set RESVG)")
    source = scratch / (scene["name"] + ".svg")
    target = scratch / (scene["name"] + ".png")
    source.write_text(svg(scene))
    subprocess.run([tool, str(source), str(target)], check=True)
    return read_png(target)[2]


def worst(a, b, width):
    best = (0, 0, 0, None, None)
    for i, (p, q) in enumerate(zip(a, b)):
        d = max(abs(p[k] - q[k]) for k in range(4))
        if d > best[0]:
            best = (d, i % width, i // width, p, q)
    return best


def main(args):
    use_resvg = "--resvg" in args
    check = "--check" in args
    names = [a for a in args if not a.startswith("--")]
    failed = 0
    with tempfile.TemporaryDirectory(prefix="sable-canvas-") as scratch:
        for scene in scenes():
            if names and scene["name"] not in names:
                continue
            pixels = resvg(scene, pathlib.Path(scratch)) if use_resvg else render(scene)
            target = GOLDEN / (scene["name"] + ".png")
            if check:
                _, _, golden = read_png(target)
                d, x, y, p, q = worst(pixels, golden, scene["width"])
                print(f"{scene['name']}: worst {d} at ({x}, {y}): render {p}, golden {q}" if d else f"{scene['name']}: same")
                failed += d > 2
            else:
                write_png(target, scene["width"], scene["height"], pixels)
                print(f"wrote {target.relative_to(ROOT)}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
