#!/usr/bin/env python3
"""Sable.Drawing's fonts against a TrueType and CFF reader written apart from them.

    python3 -I tools/conformance/drawing/font.py check <font>...
    python3 -I tools/conformance/drawing/font.py subsets <font>...
    python3 -I tools/conformance/drawing/font.py expect <font> <out>
    python3 -I tools/conformance/drawing/font.py subset <font> <out> <text> [<family>]
    python3 -I tools/conformance/drawing/font.py ops <out>
    python3 -I tools/conformance/drawing/font.py collection <out> <font>...
    python3 -I tools/conformance/drawing/font.py variable <out>

`check` builds fontanswer.sb and asks it, for each font, for what Sable reads
of it: the metrics and names, the glyph of each character the cmap maps, the
advance and outline of every glyph, and every pair of the `kern` table; each
must be what the reader below reads. A font Sable refuses must be one the
reader refuses too, or one it says is unsupported (CFF2 outlines). A font
whose glyphs are color bitmaps alone (CBDT and CBLC, or sbix) has no
outlines, and the rest of it is compared as any other's.

`subsets` asks Sable for subsets of each font (every glyph, and every 7th
with its ids retained and numbered anew, with a cmap, of CFF as OpenType),
and checks each with the reader: its table checksums and checkSumAdjustment,
and of each glyph kept its advance, side bearing and outline, and of each
character the cmap maps to one, the glyph, against the original's; a glyph
malformed in the original is to be so, or empty, in the subset. It is for
large fonts, which are not committed: download one (Liberation Sans, Source
Sans 3, Source Han Sans) into a scratch directory and give its path.

`expect` writes the same as text, for FontTests to compare with what it
reads of the committed font. `subset` keeps of a font the glyphs of the text
(and the components they use), with the tables Sable reads, a cmap of
formats 4 and 12 for Windows and 0 and 6 for the Mac, and the `kern` pairs
between them; of a CFF font, cff.py's subset of its CFF table, and the
family named <family>. `ops` writes cff.py's font of every charstring
operator. `collection` puts the fonts in one collection (a `.ttc`, version
1), each face's tables as they are, a table of the same bytes as another
face's written once and shared. `variable` writes a variable font of its own
making (variable_font below). tests/lib/Sable.Drawing/fonts/ holds what they
made.

`laid_out` lays out tests/lib/Sable.Drawing/golden/text.txt's strings as the
canvas's simple shaper does (cmap, advances, then `kern`), as path data,
which canvas.py renders to the text goldens.

The reader is written from Apple's and Microsoft's specifications. It reads
every table with struct from the bytes, and makes a glyph's outline by
rotating each contour to start on a point on the curve (or the midpoint of
two off it), then pairing the points: an on point is a line, an off one a
quadratic to the next on point or to the midpoint of two off ones; CFF
outlines are cff.py's. It is plain Python and runs nothing from the fonts it reads; the fonts are data
from wherever they came, and are not trusted.
"""

import math
import pathlib
import struct
import sys

# The code points of the Mac's Roman bytes 128 to 255, and of its Turkish,
# which has Ğ ğ İ ı Ş ş at 0xDA to 0xDF and nothing at 0xF5 ("\0").
MAC_ROMAN = ("ÄÅÇÉÑÖÜáàâäãåçéèêëíìîïñóòôöõúùûü†°¢£§•¶ß®©™´¨≠ÆØ∞±≤≥¥µ∂∑∏π∫ªºΩæø"
             "¿¡¬√ƒ≈∆«»…\u00a0ÀÃÕŒœ–—“”‘’÷◊ÿŸ⁄€‹›ﬁﬂ‡·‚„‰ÂÊÁËÈÍÎÏÌÓÔ\uf8ffÒÚÛÙıˆ˜¯˘˙˚¸˝˛ˇ")
MAC_TURKISH = MAC_ROMAN[:0x5A] + "ĞğİıŞş" + MAC_ROMAN[0x60:0x75] + "\0" + MAC_ROMAN[0x76:]
assert len(MAC_ROMAN) == 128 and len(MAC_TURKISH) == 128

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import cff as cfflib  # noqa: E402
ROOT = HERE.parents[2]
GOLDEN = ROOT / "tests/lib/Sable.Drawing/golden"
FONTS = ROOT / "tests/lib/Sable.Drawing/fonts"


Bad = cfflib.Bad


class Font:
    def __init__(self, data):
        self.data = data
        if len(data) < 12:
            raise Bad("no table directory")
        version, count = struct.unpack_from(">IH", data, 0)
        if version == 0x4F54544F:
            self.cff = True
        elif version in (0x00010000, 0x74727565):
            self.cff = False
        else:
            raise Bad("not an sfnt")
        if 12 + 16 * count > len(data):
            raise Bad("table directory cut")
        self.tables = {}
        for k in range(count):
            tag, _, offset, length = struct.unpack_from(">4sIII", data, 12 + 16 * k)
            if offset + length > len(data):
                raise Bad(f"table {tag} cut")
            self.tables[tag.decode("latin-1")] = (offset, length)
        for need in ("head", "hhea", "maxp", "hmtx", "cmap"):
            if need not in self.tables:
                raise Bad(f"no {need}")
        if self.cff and "CFF " not in self.tables:
            raise Bad("no CFF table (CFF2 is not read)")
        # Glyphs that are bitmaps alone need no outlines.
        self.bitmaps = not self.cff and "glyf" not in self.tables and ("CBLC" in self.tables or "sbix" in self.tables)
        if not self.cff and not self.bitmaps:
            for need in ("loca", "glyf"):
                if need not in self.tables:
                    raise Bad(f"no {need}")
        head = self.table("head", 54)
        self.units = struct.unpack_from(">H", head, 18)[0]
        if self.units == 0:
            raise Bad("0 units to the em")
        self.long_loca = struct.unpack_from(">h", head, 50)[0] == 1
        hhea = self.table("hhea", 36)
        self.ascender, self.descender, self.line_gap = struct.unpack_from(">hhh", hhea, 4)
        self.metric_count = struct.unpack_from(">H", hhea, 34)[0]
        self.glyph_count = struct.unpack_from(">H", self.table("maxp", 6), 4)[0]
        if self.metric_count == 0 or self.metric_count > self.glyph_count:
            raise Bad("hmtx count")
        hmtx = self.table("hmtx", 4 * self.metric_count + 2 * (self.glyph_count - self.metric_count))
        self.advances = [struct.unpack_from(">H", hmtx, 4 * min(g, self.metric_count - 1))[0] for g in range(self.glyph_count)]
        self.bearings = [struct.unpack_from(">h", hmtx, 4 * g + 2 if g < self.metric_count else 4 * self.metric_count + 2 * (g - self.metric_count))[0]
                         for g in range(self.glyph_count)]
        self.post = (0.0, 0, 0, 0)
        if "post" in self.tables and self.tables["post"][1] >= 32:
            angle, position, thickness, fixed = struct.unpack_from(">ihhI", self.table("post"), 4)
            self.post = (angle / 65536, position, thickness, 1 if fixed else 0)
        self.charstrings = None
        if self.cff:
            self.charstrings = cfflib.Cff(self.table("CFF "), self.glyph_count)
        elif not self.bitmaps:
            self.read_loca()
        self.cmap = self.read_cmap()
        self.kern = self.read_kern()
        self.names = self.read_names()
        self.os2 = self.read_os2()

    def read_loca(self):
        loca = self.table("loca", (4 if self.long_loca else 2) * (self.glyph_count + 1))
        if self.long_loca:
            self.loca = list(struct.unpack_from(f">{self.glyph_count + 1}I", loca, 0))
        else:
            self.loca = [2 * v for v in struct.unpack_from(f">{self.glyph_count + 1}H", loca, 0)]
        glyf_length = self.tables["glyf"][1]
        for a, b in zip(self.loca, self.loca[1:]):
            if a > b or b > glyf_length:
                raise Bad("loca")

    def table(self, tag, least=0):
        offset, length = self.tables[tag]
        if length < least:
            raise Bad(f"{tag} short")
        return self.data[offset:offset + length]

    # cmap: Unicode's subtables, the full repertoire before the BMP's, then
    # the Mac's (format 0 or 6), read as Mac Roman or, where its language is
    # Turkish (18, the Mac's 17 plus one), Mac Turkish; of another language
    # only ASCII. A glyph past the glyph count is kept, as HarfBuzz keeps it.

    def read_cmap(self):
        cmap = self.table("cmap", 4)
        count = struct.unpack_from(">H", cmap, 2)[0]
        if 4 + 8 * count > len(cmap):
            raise Bad("cmap cut")
        records = {}
        for k in range(count):
            platform, encoding, offset = struct.unpack_from(">HHI", cmap, 4 + 8 * k)
            records.setdefault((platform, encoding), offset)
        for key in ((3, 10), (0, 6), (0, 4), (3, 1), (0, 3), (0, 2), (0, 1), (0, 0), (1, 0)):
            if key in records:
                return self.subtable(cmap, records[key], key == (1, 0))
        raise Bad("no Unicode cmap")

    def subtable(self, cmap, at, roman):
        if at + 4 > len(cmap):
            raise Bad("cmap subtable cut")
        fmt = struct.unpack_from(">H", cmap, at)[0]
        mapping = {}
        if fmt == 0:
            if at + 262 > len(cmap):
                raise Bad("cmap 0 cut")
            for c in range(256):
                mapping[c] = cmap[at + 6 + c]
        elif fmt == 6:
            if at + 10 > len(cmap):
                raise Bad("cmap 6 cut")
            first, count = struct.unpack_from(">HH", cmap, at + 6)
            if at + 10 + 2 * count > len(cmap):
                raise Bad("cmap 6 cut")
            for k in range(count):
                mapping[first + k] = struct.unpack_from(">H", cmap, at + 10 + 2 * k)[0]
        elif fmt == 4:
            if at + 8 > len(cmap):
                raise Bad("cmap 4 cut")
            segs = struct.unpack_from(">H", cmap, at + 6)[0] // 2
            base = at + 14
            if base + 8 * segs + 2 > len(cmap):
                raise Bad("cmap 4 cut")
            ends = struct.unpack_from(f">{segs}H", cmap, base)
            starts = struct.unpack_from(f">{segs}H", cmap, base + 2 * segs + 2)
            deltas = struct.unpack_from(f">{segs}h", cmap, base + 4 * segs + 2)
            ranges_at = base + 6 * segs + 2
            for k in range(segs):
                start, end, delta = starts[k], ends[k], deltas[k]
                offset = struct.unpack_from(">H", cmap, ranges_at + 2 * k)[0]
                for c in range(start, end + 1):
                    if offset == 0:
                        g = (c + delta) & 0xFFFF
                    else:
                        where = ranges_at + 2 * k + offset + 2 * (c - start)
                        if where + 2 > len(cmap):
                            continue
                        g = struct.unpack_from(">H", cmap, where)[0]
                        if g:
                            g = (g + delta) & 0xFFFF
                    if c != 0xFFFF or g:
                        mapping.setdefault(c, g)
        elif fmt == 12:
            if at + 16 > len(cmap):
                raise Bad("cmap 12 cut")
            count = struct.unpack_from(">I", cmap, at + 12)[0]
            if at + 16 + 12 * count > len(cmap):
                raise Bad("cmap 12 cut")
            for k in range(count):
                start, end, glyph = struct.unpack_from(">III", cmap, at + 16 + 12 * k)
                if end < start or end > 0x10FFFF:
                    raise Bad("cmap 12 group")
                for c in range(start, end + 1):
                    mapping.setdefault(c, glyph + c - start)
        else:
            raise Bad(f"unsupported cmap format {fmt}")
        if roman:
            language = struct.unpack_from(">I" if fmt == 12 else ">H", cmap, at + (8 if fmt == 12 else 4))[0]
            if language in (0, 1):
                table = MAC_ROMAN
            elif language == 18:
                table = MAC_TURKISH
            else:
                table = ""
            mac = {c: g for c, g in mapping.items() if c < 128}
            for k, ch in enumerate(table):
                if ch != "\0" and 128 + k in mapping:
                    mac[ord(ch)] = mapping[128 + k]
            mapping = mac
        return {c: g for c, g in mapping.items() if 0 < g <= 0xFFFF and not 0xD800 <= c < 0xE000}

    # kern: Microsoft's (version 0: 16-bit subtable lengths and coverage, the
    # format in its high byte) or Apple's (version 1.0: 32-bit lengths, the
    # format in the coverage's low byte). Format 0's pairs, and format 2's
    # classes: a left glyph's class is the byte offset of its row from the
    # subtable's start, a right one's of its column in the row, and a glyph
    # of neither table is class 0; a sum that falls before the array or past
    # the subtable is no kerning.

    def read_kern(self):
        pairs = {}
        if "kern" not in self.tables:
            return pairs
        kern = self.table("kern", 4)
        apple = len(kern) >= 8 and struct.unpack_from(">I", kern, 0)[0] == 0x10000
        if apple:
            count = struct.unpack_from(">I", kern, 4)[0]
            at, header = 8, 8
        else:
            version, count = struct.unpack_from(">HH", kern, 0)
            if version != 0:
                return pairs
            at, header = 4, 6
        for _ in range(count):
            if at + header > len(kern):
                raise Bad("kern cut")
            if apple:
                length, coverage = struct.unpack_from(">IH", kern, at)
                fmt, horizontal = coverage & 0xFF, coverage & 0xE000 == 0
            else:
                _, length, coverage = struct.unpack_from(">HHH", kern, at)
                # Horizontal, not minimum, not cross-stream.
                fmt, horizontal = coverage >> 8, coverage & 0x7 == 1
            if horizontal and fmt == 0:
                if at + header + 8 > len(kern):
                    raise Bad("kern cut")
                n = struct.unpack_from(">H", kern, at + header)[0]
                if at + header + 8 + 6 * n > len(kern):
                    raise Bad("kern pairs cut")
                for k in range(n):
                    l, r, v = struct.unpack_from(">HHh", kern, at + header + 8 + 6 * k)
                    pairs[(l, r)] = pairs.get((l, r), 0) + v
            elif horizontal and fmt == 2:
                if length < header + 8 or at + length > len(kern):
                    raise Bad("kern cut")
                sub = kern[at:at + length]
                _, left_at, right_at, array_at = struct.unpack_from(">HHHH", sub, header)
                sides = []
                for t in (left_at, right_at):
                    if t + 4 > len(sub):
                        raise Bad("kern classes cut")
                    first, n = struct.unpack_from(">HH", sub, t)
                    if t + 4 + 2 * n > len(sub):
                        raise Bad("kern classes cut")
                    sides.append({first + k: v for k, v in enumerate(struct.unpack_from(f">{n}H", sub, t + 4))})
                # The glyphs of each class of each side, every glyph of
                # neither table in class 0, and each pair of classes' value.
                groups = []
                for side in sides:
                    by_class = {}
                    for g in range(self.glyph_count):
                        by_class.setdefault(side.get(g, 0), []).append(g)
                    groups.append(by_class)
                for lc, ls in groups[0].items():
                    for rc, rs in groups[1].items():
                        place = lc + rc
                        if place < array_at or place + 2 > len(sub):
                            continue
                        v = struct.unpack_from(">h", sub, place)[0]
                        if v:
                            for l in ls:
                                for r in rs:
                                    pairs[(l, r)] = pairs.get((l, r), 0) + v
            if length == 0:
                break
            at += length
        return pairs

    def read_names(self):
        found = {}
        if "name" not in self.tables:
            return found
        name = self.table("name", 6)
        count, strings = struct.unpack_from(">HH", name, 2)
        best = {}
        for k in range(count):
            if 6 + 12 * k + 12 > len(name):
                raise Bad("name cut")
            platform, encoding, language, nid, length, offset = struct.unpack_from(">HHHHHH", name, 6 + 12 * k)
            raw = name[strings + offset:strings + offset + length]
            if strings + offset + length > len(name):
                continue
            if platform == 3 and encoding in (0, 1, 10) or platform == 0:
                text = raw.decode("utf-16-be", "replace")
                rank = 0 if (platform == 3 and language == 0x409) else 1
            elif platform == 1 and encoding == 0:
                text = raw.decode("mac_roman")
                rank = 2
            else:
                continue
            if nid not in best or rank < best[nid][0]:
                best[nid] = (rank, text)
        family = best.get(16, best.get(1, (0, "")))[1]
        style = best.get(17, best.get(2, (0, "")))[1]
        return {"family": family, "style": style}

    def read_os2(self):
        if "OS/2" not in self.tables:
            return None
        if self.tables["OS/2"][1] < 78:
            return None
        os2 = self.table("OS/2")
        version = struct.unpack_from(">H", os2, 0)[0]
        weight = struct.unpack_from(">H", os2, 4)[0]
        selection = struct.unpack_from(">H", os2, 62)[0]
        typo = struct.unpack_from(">hhh", os2, 68)
        heights = None
        if version >= 2 and len(os2) >= 90:
            heights = struct.unpack_from(">hh", os2, 86)
        return {"weight": weight, "selection": selection, "typo": typo, "heights": heights}

    def metrics(self):
        """ascender, descender, line gap: the typographic ones where OS/2
        says to use them, else hhea's."""
        if self.os2 and self.os2["selection"] & 0x80:
            return self.os2["typo"]
        return (self.ascender, self.descender, self.line_gap)

    # glyf.

    def points(self, glyph, depth=0):
        """The glyph's contours, each a list of (x, y, on), components put
        in place."""
        if depth > 8:
            raise Bad("components too deep")
        offset = self.tables["glyf"][0]
        start, end = self.loca[glyph], self.loca[glyph + 1]
        if start == end:
            return []
        g = self.data[offset + start:offset + end]
        if len(g) < 10:
            raise Bad("glyph header cut")
        count = struct.unpack_from(">h", g, 0)[0]
        if count >= 0:
            return simple(g, count)
        out = []
        at = 10
        while True:
            if at + 4 > len(g):
                raise Bad("component cut")
            flags, child = struct.unpack_from(">HH", g, at)
            at += 4
            if child >= self.glyph_count:
                raise Bad("component glyph")
            words = flags & 1
            if at + (4 if words else 2) > len(g):
                raise Bad("component cut")
            if words:
                a1, a2 = struct.unpack_from(">hh" if flags & 2 else ">HH", g, at)
                at += 4
            else:
                a1, a2 = struct.unpack_from(">bb" if flags & 2 else ">BB", g, at)
                at += 2
            m = (1.0, 0.0, 0.0, 1.0)
            if flags & 0x08:
                s = f2dot14(g, at)
                m = (s, 0.0, 0.0, s)
                at += 2
            elif flags & 0x40:
                m = (f2dot14(g, at), 0.0, 0.0, f2dot14(g, at + 2))
                at += 4
            elif flags & 0x80:
                m = (f2dot14(g, at), f2dot14(g, at + 2), f2dot14(g, at + 4), f2dot14(g, at + 6))
                at += 8
            parts = self.points(child, depth + 1)
            placed = [[(m[0] * x + m[2] * y, m[1] * x + m[3] * y, on) for x, y, on in c] for c in parts]
            if flags & 2:
                dx, dy = float(a1), float(a2)
                if flags & 0x800 and not flags & 0x1000:
                    dx, dy = m[0] * dx + m[2] * dy, m[1] * dx + m[3] * dy
            else:
                ours = [p for c in out for p in c]
                theirs = [p for c in placed for p in c]
                if a1 >= len(ours) or a2 >= len(theirs):
                    raise Bad("component anchor")
                dx, dy = ours[a1][0] - theirs[a2][0], ours[a1][1] - theirs[a2][1]
            out.extend([[(x + dx, y + dy, on) for x, y, on in c] for c in placed])
            if sum(len(c) for c in out) > 1 << 20:
                raise Bad("too many points")
            if not flags & 0x20:
                return out

    def outline(self, glyph):
        """The outline as path elements: (verb, points...)."""
        if self.charstrings:
            return self.charstrings.outline(glyph)
        path = []
        if self.bitmaps:
            return path
        for contour in self.points(glyph):
            path.extend(elements(contour))
        return path


def f2dot14(g, at):
    if at + 2 > len(g):
        raise Bad("component transform cut")
    return struct.unpack_from(">h", g, at)[0] / 16384.0


def simple(g, count):
    at = 10
    if at + 2 * count + 2 > len(g):
        raise Bad("contour ends cut")
    ends = struct.unpack_from(f">{count}H", g, at)
    at += 2 * count
    total = ends[-1] + 1 if count else 0
    for a, b in zip(ends, ends[1:]):
        if b <= a:
            raise Bad("contour ends")
    skip = struct.unpack_from(">H", g, at)[0]
    at += 2 + skip
    flags = []
    while len(flags) < total:
        if at >= len(g):
            raise Bad("flags cut")
        f = g[at]
        at += 1
        flags.append(f)
        if f & 8:
            if at >= len(g):
                raise Bad("flags cut")
            flags.extend([f] * g[at])
            at += 1
    flags = flags[:total]
    coords = []
    for short, same in ((2, 16), (4, 32)):
        v, values = 0, []
        for f in flags:
            if f & short:
                if at >= len(g):
                    raise Bad("coordinates cut")
                v += g[at] if f & same else -g[at]
                at += 1
            elif not f & same:
                if at + 2 > len(g):
                    raise Bad("coordinates cut")
                v += struct.unpack_from(">h", g, at)[0]
                at += 2
            values.append(v)
        coords.append(values)
    points = [(float(x), float(y), bool(f & 1)) for x, y, f in zip(coords[0], coords[1], flags)]
    out, first = [], 0
    for e in ends:
        out.append(points[first:e + 1])
        first = e + 1
    return out


def elements(contour):
    if not contour:
        return []
    pts = list(contour)
    # Rotate to start on the curve: at the first on point, else at the
    # midpoint of the last and the first.
    if pts[0][2]:
        start = pts[0]
        rest = pts[1:]
    elif pts[-1][2]:
        start = pts[-1]
        rest = pts[:-1]
    else:
        a, b = pts[-1], pts[0]
        start = ((a[0] + b[0]) / 2, (a[1] + b[1]) / 2, True)
        rest = pts
    out = [("M", start[0], start[1])]
    seq = rest + [start]
    k = 0
    while k < len(seq):
        p = seq[k]
        if p[2]:
            if k < len(seq) - 1:
                out.append(("L", p[0], p[1]))
            k += 1
            continue
        q = seq[k + 1]
        if q[2]:
            out.append(("Q", p[0], p[1], q[0], q[1]))
            k += 2
        else:
            out.append(("Q", p[0], p[1], (p[0] + q[0]) / 2, (p[1] + q[1]) / 2))
            k += 1
    out.append(("Z",))
    return out


def number(v):
    return str(int(v)) if v == int(v) else repr(round(v, 4))


def path_text(path):
    return " ".join(e[0] + "".join(" " + number(v) for v in e[1:]) for e in path)


def outline_text(font, glyph):
    """The glyph's outline as path_text has it, or "error" where the font's
    bytes give none."""
    try:
        return path_text(font.outline(glyph))
    except Bad:
        return "error"


def describe(font):
    """What Sable must read of the font, a line each."""
    lines = [f"metrics {font.units} {' '.join(str(v) for v in font.metrics())} {font.glyph_count}"]
    lines.append(f"family {font.names.get('family', '')}")
    lines.append(f"style {font.names.get('style', '')}")
    weight = font.os2["weight"] if font.os2 else 400
    lines.append(f"post {number(font.post[0])} {font.post[1]} {font.post[2]} {font.post[3]} {weight}")
    for c in sorted(font.cmap):
        lines.append(f"cmap {c} {font.cmap[c]}")
    for g in range(font.glyph_count):
        lines.append(f"glyph {g} {font.advances[g]} {font.bearings[g]} {outline_text(font, g)}".rstrip())
    for (l, r), v in sorted(font.kern.items()):
        if v:
            lines.append(f"kern {l} {r} {v}")
    return lines


# Subsetting: the glyphs the text needs, numbered anew.

def subset(font, text, family=None):
    if font.bitmaps:
        raise Bad("no outlines to make a subset of")
    keep = [0]
    for ch in text:
        g = font.cmap.get(ord(ch))
        if g is not None and g not in keep:
            keep.append(g)
    if font.cff:
        return subset_otf(font, text, keep, family)
    k = 0
    while k < len(keep):
        for child in components(font, keep[k]):
            if child not in keep:
                keep.append(child)
        k += 1
    new = {old: i for i, old in enumerate(keep)}
    glyf = bytearray()
    loca = [0]
    base = font.tables["glyf"][0]
    for old in keep:
        g = bytearray(font.data[base + font.loca[old]:base + font.loca[old + 1]])
        if len(g) >= 10 and struct.unpack_from(">h", g, 0)[0] < 0:
            at = 10
            while True:
                flags, child = struct.unpack_from(">HH", g, at)
                struct.pack_into(">H", g, at + 2, new[child])
                at += 4 + (4 if flags & 1 else 2)
                at += 2 if flags & 0x08 else (4 if flags & 0x40 else (8 if flags & 0x80 else 0))
                if not flags & 0x20:
                    break
            # Instructions are dropped with the rest of hinting.
            g = g[:at]
        elif len(g) >= 10:
            count = struct.unpack_from(">h", g, 0)[0]
            at = 10 + 2 * count
            skip = struct.unpack_from(">H", g, at)[0]
            g = g[:at] + b"\0\0" + g[at + 2 + skip:]
        glyf += g
        while len(glyf) % 4:
            glyf.append(0)
        loca.append(len(glyf))
    n = len(keep)
    hmtx = b"".join(struct.pack(">Hh", font.advances[old], font.bearings[old]) for old in keep)
    chars = sorted(c for c in font.cmap if font.cmap[c] in new and chr(c) in text)
    tables = {}
    head = bytearray(font.table("head"))
    struct.pack_into(">I", head, 8, 0)
    struct.pack_into(">h", head, 50, 1)
    tables["head"] = bytes(head)
    hhea = bytearray(font.table("hhea"))
    struct.pack_into(">H", hhea, 34, n)
    tables["hhea"] = bytes(hhea)
    tables["maxp"] = struct.pack(">IH", 0x00005000, n)
    tables["hmtx"] = hmtx
    tables["loca"] = struct.pack(f">{n + 1}I", *loca)
    tables["glyf"] = bytes(glyf)
    tables["cmap"] = cmap_of({c: new[font.cmap[c]] for c in chars})
    if "OS/2" in font.tables:
        tables["OS/2"] = font.table("OS/2")
    tables["name"] = names_of(font)
    post = bytearray(font.table("post", 32))[:32]
    struct.pack_into(">I", post, 0, 0x00030000)
    tables["post"] = bytes(post)
    pairs = sorted((new[l], new[r], v) for (l, r), v in font.kern.items() if l in new and r in new)
    if pairs:
        body = struct.pack(">HHHH", len(pairs), 0, 0, 0) + b"".join(struct.pack(">HHh", *p) for p in pairs)
        tables["kern"] = struct.pack(">HHHHH", 0, 1, 0, 6 + len(body), 1) + body
    return sfnt(tables)


def subset_otf(font, text, keep, family):
    """subset's CFF flavor: the CFF table of the glyphs (a seac's base and
    accent are not followed: Source's fonts have none) in place of glyf."""
    new = {old: i for i, old in enumerate(keep)}
    n = len(keep)
    chars = sorted(c for c in font.cmap if font.cmap[c] in new and chr(c) in text)
    tables = {}
    head = bytearray(font.table("head"))
    struct.pack_into(">I", head, 8, 0)
    tables["head"] = bytes(head)
    hhea = bytearray(font.table("hhea"))
    struct.pack_into(">H", hhea, 34, n)
    tables["hhea"] = bytes(hhea)
    tables["maxp"] = struct.pack(">IH", 0x00005000, n)
    tables["hmtx"] = b"".join(struct.pack(">Hh", font.advances[old], font.bearings[old]) for old in keep)
    tables["cmap"] = cmap_of({c: new[font.cmap[c]] for c in chars})
    if "OS/2" in font.tables:
        tables["OS/2"] = font.table("OS/2")
    tables["name"] = names_of(font, family)
    post = bytearray(font.table("post", 32))[:32]
    struct.pack_into(">I", post, 0, 0x00030000)
    tables["post"] = bytes(post)
    tables["CFF "] = cfflib.subset_cff(font.charstrings, keep, (family or "SableTest").replace(" ", ""))
    return sfnt(tables)


def ops_font():
    """A font of cff.py's OPS_GLYPHS, which use every charstring operator
    and are malformed in a dozen ways: 'A', acute and Á (a seac of them)
    mapped, the others by no character. Each well-formed glyph's width in
    its charstring must be its advance."""
    table, advances = cfflib.ops_cff()
    n = len(advances)
    cff = cfflib.Cff(table, n)
    for g in range(9):
        run = cfflib.Run(cff, 0, [], None)
        run.width = cff.privates[0].default
        run.start(cff.charstrings[g])
        assert run.width == advances[g], (g, run.width, advances[g])
    head = struct.pack(">IIIIHHQQhhhhHHhhh", 0x00010000, 0x00010000, 0, 0x5F0F3CF5, 3, 1000, 0, 0,
                       0, -400, 1200, 1000, 0, 8, 2, 0, 0)
    hhea = struct.pack(">IhhhHhhhhhhhhhhhH", 0x00010000, 800, -200, 0, max(advances), 0, 0, 0, 1, 0, 0,
                       0, 0, 0, 0, 0, n)
    name = b""
    records = []
    for nid, text in ((1, "Sable Test Ops"), (2, "Regular")):
        raw = text.encode("utf-16-be")
        records.append(struct.pack(">HHHHHH", 3, 1, 0x409, nid, len(raw), len(name)))
        name += raw
    tables = {
        "head": head,
        "hhea": hhea,
        "maxp": struct.pack(">IH", 0x00005000, n),
        "hmtx": b"".join(struct.pack(">Hh", a, 0) for a in advances),
        "cmap": cmap_of({ord("A"): 1, 0xB4: 2, 0xC1: 3}),
        "name": struct.pack(">HHH", 0, len(records), 6 + 12 * len(records)) + b"".join(records) + name,
        "post": struct.pack(">IihhIIIII", 0x00030000, 0, -100, 50, 0, 0, 0, 0, 0),
        "CFF ": table,
    }
    return sfnt(tables)


def names_of(font, family=None):
    """A name table for the subset: the original's copyright, license and
    its URL (0, 13, 14), a family of its own (the OFL reserves the
    original's name to the original), the original's style, in Windows'
    UTF-16 and in the Mac's Roman."""
    name = font.table("name", 6)
    count, strings = struct.unpack_from(">HH", name, 2)
    kept = {}
    for k in range(count):
        platform, encoding, language, nid, length, offset = struct.unpack_from(">HHHHHH", name, 6 + 12 * k)
        if platform == 3 and encoding == 1 and language == 0x409 and nid in (0, 13, 14):
            kept[nid] = name[strings + offset:strings + offset + length].decode("utf-16-be")
    kept[1] = family or "Sable Test " + font.names["family"].split()[-1]
    kept[2] = font.names["style"]
    kept[4] = kept[1] + " " + kept[2]
    records, data = [], b""
    for platform, encoding, language, codec in ((1, 0, 0, "mac_roman"), (3, 1, 0x409, "utf-16-be")):
        for nid in sorted(kept):
            raw = kept[nid].encode(codec, "replace")
            records.append(struct.pack(">HHHHHH", platform, encoding, language, nid, len(raw), len(data)))
            data += raw
    return struct.pack(">HHH", 0, len(records), 6 + 12 * len(records)) + b"".join(records) + data


def components(font, glyph):
    base = font.tables["glyf"][0]
    g = font.data[base + font.loca[glyph]:base + font.loca[glyph + 1]]
    if len(g) < 10 or struct.unpack_from(">h", g, 0)[0] >= 0:
        return []
    out, at = [], 10
    while True:
        flags, child = struct.unpack_from(">HH", g, at)
        out.append(child)
        at += 4 + (4 if flags & 1 else 2)
        at += 2 if flags & 0x08 else (4 if flags & 0x40 else (8 if flags & 0x80 else 0))
        if not flags & 0x20:
            return out


def cmap_of(mapping):
    """Formats 4 and 12 for Windows, and for the Mac, ASCII as format 0 and
    as format 6 (two encodings, so that both are read)."""
    chars = sorted(mapping)
    bmp = [c for c in chars if c < 0x10000]
    segments = []
    for c in bmp:
        if segments and segments[-1][1] == c - 1 and mapping[c] - c == mapping[segments[-1][0]] - segments[-1][0]:
            segments[-1][1] = c
        else:
            segments.append([c, c])
    segments.append([0xFFFF, 0xFFFF])
    segs = len(segments)
    ends = [e for _, e in segments]
    starts = [s for s, _ in segments]
    deltas = [((mapping[s] - s) & 0xFFFF) if s != 0xFFFF else 1 for s, _ in segments]
    power = 1
    while power * 2 <= segs:
        power *= 2
    body = struct.pack(">HHHH", 2 * segs, 2 * power, int(math.log2(power)), 2 * segs - 2 * power)
    body += struct.pack(f">{segs}H", *ends) + b"\0\0" + struct.pack(f">{segs}H", *starts)
    body += struct.pack(f">{segs}H", *deltas) + struct.pack(f">{segs}H", *([0] * segs))
    f4 = struct.pack(">HHH", 4, 6 + len(body), 0) + body
    groups = []
    for c in chars:
        if groups and groups[-1][1] == c - 1 and mapping[c] - c == groups[-1][2] - groups[-1][0]:
            groups[-1][1] = c
        else:
            groups.append([c, c, mapping[c]])
    f12 = struct.pack(">HHIII", 12, 0, 16 + 12 * len(groups), 0, len(groups)) + b"".join(struct.pack(">III", *g) for g in groups)
    ascii_map = [mapping.get(c, 0) if c < 128 else 0 for c in range(256)]
    f0 = struct.pack(">HHH", 0, 262, 0) + bytes(min(g, 255) for g in ascii_map)
    low = [c for c in chars if c < 128]
    first = low[0] if low else 0
    run = [mapping.get(c, 0) for c in range(first, (low[-1] + 1) if low else 0)]
    f6 = struct.pack(">HHHHH", 6, 10 + 2 * len(run), 0, first, len(run)) + struct.pack(f">{len(run)}H", *run)
    subtables = [((1, 0), f0), ((1, 1), f6), ((3, 1), f4), ((3, 10), f12)]
    out = struct.pack(">HH", 0, len(subtables))
    at = 4 + 8 * len(subtables)
    blobs = b""
    for (p, e), t in subtables:
        out += struct.pack(">HHI", p, e, at + len(blobs))
        blobs += t
    return out + blobs


def sfnt(tables):
    tags = sorted(tables)
    n = len(tags)
    power = 1
    while power * 2 <= n:
        power *= 2
    version = 0x4F54544F if "CFF " in tables or "CFF2" in tables else 0x00010000
    out = bytearray(struct.pack(">IHHHH", version, n, 16 * power, int(math.log2(power)), 16 * n - 16 * power))
    at = 12 + 16 * n
    body = bytearray()
    for tag in tags:
        data = tables[tag]
        out += struct.pack(">4sIII", tag.encode("latin-1"), checksum(data), at + len(body), len(data))
        body += data
        while len(body) % 4:
            body.append(0)
    return bytes(out + body)


def collection(fonts):
    faces = []
    for data in fonts:
        version, n = struct.unpack(">IH", data[:6])
        tables = []
        for k in range(n):
            tag, _, at, length = struct.unpack(">4sIII", data[12 + 16 * k:28 + 16 * k])
            tables.append((tag, data[at:at + length]))
        faces.append((version, sorted(tables)))
    header = 12 + 4 * len(faces)
    directories = [12 + 16 * len(t) for _, t in faces]
    at = header + sum(directories)
    body = bytearray()
    placed = {}
    out = bytearray(struct.pack(">4sHHI", b"ttcf", 1, 0, len(faces)))
    offset = header
    for size in directories:
        out += struct.pack(">I", offset)
        offset += size
    for version, tables in faces:
        n = len(tables)
        power = 1
        while power * 2 <= n:
            power *= 2
        out += struct.pack(">IHHHH", version, n, 16 * power, int(math.log2(power)), 16 * n - 16 * power)
        for tag, data in tables:
            if data not in placed:
                placed[data] = at + len(body)
                body += data
                while len(body) % 4:
                    body.append(0)
            out += struct.pack(">4sIII", tag, checksum(data), placed[data], len(data))
    return bytes(out + body)


def checksum(data):
    padded = data + b"\0" * (-len(data) % 4)
    return sum(struct.unpack(f">{len(padded) // 4}I", padded)) & 0xFFFFFFFF


# A variable font for the tests: made here, not taken from a font.

def pack_points(points):
    """gvar's packed point numbers: a count, then runs of byte or word
    differences."""
    out = bytearray([len(points)] if len(points) < 128 else [0x80 | len(points) >> 8, len(points) & 0xFF])
    last, k = 0, 0
    while k < len(points):
        run = points[k:k + 128]
        wide = any(p - q > 255 for p, q in zip(run, [last] + run))
        out.append((0x80 if wide else 0) | (len(run) - 1))
        for p in run:
            out += struct.pack(">H" if wide else ">B", p - last)
            last = p
        k += len(run)
    return bytes(out)


def pack_deltas(deltas):
    """gvar's packed deltas: runs of zeros, of bytes and of words."""
    out = bytearray()
    k = 0
    while k < len(deltas):
        if deltas[k] == 0:
            n = 1
            while k + n < len(deltas) and deltas[k + n] == 0 and n < 64:
                n += 1
            out.append(0x80 | (n - 1))
        else:
            wide = not -128 <= deltas[k] <= 127
            n = 1
            while k + n < len(deltas) and deltas[k + n] != 0 and (not -128 <= deltas[k + n] <= 127) == wide and n < 64:
                n += 1
            out.append((0x40 if wide else 0) | (n - 1))
            for d in deltas[k:k + n]:
                out += struct.pack(">h" if wide else ">b", d)
        k += n
    return bytes(out)


def f2(v):
    return struct.pack(">h", round(v * 16384))


def simple_glyph(contours):
    """A glyph of contours of points on the curve, each coordinate a word."""
    points = [p for c in contours for p in c]
    xs = [x for x, _ in points]
    ys = [y for _, y in points]
    ends, n = [], 0
    for c in contours:
        n += len(c)
        ends.append(n - 1)
    out = struct.pack(">hhhhh", len(contours), min(xs), min(ys), max(xs), max(ys))
    out += struct.pack(f">{len(ends)}H", *ends) + b"\0\0" + bytes([1] * len(points))
    for coords in (xs, ys):
        last = 0
        for v in coords:
            out += struct.pack(">h", v - last)
            last = v
    return out


def variable_font():
    """SableTestVar.ttf: axes wght (100 to 900, 400 the default) and wdth
    (50 to 200, 100), avar bending wght, and three glyphs: .notdef, `I` (a
    bar of six points) and `L`, a composite of `I` moved right. gvar moves
    `I` with a shared tuple over all its points, a tuple of its own on
    private points (the others interpolated), and an intermediate one, and
    moves `L`'s component; HVAR widens both through an index map."""
    bar = [(100, 0), (100, 350), (100, 700), (200, 700), (200, 350), (200, 0)]
    glyphs = [b"", simple_glyph([bar]), struct.pack(">hhhhhHHhh", -1, 150, 0, 250, 700, 0x0003, 1, 50, 0)]
    advances = [500, 300, 400]
    glyf, loca = b"", [0]
    for g in glyphs:
        glyf += g + b"\0" * (-len(g) % 4)
        loca.append(len(glyf))
    t = {}
    t["head"] = struct.pack(">IIIIHHqqhhhhHHhhh", 0x00010000, 0x00010000, 0, 0x5F0F3CF5, 3, 1000, 0, 0,
                            0, 0, 250, 700, 0, 8, 2, 1, 0)
    t["hhea"] = struct.pack(">Ihhh" + "H" + "hhh" + "hhh" + "hhhhh" + "H", 0x00010000, 800, -200, 0, 500,
                            0, 0, 250, 1, 0, 0, 0, 0, 0, 0, 0, 3)
    t["maxp"] = struct.pack(">IH", 0x00005000, 3)
    t["hmtx"] = b"".join(struct.pack(">Hh", a, 0) for a in advances)
    t["loca"] = struct.pack(">4I", *loca)
    t["glyf"] = glyf
    t["cmap"] = cmap_of({ord("I"): 1, ord("L"): 2})
    names = {1: "Sable Test Var", 2: "Regular", 4: "Sable Test Var Regular"}
    records, data = [], b""
    for nid in sorted(names):
        raw = names[nid].encode("utf-16-be")
        records.append(struct.pack(">HHHHHH", 3, 1, 0x409, nid, len(raw), len(data)))
        data += raw
    t["name"] = struct.pack(">HHH", 0, len(records), 6 + 12 * len(records)) + b"".join(records) + data
    t["post"] = struct.pack(">IIhhIIIII", 0x00030000, 0, -100, 50, 0, 0, 0, 0, 0)
    axes = [(b"wght", 100, 400, 900), (b"wdth", 50, 100, 200)]
    t["fvar"] = struct.pack(">HHHHHHHH", 1, 0, 16, 2, 2, 20, 0, 12) + b"".join(
        struct.pack(">4siiiHH", tag, low << 16, mid << 16, high << 16, 0, 256) for tag, low, mid, high in axes)
    maps = [[(-1, -1), (0, 0), (0.5, 0.25), (1, 1)], [(-1, -1), (0, 0), (1, 1)]]
    t["avar"] = struct.pack(">HHHH", 1, 0, 0, 2) + b"".join(
        struct.pack(">H", len(m)) + b"".join(f2(a) + f2(b) for a, b in m) for m in maps)
    # gvar: one shared tuple, wght at its most.
    shared = f2(1) + f2(0)
    n = len(bar) + 4
    # `I`: all points at wght 1; points 2 and 5 alone at wdth 1 (the
    # others interpolated); all again between wght 0 and 1, peaking at 0.5.
    tuples = [
        (struct.pack(">H", 0), pack_deltas([-30, -30, -30, 30, 30, 30, 0, 300, 0, 0]) + pack_deltas([0] * n)),
        (struct.pack(">H", 0xA000) + f2(0) + f2(1), pack_points([2, 5]) + pack_deltas([0, 100]) + pack_deltas([40, 0])),
        (struct.pack(">H", 0xC000) + f2(0.5) + f2(0) + f2(0) + f2(0) + f2(1) + f2(0), pack_deltas([0] * n) + pack_deltas([50] * 6 + [0] * 4)),
    ]
    variations = []
    body = b""
    headers = b""
    for header, serial in tuples:
        headers += struct.pack(">H", len(serial)) + header
        body += serial
    variations.append(struct.pack(">HH", len(tuples), 4 + len(headers)) + headers + body)
    # `L`: its component 20 to the right at wght 1, all points shared.
    serial = pack_points([]) + pack_deltas([20, 0, 0, 0, 0]) + pack_deltas([0] * 5)
    variations.append(struct.pack(">HH", 0x8001, 4 + 4) + struct.pack(">HH", len(serial) - 1, 0) + serial)
    blobs, offsets = b"", [0]
    for v in [b""] + variations:
        blobs += v + b"\0" * (-len(v) % 2)
        offsets.append(len(blobs))
    offsets = offsets[1:]
    offsets = [0] + offsets
    table_head = 20 + 4 * 4
    t["gvar"] = struct.pack(">HHHHIHHI", 1, 0, 2, 1, table_head, 3, 1, table_head + len(shared)) + \
        struct.pack(">4I", *offsets) + shared + blobs
    # HVAR: regions wght 1 and wdth 1; rows of a word and a byte delta;
    # glyphs 1 and 2 share row 1.
    regions = struct.pack(">HH", 2, 2) + f2(0) + f2(1) + f2(1) + f2(0) + f2(0) + f2(0) + \
        f2(0) + f2(0) + f2(0) + f2(0) + f2(1) + f2(1)
    rows = struct.pack(">HHH", 2, 1, 2) + struct.pack(">HH", 0, 1) + struct.pack(">hb", 0, 0) + struct.pack(">hb", 300, 20)
    store = struct.pack(">HIHI", 1, 12, 1, 12 + len(regions)) + regions + rows
    mapping = struct.pack(">BBH", 0, 0x00, 3) + bytes([0, 1, 1])
    t["HVAR"] = struct.pack(">HHIIII", 1, 0, 20, 20 + len(store), 0, 0) + store + mapping
    return sfnt(t)


# The designs SableTestVarCff.expected has each glyph's advance and outline at.
CFF2_DESIGNS = [(400, 100), (900, 100), (650, 100), (775, 125), (400, 200), (100, 50), (250, 150), (900, 200)]


def variable_cff_font():
    """SableTestVarCff.otf: cff.py's CFF2_GLYPHS, of the axes of
    SableTestVar.ttf without its avar, and HVAR by glyph."""
    glyphs = cfflib.CFF2_GLYPHS
    n = len(glyphs)
    advances = [g[2] for g in glyphs]
    t = {"CFF2": cfflib.cff2_table()}
    t["head"] = struct.pack(">IIIIHHQQhhhhHHhhh", 0x00010000, 0x00010000, 0, 0x5F0F3CF5, 3, 1000, 0, 0,
                            0, 0, 800, 700, 0, 8, 2, 0, 0)
    t["hhea"] = struct.pack(">IhhhHhhhhhhhhhhhH", 0x00010000, 800, -200, 0, max(advances), 0, 0, 0, 1, 0, 0,
                            0, 0, 0, 0, 0, n)
    t["maxp"] = struct.pack(">IH", 0x00005000, n)
    t["hmtx"] = b"".join(struct.pack(">Hh", a, 0) for a in advances)
    t["cmap"] = cmap_of({ord(g[0]): k for k, g in enumerate(glyphs) if g[0]})
    records, data = [], b""
    for nid, text in ((1, "Sable Test Var Cff"), (2, "Regular")):
        raw = text.encode("utf-16-be")
        records.append(struct.pack(">HHHHHH", 3, 1, 0x409, nid, len(raw), len(data)))
        data += raw
    t["name"] = struct.pack(">HHH", 0, len(records), 6 + 12 * len(records)) + b"".join(records) + data
    t["post"] = struct.pack(">IihhIIIII", 0x00030000, 0, -100, 50, 0, 0, 0, 0, 0)
    axes = [(b"wght", 100, 400, 900), (b"wdth", 50, 100, 200)]
    t["fvar"] = struct.pack(">HHHHHHHH", 1, 0, 16, 2, 2, 20, 0, 12) + b"".join(
        struct.pack(">4siiiHH", tag, low << 16, mid << 16, high << 16, 0, 256) for tag, low, mid, high in axes)
    t["HVAR"] = struct.pack(">HHIIII", 1, 0, 20, 0, 0, 0) + cfflib.variation_store([([0], [[g[3]] for g in glyphs])])
    return sfnt(t)


def variable_cff_expected():
    """Each glyph's advance and outline at each of CFF2_DESIGNS."""
    def normalized(v, low, mid, high):
        return round(((v - mid) / (mid - low) if v < mid else (v - mid) / (high - mid)) * 16384) / 16384
    lines = []
    for wght, wdth in CFF2_DESIGNS:
        place = (normalized(wght, 100, 400, 900), normalized(wdth, 50, 100, 200))
        lines.append(f"design {wght} {wdth}")
        for k, (_, _, advance, delta, _) in enumerate(cfflib.CFF2_GLYPHS):
            path = "error" if k >= len(cfflib.CFF2_GLYPHS) - cfflib.CFF2_MALFORMED else path_text(cfflib.cff2_outline(k, place))
            lines.append(f"glyph {k} {math.floor(advance + delta * cfflib.cff2_scalars(place)[0] + 0.5)} 0 {path}".rstrip())
    return lines


# Golden renders of text.

def texts():
    """golden/text.txt's lines: name, width, height, font, size, x, y,
    color, and the text (the crossings are FontTests')."""
    found = []
    for line in (GOLDEN / "text.txt").read_text(encoding="utf-8").splitlines():
        if not line.strip() or line.startswith("#"):
            continue
        w = line.split(" ", 9)
        found.append({"name": w[0], "width": int(w[1]), "height": int(w[2]), "font": w[4],
                      "size": float(w[5]), "x": float(w[6]), "y": float(w[7]), "color": w[8], "text": w[9]})
    return found


def laid_out(font, text, size, x, y):
    """The text's outlines as path data in pixels: each glyph's outline
    scaled by size / unitsPerEm, y flipped, at its pen position."""
    scale = size / font.units
    pen = 0
    glyphs = [font.cmap.get(ord(c), 0) for c in text]
    parts = []
    for k, g in enumerate(glyphs):
        ox = x + pen * scale
        for e in font.outline(g):
            vals = e[1:]
            pts = [(ox + vals[i] * scale, y - vals[i + 1] * scale) for i in range(0, len(vals), 2)]
            parts.append(e[0] + "".join(f" {px!r} {py!r}" for px, py in pts))
        pen += font.advances[g]
        if k + 1 < len(glyphs):
            pen += font.kern.get((g, glyphs[k + 1]), 0)
    return " ".join(parts)


def check(paths):
    sys.path.insert(0, str(HERE.parent))
    import tempfile
    from common import Tally, ask, build
    program = build(HERE / "fontanswer.sb")
    tally = Tally()
    with tempfile.TemporaryDirectory(prefix="sable-font-") as scratch:
        requests = []
        expected = []
        for k, path in enumerate(paths):
            out = pathlib.Path(scratch) / f"{k}.txt"
            requests.append(f"describe\t{path}\t{out}")
            try:
                expected.append((path, out, describe(Font(pathlib.Path(path).read_bytes()))))
            except Bad as why:
                expected.append((path, out, str(why)))
        for (path, out, want), answer in zip(expected, ask(program, requests)):
            name = pathlib.Path(path).name
            if isinstance(want, str):
                if answer.startswith("error"):
                    tally.check("refused", True, name)
                else:
                    tally.check("refused", False, f"{name}: the reader refuses it ({want}), Sable reads it")
                continue
            if answer.startswith("error"):
                tally.check("font", False, f"{name}: {answer}")
                continue
            got = out.read_text(encoding="utf-8").splitlines()
            for k, line in enumerate(want):
                part = line.split(" ", 1)[0]
                have = got[k] if k < len(got) else "nothing"
                tally.check(part, same(line, have), f"{name}: reader '{line[:200]}', Sable '{have[:200]}'")
            tally.check("lines", len(got) == len(want), f"{name}: {len(got)} lines, the reader's {len(want)}")
    tally.finish()


def subsets(paths):
    sys.path.insert(0, str(HERE.parent))
    import tempfile
    from common import Tally, ask, build
    program = build(HERE / "fontanswer.sb")
    tally = Tally()
    cases = [("1", 1), ("1", 7), ("0", 7)]
    with tempfile.TemporaryDirectory(prefix="sable-subset-") as scratch:
        requests = []
        for k, path in enumerate(paths):
            for retain, step in cases:
                out = pathlib.Path(scratch) / f"{k}-{retain}-{step}.font"
                requests.append((path, out, f"subset\t{path}\t{out}\t{retain}\t{step}"))
        for (path, out, _), answer in zip(requests, ask(program, [r[2] for r in requests])):
            name = f"{pathlib.Path(path).name} {out.stem}"
            if answer != "ok":
                tally.check("subset", False, f"{name}: {answer}")
                continue
            data = out.read_bytes()
            tally.check("checksums", checksums_verify(data), name)
            original = Font(pathlib.Path(path).read_bytes())
            sub = Font(data)
            olds = [int(v) for v in pathlib.Path(str(out) + ".map").read_text(encoding="utf-8").split()]
            tally.check("count", len(olds) == sub.glyph_count, f"{name}: {len(olds)} for {sub.glyph_count}")
            for new, old in enumerate(olds):
                if old < 0:
                    continue
                was, now = outline_text(original, old), outline_text(sub, new)
                # A glyph with no outline to read may be left empty.
                same_glyph = (sub.advances[new] == original.advances[old] and sub.bearings[new] == original.bearings[old]
                              and (now == was or was == "error" and now == ""))
                tally.check("glyph", same_glyph, f"{name}: glyph {new}, once {old}")
            new_of = {old: new for new, old in enumerate(olds) if old >= 0}
            for c, g in original.cmap.items():
                if g in new_of and g != 0:
                    tally.check("cmap", sub.cmap.get(c) == new_of[g], f"{name}: U+{c:04X}")
    tally.finish()


def checksums_verify(data):
    count = struct.unpack_from(">H", data, 4)[0]
    for k in range(count):
        tag, sum_, at, length = struct.unpack_from(">4sIII", data, 12 + 16 * k)
        table = bytearray(data[at:at + length])
        if tag == b"head":
            table[8:12] = b"\0\0\0\0"
        if checksum(bytes(table)) != sum_:
            return False
    return checksum(data) == 0xB1B0AFBA


def same(a, b):
    """Lines equal, numbers within 1/1000."""
    x, y = a.split(" "), b.split(" ")
    if len(x) != len(y):
        return False
    for p, q in zip(x, y):
        if p == q:
            continue
        try:
            if abs(float(p) - float(q)) > 0.001:
                return False
        except ValueError:
            return False
    return True


def main(args):
    sys.path.insert(0, str(HERE.parent))
    from common import parser
    arguments = parser(__doc__)
    commands = arguments.add_subparsers(dest="command", required=True, metavar="<command>")

    def command(name, *wanted, **more):
        made = commands.add_parser(name)
        for what in wanted:
            made.add_argument(what, type=str if what in ("text", "family") else pathlib.Path, **(more if what == wanted[-1] else {}))

    command("check", "font", nargs="+")
    command("subsets", "font", nargs="+")
    command("expect", "font", "out")
    command("subset", "font", "out", "text", "family", nargs="?")
    command("collection", "out", "font", nargs="+")
    command("ops", "out")
    command("variable", "out")
    command("variable-cff", "out")
    options = arguments.parse_args(args)
    if options.command == "check":
        check(options.font)
    elif options.command == "subsets":
        subsets(options.font)
    elif options.command == "expect":
        options.out.write_text("\n".join(describe(Font(options.font.read_bytes()))) + "\n", encoding="utf-8", newline="\n")
    elif options.command == "subset":
        options.out.write_bytes(subset(Font(options.font.read_bytes()), options.text, options.family))
    elif options.command == "collection":
        options.out.write_bytes(collection([font.read_bytes() for font in options.font]))
    elif options.command == "ops":
        options.out.write_bytes(ops_font())
    elif options.command == "variable-cff":
        options.out.write_bytes(variable_cff_font())
        options.out.with_suffix(".expected").write_text("\n".join(variable_cff_expected()) + "\n", encoding="utf-8", newline="\n")
    else:
        options.out.write_bytes(variable_font())
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
