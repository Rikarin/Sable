#!/usr/bin/env python3
"""Downloads the OASIS XSLT 1.0 conformance suite into a directory, for
xslt-run.py.

    python3 -I tools/conformance/xml/xslt-fetch.py <data>

The archive (the OASIS XSLT/XPath Conformance TC's XSLT-testsuite-04.ZIP,
of 2004) is checked against its SHA-256, and its TESTS directory, the
catalog and the Lotus (Xalan) and Microsoft cases, is taken out into
<data>/TESTS; nothing in it is run. An archive already there is not
fetched again."""

import hashlib
import pathlib
import sys
import urllib.request
import zipfile

SOURCE = "https://www.oasis-open.org/committees/download.php/12171/XSLT-testsuite-04.ZIP"
DIGEST = "66750e63994c3a07252d8a6555e82e5ce5127d1942005bcc8314c7d736bd7bd5"


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    data = pathlib.Path(sys.argv[1]).resolve()
    data.mkdir(parents=True, exist_ok=True)
    archive = data / "XSLT-testsuite-04.ZIP"
    if not archive.exists():
        with urllib.request.urlopen(SOURCE, timeout=300) as response:
            archive.write_bytes(response.read())
    found = hashlib.sha256(archive.read_bytes()).hexdigest()
    if found != DIGEST:
        archive.unlink()
        sys.exit(f"{SOURCE}: SHA-256 {found}, not {DIGEST}")
    count = 0
    with zipfile.ZipFile(archive) as unpacked:
        for member in unpacked.infolist():
            name = member.filename.replace("\\", "/")
            parts = [part for part in name.split("/") if part]
            if member.is_dir() or len(parts) < 2 or parts[:2] != ["testsuite", "TESTS"] or any(part in ("..", ".") for part in parts) or ":" in name:
                continue
            parts = parts[1:]
            target = data.joinpath(*parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(unpacked.read(member))
            count += 1
    print(f"{count} files in {data / 'TESTS'}")


main()
