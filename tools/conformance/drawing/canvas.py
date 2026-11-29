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
    colour, path data)."""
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


def contours(data):
    """The path data as closed polygons."""
    out, poly = [], []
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

    def flush():
        nonlocal poly
        if len(poly) > 1:
            out.append(poly)
        poly = []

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
        elif up == "Z":
            flush()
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


def render(scene):
    """The scene's pixels, premultiplied 8-bit, as the canvas composites."""
    w, h = scene["width"], scene["height"]
    bg = premultiply(scene["background"])
    pixels = [list(bg) for _ in range(w * h)]
    for rule, text, data in scene["fills"]:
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
