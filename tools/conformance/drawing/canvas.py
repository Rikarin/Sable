#!/usr/bin/env python3
"""The golden images of Sable.Drawing's canvas, made from
tests/lib/Sable.Drawing/golden/scenes.txt, golden/text.txt and
golden/color.txt (color glyphs, by color.py).

    python3 -I tools/conformance/drawing/canvas.py [--resvg] [--check] [<scene>...]

With no option it renders each scene with the reference renderer below and
writes <scene>.png beside scenes.txt; a line of text.txt is the scene
text-<name>, its glyphs laid out by font.py as path data. --resvg renders
each scene SVG can say with resvg instead (an SVG of the scene, through the
`resvg` on PATH or $RESVG), which is what #250 asks the canvas to agree
with, to golden/resvg/<scene>.png; CanvasTests and FontTests compare the
canvas with both. --check compares the renders with the PNGs already there
and writes nothing, printing the worst pixel of each (with --resvg, and how
far resvg's render is from the reference's), and fails where one is more
than 2 from its PNG.

The reference renderer is written apart from Sable's, so that the two are not
wrong the same way: it reads the path data itself, flattens curves to 1/100
of a pixel, draws SVG's arcs on the ellipse itself rather than as cubics, and
finds coverage by 256 scanlines a pixel row, each cut exactly at its
crossings, the fill rule applied to the winding number between crossings.
Its coverage is off the true area by 1/512 at most. Colors are composited as
the canvas does: source-over, premultiplied, in their sRGB encoding, each fill
rounded to 8 bits.

A stroke is drawn as SVG defines it, not as the canvas outlines it: the path
made lines, cut into dashes by length along it, and each scanline cut exactly
by the union of the pieces the stroke is made of (a rectangle for each
segment, a disc for each round join and cap, the miter or bevel polygon for
each other join, a rectangle for each square cap), so that where pieces
overlap they count once.

A paint is found at each pixel's center, in double precision, from its own
definition: a linear gradient's projection, the largest root of a two-point
conical gradient's quadratic whose radius is not negative, a conic one's
angle, an image's texel or the four nearest weighted; stops interpolated
premultiplied, spread padded, repeated or reflected. A clip is the product
of its paths' exact coverages; a blend mode is W3C Compositing Level 1's
formula on the premultiplied colors, taken as much of the way from what
was there as the pixel is covered; a layer is its own image, composited
with its opacity through the clip there is at its end, what is drawn on it
through the clips made since it began alone.

The SVG of a scene says what the canvas does in SVG 2's terms: a fill or a
stroke is a <path>, its transform the canvas's at the time; a gradient is a
linearGradient or radialGradient (cx, cy, r, fx, fy, fr) in user space,
with its spreadMethod and gradientTransform, its stops cut in 64 between
two of different alpha, as SVG interpolates them unpremultiplied and the
canvas premultiplied; an image pattern is an <image> of its texels, spread
as the canvas spreads them over all the canvas covers, through the
pattern's transform, clipped by the path, its image-rendering optimizeSpeed
(nearest) or smooth (bilinear); a clip is a clipPath of the path, each
fill or stroke inside a group clipped by each clip there is; a blend mode is
a mix-blend-mode on the outermost of those groups; a layer is a group with
its opacity, isolated, clipped and blended as a fill is. What SVG cannot
say is left to the reference renderer, and the script says why of each:

  - a conic gradient (paint-conic): SVG has none;
  - Porter-Duff operators other than source-over (blend-porter-duff, and
    layer-nested's destination-out layer): SVG puts an element on what is
    under it source-over or by a mix-blend-mode; its operators are
    feComposite's, between a filter's own inputs;
  - a stroke wider than its circle (stroke-thick): SVG's stroke is every
    point within half its width of the path, but resvg leaves a hole at the
    circle's center, where the inner side of the stroke turns back on
    itself.

resvg's coverage is not exact: it finds an edge pixel's from 4 supersampled
scanlines a row, cut at quarter pixels, and flattens curves more coarsely,
so that its edge pixels are up to 54 of 255 from the reference's (the
others within 3), which DrawingSupport's tolerance for it allows.
"""

import argparse
import base64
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
    """Each scene: name, width, height, background, and what it draws, in
    order: fills (rule, paint, path data), strokes (a dictionary of the
    stroke), and the canvas's clips, saves, restores, transforms, blend
    modes and layers."""
    found = []
    for line in (GOLDEN / "scenes.txt").read_text(encoding="utf-8").splitlines():
        words = line.split(None, 3)
        if not words or words[0].startswith("#"):
            continue
        ops = found[-1]["fills"] if found else None
        if words[0] == "scene":
            name, size = words[1], line.split()
            found.append({"name": name, "width": int(size[2]), "height": int(size[3]),
                          "background": color(size[4]), "fills": []})
        elif words[0] == "fill":
            ops.append((words[1], words[2], words[3]))
        elif words[0] == "stroke":
            w = line.split(None, 8)
            ops.append(("stroke", w[1], {
                "width": float(w[2]), "cap": w[3], "join": w[4], "limit": float(w[5]),
                "dash": [] if w[6] == "-" else [float(v) for v in w[6].split(",")],
                "offset": float(w[7]), "data": w[8]}))
        elif words[0] == "clip":
            w = line.split(None, 2)
            ops.append(("clip", w[1], w[2]))
        elif words[0] in ("save", "restore", "end"):
            ops.append((words[0], None, None))
        elif words[0] == "transform":
            ops.append(("transform", None, [float(v) for v in words[1].split(",")]))
        elif words[0] == "blend":
            ops.append(("blend", words[1], None))
        elif words[0] == "layer":
            ops.append(("layer", words[2], float(words[1])))
        else:
            sys.exit(f"scenes.txt: '{words[0]}'")
    return found


def color(text):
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
    polygons and ("disc", center) for discs of radius h."""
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


# Paints: each a function from a point of the device to a color,
# premultiplied, from 0 to 1, or an 8-bit color for a solid one.

IDENTITY = [1.0, 0.0, 0.0, 1.0, 0.0, 0.0]


def multiply(a, b):
    """The transform that is a, then b: row vectors, as Matrix3x2 and SVG's
    matrix(a b c d e f) are."""
    return [a[0] * b[0] + a[1] * b[2], a[0] * b[1] + a[1] * b[3],
            a[2] * b[0] + a[3] * b[2], a[2] * b[1] + a[3] * b[3],
            a[4] * b[0] + a[5] * b[2] + b[4], a[4] * b[1] + a[5] * b[3] + b[5]]


def invert(m):
    d = m[0] * m[3] - m[1] * m[2]
    if d == 0:
        return None
    return [m[3] / d, -m[1] / d, -m[2] / d, m[0] / d,
            (m[2] * m[5] - m[4] * m[3]) / d, (m[4] * m[1] - m[0] * m[5]) / d]


def apply(m, x, y):
    return (x * m[0] + y * m[2] + m[4], x * m[1] + y * m[3] + m[5])


def spread(kind, t):
    if kind == "pad":
        return min(1.0, max(0.0, t))
    if kind == "repeat":
        return t - math.floor(t)
    m = t % 2.0
    return 2 - m if m > 1 else m


def stops_of(text):
    """The stops, offset:color by commas, their offsets made each within 0
    to 1 and no less than the one before, colors premultiplied."""
    out, last = [], 0.0
    for item in text.split(","):
        at, c = item.split(":")
        at = max(last, min(1.0, max(0.0, float(at))))
        last = at
        r, g, b, a = (v / 255 for v in color(c))
        out.append((at, (r * a, g * a, b * a, a)))
    return out


def at_stops(stops, t):
    if t <= stops[0][0]:
        return stops[0][1]
    if t >= stops[-1][0]:
        return stops[-1][1]
    for (a, ca), (b, cb) in zip(stops, stops[1:]):
        if a <= t < b:
            f = (t - a) / (b - a)
            return tuple(ca[k] + (cb[k] - ca[k]) * f for k in range(4))
    return stops[-1][1]


def paint(text, device):
    """The paint of the scene's text, its coordinates moved to the device by
    `device`: a function of a device point; or a solid color, 8-bit. A
    paint color.py makes is a function of `device` already."""
    if callable(text):
        return text(device)
    if text.startswith("#"):
        return color(text)
    parts = text.split("|")
    kind = parts[0]
    if kind == "pattern":
        w, h = (int(v) for v in parts[1].split(","))
        texels = [premultiply(color("#" + v)) for v in parts[2].split(",")]
        filt = parts[3]
        sx, sy = parts[4].split(",")
        local = [float(v) for v in parts[5].split(",")] if len(parts) > 5 else IDENTITY
    else:
        g = [float(v) for v in parts[1].split(",")]
        mode = parts[2]
        stops = stops_of(parts[3])
        local = [float(v) for v in parts[4].split(",")] if len(parts) > 4 else IDENTITY
    back = invert(multiply(local, device))
    if back is None:
        return lambda x, y: (0.0, 0.0, 0.0, 0.0)

    if kind == "linear":
        x0, y0, x1, y1 = g
        dx, dy = x1 - x0, y1 - y0
        n = dx * dx + dy * dy

        def at(x, y):
            u, v = apply(back, x, y)
            if n == 0:
                return stops[-1][1]
            return at_stops(stops, spread(mode, ((u - x0) * dx + (v - y0) * dy) / n))
        return at
    if kind == "radial":
        cx, cy, r, fx, fy, fr = g

        def at(x, y):
            # The largest t for which (u, v) is on the circle t of the way
            # from the focal circle to the outer one, its radius not negative.
            u, v = apply(back, x, y)
            ex, ey, dr = cx - fx, cy - fy, r - fr
            px, py = u - fx, v - fy
            a = ex * ex + ey * ey - dr * dr
            b = px * ex + py * ey + fr * dr
            c = px * px + py * py - fr * fr
            ts = []
            if abs(a) < 1e-12:
                if b != 0:
                    ts = [c / (2 * b)]
            else:
                d = b * b - a * c
                if d >= 0:
                    ts = sorted([(b + math.sqrt(d)) / a, (b - math.sqrt(d)) / a], reverse=True)
            for t in ts:
                if fr + t * dr >= 0:
                    return at_stops(stops, spread(mode, t))
            return (0.0, 0.0, 0.0, 0.0)
        return at
    if kind == "conic":
        cx, cy, start, end = g

        def at(x, y):
            u, v = apply(back, x, y)
            angle = (math.degrees(math.atan2(v - cy, u - cx)) - start) % 360.0
            return at_stops(stops, spread(mode, angle / (end - start)))
        return at

    def wrap(i, n, how):
        if how == "pad":
            return min(n - 1, max(0, i))
        if how == "repeat":
            return i % n
        m = i % (2 * n)
        return m if m < n else 2 * n - 1 - m

    def texel(i, j):
        return [v / 255 for v in texels[wrap(j, h, sy) * w + wrap(i, w, sx)]]

    def at(x, y):
        u, v = apply(back, x, y)
        if filt == "nearest":
            return texel(math.floor(u), math.floor(v))
        u, v = u - 0.5, v - 0.5
        i, j = math.floor(u), math.floor(v)
        fx, fy = u - i, v - j
        q = [texel(i, j), texel(i + 1, j), texel(i, j + 1), texel(i + 1, j + 1)]
        wt = [(1 - fx) * (1 - fy), fx * (1 - fy), (1 - fx) * fy, fx * fy]
        return tuple(sum(q[k][c] * wt[k] for k in range(4)) for c in range(4))
    return at


# Blending, as W3C Compositing and Blending Level 1 defines it.

PORTER_DUFF = {
    "clear": lambda sa, da: (0, 0), "copy": lambda sa, da: (1, 0), "destination": lambda sa, da: (0, 1),
    "source-over": lambda sa, da: (1, 1 - sa), "destination-over": lambda sa, da: (1 - da, 1),
    "source-in": lambda sa, da: (da, 0), "destination-in": lambda sa, da: (0, sa),
    "source-out": lambda sa, da: (1 - da, 0), "destination-out": lambda sa, da: (0, 1 - sa),
    "source-atop": lambda sa, da: (da, 1 - sa), "destination-atop": lambda sa, da: (1 - da, sa),
    "xor": lambda sa, da: (1 - da, 1 - sa), "lighter": lambda sa, da: (1, 1),
}


def hard_light(cb, cs):
    return cb * 2 * cs if cs <= 0.5 else cb + (2 * cs - 1) - cb * (2 * cs - 1)


def soft_light(cb, cs):
    if cs <= 0.5:
        return cb - (1 - 2 * cs) * cb * (1 - cb)
    d = ((16 * cb - 12) * cb + 4) * cb if cb <= 0.25 else math.sqrt(cb)
    return cb + (2 * cs - 1) * (d - cb)


SEPARABLE = {
    "multiply": lambda cb, cs: cb * cs,
    "screen": lambda cb, cs: cb + cs - cb * cs,
    "overlay": lambda cb, cs: hard_light(cs, cb),
    "darken": min,
    "lighten": max,
    "color-dodge": lambda cb, cs: 0 if cb == 0 else (1 if cs >= 1 else min(1, cb / (1 - cs))),
    "color-burn": lambda cb, cs: 1 if cb >= 1 else (0 if cs <= 0 else 1 - min(1, (1 - cb) / cs)),
    "hard-light": hard_light,
    "soft-light": soft_light,
    "difference": lambda cb, cs: abs(cb - cs),
    "exclusion": lambda cb, cs: cb + cs - 2 * cb * cs,
}


def lum(c):
    return 0.3 * c[0] + 0.59 * c[1] + 0.11 * c[2]


def set_lum(c, l):
    d = l - lum(c)
    c = [v + d for v in c]
    l, n, x = lum(c), min(c), max(c)
    if n < 0:
        c = [l + (v - l) * l / (l - n) for v in c]
    if x > 1:
        c = [l + (v - l) * (1 - l) / (x - l) for v in c]
    return c


def sat(c):
    return max(c) - min(c)


def set_sat(c, s):
    n, x = min(c), max(c)
    return [(v - n) * s / (x - n) for v in c] if x > n else [0.0, 0.0, 0.0]


NON_SEPARABLE = {
    "hue": lambda cb, cs: set_lum(set_sat(cs, sat(cb)), lum(cb)),
    "saturation": lambda cb, cs: set_lum(set_sat(cb, sat(cs)), lum(cb)),
    "color": lambda cb, cs: set_lum(cs, lum(cb)),
    "luminosity": lambda cb, cs: set_lum(cb, lum(cs)),
}


def blend(mode, s, d):
    """The source onto the destination, both premultiplied from 0 to 1."""
    sa, da = s[3], d[3]
    if mode in NON_SEPARABLE:
        b = NON_SEPARABLE[mode]([d[k] / da for k in range(3)], [s[k] / sa for k in range(3)]) if sa > 0 and da > 0 else [0, 0, 0]
        return [s[k] * (1 - da) + d[k] * (1 - sa) + sa * da * b[k] for k in range(3)] + [sa + da * (1 - sa)]
    if mode in SEPARABLE:
        f = SEPARABLE[mode]
        out = [s[k] * (1 - da) + d[k] * (1 - sa) + (sa * da * f(d[k] / da, s[k] / sa) if sa > 0 and da > 0 else 0) for k in range(3)]
        return out + [sa + da * (1 - sa)]
    fa, fb = PORTER_DUFF[mode](sa, da)
    return [s[k] * fa + d[k] * fb for k in range(4)]


def put(pixels, i, src, c, mode):
    """The 8-bit source onto pixel i, through coverage c, by the mode: that
    much of the way from what is there to the blend."""
    d = pixels[i]
    if mode == "source-over":
        keep = 1 - src[3] / 255 * c
        pixels[i] = [min(255, int(src[k] * c + d[k] * keep + 0.5)) for k in range(4)]
        return
    r = blend(mode, [v / 255 for v in src], [v / 255 for v in d])
    pixels[i] = [min(255, max(0, int((d[k] / 255 + (r[k] - d[k] / 255) * c) * 255 + 0.5))) for k in range(4)]


def moved(polys, m):
    return [[apply(m, x, y) for x, y in poly] for poly in polys]


def render(scene):
    """The scene's pixels, premultiplied 8-bit, as the canvas composites."""
    w, h = scene["width"], scene["height"]
    bg = premultiply(scene["background"])
    pixels = [list(bg) for _ in range(w * h)]
    state = {"transform": IDENTITY, "clip": None, "blend": "source-over"}
    saved, layers = [], []
    for rule, text, data in scene["fills"]:
        if rule == "save":
            saved.append(dict(state))
            continue
        if rule == "restore":
            if len(saved) > (layers[-1][3] if layers else 0):
                state = saved.pop()
            continue
        if rule == "transform":
            state["transform"] = data
            continue
        if rule == "blend":
            state["blend"] = text
            continue
        if rule == "clip":
            cover = coverage(moved(contours(data), state["transform"]), text, w, h)
            old = state["clip"]
            state["clip"] = [[min(1.0, cover[y][x]) * (old[y][x] if old else 1) for x in range(w)] for y in range(h)]
            continue
        if rule == "layer":
            saved.append(dict(state))
            layers.append((pixels, data, text, len(saved)))
            # The layer goes through the clip once, as it ends.
            state["clip"] = None
            pixels = [[0, 0, 0, 0] for _ in range(w * h)]
            continue
        if rule == "end":
            under, opacity, mode, depth = layers.pop()
            while len(saved) >= depth:
                state = saved.pop()
            top, pixels = pixels, under
            for y in range(h):
                for x in range(w):
                    c = state["clip"][y][x] if state["clip"] else 1.0
                    if c <= 0:
                        continue
                    src = [v * opacity for v in top[y * w + x]]
                    if mode == "source-over" and src[3] == 0:
                        continue
                    put(pixels, y * w + x, src, c, mode)
            continue
        faint = 1.0
        if rule == "stroke":
            if state["transform"] != IDENTITY:
                sys.exit("the reference strokes only without a transform")
            faint = min(1.0, data["width"])
            cover = stroke_coverage(data, w, h) if data["width"] > 0 else [[0.0] * w for _ in range(h)]
        else:
            cover = coverage(moved(contours(data), state["transform"]), rule, w, h)
        shade = paint(text, state["transform"])
        if isinstance(shade, tuple):
            r, g, b, a = shade
            solid = premultiply((r, g, b, int(a * faint + 0.5)))
            shade = None
        for y in range(h):
            for x in range(w):
                c = min(1.0, cover[y][x])
                if state["clip"]:
                    c *= state["clip"][y][x]
                if c <= 0:
                    continue
                if shade is None:
                    src = solid
                else:
                    src = [min(255, max(0, int(v * faint * 255 + 0.5))) for v in shade(x + 0.5, y + 0.5)]
                put(pixels, y * w + x, src, c, state["blend"])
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
    path.write_bytes(png_bytes(width, height, pixels))


def png_bytes(width, height, pixels):
    raw = bytearray()
    for y in range(height):
        raw.append(0)
        for x in range(width):
            raw.extend(straight(pixels[y * width + x]))
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    head = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", head) + chunk(b"IDAT", zlib.compress(bytes(raw), 9)) + chunk(b"IEND", b""))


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

class Unsaid(Exception):
    """What SVG cannot say of a scene, and why."""


def matrix_text(m):
    return "matrix(" + " ".join(repr(float(v)) for v in m) + ")"


def hex_rgb(rgb):
    return "#" + "".join(f"{min(255, max(0, int(v * 255 + 0.5))):02x}" for v in rgb)


def svg_stops(text):
    """The stops as SVG's, which it interpolates unpremultiplied: where
    two stops' alphas differ, the span between is cut in 64, each cut's
    color the canvas's premultiplied interpolation made straight, so that
    SVG's interpolation between cuts so near is the canvas's within a
    256th; a transparent stop is given its neighbors' colors, once for
    each side, so that its color mixes with nothing."""
    stops = stops_of(text)
    points = []
    for (a, ca), (b, cb) in zip(stops, stops[1:]):
        n = 1 if ca[3] == cb[3] or b == a else 64
        for k in range(n):
            f = k / n
            points.append((a + (b - a) * f, tuple(ca[i] + (cb[i] - ca[i]) * f for i in range(4))))
    points.append(stops[-1])
    out = []
    for k, (at, c) in enumerate(points):
        if c[3] > 0:
            out.append((at, tuple(v / c[3] for v in c[:3]), c[3]))
            continue
        sides = [points[j][1] for j in (k - 1, k + 1) if 0 <= j < len(points) and points[j][1][3] > 0]
        for side in sides or [c]:
            out.append((at, tuple(v / side[3] for v in side[:3]) if side[3] > 0 else (0, 0, 0), 0.0))
    return "".join(f'<stop offset="{at!r}" stop-color="{hex_rgb(rgb)}" stop-opacity="{a!r}"/>' for at, rgb, a in out)


class Svg:
    """A scene as SVG 2, as resvg reads it."""

    def __init__(self, scene):
        self.scene = scene
        self.defs = []

    def ident(self):
        return f"d{len(self.defs)}"

    def paint(self, text):
        """The fill or stroke attribute's value of a color or a gradient,
        and its opacity."""
        if text.startswith("#"):
            r, g, b, a = color(text)
            return f'"{hex_rgb((r / 255, g / 255, b / 255))}"', a / 255
        parts = text.split("|")
        kind = parts[0]
        name = self.ident()
        if kind in ("linear", "radial"):
            g = [float(v) for v in parts[1].split(",")]
            local = matrix_text([float(v) for v in parts[4].split(",")]) if len(parts) > 4 else None
            common = f'id="{name}" gradientUnits="userSpaceOnUse" spreadMethod="{parts[2]}"' + (f' gradientTransform="{local}"' if local else "")
            if kind == "linear":
                head = f'<linearGradient {common} x1="{g[0]!r}" y1="{g[1]!r}" x2="{g[2]!r}" y2="{g[3]!r}">'
                self.defs.append(head + svg_stops(parts[3]) + "</linearGradient>")
            else:
                cx, cy, r, fx, fy, fr = g
                head = f'<radialGradient {common} cx="{cx!r}" cy="{cy!r}" r="{r!r}" fx="{fx!r}" fy="{fy!r}" fr="{fr!r}">'
                self.defs.append(head + svg_stops(parts[3]) + "</radialGradient>")
            return f'"url(#{name})"', 1.0
        if kind == "conic":
            raise Unsaid("a conic gradient: SVG has none")
        sys.exit(f"a paint of '{kind}'")

    def pattern(self, text, device, rule, data):
        """A pattern as an image of its texels, spread as the canvas spreads
        them across all the canvas covers, moved by the pattern's transform
        and clipped by the path."""
        parts = text.split("|")
        w, h = (int(v) for v in parts[1].split(","))
        texels = [color("#" + v) for v in parts[2].split(",")]
        sx, sy = parts[4].split(",")
        local = [float(v) for v in parts[5].split(",")] if len(parts) > 5 else IDENTITY
        m = multiply(local, device)
        back = invert(m)
        if back is None:
            return ""
        corners = [apply(back, x, y) for x in (0, self.scene["width"]) for y in (0, self.scene["height"])]
        i0 = math.floor(min(p[0] for p in corners)) - 2
        i1 = math.ceil(max(p[0] for p in corners)) + 2
        j0 = math.floor(min(p[1] for p in corners)) - 2
        j1 = math.ceil(max(p[1] for p in corners)) + 2

        def wrap(i, n, how):
            if how == "pad":
                return min(n - 1, max(0, i))
            if how == "repeat":
                return i % n
            k = i % (2 * n)
            return k if k < n else 2 * n - 1 - k
        pixels = [premultiply(texels[wrap(j, h, sy) * w + wrap(i, w, sx)]) for j in range(j0, j1) for i in range(i0, i1)]
        png = base64.b64encode(png_bytes(i1 - i0, j1 - j0, pixels)).decode()
        clip = self.ident()
        self.defs.append(f'<clipPath id="{clip}" clipPathUnits="userSpaceOnUse"><path transform="{matrix_text(device)}" clip-rule="{rule}" d="{data}"/></clipPath>')
        smooth = "optimizeSpeed" if parts[3] == "nearest" else "smooth"
        return (f'<g clip-path="url(#{clip})"><image transform="{matrix_text(m)}" x="{i0}" y="{j0}" width="{i1 - i0}" height="{j1 - j0}" '
                f'preserveAspectRatio="none" style="image-rendering:{smooth}" href="data:image/png;base64,{png}"/></g>')

    def document(self):
        scene = self.scene
        w, h = scene["width"], scene["height"]
        state = {"transform": IDENTITY, "clips": [], "blend": "source-over"}
        saved, layers = [], []
        out = []
        r, g, b, a = scene["background"]
        if a:
            out.append(f'<rect width="{w}" height="{h}" fill="{hex_rgb((r / 255, g / 255, b / 255))}" fill-opacity="{a / 255!r}"/>')

        def place(element, clips, mode):
            for clip in reversed(clips):
                element = f'<g clip-path="url(#{clip})">{element}</g>'
            if mode != "source-over":
                element = f'<g style="mix-blend-mode:{mode}">{element}</g>'
            return element

        def mode_of(mode):
            if mode != "source-over" and mode not in SEPARABLE:
                raise Unsaid(f"the blend mode {mode}: SVG puts an element on what is under it source-over or by a "
                             "mix-blend-mode; its other Porter-Duff operators are feComposite's, between a filter's own "
                             "inputs, which do not include what was drawn before")
            return mode

        for rule, text, data in scene["fills"]:
            if rule == "save":
                saved.append(dict(state, clips=list(state["clips"])))
            elif rule == "restore":
                if len(saved) > (layers[-1][3] if layers else 0):
                    state = saved.pop()
            elif rule == "transform":
                state["transform"] = data
            elif rule == "blend":
                state["blend"] = mode_of(text)
            elif rule == "clip":
                name = self.ident()
                self.defs.append(f'<clipPath id="{name}" clipPathUnits="userSpaceOnUse"><path transform="{matrix_text(state["transform"])}" '
                                 f'clip-rule="{text}" d="{data}"/></clipPath>')
                state["clips"] = state["clips"] + [name]
            elif rule == "layer":
                saved.append(dict(state, clips=list(state["clips"])))
                layers.append((out, data, mode_of(text), len(saved)))
                state["clips"] = []
                out = []
            elif rule == "end":
                under, opacity, mode, depth = layers.pop()
                while len(saved) >= depth:
                    state = saved.pop()
                group = f'<g opacity="{opacity!r}" style="isolation:isolate">' + "".join(out) + "</g>"
                out = under
                out.append(place(group, state["clips"], mode))
            else:
                device = state["transform"]
                if text.startswith("pattern"):
                    if rule == "stroke":
                        raise Unsaid("a stroke painted with a pattern: SVG's pattern is drawn as tiles, not as the canvas's texels")
                    element = self.pattern(text, device, rule, data)
                else:
                    value, alpha = self.paint(text)
                    where = f'transform="{matrix_text(device)}" ' if device != IDENTITY else ""
                    if rule == "stroke":
                        dash = ",".join(repr(v) for v in data["dash"]) or "none"
                        element = (f'<path {where}fill="none" stroke={value} stroke-opacity="{alpha!r}" stroke-width="{data["width"]!r}" '
                                   f'stroke-linecap="{data["cap"]}" stroke-linejoin="{data["join"]}" stroke-miterlimit="{data["limit"]!r}" '
                                   f'stroke-dasharray="{dash}" stroke-dashoffset="{data["offset"]!r}" d="{data["data"]}"/>')
                    else:
                        element = f'<path {where}fill-rule="{rule}" fill={value} fill-opacity="{alpha!r}" d="{data}"/>'
                out.append(place(element, state["clips"], state["blend"]))
        head = f'<svg xmlns="http://www.w3.org/2000/svg" width="{w}" height="{h}" viewBox="0 0 {w} {h}">'
        return head + "<defs>" + "".join(self.defs) + "</defs>" + "".join(out) + "</svg>\n"


def svg(scene):
    """The scene as SVG; Unsaid when SVG cannot say it, or resvg reads it
    otherwise than SVG defines it."""
    if scene["name"] in RESVG_DIFFERS:
        raise Unsaid(RESVG_DIFFERS[scene["name"]])
    return Svg(scene).document()


# Scenes SVG can say whose resvg render is not what SVG defines.
RESVG_DIFFERS = {
    "stroke-thick": "a stroke wider than its circle: SVG's stroke is every point within half its width of the path, the "
                    "circle's center among them, but resvg leaves a hole there, where the inner side of the stroke turns "
                    "back on itself",
}


def resvg(scene, scratch):
    tool = os.environ.get("RESVG") or shutil.which("resvg")
    if not tool:
        sys.exit("resvg is not installed (or set RESVG)")
    source = scratch / (scene["name"] + ".svg")
    target = scratch / (scene["name"] + ".png")
    source.write_text(svg(scene), encoding="utf-8", newline="\n")
    subprocess.run([tool, str(source), str(target)], check=True)
    return read_png(target)


def text_scenes():
    """golden/text.txt's strings as scenes: font.py lays each out (cmap,
    advances, `kern`, as the canvas's simple shaper does) as the path data
    of its glyphs' outlines, filled on white."""
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
    import font
    found = []
    for t in font.texts():
        face = font.Font((font.FONTS / t["font"]).read_bytes())
        found.append({"name": "text-" + t["name"], "width": t["width"], "height": t["height"], "background": (255, 255, 255, 255),
                      "fills": [("nonzero", t["color"], font.laid_out(face, t["text"], t["size"], t["x"], t["y"]))]})
    return found


def color_scenes():
    """golden/color.txt's color glyphs as scenes, by color.py."""
    sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
    import color as colorlib
    import font

    def outlines(data):
        try:
            return font.Font(data)
        except font.Bad:
            return None
    return colorlib.scenes(color, outlines)


def compared(pixels, other, width, height):
    """How far the pixels are from another render's, (width, height, pixels):
    what to say of it, and by how much the worst is off; a size other than
    the scene's is as far as can be."""
    if (*other[:2], len(other[2])) != (width, height, width * height):
        return f"{other[0]} by {other[1]} with {len(other[2])} pixels, where the scene is {width} by {height}", 255
    d, x, y, p, q = worst(pixels, other[2], width)
    return f"worst {d} at ({x}, {y}): render {p}, golden {q}" if d else "same", d


def worst(a, b, width):
    best = (0, 0, 0, None, None)
    for i, (p, q) in enumerate(zip(a, b)):
        d = max(abs(p[k] - q[k]) for k in range(4))
        if d > best[0]:
            best = (d, i % width, i // width, p, q)
    return best


def main(arguments):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--resvg", action="store_true", help="render with resvg what SVG can say")
    parser.add_argument("--check", action="store_true", help="write nothing, and fail where an image is not its PNG")
    parser.add_argument("scene", nargs="*", help="the scenes to render (default: each)")
    options = parser.parse_args(arguments)
    use_resvg, check, names = options.resvg, options.check, options.scene
    chosen = scenes() + text_scenes()
    colored = color_scenes()
    there = {scene["name"] for scene in chosen}
    for name in names:
        if name not in there and (use_resvg or name not in {scene["name"] for scene in colored}):
            parser.error(f"no scene '{name}'" + (" for --resvg, which renders no color glyph" if name in {scene["name"] for scene in colored} else ""))
    failed = 0
    with tempfile.TemporaryDirectory(prefix="sable-canvas-") as scratch:
        for scene in chosen + ([] if use_resvg else colored):
            if names and scene["name"] not in names:
                continue
            target = GOLDEN / (scene["name"] + ".png")
            if use_resvg:
                target = GOLDEN / "resvg" / (scene["name"] + ".png")
                try:
                    made = resvg(scene, pathlib.Path(scratch))
                except Unsaid as why:
                    print(f"{scene['name']}: no resvg render: {why}")
                    if target.exists() and not check:
                        target.unlink()
                    continue
                size, pixels = made[:2], made[2]
                if size != (scene["width"], scene["height"]):
                    print(f"{scene['name']}: resvg's render is {size[0]} by {size[1]}, where the scene is {scene['width']} by {scene['height']}")
                    failed += 1
                    continue
            else:
                pixels = render(scene)
            if check:
                said, d = compared(pixels, read_png(target), scene["width"], scene["height"])
                failed += d > 2
                if use_resvg:
                    other, far = compared(pixels, read_png(GOLDEN / (scene["name"] + ".png")), scene["width"], scene["height"])
                    said += f"; the reference's golden {far} from it at worst" if far < 255 or other.startswith("worst") else f"; the reference's golden is {other}"
                    failed += far == 255 and not other.startswith("worst")
                print(f"{scene['name']}: {said}")
            else:
                target.parent.mkdir(exist_ok=True)
                write_png(target, scene["width"], scene["height"], pixels)
                print(f"wrote {target.relative_to(ROOT)}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
