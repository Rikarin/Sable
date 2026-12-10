#!/usr/bin/env python3
"""Downloads JSONTestSuite's test_parsing into a directory, for run.py.

    python3 -I tools/conformance/json/fetch.py <data>

The archive of the pinned commit is checked against its SHA-256 and only the
documents of test_parsing are taken out, as <data>/test_parsing/<name>.json;
nothing in it is run. An archive already there is not fetched again."""

import hashlib
import pathlib
import sys
import tarfile
import urllib.request

COMMIT = "1ef36fa01286573e846ac449e8683f8833c5b26a"
SOURCE = f"https://codeload.github.com/nst/JSONTestSuite/tar.gz/{COMMIT}"
DIGEST = "32ab2fb37cc26679dbd9164dbb7053bcef10134643d53cb0cef45de7680dcdcc"


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    data = pathlib.Path(sys.argv[1])
    data.mkdir(parents=True, exist_ok=True)
    archive = data / f"JSONTestSuite-{COMMIT}.tar.gz"
    if not archive.exists():
        with urllib.request.urlopen(SOURCE, timeout=300) as response:
            archive.write_bytes(response.read())
    found = hashlib.sha256(archive.read_bytes()).hexdigest()
    if found != DIGEST:
        archive.unlink()
        sys.exit(f"{SOURCE}: SHA-256 {found}, not {DIGEST}")
    out = data / "test_parsing"
    out.mkdir(exist_ok=True)
    count = 0
    with tarfile.open(archive, "r:gz") as tar:
        for member in tar.getmembers():
            parts = member.name.split("/")
            if len(parts) == 3 and parts[1] == "test_parsing" and parts[2].endswith(".json") and member.isfile():
                (out / parts[2]).write_bytes(tar.extractfile(member).read())
                count += 1
    print(f"{count} documents in {out}")


main()
