#!/usr/bin/env python3
"""Downloads JSONTestSuite's test_parsing into a directory, for run.py.

    python3 -I tools/conformance/json/fetch.py <data>

The archive of the pinned commit is checked against its SHA-256 and only the
documents of test_parsing are taken out, as <data>/test_parsing/<name>.json;
nothing in it is run. An archive already there is not fetched again."""

import argparse
import pathlib
import sys
import tarfile

sys.path.append(str(pathlib.Path(__file__).resolve().parents[2]))
import fetching  # noqa: E402

COMMIT = "1ef36fa01286573e846ac449e8683f8833c5b26a"
SOURCE = f"https://codeload.github.com/nst/JSONTestSuite/tar.gz/{COMMIT}"
DIGEST = "32ab2fb37cc26679dbd9164dbb7053bcef10134643d53cb0cef45de7680dcdcc"


def main():
    arguments = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    arguments.add_argument("data", type=pathlib.Path, help="the directory the files go into")
    data = arguments.parse_args().data
    archive = data / f"JSONTestSuite-{COMMIT}.tar.gz"
    fetching.fetch(SOURCE, DIGEST, archive, timeout=300)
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


if __name__ == "__main__":
    main()
