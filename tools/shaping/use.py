"""The Universal Shaping Engine's categories, as gen-use-table.py derives
them (to be folded into tools/shaping-tables.py)."""

import os
from indic import ranged

# The machine's categories (HarfBuzz's exports).
USE_CATEGORIES = dict(
    O=0, B=1, N=4, GB=5, CGJ=6, SUB=11, H=12, HN=13, ZWNJ=14, WJ=16, R=18, CS=43, IS=44, Sk=48, G=49, J=50, SB=51,
    SE=52, HVM=53, HM=54, HR=55, RK=56, FAbv=24, FBlw=25, FPst=26, MAbv=27, MBlw=28, MPst=29, MPre=30, CMAbv=31,
    CMBlw=32, VAbv=33, VBlw=34, VPst=35, VPre=22, VMAbv=37, VMBlw=38, VMPst=39, VMPre=23, SMAbv=41, SMBlw=42,
    FMAbv=45, FMBlw=46, FMPst=47,
)
DISABLED = {"Arabic", "Lao", "Samaritan", "Syriac", "Thai"}
USE_POSITIONS = {
    "F": {"Abv": ["Top"], "Blw": ["Bottom"], "Pst": ["Right"]},
    "M": {"Abv": ["Top"], "Blw": ["Bottom", "Bottom_And_Left", "Bottom_And_Right"], "Pst": ["Right"],
          "Pre": ["Left", "Top_And_Bottom_And_Left"]},
    "CM": {"Abv": ["Top"], "Blw": ["Bottom", "Overstruck"]},
    "V": {"Abv": ["Top", "Top_And_Bottom", "Top_And_Bottom_And_Right", "Top_And_Right"],
          "Blw": ["Bottom", "Overstruck", "Bottom_And_Right"], "Pst": ["Right"],
          "Pre": ["Left", "Top_And_Left", "Top_And_Left_And_Right", "Left_And_Right"]},
    "VM": {"Abv": ["Top"], "Blw": ["Bottom", "Overstruck"], "Pst": ["Right"], "Pre": ["Left"]},
    "SM": {"Abv": ["Top"], "Blw": ["Bottom"]},
    "FM": {"Abv": ["Top"], "Blw": ["Bottom"], "Pst": ["Not_Applicable"]},
}


def use_kind(u, isc, di, gc, jt):
    """The USE's class of the character, before its position."""
    def base():
        return (isc in ("Number", "Consonant", "Consonant_Head_Letter", "Tone_Letter", "Vowel_Independent")
                or (jt in ("C", "D", "L", "R") and isc != "Joiner")
                or (gc == "Lo" and isc in ("Avagraha", "Bindu", "Consonant_Final", "Consonant_Medial",
                                           "Consonant_Subjoined", "Vowel", "Vowel_Dependent")))

    def base_other():
        return isc == "Consonant_Placeholder" or u in (0x2015, 0x2022, 0x25FB, 0x25FC, 0x25FD, 0x25FE)

    def cgj():
        return isc == "Joiner" or (di and gc in ("Mc", "Me", "Mn"))

    def word_joiner():
        return (di and u not in (0x115F, 0x1160, 0x3164, 0xFFA0, 0x1BCA0, 0x1BCA1, 0x1BCA2, 0x1BCA3)
                and isc == "Other" and not cgj()) or gc == "Cn"

    found = []
    if base(): found.append("B")
    if isc == "Brahmi_Joining_Number": found.append("N")
    if base_other(): found.append("GB")
    if cgj(): found.append("CGJ")
    if (isc == "Consonant_Final" and gc != "Lo") or isc == "Consonant_Succeeding_Repha": found.append("F")
    if isc == "Syllable_Modifier": found.append("FM")
    if (isc == "Consonant_Medial" and gc != "Lo") or isc == "Consonant_Initial_Postfixed": found.append("M")
    if isc in ("Nukta", "Gemination_Mark", "Consonant_Killer"): found.append("CM")
    if isc == "Consonant_Subjoined" and gc != "Lo": found.append("SUB")
    if isc == "Consonant_With_Stacker": found.append("CS")
    if isc == "Virama" and u != 0x0DCA: found.append("H")
    if u == 0x0DCA: found.append("HVM")
    if isc == "Number_Joiner": found.append("HN")
    if isc == "Invisible_Stacker" and u != 0x1A60: found.append("IS")
    if isc == "Hieroglyph": found.append("G")
    if isc == "Hieroglyph_Modifier": found.append("HM")
    if isc == "Hieroglyph_Mirror": found.append("HR")
    if isc == "Hieroglyph_Joiner": found.append("J")
    if isc in ("Hieroglyph_Mark_Begin", "Hieroglyph_Segment_Begin"): found.append("SB")
    if isc in ("Hieroglyph_Mark_End", "Hieroglyph_Segment_End"): found.append("SE")
    if isc == "Non_Joiner": found.append("ZWNJ")
    if ((gc == "Po" or isc in ("Consonant_Dead", "Joiner", "Modifying_Letter", "Other")) and not base()
            and not base_other() and not cgj() and isc != "Symbol_Modifier" and not word_joiner()):
        found.append("O")
    if isc == "Reordering_Killer": found.append("RK")
    if isc in ("Consonant_Preceding_Repha", "Consonant_Prefixed"): found.append("R")
    if u == 0x1A60: found.append("Sk")
    if isc == "Symbol_Modifier": found.append("SM")
    if isc == "Pure_Killer" or (gc != "Lo" and isc in ("Vowel", "Vowel_Dependent")): found.append("V")
    if isc in ("Tone_Mark", "Cantillation_Mark", "Register_Shifter", "Visarga") or (gc != "Lo" and isc == "Bindu"):
        found.append("VM")
    if word_joiner(): found.append("WJ")
    assert len(found) == 1, (hex(u), isc, di, gc, jt, found)
    return found[0]


def use_properties(ucd):
    """{code point: USE category} for those not O."""
    isc = ranged(os.path.join(ucd, "IndicSyllabicCategory.txt"))
    ipc = ranged(os.path.join(ucd, "IndicPositionalCategory.txt"))
    for u, v in ranged(os.path.join(ucd, "IndicSyllabicCategory-Additional.txt")).items():
        isc[u] = "Syllable_Modifier" if v == "Consonant_Final_Modifier" else v
    for u, v in ranged(os.path.join(ucd, "IndicPositionalCategory-Additional.txt")).items():
        ipc[u] = "Not_Applicable" if v == "NA" else v
    joining = {}
    with open(os.path.join(ucd, "ArabicShaping.txt"), encoding="utf-8") as f:
        for line in f:
            fields = [x.strip() for x in line.split("#", 1)[0].split(";")]
            if len(fields) > 2:
                joining[int(fields[0], 16)] = fields[2]
    ignorable = set()
    with open(os.path.join(ucd, "DerivedCoreProperties.txt"), encoding="utf-8") as f:
        for line in f:
            fields = [x.strip() for x in line.split("#", 1)[0].split(";")]
            if len(fields) > 1 and fields[1] == "Default_Ignorable_Code_Point":
                first, _, last = fields[0].partition("..")
                ignorable.update(range(int(first, 16), int(last or first, 16) + 1))
    scripts = ranged(os.path.join(ucd, "Scripts.txt"))
    general = {}
    first = None
    with open(os.path.join(ucd, "UnicodeData.txt"), encoding="utf-8") as f:
        for line in f:
            fields = line.split(";")
            code = int(fields[0], 16)
            if fields[1].endswith(", First>"):
                first = code
                continue
            for c in range(first if fields[1].endswith(", Last>") else code, code + 1):
                general[c] = fields[2]
    out = {}
    for u in set(isc) | set(ipc) | set(joining) | ignorable:
        if scripts.get(u, "Unknown") in DISABLED:
            continue
        s, p = isc.get(u, "Other"), ipc.get(u, "Not_Applicable")
        if 0x1CE2 <= u <= 0x1CE8: s = "Cantillation_Mark"
        if 0x0F18 <= u <= 0x0F19 or 0x0F3E <= u <= 0x0F3F: s = "Vowel_Dependent"
        if u == 0x1CED: s = "Tone_Mark"
        kind = use_kind(u, s, u in ignorable, general.get(u, "Cn"), joining.get(u, "X"))
        if u in (0x11302, 0x11303, 0x114C1): p = "Top"
        if u == 0x113CF: p = "Bottom"
        positions = USE_POSITIONS.get(kind)
        if positions:
            found = [k for k, v in positions.items() if p in v]
            assert len(found) == 1, (hex(u), p, kind)
            kind += found[0]
        if kind != "O":
            out[u] = USE_CATEGORIES[kind]
    return out
