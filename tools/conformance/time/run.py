#!/usr/bin/env python3
"""Sable.Time's conversion between Windows and IANA time zone ids against
CLDR's windowsZones table.

    python3 -I tools/conformance/time/fetch.py <data>
    python3 -I tools/conformance/time/run.py <data>
    python3 -I tools/conformance/time/run.py <data> --table

Every mapZone of windowsZones.xml is asked of: its Windows id with its
territory must give its first zone (by the name the IANA database has it
under now, timezone.xml's 'iana', or its first alias), and with "001" or no
region where the territory is "001"; every zone it lists, and every alias
timezone.xml gives that zone, must give its Windows id back. answer.sb
answers, built from this repository's library.

--table writes lib/Sable.Time/WindowsZoneTable.sb, the table the library
compiles in, from the same files."""

import pathlib
import sys
import xml.etree.ElementTree as ElementTree

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build

ROOT = pathlib.Path(__file__).resolve().parents[3]


def preferred_names(data):
    """Each IANA id timezone.xml knows, by the name the database has it
    under now."""
    names = {}
    for zone in ElementTree.parse(data / "timezone.xml").iter("type"):
        aliases = (zone.get("alias") or "").split()
        if aliases:
            name = zone.get("iana") or aliases[0]
            for alias in aliases:
                names[alias] = name
    return names


def map_zones(data):
    """windowsZones.xml's (Windows id, territory, IANA ids), in its order."""
    for entry in ElementTree.parse(data / "windowsZones.xml").iter("mapZone"):
        yield entry.get("other"), entry.get("territory"), entry.get("type").split()


def write_table(data):
    names = preferred_names(data)
    lines = {}
    for windows, territory, zones in map_zones(data):
        ids = "".join(names.get(zone, zone) + " " for zone in zones)
        lines.setdefault(windows, []).append(f"{territory}:{ids}")
    table = "".join(f"{windows}|{'|'.join(parts)}|\n" for windows, parts in lines.items())
    aliases = "".join(f"{alias} {name}\n" for alias, name in sorted(names.items()) if alias != name)
    text = f'''module Sable.Time

// Written by tools/conformance/time/run.py --table from CLDR 49's
// windowsZones.xml and timezone.xml (tools/conformance/time/fetch.py): do
// not edit by hand.

/// Each Windows id, a line: then, for each territory, "CC:" and the IANA
/// ids of its zones, each followed by a space, and a '|' after them. The
/// first territory is "001", the world.
fn windowsZoneTable() -> String {{
    return """

{table}
"""
}}

/// Each IANA id that is an alias, a line: it, a space, and the id the
/// database has the zone under now.
fn ianaAliasTable() -> String {{
    return """

{aliases}
"""
}}
'''
    path = ROOT / "lib" / "Sable.Time" / "WindowsZoneTable.sb"
    with open(path, "w", encoding="utf-8", newline="\n") as file:
        file.write(text)
    print(f"wrote {path}: {len(lines)} Windows ids, {len(aliases.splitlines())} aliases")


def main():
    arguments = [argument for argument in sys.argv[1:] if argument != "--table"]
    if len(arguments) != 1 or arguments[0].startswith("-"):
        sys.exit(__doc__)
    data = pathlib.Path(arguments[0])
    if "--table" in sys.argv[1:]:
        write_table(data)
        return
    names = preferred_names(data)
    aliases = {}
    for alias, name in names.items():
        aliases.setdefault(name, []).append(alias)

    questions = []
    expected = []
    for windows, territory, zones in map_zones(data):
        first = names.get(zones[0], zones[0])
        questions.append(f"iana\t{windows}\t{territory}")
        expected.append(("Windows to IANA", first, f"{windows} in {territory}"))
        if territory == "001":
            questions.append(f"iana\t{windows}\t")
            expected.append(("Windows to IANA", first, f"{windows} with no region"))
        for zone in zones:
            for alias in sorted(set(aliases.get(names.get(zone, zone), []) + [zone])):
                questions.append(f"windows\t{alias}")
                expected.append(("IANA to Windows", windows, alias))

    executable = build(pathlib.Path(__file__).with_name("answer.sb"))
    tally = Tally()
    for answer, (part, wanted, asked) in zip(ask(executable, questions), expected):
        tally.check(part, answer == wanted, f"{asked}: {answer}, not {wanted}")
    tally.finish()


if __name__ == "__main__":
    main()
