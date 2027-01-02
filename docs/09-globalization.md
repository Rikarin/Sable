# 9. Globalization

`Sable.Globalization` writes and reads numbers, money, dates and lists as the
speakers of a language do, says which form their plurals take, and orders
words as their dictionaries do. This says what it is built on and why
(issue #35).

## 9.1 A locale is always given

Nothing anywhere in the library reads a locale nobody passed. `"\(1.5)"`,
`F64.parse`, `Date.format(pattern:)`, `<` on strings and `uppercased()` mean
the same on every machine, whatever its settings; .NET's culture by default,
which makes `1.5` unreadable on a German machine, is the mistake avoided.
`Locale.current` is the system's and is only ever an argument.

`Locale.invariant` (the tag `und`) writes as no locale does: no grouping, a
`.`, ISO 8601's dates, English names, the root collation. `format(spec,
locale: .invariant)` is `format(spec)` exactly. A language there is no data
for has it too, rather than another language's; `Locale.dataLocale` says
whose data a locale has.

## 9.2 The backend: CLDR as tables

| | The system's ICU or CFLocale | A CLDR snapshot in tables |
|---|---|---|
| The same result on every system | No: each has its own version, Apple's and Windows's are changed, and a user may change more | Yes |
| The interpreter as native code | Only by calling the same library both ways | Yes: it is Sable code |
| Where there is none (WASI, musl, a container) | Fails or falls back | Works |
| Size, of a program that uses no locale | Nothing | Nothing: what is not reached is not linked |
| Size, of one that does | Little, where the system has it | 0.3 MB for formatting, 0.4 MB more for collation |
| Locales | All | Those compiled in |
| Being up to date | The system's doing | A new Sable |

Decided: **tables**, as the Unicode tables of `Sable.Core`, `Sable.Text` and
IDNA are, and ICU4X's. Programs whose output depends on the machine cannot be
tested, and the interpreter and native code must agree; both weigh more than
having every locale. The tables are string literals, as `tools/unicode-tables.py` explains, so a
program carries them only when something it calls reads them. Measured on
arm64 macOS (default build): a program that prints a line is 52 KB, as it
was; one that formats a number by a locale 394 KB; one that compares two
strings by one 774 KB. What a locale's record costs is read when the
`Locale` is made (a record is split into fields once); a `NumberFormatter`,
`DateTimeFormatter` or `Collator` made once serves many values.

The module is `Sable.Globalization` rather than part of `Sable.Text`: it is
built on `Sable.Text` (normalization), `Sable.Time` and `Sable.Math`
(`Decimal`, `BigInt`), which must not depend on one another through it, and
Unicode's algorithms are no locale's.

### Where the data is from

`tools/locale-tables.py` reads it through the C API of an ICU4C installed on
the developer's machine (Homebrew's, unmodified upstream: ICU 79, CLDR 49)
and writes `LocaleTables.sb` and `CollationTables.sb`, which are committed.
It fetches nothing and no build runs it. `LOCALES` in it is the list of
locales, 62 now; `--all` takes every one ICU has. macOS's `libicucore` is not
used, as Apple changes its data and its license is not Unicode's.

`tools/parent-locales.py` writes `ParentLocaleTables.sb`, the CLDR's parent
locales (`Locale.parent`: "es-MX" falls back to "es-419"), from the CLDR's own
`supplementalData.xml` of the same release, which it downloads (or reads from
a directory given) as data and never runs. The script a region writes a
language in where it is not the language's own (`Locale.likelyScript`:
"zh-TW" is written in "Hant", so its parent is "zh-Hant") is what the locales'
own data says, so it is known for the languages of `LOCALES` alone: "pa-PK"
still falls back to "pa".

The data is under the Unicode License V3, which allows copying it as long as
its notice goes with it. Both generated files begin with the notice, and they
are part of the compiler and its packages as source. `licenses/` has it too
(`unicode.txt`, and `harfbuzz.txt` for the tables made from HarfBuzz's
sources), for the tables of the other modules, whose headers name it; a release
has the directory.

`tools/locale-tables.py --cldr <dir>` writes `CalendarTables.sb` from the
CLDR's JSON (the `cldr-json` release of the same CLDR, its full locales,
downloaded as data into a directory of the developer's and never run): each
calendar's names of eras, months and cyclic years, its date and time
patterns, its skeletons (availableFormats) and appendItems, the names of the
fields, which calendar each region keeps, the hours each writes first, and
the Japanese eras. A record has only what is not its parent's, and a
calendar only what is not the one it falls back to; the script checks every
field against the CLDR's after leaving them out. `tools/calendar-tables.mjs`
writes `LunarCalendarTables.sb` from Node's `Intl`: the lengths of the months
of the Chinese and Korean calendars for 1600 to 2399, of the Islamic
calendar by the moon for AH 1010 to 1830 and of Umm al-Qura for AH 1300 to
1600, and the years where ICU's Persian calendar is not the 33-year rule's;
astronomy that ICU computes and the library looks up. The two are 199 KB and
12 KB of literals, read only by a program that writes a date in another
calendar or by a skeleton.

`tools/locale-tables.py --names <dir>` writes `LocaleNameTables.sb` from the
same JSON: in each locale, the names of 109 languages (those the CLDR has
modern or moderate data for, and those of the locales), 295 regions, 38
scripts (the languages' and a few more) and the 152 currencies some region
has now, the patterns that put a locale's name together, and each region's
currency. A language's record has a line of names per kind, in the order of
the kind's codes; a locale under it has only the names that differ. The
script checks every name the library will find against the CLDR's. It is
480 KB of source, read only by a program that asks for a name: one that
formats a number and compares two strings by a locale carries none of
them, and is 0.55 MB bigger once it asks for one (Windows, -O2). Held to
Node's `Intl.DisplayNames` (ICU 78, CLDR 48) for 2,100 names of locales,
regions and currencies in every locale, 7 differ, each where CLDR 49 changed
the name.

`tools/locale-tables.py --aliases <dir>` writes the table of `LocaleTag.sb`
from the same JSON: the languages, scripts, regions and variants by codes that
others have replaced, 978 lines and 8 KB, which a tag is read by ("eng-US" is
"en-US", "cmn" is "zh"), and, of a region that became several, which one is a
language's ("hy-SU" is "hy-AM"). It is in the order of its keys, and searched
by halves.

`tools/locale-tables.py --compact <dir>` writes `CompactTables.sb` from the
same JSON: the words of compact notation, "K" and "million", by plural
category, for numbers and for money. It is 21 KB of literals and their
notice. `NumberNotation.compact(_:)` holds the function that finds them and
nothing else names it, so a program that formats a number and asks for no
compact one has none of them: it is 0.5 KB bigger for all the options of
§9.3, and 43 KB more once it asks for one (Windows, -O2).

`tools/locale-tests.mjs` writes what Node's `Intl` — the same ICU, by another
way than the tables — makes of 8,500 cases, to `tests/lib/Sable.Globalization/data/`,
and the tests hold the library to it: 4,200 numbers (and read back), 2,000
dates (and read back), 17,000 plurals, 2,200 lists, and 64 sorted lists of
160 to 900 texts in 14 scripts. V8 alters one thing, writing U+202F in dates
as a space, which the tests allow for. The UCA's own conformance files
(CollationTest) are not on the machine and were not run.

## 9.3 What there is

- **`Locale`**: BCP 47 tags parsed and put in canonical form (case, order of
  variants, extensions and keywords, grandfathered and replaced codes);
  `fromPosix`; `current`, from `LC_ALL`, `LC_MESSAGES` and `LANG`, then what
  macOS and Windows are set to; the `nu`, `ca`, `hc`, `fw`, `co`, `kn`, `kf`, `ks`
  and `ka` keywords.
- **Numbers**: plain, percentages, scientific, money, for every integer and
  float, `Decimal` and `BigInt` (`LocalizableNumber`), by a `NumberFormat`, a
  `FormatSpec` or a `NumberPattern` (`pattern.format(x, locale:)`, as .NET's
  custom format strings take a culture). Digits and rounding are the library's own formatting (§6.4,
  ties to even, exact); the locale gives the digits' shapes, groups (Indian
  ones too), signs and symbols. Reading turns the text to plain digits and
  hands it to the type's own `parse`. It is lenient about which space or
  minus is typed and strict about where separators are: German `"1.5"` is an
  error, not 15.
- **How many digits, and how large a number**: `NumberFormat` has the fewest
  and most digits after the point or, instead, significant ones, a
  `RoundingRule`, and a `notation`: `.compact()` writes "1.2M" and
  `.compact(.Wide)` "1.2 million", with the plural form of what is written.
  A rule other than ties to even, significant digits and compact notation
  round the digits the number is written with, as ICU does, so that 1.005 is
  1.01 where a half goes away from zero; the default rounds a float's exact
  value. What a compact number's word says is read: 1,200,000 for "1.2M".
- **Amounts by name**: `NumberFormat.unit(_:width:)` writes "5 km", "5
  kilometers" or "90 km/h", of ECMA-402's 45 units and any of them per
  another, and `CurrencyDisplay.name` "5.00 US dollars", each in the plural
  the number as it is written takes; both are read back. ICU takes the plural
  of a compact number before it is rounded, so its "1,2 tys." of 1234 is
  followed by *kilometry*, and here by *kilometrów*. A unit is not converted
  to the one its region measures by.
- **Dates and times**: full, long, medium, short, CLDR patterns and
  skeletons (`DateTimeFormatter(skeleton:locale:)`: UTS #35's matching, as
  ICU's DateTimePatternGenerator does it, with the fields' lengths adjusted
  and what no pattern has appended), for Sable.Time's types, written and
  read, in the locale's calendar (`Locale.calendar`: its `ca` keyword, else
  the region's, the Persian in Iran and Afghanistan and the Buddhist in
  Thailand): the Gregorian, Buddhist, Japanese, Republic of China, Chinese,
  Korean, Hebrew (with its numerals), Islamic (by the moon, civil, tabular,
  Umm al-Qura), Persian, Coptic, Ethiopic and Indian calendars
  (`Calendar`), counted as ICU counts them; a `CalendarDate` has its
  month's and year's first days and lengths, and adds months (leap months
  counted) and years. A time style writes the hour
  the `hc` keyword asks for, by the locale's own pattern of the same fields
  with that hour. An offset is read as the locale writes it or as ISO 8601
  does, or may be left off; `r` is the Gregorian year in which the
  calendar's year begins, and finds that year when read.
- **Weeks**: `Locale.firstDayOfWeek` is the `fw` keyword's day, else the
  region's (the CLDR's weekData), named or likely; `weekend` and
  `minimumDaysInFirstWeek` are the region's as well.
- **What a page needs**: `Locale.isRightToLeft` (by the script the tag names,
  else the language's in its region, for every language of the CLDR's),
  `monthNames(_:)` and `weekdayNames(_:)`, as they stand alone in the locale's
  calendar and in three widths, `decimalSeparator` and `groupingSeparator`.
- **`PluralRules`** (cardinal and ordinal), interpreted from the CLDR's rule
  text; **`ListFormatter`** (and, or, unit; three widths; Spanish *e*/*u* and
  Hebrew's hyphen).
- **`Collator`**: the UCA over the CLDR root and 36 tailorings (with
  Swedish, Danish, German phonebook, Spanish traditional, Czech, Hungarian,
  Thai, …): contractions near and far, expansions, script reordering,
  backwards accents, strengths, case first, numeric, punctuation ignored,
  kana types and widths ignored (.NET's `IgnoreKanaType` and `IgnoreWidth`:
  katakana compared as hiragana, the <wide> and <narrow> forms as the
  usual);
  `compare`, and sort keys that compare as it does. `Collator.pattern(_:)`
  is a `Pattern` that matches what the collator finds equal to its text,
  so String's searches (`firstRange(of:)`, `contains`, `hasPrefix`,
  `hasSuffix`, `split`, …) are .NET's `CompareInfo.IndexOf`, `IsPrefix`
  and `IsSuffix`; a match is whole grapheme clusters and never splits a
  contraction.
- **Names**: `Locale.languageName`, `regionName`, `scriptName` and
  `currencyName` name a code in a locale; `displayName(of:)` names a
  locale, its language with its script and region in parentheses as the
  CLDR puts them ("German (Switzerland)"), and `nativeName` and
  `englishName` are it in the locale's own language and in English
  (.NET's `CultureInfo.DisplayName`, `NativeName` and `EnglishName`,
  `RegionInfo`'s names and `ISOCurrencySymbol`, which is
  `Locale.currency`). The invariant locale's names are English.
- **Case by language**: `uppercased(locale:)`, `lowercased(locale:)` and
  `titlecased(locale:)` on String apply SpecialCasing.txt's rules for
  Turkish and Azeri (dotted and dotless i) and Lithuanian (the dot kept
  under an accent); every other language cases as String's own
  `uppercased()`, `lowercased()` and `titlecased()` (Sable.Text: Unicode's
  toTitlecase over UAX #29 words) do.
- **Legacy code pages**: Sable.Text's `CodePage` is every legacy encoding
  of the WHATWG Encoding Standard, as browsers and .NET's
  `CodePagesEncodingProvider` read them: the 28 single-byte ones, and
  Shift_JIS, EUC-JP, ISO-2022-JP, GBK, gb18030, Big5 and EUC-KR, decoded
  and encoded by the Standard's algorithms (U+FFFD for an error, its
  encoders' exclusions, gb18030's four-byte ranges, ISO-2022-JP's escapes).
  `String.fromCodePage` and `codePageBytes` read and write a whole text,
  `CodePageDecoder` and `CodePageEncoder` a piece at a time, and Sable.IO's
  `TextReader` and `EncodingWriter` a stream, with
  `TextEncoding.codePage(_:)`. The multi-byte indexes, some 73,000 code
  points, are 144 KB of generated tables (CodePageTables.sb), made into
  arrays the first time a code page wants them; a program has them only if
  it calls one of those. tools/conformance/text/codepages.py round-trips
  every index entry.

## 9.4 What there is not

- Time zone names: a full or long time ends with the offset as the locale
  writes it ("GMT+1"), where ICU may write "CET".
- The parts of the day ("in the afternoon", the pattern's `B`) but for
  Traditional Chinese, whose own times have them, and noon and midnight (`b`):
  the tables have neither the rules by which a language's day is parted nor
  the names in their three widths, and both fields are AM and PM.
- Relative times and intervals; compact notation ("1.2K"); the readable
  symbols and month names `NumberFormatInfo` and `DateTimeFormatInfo`
  expose, which the records have but no API gives (#601).
- Names of languages, scripts and currencies beyond those generated
  (CLDR has some 700 languages), of variants and 'u' keywords in a
  locale's name, the plural forms of currencies' names ("3 Swiss francs"),
  and the CLDR's dialect names ("British English"): a locale's name is
  always the standard one, as .NET's and ICU's are by default. The
  invariant locale's own name is the CLDR's "Unknown language", where
  .NET says "Invariant Language (Invariant Country)".
- Quarters and weeks (`Q`, `q`, `w`, `W`, `Y`) in patterns and skeletons.
- Days before 1582 in the Julian calendar, as ICU counts them: the library's
  dates are the proleptic Gregorian's. The Chinese calendars' months outside
  1600 to 2399 are reckoned by the mean new moon and solar terms, and the
  Islamic calendar's by the moon outside AH 1010 to 1830 by the civil one,
  which can differ from ICU's by a day.
- A calendar's patterns are the CLDR's as it resolves them (a calendar's
  missing field from the generic calendar's, then the Gregorian's, of the
  same locale); ICU's data reaches some through the root instead, so that a
  date and time joined in a calendar other than the Gregorian may be
  punctuated otherwise. A Chinese year written only as its year of the
  sixty is read as one of 1984 to 2043.
- Han order: ideographs sort in UTS #10's implicit order, not by radical, and
  there is no pinyin, stroke, JIS or Hanja tailoring, each a table larger
  than all the rest.
- Serbian in Latin letters, and every locale not in `Locale.available`.
- Characters newer than Unicode 16, the version of Sable.Text's tables, sort
  as unassigned.
- The C runtime asks Windows for the user's locale
  (`GetUserDefaultLocaleName`) and macOS (CoreFoundation, loaded as it is
  asked); on Linux and WASI the environment alone says.
