#!/usr/bin/env python3
"""Sable.Drawing's OpenTypeShaper against HarfBuzz's shaping tests.

    python3 -I tools/conformance/drawing/shape.py <data> [--program <answer>] [--only <name>] [--show] [--fonts <dir>] [--disabled]
    python3 -I tools/conformance/drawing/shape.py <data> --pick <out> <test>...

<data> is HarfBuzz's test/shape/data: its in-house, aots and
text-rendering-tests directories, each a tests/ of .tests files and a fonts/
beside it. A line of a .tests file is the font, hb-shape's options, the code
points and the glyphs HarfBuzz shapes them to, between semicolons. Each line
is read as data: the options are split as a shell would, never run, and the
fonts are only read.

shapeanswer.sb (built here, or the `--program` given) is asked to shape each
case the first two tiers cover, in the direction hb-shape is given or would
guess (that of the first character of a script, Arabic's and Hebrew's right
to left), and its glyphs written as hb-shape writes them: names from the
font's `post` table (or gidN), clusters as code point indices, offsets and
advances at the font size (OpenTypeShaper's `size`, which scales each of the
font's values as HarfBuzz does). Given --remove-default-ignorables, the
default ignorables the shaper draws as the space without an advance are
deleted as hb-shape deletes them. A case is skipped, with the reason, when
it needs what the tiers have not: a script of tier 3 not shaped yet
(Ethiopic...), variations, AAT tables, a
cluster level other than 0, context before or after the text, a font
collection, or a glyph name of CFF's standard strings; or when its file is
in its suite's DISABLED list, which HarfBuzz does not run either. A CFF font's case
that needs no glyph names is shaped from a copy of the font made TrueType
in flavor (its outlines left out and an empty glyf and loca added, in
`--fonts` if given), since Font
reads only TrueType outlines; shaping reads none. A case down the page
(--direction ttb or btt) is shaped from the font itself, CFF or not: its
glyphs hang from glyf's outlines, which the copy would empty, or a CFF
font's from VORG or its ascender.

`--pick` writes the named cases (file:line) that pass, as
tests/lib/Sable.Drawing/shaping/cases.txt has them for ShapingTests to read
(a CFF font's by its TrueType copy's name), with where each glyph is drawn
from the start of the line. Where one named is not there, was skipped or
failed, that is said, the file is left as it is, and the script ends with 1.
"""

import pathlib
import shlex
import struct
import sys
import tempfile
import unicodedata

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))

from common import Tally, ask, build, missed, parser  # noqa: E402

MAC_NAMES = """.notdef .null nonmarkingreturn space exclam quotedbl numbersign dollar percent ampersand quotesingle
parenleft parenright asterisk plus comma hyphen period slash zero one two three four five six seven eight nine colon
semicolon less equal greater question at A B C D E F G H I J K L M N O P Q R S T U V W X Y Z bracketleft backslash
bracketright asciicircum underscore grave a b c d e f g h i j k l m n o p q r s t u v w x y z braceleft bar braceright
asciitilde Adieresis Aring Ccedilla Eacute Ntilde Odieresis Udieresis aacute agrave acircumflex adieresis atilde aring
ccedilla eacute egrave ecircumflex edieresis iacute igrave icircumflex idieresis ntilde oacute ograve ocircumflex
odieresis otilde uacute ugrave ucircumflex udieresis dagger degree cent sterling section bullet paragraph germandbls
registered copyright trademark acute dieresis notequal AE Oslash infinity plusminus lessequal greaterequal yen mu
partialdiff summation product pi integral ordfeminine ordmasculine Omega ae oslash questiondown exclamdown logicalnot
radical florin approxequal Delta guillemotleft guillemotright ellipsis nonbreakingspace Agrave Atilde Otilde OE oe
endash emdash quotedblleft quotedblright quoteleft quoteright divide lozenge ydieresis Ydieresis fraction currency
guilsinglleft guilsinglright fi fl daggerdbl periodcentered quotesinglbase quotedblbase perthousand Acircumflex
Ecircumflex Aacute Edieresis Egrave Iacute Icircumflex Idieresis Igrave Oacute Ocircumflex apple Ograve Uacute
Ucircumflex Ugrave dotlessi circumflex tilde macron breve dotaccent ring cedilla hungarumlaut ogonek caron Lslash
lslash Scaron scaron Zcaron zcaron brokenbar Eth eth Yacute yacute Thorn thorn minus multiply onesuperior twosuperior
threesuperior onehalf onequarter threequarters franc Gbreve gbreve Idotaccent Scedilla scedilla Cacute cacute Ccaron
ccaron dcroat""".split()
assert len(MAC_NAMES) == 258

# hb-shape's --script (ISO 15924) as the tiers' OpenType tags.
SCRIPTS = {"latn": "latn", "grek": "grek", "cyrl": "cyrl", "hani": "hani", "hira": "kana", "kana": "kana", "zyyy": "DFLT", "zinh": "DFLT",
           "arab": "arab", "hebr": "hebr", "syrc": "syrc", "nkoo": "nko ", "mong": "mong", "phag": "phag", "mand": "mand",
           "mani": "mani", "phlp": "phlp", "rohg": "rohg", "sogd": "sogd", "ougr": "ougr", "chrs": "chrs", "adlm": "adlm",
           "thaa": "thaa", "samr": "samr", "thai": "thai", "laoo": "lao ",
           "khmr": "khmr", "mymr": "mym2", "deva": "dev2", "beng": "bng2", "guru": "gur2", "gujr": "gjr2", "orya": "ory2",
           "taml": "tml2", "telu": "tel2", "knda": "knd2", "mlym": "mlm2"}
# The Universal Shaping Engine's, whose OpenType tags are their codes.
SCRIPTS.update((tag, tag) for tag in """ahom bali batk bhks brah bugi buhd cakm cham cpmn diak dogr dupl egyp elym gara gong gonm gran gukh hano hmng hmnp java kali kawi khar khoj kits krai kthi lana lepc limb mahj maka marc medf modi mtei mult nagm nand newa onao plrd rjng saur shrd sidd sind sinh sogo soyo sund sunu sylo tagb takr tale tavt tfng tglg tibt tirh tnsa todr toto tutg vith wcho yezi zanb""".split())

# The second tier's blocks: Hebrew, Arabic, Syriac, Thaana, N'Ko, Samaritan,
# Mandaic, Mongolian, Phags-pa, and those of the other scripts the Arabic
# shaper joins, first and last.
TIER_TWO = [(0x591, 0x8FF), (0x1800, 0x18AF), (0xA840, 0xA87F), (0xFB1D, 0xFDFF), (0xFE70, 0xFEFF), (0x10AC0, 0x10AFF),
            (0x10B80, 0x10BAF), (0x10D00, 0x10D3F), (0x10E60, 0x10E7F), (0x10EC0, 0x10EFF), (0x10F30, 0x10FDF),
            (0x11660, 0x1167F), (0x1E900, 0x1E95F), (0x1EE00, 0x1EEFF)]


# The third tier's blocks: the Indic shaper's (Devanagari to Malayalam,
# Devanagari Extended), Thai and Lao, Myanmar and its extensions, Khmer and
# its symbols, and the Universal Shaping Engine's scripts' blocks.
TIER_THREE = [(0x900, 0xD7F), (0xA8E0, 0xA8FF), (0xD80, 0xDFF), (0xE00, 0xEFF), (0xF00, 0xFFF), (0x1000, 0x109F), (0x1700, 0x171F), (0x1720, 0x173F), (0x1740, 0x175F),
              (0x1760, 0x177F), (0x1780, 0x17FF), (0x1900, 0x194F), (0x1950, 0x197F), (0x19E0, 0x19FF), (0x1A00, 0x1A1F), (0x1A20, 0x1AAF),
              (0x1B00, 0x1B7F), (0x1B80, 0x1BBF), (0x1BC0, 0x1BFF), (0x1C00, 0x1C4F), (0x1CC0, 0x1CCF), (0x2D30, 0x2D7F), (0xA800, 0xA82F),
              (0xA880, 0xA8DF), (0xA900, 0xA92F), (0xA930, 0xA95F), (0xA980, 0xA9DF), (0xA9E0, 0xA9FF), (0xAA00, 0xAA5F), (0xAA60, 0xAA7F),
              (0xAA80, 0xAADF), (0xAAE0, 0xAAFF), (0xABC0, 0xABFF), (0x10570, 0x105BF), (0x105C0, 0x105FF), (0x10A00, 0x10A5F), (0x10D40, 0x10D8F),
              (0x10E80, 0x10EBF), (0x10F00, 0x10F2F), (0x10FE0, 0x10FFF), (0x11000, 0x1107F), (0x11080, 0x110CF), (0x11100, 0x1114F), (0x11150, 0x1117F),
              (0x11180, 0x111DF), (0x111E0, 0x111FF), (0x11200, 0x1124F), (0x11280, 0x112AF), (0x112B0, 0x112FF), (0x11300, 0x1137F), (0x11380, 0x113FF),
              (0x11400, 0x1147F), (0x11480, 0x114DF), (0x11580, 0x115FF), (0x11600, 0x1165F), (0x11680, 0x116CF), (0x11700, 0x1174F), (0x11800, 0x1184F),
              (0x11900, 0x1195F), (0x119A0, 0x119FF), (0x11A00, 0x11A4F), (0x11A50, 0x11AAF), (0x11BC0, 0x11BFF), (0x11C00, 0x11C6F), (0x11C70, 0x11CBF),
              (0x11D00, 0x11D5F), (0x11D60, 0x11DAF), (0x11EE0, 0x11EFF), (0x11F00, 0x11F5F), (0x12F90, 0x12FFF), (0x13000, 0x1342F), (0x13430, 0x1345F),
              (0x13460, 0x143FF), (0x16100, 0x1613F), (0x16A70, 0x16ACF), (0x16B00, 0x16B8F), (0x16D40, 0x16D7F), (0x16E40, 0x16E9F), (0x16F00, 0x16F9F),
              (0x18B00, 0x18CFF), (0x1BC00, 0x1BC9F), (0x1E100, 0x1E14F), (0x1E290, 0x1E2BF), (0x1E2C0, 0x1E2FF), (0x1E4D0, 0x1E4FF), (0x1E5D0, 0x1E5FF)]


class Skip(Exception):
    """A case tier 1 does not cover, and why."""


class Sfnt:
    """The tables of a font, and what the runner needs of them."""

    def __init__(self, data):
        self.data = data
        self.file = ""
        version, count = struct.unpack_from(">IH", data, 0)
        if version == 0x74746366:
            raise Skip("a font collection")
        self.cff = version == 0x4F54544F
        self.tables = {}
        for k in range(count):
            tag, _, offset, length = struct.unpack_from(">4sIII", data, 12 + 16 * k)
            self.tables[tag.decode("latin-1")] = (offset, length)
        head = self.table("head")
        self.units = struct.unpack_from(">H", head, 18)[0]
        self.glyph_count = struct.unpack_from(">H", self.table("maxp"), 4)[0]
        self.names = self.cff_names() if self.cff else self.post_names()

    def table(self, tag):
        offset, length = self.tables[tag]
        return self.data[offset:offset + length]

    def post_names(self):
        if "post" not in self.tables:
            return None
        post = self.table("post")
        version = struct.unpack_from(">I", post, 0)[0]
        if version == 0x00010000:
            return MAC_NAMES[:]
        if version != 0x00020000 or len(post) < 34:
            return None
        count = struct.unpack_from(">H", post, 32)[0]
        indices = struct.unpack_from(f">{count}H", post, 34)
        extra = []
        at = 34 + 2 * count
        while at < len(post):
            n = post[at]
            extra.append(post[at + 1:at + 1 + n].decode("latin-1"))
            at += 1 + n
        names = []
        for i in indices:
            if i < 258:
                names.append(MAC_NAMES[i])
            elif i - 258 < len(extra):
                names.append(extra[i - 258])
            else:
                names.append(None)
        return names

    def cff_names(self):
        """The glyph names of the CFF table's charset: its own strings, and
        "?" for one of CFF's standard strings, which the runner has not."""
        cff = self.table("CFF ")

        def index(at):
            count = struct.unpack_from(">H", cff, at)[0]
            if count == 0:
                return [], at + 2
            size = cff[at + 2]
            offsets = [int.from_bytes(cff[at + 3 + size * k:at + 3 + size * (k + 1)], "big") for k in range(count + 1)]
            base = at + 2 + size * (count + 1)
            return [cff[base + offsets[k]:base + offsets[k + 1]] for k in range(count)], base + offsets[count] - 1 + 1

        _, at = index(cff[2])
        tops, at = index(at)
        strings, _ = index(at)
        top, operands, k = {}, [], 0
        data = tops[0]
        while k < len(data):
            b = data[k]
            if b <= 21:
                op = b if b != 12 else 1200 + data[k + 1]
                k += 1 if b != 12 else 2
                top[op] = operands
                operands = []
            elif b == 28:
                operands.append(struct.unpack_from(">h", data, k + 1)[0])
                k += 3
            elif b == 29:
                operands.append(struct.unpack_from(">i", data, k + 1)[0])
                k += 5
            elif b == 30:
                k += 1
                while k < len(data) and (data[k] & 0x0F) != 0x0F and (data[k] >> 4) != 0x0F:
                    k += 1
                k += 1
                operands.append(0)
            elif b <= 246:
                operands.append(b - 139)
                k += 1
            elif b <= 250:
                operands.append((b - 247) * 256 + data[k + 1] + 108)
                k += 2
            else:
                operands.append(-(b - 251) * 256 - data[k + 1] - 108)
                k += 2
        if 1230 in top:
            # A CID font's glyphs have no names: hb-shape writes gidN.
            return []
        charset = top.get(15, [0])[0]
        if charset <= 2:
            # A predefined charset: names the runner has not.
            return None
        sids = [0]
        fmt = cff[charset]
        at = charset + 1
        while len(sids) < self.glyph_count:
            if fmt == 0:
                sids.append(struct.unpack_from(">H", cff, at)[0])
                at += 2
                continue
            first = struct.unpack_from(">H", cff, at)[0]
            count = cff[at + 2] if fmt == 1 else struct.unpack_from(">H", cff, at + 2)[0]
            at += 3 if fmt == 1 else 4
            sids.extend(range(first, first + count + 1))
        if any(sid - 391 >= len(strings) for sid in sids[:self.glyph_count]):
            return None
        return [".notdef" if sid == 0 else ("?" if sid < 391 else strings[sid - 391].decode("latin-1")) for sid in sids[:self.glyph_count]]

    def name(self, glyph):
        if self.names and glyph < len(self.names) and self.names[glyph]:
            return self.names[glyph]
        return f"gid{glyph}"

    def truetype(self):
        """The font as a TrueType-flavored sfnt: its tables, an empty
        glyf, a short loca of zeros, and head saying so."""
        tables = {tag: self.table(tag) for tag in self.tables if tag not in ("glyf", "loca", "CFF ", "CFF2", "VORG")}
        head = bytearray(tables["head"])
        struct.pack_into(">h", head, 50, 0)
        tables["head"] = bytes(head)
        tables["loca"] = bytes(2 * (self.glyph_count + 1))
        tables["glyf"] = b""
        tags = sorted(tables)
        out = bytearray(struct.pack(">IHHHH", 0x00010000, len(tags), 0, 0, 0))
        at = 12 + 16 * len(tags)
        body = bytearray()
        for tag in tags:
            data = tables[tag]
            out += struct.pack(">4sIII", tag.encode("latin-1"), 0, at + len(body), len(data))
            body += data
            while len(body) % 4:
                body.append(0)
        return bytes(out + body)


# The characters of Arabic's blocks of every script (Common in Scripts.txt).
ARABIC_COMMON = {0x605, 0x60C, 0x61B, 0x61F, 0x640, 0x6DD, 0x8E2, 0xFD3E, 0xFD3F, 0xFEFF}


def right_to_left(code):
    """Whether the character is of a script written right to left."""
    if code in ARABIC_COMMON:
        return False
    return any(low <= code <= high for low, high in [(0x591, 0x8FF), (0xFB1D, 0xFDFF), (0xFE70, 0xFEFF),
                                                      (0x10800, 0x10FFF), (0x1E800, 0x1EEFF)])


def guessed_direction(codes):
    """hb-shape's direction for text it is given none for: that of the
    script of the first character that has one (a letter, or a digit or
    mark of a script written right to left), left to right where none has."""
    for c in codes:
        category = unicodedata.category(chr(c))
        if right_to_left(c) and category[0] in "LNM":
            return "rtl"
        if category[0] == "L":
            return "ltr"
    return "ltr"


def tier_one(code):
    """Whether the character is of a script tiers 1 to 3 shape, or of none."""
    if any(low <= code <= high for low, high in TIER_TWO + TIER_THREE):
        return True
    if code < 0x370 or 0x1680 <= code <= 0x169F:
        return True
    if 0x370 <= code <= 0x52F or 0x1C80 <= code <= 0x1C8F or 0x1D00 <= code <= 0x1DFF or 0x1E00 <= code <= 0x1FFF:
        return True
    if 0x2000 <= code <= 0x2BFF or 0x2C60 <= code <= 0x2C7F or 0x2DE0 <= code <= 0x2DFF or 0x2E00 <= code <= 0x2E7F:
        return True
    if 0x2E80 <= code <= 0x30FF or 0x3190 <= code <= 0x9FFF or 0xA640 <= code <= 0xA69F or 0xA700 <= code <= 0xA7FF:
        return True
    if 0x1100 <= code <= 0x11FF or 0x3130 <= code <= 0x318F or 0xA960 <= code <= 0xA97F or 0xAC00 <= code <= 0xD7FF:
        return True
    if 0xAB30 <= code <= 0xAB6F or 0xF900 <= code <= 0xFB06 or 0xFE00 <= code <= 0xFE0F or 0xFE20 <= code <= 0xFE6F:
        return True
    if 0xFF00 <= code <= 0xFFEF or 0xFFF0 <= code <= 0xFFFF:
        return True
    if 0x1F000 <= code <= 0x1FAFF or 0x20000 <= code <= 0x3FFFF or 0xE0000 <= code <= 0xE0FFF:
        return True
    return False


def features_of(text):
    """hb-shape's --features as tag=value words; Skip for ranges, which are
    of clusters it counts as it is told."""
    words = []
    for item in text.split(","):
        item = item.strip()
        if not item:
            continue
        if "[" in item:
            raise Skip("a feature over a range")
        value = 1
        if item[0] in "+-":
            value = 0 if item[0] == "-" else 1
            item = item[1:]
        if "=" in item:
            item, v = item.split("=", 1)
            value = {"on": 1, "true": 1, "off": 0, "false": 0}.get(v)
            if value is None:
                if not v.isdigit():
                    raise Skip("a feature value that is no number")
                value = int(v)
        words.append(f"{item[:4]}={value}")
    return ",".join(words)


def read_case(font_path, options, codes):
    """What to ask and how to write the answer, or Skip."""
    want = {"names": True, "positions": True, "clusters": True, "advances": True, "size": None, "utf8": False, "remove": False}
    features, script, language, direction = "", "-", "-", guessed_direction(codes)
    for option in shlex.split(options):
        key, _, value = option.partition("=")
        value = value.strip('"')
        if key in ("--font-funcs", "--single-par", "--verify", "--num-iterations", "--font-ptem"):
            continue
        if key == "--shaper":
            if value != "ot":
                raise Skip(f"the {value} shaper")
        elif key == "--no-glyph-names":
            want["names"] = False
        elif key == "--no-positions":
            want["positions"] = False
        elif key == "--no-clusters":
            want["clusters"] = False
        elif key == "--no-advances":
            want["advances"] = False
        elif key == "--ned":
            want["clusters"] = False
            want["advances"] = False
        elif key == "--utf8-clusters":
            want["utf8"] = True
        elif key == "--font-size":
            want["size"] = int(value.split()[0])
        elif key == "--features":
            features = features_of(value)
        elif key == "--direction":
            if value.lower() in ("ltr", "l"):
                direction = "ltr"
            elif value.lower() in ("rtl", "r"):
                direction = "rtl"
            elif value.lower() in ("ttb", "t"):
                direction = "ttb"
            elif value.lower() in ("btt", "b"):
                direction = "btt"
            else:
                raise Skip(f"the direction {value}")
        elif key == "--script":
            if value.lower() not in SCRIPTS:
                raise Skip("a script of a later tier")
            script = SCRIPTS[value.lower()]
        elif key == "--language":
            language = value
        elif key == "--cluster-level":
            if value != "0":
                raise Skip("a cluster level other than 0")
        elif key == "--bot" and codes and unicodedata.category(chr(codes[0]))[0] == "M":
            raise Skip("the beginning of the text before a mark (a dotted circle)")
        elif key in ("--remove-default-ignorables", "--bot", "--eot", "--preserve-default-ignorables"):
            want["remove"] = want["remove"] or key == "--remove-default-ignorables"
            if any(unicodedata.category(chr(c)) == "Cf" or 0xFE00 <= c <= 0xFE0F or c == 0xAD for c in codes):
                raise Skip("default ignorables handled otherwise")
        else:
            raise Skip(f"the option {key}")
    for c in codes:
        if not tier_one(c):
            raise Skip("a script of a later tier")
    return want, features, script, language, direction


def written(font, answer, codes, want):
    """The answer's glyphs as hb-shape writes them."""
    offsets = []
    at = 0
    for c in codes:
        offsets.append(at)
        at += len(chr(c).encode("utf-8"))
    index = {o: k for k, o in enumerate(offsets)}
    parts = []
    x = y = 0
    for item in answer.split(";"):
        if not item:
            continue
        glyph, cluster, xa, ya, xo, yo = (int(v) for v in item.split())
        text = font.name(glyph) if want["names"] else str(glyph)
        if want["clusters"]:
            text += f"={cluster if want['utf8'] else index.get(cluster, cluster)}"
        if want["positions"]:
            if x + xo or y + yo:
                text += f"@{x + xo},{y + yo}"
            if want["advances"]:
                text += f"+{xa}"
                if ya:
                    text += f",{ya}"
        if not want["advances"]:
            x += xa
            y += ya
        parts.append(text)
    return "[" + "|".join(parts) + "]"


def case_line(path, number, font, codes, features, direction, expected, want):
    """A case as ShapingTests reads it, from HarfBuzz's expected glyphs:
    where it is from, the font's file name, the code points, the features,
    then each glyph as its id and, where positions are written, where it is
    drawn (the pen plus its offset, across and up) between spaces, a bar
    between glyphs; and last, for a case right to left, "rtl", and for one
    down the page, "ttb" or "btt"."""
    ids = {font.name(g): g for g in range(font.glyph_count)}
    glyphs = []
    pen = pen_y = 0
    for item in expected.strip("[]").split("|"):
        item, _, advance = item.partition("+")
        name, _, at = item.partition("@")
        name = name.split("=")[0]
        glyph = ids[name] if want["names"] else int(name)
        if want["positions"]:
            x, y = (int(v) for v in at.split(",")) if at else (0, 0)
            if want["advances"]:
                # Offsets from the pen, which the advances move.
                x += pen
                y += pen_y
                moves = [int(v) for v in advance.split(",")] if advance else [0]
                pen += moves[0]
                pen_y += moves[1] if len(moves) > 1 else 0
            glyphs.append(f"{glyph} {x} {y}")
        else:
            glyphs.append(f"{glyph}")
    hexes = ",".join(f"{c:X}" for c in codes)
    tail = f";{direction}" if direction in ("rtl", "ttb", "btt") else ""
    return f"{path.parent.parent.name}/{path.name}:{number};{font.file};{hexes};{features};{'|'.join(glyphs)}{tail}\n"


def disabled(data):
    """The test files a suite's DISABLED file lists, which HarfBuzz does not
    run either, each with the comment above it (why)."""
    off = {}
    for suite in ("in-house", "aots", "text-rendering-tests"):
        path = data / suite / "DISABLED"
        if not path.is_file():
            continue
        why = "listed"
        for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
            line = line.strip()
            if line.startswith("#"):
                why = line.lstrip("# ").lower()
            elif line:
                off[(suite, line.rsplit("/", 1)[-1])] = why
    return off


def cases(data, only):
    for suite in ("in-house", "aots", "text-rendering-tests"):
        directory = data / suite / "tests"
        if not directory.is_dir():
            continue
        for path in sorted(directory.glob("*.tests")):
            if only and only not in path.name:
                continue
            for number, line in enumerate(path.read_text(encoding="utf-8", errors="replace").splitlines(), 1):
                line = line.strip()
                if not line or line.startswith("#"):
                    continue
                fields = line.split(";")
                if len(fields) != 4:
                    continue
                yield suite, path, number, fields


def main(args):
    arguments = parser(__doc__)
    arguments.add_argument("data", type=pathlib.Path, help="HarfBuzz's test/shape/data")
    arguments.add_argument("--program", metavar="<answer>", type=pathlib.Path, help="shapeanswer.sb, built")
    arguments.add_argument("--only", metavar="<name>", help="run one file of tests")
    arguments.add_argument("--show", action="store_true", help="name what passes too")
    arguments.add_argument("--fonts", metavar="<dir>", type=pathlib.Path, help="where the TrueType copies of CFF fonts go")
    arguments.add_argument("--disabled", action="store_true", help="run what HarfBuzz lists as disabled too")
    arguments.add_argument("--pick", nargs="+", metavar=("<out>", "<test>"), help="write the cases named (file:line) to the file")
    options = arguments.parse_args(args)
    if options.pick and len(options.pick) < 2:
        arguments.error("--pick names no case")
    data, program, only, show = options.data, options.program, options.only, options.show
    pick = (pathlib.Path(options.pick[0]), options.pick[1:]) if options.pick else None
    picked = []
    outcomes = {}
    if program is None:
        program = build(HERE / "shapeanswer.sb")
    tally = Tally()
    fonts = {}
    scratch = tempfile.TemporaryDirectory(prefix="sable-shape-")
    made = options.fonts or pathlib.Path(scratch.name)
    requests = []
    pending = []
    request_features = {}
    request_directions = {}
    off = disabled(data)
    for suite, path, number, (font_name, options, unicodes, expected) in cases(data, only):
        part = f"{suite}/{path.stem}"
        outcomes.setdefault(f"{path.name}:{number}", "skipped")
        if (suite, path.name) in off and not options.disabled:
            tally.skip(part, f"disabled in HarfBuzz: {off[(suite, path.name)]}")
            continue
        if expected.strip() == "*":
            tally.skip(part, "HarfBuzz expects no glyphs in particular")
            continue
        font_path = (path.parent / font_name).resolve()
        try:
            codes = [int(u.strip()[2:], 16) for u in unicodes.split(",") if u.strip()]
            if not font_path.is_file():
                raise Skip("the font is not in the data")
            if font_path not in fonts:
                try:
                    fonts[font_path] = Sfnt(font_path.read_bytes())
                    fonts[font_path].file = font_path.stem + ".ttf" if fonts[font_path].cff else font_path.name
                except Skip as why:
                    fonts[font_path] = why
                except (struct.error, KeyError):
                    fonts[font_path] = Skip("a font the runner cannot read")
            font = fonts[font_path]
            if isinstance(font, Skip):
                raise font
            if any(t in font.tables for t in ("morx", "mort", "kerx")) and "GSUB" not in font.tables:
                raise Skip("AAT tables")
            if "fvar" in font.tables and "--variations" in options:
                raise Skip("variations")
            want, features, script, language, direction = read_case(font_path, options, codes)
            if font.cff and want["names"] and font.names is None:
                raise Skip("CFF glyph names")
            load = font_path
            vertical = direction in ("ttb", "btt")
            if (font.cff and not vertical) or (not font.cff and ("glyf" not in font.tables or "loca" not in font.tables)):
                load = made / (font_path.stem + ".ttf")
                if not load.exists():
                    load.write_bytes(font.truetype())
        except Skip as why:
            tally.skip(part, str(why))
            continue
        size = str(want["size"]) if want["size"] else "-"
        remove = "1" if want["remove"] else "-"
        requests.append("\t".join(["shape", str(load), features, script, language, direction, ",".join(f"{c:X}" for c in codes), size, remove]))
        pending.append((part, path, number, font, codes, want, expected))
        request_features[f"{path.name}:{number}"] = features
        request_directions[f"{path.name}:{number}"] = direction
    answers = ask(program, requests) if requests else []
    for (part, path, number, font, codes, want, expected), answer in zip(pending, answers):
        name = f"{path.name}:{number}"
        if answer.startswith("error FontError.Unsupported"):
            tally.skip(part, "a font Font does not read")
            continue
        if answer.startswith("error"):
            tally.check(part, False, f"{name}: {answer}")
            outcomes[name] = "failed"
            continue
        got = written(font, answer, codes, want)
        if any(g.split("=")[0].split("@")[0].split("+")[0] == "?" for g in got.strip("[]").split("|")):
            tally.skip(part, "a glyph of CFF's standard names")
            continue
        tally.check(part, got == expected, f"{name}: HarfBuzz {expected[:300]}, Sable {got[:300]}")
        outcomes[name] = "passed" if got == expected else "failed"
        if show and got == expected:
            print(f"PASS {name}")
        if pick and name in pick[1] and got == expected:
            picked.append((path, number, font, codes, request_features[name], request_directions[name], expected, want))
    if pick:
        out, names = pick
        if missed(names, outcomes):
            print(f"{out} is left as it is")
            tally.finish(otherwise=True)
        lines = []
        for path, number, font, codes, features, direction, expected, want in picked:
            lines.append(case_line(path, number, font, codes, features, direction, expected, want))
        out.write_text("".join(lines), encoding="utf-8", newline=chr(10))
        print(f"wrote {len(lines)} cases to {out}")
    tally.finish()


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
