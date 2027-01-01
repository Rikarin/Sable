#!/usr/bin/env python3
"""Downloads CLDR's table of Windows time zone ids into a directory.

    python3 -I tools/conformance/time/fetch.py <data>

From CLDR 49 (https://github.com/unicode-org/cldr, tag release-49):
common/supplemental/windowsZones.xml, each Windows id's IANA zones by
territory, and common/bcp47/timezone.xml, each zone's aliases. Each is
checked against its SHA-256; nothing in them is run. A file already there is
not fetched again."""

import argparse
import pathlib
import sys

sys.path.append(str(pathlib.Path(__file__).resolve().parents[2]))
import fetching  # noqa: E402

RELEASE = "release-49"
FILES = {
    "common/supplemental/windowsZones.xml": "5f902f94106a396cb7774f0b0e1ca4dfecb686494045350c0b4935d378e3913b",
    "common/bcp47/timezone.xml": "1f63924aba623465ad487bc3452bdc269f01fa787477610f8f526e9ad25efcae",
}


def main():
    arguments = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    arguments.add_argument("data", type=pathlib.Path, help="the directory the files go into")
    data = arguments.parse_args().data
    for path, digest in FILES.items():
        fetching.fetch(f"https://raw.githubusercontent.com/unicode-org/cldr/{RELEASE}/{path}", digest, data / path.split("/")[-1])
    print(f"CLDR {RELEASE}'s windowsZones.xml and timezone.xml are in {data}")


if __name__ == "__main__":
    main()
