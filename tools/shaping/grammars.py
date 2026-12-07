"""The syllable grammars of HarfBuzz's Indic, Khmer, Myanmar and Universal
Shaping Engine shapers (hb-ot-shaper-*-machine.rl, HarfBuzz 10.1.0),
written out here as the machines' grammars over the categories of
indic.py and use.py, and compiled to the DFAs ShapingTables.sb has.

A grammar is HarfBuzz's: `.` and juxtaposition concatenate, `|`
alternates (looser than concatenation), `?`, `*` and `+` repeat. A
machine finds the longest syllable at each place, the first of its kinds
where two are as long, and a glyph of none of them is a syllable alone.
"""

from indic import INDIC_CATEGORIES
from machines import compile_machine, grammar, minimized
from use import USE_CATEGORIES

KHMER = """
c = (C | Ra | V);
cn = c.((ZWJ|ZWNJ)?.Robatic)?;
joiner = (ZWJ | ZWNJ);
xgroup = (joiner*.Xgroup)*;
ygroup = Ygroup*;
matra_group = VPre? xgroup VBlw? xgroup (joiner?.VAbv)? xgroup VPst?;
syllable_tail = xgroup matra_group xgroup (H.c)? ygroup;
broken_cluster = Robatic? (H.cn)* (H | syllable_tail);
consonant_syllable = (cn|PLACEHOLDER|DOTTEDCIRCLE) broken_cluster;
"""
MYANMAR = """
j = ZWJ|ZWNJ;
k = (Ra As H);
c = C|Ra;
medial_group = MY? As? MR? ((MW MH? ML? | MH ML? | ML) As?)?;
main_vowel_group = (VPre.VS?)* VAbv* VBlw* A* (DB As?)?;
post_vowel_group = VPst MH? ML? As* VAbv* A* (DB As?)?;
pwo_tone_group = PT A* DB? As?;
complex_syllable_tail = As* medial_group main_vowel_group post_vowel_group* pwo_tone_group* SM* j?;
syllable_tail = (H (c|IV).VS?)* (H | complex_syllable_tail);
consonant_syllable = (k|CS)? (c|IV|GB|DOTTEDCIRCLE).VS? syllable_tail;
broken_cluster = k? VS? syllable_tail;
"""
INDIC = """
c = (C | Ra);
n = ((ZWNJ?.RS)? (N.N?)?);
z = ZWJ|ZWNJ;
reph = (Ra H | Repha);
cn = c.ZWJ?.n?;
symbol = Symbol.N?;
matra_group = z*.(M | SM? MPst).N?.H?;
syllable_tail = (z?.SM.SM?.ZWNJ?)? (A | VD)*;
halant_group = (z?.H.(ZWJ.N?)?);
final_halant_group = halant_group | H.ZWNJ;
medial_group = CM?;
halant_or_matra_group = (final_halant_group | matra_group*);
complex_syllable_tail = (halant_group.cn)* medial_group halant_or_matra_group syllable_tail;
consonant_syllable = (Repha|CS)? cn complex_syllable_tail;
vowel_syllable = reph? V.n? (ZWJ | complex_syllable_tail);
standalone_cluster = ((Repha|CS)? PLACEHOLDER | reph? DOTTEDCIRCLE).n? complex_syllable_tail;
symbol_cluster = symbol syllable_tail;
broken_cluster = reph? n? complex_syllable_tail;
"""
USE = """
h = H | HVM | IS | Sk;
consonant_modifiers = CMAbv* CMBlw* ((h B | SUB) CMAbv* CMBlw*)*;
medial_consonants = MPre? MAbv? MBlw? MPst?;
dependent_vowels = VPre* VAbv* VBlw* VPst* | H;
vowel_modifiers = HVM? VMPre* VMAbv* VMBlw* VMPst*;
final_consonants = FAbv* FBlw* FPst*;
final_modifiers = FMAbv* FMBlw* | FMPst?;
complex_syllable_start = (R | CS)? (B | GB);
complex_syllable_middle = consonant_modifiers medial_consonants dependent_vowels vowel_modifiers (Sk B)*;
complex_syllable_tail = complex_syllable_middle final_consonants final_modifiers;
number_joiner_terminated_cluster_tail = (HN N)* HN;
numeral_cluster_tail = (HN N)+;
symbol_cluster_tail = SMAbv+ SMBlw* | SMBlw+;
virama_terminated_cluster_tail = consonant_modifiers (IS | RK);
virama_terminated_cluster = complex_syllable_start virama_terminated_cluster_tail;
sakot_terminated_cluster_tail = complex_syllable_middle Sk;
sakot_terminated_cluster = complex_syllable_start sakot_terminated_cluster_tail;
standard_cluster = complex_syllable_start complex_syllable_tail;
tail = complex_syllable_tail | sakot_terminated_cluster_tail | symbol_cluster_tail | virama_terminated_cluster_tail;
broken_cluster = R? (tail | number_joiner_terminated_cluster_tail | numeral_cluster_tail);
number_joiner_terminated_cluster = N number_joiner_terminated_cluster_tail;
numeral_cluster = N numeral_cluster_tail?;
symbol_cluster = (O | GB | SB) tail?;
hieroglyph_cluster = SB* G HR? HM? SE* (J SB* (G HR? HM? SE*)?)*;
virama_terminated = virama_terminated_cluster ZWNJ?;
sakot_terminated = sakot_terminated_cluster ZWNJ?;
standard = standard_cluster ZWNJ?;
number_joiner_terminated = number_joiner_terminated_cluster ZWNJ?;
numeral = numeral_cluster ZWNJ?;
symbol = symbol_cluster ZWNJ?;
hieroglyph = hieroglyph_cluster ZWNJ?;
broken = broken_cluster ZWNJ?;
"""

# Each machine: its grammar, its categories, how many there are, its
# syllables (each a name of the grammar and its kind, HarfBuzz's number
# for it) in the order HarfBuzz's machine lists them, and the kind of a
# glyph that is of none.
MACHINES = {
    "khmer": (KHMER, INDIC_CATEGORIES, 42, [("consonant_syllable", 0), ("broken_cluster", 1)], 2),
    "myanmar": (MYANMAR, INDIC_CATEGORIES, 42, [("consonant_syllable", 0), ("j", 2), ("broken_cluster", 1)], 2),
    "indic": (INDIC, INDIC_CATEGORIES, 42, [("consonant_syllable", 0), ("vowel_syllable", 1), ("standalone_cluster", 2),
                                            ("symbol_cluster", 3), ("broken_cluster", 4)], 5),
    "use": (USE, USE_CATEGORIES, 57, [("virama_terminated", 0), ("sakot_terminated", 1), ("standard", 2),
                                      ("number_joiner_terminated", 3), ("numeral", 4), ("symbol", 5), ("hieroglyph", 6),
                                      ("broken", 7)], 8),
}


def machine(name):
    """The machine's DFA, minimized: a row of next states for each state (0
    none; the start is 1) and the kind of syllable each state ends (0 none,
    k + 1 kind k)."""
    text, categories, count, syllables, other = MACHINES[name]
    names = grammar(text, categories)
    anything = ("sym", frozenset(range(count)))
    rows, finals = compile_machine([names[n] for n, _ in syllables] + [anything], count)
    kinds = [kind for _, kind in syllables] + [other]
    return minimized(rows, [kinds[f - 1] + 1 if f else 0 for f in finals])
