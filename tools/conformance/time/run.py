#!/usr/bin/env python3
"""Sable.Time's conversion between Windows and IANA time zone ids against
CLDR's windowsZones table.

    python3 -I tools/conformance/time/fetch.py <data>
    python3 -I tools/conformance/time/run.py <data>
    python3 -I tools/conformance/time/run.py <data> --table <tzdata.zi>
    python3 -I tools/conformance/time/run.py --links <tzdata.zi>

Every mapZone of windowsZones.xml is asked of: its Windows id with its
territory must give its first zone (by the name the IANA database has it
under now, timezone.xml's 'iana', or its first alias), and with "001" or no
region where the territory is "001"; every zone it lists, and every alias
timezone.xml gives that zone, must give its Windows id back. answer.sb
answers, built from this repository's library.

--table writes lib/Sable.Time/WindowsZoneTable.sb, the table the library
compiles in, from the same files and the IANA database's own links: the
ids it has as links to zones with a Windows id, and that CLDR lists nowhere
("EST5EDT", a link to America/New_York since 2024b), are aliases too.
<tzdata.zi> is the database in one file, as it is beside a zoneinfo
directory's zones: of 2024b or later, and not of a distribution that keeps
the older zones apart (Debian's). --links adds those of a newer database to
the table there is, with no file of CLDR's."""

import pathlib
import re
import sys
import xml.etree.ElementTree as ElementTree

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build, parser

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


def database_links(path, names, zones):
    """The IANA database's links that CLDR does not list, by the name each
    zone has now: those to a zone with a Windows id."""
    links = {}
    for line in pathlib.Path(path).read_text(encoding="utf-8").splitlines():
        if line.startswith("L "):
            _, target, alias = line.split()
            links[alias] = target
    found = {}
    for alias, target in links.items():
        while target in links and target not in names and target not in zones:
            target = links[target]
        name = names.get(target, target)
        if alias not in names and alias not in zones and name in zones:
            found[alias] = name
    return found


def alias_lines(names):
    return "".join(f"{alias} {name}\n" for alias, name in sorted(names.items()) if alias != name)


def add_links(database):
    """The links of the database added to the aliases of the table written."""
    path = ROOT / "lib" / "Sable.Time" / "WindowsZoneTable.sb"
    before, table, between, aliases, after = path.read_text(encoding="utf-8").split('"""')
    names = dict(line.split() for line in aliases.splitlines() if line)
    zones = {zone for part in re.findall(r"\|\w+:([^|]*)", table) for zone in part.split()}
    links = database_links(database, names, zones)
    aliases = "\n\n" + alias_lines({**names, **links}) + "\n"
    version = pathlib.Path(database).read_text(encoding="utf-8").split()[2].split("-")[0]
    before = re.sub(r"(the IANA database )\S+", rf"\g<1>{version}", before)
    with open(path, "w", encoding="utf-8", newline="\n") as file:
        file.write('"""'.join([before, table, between, aliases, after]))
    print(f"wrote {path}: {len(links)} links more: {' '.join(sorted(links))}")


def write_table(data, database):
    names = preferred_names(data)
    lines = {}
    for windows, territory, zones in map_zones(data):
        ids = "".join(names.get(zone, zone) + " " for zone in zones)
        lines.setdefault(windows, []).append(f"{territory}:{ids}")
    table = "".join(f"{windows}|{'|'.join(parts)}|\n" for windows, parts in lines.items())
    zones = {names.get(zone, zone) for _, _, listed in map_zones(data) for zone in listed}
    aliases = alias_lines({**names, **database_links(database, names, zones)})
    # "# version 2025c", and "-rearguard" or the like after it.
    version = pathlib.Path(database).read_text(encoding="utf-8").split()[2].split("-")[0]
    text = f'''module Sable.Time

// Written by tools/conformance/time/run.py --table from CLDR 49's
// windowsZones.xml and timezone.xml (tools/conformance/time/fetch.py), and
// the links of the IANA database {version} that CLDR does not list: do not edit
// by hand.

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
    options = parser(__doc__)
    options.add_argument("data", nargs="?", type=pathlib.Path, help="the directory fetch.py filled")
    writes = options.add_mutually_exclusive_group()
    writes.add_argument("--table", metavar="<tzdata.zi>")
    writes.add_argument("--links", metavar="<tzdata.zi>")
    given = options.parse_args()
    data = given.data
    if (data is None) != (given.links is not None):
        options.error("--links takes no data" if data else "the data's directory is not given")
    if given.links is not None:
        add_links(given.links)
        return
    if given.table is not None:
        write_table(data, given.table)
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
