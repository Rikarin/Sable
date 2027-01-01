// Writes lib/Sable.Globalization/LunarCalendarTables.sb: the months of the
// calendars that are not arithmetic, as ICU reckons them, read through Node's
// Intl (ICU) a day at a time:
//
//     node tools/calendar-tables.mjs
//
// The Chinese and Korean (dangi) calendars and the Islamic one (islamic,
// islamic-rgsa) follow the sun and the moon, which ICU works out from its
// astronomy; Umm al-Qura is Saudi Arabia's table for 1300 to 1600 AH, the
// civil calendar outside it. ICU4X ships its Chinese calendar as tables for
// the same reason. The Persian calendar is arithmetic, but ICU corrects its
// 33-year rule in some years to keep it with the equinox; those years are
// read here as well. Everything else Sable.Globalization's Calendar reckons
// itself, and its tests (tests/lib/Sable.Globalization/CalendarTests.sb)
// hold it to what Intl says.
//
// Numbers are in base 32, the digits '0' to 'O', as tools/locale-tables.py
// writes them.
//
// - chineseYears, dangiYears: a year from CHINESE_FIRST to CHINESE_LAST (its
//   related Gregorian year) in 4 digits: bit i set when its i-th month, leap
//   ones counted, has 30 days, and from bit 13 the month the leap month comes
//   after (0 when there is none). chineseFirstDay is the day the first year
//   begins, in days since 1970-01-01; each year begins where the one before
//   ends.
// - islamicYears, umalquraYears: a year from its first in 3 digits, bit i set
//   when its month i + 1 has 30 days.
// - persianCorrections: the years after which ICU's new year comes a day
//   earlier than the 33-year rule says.
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

if (process.argv.length > 2) {
    console.error("usage: node tools/calendar-tables.mjs\nIt takes no argument, and writes lib/Sable.Globalization/LunarCalendarTables.sb.");
    process.exit(2);
}

const root = path.join(path.dirname(fileURLToPath(import.meta.url)), "..");
const CHINESE_FIRST = 1600, CHINESE_LAST = 2399;
const ISLAMIC_FIRST = 1010, ISLAMIC_LAST = 1830;
const UMALQURA_FIRST = 1300, UMALQURA_LAST = 1600;
const PER_LINE = 48;
const dayMs = 86400000;

const unixDay = (y, m, d) => { const t = new Date(Date.UTC(2000, m - 1, d)); t.setUTCFullYear(y); return Math.round(t.getTime() / dayMs); };
const base32 = (value, width) => {
    let out = "";
    for (let i = 0; i < width; i++) { out = String.fromCharCode(48 + value % 32) + out; value = Math.floor(value / 32); }
    if (value) throw new Error("too large");
    return out;
};
const lines = (records) => {
    const out = [];
    for (let i = 0; i < records.length; i += PER_LINE) out.push("    " + records.slice(i, i + PER_LINE).join(""));
    return out.join("\n");
};

// Each month's start (day, year, label) from the first day to the last.
function months(calendar, yearPart, from, to) {
    const f = new Intl.DateTimeFormat(`en-u-ca-${calendar}-nu-latn`, { timeZone: "UTC", year: "numeric", month: "numeric", day: "numeric" });
    const m = new Intl.DateTimeFormat(`en-u-ca-${calendar}-nu-latn`, { timeZone: "UTC", month: "numeric" });
    const found = [];
    for (let d = from; d <= to; d++) {
        const parts = Object.fromEntries(f.formatToParts(new Date(d * dayMs)).map(p => [p.type, p.value]));
        if (parts.day == "1") found.push({ day: d, year: +parts[yearPart], month: m.format(new Date(d * dayMs)) });
    }
    return found;
}

function chinese(calendar) {
    const starts = months(calendar, "relatedYear", unixDay(CHINESE_FIRST, 1, 1), unixDay(CHINESE_LAST + 1, 3, 1));
    const records = [];
    let first = null;
    for (let year = CHINESE_FIRST; year <= CHINESE_LAST; year++) {
        const own = starts.filter(s => s.year == year);
        const next = starts.find(s => s.year == year + 1);
        if (own[0].month != "1") throw new Error(`${calendar} ${year} begins with ${own[0].month}`);
        first ??= own[0].day;
        let bits = 0, leap = 0;
        own.forEach((s, i) => {
            const end = i + 1 < own.length ? own[i + 1].day : next.day;
            if (end - s.day == 30) bits |= 1 << i;
            else if (end - s.day != 29) throw new Error(`${calendar} ${year} month of ${end - s.day} days`);
            if (s.month.endsWith("bis")) leap = +s.month.slice(0, -3);
        });
        if (own.length != (leap ? 13 : 12)) throw new Error(`${calendar} ${year}: ${own.length} months`);
        records.push(base32(bits | leap << 13, 4));
    }
    return { first, records };
}

function islamic(calendar, firstYear, lastYear) {
    // A day of the year before the first to a day of the year after the last.
    const from = unixDay(Math.floor((firstYear - 1) * 0.970229 + 621.5), 1, 1);
    const to = unixDay(Math.ceil((lastYear + 1) * 0.970229 + 622.6), 12, 31);
    const starts = months(calendar, "year", from, to);
    const records = [];
    let first = null;
    for (let year = firstYear; year <= lastYear; year++) {
        const own = starts.filter(s => s.year == year);
        const next = starts.find(s => s.year == year + 1);
        if (own.length != 12) throw new Error(`${calendar} ${year}: ${own.length} months`);
        first ??= own[0].day;
        let bits = 0;
        own.forEach((s, i) => {
            const end = i + 1 < own.length ? own[i + 1].day : next.day;
            if (end - s.day == 30) bits |= 1 << i;
            else if (end - s.day != 29) throw new Error(`${calendar} ${year} month of ${end - s.day} days`);
        });
        records.push(base32(bits, 3));
    }
    return { first, records };
}

function persianCorrections() {
    const f = new Intl.DateTimeFormat("en-u-ca-persian-nu-latn", { timeZone: "UTC", year: "numeric", month: "numeric", day: "numeric" });
    const found = [];
    for (let g = 623; g <= 4800; g++) {
        for (let d = 15; d <= 26; d++) {
            const day = unixDay(g, 3, d);
            const parts = Object.fromEntries(f.formatToParts(new Date(day * dayMs)).map(p => [p.type, p.value]));
            if (parts.month == "1" && parts.day == "1") {
                const year = +parts.year;
                // The 33-year rule's new year, as Calendar reckons it.
                const rule = 365 * (year - 1) + Math.floor((8 * year + 21) / 33) + 1948320 - 2440588;
                if (day == rule - 1) found.push(year - 1);
                else if (day != rule) throw new Error(`Persian ${year} begins ${rule - day} days from the rule`);
                break;
            }
        }
    }
    return found;
}

const china = chinese("chinese"), korea = chinese("dangi");
const hijri = islamic("islamic", ISLAMIC_FIRST, ISLAMIC_LAST);
const rgsa = islamic("islamic-rgsa", ISLAMIC_FIRST, ISLAMIC_LAST);
if (rgsa.records.join() != hijri.records.join() || rgsa.first != hijri.first) throw new Error("islamic-rgsa is not islamic");
const umalqura = islamic("islamic-umalqura", UMALQURA_FIRST, UMALQURA_LAST);
const corrections = persianCorrections();

// ICU is under the Unicode License, as the CLDR is: its notice, as
// tools/locale-tables.py copied it from ICU's into LocaleTables.sb.
const localeTables = fs.readFileSync(path.join(root, "lib/Sable.Globalization/LocaleTables.sb"), "utf8");
const notice = /\/\/ UNICODE LICENSE V3\n(\/\/.*\n)*/.exec(localeTables)[0];

const out = `module Sable.Globalization

// Generated by tools/calendar-tables.mjs from ICU ${process.versions.icu} (Node ${process.versions.node}); do
// not edit. The script says how these tables are laid out, and how to
// regenerate them. ICU is under the Unicode License, whose notice goes with
// what it computes:
//
${notice}
const lunarRecordsPerLine = ${PER_LINE}

/// The first and last years of the Chinese and Korean tables (the Gregorian
/// year each begins in), and the days since 1970-01-01 their first begins on.
const chineseFirstYear = ${CHINESE_FIRST}
const chineseLastYear = ${CHINESE_LAST}
const chineseFirstDay = ${china.first}
const dangiFirstDay = ${korea.first}

/// The first and last years of the Islamic tables (AH), and the day the
/// first begins on.
const islamicFirstYear = ${ISLAMIC_FIRST}
const islamicLastYear = ${ISLAMIC_LAST}
const islamicFirstDay = ${hijri.first}
const umalquraFirstYear = ${UMALQURA_FIRST}
const umalquraLastYear = ${UMALQURA_LAST}
const umalquraFirstDay = ${umalqura.first}

/// The years after which the Persian new year is a day earlier than the
/// 33-year rule has it.
const persianCorrections: Int[${corrections.length}] = [${corrections.join(", ")}]

const chineseYears = """
${lines(china.records)}
    """

const dangiYears = """
${lines(korea.records)}
    """

const islamicYears = """
${lines(hijri.records)}
    """

const umalquraYears = """
${lines(umalqura.records)}
    """
`;
const file = path.join(root, "lib/Sable.Globalization/LunarCalendarTables.sb");
fs.writeFileSync(file, out);
console.log(file, out.length);
