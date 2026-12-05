"""HarfBuzz's Indic, Khmer and Myanmar categories and positions, as
gen-indic-table.py derives them (to be folded into tools/shaping-tables.py)."""

import os

INDIC_BLOCKS = {
    "Devanagari", "Bengali", "Gurmukhi", "Gujarati", "Oriya", "Tamil", "Telugu", "Kannada", "Malayalam", "Myanmar",
    "Khmer", "Vedic Extensions", "General Punctuation", "Superscripts and Subscripts", "Devanagari Extended",
    "Myanmar Extended-B", "Myanmar Extended-A", "Myanmar Extended-C", "Basic Latin", "Latin-1 Supplement",
}
INDIC_SINGLES = [0xA0, 0x25CC]

# The machines' categories (HarfBuzz's exports).
INDIC_CATEGORIES = dict(
    X=0, C=1, V=2, N=3, H=4, ZWNJ=5, ZWJ=6, M=7, SM=8, A=9, VD=9, PLACEHOLDER=10, DOTTEDCIRCLE=11, RS=12, MPst=13,
    Repha=14, Ra=15, CM=16, Symbol=17, CS=18, VAbv=20, VBlw=21, VPre=22, VPst=23, Robatic=25, Xgroup=26, Ygroup=27,
    IV=2, DB=3, GB=10, As=32, MH=35, MR=36, MW=37, MY=38, PT=39, VS=40, ML=41,
)
POSITIONS = dict(
    START=0, RA_TO_BECOME_REPH=1, PRE_M=2, PRE_C=3, BASE_C=4, AFTER_MAIN=5, ABOVE_C=6, BEFORE_SUB=7, BELOW_C=8,
    AFTER_SUB=9, BEFORE_POST=10, POST_C=11, AFTER_POST=12, SMVD=13, END=14,
)

CATEGORY_MAP = {
    "Other": "X", "Avagraha": "Symbol", "Bindu": "SM", "Brahmi_Joining_Number": "PLACEHOLDER",
    "Cantillation_Mark": "A", "Consonant": "C", "Consonant_Dead": "C", "Consonant_Final": "CM",
    "Consonant_Head_Letter": "C", "Consonant_Initial_Postfixed": "C", "Consonant_Killer": "M",
    "Consonant_Medial": "CM", "Consonant_Placeholder": "PLACEHOLDER", "Consonant_Preceding_Repha": "Repha",
    "Consonant_Prefixed": "X", "Consonant_Subjoined": "CM", "Consonant_Succeeding_Repha": "CM",
    "Consonant_With_Stacker": "CS", "Gemination_Mark": "SM", "Invisible_Stacker": "H", "Joiner": "ZWJ",
    "Modifying_Letter": "X", "Non_Joiner": "ZWNJ", "Nukta": "N", "Number": "PLACEHOLDER",
    "Number_Joiner": "PLACEHOLDER", "Pure_Killer": "M", "Register_Shifter": "RS", "Syllable_Modifier": "SM",
    "Tone_Letter": "X", "Tone_Mark": "N", "Virama": "H", "Visarga": "SM", "Vowel": "V", "Vowel_Dependent": "M",
    "Vowel_Independent": "V",
}
POSITION_MAP = {
    "Not_Applicable": "END", "Left": "PRE_C", "Top": "ABOVE_C", "Bottom": "BELOW_C", "Right": "POST_C",
    "Bottom_And_Right": "POST_C", "Left_And_Right": "POST_C", "Top_And_Bottom": "BELOW_C",
    "Top_And_Bottom_And_Left": "BELOW_C", "Top_And_Bottom_And_Right": "POST_C", "Top_And_Left": "ABOVE_C",
    "Top_And_Left_And_Right": "POST_C", "Top_And_Right": "POST_C", "Overstruck": "AFTER_MAIN",
    "Visual_order_left": "PRE_M",
}
CATEGORY_OVERRIDES = {
    **{c: "VS" for c in range(0xFE00, 0xFE10)},
    0x2015: "PLACEHOLDER", 0x2022: "PLACEHOLDER", 0x25FB: "PLACEHOLDER", 0x25FC: "PLACEHOLDER",
    0x25FD: "PLACEHOLDER", 0x25FE: "PLACEHOLDER",
    0x0930: "Ra", 0x09B0: "Ra", 0x09F0: "Ra", 0x0A30: "Ra", 0x0AB0: "Ra", 0x0B30: "Ra", 0x0BB0: "Ra", 0x0C30: "Ra",
    0x0CB0: "Ra", 0x0D30: "Ra",
    0x0953: "SM", 0x0954: "SM", 0x0A40: "MPst", 0x0A72: "C", 0x0A73: "C", 0x1CF5: "C", 0x1CF6: "C",
    **{c: "A" for c in range(0x1CE2, 0x1CE9)}, 0x1CED: "A",
    **{c: "Symbol" for c in range(0xA8F2, 0xA8F8)},
    **{c: "Symbol" for c in [0x1CE9, 0x1CEA, 0x1CEB, 0x1CEC, 0x1CEE, 0x1CEF, 0x1CF0, 0x1CF1]},
    0x0A51: "M", 0x11301: "SM", 0x11302: "SM", 0x11303: "SM", 0x1133B: "N", 0x1133C: "N", 0x0AFB: "N", 0x0B55: "N",
    0x09FC: "PLACEHOLDER", 0x0C80: "PLACEHOLDER", 0x0D04: "PLACEHOLDER", 0x25CC: "DOTTEDCIRCLE",
    0x179A: "Ra", 0x17CC: "Robatic", 0x17C9: "Robatic", 0x17CA: "Robatic",
    **{c: "Xgroup" for c in [0x17C6, 0x17CB, 0x17CD, 0x17CE, 0x17CF, 0x17D0, 0x17D1]},
    0x17C7: "Ygroup", 0x17C8: "Ygroup", 0x17DD: "Ygroup", 0x17D3: "Ygroup", 0x17D9: "PLACEHOLDER",
    0x104E: "C", 0x1004: "Ra", 0x101B: "Ra", 0x105A: "Ra", 0x1032: "A", 0x1036: "A", 0x103A: "As", 0x103E: "MH",
    0x1060: "ML", 0x103C: "MR", 0x103D: "MW", 0x1082: "MW", 0x103B: "MY", 0x105E: "MY", 0x105F: "MY",
    **{c: "PT" for c in [0x1063, 0x1064, 0x1069, 0x106A, 0x106B, 0x106C, 0x106D, 0xAA7B]},
    **{c: "SM" for c in [0x1038, 0x1087, 0x1088, 0x1089, 0x108A, 0x108B, 0x108C, 0x108D, 0x108F, 0x109A, 0x109B, 0x109C]},
    0x104A: "PLACEHOLDER",
}
POSITION_OVERRIDES = {0x0A51: "BELOW_C", 0x0B01: "BEFORE_SUB"}


def ranged(path):
    out = {}
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.split("#", 1)[0]
            fields = [x.strip() for x in line.split(";")]
            if len(fields) < 2:
                continue
            first, _, last = fields[0].partition("..")
            for u in range(int(first, 16), int(last or first, 16) + 1):
                out[u] = fields[1]
    return out


def matra_position(u, pos, block):
    if pos == "PRE_C":
        return "PRE_M"
    if pos == "POST_C":
        return {"Devanagari": "AFTER_SUB", "Bengali": "AFTER_POST", "Gurmukhi": "AFTER_POST", "Gujarati": "AFTER_POST",
                "Oriya": "AFTER_POST", "Tamil": "AFTER_POST", "Malayalam": "AFTER_POST",
                "Telugu": "BEFORE_SUB" if u <= 0x0C42 else "AFTER_SUB",
                "Kannada": "BEFORE_SUB" if u < 0x0CC3 or u > 0x0CD6 else "AFTER_SUB"}.get(block, "AFTER_SUB")
    if pos == "ABOVE_C":
        return {"Devanagari": "AFTER_SUB", "Gurmukhi": "AFTER_POST", "Gujarati": "AFTER_SUB", "Oriya": "AFTER_MAIN",
                "Tamil": "AFTER_SUB", "Telugu": "BEFORE_SUB", "Kannada": "BEFORE_SUB"}.get(block, "AFTER_SUB")
    if pos == "BELOW_C":
        return {"Devanagari": "AFTER_SUB", "Bengali": "AFTER_SUB", "Gurmukhi": "AFTER_POST", "Gujarati": "AFTER_POST",
                "Oriya": "AFTER_SUB", "Tamil": "AFTER_POST", "Telugu": "BEFORE_SUB", "Kannada": "BEFORE_SUB",
                "Malayalam": "AFTER_POST"}.get(block, "AFTER_SUB")
    raise AssertionError(pos)


def indic_properties(ucd):
    """{code point: (category, position)} for those not (X, END)."""
    files = [ranged(os.path.join(ucd, name)) for name in
             ("IndicSyllabicCategory.txt", "IndicPositionalCategory.txt", "Blocks.txt")]
    defaults = ("Other", "Not_Applicable", "No_Block")
    combined = {}
    for i, d in enumerate(files):
        for u, v in d.items():
            if i == 2 and u not in combined:
                continue
            combined.setdefault(u, list(defaults))[i] = v
    combined = {k: v for k, v in combined.items() if k in INDIC_SINGLES or v[2] in INDIC_BLOCKS}
    data = {k: (CATEGORY_MAP[c], POSITION_MAP[p], b) for k, (c, p, b) in combined.items()}
    for k, cat in CATEGORY_OVERRIDES.items():
        _, pos, _ = data.get(k, ("X", "END", None))
        data[k] = (cat, pos, files[2].get(k, "No_Block"))
    for k, (cat, pos, block) in data.items():
        if cat not in ("CM", "SM", "RS", "H", "M", "MPst"):
            data[k] = (cat, "END", block)
    for k, (cat, pos, block) in data.items():
        if cat in ("C", "CS", "Ra", "CM", "V", "PLACEHOLDER", "DOTTEDCIRCLE"):
            pos = "BASE_C"
        elif cat in ("M", "MPst"):
            if block.startswith("Khmer") or block.startswith("Myanmar"):
                cat = {"PRE_C": "VPre", "ABOVE_C": "VAbv", "BELOW_C": "VBlw", "POST_C": "VPst"}[pos]
            else:
                pos = matra_position(k, pos, block)
        elif cat in ("SM", "VD", "A", "Symbol"):
            pos = "SMVD"
        data[k] = (cat, pos, block)
    for k, pos in POSITION_OVERRIDES.items():
        cat, _, block = data.get(k, ("X", "END", None))
        data[k] = (cat, pos, block)
    return {k: (INDIC_CATEGORIES[c], POSITIONS[p]) for k, (c, p, _) in data.items()
            if (INDIC_CATEGORIES[c], POSITIONS[p]) != (0, 14)}
