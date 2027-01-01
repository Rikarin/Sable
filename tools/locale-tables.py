#!/usr/bin/env python3
"""Writes Sable.Globalization's tables from CLDR, as ICU carries it.

    python3 -I tools/locale-tables.py [--icu <prefix> [--license <file>]] [--all]
    python3 -I tools/locale-tables.py --cldr <directory>
    python3 -I tools/locale-tables.py --names <directory>
    python3 -I tools/locale-tables.py --aliases <directory>
    python3 -I tools/locale-tables.py --compact <directory>
    python3 -I tools/locale-tables.py --counted <directory>

The data is the Unicode CLDR's, read through the C API of an ICU that is
already on the machine: an unmodified ICU4C with its data, as Homebrew's and
Linux distributions' are. macOS's own libicucore is not used, as Apple changes
its data. <prefix> is where ICU is (default: the newest of Homebrew's
icu4c, on Apple silicon or an Intel Mac; /usr for a distribution's packages),
with its libraries in lib/, lib64/ or lib/<triple>/, whose version suffix is
worked out. <file> is ICU's LICENSE, where it is not in the prefix (Debian's
and Ubuntu's packages have none of its form). Nothing is fetched and
nothing is built, and the compiler never runs this: the tables it writes are
committed. docs/09-globalization.md says why the data is tables rather than
the system's, and what is in them.

--all takes the snapshot of every locale ICU has rather than LOCALES, and
every collation small enough (MAX_TAILORING). To add a locale, add its tag
to LOCALES (and to COLLATIONS when it has a tailoring), run this, and run
the Sable.Globalization tests. tests/lib/Sable.Globalization/data/ is written by
tools/locale-tests.mjs, from Node's own copy of ICU.

It writes lib/Sable.Globalization/LocaleTables.sb:

- localeRecord: a record of text per locale, a line 'key=value' per field,
  '|' between a value's items. The fields are listed in locale_record below.
- localeParents: 'tag=ancestor', where a locale's data comes from when it
  has no record and cutting its subtags off from the right does not find it
  (en-ZW's is en-001's).
- currencyDigits, currencySymbols, numberingSystems.

and lib/Sable.Globalization/CollationTables.sb: the CLDR root collation and the
tailorings. ICU's 32-bit fractional weights, root's and every tailoring's,
are gathered and replaced with their rank among them all, so a tailored
weight falls between the root's that it is between in CLDR. Numbers are in
base 32 with the digits '0' to 'O', as tools/unicode-tables.py writes them
and says why; records are RECORDS_PER_LINE to a line. Characters newer than
the Unicode version of Sable.Text's tables (UNICODE_AGE) are left out, and
sort as unassigned.

- A collation element is 8 digits: the primary (4), the secondary (2), and
  the tertiary (2), which is tertiary rank * 4 + case (0 lower, 1 mixed, 2
  upper).
- collationRuns: a record is the first code point (4), how many (3), and for
  characters of one element whose primaries follow one another, that of the
  first (8); for a character of other than one element, its first element in
  collationPool (4), how many (2) and "OO". Sorted by code point.
  collationIndex gives, by code point >> 8, the first run that ends at or
  after that block (3).
- collationContractions: up to three code points (4 each), the first element
  in the pool (4) and how many (2); sorted.
- collationCommon: for each code point below COMMON, in order, its first
  element (8), how many more it has (1, or 'O' where it is not to be taken
  alone: a mark, or one the tables do not have), where they are in the pool
  (4), and 1 if a contraction may begin in it and go on past it, plus 2 if
  one may go on into it (1). collationCommonDecomposed has the same code
  points' canonical decompositions, three code points (4 each) or zeros.
- collationTailoring: for a collation, a line per string: the string's
  length (1), its code points (4 each), its elements (8 each). Then
  collationReorder: the runs of primaries (first, after the last, 4 each) in
  their order, where a locale puts its own script first. collations: each
  by name, 'name=settings', which are 'shifted', 'backwards', 'upper'.

--cldr writes lib/Sable.Globalization/CalendarTables.sb alone, from the
CLDR's own JSON rather than ICU: <directory> is the cldr-json release of the
CLDR that ICU carries ("cldr-49.0.0-json-full.zip" from
github.com/unicode-org/cldr-json, unpacked), which is read as data and never
run. It holds, for LocaleTables.sb's locales (its localeTags):

- calendar<Tag> records, indexed as LocaleTables.sb's are by calendarRecord,
  of lines '<calendar>.<field>=items': the eras', months' and cyclic years'
  names, the leap months' patterns, date and time patterns and their joins
  (with U+001F and the numbering the CLDR gives a pattern), appendItems
  ('append'), and the skeletons ('skeletons=skeleton:pattern|...', an empty
  pattern where a calendar has a skeleton its fallback has not); 'fields',
  the names of the sixteen fields an append item says. A field is written
  only where Sable.Globalization's lookup (CalendarData.sb: the locale, its
  parents, the root; the calendar, the one it varies, the generic, the
  Gregorian; a Gregorian field of the locale record from that record) would
  not find it the same, and every field is checked after.
- calendarPreferences (a region's calendar where it is not the
  Gregorian), regionHours (the hours a region writes first, where they are
  not 'H', and a language in a region, 'fr-CA', where they are not the
  region's), regionWeeks (the day a region's weeks begin on, weekData.json's
  firstDay, where it is not Monday), regionWeekends and regionMinimumDays
  (the same file's, where they are not Saturday and Sunday, and 1),
  rightToLeftScripts (scriptMetadata.json's rtl), rightToLeftLanguages (those
  whose likely script is one of them, and '<language>-<region>' where that
  is so there alone, or everywhere but there), japaneseEraStarts and
  calendarCldrVersion.

LunarCalendarTables.sb is tools/calendar-tables.mjs's.

--names writes lib/Sable.Globalization/LocaleNameTables.sb alone, from the
same JSON (cldr-core, cldr-localenames-full and cldr-numbers-full): for
LocaleTables.sb's locales, the names of languages (those coverageLevels.json
has as modern or moderate, and the locales'), regions (all English names,
but the alternatives), scripts (the likely ones of those languages and
NAMED_SCRIPTS; 'Hans.alone' is a script's name alone, the CLDR's
'-alt-stand-alone') and currencies (those currencyData.json has some region
use now, as tender). nameLanguages, nameRegions, nameScripts and
nameCurrencies list the codes; a names<Tag> record, indexed as
LocaleTables.sb's are by nameRecord, has for a locale whose chain (as
CalendarData.sb's recordChain, without the root) is itself alone a line per
kind, 'l', 'r', 's', 'c', of the names in the order of its codes ('' where
it has none), and 'p', the locale name pattern and separator. A locale
under another has only what differs from what its parent's give, a line
'<kind>.<code>=name' each, and 'p' where it differs. regionCurrencies is
each region's currency now: the first in currencyData.json's list without
an end that is tender. Every name is checked after as Locale+Names.sb finds
it.

--compact writes lib/Sable.Globalization/CompactTables.sb alone, from the same
JSON (cldr-core and cldr-numbers-full): for LocaleTables.sb's locales and
the root, how compact notation writes a number, a compact<Tag> record,
indexed as LocaleTables.sb's are by compactRecord, with a line each for
short words ('short'), long ones ('wide') and money ('money', the short
ones, the only ones the CLDR has). A line has '<power of ten>:pattern', '|'
between them, from a thousand on; a power that is not there goes on from
the one before with a digit more ("0K", "00K"), and "0" is a number written
as it is. A pattern is that of the plural category 'other', and after a ';'
each that differs, 'few=pattern', '1=pattern' being that of just 1; one
without a 0 is written without the number ("mille"). A line
is written only where the locale's parents (recordChain) do not have it the
same, and every line is checked after. The CLDR's patterns for a currency
of letters ('-alt-alphaNextToNumber') are left out: the library puts the
space there itself.

--counted writes lib/Sable.Globalization/CurrencyFormTables.sb and
UnitTables.sb alone, from the same JSON (cldr-core, cldr-numbers-full and
cldr-units-full): what is written beside an amount of money or of a unit, in
each plural category. A value is the form of 'other', and after a ';' each
that differs, by the category's first letter: how many characters are kept of
the first form (a digit of base 32) and what comes after them, "US dollars;o9"
being "US dollar" of one. A currencyForms<Tag> record, indexed as
LocaleTables.sb's are by currencyFormRecord, has a line for each currency of
nameCurrencies and 'p', what joins the number, '~', and the name, '^'. A
units<Tag> record, by unitRecord, has lines '<width>.<unit>=forms', the width
's', 'n' or 'w' and the number a '~'; '<width>./<unit>', what a unit is written
after which it is per this one; and '<width>.per', which joins two units,
'~' and '^'. The units are ECMA-402's. A line is written only where the locale's
parents (recordChain), and then for 'n' the lines of 's', do not have it the
same, and every line is checked after.

What is left out: Han orders other than the root's (pinyin, stroke, JIS,
Hanja), whose tailorings are tens of thousands of characters; search
collations; time zone names; the calendars' quarters, weeks and relative and
interval formats.
"""

import argparse
import ctypes as C
import functools
import glob
import os
import platform
import re
import sys
import unicodedata

ROOT = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
RECORDS_PER_LINE = 48
UNICODE_AGE = 16
MAX_TAILORING = 2000
COMMON = 0x530

LOCALES = """
    en en-001 en-AU en-CA en-GB en-IE en-IN en-NZ en-ZA
    de de-AT de-CH fr fr-CA fr-CH es es-419 es-MX it it-CH pt pt-PT nl ca
    sv da nb fi is pl cs sk sl hr sr hu ro bg ru uk el tr lt lv et cy ga
    ar ar-EG fa he hi bn mr ta th vi id ko ja zh zh-Hant
""".split()

# Collation locales, and the keyword collations beside the standard ones.
COLLATIONS = """
    sv da nb de-u-co-phonebk es es-u-co-trad fr-CA pl cs sk sl hr sr hu ro bg ru uk
    el tr lt lv et fi is cy mt ar fa he hi bn mr ta th vi
""".split()


# ---- Writing -----------------------------------------------------------------

def literal(text):
    out = []
    for c in text:
        if c == "\\":
            out.append("\\\\")
        elif c == '"':
            out.append('\\"')
        elif c != " " and c != "\n" and (not c.isprintable() or 0x300 <= ord(c) < 0x370):
            out.append(f"\\u{{{ord(c):X}}}")
        else:
            out.append(c)
    return "".join(out)


def matched(cases, subject="tag", otherwise="none"):
    """A 'match' of tags, its arrows aligned as 'sable fmt' aligns them; of
    indices where the cases' keys are numbers."""
    keys = [str(key) if isinstance(key, int) else chr(34) + key + chr(34) for key, _ in cases]
    width = max(len(key) for key in keys)
    arms = [f'        case {key:<{width}} => {value}\n' for key, (_, value) in zip(keys, cases)]
    return (f"    return match {subject} {{\n" + "".join(arms)
            + f'        case {"_":<{width}} => {otherwise}\n    }}\n}}\n\n')


def block(name, lines, prefix="const "):
    body = "\n".join("    " + literal(l) if l else "" for l in lines)
    return f'{prefix}{name} = """\n{body}\n    """\n'


# ---- Calendars, from the CLDR's JSON ---------------------------------------

# The calendars, each after those it falls back to.
CALENDARS = """gregorian generic chinese dangi ethiopic ethiopic-amete-alem islamic islamic-civil
    islamic-rgsa islamic-tbla islamic-umalqura buddhist coptic hebrew indian japanese persian roc""".split()
CALENDAR_PARENT = {"dangi": "chinese", "ethiopic-amete-alem": "ethiopic", "islamic-civil": "islamic",
                   "islamic-rgsa": "islamic", "islamic-tbla": "islamic", "islamic-umalqura": "islamic"}
NAME_KEYS = """era era.wide era.narrow months months.short months.narrow months.alone months.alone.short
    months.alone.narrow leap years years.wide years.narrow""".split()
DAY_KEYS = "days.narrow days.shorter days.alone.shorter".split()
PATTERN_KEYS = "dates times joins append".split()
# A Gregorian field the record in LocaleTables.sb has: its value, for the
# library writes those by the record.
RECORD_OWN = {"era": "era", "months": "months", "months.short": "months.short", "months.alone": "months.alone",
              "months.alone.short": "months.alone.short", "months.alone.narrow": "months.narrow",
              "dates": "dates", "times": "times", "joins": "joins"}
# And where one it has not falls back to in the record: the narrow names
# stand alone there, and are mostly the same.
RECORD_FALLBACK = dict(RECORD_OWN, **{"months.narrow": "months.narrow", "days.narrow": "days.narrow"})
# Where a field a calendar has not falls back to in the same calendar,
# before it falls back to another calendar's.
ALTERNATIVE = {"months.alone": "months", "months.alone.short": "months.short", "months.alone.narrow": "months.narrow",
               "months.short": "months", "era.wide": "era", "era.narrow": "era", "years.wide": "years", "years.narrow": "years"}


def alternatives(key):
    """The key, then those it falls back to."""
    while key:
        yield key
        key = ALTERNATIVE.get(key)
STYLES = ("full", "long", "medium", "short")
WEEK = ("mon", "tue", "wed", "thu", "fri", "sat", "sun")
APPEND_KEYS = ["Era", "Year", "Quarter", "Month", "Week", "*", "Day-Of-Week", "*", "*", "Day", "*",
               "Hour", "Minute", "Second", "*", "Timezone"]
APPEND_DEFAULT = "{0} \u251C{2}: {1}\u2524"
FIELD_KEYS = ["era", "year", "quarter", "month", "week", "weekOfMonth", "weekday", "dayOfYear",
              "weekdayOfMonth", "day", "dayperiod", "hour", "minute", "second", "*", "zone"]
PATTERN_LETTERS = set("GyuUrMLEecdDabBhHKkmsSzZOxXvV")


def pattern_fields(pattern):
    """The letters of a pattern outside its quotes, each run as (letter, count)."""
    runs, quoted, i = [], False, 0
    while i < len(pattern):
        c = pattern[i]
        if c == "'":
            quoted = not quoted
        elif not quoted and c.isascii() and c.isalpha():
            n = 1
            while i + n < len(pattern) and pattern[i + n] == c:
                n += 1
            runs.append((c, n))
            i += n
            continue
        i += 1
    return runs


def usable(skeleton, pattern):
    """Whether the library writes every field of the skeleton's pattern: not
    quarters, weeks or the days' names CLDR 49 has begun ('ddd')."""
    if "-alt-" in skeleton or "-count-" in skeleton:
        return False
    fields = pattern_fields(skeleton) + pattern_fields(pattern.split("\x1f")[0])
    return all(c in PATTERN_LETTERS and not (c == "d" and n > 2) for c, n in fields)


def cldr_package(calendar):
    if calendar in ("gregorian", "generic"):
        return "cldr-dates-full"
    return "cldr-cal-%s-full" % calendar.split("-")[0]


def read_json(*parts):
    import json
    with open(os.path.join(*parts), encoding="utf-8") as f:
        return json.load(f)


def pattern_text(p):
    """A pattern, and after U+001F the numbering systems it says, "y=jpanyear"."""
    if isinstance(p, dict):
        return p["_value"] + ("\x1f" + p["_numbers"] if "_numbers" in p else "")
    return p


def calendar_values(base, locale, calendar):
    d = read_json(base, cldr_package(calendar), "main", locale, f"ca-{calendar}.json")["main"][locale]["dates"]["calendars"][calendar]
    v = {}
    if "eras" in d and calendar != "generic":
        for key, width in (("era", "eraAbbr"), ("era.wide", "eraNames"), ("era.narrow", "eraNarrow")):
            names = {int(k): n for k, n in d["eras"][width].items() if "-alt-" not in k}
            first = 232 if calendar == "japanese" else 0
            v[key] = [names.get(i, "") for i in range(first, max(names) + 1)]
    if "months" in d and calendar != "generic":
        for key, (context, width) in {"months": ("format", "wide"), "months.short": ("format", "abbreviated"),
                                      "months.narrow": ("format", "narrow"), "months.alone": ("stand-alone", "wide"),
                                      "months.alone.short": ("stand-alone", "abbreviated"),
                                      "months.alone.narrow": ("stand-alone", "narrow")}.items():
            names = d["months"][context][width]
            items = [names[str(i)] for i in range(1, sum(k.isdigit() for k in names) + 1)]
            if "7-yeartype-leap" in names:
                items.append(names["7-yeartype-leap"])
            v[key] = items
    if "monthPatterns" in d:
        p = d["monthPatterns"]
        v["leap"] = [p[c][w]["leap"] for c, w in (("format", "wide"), ("format", "abbreviated"), ("format", "narrow"),
                                                  ("stand-alone", "wide"), ("stand-alone", "abbreviated"),
                                                  ("stand-alone", "narrow"), ("numeric", "all"))]
    if "cyclicNameSets" in d:
        years = d["cyclicNameSets"]["years"]["format"]
        for key, width in (("years", "abbreviated"), ("years.wide", "wide"), ("years.narrow", "narrow")):
            v[key] = [years[width][str(i)] for i in range(1, 61)]
    days = d["days"]
    v["days"] = [days[c][w][day] for c in ("format", "stand-alone") for w in ("abbreviated", "narrow", "short", "wide") for day in WEEK]
    if calendar == "gregorian":
        v["days.narrow"] = [days["format"]["narrow"][day] for day in WEEK]
        v["days.shorter"] = [days["format"]["short"][day] for day in WEEK]
        v["days.alone.shorter"] = [days["stand-alone"]["short"][day] for day in WEEK]
    v["dates"] = [pattern_text(d["dateFormats"][s]) for s in STYLES]
    v["times"] = [pattern_text(d["timeFormats"][s]) for s in STYLES]
    formats = d["dateTimeFormats"]
    at_time = d.get("dateTimeFormats-atTime", {}).get("standard", formats)
    v["joins"] = [pattern_text(at_time[s]) for s in STYLES]
    items = formats.get("appendItems", {})
    # Empty where it is the default.
    v["append"] = ["" if k == "*" else items.get(k, APPEND_DEFAULT).replace(APPEND_DEFAULT, "") for k in APPEND_KEYS]
    v["skeletons"] = {k: pattern_text(p) for k, p in formats["availableFormats"].items() if usable(k, pattern_text(p))}
    return v


def field_names(base, locale):
    fields = read_json(base, "cldr-dates-full", "main", locale, "dateFields.json")["main"][locale]["dates"]["fields"]
    return [fields[k]["displayName"] if k in fields else f"F{i}" for i, k in enumerate(FIELD_KEYS)]


def sable_records(path, prefix):
    """The records of a generated file: their name and their fields."""
    text = open(path, encoding="utf-8").read()
    found = {}
    for name, body in re.findall(r'const (' + prefix + r'\w*) = """\n(.*?)"""', text, re.S):
        found[name] = dict(line.strip().split("=", 1) for line in body.split("\n") if "=" in line)
    return text, found


def unescape(text):
    return re.sub(r"\\u\{([0-9A-F]+)\}", lambda m: chr(int(m.group(1), 16)), text).replace('\\"', '"').replace("\\\\", "\\")


def write_calendars(base):
    """CalendarTables.sb, from the CLDR's JSON at base (its release's
    cldr-<version>-json-full.zip, unpacked)."""
    lib = os.path.join(ROOT, "lib/Sable.Globalization")
    tables, records = sable_records(os.path.join(lib, "LocaleTables.sb"), "record")
    tags = re.search(r'const localeTags = """\n([^"]*)"""', tables).group(1).split()
    _, invariant = sable_records(os.path.join(lib, "LocaleData.sb"), "invariantRecord")
    record = {t: {k: unescape(v) for k, v in records["record" + "".join(p.capitalize() for p in t.split("-"))].items()} for t in tags}
    record["und"] = invariant["invariantRecord"]
    parents_text = open(os.path.join(lib, "ParentLocaleTables.sb"), encoding="utf-8").read()
    parents = dict(re.findall(r"^    (\S+)=(\S+)$", re.search(r'const parentLocales = """\n(.*?)"""', parents_text, re.S).group(1), re.M))
    known = set(tags) | {"und"}

    def locale_chain(tag):
        chain, at = [], tag
        while at != "und":
            if at in known:
                chain.append(at)
            at = parents.get(at) or (at.rsplit("-", 1)[0] if "-" in at else "und")
        return chain + ["und"]

    def calendar_chain(calendar, key):
        chain = [calendar]
        while chain[-1] in CALENDAR_PARENT:
            chain.append(CALENDAR_PARENT[chain[-1]])
        if (key in PATTERN_KEYS or key == "@") and calendar not in ("gregorian", "generic"):
            chain.append("generic")
        return chain if chain[-1] == "gregorian" else chain + ["gregorian"]

    cldr = {(t, c): calendar_values(base, "und" if t == "und" else t, c) for t in known for c in CALENDARS}
    names = {t: field_names(base, t) for t in known}

    # What the library has its records say, against what the CLDR says.
    for t in known:
        g = cldr[(t, "gregorian")]
        for key, field in RECORD_OWN.items():
            if t != "und" and g[key] != record[t][field].split("|"):
                print(f"warning: {t} {key}: LocaleTables.sb has {record[t][field]!r}, the CLDR {'|'.join(g[key])!r}")
        for c in CALENDARS:
            if cldr[(t, c)]["days"] != g["days"]:
                print(f"warning: {t} {c} has days of its own, which the library does not write")

    def target(tag, calendar, key):
        """What the library is to give: the CLDR's, the record's where the
        record has it, and what a calendar falls back to where the CLDR has
        it say the same (an alias)."""
        if calendar == "gregorian" and key in RECORD_OWN:
            return record[tag][RECORD_OWN[key]].split("|")
        value = cldr[(tag, calendar)].get(key)
        chain = calendar_chain(calendar, key)
        if len(chain) > 1 and (value is None or value == cldr[(tag, chain[1])].get(key)):
            return target(tag, chain[1], key)
        return value

    emitted = {}

    def runtime(tag, calendar, key):
        """What the library gives: Sable.Globalization's calendarItems."""
        for c in calendar_chain(calendar, key):
            for k in alternatives(key):
                for t in locale_chain(tag):
                    if (t, f"{c}.{k}") in emitted:
                        return emitted[(t, f"{c}.{k}")]
            if c == "gregorian" and key in RECORD_FALLBACK:
                return record[tag][RECORD_FALLBACK[key]].split("|")
        return None

    def target_skeletons(tag, calendar):
        chain = calendar_chain(calendar, "@")
        value = cldr[(tag, calendar)]["skeletons"]
        if len(chain) > 1 and value == cldr[(tag, chain[1])]["skeletons"]:
            return target_skeletons(tag, chain[1])
        return value

    def runtime_skeletons(tag, calendar):
        found = {}
        for c in calendar_chain(calendar, "@"):
            for t in locale_chain(tag):
                for (u, key), value in emitted.items():
                    if u == t and key.startswith(c + ".@"):
                        found.setdefault(key[len(c) + 2:], value)
        return {k: v for k, v in found.items() if v}

    def runtime_names(tag):
        for t in locale_chain(tag):
            if (t, "fields") in emitted:
                return emitted[(t, "fields")]
        return None

    ordered = sorted(known, key=lambda t: len(locale_chain(t)))
    for t in ordered:
        if runtime_names(t) != names[t]:
            emitted[(t, "fields")] = names[t]
        for c in CALENDARS:
            keys = PATTERN_KEYS if c == "generic" else NAME_KEYS + PATTERN_KEYS + (DAY_KEYS if c == "gregorian" else [])
            for key in keys:
                want = target(t, c, key)
                if want is not None and runtime(t, c, key) != want:
                    emitted[(t, f"{c}.{key}")] = want
            want, have = target_skeletons(t, c), runtime_skeletons(t, c)
            for k in sorted(set(want) | set(have)):
                if want.get(k) != have.get(k):
                    emitted[(t, f"{c}.@{k}")] = want.get(k, "")

    # Every field of every calendar, as the library will find it.
    for t in known:
        assert runtime_names(t) == names[t], t
        for c in CALENDARS:
            for key in NAME_KEYS + PATTERN_KEYS + DAY_KEYS:
                want = target(t, c, key)
                assert want is None or runtime(t, c, key) == want, (t, c, key, runtime(t, c, key), want)
            assert runtime_skeletons(t, c) == target_skeletons(t, c), (t, c)

    supplemental = os.path.join(base, "cldr-core", "supplemental")
    data = read_json(supplemental, "calendarData.json")["supplemental"]["calendarData"]
    eras = sorted((int(k), e["_start"]) for k, e in data["japanese"]["eras"].items())
    assert [k for k, _ in eras] == list(range(232, 232 + len(eras))), eras
    import datetime
    starts = [datetime.date(*map(int, s.split("-"))).toordinal() - 719163 for _, s in eras]
    preferences = read_json(supplemental, "calendarPreferenceData.json")["supplemental"]["calendarPreferenceData"]
    world = preferences.pop("001")[0]
    assert world == "gregorian"
    preferred = [f"{r}={c[0]}" for r, c in sorted(preferences.items()) if c[0] != world]
    hours = read_json(supplemental, "timeData.json")["supplemental"]["timeData"]
    default_hour = hours["001"]["_allowed"].split()[0]
    first_hour = {r.replace("_", "-"): h["_allowed"].split()[0] for r, h in hours.items()}
    allowed = []
    for place, first in sorted(first_hour.items()):
        # A language in a region goes on from what the region itself writes.
        usual = first_hour.get(place.split("-")[1], default_hour) if "-" in place else default_hour
        if first != usual:
            allowed.append(f"{place}={first}")
    # 'GB-alt-variant' is another opinion of a region, which ICU leaves out too.
    weeks = read_json(supplemental, "weekData.json")["supplemental"]["weekData"]["firstDay"]
    assert weeks["001"] == "mon"
    first_days = [f"{r}={d}" for r, d in sorted(weeks.items()) if d != "mon" and "-" not in r]
    week = read_json(supplemental, "weekData.json")["supplemental"]["weekData"]
    world = (week["weekendStart"]["001"], week["weekendEnd"]["001"])
    assert world == ("sat", "sun") and week["minDays"]["001"] == "1"
    weekends = {r: (week["weekendStart"].get(r, world[0]), week["weekendEnd"].get(r, world[1]))
                for r in week["weekendStart"].keys() | week["weekendEnd"].keys()}
    weekends = [f"{r}={a}-{b}" for r, (a, b) in sorted(weekends.items()) if (a, b) != world]
    minimum_days = [f"{r}={n}" for r, n in sorted(week["minDays"].items()) if n != "1"]
    scripts = read_json(base, "cldr-core", "scriptMetadata.json")["scriptMetadata"]
    right_to_left = sorted(s for s, about in scripts.items() if about.get("rtl") == "YES")
    likely = {k: v.split("-")[1] for k, v in
              read_json(supplemental, "likelySubtags.json")["supplemental"]["likelySubtags"].items()}
    languages = []
    for tag, script in sorted(likely.items()):
        parts = tag.split("-")
        is_ours = script in right_to_left
        if len(parts) == 1 and is_ours and tag != "und":
            languages.append(tag)
        elif len(parts) == 2 and len(parts[1]) != 4 and is_ours != (likely.get(parts[0]) in right_to_left):
            languages.append(tag)
    version = read_json(base, "cldr-core", "package.json")["version"]

    notice = open(os.path.join(base, "LICENSE"), encoding="utf-8").read()
    out = [f"module Sable.Globalization\n\n// Generated by tools/locale-tables.py --cldr from CLDR {version}'s JSON; do\n"
           "// not edit. The script says how these tables are laid out, and how to\n"
           "// regenerate them. The data is under the Unicode License, whose notice goes\n// with it:\n//\n"
           + "".join(("// " + l).rstrip() + "\n" for l in notice.strip().split("\n")) + "\n"]
    out.append(f"/// The version of the Unicode CLDR the calendars' data is from.\nconst calendarCldrVersion = \"{version}\"\n\n")
    out.append("// A region's calendar, where it is not the Gregorian.\n" + block("calendarPreferences", preferred) + "\n")
    out.append(f"// The hours a region writes first ('C'), where they are not '{default_hour}', and those a\n// language writes first in a region, where they are not the region's.\n" + block("regionHours", allowed) + "\n")
    out.append("// The day a region's weeks begin on, where it is not Monday.\n" + block("regionWeeks", first_days) + "\n")
    words = lambda items: [" ".join(items[i:i + 16]) for i in range(0, len(items), 16)]
    out.append("// The first and last day of a region's weekend, where they are not Saturday and Sunday.\n"
               + block("regionWeekends", weekends) + "\n")
    out.append("// The fewest days of a year its first week has in a region, where they are more than one.\n"
               + block("regionMinimumDays", minimum_days) + "\n")
    out.append("// The scripts written from right to left.\n" + block("rightToLeftScripts", words(right_to_left)) + "\n")
    out.append("// The languages written in one of them, and, after a language with a region, those that\n"
               "// are written the other way there than elsewhere.\n" + block("rightToLeftLanguages", words(languages)) + "\n")
    out.append(f"// The days the Japanese eras from Meiji (232) begin on, since 1970-01-01.\n"
               f"const japaneseEraStarts: Int[{len(starts)}] = [{', '.join(map(str, starts))}]\n\n")
    var = lambda tag: "calendars" + "".join(p.capitalize() for p in tag.split("-"))
    out.append("/// The calendars' record of the locale record at a place: the root's at\n"
               "/// `localeRecordCount`.\nfn calendarRecord(at index: Int) -> String {\n")
    out.append(matched([(i, var(t)) for i, t in enumerate(tags)], "index", var("und")))
    size = 0
    for t in tags + ["und"]:
        lines, skeletons = [], {}
        for (u, key), value in emitted.items():
            if u != t:
                continue
            if ".@" in key:
                # A calendar's skeletons on a line: skeleton ':' pattern, '|'
                # between them; nothing after the ':' where it has none.
                calendar, skeleton = key.split(".@")
                assert "|" not in value and "\n" not in value, (t, key, value)
                skeletons.setdefault(calendar, []).append(f"{skeleton}:{value}")
            else:
                assert not any("|" in v or "\n" in v for v in value), (t, key, value)
                lines.append(f"{key}=" + "|".join(value))
        lines += [f"{c}.skeletons=" + "|".join(s) for c, s in skeletons.items()]
        size += len(lines)
        out.append(block(var(t), lines or [""]) + "\n")
    path = os.path.join(lib, "CalendarTables.sb")
    open(path, "w", encoding="utf-8", newline="\n").write("".join(out).rstrip() + "\n")
    print(path, os.path.getsize(path), "fields", size)


# ---- Replaced subtags, from the CLDR's JSON --------------------------------

def write_aliases(base):
    """The table of LocaleTag.sb between its BEGIN and END, from the CLDR's
    JSON at base (as write_calendars reads it): the subtags others have
    replaced, a language in lower case, a region in upper or digits, a script
    capitalized, a variant in lower case. A region that became several is the
    first, or, in a line of its own ("hy-SU=AM"), the one of them a language is
    likely of (UTS #35 part 1, the canonicalization of a region). The lines
    are in the order of their keys' bytes, which the library looks them up by.
    What is of a whole tag ("sgn-BR"), or no BCP 47 subtag ("USA"), is not
    among them."""
    supplemental = os.path.join(base, "cldr-core", "supplemental")
    alias = read_json(supplemental, "aliases.json")["supplemental"]["metadata"]["alias"]
    likely = read_json(supplemental, "likelySubtags.json")["supplemental"]["likelySubtags"]
    version = read_json(base, "cldr-core", "package.json")["version"]
    now = lambda kind: {k.replace("_", "-"): v["_replacement"].replace("_", "-") for k, v in alias[kind].items()}
    lines = {k: v for k, v in now("languageAlias").items() if re.fullmatch("[a-z]{2,3}", k)}
    assert all(re.fullmatch("[a-z]{2,3}(-[A-Z][a-z]{3}|-[A-Z]{2})?", v) for v in lines.values())
    lines.update({k: v for k, v in now("scriptAlias").items()})
    lines.update({k.lower(): v.lower() for k, v in now("variantAlias").items()})
    regions = {k: v.split() for k, v in now("territoryAlias").items() if re.fullmatch("[A-Z]{2}|[0-9]{3}", k)}
    for region, those in regions.items():
        lines[region] = those[0]
        for tag, full in likely.items():
            if re.fullmatch("[a-z]{2,3}", tag) and tag not in lines and full.split("-")[2] in those[1:]:
                lines[f"{tag}-{region}"] = full.split("-")[2]
    path = os.path.join(ROOT, "lib/Sable.Globalization/LocaleTag.sb")
    text = open(path, encoding="utf-8").read()
    start, end = (text.index(f"// {word} replaced subtags\n") for word in ("BEGIN", "END"))
    made = (f"// BEGIN replaced subtags\n// Generated by tools/locale-tables.py --aliases from CLDR {version}'s data, which is\n"
            "// under the Unicode License (licenses/unicode.txt); do not edit.\n\n"
            "/// Languages, scripts, regions and variants by codes since replaced, and, of a\n"
            "/// region that became several, what it is in a language not of the first. In the\n"
            "/// order of the keys' bytes.\n"
            + block("replacedSubtags", [f"{k}={v}" for k, v in sorted(lines.items())]))
    open(path, "w", encoding="utf-8", newline="\n").write(text[:start] + made + "\n" + text[end:])
    print(path, "replaced subtags", len(lines))


# ---- Names, from the CLDR's JSON -------------------------------------------

# Scripts named beyond the likely ones of the languages named.
NAMED_SCRIPTS = "Arab Brai Cyrl Deva Grek Hang Hani Hans Hant Hebr Hira Jpan Kana Kore Latn Thai Zxxx Zyyy Zzzz".split()
# A script's name alone, where it is not the one it has in a locale's name:
# "Simplified Han" against "Chinese (Simplified)".
ALONE = ("Hans", "Hant")


def write_names(base):
    """LocaleNameTables.sb, from the CLDR's JSON at base (as write_calendars
    reads it): the names of languages, regions, scripts and currencies in
    LocaleTables.sb's locales, and each region's currency."""
    lib = os.path.join(ROOT, "lib/Sable.Globalization")
    tables = open(os.path.join(lib, "LocaleTables.sb"), encoding="utf-8").read()
    tags = re.search(r'const localeTags = """\n([^"]*)"""', tables).group(1).split()
    parents_text = open(os.path.join(lib, "ParentLocaleTables.sb"), encoding="utf-8").read()
    parents = dict(re.findall(r"^    (\S+)=(\S+)$", re.search(r'const parentLocales = """\n(.*?)"""', parents_text, re.S).group(1), re.M))
    known = set(tags)

    def chain_of(tag):
        # As recordChain in CalendarData.sb, without the root, which has
        # no names.
        chain, at = [], tag
        while at != "und":
            if at in known:
                chain.append(at)
            at = parents.get(at) or (at.rsplit("-", 1)[0] if "-" in at else "und")
        return chain

    core = os.path.join(base, "cldr-core")
    coverage = read_json(core, "coverageLevels.json")["coverageLevels"]
    likely = read_json(core, "supplemental", "likelySubtags.json")["supplemental"]["likelySubtags"]
    names_of = lambda t, kind: read_json(base, "cldr-localenames-full", "main", t, f"{kind}.json")["main"][t]["localeDisplayNames"][kind]
    # The languages the CLDR has modern or moderate data for, and those of
    # the locales; the regions English names; the scripts those languages
    # are written in; the currencies some region has now.
    languages = sorted({k.split("-")[0] for k, v in coverage.items() if v in ("modern", "moderate")}
                       | {t.split("-")[0] for t in tags} | {"nb", "nn", "no", "und"})
    regions = sorted(k for k in names_of("en", "territories") if "-alt-" not in k)
    scripts = sorted({likely[l].split("-")[1] for l in languages if l in likely} | set(NAMED_SCRIPTS))
    scripts += [s + ".alone" for s in ALONE]
    by_region = read_json(core, "supplemental", "currencyData.json")["supplemental"]["currencyData"]["region"]
    region_currency = {}
    for region, listed_currencies in sorted(by_region.items()):
        for entry in listed_currencies:
            (code, about), = entry.items()
            if "_to" not in about and about.get("_tender") != "false":
                region_currency[region] = code
                break
    currencies = sorted(set(region_currency.values()))
    kinds = {"l": ("languages", languages), "r": ("territories", regions), "s": ("scripts", scripts), "c": (None, currencies)}

    def cldr(tag):
        values = {}
        for letter, (kind, codes) in kinds.items():
            if kind is None:
                found = read_json(base, "cldr-numbers-full", "main", tag, "currencies.json")["main"][tag]["numbers"]["currencies"]
                found = {c: v["displayName"] for c, v in found.items() if "displayName" in v and v["displayName"] != c}
            else:
                found = names_of(tag, kind)
            for code in codes:
                key = code.replace(".alone", "-alt-stand-alone")
                values[(letter, code)] = found.get(key, "")
        pattern = read_json(base, "cldr-localenames-full", "main", tag, "localeDisplayNames.json")["main"][tag]["localeDisplayNames"]["localeDisplayPattern"]
        values[("p", "")] = "|".join([pattern["localePattern"], pattern["localeSeparator"]])
        return values

    wanted = {t: cldr(t) for t in tags}
    emitted = {}

    def runtime(tag, key):
        """What the library finds: localeName in Locale+Names.sb."""
        letter, code = key
        for t in chain_of(tag):
            lines = emitted[t]
            if f"{letter}.{code}" in lines:
                return lines[f"{letter}.{code}"]
            if letter in lines:
                return lines[letter][kinds[letter][1].index(code)] if letter != "p" else lines[letter]
        return None

    for t in sorted(tags, key=lambda t: len(chain_of(t))):
        lines = {}
        if len(chain_of(t)) == 1:
            for letter, (_, codes) in kinds.items():
                lines[letter] = [wanted[t][(letter, c)] for c in codes]
            lines["p"] = wanted[t][("p", "")]
        else:
            emitted[t] = lines
            for key, value in wanted[t].items():
                if runtime(t, key) != value:
                    lines[f"{key[0]}.{key[1]}" if key[0] != "p" else "p"] = value
        emitted[t] = lines
    for t in tags:
        for key, value in wanted[t].items():
            assert runtime(t, key) == value, (t, key, runtime(t, key), value)

    version = read_json(core, "package.json")["version"]
    notice = open(os.path.join(base, "LICENSE"), encoding="utf-8").read()
    out = [f"module Sable.Globalization\n\n// Generated by tools/locale-tables.py --names from CLDR {version}'s JSON; do\n"
           "// not edit. The script says how these tables are laid out, and how to\n"
           "// regenerate them. The data is under the Unicode License, whose notice goes\n// with it:\n//\n"
           + "".join(("// " + l).rstrip() + "\n" for l in notice.strip().split("\n")) + "\n"]
    for letter, name, what in (("l", "nameLanguages", "languages"), ("r", "nameRegions", "regions"),
                               ("s", "nameScripts", "scripts"), ("c", "nameCurrencies", "currencies")):
        codes = kinds[letter][1]
        out.append(f"// The {what} named, in the order of a record's line '{letter}'.\n")
        out.append(block(name, [" ".join(codes[i:i + 16]) for i in range(0, len(codes), 16)]) + "\n")
    out.append("// Each region's currency now.\n")
    out.append(block("regionCurrencies", [f"{r}={c}" for r, c in region_currency.items()]) + "\n")
    var = lambda tag: "names" + "".join(p.capitalize() for p in tag.split("-"))
    out.append("/// The names' record of the locale record at a place; none for the root.\n"
               "fn nameRecord(at index: Int) -> String? {\n")
    out.append(matched([(i, var(t)) for i, t in enumerate(tags)], "index", "none"))
    for t in tags:
        rendered = []
        for key, value in emitted[t].items():
            items = value if isinstance(value, list) else [value]
            assert not any("|" in v or "\n" in v for v in items) or key == "p", (t, key, value)
            rendered.append(f"{key}=" + "|".join(items))
        out.append(block(var(t), rendered or [""]) + "\n")
    path = os.path.join(lib, "LocaleNameTables.sb")
    open(path, "w", encoding="utf-8", newline="\n").write("".join(out).rstrip() + "\n")
    print(path, os.path.getsize(path), len(languages), len(regions), len(scripts), len(currencies))


# ---- Compact notation, from the CLDR's JSON ----------------------------------

def compact_line(formats):
    """A line of a compact record, of the CLDR's '1000-count-one' patterns."""
    powers = {}
    for key, pattern in formats.items():
        if "-alt-" in key:
            continue
        number, category = key.split("-count-")
        assert not set(pattern) & set("|;:=\n"), pattern
        powers.setdefault(len(number) - 1, {})[category] = pattern
    assert sorted(powers) == list(range(3, max(powers) + 1)), powers
    steps, before = [], None
    for power, forms in sorted(powers.items()):
        forms = {c: p for c, p in forms.items() if c == "other" or p != forms["other"]}
        # The zeros are as many for each: one number is written, or, for a
        # word that says it is one of them ("mille"), none.
        assert {p.count("0") for p in forms.values()} - {0} == {forms["other"].count("0")}, forms
        assert forms["other"] != "0" or len(forms) == 1, forms
        plain = forms["other"] == "0"
        if before is None or forms != (before if plain else {c: re.sub("0+", lambda m: m.group() + "0", p) for c, p in before.items()}):
            steps.append(f"{power}:" + ";".join([forms["other"]] + [f"{c}={p}" for c, p in forms.items() if c != "other"]))
        before = forms
    return "|".join(steps)


def json_locales():
    """LocaleTables.sb's locales, and what gives each one's chain: itself, its
    parents and the root, as recordChain in CalendarData.sb."""
    lib = os.path.join(ROOT, "lib/Sable.Globalization")
    tables = open(os.path.join(lib, "LocaleTables.sb"), encoding="utf-8").read()
    tags = re.search(r'const localeTags = """\n([^"]*)"""', tables).group(1).split()
    parents_text = open(os.path.join(lib, "ParentLocaleTables.sb"), encoding="utf-8").read()
    parents = dict(re.findall(r"^    (\S+)=(\S+)$", re.search(r'const parentLocales = """\n(.*?)"""', parents_text, re.S).group(1), re.M))

    def chain_of(tag):
        chain, at = [], tag
        while at != "und":
            if at in tags:
                chain.append(at)
            at = parents.get(at) or (at.rsplit("-", 1)[0] if "-" in at else "und")
        return chain + ["und"]

    return tags, chain_of


def write_records(base, flag, name, doc, function, prefix, tags, emitted):
    """A file of a record of lines for each locale and the root, those that
    have none left out."""
    version = read_json(base, "cldr-core", "package.json")["version"]
    notice = open(os.path.join(base, "LICENSE"), encoding="utf-8").read()
    out = [f"module Sable.Globalization\n\n// Generated by tools/locale-tables.py {flag} from CLDR {version}'s JSON; do\n"
           "// not edit. The script says how these tables are laid out, and how to\n"
           "// regenerate them. The data is under the Unicode License, whose notice goes\n// with it:\n//\n"
           + "".join(("// " + l).rstrip() + "\n" for l in notice.strip().split("\n")) + "\n"]
    var = lambda tag: prefix + "".join(p.capitalize() for p in tag.split("-"))
    out.append(f"{doc}\nfn {function}(at index: Int) -> String {{\n")
    out.append(matched([(i, var(t)) for i, t in enumerate(tags) if emitted[t]], "index", f'index < {len(tags)} ? "" : {var("und")}'))
    for tag in tags + ["und"]:
        if emitted[tag]:
            out.append(block(var(tag), [f"{k}={line}" for k, line in emitted[tag].items()]) + "\n")
    path = os.path.join(ROOT, "lib/Sable.Globalization", name)
    open(path, "w", encoding="utf-8", newline="\n").write("".join(out).rstrip() + "\n")
    print(path, os.path.getsize(path))


def write_compact(base):
    """CompactTables.sb, from the CLDR's JSON at base (as write_calendars
    reads it)."""
    tags, chain_of = json_locales()

    wanted = {}
    for tag in tags + ["und"]:
        numbers = read_json(base, "cldr-numbers-full", "main", tag, "numbers.json")["main"][tag]["numbers"]
        decimal = numbers["decimalFormats-numberSystem-latn"]
        for key, found in numbers.items():
            if key.startswith("decimalFormats-"):
                # The library has one for all numbering systems.
                assert all(found[w]["decimalFormat"] == decimal[w]["decimalFormat"] for w in ("short", "long")), (tag, key)
        wanted[tag] = {"short": compact_line(decimal["short"]["decimalFormat"]),
                       "wide": compact_line(decimal["long"]["decimalFormat"]),
                       "money": compact_line(numbers["currencyFormats-numberSystem-latn"]["short"]["standard"])}

    emitted = {}
    runtime = lambda tag, key: next((emitted[t][key] for t in chain_of(tag) if key in emitted.get(t, {})), None)
    for tag in sorted(wanted, key=lambda t: len(chain_of(t))):
        emitted[tag] = {}
        emitted[tag] = {k: line for k, line in wanted[tag].items() if runtime(tag, k) != line}
    for tag, lines in wanted.items():
        assert all(runtime(tag, k) == line for k, line in lines.items()), tag

    write_records(base, "--compact", "CompactTables.sb",
                  "/// The compact notation's record of the locale record at a place: the\n/// root's at 'localeRecordCount'.",
                  "compactRecord", "compact", tags, emitted)


# ---- Currencies' plurals and units, from the CLDR's JSON ----------------------

# ECMA-402's units (its table of sanctioned single units).
UNITS = """acre bit byte celsius centimeter day degree fahrenheit fluid-ounce foot gallon gigabit gigabyte gram
    hectare hour inch kilobit kilobyte kilogram kilometer liter megabit megabyte meter microsecond mile
    mile-scandinavian milliliter millimeter millisecond minute month nanosecond ounce percent petabyte pound
    second stone terabit terabyte week yard year""".split()


def forms_line(forms):
    """The forms of a CLDR entry by their categories, each after the first
    written by what it shares with it."""
    other = forms["other"]
    assert not set("".join(forms.values())) & set(";\n"), forms
    items = [other]
    for category in ("zero", "one", "two", "few", "many"):
        form = forms.get(category, other)
        if form != other:
            kept = min(len(os.path.commonprefix([other, form])), 31)
            items.append(category[0] + "0123456789ABCDEFGHIJKLMNOPQRSTUV"[kept] + form[kept:])
    return ";".join(items)


def counted_forms(entry, prefix):
    return {k[len(prefix):]: v for k, v in entry.items() if k.startswith(prefix) and "-case-" not in k}


def write_counted(base):
    """CurrencyFormTables.sb and UnitTables.sb, from the CLDR's JSON at base
    (as write_calendars reads it)."""
    tags, chain_of = json_locales()
    names = open(os.path.join(ROOT, "lib/Sable.Globalization/LocaleNameTables.sb"), encoding="utf-8").read()
    codes = re.search(r'const nameCurrencies = """\n([^"]*)"""', names).group(1).split()
    placed = lambda forms: {c: f.replace("{0}", "~").replace("{1}", "^") for c, f in forms.items()}

    money, units = {}, {}
    for tag in tags + ["und"]:
        numbers = read_json(base, "cldr-numbers-full", "main", tag, "numbers.json")["main"][tag]["numbers"]
        money[tag] = {"p": forms_line(placed(counted_forms(numbers["currencyFormats-numberSystem-latn"], "unitPattern-count-")))}
        currencies = read_json(base, "cldr-numbers-full", "main", tag, "currencies.json")["main"][tag]["numbers"]["currencies"]
        for code in codes:
            entry = currencies.get(code, {})
            forms = counted_forms(entry, "displayName-count-")
            forms.setdefault("other", entry.get("displayName", code))
            money[tag][code] = forms_line(forms)

        found = read_json(base, "cldr-units-full", "main", tag, "units.json")["main"][tag]["units"]
        units[tag] = {}
        for width, letter in (("short", "s"), ("narrow", "n"), ("long", "w")):
            entries = {k.split("-", 1)[1]: v for k, v in found[width].items() if "-" in k}
            for unit in UNITS + [f"{a}-per-{b}" for a in UNITS for b in UNITS]:
                entry = entries.get(unit)
                if entry is None:
                    assert "-per-" in unit, unit
                    continue
                forms = counted_forms(entry, "unitPattern-count-")
                assert not any(set(f) & set("~^") or f.count("{0}") > 1 for f in forms.values()), (tag, unit, forms)
                units[tag][f"{letter}.{unit}"] = forms_line(placed(forms))
                if "perUnitPattern" in entry and "-per-" not in unit:
                    units[tag][f"{letter}./{unit}"] = forms_line(placed({"other": entry["perUnitPattern"]}))
            units[tag][f"{letter}.per"] = forms_line(placed({"other": found[width]["per"]["compoundUnitPattern"]}))

    def emit(wanted, runtime_of):
        emitted = {}
        for tag in sorted(wanted, key=lambda t: len(chain_of(t))):
            emitted[tag] = {}
            for key, line in wanted[tag].items():
                if runtime_of(emitted, tag, key) != line:
                    emitted[tag][key] = line
        for tag, lines in wanted.items():
            assert all(runtime_of(emitted, tag, key) == line for key, line in lines.items()), tag
        return emitted

    found_in = lambda emitted, tag, key: next((emitted[t][key] for t in chain_of(tag) if key in emitted.get(t, {})), None)

    def money_runtime(emitted, tag, key):
        # A currency without a name is its code.
        return found_in(emitted, tag, key) or key

    def unit_runtime(emitted, tag, key):
        found = found_in(emitted, tag, key)
        return found if found is not None or key[0] != "n" else found_in(emitted, tag, "s" + key[1:])

    # A unit that is per one with no pattern in a locale must not find a
    # parent's.
    for tag in tags:
        for key in units["und"]:
            assert key in units[tag] or key[2] != "/" and "-per-" not in key, (tag, key)
    write_records(base, "--counted", "CurrencyFormTables.sb",
                  "/// The record of currencies' names beside an amount of the locale record at\n/// a place: the root's at 'localeRecordCount'.",
                  "currencyFormRecord", "currencyForms", tags, emit(money, money_runtime))
    write_records(base, "--counted", "UnitTables.sb",
                  "/// The record of units of measure of the locale record at a place: the\n/// root's at 'localeRecordCount'.",
                  "unitRecord", "units", tags, emit(units, unit_runtime))



# ---- ICU ---------------------------------------------------------------------

# Where a machine's ICU is, if --icu does not say: Homebrew's, on Apple
# silicon and on an Intel Mac.
HOMEBREW = ("/opt/homebrew/opt", "/usr/local/opt")


def icu_prefix(roots=HOMEBREW):
    """The newest of Homebrew's."""
    found = sorted((p for root in roots for p in glob.glob(f"{root}/icu4c@*") if p.rsplit("@", 1)[1].isdigit()),
                   key=lambda p: int(p.rsplit("@", 1)[1]))
    if not found:
        sys.exit(f"no ICU found: {' and '.join(f'{root}/icu4c@<version>' for root in roots)} were looked for; pass --icu <prefix>")
    return found[-1]


def icu_libraries(prefix, machine=platform.machine()):
    """The paths of ICU's three libraries below the prefix, and its version:
    in lib/ (Homebrew's, and one built by hand), lib64/ (Fedora's) or
    lib/<triple>/ (Debian's and Ubuntu's, this machine's first)."""
    directories = [f"{prefix}/lib", f"{prefix}/lib64"]
    directories += sorted((p for p in glob.glob(f"{prefix}/lib/*") if re.search(r"-linux-gnu\w*$", p)), key=lambda p: (not os.path.basename(p).startswith(machine), p))
    for directory in directories:
        named = [sorted(p for e in ("*.dylib", "*.so", "*.so.*") for p in glob.glob(f"{directory}/{name}{e}"))
                 for name in ("libicudata", "libicuuc", "libicui18n")]
        version = next((m.group(1) for p in named[1] if (m := re.search(r"libicuuc\.(?:so\.)?(\d+)", p))), None)
        if version and all(named):
            # One directory may hold two versions of them.
            return [next(p for p in paths if f".{version}" in os.path.basename(p)) for paths in named], version
    sys.exit(f"no ICU in {prefix}: libicudata, libicuuc and libicui18n, their version in their names, were looked for in {', '.join(directories)}")


def icu_license(prefix):
    """ICU's LICENSE, whose notice goes into what is made from its data."""
    places = [f"{prefix}/LICENSE", f"{prefix}/share/licenses/libicu*/LICENSE", f"{prefix}/share/icu/*/LICENSE"]
    found = [p for place in places for p in sorted(glob.glob(place))]
    if not found:
        sys.exit(f"ICU's license is not in {prefix}: {', '.join(places)} were looked for; pass --license <file>")
    return found[0]


def open_icu(prefix, license):
    """Loads ICU, which the functions `icu` names are in. Only what is made
    from ICU needs it."""
    global UC, I18N, VERSION, LICENSE, CURRENCIES, SYMBOLS_ROOT, NARROW_ROOT, NFD
    (data, uc, i18n), VERSION = icu_libraries(prefix)
    LICENSE = license or icu_license(prefix)
    C.CDLL(data)
    UC, I18N = C.CDLL(uc), C.CDLL(i18n)
    CURRENCIES = currencies(1 | 8)  # UCURR_COMMON | UCURR_NON_DEPRECATED
    SYMBOLS_ROOT = {c: currency_name(c, "root", 0) for c in CURRENCIES}
    NARROW_ROOT = {c: currency_name(c, "root", 2) for c in CURRENCIES}
    NFD = unorm2_getNFD(ERR)


VP, INT, STR = C.c_void_p, C.c_int32, C.c_char_p
error = C.c_int(0)
ERR = C.byref(error)


def icu(name, result, *args):
    """ICU's function of the name, found when it is first called."""
    @functools.cache
    def found():
        f = getattr(UC, f"{name}_{VERSION}", None) or getattr(I18N, f"{name}_{VERSION}")
        f.restype = result
        f.argtypes = args
        return f

    return lambda *given: found()(*given)


def check(what):
    code, error.value = error.value, 0
    if code > 0:
        raise RuntimeError(f"{what}: ICU error {code}")


def u16(text):
    b = text.encode("utf-16-le", "surrogatepass")
    return b, len(b) // 2


def from_u16(buffer, n):
    return bytes(buffer)[:n * 2].decode("utf-16-le", "surrogatepass")


def text_of(call, what="text"):
    """The text a 'fill this UChar buffer' function gives."""
    buffer = (C.c_uint16 * 4096)()
    n = call(buffer, 4096, ERR)
    check(what)
    return from_u16(buffer, n)


def icu_locale(tag):
    return tag.replace("-u-co-phonebk", "@collation=phonebook").replace("-u-co-trad", "@collation=traditional").replace("-", "_")


# ---- Resource bundles -------------------------------------------------------

ures_open = icu("ures_open", VP, STR, STR, VP)
ures_openDirect = icu("ures_openDirect", VP, STR, STR, VP)
ures_getByKey = icu("ures_getByKey", VP, VP, STR, VP, VP)
ures_getByIndex = icu("ures_getByIndex", VP, VP, INT, VP, VP)
ures_getSize = icu("ures_getSize", INT, VP)
ures_getKey = icu("ures_getKey", STR, VP)
ures_getString = icu("ures_getString", VP, VP, VP, VP)
ures_getType = icu("ures_getType", INT, VP)
ures_getInt = icu("ures_getInt", INT, VP, VP)
ures_getLocale = icu("ures_getLocaleByType", STR, VP, INT, VP)


def resource_string(bundle):
    n = INT(0)
    p = ures_getString(bundle, C.byref(n), ERR)
    check("string")
    return C.string_at(p, n.value * 2).decode("utf-16-le")


def direct(locale, *path, tree=None):
    """The resource at the path in the locale's own bundle, or None."""
    bundle = ures_openDirect(tree, locale.encode(), ERR)
    if error.value > 0:
        error.value = 0
        return None
    for key in path:
        bundle = ures_getByKey(bundle, key.encode(), None, ERR)
        if error.value > 0:
            error.value = 0
            return None
    return bundle


def parent_of(locale):
    if locale == "root":
        return None
    explicit = direct(locale, "%%Parent")
    if explicit:
        return resource_string(explicit)
    return locale.rsplit("_", 1)[0] if "_" in locale else "root"


def inherited(locale, *path, tree=None):
    while locale:
        found = direct(locale, *path, tree=tree)
        if found:
            return found
        locale = parent_of(locale)
    return None


def canonical(tag):
    """The name of the bundle ICU uses for the locale: an alias resolved."""
    bundle = ures_open(None, icu_locale(tag).encode(), ERR)
    check("open " + tag)
    name = ures_getLocale(bundle, 1, ERR).decode()
    check("locale")
    return name


# ---- A locale's record ------------------------------------------------------

unum_open = icu("unum_open", VP, INT, VP, INT, STR, VP, VP)
unum_toPattern = icu("unum_toPattern", INT, VP, C.c_byte, VP, INT, VP)
unum_getSymbol = icu("unum_getSymbol", INT, VP, INT, VP, INT, VP)
udat_open = icu("udat_open", VP, INT, INT, STR, VP, INT, VP, INT, VP)
udat_toPattern = icu("udat_toPattern", INT, VP, C.c_byte, VP, INT, VP)
udat_format = icu("udat_format", INT, VP, C.c_double, VP, INT, VP, VP)
udat_getSymbols = icu("udat_getSymbols", INT, VP, INT, INT, VP, INT, VP)
udat_countSymbols = icu("udat_countSymbols", INT, VP, INT)
unumsys_open = icu("unumsys_open", VP, STR, VP)
unumsys_openByName = icu("unumsys_openByName", VP, STR, VP)
unumsys_getName = icu("unumsys_getName", STR, VP)
unumsys_getDescription = icu("unumsys_getDescription", INT, VP, VP, INT, VP)
ulistfmt_openForType = icu("ulistfmt_openForType", VP, STR, INT, INT, VP)
ulistfmt_format = icu("ulistfmt_format", INT, VP, VP, VP, INT, VP, INT, VP)
ucurr_getName = icu("ucurr_getName", VP, VP, STR, INT, VP, VP, VP)
ucurr_getDigits = icu("ucurr_getDefaultFractionDigits", INT, VP, VP)
ucurr_openISO = icu("ucurr_openISOCurrencies", VP, C.c_uint32, VP)
uenum_next = icu("uenum_next", STR, VP, VP, VP)
uloc_addLikely = icu("uloc_addLikelySubtags", INT, STR, VP, INT, VP)
uloc_getAvailable = icu("uloc_getAvailable", STR, INT)
uloc_count = icu("uloc_countAvailable", INT)


def likely(locale):
    buffer = C.create_string_buffer(100)
    uloc_addLikely(locale.encode(), buffer, 100, ERR)
    check("likely")
    return buffer.value.decode()


def numbering_of(locale, kind=None):
    name = locale + (f"@numbers={kind}" if kind else "")
    ns = unumsys_open(name.encode(), ERR)
    if error.value > 0:
        error.value = 0
        return "latn"
    return unumsys_getName(ns).decode()


def number_fields(locale, ns):
    name = f"{locale}@numbers={ns}".encode()

    def pattern(style):
        f = unum_open(style, None, 0, name, None, ERR)
        check("unum_open")
        return f, text_of(lambda b, n, e: unum_toPattern(f, 0, b, n, e))

    decimal, decimal_pattern = pattern(1)
    # unum_getSymbol: 0 decimal, 1 group, 3 percent, 6 minus, 7 plus, 10 the
    # currency's decimal, 11 exponent, 12 permille, 14 infinity, 15 NaN, 17
    # the currency's group.
    symbols = [text_of(lambda b, n, e, s=s: unum_getSymbol(decimal, s, b, n, e))
               for s in (0, 1, 6, 7, 3, 12, 11, 15, 14, 10, 17)]
    # The currency format's own symbols, where a locale's money differs.
    patterns = [decimal_pattern] + [pattern(s)[1] for s in (3, 4, 2, 12)]
    # Hindi's and Marathi's are in brackets, which nothing writes.
    patterns[2] = patterns[2].strip("[]")
    return symbols, patterns


def date_symbols(locale):
    f = udat_open(2, 2, (locale + "@calendar=gregorian;numbers=latn").encode(), None, 0, None, 0, ERR)
    check("udat_open")

    def get(kind, first):
        n = udat_countSymbols(f, kind)
        return [text_of(lambda b, m, e, i=i: udat_getSymbols(f, kind, i, b, m, e)) for i in range(first, n)]

    # UDateFormatSymbolType: 0 eras, 1 months, 2 short months, 3 weekdays, 4
    # short weekdays, 5 am/pm, 10 standalone months, 11 short, 12 narrow, 13
    # standalone weekdays, 14 short, 15 narrow.
    days = lambda kind: (lambda d: d[1:] + d[:1])(get(kind, 1))
    return {
        "era": get(0, 0), "months": get(1, 0)[:12], "months.short": get(2, 0)[:12],
        "months.alone": get(10, 0)[:12], "months.alone.short": get(11, 0)[:12], "months.narrow": get(12, 0)[:12],
        "days": days(3), "days.short": days(4), "days.alone": days(13), "days.alone.short": days(14), "days.narrow": days(15),
        "ampm": get(5, 0),
    }


def date_patterns(locale):
    name = (locale + "@calendar=gregorian").encode()

    def pattern(time, date):
        f = udat_open(time, date, name, None, 0, None, 0, ERR)
        check("udat_open")
        return text_of(lambda b, n, e: udat_toPattern(f, 0, b, n, e))

    dates = [pattern(-1, s) for s in range(4)]
    times = [pattern(s, -1) for s in range(4)]
    glue = []
    for s in range(4):
        both = pattern(3, s)
        assert dates[s] in both, (locale, both)
        both = both.replace(dates[s], "{1}", 1)
        assert times[3] in both, (locale, both)
        glue.append(both.replace(times[3], "{0}", 1))
    return dates, times, glue


def day_parts(locale):
    """What each hour's part of the day is called ('B')."""
    pattern, n = u16("B")
    f = udat_open(-2, -2, (locale + "@calendar=gregorian").encode(), u16("UTC")[0], 3, pattern, n, ERR)
    check("udat_open")
    return [text_of(lambda b, n, e, h=h: udat_format(f, h * 3600000.0, b, n, None, e)) for h in range(24)]


def list_patterns(locale):
    fields = {}
    for kind, kind_name in enumerate(("and", "or", "unit")):
        for width, width_name in enumerate(("wide", "short", "narrow")):
            f = ulistfmt_openForType(locale.encode(), kind, width, ERR)
            check("ulistfmt")

            def joined(items):
                buffers = [C.create_string_buffer(u16(i)[0] + b"\0\0") for i in items]
                strings = (VP * len(items))(*[C.cast(b, VP) for b in buffers])
                lengths = (INT * len(items))(*[len(i) for i in items])
                return text_of(lambda b, n, e: ulistfmt_format(f, strings, lengths, len(items), b, n, e))

            two = joined(["{0}", "{1}"])
            four = joined(["", "", "", ""])
            m = re.fullmatch("(.*)(.*)(.*)(.*)(.*)", four)
            # ICU has put Hebrew's hyphen before what is not Hebrew; the
            # library does so itself.
            two = two.replace("\u05D5-{1}", "\u05D5{1}")
            assert m and not m.group(1), (locale, four)
            start, middle, end, after = m.group(2), m.group(3), m.group(4).replace("\u05D5-", "\u05D5"), m.group(5)
            fields[f"list.{kind_name}.{width_name}"] = [two, "{0}" + start + "{1}", "{0}" + middle + "{1}", "{0}" + end + "{1}" + after]
    return fields


def plural_rules(language, kind):
    sets = direct("plurals", "locales" if kind == "c" else "locales_ordinals", language)
    if not sets:
        return ""
    name = resource_string(sets)
    if not name:
        return ""
    table = direct("plurals", "rules", name)
    rules = []
    for i in range(ures_getSize(table)):
        rule = ures_getByIndex(table, i, None, ERR)
        check("rule")
        key = ures_getKey(rule).decode()
        text = resource_string(rule).split("@")[0].strip()
        if key != "other":
            rules.append(f"{key}:{text}")
    order = ["zero", "one", "two", "few", "many"]
    rules.sort(key=lambda r: order.index(r.split(":")[0]))
    return ";".join(rules)


def currencies(kind):
    e = ucurr_openISO(kind, ERR)
    check("currencies")
    found = []
    while True:
        code = uenum_next(e, None, ERR)
        if not code:
            break
        found.append(code.decode())
    return sorted(set(found))


def currency_name(code, locale, style):
    b, _ = u16(code + "\0")
    n = INT(0)
    p = ucurr_getName(b, locale.encode(), style, None, C.byref(n), ERR)
    check("currency")
    return C.string_at(p, n.value * 2).decode("utf-16-le")


def locale_record(tag):
    locale = canonical(tag)
    default = numbering_of(locale)
    native = numbering_of(locale, "native")
    record = {"tag": tag, "likely": likely(locale).replace("_", "-"), "numbers": [default, native]}
    for ns in dict.fromkeys([default, native, "latn"]):
        symbols, patterns = number_fields(locale, ns)
        record[f"symbols.{ns}"], record[f"patterns.{ns}"] = symbols, patterns
    grouping = inherited(locale, "NumberElements", "minimumGroupingDigits")
    record["minimumGrouping"] = resource_string(grouping) if grouping else "1"
    symbols = [f"{c}={s}" for c in CURRENCIES if (s := currency_name(c, locale, 0)) != SYMBOLS_ROOT[c]]
    narrow = [f"{c}={s}" for c in CURRENCIES if (s := currency_name(c, locale, 2)) != NARROW_ROOT[c]]
    record["currencies"], record["currencies.narrow"] = symbols, narrow
    record.update(date_symbols(locale))
    record["dates"], record["times"], record["joins"] = date_patterns(locale)
    if any("B" in t for t in record["times"]):
        record["parts"] = day_parts(locale)
    zone_tree = f"icudt{VERSION}l-zone".encode()

    def zone(key):
        found = inherited(locale, "zoneStrings", key, tree=zone_tree)
        # CLDR 49 derives the zero format from the other where it has none.
        return resource_string(found) if found else zone("gmtFormat").replace("{0}", "").strip()

    record["gmt"] = [zone("gmtFormat"), zone("gmtZeroFormat"), zone("hourFormat")]
    record.update(list_patterns(locale))
    language = locale.split("_")[0]
    record["plurals"] = plural_rules(language if tag != "pt-PT" else "pt_PT", "c")
    record["ordinals"] = plural_rules(language, "o")
    return record


# ---- Writing -----------------------------------------------------------------

def notice():
    text = open(LICENSE, encoding="utf-8").read().split("-----")[0]
    return "".join(("// " + l).rstrip() + "\n" for l in text.strip().split("\n"))


def header(what):
    return (f"module Sable.Globalization\n\n// Generated by tools/locale-tables.py from {what}; do not\n"
            f"// edit. The script says how these tables are laid out, and how to regenerate\n"
            f"// them. The data is under the Unicode License, whose notice goes with it:\n//\n{notice()}\n")


def cldr_version():
    v = (C.c_uint8 * 4)()
    icu("ulocdata_getCLDRVersion", None, VP, VP)(v, ERR)
    check("cldr")
    return f"CLDR {v[0]}" + (f".{v[1]}" if v[1] else "")


def available():
    return [uloc_getAvailable(i).decode() for i in range(uloc_count())]


def parents(tags):
    """Where each locale without a record inherits from, when that is not
    what cutting subtags off gives."""
    known = {t.replace("-", "_") for t in tags}
    canonical_known = {canonical(t): t for t in tags}
    languages = {t.split("-")[0] for t in tags}
    found = {}
    # ICU's locales, and for each language the regions it has a script for.
    names = set(available())
    for name in list(names):
        parts = name.split("_")
        if len(parts) == 3 and len(parts[1]) == 4:
            names.add(parts[0] + "_" + parts[2])
    for name in sorted(names):
        if name.split("_")[0] not in languages:
            continue
        full = name
        parts = name.split("_")
        if len(parts) == 2 and len(parts[1]) == 2:
            script = likely(name).split("_")[1]
            if script != likely(parts[0]).split("_")[1]:
                full = f"{parts[0]}_{script}_{parts[1]}"
        at = full
        while at and at not in canonical_known and at not in known:
            at = parent_of(at)
            if at == "root":
                at = None
        cut = name
        while cut and cut not in known:
            cut = cut.rsplit("_", 1)[0] if "_" in cut else None
        if at != cut:
            found[name] = canonical_known.get(at, at) if at else "und"
    return [f"{k.replace('_', '-')}={v.replace('_', '-')}" for k, v in sorted(found.items())]


def write_locales(full):
    tags = LOCALES
    if full:
        tags = [n.replace("_", "-") for n in available() if n != "en_US_POSIX"]
    out = [header(f"{cldr_version()} (ICU {VERSION})")]
    out.append(f'/// The version of the Unicode CLDR the locales\' data is from.\npublic const cldrVersion = "{cldr_version().split()[1]}"\n\n')
    out.append("/// The locales there is a record for.\n")
    out.append(block("localeTags", [" ".join(tags[i:i + 12]) for i in range(0, len(tags), 12)]) + "\n")
    out.append("// Where a locale with no record of its own inherits from.\n")
    out.append(block("localeParents", parents(tags)) + "\n")
    out.append("// Currencies with other than two decimals.\n")
    digits = [f"{c}={d}" for c in currencies(0x7FFFFFFF) if (d := ucurr_getDigits(u16(c + '\0')[0], ERR)) != 2]
    out.append(block("currencyDigits", digits) + "\n")
    out.append("// Currencies' symbols where a locale has none of its own; then the narrow ones.\n")
    out.append(block("currencySymbols", [f"{c}={s}" for c, s in SYMBOLS_ROOT.items() if s != c]) + "\n")
    out.append(block("currencyNarrowSymbols", [f"{c}={s}" for c, s in NARROW_ROOT.items() if s != SYMBOLS_ROOT[c]]) + "\n")
    out.append("// The digits 0 to 9 of each numbering system.\n")
    systems = []
    for ns in """latn adlm ahom arab arabext beng cakm cham deva fullwide gujr guru hanidec khmr knda lana
                 laoo lepc limb mlym mong mtei mymr newa nkoo olck orya saur sinh sund talu tamldec telu thai tibt vaii""".split():
        n = unumsys_openByName(ns.encode(), ERR)
        check(ns)
        systems.append(ns + "=" + text_of(lambda b, m, e: unumsys_getDescription(n, b, m, e)))
    out.append(block("numberingSystems", systems) + "\n")
    records, cases = [], []
    for tag in tags:
        name = "record" + "".join(p.capitalize() for p in tag.split("-"))
        record = locale_record(tag)
        lines = []
        for key, value in record.items():
            items = [value] if isinstance(value, str) else value
            assert not any("|" in i or "\n" in i for i in items), (tag, key, items)
            lines.append(f"{key}=" + "|".join(items))
        records.append(block(name, lines))
        cases.append((tag, name))
    out.append("/// The place of a locale's record among them, for a locale that has one.\n"
               "fn localeRecordIndex(_ tag: String) -> Int? {\n")
    out.append(matched([(tag, str(i)) for i, (tag, _) in enumerate(cases)]))
    out.append("/// How many locales have a record: they are at the places before it, and\n"
               "/// the invariant locale's is at it.\n"
               f"const localeRecordCount = {len(cases)}\n\n")
    out.append("/// The record at a place: the invariant locale's at `localeRecordCount`.\n"
               "fn localeRecord(at index: Int) -> String {\n")
    out.append(matched([(i, name) for i, (_, name) in enumerate(cases)], "index", "invariantRecord"))
    out.append("\n".join(records))
    path = os.path.join(ROOT, "lib/Sable.Globalization/LocaleTables.sb")
    open(path, "w", encoding="utf-8", newline="\n").write("".join(out))
    print(path, os.path.getsize(path))


# ---- Collation ---------------------------------------------------------------

ucol_open = icu("ucol_open", VP, STR, VP)
ucol_openElements = icu("ucol_openElements", VP, VP, STR, INT, VP)
ucol_next = icu("ucol_next", INT, VP, VP)
ucol_closeElements = icu("ucol_closeElements", None, VP)
ucol_getTailoredSet = icu("ucol_getTailoredSet", VP, VP, VP)
ucol_getContractions = icu("ucol_getContractionsAndExpansions", None, VP, VP, VP, C.c_byte, VP)
ucol_getReorderCodes = icu("ucol_getReorderCodes", INT, VP, VP, INT, VP)
ucol_setReorderCodes = icu("ucol_setReorderCodes", None, VP, VP, INT, VP)
ucol_getAttribute = icu("ucol_getAttribute", INT, VP, INT, VP)
ucol_getSortKey = icu("ucol_getSortKey", INT, VP, STR, INT, VP, INT)
ucol_getVariableTop = icu("ucol_getVariableTop", C.c_uint32, VP, VP)
uset_openEmpty = icu("uset_openEmpty", VP)
uset_getItemCount = icu("uset_getItemCount", INT, VP)
uset_getItem = icu("uset_getItem", INT, VP, INT, VP, VP, VP, INT, VP)
u_charAge = icu("u_charAge", None, INT, VP)
unorm2_getNFD = icu("unorm2_getNFDInstance", VP, VP)
unorm2_normalize = icu("unorm2_normalize", INT, VP, STR, INT, VP, INT, VP)

def nfd(text):
    b, n = u16(text)
    return text_of(lambda o, m, e: unorm2_normalize(NFD, b, n, o, m, e))


def base32(value, width):
    out = ""
    for _ in range(width):
        out = chr(48 + value % 32) + out
        value //= 32
    assert value == 0
    return out


def age(cp):
    a = (C.c_uint8 * 4)()
    u_charAge(cp, a)
    return a[0]


def elements(collator, text):
    """The text's collation elements: (primary, secondary, tertiary, case)."""
    b, n = u16(text)
    it = ucol_openElements(collator, b, n, ERR)
    check("elements")
    out = []
    while True:
        order = ucol_next(it, ERR)
        if order == -1:
            break
        order &= 0xFFFFFFFF
        p, s, t = order >> 16, order >> 8 & 0xFF, order & 0xFF
        if t & 0xC0 == 0xC0 and out:  # the second half of a long element
            q, r, u, case = out[-1]
            out[-1] = (q | p, r | s, u | t & 0x3F, case)
        else:
            out.append((p << 16, s << 8, (t & 0x3F) << 8, t >> 6))
    ucol_closeElements(it)
    check("elements")
    return [e for e in out if e[:3] != (0, 0, 0)]


def set_strings(uset):
    """Each of the set's strings and characters."""
    out = []
    for i in range(uset_getItemCount(uset)):
        start, end = INT(0), INT(0)
        buffer = (C.c_uint16 * 100)()
        n = uset_getItem(uset, i, C.byref(start), C.byref(end), buffer, 100, ERR)
        check("set")
        if n >= 2:
            out.append(from_u16(buffer, n))
        else:
            out.extend(chr(c) for c in range(start.value, end.value + 1))
    return out


def is_han(cp):
    return (0x4E00 <= cp <= 0x9FFF or 0x3400 <= cp <= 0x4DBF or 0x20000 <= cp <= 0x2A6DF or 0x2A700 <= cp <= 0x2EE5D
            or 0x30000 <= cp <= 0x323AF or cp in (0xFA0E, 0xFA0F, 0xFA11, 0xFA13, 0xFA14, 0xFA1F, 0xFA21, 0xFA23, 0xFA24, 0xFA27, 0xFA28, 0xFA29))


def han_rank(cp):
    """The primary Sable.Globalization gives an ideograph: UTS #10's implicit
    order, which needs no table (ICU4X's 'implicithan'; ICU's own root orders
    them by radical and stroke, from a table as large as all the rest): the
    Unified Ideographs block, the twelve compatibility characters that are
    unified, then the extensions."""
    if 0x4E00 <= cp <= 0x9FFF:
        return 0x10000 + cp - 0x4E00
    if 0xFA0E <= cp <= 0xFA29:
        return 0x15200 + cp - 0xFA0E
    if cp < 0x4E00:
        return 0x15300 + cp - 0x3400
    return 0x17000 + cp - 0x20000


def write_collation(full):
    def opened(name):
        c = ucol_open(name.encode(), ERR)
        check(name)
        return c

    root = opened("root")
    plain = {}
    for cp in range(0x110000):
        if 0xD800 <= cp < 0xE000 or 0xAC00 <= cp < 0xD7A4 or 0xE000 <= cp < 0xF900 or cp >= 0xE1000 or is_han(cp):
            continue
        if cp & 0xFFFE == 0xFFFE or cp == 0xFFFD or 0xFDD0 <= cp < 0xFDF0 or not 1 <= age(cp) <= UNICODE_AGE:
            continue
        if nfd(chr(cp)) == chr(cp):
            es = elements(root, chr(cp))
            if len(es) == 1 and es[0][0] >= 0xFE000000:
                print("sorts as unassigned:", hex(cp))
                continue
            plain[cp] = es
    contractions = uset_openEmpty()
    ucol_getContractions(root, contractions, None, 1, ERR)
    check("contractions")
    contracted = {}
    usable = lambda s: all(not 0xFDD0 <= ord(c) < 0xFDF0 and 1 <= age(ord(c)) <= UNICODE_AGE for c in s)
    for s in set_strings(contractions):
        d = nfd(s)
        if len(d) > 1 and usable(d):
            contracted[d] = elements(root, s)
    tailored, settings, reorders = {}, {}, {}
    names = COLLATIONS
    if full:
        names = [n for n in available() if "_" not in n] + ["de-u-co-phonebk", "es-u-co-trad", "fr-CA"]
    for tag in names:
        collator = opened(icu_locale(tag))
        strings = set_strings(ucol_getTailoredSet(collator, ERR))
        check("tailored")
        if len(strings) > MAX_TAILORING:
            continue
        entries = {}
        for s in strings:
            d = nfd(s)
            if usable(d) and len(d) < 16:
                entries[d] = elements(collator, s)
        # Contractions of the root's it has not, or has as another.
        for d, es in contracted.items():
            if d not in entries and (own := elements(collator, d)) != es:
                entries[d] = own
        flags = []
        if ucol_getAttribute(collator, 1, ERR) == 20:
            flags.append("shifted")
        if ucol_getAttribute(collator, 0, ERR) == 17:
            flags.append("backwards")
        if ucol_getAttribute(collator, 2, ERR) == 25:
            flags.append("upper")
        codes = (INT * 60)()
        reordered = ucol_getReorderCodes(collator, codes, 60, ERR)
        check("attributes")
        if entries or flags or reordered:
            tailored[tag], settings[tag] = entries, flags
            if reordered:
                # The root with its scripts in that order, untailored.
                reorders[tag] = opened("root")
                ucol_setReorderCodes(reorders[tag], codes, reordered, ERR)
                check("reorder")
    every = [e for t in [plain, contracted, *tailored.values()] for es in t.values() for e in es]
    # Primaries begin at 2: 0 is none and 1 is U+FFFE's.
    primary = {p: i + 2 for i, p in enumerate(sorted({e[0] for e in every if 0 < e[0] < 0xFA000000}))}
    primary[0] = 0
    han = {cp: elements(root, chr(cp))[0][0] for cp in range(0x3400, 0x323B0) if is_han(cp) and 1 <= age(cp) <= UNICODE_AGE}
    primary.update({p: han_rank(cp) for cp, p in han.items()})
    secondary = {s: i for i, s in enumerate(sorted({e[1] for e in every} | {0, 0x500}))}
    tertiary = {t: i for i, t in enumerate(sorted({e[2] for e in every} | {0, 0x500}))}
    print("weights:", len(primary), len(secondary), len(tertiary))

    def packed(e):
        assert e[0] in primary, hex(e[0])
        assert e[2] == 0 or e[3] < 3
        return base32(primary[e[0]], 4) + base32(secondary[e[1]], 2) + base32(tertiary[e[2]] * 4 + e[3], 2)

    pool, pool_at = [], {}

    def pooled(es):
        key = tuple(packed(e) for e in es)
        if key not in pool_at:
            pool_at[key] = len(pool)
            pool.extend(key)
        return base32(pool_at[key], 4) + base32(len(key), 2)

    runs = []  # (first, length, text of the first, (primary, rest) to go on from)
    for cp in sorted(plain):
        es = plain[cp]
        if len(es) == 1:
            p, rest = primary[es[0][0]], packed(es[0])[4:]
            if runs:
                first, length, text, go = runs[-1]
                if go and go[1] == rest and first + length == cp and length < 32767 and p != 0 and p == go[0] + length:
                    runs[-1] = (first, length + 1, text, go)
                    continue
            runs.append((cp, 1, packed(es[0]), (p, rest)))
        else:
            text = pooled(es) + "OO"
            if runs and runs[-1][0] + runs[-1][1] == cp and runs[-1][2] == text and runs[-1][3] == (-1, ""):
                runs[-1] = (runs[-1][0], runs[-1][1] + 1, text, (-1, ""))
            else:
                runs.append((cp, 1, text, (-1, "")))
    index = []
    at = 0
    for b in range(0x1100):
        while at < len(runs) and runs[at][0] + runs[at][1] <= b << 8:
            at += 1
        index.append(base32(at, 3))
    table = [base32(f, 4) + base32(n, 3) + t for f, n, t, _ in runs]
    pairs = []
    for s in sorted(contracted, key=lambda s: [ord(c) for c in s]):
        assert len(s) <= 3, s
        codes = [ord(c) for c in s] + [0] * (3 - len(s))
        pairs.append("".join(base32(c, 4) for c in codes) + pooled(contracted[s]))

    begins = {c for s in contracted for c in s[:-1]}
    goes_on = {c for s in contracted for c in s[1:]}
    common, decomposed = [], []
    for cp in range(COMMON):
        d = nfd(chr(cp))
        es = elements(root, chr(cp))
        alone = all(c in plain for c in map(ord, d)) and unicodedata.combining(d[0]) == 0 and len(es) <= 4
        assert len(d) <= 3 and d[0] != "\0" or cp == 0
        flags = any(c in begins for c in d) + 2 * (d[0] in goes_on)
        rest = pooled(es[1:]) if alone and len(es) > 1 else base32(0, 6)
        first = packed(es[0]) if alone and es else base32(0, 8)
        common.append(first + (rest[5] if alone else "O") + rest[:4] + base32(flags, 1))
        decomposed.append("".join(base32(ord(c), 4) for c in d) + base32(0, 4 * (3 - len(d))))

    def lines(records):
        return ["".join(records[i:i + RECORDS_PER_LINE]) for i in range(0, len(records), RECORDS_PER_LINE)]

    variable = ucol_getVariableTop(root, ERR) & 0xFFFFFFFF
    check("variable")
    out = [header(f"the root collation and tailorings of\n// {cldr_version()} (ICU {VERSION})")]
    out.append(f"const collationRecordsPerLine = {RECORDS_PER_LINE}\n")
    out.append("// The greatest primary of punctuation and white space, which 'ignorePunctuation'\n// ignores.\n")
    out.append(f"const collationVariableTop = {max(r for p, r in primary.items() if p <= variable)}\n")
    digit = primary[elements(root, "0")[0][0]]
    out.append(f"// The primary of zero: the weights of digits.\nconst collationZero = {digit}\n")
    nine = primary[elements(root, "9")[0][0]]
    out.append(f"const collationNine = {nine}\n")
    out.append("// The secondary and the tertiary most elements have.\n")
    out.append(f"const collationCommonSecondary = {secondary[0x500]}\nconst collationCommonTertiary = {tertiary[0x500]}\n")
    out.append(f"const collationRunCount = {len(table)}\nconst collationContractionCount = {len(pairs)}\n")
    out.append(f"const collationCommonLimit = {COMMON}\n\n")
    for name, records in (("collationCommon", common), ("collationCommonDecomposed", decomposed), ("collationIndex", index), ("collationRuns", table), ("collationPool", pool), ("collationContractions", pairs)):
        out.append(block(name, lines(records)) + "\n")
    tag_names = list(tailored)
    var = lambda prefix, tag: prefix + "".join(p.capitalize() for p in tag.split("-"))
    out.append(f"const collationCount = {len(tag_names)}\n\n")
    out.append("/// The collations that are not the root's, and the ways each differs in its\n/// settings.\n")
    out.append(block("collations", [f"{tag}={' '.join(settings[tag])}" for tag in tag_names]) + "\n")
    for function, what in (("collationTailoring", "strings a collation orders its own way"), ("collationReorder", "order of scripts a collation has")):
        out.append(f"/// The {what}.\nfn {function}(_ tag: String) -> String? {{\n")
        cases = []
        for tag in tag_names:
            if function == "collationTailoring":
                cases.append((tag, var("tailoring", tag)))
            elif function == "collationReorder" and tag in reorders:
                cases.append((tag, var("reorder", tag)))
        out.append(matched(cases))
    for tag in tag_names:
        entries = [base32(len(s), 1) + "".join(base32(ord(c), 4) for c in s) + "".join(packed(e) for e in es)
                   for s, es in sorted(tailored[tag].items())]
        out.append(block(var("tailoring", tag), entries or [""]) + "\n")
    # A character for each primary of the root, to ask the order of.
    sample = {}
    for cp, es in plain.items():
        if len(es) == 1 and es[0][0] and es[0][0] < 0xFA000000:
            sample.setdefault(primary[es[0][0]], chr(cp))
    ranks = sorted(sample)
    for tag, collator in reorders.items():

        def key(rank):
            b, n = u16(sample[rank])
            buffer = (C.c_uint8 * 200)()
            m = ucol_getSortKey(collator, b, n, buffer, 200)
            return bytes(buffer)[:m].split(b"\x01")[0]
        ordered = sorted(ranks, key=key)
        place = {r: i for i, r in enumerate(ranks)}
        found, i = [], 0
        while i < len(ordered):
            j = i
            while j + 1 < len(ordered) and place[ordered[j + 1]] == place[ordered[j]] + 1:
                j += 1
            end = ranks[place[ordered[j]] + 1] if place[ordered[j]] + 1 < len(ranks) else 0x10000
            found.append((ordered[i] if place[ordered[i]] else 2, end))
            i = j + 1
        out.append(block(var("reorder", tag), ["".join(base32(a, 4) + base32(b, 4) for a, b in found[i:i + 12]) for i in range(0, len(found), 12)]) + "\n")
    path = os.path.join(ROOT, "lib/Sable.Globalization/CollationTables.sb")
    open(path, "w", encoding="utf-8", newline="\n").write("".join(out).rstrip() + "\n")
    print(path, os.path.getsize(path), "runs", len(table), "pool", len(pool), "contractions", len(pairs))


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--icu", metavar="<prefix>", help="where ICU is (default: the newest of Homebrew's)")
    parser.add_argument("--license", metavar="<file>", help="ICU's LICENSE, where the prefix does not hold it")
    parser.add_argument("--all", action="store_true", help="every locale ICU has")
    made = parser.add_mutually_exclusive_group()
    writers = {"cldr": write_calendars, "names": write_names, "aliases": write_aliases, "compact": write_compact, "counted": write_counted}
    for name, what in (("cldr", "CalendarTables.sb"), ("names", "LocaleNameTables.sb"), ("aliases", "LocaleTag.sb's table"),
                       ("compact", "CompactTables.sb"), ("counted", "UnitTables.sb")):
        made.add_argument(f"--{name}", metavar="<directory>", help=f"write {what} alone, from the CLDR's JSON")
    options = parser.parse_args(arguments)
    for name, write in writers.items():
        directory = getattr(options, name)
        if directory is not None:
            if options.icu or options.license or options.all:
                parser.error(f"--{name} reads no ICU: --icu, --license and --all are for what is made from it")
            if not os.path.isdir(directory):
                parser.error(f"{directory} is no directory")
            write(directory)
            return
    open_icu(options.icu or icu_prefix(), options.license)
    os.makedirs(os.path.join(ROOT, "lib/Sable.Globalization"), exist_ok=True)
    write_locales(options.all)
    write_collation(options.all)


if __name__ == "__main__":
    main()
