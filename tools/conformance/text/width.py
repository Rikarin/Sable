#!/usr/bin/env python3
"""Sable.Text's column widths against the C library's wcwidth(), an
independent source: every scalar's `Char.columnWidth()`, which width.sb
answers, built from this repository's library, beside the C library's
answer in a UTF-8 locale.

    python3 -I tools/conformance/text/width.py [locale]

The locale is en_US.UTF-8 unless given (C.UTF-8 where that is what the
system has). glibc's wcwidth() is made from the Unicode data of its own
version by its own script (localedata/unicode-gen); macOS's from its own.
Where the two differ, the difference is listed below with its reason, by
what Sable gives, what wcwidth() gives and the scalar's general category
(Python's unicodedata, whose Unicode version is printed): a difference
listed is counted as one, and one not listed fails, its scalars printed.

The differences, as a reason each (REASONS):

- A control (Cc): Sable 0, wcwidth() -1, "not printable". A control has no
  width of its own, and Sable gives the 0 a caller can add up.
- A format character that is not Grapheme_Cluster_Break Control (Cf, the
  prepended concatenation marks such as U+0600 ARABIC NUMBER SIGN, which
  is drawn, over the digits after it): Sable 1, wcwidth() 0.
- A format character (Cf) wcwidth() takes for one column, the soft hyphen
  U+00AD above all: Sable 0, as Grapheme_Cluster_Break Control; a
  terminal draws a soft hyphen as nothing or as '-'.
- A spacing mark (Mc) alone: Sable 1, for the column it takes, where
  macOS's wcwidth() gives 0 (glibc's 1). In a cluster it adds none: the
  cluster takes its widest scalar's columns.
- A spacing mark that extends a grapheme cluster (Mc with
  Other_Grapheme_Extend, as U+09BE BENGALI VOWEL SIGN AA): Sable 0, the
  character before it taking the cluster's column.
- U+1734 HANUNOO SIGN PAMUDPOD, such a mark since Unicode 14 (Mn before):
  Sable 0, the 1 of a glibc that has it as Mc.
- The circled numbers on black squares (U+3248 to U+324F), which are
  ambiguous (East_Asian_Width A): Sable 1, as every ambiguous one unless
  asked wide; glibc takes these eight, alone of them, for 2.
- A Hangul medial vowel or final consonant (Grapheme_Cluster_Break V or T:
  U+1160 to U+11FF, U+D7B0 to U+D7FF): Sable 0, as the part of the syllable
  before it; macOS's wcwidth() gives Hangul Jamo Extended-B's 1.
- A mark Unicode 16 made spacing (U+1171E AHOM CONSONANT SIGN MEDIAL RA):
  Sable 1, an older Unicode's 0.
- A code point that is not assigned or not printable in the C library's
  Unicode, older than Sable's (Cn, Co, Cs to Python, or -1 from wcwidth()
  of a letter Unicode has added since): Sable gives its block's width.
- A symbol Unicode 16 made wide (East_Asian_Width W, where it was N:
  the trigrams and hexagrams U+2630, U+4DC0 on, Tai Xuan Jing's, the
  counting rod numerals): Sable 2, an older Unicode's 1.

Run on macOS 27 (wcwidth() of an older Unicode, Python's unicodedata of
15.1): 285977 scalars the same, none different without a reason; 825345
of the rest unassigned or unprintable there, the others as above. On
glibc 2.35 (Unicode 14; Python's unicodedata of 13, C.UTF-8): 281977 the
same, none different without a reason, 829837 unassigned or unprintable.
"""

import locale
import pathlib
import subprocess
import sys
import unicodedata
import ctypes
import ctypes.util

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, build


# Marks Unicode 16 made spacing (Mc, Grapheme_Cluster_Break SpacingMark),
# which older tables have as nonspacing (Mn).
UNICODE_16_SPACING = {0x1171E}

# A mark Unicode 14 made spacing, with Other_Grapheme_Extend.
UNICODE_14_SPACING = {0x1734}

# Ambiguous scalars glibc's own script (utf8_gen.py) makes wide.
GLIBC_WIDE = range(0x3248, 0x3250)


def reason(code, ours, theirs):
    """Why Sable and wcwidth() differ on the scalar, or None."""
    category = unicodedata.category(chr(code))
    if category == "Cc":
        return "control: 0 for wcwidth()'s -1" if ours == 0 and theirs == -1 else None
    if category == "Cf":
        if ours == 1 and theirs == 0:
            return "prepended concatenation mark (Cf, drawn): 1 for 0"
        if ours == 0:
            return "format character (Cf, Grapheme_Cluster_Break Control): 0"
    if category == "Mc" and ours == 0:
        return "spacing mark that extends a cluster (Other_Grapheme_Extend): 0"
    if category == "Mc" and ours == 1 and theirs == 0:
        return "spacing mark (Mc): 1, for the column it takes"
    if (0x1160 <= code <= 0x11FF or 0xD7B0 <= code <= 0xD7FF) and ours == 0:
        return "Hangul vowel or final consonant (Grapheme_Cluster_Break V, T): 0"
    if code in UNICODE_16_SPACING and ours == 1 and theirs == 0:
        return "a mark Unicode 16 made a spacing one (Mc): 1"
    if code in UNICODE_14_SPACING and ours == 0 and theirs == 1:
        return "a mark Unicode 14 made a spacing one that extends a cluster: 0"
    if code in GLIBC_WIDE and ours == 1 and theirs == 2:
        return "ambiguous, which glibc makes wide (U+3248 to U+324F): 1"
    if category in ("Cn", "Co") or theirs == -1:
        return "not assigned, or not printable, in the C library's Unicode"
    if ours == 2 and theirs == 1 and unicodedata.east_asian_width(chr(code)) == "N":
        return "made wide by Unicode 16 (trigrams, hexagrams, counting rods)"
    return None


def main():
    name = sys.argv[1] if len(sys.argv) > 1 else "en_US.UTF-8"
    try:
        locale.setlocale(locale.LC_CTYPE, name)
    except locale.Error:
        locale.setlocale(locale.LC_CTYPE, "C.UTF-8")
    libc = ctypes.CDLL(ctypes.util.find_library("c"))
    libc.wcwidth.argtypes = [ctypes.c_int]
    libc.wcwidth.restype = ctypes.c_int
    print(f"Python's unicodedata: Unicode {unicodedata.unidata_version}; locale {locale.setlocale(locale.LC_CTYPE)}")

    program = build(pathlib.Path(__file__).with_name("width.sb"))
    lines = subprocess.run([str(program)], stdout=subprocess.PIPE, check=True).stdout.decode().split("\n")[:-1]
    starts = [(int(first), int(value)) for first, value in (line.split(";") for line in lines)]
    tally = Tally()
    for k, (first, ours) in enumerate(starts):
        end = starts[k + 1][0] if k + 1 < len(starts) else 0x110000
        for code in range(first, end):
            if 0xD800 <= code < 0xE000:
                continue
            theirs = libc.wcwidth(code)
            if ours == theirs:
                tally.check("width", True, "")
                continue
            why = reason(code, ours, theirs)
            if why is None:
                tally.check("width", False, f"U+{code:04X} ({unicodedata.category(chr(code))}): {ours}, wcwidth() {theirs}")
            else:
                tally.skip("width", why)
    tally.finish()


if __name__ == "__main__":
    main()
