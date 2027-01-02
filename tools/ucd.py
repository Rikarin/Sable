"""What the scripts of tools/ that read the Unicode Character Database share:
the version the tables are made from, and the reading of its files, which are
held to it. The files are downloaded by hand into tools/unicode/, which is not
committed, so that one of an older download may be among them.

To move to a new version, fetch that version's files, set VERSION, and run
tools/unicode-tables.py, idna-tables.py, shaping-tables.py and
web-encoding-tables.py, which each say what they read."""

import pathlib
import re
import sys

VERSION = "16.0.0"
DIRECTORY = pathlib.Path(__file__).resolve().parent / "unicode"

# The files that do not say their version: the database's oldest, and those
# of Microsoft's that HarfBuzz carries.
NAMELESS = {"UnicodeData.txt", "IndicSyllabicCategory-Additional.txt", "IndicPositionalCategory-Additional.txt", "IndicShapingInvalidCluster.txt"}


def version_of(name, text):
    """The version a file's first comments name, as "16.0.0", or none: in the
    file's own name ("# Scripts-16.0.0.txt"), or as a version ("# Version:
    16.0.0", and emoji-data.txt's "Emoji Version 16.0")."""
    comments = []
    for line in text.split("\n", 30)[:30]:
        if line.strip() and not line.startswith("#"):
            break
        comments.append(line)
    head = "\n".join(comments)
    found = re.search(rf"^#\s*{re.escape(pathlib.PurePath(name).stem)}-(\d+(?:\.\d+)+)\.txt", head, re.M) \
        or re.search(r"\bVersion:?\s+(\d+(?:\.\d+)+)", head)
    return ".".join((found.group(1).split(".") + ["0", "0"])[:3]) if found else None


def read(path):
    """The text of a file of the database; the program ends where it is
    another version's, or does not say which it is though it should."""
    path = pathlib.Path(path)
    try:
        text = path.read_text(encoding="utf-8")
    except FileNotFoundError:
        sys.exit(f"{path}: no such file; the script says where to fetch it")
    if path.name not in NAMELESS:
        version = version_of(path.name, text)
        if version is None:
            sys.exit(f"{path} does not say which version of Unicode it is of, and {VERSION}'s is wanted")
        if version != VERSION:
            sys.exit(f"{path} is of Unicode {version}, and {VERSION}'s is wanted")
    return text


def data_lines(path):
    """The fields of each line that has any, without its comment."""
    for line in read(path).split("\n"):
        line = line.split("#", 1)[0].strip()
        if line:
            yield [field.strip() for field in line.split(";")]


def code_range(field):
    """The first and the last code point of a field, "0041" or "0041..005A"."""
    first, _, last = field.partition("..")
    return int(first, 16), int(last or first, 16)


def unicode_data(directory):
    """The first and the last code point and the fields of each line of
    UnicodeData.txt, whose ranges are two lines there ("<CJK Ideograph,
    First>" and "<CJK Ideograph, Last>") and one here."""
    first = None
    for fields in data_lines(pathlib.Path(directory) / "UnicodeData.txt"):
        code = int(fields[0], 16)
        if fields[1].endswith(", First>"):
            first = code
            continue
        yield (first if fields[1].endswith(", Last>") else code), code, fields


# The general categories, in the order GeneralCategory's cases are in.
CATEGORIES = [
    "Lu", "Ll", "Lt", "Lm", "Lo",
    "Mn", "Mc", "Me",
    "Nd", "Nl", "No",
    "Pc", "Pd", "Ps", "Pe", "Pi", "Pf", "Po",
    "Sm", "Sc", "Sk", "So",
    "Zs", "Zl", "Zp",
    "Cc", "Cf", "Cs", "Co", "Cn",
]


def general_categories(directory):
    """Every code point's general category."""
    category = ["Cn"] * 0x110000
    for first, last, fields in unicode_data(directory):
        category[first:last + 1] = [fields[2]] * (last - first + 1)
    return category
