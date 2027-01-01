#!/usr/bin/env python3
"""Writes lib/Sable.Text/HyphenationPatterns.sb from hyph-utf8's patterns.

    python3 -I tools/hyphenation-patterns.py [directory]

The directory (default tools/hyphenation/) holds, for each language that
ships, its patterns and exceptions as hyph-utf8 publishes them as text, and
the TeX file they are made from, which says their license, fetched by hand
once, never at build time, from

    https://raw.githubusercontent.com/hyphenation/tex-hyphen/master/hyph-utf8/tex/generic/hyph-utf8/patterns/txt/hyph-<tag>.pat.txt
    https://raw.githubusercontent.com/hyphenation/tex-hyphen/master/hyph-utf8/tex/generic/hyph-utf8/patterns/txt/hyph-<tag>.hyp.txt
    https://raw.githubusercontent.com/hyphenation/tex-hyphen/master/hyph-utf8/tex/generic/hyph-utf8/patterns/tex/hyph-<tag>.tex

They are not committed (.gitignore); the tables made from them are. Each
file's SHA-256 is checked against LANGUAGES below, so the tables are what
these files make.

The languages, and why each may ship (#1104): a language's patterns are
added only once their license has been read and allows it, and is written
here and, with the copyright notice it asks to be kept, above its tables.

- en-US: hyph-en-us, Gerard D.C. Kuiken's ushyphmax.tex (2005-05-30),
  Liang's and Knuth's patterns of plain TeX's hyphen.tex with Kuiken's
  from the TUGboat hyphenation exception log, 4938 patterns and 14
  exceptions. License (its header): "Copying and distribution of this
  file, with or without modification, are permitted in any medium without
  royalty provided the copyright notice and this notice are preserved."
  Its hyphenmins for typesetting: 2 letters before a hyphen, 3 after.

No other language ships: the rest are under licenses not yet read one by
one (some LPPL, some GPL or LGPL, by Anbu#118's account), and each would be
30 to 100 kB more of Sable.Text, in the program that hyphenates only.

The tables of a language <L> (its tag without '-', 'EnUs'):

- hyphenation<L>Alphabet: the letters its patterns are of, '.' (a word's
  edge) first. A letter's place in it is its number.
- hyphenation<L>Patterns: every pattern as hyph-utf8 writes it (letters,
  and between them the digits of Liang's levels), ' ' or a line's end
  after each: those that begin with the same two letters together, in the
  order of those letters' places in the alphabet, and among them in the
  order of their letters' scalars.
- hyphenation<L>Buckets: where in Patterns those of each first two letters
  begin, for letters a and b at a × n + b (n the alphabet's size), and one
  more for the end: four digits each, '0' (0) to 'O' (31), the most
  significant first. Every pattern has two letters or more.
- hyphenation<L>Exceptions: each exception, a word with '-' where it may
  be broken, ' ' or a line's end after each, in the order of their letters'
  scalars.
"""

import argparse
import hashlib
import os
import pathlib
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
OUTPUT = ROOT / "lib/Sable.Text/HyphenationPatterns.sb"
DIGITS = "".join(chr(0x30 + i) for i in range(32))  # '0'..'O'

# tag, name in the tables, hyph-utf8's file name, the least letters before
# and after a hyphen, the SHA-256 of the .pat.txt, .hyp.txt and .tex files.
LANGUAGES = [
    ("en-US", "EnUs", "hyph-en-us", 2, 3, {
        "pat.txt": "0f57318b878b132547ae92db39a6e1d1cf2a05d9008874955d6ecb910007a463",
        "hyp.txt": "5e785c27e151f878c312991d937b5582615b77737ab30bac413d5967d6aa21da",
        "tex": "f4ffcd96c5cbc886bdad23f95dcae8edc3cd3620eae62f7946eceda97c4e68f8",
    }),
]


def checked(directory, stem, kind, digest):
    path = os.path.join(directory, f"{stem}.{kind}")
    with open(path, "rb") as f:
        data = f.read()
    actual = hashlib.sha256(data).hexdigest()
    if actual != digest:
        sys.exit(f"{path}: SHA-256 {actual}, not {digest}")
    return data.decode("utf-8")


def header_comment(tex):
    """The license and copyright lines of the TeX file's header, as '//' lines."""
    lines = []
    for line in tex.split("\n"):
        if not line.startswith("%"):
            break
        text = line[1:].rstrip()
        if text.strip().startswith("=========="):
            break
        lines.append(("//" + text).rstrip())
    return lines


def letters(pattern):
    return "".join(c for c in pattern if not c.isdigit())


def number(value, width):
    out = []
    for _ in range(width):
        out.append(DIGITS[value % 32])
        value //= 32
    if value:
        raise ValueError("does not fit")
    return "".join(reversed(out))


def text_lines(words, width=96):
    """The words, ' ' between them, in lines of at most 'width' characters:
    the lines, and the text they make, '\\n' between them."""
    lines = []
    line = ""
    for word in words:
        if line and len(line) + 1 + len(word) > width:
            lines.append(line)
            line = word
        else:
            line = word if not line else line + " " + word
    if line:
        lines.append(line)
    return lines


def literal(lines):
    for line in lines:
        assert "\\" not in line and '"' not in line
    return '"""\n' + "\n".join("    " + line for line in lines) + '\n    """'


def language_tables(directory, tag, name, stem, before, after, digests):
    patterns = checked(directory, stem, "pat.txt", digests["pat.txt"]).split()
    exceptions = checked(directory, stem, "hyp.txt", digests["hyp.txt"]).split()
    tex = checked(directory, stem, "tex", digests["tex"])
    alphabet = "." + "".join(sorted(set("".join(letters(p) for p in patterns)) - {"."}))
    for word in exceptions:
        assert all(c in alphabet or c == "-" for c in word), word
    exceptions.sort(key=lambda word: word.replace("-", ""))
    rank = {c: i for i, c in enumerate(alphabet)}
    for p in patterns:
        assert len(letters(p)) >= 2, p
    # By their buckets, and in a bucket by their scalars, which the reader
    # stops at once past the word's.
    patterns.sort(key=lambda p: ([rank[c] for c in letters(p)[:2]], letters(p)))
    lines = text_lines(patterns)
    text = "\n".join(lines)
    # Where each pattern starts in the text, and so each bucket.
    starts = []
    at = 0
    for line in lines:
        for word in line.split(" "):
            starts.append(at)
            at += len(word.encode("utf-8")) + 1
    size = len(alphabet)
    buckets = []
    k = 0
    for bucket in range(size * size + 1):
        while k < len(patterns) and (rank[letters(patterns[k])[0]] * size + rank[letters(patterns[k])[1]]) < bucket:
            k += 1
        buckets.append(starts[k] if k < len(patterns) else len(text.encode("utf-8")))
    index = "".join(number(b, 4) for b in buckets)
    index_lines = [index[i:i + 96] for i in range(0, len(index), 96)]
    # The index's reader skips the line breaks: 24 entries a line.
    assert all(len(line) == 96 for line in index_lines[:-1])
    notice = "\n".join(header_comment(tex))
    return "\n".join([
        f"// ---- {tag}: {stem} of hyph-utf8, {len(patterns)} patterns, {len(exceptions)} exceptions ----",
        "//",
        "// The header of the file these are made from, its copyright and license:",
        "//",
        notice,
        "",
        f"const hyphenation{name}Tag = \"{tag}\"",
        f"const hyphenation{name}LeastBefore = {before}",
        f"const hyphenation{name}LeastAfter = {after}",
        f"const hyphenation{name}Alphabet = \"{alphabet}\"",
        f"const hyphenation{name}Buckets = {literal(index_lines)}",
        f"const hyphenation{name}Patterns = {literal(lines)}",
        f"const hyphenation{name}Exceptions = {literal(text_lines(exceptions))}",
        "",
    ])


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("directory", nargs="?", default=ROOT / "tools/hyphenation", help="where hyph-utf8's files are")
    directory = parser.parse_args(arguments).directory
    parts = [language_tables(directory, *language) for language in LANGUAGES]
    header = (
        "module Sable.Text\n\n"
        "// Generated by tools/hyphenation-patterns.py from hyph-utf8's hyphenation\n"
        "// patterns; do not edit. That script says where they come from, why each\n"
        "// language may ship, and how these tables are laid out. Hyphenation.sb\n"
        "// reads them.\n\n"
    )
    with open(OUTPUT, "w", encoding="utf-8", newline="\n") as f:
        f.write(header + "\n".join(parts))
    print(f"wrote {OUTPUT}: {os.path.getsize(OUTPUT)} bytes")


if __name__ == "__main__":
    main()
