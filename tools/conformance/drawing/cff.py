"""The CFF table of an OpenType font, read and subset apart from Sable.Drawing.

Written from Adobe's Technical Notes #5176 (the Compact Font Format) and
#5177 (Type 2 charstrings). `Cff` reads the table and runs a glyph's
charstring to path elements (M, L, C, Z) in font units; `subset_cff` writes
a table of some of its glyphs, numbered anew, its subroutines kept where
they are (so that their bias is the same) and those no kept glyph calls
made empty. Plain Python: nothing in the fonts is run but as a charstring
is, by the interpreter below.
"""

import struct


class Bad(Exception):
    """The table is malformed, or uses what this reader does not read."""


def read_index(data, at):
    """The INDEX at `at`: its items as (start, end), and where it ends."""
    if at < 0 or at + 2 > len(data):
        raise Bad("INDEX cut")
    count = struct.unpack_from(">H", data, at)[0]
    if count == 0:
        return [], at + 2
    if at + 3 > len(data):
        raise Bad("INDEX cut")
    size = data[at + 2]
    if not 1 <= size <= 4:
        raise Bad("INDEX offset size")
    base = at + 3 + (count + 1) * size - 1
    if base + 1 > len(data):
        raise Bad("INDEX offsets cut")
    offsets = [int.from_bytes(data[at + 3 + k * size:at + 3 + (k + 1) * size], "big") for k in range(count + 1)]
    if offsets[0] != 1:
        raise Bad("INDEX first offset")
    if base + offsets[-1] > len(data):
        raise Bad("INDEX data cut")
    items = []
    for a, b in zip(offsets, offsets[1:]):
        if a > b:
            raise Bad("INDEX offsets out of order")
        items.append((base + a, base + b))
    return items, base + offsets[-1]


def read_dict(data, start, end):
    """A DICT: a list of (operator, operands, the operands' bytes)."""
    entries = []
    operands = []
    first = start
    at = start
    while at < end:
        b = data[at]
        if b <= 21:
            op = b
            at += 1
            if b == 12:
                if at >= end:
                    raise Bad("DICT escape cut")
                op = 1200 + data[at]
                at += 1
            entries.append((op, operands, bytes(data[first:at - (2 if op >= 1200 else 1)])))
            operands = []
            first = at
            continue
        if b == 30:
            text = ""
            at += 1
            done = False
            while not done:
                if at >= end:
                    raise Bad("DICT real cut")
                for nibble in (data[at] >> 4, data[at] & 15):
                    if nibble == 15:
                        done = True
                        break
                    if nibble == 13:
                        raise Bad("DICT real nibble")
                    text += {10: ".", 11: "E", 12: "E-", 14: "-"}.get(nibble, str(nibble))
                at += 1
            try:
                operands.append(float(text or "0"))
            except ValueError:
                raise Bad("DICT real")
        elif 32 <= b <= 246:
            operands.append(b - 139)
            at += 1
        elif 247 <= b <= 254:
            if at + 2 > end:
                raise Bad("DICT number cut")
            w = data[at + 1]
            operands.append((b - 247) * 256 + w + 108 if b <= 250 else -(b - 251) * 256 - w - 108)
            at += 2
        elif b == 28:
            if at + 3 > end:
                raise Bad("DICT number cut")
            operands.append(struct.unpack_from(">h", data, at + 1)[0])
            at += 3
        elif b == 29:
            if at + 5 > end:
                raise Bad("DICT number cut")
            operands.append(struct.unpack_from(">i", data, at + 1)[0])
            at += 5
        else:
            raise Bad("DICT byte")
        if len(operands) > 48:
            raise Bad("DICT operands")
    return entries


def lookup(entries, op, default=None):
    for o, operands, _ in entries:
        if o == op:
            return operands
    return default


def standard_sid(code):
    """The StandardEncoding's string of a code (#5176, appendix B)."""
    table = {}
    for c in range(32, 127):
        table[c] = c - 31
    sids = iter(range(96, 150))
    for c in list(range(161, 176)) + [177, 178, 179, 180, 182, 183, 184, 185, 186, 187, 188, 189, 191,
                                      193, 194, 195, 196, 197, 198, 199, 200, 202, 203, 205, 206, 207, 208,
                                      225, 227, 232, 233, 234, 235, 241, 245, 248, 249, 250, 251]:
        table[c] = next(sids)
    return table.get(code, 0)


class Private:
    def __init__(self, data, entries):
        self.default = 0
        self.nominal = 0
        self.subrs = []
        self.entries = []
        self.at = None
        place = lookup(entries, 18)
        if place is None:
            return
        if len(place) != 2:
            raise Bad("Private operands")
        size, at = int(place[0]), int(place[1])
        if size < 0 or at < 0 or at + size > len(data):
            raise Bad("Private cut")
        self.at = at
        self.entries = read_dict(data, at, at + size)
        self.default = lookup(self.entries, 20, [0])[0]
        self.nominal = lookup(self.entries, 21, [0])[0]
        subrs = lookup(self.entries, 19)
        if subrs is not None:
            self.subrs, _ = read_index(data, at + int(subrs[0]))


class Cff:
    def __init__(self, data, glyphs):
        self.data = data
        try:
            self.read(data, glyphs)
        except (IndexError, TypeError, OverflowError, struct.error) as why:
            # An offset past the table's end, or an operator without its operands.
            raise Bad(f"CFF cut: {why}") from None

    def read(self, data, glyphs):
        if len(data) < 4:
            raise Bad("CFF header cut")
        if data[0] != 1:
            raise Bad("CFF version")
        names, at = read_index(data, data[2])
        tops, at = read_index(data, at)
        self.strings, at = read_index(data, at)
        self.gsubrs, at = read_index(data, at)
        self.names = [bytes(data[a:b]) for a, b in names]
        if not tops:
            raise Bad("no Top DICT")
        self.top = read_dict(data, *tops[0])
        if lookup(self.top, 1206, [2])[0] != 2:
            raise Bad("charstring type")
        where = lookup(self.top, 17)
        if where is None:
            raise Bad("no CharStrings")
        self.charstrings, _ = read_index(data, int(where[0]))
        if len(self.charstrings) != glyphs:
            raise Bad("charstring count")
        self.cid = lookup(self.top, 1230) is not None
        if self.cid:
            fonts, _ = read_index(data, int(lookup(self.top, 1236)[0]))
            self.fonts = [read_dict(data, a, b) for a, b in fonts]
            self.privates = [Private(data, f) for f in self.fonts]
            self.select = self.read_select(int(lookup(self.top, 1237)[0]), glyphs, len(self.privates))
        else:
            self.fonts = []
            self.privates = [Private(data, self.top)]
            self.select = [0] * glyphs
        self.charset = self.read_charset(int(lookup(self.top, 15, [0])[0]), glyphs)

    def read_select(self, at, glyphs, fonts):
        data = self.data
        if at < 0:
            raise Bad("FDSelect offset")
        fmt = data[at]
        if fmt == 0:
            out = list(data[at + 1:at + 1 + glyphs])
            if len(out) != glyphs:
                raise Bad("FDSelect cut")
        elif fmt == 3:
            n = struct.unpack_from(">H", data, at + 1)[0]
            out = []
            for k in range(n):
                first, fd, nxt = struct.unpack_from(">HBH", data, at + 3 + 3 * k)
                if first != len(out) or nxt <= first:
                    raise Bad("FDSelect range")
                out += [fd] * (nxt - first)
            if len(out) != glyphs:
                raise Bad("FDSelect glyphs")
        else:
            raise Bad("FDSelect format")
        if any(fd >= fonts for fd in out):
            raise Bad("FDSelect font")
        return out

    def read_charset(self, at, glyphs):
        """Each glyph's string (or CID): ISOAdobe's for 0."""
        if at < 0:
            raise Bad("charset offset")
        if at == 0:
            return list(range(glyphs))
        if at <= 2:
            return None
        data = self.data
        fmt = data[at]
        out = [0]
        at += 1
        while len(out) < glyphs:
            if fmt == 0:
                out.append(struct.unpack_from(">H", data, at)[0])
                at += 2
            elif fmt in (1, 2):
                first = struct.unpack_from(">H", data, at)[0]
                left = data[at + 2] if fmt == 1 else struct.unpack_from(">H", data, at + 2)[0]
                out += range(first, first + left + 1)
                at += 3 if fmt == 1 else 4
            else:
                raise Bad("charset format")
        return out[:glyphs]

    def glyph_of_sid(self, sid):
        if self.charset is None:
            raise Bad("expert charset")
        if sid == 0:
            return 0
        if sid in self.charset:
            return self.charset.index(sid)
        raise Bad("seac glyph")

    def outline(self, glyph, calls=None):
        """The glyph's path elements; `calls`, if given, gathers the
        subroutines it calls: ("g", i) and ("l", fd, i)."""
        if not 0 <= glyph < len(self.charstrings):
            raise Bad("glyph")
        out = []
        run = Run(self, self.select[glyph], out, calls)
        seac = run.start(self.charstrings[glyph])
        if seac:
            if self.cid:
                raise Bad("seac in a CID font")
            adx, ady, bchar, achar = seac
            out.clear()
            for g, dx, dy in ((self.glyph_of_sid(standard_sid(bchar)), 0, 0),
                              (self.glyph_of_sid(standard_sid(achar)), adx, ady)):
                part = Run(self, self.select[g], [], calls)
                if part.start(self.charstrings[g]):
                    raise Bad("nested seac")
                for e in part.out:
                    vals = list(e[1:])
                    for i in range(0, len(vals), 2):
                        vals[i] += dx
                        vals[i + 1] += dy
                    out.append((e[0], *vals))
        return out


def bias(count):
    return 107 if count < 1240 else (1131 if count < 33900 else 32768)


class Run:
    """One charstring's run: a stack, the hints counted, the point."""

    def __init__(self, cff, fd, out, calls, most=48):
        self.cff = cff
        self.most = most
        self.fd = fd
        self.private = cff.privates[fd]
        self.out = out
        self.calls = calls
        self.stack = []
        self.transient = [0.0] * 32
        self.x = self.y = 0.0
        self.stems = 0
        self.width_done = False
        self.drawing = False
        self.ended = False
        self.seac = None

    def start(self, span):
        self.program(span, 0)
        if self.seac:
            return self.seac
        if not self.ended:
            raise Bad("no endchar")
        return None

    def take_width(self, extra):
        if not self.width_done:
            self.width_done = True
            if extra and self.stack:
                self.width = self.private.nominal + self.stack.pop(0)

    def move(self, dx, dy):
        if self.drawing:
            self.out.append(("Z",))
        self.x += dx
        self.y += dy
        self.out.append(("M", self.x, self.y))
        self.drawing = True

    def line(self, dx, dy):
        if not self.drawing:
            raise Bad("draw before move")
        self.x += dx
        self.y += dy
        self.out.append(("L", self.x, self.y))

    def curve(self, a, b, c, d, e, f):
        if not self.drawing:
            raise Bad("draw before move")
        x1, y1 = self.x + a, self.y + b
        x2, y2 = x1 + c, y1 + d
        self.x, self.y = x2 + e, y2 + f
        self.out.append(("C", x1, y1, x2, y2, self.x, self.y))

    def program(self, span, depth):
        """Runs the bytes until return or endchar: True when it ended."""
        if depth > 10:
            raise Bad("subroutines too deep")
        data = self.cff.data
        at, end = span
        while at < end:
            b = data[at]
            at += 1
            if b == 28 or b >= 32:
                if b == 28:
                    if at + 2 > end:
                        raise Bad("number cut")
                    v = struct.unpack_from(">h", data, at)[0]
                    at += 2
                elif b <= 246:
                    v = b - 139
                elif b <= 254:
                    if at + 1 > end:
                        raise Bad("number cut")
                    w = data[at]
                    at += 1
                    v = (b - 247) * 256 + w + 108 if b <= 250 else -(b - 251) * 256 - w - 108
                else:
                    if at + 4 > end:
                        raise Bad("number cut")
                    v = struct.unpack_from(">i", data, at)[0] / 65536
                    at += 4
                if len(self.stack) >= self.most:
                    raise Bad("stack")
                self.stack.append(v)
                continue
            if b == 12:
                if at >= end:
                    raise Bad("escape cut")
                self.escape(data[at])
                at += 1
                continue
            if b == 10 or b == 29:
                if not self.stack:
                    raise Bad("call of nothing")
                subrs = self.private.subrs if b == 10 else self.cff.gsubrs
                i = int(self.stack.pop()) + bias(len(subrs))
                if not 0 <= i < len(subrs):
                    raise Bad("subroutine index")
                if self.calls is not None:
                    self.calls.add(("l", self.fd, i) if b == 10 else ("g", i))
                if self.program(subrs[i], depth + 1):
                    return True
                continue
            if b == 11:
                if depth == 0:
                    raise Bad("return at the top")
                return False
            if b == 19 or b == 20:
                self.stems_op()
                at += (self.stems + 7) // 8
                if at > end:
                    raise Bad("hintmask cut")
                continue
            if self.operator(b):
                return True
        return False

    def stems_op(self):
        self.take_width(len(self.stack) % 2 == 1)
        self.stems += len(self.stack) // 2
        self.stack = []

    def operator(self, b):
        s = self.stack
        n = len(s)
        if b in (1, 3, 18, 23):
            self.stems_op()
            return False
        if b == 21:
            self.take_width(n > 2)
            if len(s) < 2:
                raise Bad("rmoveto")
            self.move(s[0], s[1])
        elif b in (4, 22):
            self.take_width(n > 1)
            if not s:
                raise Bad("hmoveto")
            self.move(s[0], 0) if b == 22 else self.move(0, s[0])
        elif b == 5:
            if n < 2 or n % 2:
                raise Bad("rlineto")
            for k in range(0, n, 2):
                self.line(s[k], s[k + 1])
        elif b in (6, 7):
            if n < 1:
                raise Bad("hlineto")
            for k in range(n):
                if (k % 2 == 0) == (b == 6):
                    self.line(s[k], 0)
                else:
                    self.line(0, s[k])
        elif b == 8:
            if n < 6 or n % 6:
                raise Bad("rrcurveto")
            for k in range(0, n, 6):
                self.curve(*s[k:k + 6])
        elif b == 24:
            if n < 8 or (n - 2) % 6:
                raise Bad("rcurveline")
            for k in range(0, n - 2, 6):
                self.curve(*s[k:k + 6])
            self.line(s[-2], s[-1])
        elif b == 25:
            if n < 8 or n % 2:
                raise Bad("rlinecurve")
            for k in range(0, n - 6, 2):
                self.line(s[k], s[k + 1])
            self.curve(*s[-6:])
        elif b in (26, 27):
            if n < 4 or n % 4 > 1:
                raise Bad("vvcurveto")
            first = s[0] if n % 4 else 0
            for k in range(n % 4, n, 4):
                a, c, d, e = s[k:k + 4]
                if b == 26:
                    self.curve(first, a, c, d, 0, e)
                else:
                    self.curve(a, first, c, d, e, 0)
                first = 0
        elif b in (30, 31):
            if n < 4 or n % 4 > 1:
                raise Bad("vhcurveto")
            horizontal = b == 31
            for k in range(0, n - n % 4, 4):
                a, c, d, e = s[k:k + 4]
                f = s[k + 4] if k + 5 == n else 0
                if horizontal:
                    self.curve(a, 0, c, d, f, e)
                else:
                    self.curve(0, a, c, d, e, f)
                horizontal = not horizontal
        elif b == 14:
            self.take_width(n in (1, 5))
            s = self.stack
            if len(s) == 4:
                if self.drawing:
                    raise Bad("seac after an outline")
                self.seac = (s[0], s[1], int(s[2]), int(s[3]))
                self.ended = True
                return True
            if s:
                raise Bad("endchar operands")
            if self.drawing:
                self.out.append(("Z",))
                self.drawing = False
            self.ended = True
            return True
        else:
            raise Bad(f"operator {b}")
        self.stack = []
        return False

    def escape(self, op):
        s = self.stack
        n = len(s)
        if op == 35:
            if n != 13:
                raise Bad("flex")
            self.curve(*s[0:6])
            self.curve(*s[6:12])
        elif op == 34:
            if n != 7:
                raise Bad("hflex")
            dx1, dx2, dy2, dx3, dx4, dx5, dx6 = s
            self.curve(dx1, 0, dx2, dy2, dx3, 0)
            self.curve(dx4, 0, dx5, -dy2, dx6, 0)
        elif op == 36:
            if n != 9:
                raise Bad("hflex1")
            dx1, dy1, dx2, dy2, dx3, dx4, dx5, dy5, dx6 = s
            self.curve(dx1, dy1, dx2, dy2, dx3, 0)
            self.curve(dx4, 0, dx5, dy5, dx6, -(dy1 + dy2 + dy5))
        elif op == 37:
            if n != 11:
                raise Bad("flex1")
            sx = sum(s[0:10:2])
            sy = sum(s[1:10:2])
            self.curve(*s[0:6])
            if abs(sx) > abs(sy):
                self.curve(s[6], s[7], s[8], s[9], s[10], -sy)
            else:
                self.curve(s[6], s[7], s[8], s[9], -sx, s[10])
        else:
            self.arithmetic(op)
            return
        self.stack = []

    def arithmetic(self, op):
        s = self.stack
        binary = {3: lambda a, b: 1 if a and b else 0, 4: lambda a, b: 1 if a or b else 0,
                  10: lambda a, b: a + b, 11: lambda a, b: a - b, 24: lambda a, b: a * b,
                  15: lambda a, b: 1 if a == b else 0,
                  12: lambda a, b: a / b if b else (float("nan") if a == 0 else float("inf") * (1 if a > 0 else -1))}
        unary = {5: lambda a: 1 if a == 0 else 0, 9: abs, 14: lambda a: -a,
                 26: lambda a: a ** 0.5 if a >= 0 else float("nan")}
        if op in binary:
            if len(s) < 2:
                raise Bad("arithmetic")
            b = s.pop()
            a = s.pop()
            s.append(binary[op](a, b))
        elif op in unary:
            if not s:
                raise Bad("arithmetic")
            s[-1] = unary[op](s[-1])
        elif op == 27:
            if not s or len(s) >= 48:
                raise Bad("dup")
            s.append(s[-1])
        elif op == 18:
            if not s:
                raise Bad("drop")
            s.pop()
        elif op == 28:
            if len(s) < 2:
                raise Bad("exch")
            s[-1], s[-2] = s[-2], s[-1]
        elif op == 29:
            if not s:
                raise Bad("index")
            i = max(int(s[-1]), 0)
            if i >= len(s) - 1:
                raise Bad("index")
            s[-1] = s[-2 - i]
        elif op == 30:
            if len(s) < 2:
                raise Bad("roll")
            count, shift = int(s[-2]), int(s[-1])
            del s[-2:]
            if not 0 <= count <= len(s):
                raise Bad("roll")
            if count:
                part = s[len(s) - count:]
                j = shift % count
                part = part[-j:] + part[:-j] if j else part
                s[len(s) - count:] = part
        elif op == 20:
            if len(s) < 2 or not 0 <= int(s[-1]) < 32:
                raise Bad("put")
            self.transient[int(s[-1])] = s[-2]
            del s[-2:]
        elif op == 21:
            if not s or not 0 <= int(s[-1]) < 32:
                raise Bad("get")
            s[-1] = self.transient[int(s[-1])]
        elif op == 22:
            if len(s) < 4:
                raise Bad("ifelse")
            s1, s2, v1, v2 = s[-4:]
            del s[-4:]
            s.append(s1 if v1 <= v2 else s2)
        else:
            raise Bad(f"operator 12 {op}")


# Subsetting.

def int5(v):
    return b"\x1d" + struct.pack(">i", v)


def number(v):
    """A DICT operand, as short as it goes."""
    if isinstance(v, float) and v != int(v):
        text = repr(v).replace("e-", "c").replace("e+", "b").replace("e", "b").replace(".", "a").replace("-", "e")
        nibbles = [int(ch, 16) for ch in text] + [15]
        if len(nibbles) % 2:
            nibbles.append(15)
        return b"\x1e" + bytes(nibbles[k] << 4 | nibbles[k + 1] for k in range(0, len(nibbles), 2))
    v = int(v)
    if -107 <= v <= 107:
        return bytes([v + 139])
    if 108 <= v <= 1131:
        v -= 108
        return bytes([(v >> 8) + 247, v & 0xFF])
    if -1131 <= v <= -108:
        v = -v - 108
        return bytes([(v >> 8) + 251, v & 0xFF])
    if -32768 <= v <= 32767:
        return b"\x1c" + struct.pack(">h", v)
    return int5(v)


def op_bytes(op):
    return bytes([12, op - 1200]) if op >= 1200 else bytes([op])


def index_bytes(items):
    if not items:
        return b"\0\0"
    offsets = [1]
    for item in items:
        offsets.append(offsets[-1] + len(item))
    size = 1 if offsets[-1] < 1 << 8 else 2 if offsets[-1] < 1 << 16 else 3 if offsets[-1] < 1 << 24 else 4
    return (struct.pack(">HB", len(items), size) + b"".join(o.to_bytes(size, "big") for o in offsets)
            + b"".join(items))


# Top DICT operators whose operand is a string: dropped, but for ROS's.
NAMES = {0, 1, 2, 3, 4, 1200, 1221, 1222, 1238}


def subset_cff(cff, keep, font_name):
    """A CFF table of the glyphs `keep` (old numbers, in the new order)."""
    data = cff.data
    calls = set()
    for g in keep:
        cff.outline(g, calls)
    # Subroutines are kept in their places; those no glyph calls are a
    # bare return. Calls within subroutines are found by the runs above.
    gsubrs = [bytes(data[a:b]) if ("g", i) in calls else b"\x0b" for i, (a, b) in enumerate(cff.gsubrs)]
    locals_ = [[bytes(data[a:b]) if ("l", fd, i) in calls else b"\x0b" for i, (a, b) in enumerate(p.subrs)]
               for fd, p in enumerate(cff.privates)]
    standard = 391
    strings = []

    def sid(old):
        if old < standard:
            return old
        a, b = cff.strings[old - standard]
        text = bytes(data[a:b])
        if text not in strings:
            strings.append(text)
        return standard + strings.index(text)

    charset_sids = [sid(cff.charset[g]) if not cff.cid else cff.charset[g] for g in keep[1:]]
    ros = lookup(cff.top, 1230)
    if ros is not None:
        ros = [sid(int(ros[0])), sid(int(ros[1])), ros[2]]
    used_fds = sorted({cff.select[g] for g in keep}) if cff.cid else [0]
    fd_new = {fd: k for k, fd in enumerate(used_fds)}
    charstrings = [bytes(data[a:b]) for a, b in (cff.charstrings[g] for g in keep)]

    def private_bytes(p, subrs_at):
        out = b""
        for op, operands, raw in p.entries:
            if op == 19:
                continue
            out += raw + op_bytes(op)
        if subrs_at is not None:
            out += int5(subrs_at) + op_bytes(19)
        return out

    # A Private DICT with its Subrs after it: the offset is its own size.
    privates = []
    for fd in used_fds:
        p = cff.privates[fd]
        has = bool(p.subrs)
        size = len(private_bytes(p, 0 if has else None))
        privates.append((private_bytes(p, size if has else None), index_bytes(locals_[fd]) if has else b""))

    def top_bytes(places):
        out = b""
        if ros is not None:
            out += number(ros[0]) + number(ros[1]) + number(ros[2]) + op_bytes(1230)
        for op, operands, raw in cff.top:
            if op in NAMES or op in (15, 16, 17, 18, 1230, 1236, 1237, 13, 14, 1220, 1235, 1214):
                continue
            out += raw + op_bytes(op)
        out += int5(places["charset"]) + op_bytes(15) + int5(places["charstrings"]) + op_bytes(17)
        if cff.cid:
            out += int5(places["fdarray"]) + op_bytes(1236) + int5(places["fdselect"]) + op_bytes(1237)
        else:
            out += int5(len(privates[0][0])) + int5(places["private0"]) + op_bytes(18)
        return out

    def fd_bytes(k, at):
        fd = used_fds[k]
        out = b""
        for op, operands, raw in cff.fonts[fd]:
            if op in NAMES or op == 18:
                continue
            out += raw + op_bytes(op)
        return out + int5(len(privates[k][0])) + int5(at) + op_bytes(18)

    zero = {"charset": 0, "charstrings": 0, "fdarray": 0, "fdselect": 0, "private0": 0}
    header = bytes([1, 0, 4, 4])
    name = index_bytes([font_name.encode("latin-1")])
    top_size = len(index_bytes([top_bytes(zero)]))
    string_index = None
    # The strings are known once the charset is: sid() above filled them.
    string_index = index_bytes(strings)
    gsubr_index = index_bytes(gsubrs)
    at = len(header) + len(name) + top_size + len(string_index) + len(gsubr_index)
    places = {}
    places["charset"] = at
    charset = bytes([0]) + b"".join(struct.pack(">H", s) for s in charset_sids)
    at += len(charset)
    fdselect = b""
    if cff.cid:
        places["fdselect"] = at
        ranges = []
        for g, old in enumerate(keep):
            fd = fd_new[cff.select[old]]
            if not ranges or ranges[-1][1] != fd:
                ranges.append((g, fd))
        fdselect = struct.pack(">BH", 3, len(ranges)) + b"".join(struct.pack(">HB", *r) for r in ranges)
        fdselect += struct.pack(">H", len(keep))
        at += len(fdselect)
    places["charstrings"] = at
    charstring_index = index_bytes(charstrings)
    at += len(charstring_index)
    fdarray = b""
    if cff.cid:
        places["fdarray"] = at
        sizes = len(index_bytes([fd_bytes(k, 0) for k in range(len(used_fds))]))
        private_at = at + sizes
        dicts = []
        for k in range(len(used_fds)):
            dicts.append(fd_bytes(k, private_at))
            private_at += len(privates[k][0]) + len(privates[k][1])
        fdarray = index_bytes(dicts)
        at += len(fdarray)
    else:
        places["private0"] = at
    top = index_bytes([top_bytes(places)])
    assert len(top) == top_size
    out = header + name + top + string_index + gsubr_index + charset + fdselect + charstring_index + fdarray
    for p, subrs in privates:
        out += p + subrs
    return out


# A font of every operator: tests/lib/Sable.Drawing/fonts/SableTestOps.otf.

OPS = {"hstem": 1, "vstem": 3, "vmoveto": 4, "rlineto": 5, "hlineto": 6, "vlineto": 7, "rrcurveto": 8,
       "callsubr": 10, "return": 11, "endchar": 14, "hstemhm": 18, "hintmask": 19, "cntrmask": 20,
       "rmoveto": 21, "hmoveto": 22, "vstemhm": 23, "rcurveline": 24, "rlinecurve": 25, "vvcurveto": 26,
       "hhcurveto": 27, "callgsubr": 29, "vhcurveto": 30, "hvcurveto": 31,
       "and": 1203, "or": 1204, "not": 1205, "abs": 1209, "add": 1210, "sub": 1211, "div": 1212,
       "neg": 1214, "eq": 1215, "drop": 1218, "put": 1220, "get": 1221, "ifelse": 1222, "random": 1223,
       "mul": 1224, "sqrt": 1226, "dup": 1227, "exch": 1228, "index": 1229, "roll": 1230,
       "vsindex": 15, "blend": 16, "hflex": 1234, "flex": 1235, "hflex1": 1236, "flex1": 1237}


def charstring(tokens):
    """Tokens as a charstring: numbers in each of the encodings (a float
    as 16.16, a large one as 28), operators by name, bytes as they are."""
    out = b""
    for t in tokens:
        if isinstance(t, bytes):
            out += t
        elif isinstance(t, str):
            op = OPS[t]
            out += bytes([12, op - 1200]) if op >= 1200 else bytes([op])
        elif isinstance(t, float):
            out += b"\xff" + struct.pack(">i", round(t * 65536))
        elif -107 <= t <= 107:
            out += bytes([t + 139])
        elif 108 <= t <= 1131:
            out += bytes([((t - 108) >> 8) + 247, (t - 108) & 0xFF])
        elif -1131 <= t <= -108:
            out += bytes([((-t - 108) >> 8) + 251, (-t - 108) & 0xFF])
        else:
            out += b"\x1c" + struct.pack(">h", t)
    return out


# The glyphs: their names' strings, advances and charstrings. 1 is 'A'
# (string 34) and 2 'acute' (125), which glyph 3's seac puts together (by
# their codes in the StandardEncoding, 65 and 194); from 9 on each is
# malformed one way.
OPS_GLYPHS = [
    (0, 500, [50, 0, "rmoveto", 400, "hlineto", 700, "vlineto", -400, "hlineto", "endchar"]),
    (34, 600, [100, 0, 0, "rmoveto", 300, 700, 300, -700, "rlineto", -150, 300, -300, 0, "rlineto", "endchar"]),
    (125, 500, [40, 600, "rmoveto", 80, 120, 60, -10, -100, -110, "rlineto", "endchar"]),
    (35, 500, [0, 150, 0, 65, 194, "endchar"]),
    # Hints and masks, and the curve families.
    (36, 520, [20, 10, 30, 400, 40, "hstemhm", 50, 20, "vstemhm", 60, 30, "hintmask", b"\xe0",
               100, 100, "rmoveto", 100, 0, 50, 50, 0, 100, "rrcurveto",
               10, 50, 20, 30, 40, 50, 20, 30, 40, "hhcurveto",
               15, 40, 20, 30, 50, "vvcurveto", "cntrmask", b"\xe0",
               -50, -20, -30, -40, -50, -20, -30, -40, 7, "hvcurveto",
               -40, -30, -20, -50, -40, -30, -20, -50, -6, "vhcurveto",
               30, 20, 10, 40, "hvcurveto", 30, 20, 10, 40, 5, "vhcurveto",
               10, 20, 30, 40, 50, 60, 70, 80, "rcurveline",
               10, 20, 30, 40, 50, 60, 70, 80, "rlinecurve", 25, 26, 27, 28, "vvcurveto",
               "endchar"]),
    # Stems before a mask, the width with them; flex in its four forms,
    # flex1 both ways.
    (37, 533, [33, 10, 20, "hstem", 30, 40, "vstem", 5, 6, "hintmask", b"\xc0",
               400, "hmoveto", 50, 10, 50, 20, 50, 0, 50, -20, 50, -10, 50, 0, 50, "flex",
               40, 30, 20, 40, 30, 20, 40, "hflex", 10, 20, 30, 40, 50, 60, 70, -30, 80, "hflex1",
               10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, "flex1",
               50, 10, 50, 10, 50, 10, 50, 10, 50, 10, 40, "flex1", "endchar"]),
    # Subroutines: local 0 calls 1, which has no return; the global calls
    # local 1 too; local 2 ends the glyph. Numbers of each size.
    (38, 500, [44, "vmoveto", -107, "callsubr", -107, "callgsubr", 2.5, -300, 1000, -1131, 5000, -5000,
               "rlineto", -105, "callsubr"]),
    # Arithmetic: the width and the point (6, 9) made by every operator.
    (39, 552, [3, 4, "add", 10, "mul", 2, "div", 1, "sub", 9, "sqrt", "add", 2, "neg", "abs", "add",
               7, "dup", "exch", "drop", "add",
               0, "put", 0, "get", 1, 2, 3, 3, 1, "roll", "add", "add", "add",
               1, 0, "and", 1, 0, "or", "add", 0, "not", "add", 5, 5, "eq", "add",
               11, 22, 3, 4, "ifelse", 1, "index", "exch", "drop", "add",
               9, 0, 1, "index", "exch", "drop", "drop",
               "rmoveto", 100, 100, "rlineto", "endchar"]),
    (40, 750, [250, "endchar"]),
    (41, 500, [1] * 49 + ["endchar"]),
    (42, 500, [10, 10, "rmoveto", 20, "vlineto"]),
    (43, 500, [10, 20, "rlineto", "endchar"]),
    (44, 500, [10, 10, "rmoveto", -104, "callsubr", "endchar"]),
    (45, 500, [10, 10, "rmoveto", 100, "callsubr", "endchar"]),
    (46, 500, [10, 10, "rmoveto", 0, "random", "endchar"]),
    (47, 500, [10, 10, "rmoveto", 10, 20, b"\x00", "endchar"]),
    (48, 500, [10, 10, "rmoveto", 1, 2, 3, "rrcurveto", "endchar"]),
    (49, 500, [10, 10, "rmoveto", "return"]),
    (50, 500, [5, "rmoveto", "endchar"]),
    (51, 500, [10, 10, "rmoveto", 0, 0, 65, 194, "endchar"]),
    (52, 500, [b"\x0c\x01"]),
    (53, 500, [10, 10, "rmoveto", 1, "index", "endchar"]),
]

# Local subroutines, of bias 107: 0 (-107) draws and calls 1 (-106), which
# has no return; 2 (-105) ends the glyph; 3 (-104) calls itself. The one
# global (-107) draws and calls local 1.
OPS_SUBRS = [[50, 50, "rlineto", -106, "callsubr", "return"], [30, -30, "rlineto"],
             [-20, -30, "rlineto", "endchar"], [-104, "callsubr", "return"]]
OPS_GSUBRS = [[60, 0, "rlineto", -106, "callsubr", "return"]]


def ops_cff():
    """The CFF table of OPS_GLYPHS, and their advances."""
    charstrings = [charstring(t) for _, _, t in OPS_GLYPHS]
    private = number(500) + op_bytes(20) + number(500) + op_bytes(21)
    private_size = len(private) + 6
    header = bytes([1, 0, 4, 4])
    name = index_bytes([b"SableTestOps"])
    strings = index_bytes([])
    gsubrs = index_bytes([charstring(t) for t in OPS_GSUBRS])

    def top(places):
        return (int5(places[0]) + op_bytes(15) + int5(places[1]) + op_bytes(17)
                + int5(private_size) + int5(places[2]) + op_bytes(18))

    at = len(header) + len(name) + len(index_bytes([top((0, 0, 0))])) + len(strings) + len(gsubrs)
    charset = bytes([0]) + b"".join(struct.pack(">H", sid) for sid, _, _ in OPS_GLYPHS[1:])
    charset_at = at
    at += len(charset)
    cs = index_bytes(charstrings)
    cs_at = at
    at += len(cs)
    private += int5(private_size) + op_bytes(19)
    assert len(private) == private_size
    out = header + name + index_bytes([top((charset_at, cs_at, at))]) + strings + gsubrs + charset + cs
    return out + private + index_bytes([charstring(t) for t in OPS_SUBRS]), [a for _, a, _ in OPS_GLYPHS]


# A variable font of CFF2 outlines: fonts/SableTestVarCff.otf.
#
# A number that varies is a tuple here, its default and then its delta for
# each region of the item variation data in use: data 0 has regions 0 (the
# first axis at its most), 1 (the second at its most) and 3 (the first at its
# least), data 1 has region 2 alone (the first axis, halfway there). `mixed`
# writes them with blend, and `at` as the numbers they are at a design, in a
# charstring that the interpreter above runs: one that knows no blend.

CFF2_REGIONS = [((0, 1, 1), (0, 0, 0)), ((0, 0, 0), (0, 1, 1)), ((0, 0.5, 1), (0, 0, 0)), ((-1, -1, 0), (0, 0, 0))]
CFF2_DATA = [[0, 1, 3], [2]]

# (character, Font DICT, advance, its delta for region 0, tokens); Font DICT
# 1's Private DICT says data 1. The last four are malformed.
CFF2_GLYPHS = [
    (None, 0, 500, 0, [50, 0, "rmoveto", 400, "hlineto", 700, "vlineto", -400, "hlineto"]),
    # Hints that vary before masks, and lines.
    ("A", 0, 600, 90, [(20, 5, 0, -5), 10, "hstemhm", 30, (40, 10, 10, 0), "hintmask", b"\xc0",
                       (100, -20, -40, 15), 0, "rmoveto", (150, 30, 60, -25), (700, 0, 0, 0), (150, 10.5, 60, -5), -700, "rlineto",
                       (-60, -20, 0, 10), (250, -30, -20, 20), (-180, 0, -100, 10), 0, "rlineto"]),
    # Curves, of the other data.
    ("B", 1, 550, 40, [(60, 31), (10, -3), "rmoveto", 0, (200, 20), (100, -50), 100, (200, 77), 0, "rrcurveto",
                       (100, 9), (-50, 5), (50, -5), (-100, 9), "hvcurveto", (-400, -35), "hlineto"]),
    # The data named in the charstring, and more numbers than CFF's 48.
    ("C", 0, 800, 10, [1, "vsindex", (40, 8), (20, -8), "rmoveto"] + [(7, 1), (11, -2), (13, 3), (-5, 4)] * 20 + ["rlineto"]),
    # Subroutines that blend, and end where their bytes do.
    ("D", 0, 700, 60, [(30, 10, 0, 0), "hmoveto", -107, "callsubr", -107, "callgsubr", (25, 1, 2, 3), "vlineto"]),
    ("E", 0, 650, 0, [(10, 5, 15, 25), "vmoveto", (50, 1, 2, 3), 10, 50, (20, 4, 4, 4), 50, 0, 50, -20, 50, -10, 50, 0, 50, "flex",
                      40, (30, 3, 3, 3), (20, -2, -2, -2), 40, 30, 20, 40, "hflex", 60, 70, "rlineto"]),
    (" ", 0, 250, 20, []),
    ("F", 0, 500, 0, [10, 10, "rmoveto", 1, 2, 9, "blend", "rlineto"]),
    ("G", 0, 500, 0, [10, 10, "rmoveto", 20, 20, "rlineto", "endchar"]),
    ("H", 0, 500, 0, [2, "vsindex", 10, 10, "rmoveto"]),
    ("I", 0, 500, 0, [1, 2, "add", 10, "rmoveto"]),
]
CFF2_SUBRS = [[(100, 20, 30, 40), 50, "rlineto", -106, "callsubr"], [(10, 1, 1, 1), 200, -40, (30, -6, 0, 6), "rlineto"]]
CFF2_GSUBRS = [[(-60, -1, -2, -3), "hlineto", -106, "callsubr"]]
CFF2_MALFORMED = 4


def mixed(tokens):
    """The tokens with each run of numbers that vary blended."""
    out = []
    k = 0
    while k < len(tokens):
        n = k
        while n < len(tokens) and isinstance(tokens[n], tuple):
            n += 1
        if n == k:
            out.append(tokens[k])
            k += 1
            continue
        out += [t[0] for t in tokens[k:n]] + [d for t in tokens[k:n] for d in t[1:]] + [n - k, "blend"]
        k = n
    return out


def at(tokens, scalars):
    """The tokens with each number that varies as it is at the design."""
    data = 1 if "vsindex" in tokens else 0
    if "vsindex" in tokens:
        tokens = tokens[tokens.index("vsindex") + 1:]
    out = []
    for t in tokens:
        if isinstance(t, tuple):
            regions = CFF2_DATA[data if len(t) == 4 else 1]
            t = float(t[0] + sum(d * scalars[r] for d, r in zip(t[1:], regions)))
        out.append(t)
    return out


def cff2_scalars(place):
    """How far the normalized coordinates are within each region."""
    def tent(v, start, peak, end):
        if peak == 0 or v == peak:
            return 1.0
        if v <= start or v >= end:
            return 0.0
        return (v - start) / (peak - start) if v < peak else (end - v) / (end - peak)
    return [tent(place[0], *a) * tent(place[1], *b) for a, b in CFF2_REGIONS]


def cff2_outline(glyph, place):
    """The glyph's path elements at the normalized coordinates."""
    import types
    scalars = cff2_scalars(place)
    data = b""
    spans = []
    for group in (CFF2_SUBRS, CFF2_GSUBRS, [CFF2_GLYPHS[glyph][4] + ["endchar"]]):
        made = []
        for tokens in group:
            program = charstring(at(tokens, scalars))
            made.append((len(data), len(data) + len(program)))
            data += program
        spans.append(made)
    private = types.SimpleNamespace(subrs=spans[0], default=0, nominal=0)
    out = []
    run = Run(types.SimpleNamespace(data=data, gsubrs=spans[1], privates=[private]), 0, out, None, most=513)
    run.width_done = True
    run.start(spans[2][0])
    return out


def index2_bytes(items):
    """An INDEX of CFF2's: its count of 32 bits."""
    return struct.pack(">I", len(items)) + (index_bytes(items)[2:] if items else b"")


def f2dot14(v):
    return struct.pack(">h", round(v * 16384))


def variation_store(data):
    """An item variation store of CFF2_REGIONS, and item variation data of
    (region indices, rows of 16-bit deltas)."""
    regions = struct.pack(">HH", 2, len(CFF2_REGIONS)) + b"".join(f2dot14(v) for r in CFF2_REGIONS for a in r for v in a)
    at_ = 8 + 4 * len(data)
    out = struct.pack(">HIH", 1, at_, len(data))
    at_ += len(regions)
    body = b""
    for indices, rows in data:
        out += struct.pack(">I", at_ + len(body))
        body += struct.pack(f">HHH{len(indices)}H", len(rows), len(indices) if rows else 0, len(indices), *indices)
        body += b"".join(struct.pack(f">{len(r)}h", *r) for r in rows)
    return out + regions + body


def cff2_table():
    """The CFF2 table, its FDSelect (of format 3) the last of it."""
    privates = []
    for k in range(2):
        # BlueValues that vary, as fonts' do, before what is read.
        head = (number(k) + op_bytes(22) if k else b"") + b"".join(number(v) for v in ([-10, 10, 2, 1] if k else [-10, 10, 1, 1, 1, 2, 2, 2])) + number(2) + op_bytes(23) + op_bytes(6)
        size = len(head) + 6
        privates.append(head + int5(size) + op_bytes(19) + index2_bytes([charstring(mixed(t)) for t in CFF2_SUBRS]))
    sizes = [len(p) - len(index2_bytes([charstring(mixed(t)) for t in CFF2_SUBRS])) for p in privates]
    gsubrs = index2_bytes([charstring(mixed(t)) for t in CFF2_GSUBRS])
    charstrings = index2_bytes([charstring(mixed(g[4])) for g in CFF2_GLYPHS])
    store = variation_store([(indices, []) for indices in CFF2_DATA])
    store = struct.pack(">H", len(store)) + store
    ranges = []
    for g, glyph in enumerate(CFF2_GLYPHS):
        if not ranges or ranges[-1][1] != glyph[1]:
            ranges.append((g, glyph[1]))
    select = struct.pack(">BH", 3, len(ranges)) + b"".join(struct.pack(">HB", *r) for r in ranges) + struct.pack(">H", len(CFF2_GLYPHS))
    top_size = 6 * 2 + 7 * 2
    place = 5 + top_size + len(gsubrs)
    parts = []
    places = []
    for part in [store, charstrings, *privates]:
        places.append(place)
        parts.append(part)
        place += len(part)
    fonts = index2_bytes([int5(sizes[k]) + int5(places[2 + k]) + op_bytes(18) for k in range(2)])
    top = int5(places[1]) + op_bytes(17) + int5(places[0]) + op_bytes(24) + int5(place) + op_bytes(1236) + int5(place + len(fonts)) + op_bytes(1237)
    assert len(top) == top_size
    return struct.pack(">BBBH", 2, 0, 5, top_size) + top + gsubrs + b"".join(parts) + fonts + select
