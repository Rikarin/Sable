#!/usr/bin/env python3
"""Downloads the SuiteSparse matrices the suite solves into a directory.

    python3 -I tools/conformance/sparse/fetch.py <data>

Each archive (matrices.py names them) is checked against its SHA-256 and only
its <name>/<name>.mtx is taken out, as <data>/<group>_<name>.mtx; nothing in
it is run. An archive already there is not fetched again.

Exits with 1 where an archive is not what matrices.py says, and with 75 where
one could not be had, refused or not reached, so that nothing was checked:
said as an error of its own in a workflow's run.

https://sparse.tamu.edu sends the archives on to a bucket behind Cloudflare,
which answers urllib's own name, "Python-urllib/3.13", with 403 and others,
curl's among them, with the file (#1138). The collection is there to be
fetched by programs (https://sparse.tamu.edu/interfaces), so this says what it
is, and does not say that it is a browser. Were that refused too, ask the
collection's authors, and do not try other names."""

import argparse
import hashlib
import http.client
import os
import pathlib
import sys
import tarfile
import time
import urllib.error
import urllib.request

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
from matrices import MATRICES

AGENT = "sparse-matrices-fetch/1.0"
NOT_FETCHED = 75


def not_fetched(path, why):
    """Ends the program: there is no archive to check anything with."""
    text = f"{path} was not downloaded, so nothing was checked: {why}"
    if os.environ.get("GITHUB_ACTIONS") == "true":
        print(f"::error title=The matrices could not be downloaded::{text}")
    if summary := os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(summary, "a", encoding="utf-8", newline="") as file:
            file.write(f"**No check was run.** {text}\n")
    print(text, file=sys.stderr)
    sys.exit(NOT_FETCHED)


def fetch(path, base="https://sparse.tamu.edu/MM/", pause=5):
    """An archive's bytes. A server's own fault and a connection's are tried
    three times; a refusal is taken at its word."""
    request = urllib.request.Request(f"{base}{path}.tar.gz", headers={"User-Agent": AGENT})
    for turn in range(3):
        if turn:
            time.sleep(pause * turn)
        try:
            with urllib.request.urlopen(request, timeout=120) as response:
                return response.read()
        except urllib.error.HTTPError as error:
            why = f"{error.url} answered {error.code} {error.reason}"
            if error.code < 500:
                break
        except (OSError, http.client.HTTPException) as error:
            why = f"{type(error).__name__}: {error}"
    not_fetched(path, why)


def main():
    arguments = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    arguments.add_argument("data", type=pathlib.Path, help="the directory the files go into")
    data = arguments.parse_args().data
    data.mkdir(parents=True, exist_ok=True)
    for path, (digest, *_) in MATRICES.items():
        group, name = path.split("/")
        archive = data / f"{group}_{name}.tar.gz"
        if not archive.exists():
            archive.write_bytes(fetch(path))
        found = hashlib.sha256(archive.read_bytes()).hexdigest()
        if found != digest:
            archive.unlink()
            sys.exit(f"{path}: SHA-256 {found}, not {digest}")
        with tarfile.open(archive, "r:gz") as tar:
            member = tar.getmember(f"{name}/{name}.mtx")
            if not member.isfile():
                sys.exit(f"{path}: {member.name} is not a file")
            (data / f"{group}_{name}.mtx").write_bytes(tar.extractfile(member).read())
        print(f"{path}: ok")


if __name__ == "__main__":
    main()
