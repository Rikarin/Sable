#!/usr/bin/env python3
"""Downloads CLDR's table of Windows time zone ids into a directory.

    python3 -I tools/conformance/time/fetch.py <data>

From CLDR 49 (https://github.com/unicode-org/cldr, tag release-49):
common/supplemental/windowsZones.xml, each Windows id's IANA zones by
territory, and common/bcp47/timezone.xml, each zone's aliases. Each is
checked against its SHA-256; nothing in them is run. A file already there is
not fetched again."""

import hashlib
import pathlib
import sys
import urllib.request

RELEASE = "release-49"
FILES = {
    "common/supplemental/windowsZones.xml": "5f902f94106a396cb7774f0b0e1ca4dfecb686494045350c0b4935d378e3913b",
    "common/bcp47/timezone.xml": "1f63924aba623465ad487bc3452bdc269f01fa787477610f8f526e9ad25efcae",
}


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    data = pathlib.Path(sys.argv[1])
    data.mkdir(parents=True, exist_ok=True)
    for path, digest in FILES.items():
        target = data / path.split("/")[-1]
        if not target.exists():
            url = f"https://raw.githubusercontent.com/unicode-org/cldr/{RELEASE}/{path}"
            with urllib.request.urlopen(url, timeout=120) as response:
                body = response.read()
            if hashlib.sha256(body).hexdigest() != digest:
                sys.exit(f"{url} is not the file this script was written for (SHA-256 {digest})")
            target.write_bytes(body)
        elif hashlib.sha256(target.read_bytes()).hexdigest() != digest:
            sys.exit(f"{target} is not the file this script was written for (SHA-256 {digest})")
    print(f"CLDR {RELEASE}'s windowsZones.xml and timezone.xml are in {data}")


if __name__ == "__main__":
    main()
