#!/usr/bin/env python3
"""Sable.Text's legacy code pages (CodePage) against the WHATWG Encoding
Standard's index tables, and the tables the library has of them.

    python3 -I tools/conformance/text/codepages.py fetch <data>
    python3 -I tools/conformance/text/codepages.py tables <data>
    python3 -I tools/conformance/text/codepages.py run <data>

fetch downloads into <data> (a new, empty directory) encodings.json and the
index of each legacy encoding, index-<name>.txt, from
https://encoding.spec.whatwg.org/: data, read and never run, and not
committed. tables writes lib/Sable.Text/CodePageTables.sb from them: each
encoding's index and its labels. run builds codepages.sb and checks what it
answers against the indexes:

- each single-byte code page decodes every byte and encodes every code
  point its index has, a byte it has none for being U+FFFD and a code point
  the byte of its pointer (the first, where two pointers have the same code
  point): a round trip of the index;
- each multi-byte one decodes every sequence of two bytes, and the
  sequences that reach the rest of its indexes (EUC-JP's of JIS X 0212,
  ISO-2022-JP's after each escape, gb18030's four bytes about each of its
  ranges' ends), and encodes every code point below U+10000 and each above
  that an index has, as this script's own reading of the Standard's
  decoders and encoders says (decode and encode below);
- every entry of every multi-byte index round-trips: its pointer's bytes
  decode to its code point, in every encoding that reads the index, and the
  code point encodes to the bytes of the pointer the Standard's encoder
  picks (index-entries);
- every label names its encoding.

The single-byte tables are strings, as tools/unicode-tables.py's are (it
says why): an index is a line of 128 records, one for each byte from 0x80,
of 4 base-32 digits ('0' to 'O'), the code point, 0 for none; the code
pages' lines are in CodePage's order. The labels are a line each,
"label=NN", NN the code page's place in base 32 (two digits).

The multi-byte indexes (jis0208, jis0212, gb18030, Big5, EUC-KR) are each a
run of numbers, read from pointer 0 on, each number a 4-bit digit at a time,
most significant first: '@' to 'O' a digit with more to come, '0' to '?' the
last. An odd number n skips (n - 1) / 2 pointers, which have no code point;
an even one gives the next pointer the code point one past the last given
(-1 before the first), plus its half read as a zigzag number (0, -1, 1, -2,
...). Line feeds between are nothing. Each has a count, its last pointer
plus one. gb18030's ranges are records of 8 base-32 digits, the pointer and
the code point, 16 to a line; ISO-2022-JP's katakana 63 code points of 4.
"""

import json
import pathlib
import subprocess
import sys
import urllib.request

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))

ROOT = pathlib.Path(__file__).resolve().parents[3]
OUTPUT = ROOT / "lib" / "Sable.Text" / "CodePageTables.sb"
SOURCE = "https://encoding.spec.whatwg.org/"
DIGITS = "".join(chr(0x30 + i) for i in range(32))

# CodePage's single-byte cases, in order, with the WHATWG name of each.
SINGLE = [
    ("Ibm866", "IBM866"),
    ("Iso8859_2", "ISO-8859-2"),
    ("Iso8859_3", "ISO-8859-3"),
    ("Iso8859_4", "ISO-8859-4"),
    ("Iso8859_5", "ISO-8859-5"),
    ("Iso8859_6", "ISO-8859-6"),
    ("Iso8859_7", "ISO-8859-7"),
    ("Iso8859_8", "ISO-8859-8"),
    ("Iso8859_8I", "ISO-8859-8-I"),
    ("Iso8859_10", "ISO-8859-10"),
    ("Iso8859_13", "ISO-8859-13"),
    ("Iso8859_14", "ISO-8859-14"),
    ("Iso8859_15", "ISO-8859-15"),
    ("Iso8859_16", "ISO-8859-16"),
    ("Koi8R", "KOI8-R"),
    ("Koi8U", "KOI8-U"),
    ("Macintosh", "macintosh"),
    ("Windows874", "windows-874"),
    ("Windows1250", "windows-1250"),
    ("Windows1251", "windows-1251"),
    ("Windows1252", "windows-1252"),
    ("Windows1253", "windows-1253"),
    ("Windows1254", "windows-1254"),
    ("Windows1255", "windows-1255"),
    ("Windows1256", "windows-1256"),
    ("Windows1257", "windows-1257"),
    ("Windows1258", "windows-1258"),
    ("MacCyrillic", "x-mac-cyrillic"),
]

# Its multi-byte cases, after those.
MULTI = [
    ("ShiftJis", "Shift_JIS"),
    ("EucJp", "EUC-JP"),
    ("Iso2022Jp", "ISO-2022-JP"),
    ("Gbk", "GBK"),
    ("Gb18030", "gb18030"),
    ("Big5", "Big5"),
    ("EucKr", "EUC-KR"),
]

PAGES = SINGLE + MULTI

# The multi-byte indexes, in the order of CodePageIndex.sb's slots, with the
# name of each one's table in CodePageTables.sb.
INDEXES = [("jis0208", "Jis0208"), ("jis0212", "Jis0212"), ("gb18030", "Gb18030"), ("big5", "Big5"), ("euc-kr", "EucKr")]
OTHER_INDEXES = ["gb18030-ranges", "iso-2022-jp-katakana"]


def index_name(name):
    """The index an encoding's bytes are read by: ISO-8859-8-I has ISO-8859-8's."""
    return "iso-8859-8" if name == "ISO-8859-8-I" else name.lower()


def digits(value, width):
    out = []
    for _ in range(width):
        out.append(DIGITS[value % 32])
        value //= 32
    if value:
        raise ValueError("does not fit")
    return "".join(reversed(out))


def read_pairs(data, name):
    """The index's (pointer, code point) entries, in order."""
    pairs = []
    for line in (data / f"index-{name}.txt").read_text(encoding="utf-8").split("\n"):
        line = line.split("#", 1)[0].strip()
        if not line:
            continue
        pointer, code = line.split()[:2]
        pairs.append((int(pointer), int(code, 16)))
    return pairs


def read_index(data, name):
    """A single-byte index's code point for each pointer from 0 to 127, 0 for none."""
    points = [0] * 128
    for pointer, code in read_pairs(data, index_name(name)):
        points[pointer] = code
    return points


def labels(data):
    table = json.loads((data / "encodings.json").read_text(encoding="utf-8"))
    names = {name: k for k, (_, name) in enumerate(PAGES)}
    found = {}
    for group in table:
        for encoding in group["encodings"]:
            if encoding["name"] in names:
                for label in encoding["labels"]:
                    found[label] = names[encoding["name"]]
    missing = set(names) - {PAGES[k][1] for k in found.values()}
    if missing:
        sys.exit(f"encodings.json has no labels for {sorted(missing)}")
    return found


def fetch(data):
    data.mkdir(parents=True, exist_ok=True)
    wanted = ["encodings.json"] + sorted({f"index-{index_name(name)}.txt" for _, name in SINGLE})
    wanted += [f"index-{name}.txt" for name, _ in INDEXES] + [f"index-{name}.txt" for name in OTHER_INDEXES]
    for file in wanted:
        with urllib.request.urlopen(SOURCE + file) as response:
            (data / file).write_bytes(response.read())
        print(f"fetched {file}")


def number(value):
    """A number as the multi-byte tables write it (the docstring says how)."""
    nibbles = []
    while True:
        nibbles.append(value & 15)
        value >>= 4
        if not value:
            break
    nibbles.reverse()
    return "".join(chr(0x40 + n) for n in nibbles[:-1]) + chr(0x30 + nibbles[-1])


def packed(pairs):
    """A multi-byte index as its table's text, and its count."""
    codes = dict(pairs)
    out = []
    previous = -1
    pointer = 0
    last = max(codes)
    while pointer <= last:
        if pointer in codes:
            delta = codes[pointer] - (previous + 1)
            zigzag = delta * 2 if delta >= 0 else -delta * 2 - 1
            out.append(number(zigzag * 2))
            previous = codes[pointer]
            pointer += 1
        else:
            end = pointer
            while end not in codes:
                end += 1
            out.append(number((end - pointer) * 2 + 1))
            pointer = end
    return "".join(out), last + 1


def lines_of(text, width=128):
    return [text[at:at + width] for at in range(0, len(text), width)]


def multiline(name, lines, comment):
    return (f"{comment}\nconst {name} = \"\"\"\n" + "".join(f"    {line}\n" for line in lines) + '    """\n\n')


def tables(data):
    lines = []
    for case, name in SINGLE:
        lines.append("".join(digits(code, 4) for code in read_index(data, name)))
    found = labels(data)
    label_lines = [f"{label}={digits(found[label], 2)}" for label in sorted(found)]
    names = " ".join(name for _, name in PAGES)
    text = (
        "module Sable.Text\n\n"
        "// Generated by tools/conformance/text/codepages.py from the WHATWG Encoding\n"
        "// Standard's indexes (https://encoding.spec.whatwg.org/); do not edit. That script says how\n"
        "// they are laid out. CodePage.sb and CodePageIndex.sb read them. licenses/whatwg.txt has the\n"
        "// license of the data.\n\n"
        "// Each single-byte code page's index, a line of 128 code points of 4\n"
        "// base-32 digits, in CodePage's order.\n"
        'const codePageIndexes = """\n'
        + "".join(f"    {line}\n" for line in lines)
        + '    """\n\n'
        "// The WHATWG name of each, in CodePage's order.\n"
        f'const codePageNames = "{names}"\n\n'
        "// Every label of each, \"label=NN\", NN its place in base 32, between line feeds.\n"
        'const codePageLabels = """\n\n'
        + "".join(f"    {line}\n" for line in label_lines)
        + '    """\n'
    )
    sizes = []
    for name, title in INDEXES:
        body, count = packed(read_pairs(data, name))
        sizes.append(f"{name} {len(body)}")
        text += "\n" + multiline(f"codePage{title}", lines_of(body), f"// Index {name}, its {count} pointers as numbers.").rstrip("\n") + "\n"
        text += f"const codePage{title}Count = {count}\n"
    ranges = "".join(digits(pointer, 4) + digits(code, 4) for pointer, code in read_pairs(data, "gb18030-ranges"))
    text += "\n" + multiline("codePageGb18030Ranges", lines_of(ranges), "// Index gb18030 ranges: each range's first pointer and code point, 8 digits.").rstrip("\n") + "\n"
    katakana = read_pairs(data, "iso-2022-jp-katakana")
    if [pointer for pointer, _ in katakana] != list(range(63)):
        sys.exit("index-iso-2022-jp-katakana.txt is not pointers 0 to 62")
    text += ("\n// Index ISO-2022-JP katakana: U+FF61 to U+FF9F's fullwidth code points, 4 digits each.\n"
             f'const codePageIso2022JpKatakana = "{"".join(digits(code, 4) for _, code in katakana)}"\n')
    with open(OUTPUT, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)
    print(f"wrote {OUTPUT.relative_to(ROOT)}: {len(PAGES)} code pages, {len(found)} labels; {', '.join(sizes)} bytes")


# The Standard's decoders and encoders of the multi-byte encodings, read
# from https://encoding.spec.whatwg.org/ section by section: what the
# library's answers are checked against.

ERROR = -1


class Indexes:
    def __init__(self, data):
        self.code = {}
        self.pairs = {}
        for name, _ in INDEXES:
            pairs = read_pairs(data, name)
            self.pairs[name] = pairs
            self.code[name] = dict(pairs)
        self.ranges = read_pairs(data, "gb18030-ranges")
        self.katakana = [code for _, code in read_pairs(data, "iso-2022-jp-katakana")]
        self.first = {}
        for name, pairs in self.pairs.items():
            first = {}
            for pointer, code in pairs:
                first.setdefault(code, pointer)
            self.first[name] = first
        self.shift_jis = {}
        for pointer, code in self.pairs["jis0208"]:
            if not 8272 <= pointer <= 8835:
                self.shift_jis.setdefault(code, pointer)
        self.big5 = {}
        for pointer, code in self.pairs["big5"]:
            if pointer < (0xA1 - 0x81) * 157:
                continue
            if code in (0x2550, 0x255E, 0x2561, 0x256A, 0x5341, 0x5345):
                self.big5[code] = pointer
            else:
                self.big5.setdefault(code, pointer)

    def ranges_code(self, pointer):
        if 39419 < pointer < 189000 or pointer > 1237575:
            return None
        if pointer == 7457:
            return 0xE7C7
        offset, code = [entry for entry in self.ranges if entry[0] <= pointer][-1]
        return code + pointer - offset

    def ranges_pointer(self, code):
        if code == 0xE7C7:
            return 7457
        pointer, offset = [entry for entry in self.ranges if entry[1] <= code][-1]
        return pointer + code - offset


def decode(ix, name, data):
    """The code points of the bytes, ERROR (U+FFFD) for each error."""
    queue = list(data)
    out = []
    state = {"first": 0, "second": 0, "third": 0, "jis0212": False, "iso": "ascii", "iso_out": "ascii", "output": False}

    def handler(byte):
        s = state
        eoq = byte is None
        if name in ("GBK", "gb18030"):
            if eoq and s["first"] == s["second"] == s["third"] == 0:
                return "finished"
            if eoq:
                s["first"] = s["second"] = s["third"] = 0
                return ERROR
            if s["third"]:
                if not 0x30 <= byte <= 0x39:
                    queue[0:0] = [s["second"], s["third"], byte]
                    s["first"] = s["second"] = s["third"] = 0
                    return ERROR
                code = ix.ranges_code((s["first"] - 0x81) * 12600 + (s["second"] - 0x30) * 1260 + (s["third"] - 0x81) * 10 + byte - 0x30)
                s["first"] = s["second"] = s["third"] = 0
                return ERROR if code is None else code
            if s["second"]:
                if 0x81 <= byte <= 0xFE:
                    s["third"] = byte
                    return None
                queue[0:0] = [s["second"], byte]
                s["first"] = s["second"] = 0
                return ERROR
            if s["first"]:
                if 0x30 <= byte <= 0x39:
                    s["second"] = byte
                    return None
                leading = s["first"]
                s["first"] = 0
                pointer = None
                offset = 0x40 if byte < 0x7F else 0x41
                if 0x40 <= byte <= 0x7E or 0x80 <= byte <= 0xFE:
                    pointer = (leading - 0x81) * 190 + byte - offset
                code = None if pointer is None else ix.code["gb18030"].get(pointer)
                if code is not None:
                    return code
                if byte < 0x80:
                    queue.insert(0, byte)
                return ERROR
            if byte < 0x80:
                return byte
            if byte == 0x80:
                return 0x20AC
            if 0x81 <= byte <= 0xFE:
                s["first"] = byte
                return None
            return ERROR
        if name == "Big5":
            if eoq:
                if s["first"]:
                    s["first"] = 0
                    return ERROR
                return "finished"
            if s["first"]:
                leading = s["first"]
                s["first"] = 0
                pointer = None
                offset = 0x40 if byte < 0x7F else 0x62
                if 0x40 <= byte <= 0x7E or 0xA1 <= byte <= 0xFE:
                    pointer = (leading - 0x81) * 157 + byte - offset
                special = {1133: (0xCA, 0x304), 1135: (0xCA, 0x30C), 1164: (0xEA, 0x304), 1166: (0xEA, 0x30C)}
                if pointer in special:
                    return special[pointer]
                code = None if pointer is None else ix.code["big5"].get(pointer)
                if code is not None:
                    return code
                if byte < 0x80:
                    queue.insert(0, byte)
                return ERROR
            if byte < 0x80:
                return byte
            if 0x81 <= byte <= 0xFE:
                s["first"] = byte
                return None
            return ERROR
        if name == "EUC-JP":
            if eoq:
                if s["first"]:
                    s["first"] = 0
                    return ERROR
                return "finished"
            if s["first"] == 0x8E and 0xA1 <= byte <= 0xDF:
                s["first"] = 0
                return 0xFF61 - 0xA1 + byte
            if s["first"] == 0x8F and 0xA1 <= byte <= 0xFE:
                s["jis0212"] = True
                s["first"] = byte
                return None
            if s["first"]:
                leading = s["first"]
                s["first"] = 0
                code = None
                if 0xA1 <= leading <= 0xFE and 0xA1 <= byte <= 0xFE:
                    code = ix.code["jis0212" if s["jis0212"] else "jis0208"].get((leading - 0xA1) * 94 + byte - 0xA1)
                s["jis0212"] = False
                if code is not None:
                    return code
                if byte < 0x80:
                    queue.insert(0, byte)
                return ERROR
            if byte < 0x80:
                return byte
            if byte in (0x8E, 0x8F) or 0xA1 <= byte <= 0xFE:
                s["first"] = byte
                return None
            return ERROR
        if name == "ISO-2022-JP":
            st = s["iso"]
            if st in ("ascii", "roman", "katakana", "lead"):
                if byte == 0x1B:
                    s["iso"] = "escape start"
                    return None
                if eoq:
                    return "finished"
                s["output"] = False
                if st == "ascii" and byte <= 0x7F and byte not in (0x0E, 0x0F):
                    return byte
                if st == "roman":
                    if byte == 0x5C:
                        return 0xA5
                    if byte == 0x7E:
                        return 0x203E
                    if byte <= 0x7F and byte not in (0x0E, 0x0F):
                        return byte
                if st == "katakana" and 0x21 <= byte <= 0x5F:
                    return 0xFF61 - 0x21 + byte
                if st == "lead" and 0x21 <= byte <= 0x7E:
                    s["first"] = byte
                    s["iso"] = "trail"
                    return None
                return ERROR
            if st == "trail":
                if byte == 0x1B:
                    s["iso"] = "escape start"
                    return ERROR
                s["iso"] = "lead"
                if not eoq and 0x21 <= byte <= 0x7E:
                    code = ix.code["jis0208"].get((s["first"] - 0x21) * 94 + byte - 0x21)
                    return ERROR if code is None else code
                return ERROR
            if st == "escape start":
                if byte in (0x24, 0x28):
                    s["first"] = byte
                    s["iso"] = "escape"
                    return None
                if not eoq:
                    queue.insert(0, byte)
                s["output"] = False
                s["iso"] = s["iso_out"]
                return ERROR
            leading = s["first"]
            s["first"] = 0
            new = None
            if leading == 0x28 and byte == 0x42:
                new = "ascii"
            if leading == 0x28 and byte == 0x4A:
                new = "roman"
            if leading == 0x28 and byte == 0x49:
                new = "katakana"
            if leading == 0x24 and byte in (0x40, 0x42):
                new = "lead"
            if new is not None:
                s["iso"] = s["iso_out"] = new
                output = s["output"]
                s["output"] = True
                return ERROR if output else None
            queue[0:0] = [leading] if eoq else [leading, byte]
            s["output"] = False
            s["iso"] = s["iso_out"]
            return ERROR
        if name == "Shift_JIS":
            if eoq:
                if s["first"]:
                    s["first"] = 0
                    return ERROR
                return "finished"
            if s["first"]:
                leading = s["first"]
                s["first"] = 0
                pointer = None
                offset = 0x40 if byte < 0x7F else 0x41
                leading_offset = 0x81 if leading < 0xA0 else 0xC1
                if 0x40 <= byte <= 0x7E or 0x80 <= byte <= 0xFC:
                    pointer = (leading - leading_offset) * 188 + byte - offset
                if pointer is not None and 8836 <= pointer <= 10715:
                    return 0xE000 - 8836 + pointer
                code = None if pointer is None else ix.code["jis0208"].get(pointer)
                if code is not None:
                    return code
                if byte < 0x80:
                    queue.insert(0, byte)
                return ERROR
            if byte <= 0x80:
                return byte
            if 0xA1 <= byte <= 0xDF:
                return 0xFF61 - 0xA1 + byte
            if 0x81 <= byte <= 0x9F or 0xE0 <= byte <= 0xFC:
                s["first"] = byte
                return None
            return ERROR
        if name == "EUC-KR":
            if eoq:
                if s["first"]:
                    s["first"] = 0
                    return ERROR
                return "finished"
            if s["first"]:
                leading = s["first"]
                s["first"] = 0
                code = None
                if 0x41 <= byte <= 0xFE:
                    code = ix.code["euc-kr"].get((leading - 0x81) * 190 + byte - 0x41)
                if code is not None:
                    return code
                if byte < 0x80:
                    queue.insert(0, byte)
                return ERROR
            if byte < 0x80:
                return byte
            if 0x81 <= byte <= 0xFE:
                s["first"] = byte
                return None
            return ERROR
        raise ValueError(name)

    while True:
        byte = queue.pop(0) if queue else None
        result = handler(byte)
        if result == "finished":
            return out
        if result is None:
            continue
        if isinstance(result, tuple):
            out.extend(result)
        else:
            out.append(result)


def encode(ix, name, codes):
    """The bytes of the code points, or None where the encoder errs."""
    out = bytearray()
    state = "ascii"
    queue = list(codes)
    while queue:
        code = queue.pop(0)
        if code < 0x80 and name != "ISO-2022-JP":
            out.append(code)
            continue
        if name in ("GBK", "gb18030"):
            if code == 0xE5E5:
                return None
            if name == "GBK" and code == 0x20AC:
                out.append(0x80)
                continue
            table = {0xE78D: 0xA6D9, 0xE78E: 0xA6DA, 0xE78F: 0xA6DB, 0xE790: 0xA6DC, 0xE791: 0xA6DD, 0xE792: 0xA6DE,
                     0xE793: 0xA6DF, 0xE794: 0xA6EC, 0xE795: 0xA6ED, 0xE796: 0xA6F3, 0xE81E: 0xFE59, 0xE826: 0xFE61,
                     0xE82B: 0xFE66, 0xE82C: 0xFE67, 0xE832: 0xFE6D, 0xE843: 0xFE7E, 0xE854: 0xFE90, 0xE864: 0xFEA0}
            if code in table:
                out += table[code].to_bytes(2, "big")
                continue
            pointer = ix.first["gb18030"].get(code)
            if pointer is not None:
                trailing = pointer % 190
                out += bytes([pointer // 190 + 0x81, trailing + (0x40 if trailing < 0x3F else 0x41)])
                continue
            if name == "GBK":
                return None
            pointer = ix.ranges_pointer(code)
            out += bytes([pointer // 12600 + 0x81, pointer % 12600 // 1260 + 0x30, pointer % 1260 // 10 + 0x81, pointer % 10 + 0x30])
        elif name == "Big5":
            pointer = ix.big5.get(code)
            if pointer is None:
                return None
            trailing = pointer % 157
            out += bytes([pointer // 157 + 0x81, trailing + (0x40 if trailing < 0x3F else 0x62)])
        elif name == "EUC-JP":
            if code == 0xA5:
                out.append(0x5C)
            elif code == 0x203E:
                out.append(0x7E)
            elif 0xFF61 <= code <= 0xFF9F:
                out += bytes([0x8E, code - 0xFF61 + 0xA1])
            else:
                pointer = ix.first["jis0208"].get(0xFF0D if code == 0x2212 else code)
                if pointer is None:
                    return None
                out += bytes([pointer // 94 + 0xA1, pointer % 94 + 0xA1])
        elif name == "Shift_JIS":
            if code == 0x80:
                out.append(0x80)
            elif code == 0xA5:
                out.append(0x5C)
            elif code == 0x203E:
                out.append(0x7E)
            elif 0xFF61 <= code <= 0xFF9F:
                out.append(code - 0xFF61 + 0xA1)
            else:
                pointer = ix.shift_jis.get(0xFF0D if code == 0x2212 else code)
                if pointer is None:
                    return None
                leading = pointer // 188
                trailing = pointer % 188
                out += bytes([leading + (0x81 if leading < 0x1F else 0xC1), trailing + (0x40 if trailing < 0x3F else 0x41)])
        elif name == "EUC-KR":
            pointer = ix.first["euc-kr"].get(code)
            if pointer is None:
                return None
            out += bytes([pointer // 190 + 0x81, pointer % 190 + 0x41])
        elif name == "ISO-2022-JP":
            if state in ("ascii", "roman") and code in (0x0E, 0x0F, 0x1B):
                return None
            if state == "ascii" and code < 0x80:
                out.append(code)
                continue
            if state == "roman" and ((code < 0x80 and code not in (0x5C, 0x7E)) or code in (0xA5, 0x203E)):
                out.append(code if code < 0x80 else (0x5C if code == 0xA5 else 0x7E))
                continue
            if code < 0x80:
                queue.insert(0, code)
                state = "ascii"
                out += b"\x1b(B"
                continue
            if code in (0xA5, 0x203E):
                queue.insert(0, code)
                state = "roman"
                out += b"\x1b(J"
                continue
            mapped = 0xFF0D if code == 0x2212 else code
            if 0xFF61 <= mapped <= 0xFF9F:
                mapped = ix.katakana[mapped - 0xFF61]
            pointer = ix.first["jis0208"].get(mapped)
            if pointer is None:
                if state == "jis0208":
                    queue.insert(0, code)
                    state = "ascii"
                    out += b"\x1b(B"
                    continue
                return None
            if state != "jis0208":
                queue.insert(0, code)
                state = "jis0208"
                out += b"\x1b$B"
                continue
            out += bytes([pointer // 94 + 0x21, pointer % 94 + 0x21])
        else:
            raise ValueError(name)
    if name == "ISO-2022-JP" and state != "ascii":
        out += b"\x1b(B"
    return bytes(out)


def decode_requests(ix, name):
    """The byte sequences to decode in the encoding."""
    sequences = [bytes([b]) for b in range(256)]
    if name == "ISO-2022-JP":
        for escape in (b"\x1b(B", b"\x1b(J", b"\x1b(I", b"\x1b$@", b"\x1b$B"):
            sequences += [escape + bytes([b]) for b in range(256)]
        sequences += [b"\x1b$B" + bytes([a, b]) for a in range(0x20, 0x80) for b in range(256)]
        sequences += [b"\x1b", b"\x1b$", b"\x1b(", b"\x1b$A", b"\x1b(B\x1b(Bz", b"\x1b$B\x1b(B", b"\x1b$B!", b"\x1b$B!\x1b(Ba",
                      b"\x1b(J\\~", b"\x1b(I!_`", b"a\x0eb\x0fc", b"\x1b$B\x80", b"\x1b$B$\"\x1b", b"\x1b(Jz\x1b\x1b(Bz"]
        return sequences
    sequences += [bytes([a, b]) for a in range(0x80, 0x100) for b in range(256)]
    if name == "EUC-JP":
        sequences += [bytes([0x8F, a, b]) for a in range(0xA1, 0xFF) for b in range(0xA0, 0x100)]
        sequences += [b"\x8f", b"\x8f\xa1", b"\x8f\xa1a", b"\x8e", b"\x8e\xe0", b"\x8f\x41"]
    if name in ("GBK", "gb18030"):
        pointers = set()
        for pointer, _ in ix.ranges:
            pointers.update((pointer - 1, pointer, pointer + 1))
        pointers.update((7456, 7457, 7458, 39419, 39420, 188999, 189000, 1237575, 1237576, 1237599))
        for pointer in sorted(p for p in pointers if 0 <= p < 126 * 12600):
            sequences.append(bytes([pointer // 12600 + 0x81, pointer % 12600 // 1260 + 0x30, pointer % 1260 // 10 + 0x81, pointer % 10 + 0x30]))
        sequences += [b"\x81\x30", b"\x81\x30\x81", b"\x81\x30\x81a", b"\x81\x30a", b"\x81\x30\x81\x30\x81", b"\x84\x31\xa5\x30", b"\xff\x30\x81\x30"]
    return sequences


def encode_requests(ix):
    """The code points to encode, each alone, in every multi-byte encoding."""
    codes = [c for c in range(0x10000) if not 0xD800 <= c < 0xE000]
    above = {code for pairs in ix.pairs.values() for _, code in pairs if code >= 0x10000}
    return codes + sorted(above | {0x10000, 0x1F600, 0x20000, 0x10FFFF})


def run(data):
    from common import Tally, ask, build

    program = build(pathlib.Path(__file__).with_name("codepages.sb"))
    lines = subprocess.run([str(program), "single"], stdout=subprocess.PIPE, check=True).stdout.decode().split("\n")[:-1]
    answers = {}
    for line in lines:
        place, decoded, encoded = line.split(";")
        answers[PAGES[int(place)][0]] = ([int(c) for c in decoded.split()], {int(c): int(b) for c, b in (pair.split(":") for pair in encoded.split())})
    tally = Tally()
    found = labels(data)
    for case, name in SINGLE:
        points = read_index(data, name)
        if case not in answers:
            tally.check("decode", False, f"{name}: no answer")
            continue
        decoded, encoded = answers[case]
        for byte in range(256):
            want = byte if byte < 0x80 else (points[byte - 0x80] or 0xFFFD)
            tally.check("decode", decoded[byte] == want, f"{name} 0x{byte:02X}: U+{decoded[byte]:04X} for U+{want:04X}")
        first = {}
        for pointer, code in enumerate(points):
            if code and code not in first:
                first[code] = pointer + 0x80
        for code in range(0x80):
            first[code] = code
        for code, byte in first.items():
            tally.check("encode", encoded.get(code) == byte, f"{name} U+{code:04X}: {encoded.get(code)} for {byte}")
        extra = set(encoded) - set(first)
        tally.check("encode", not extra, f"{name}: encodes {sorted(extra)[:5]}, which the index has not")
    named = subprocess.run([str(program), "labels"], input="".join(f"{label}\n" for label in sorted(found)).encode(),
                           stdout=subprocess.PIPE, check=True).stdout.decode().split("\n")[:-1]
    for label, answer in zip(sorted(found), named):
        tally.check("labels", answer == str(found[label]), f"{label}: {answer} for {found[label]}")

    ix = Indexes(data)
    places = {name: len(SINGLE) + k for k, (_, name) in enumerate(MULTI)}

    def show(codes):
        return " ".join(str(0xFFFD if c == ERROR else c) for c in codes)

    for _, name in MULTI:
        sequences = decode_requests(ix, name)
        got = ask(program, [f"decode {places[name]} {s.hex()}" for s in sequences])
        for sequence, answer in zip(sequences, got):
            want = show(decode(ix, name, sequence))
            tally.check("decode", answer == want, f"{name} {sequence.hex()}: {answer} for {want}")
        codes = encode_requests(ix)
        got = ask(program, [f"encode {places[name]} {code}" for code in codes])
        for code, answer in zip(codes, got):
            bytes_ = encode(ix, name, [code])
            want = "none" if bytes_ is None else bytes_.hex()
            tally.check("encode", answer == want, f"{name} U+{code:04X}: {answer} for {want}")

    # Every index entry, both ways, in each encoding that reads the index.
    readers = {"jis0208": ["Shift_JIS", "EUC-JP", "ISO-2022-JP"], "jis0212": ["EUC-JP"], "gb18030": ["GBK", "gb18030"],
               "big5": ["Big5"], "euc-kr": ["EUC-KR"]}
    requests = []
    expected = []
    for index, names in readers.items():
        for pointer, code in ix.pairs[index]:
            for name in names:
                if index == "jis0208":
                    if name == "Shift_JIS":
                        leading = pointer // 188
                        trailing = pointer % 188
                        sequence = bytes([leading + (0x81 if leading < 0x1F else 0xC1), trailing + (0x40 if trailing < 0x3F else 0x41)])
                    elif pointer >= 94 * 94:
                        continue
                    elif name == "EUC-JP":
                        sequence = bytes([pointer // 94 + 0xA1, pointer % 94 + 0xA1])
                    else:
                        sequence = b"\x1b$B" + bytes([pointer // 94 + 0x21, pointer % 94 + 0x21]) + b"\x1b(B"
                elif index == "jis0212":
                    sequence = bytes([0x8F, pointer // 94 + 0xA1, pointer % 94 + 0xA1])
                elif index == "gb18030":
                    trailing = pointer % 190
                    sequence = bytes([pointer // 190 + 0x81, trailing + (0x40 if trailing < 0x3F else 0x41)])
                elif index == "big5":
                    trailing = pointer % 157
                    sequence = bytes([pointer // 157 + 0x81, trailing + (0x40 if trailing < 0x3F else 0x62)])
                else:
                    sequence = bytes([pointer // 190 + 0x81, pointer % 190 + 0x41])
                pairs = {1133: [0xCA, 0x304], 1135: [0xCA, 0x30C], 1164: [0xEA, 0x304], 1166: [0xEA, 0x30C]}
                special = name == "Big5" and pointer in pairs
                requests.append(f"decode {places[name]} {sequence.hex()}")
                expected.append((name, pointer, show(pairs[pointer] if special else [code])))
                if index != "jis0212":
                    bytes_ = encode(ix, name, [code])
                    requests.append(f"encode {places[name]} {code}")
                    expected.append((name, pointer, "none" if bytes_ is None else bytes_.hex()))
    got = ask(program, requests)
    for (name, pointer, want), answer in zip(expected, got):
        tally.check("index-entries", answer == want, f"{name} pointer {pointer}: {answer} for {want}")
    tally.finish()


def main():
    if len(sys.argv) < 3 or sys.argv[1] not in ("fetch", "tables", "run"):
        sys.exit(__doc__)
    data = pathlib.Path(sys.argv[2])
    {"fetch": fetch, "tables": tables, "run": run}[sys.argv[1]](data)


if __name__ == "__main__":
    main()
