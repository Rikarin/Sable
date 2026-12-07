#!/usr/bin/env python3
"""Downloads the SuiteSparse matrices the suite solves into a directory.

    python3 -I tools/conformance/sparse/fetch.py <data>

Each archive (matrices.py names them) is checked against its SHA-256 and only
its <name>/<name>.mtx is taken out, as <data>/<group>_<name>.mtx; nothing in
it is run. An archive already there is not fetched again."""

import hashlib
import pathlib
import sys
import tarfile
import urllib.request

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
from matrices import MATRICES


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    data = pathlib.Path(sys.argv[1])
    data.mkdir(parents=True, exist_ok=True)
    for path, (digest, *_) in MATRICES.items():
        group, name = path.split("/")
        archive = data / f"{group}_{name}.tar.gz"
        if not archive.exists():
            with urllib.request.urlopen(f"https://sparse.tamu.edu/MM/{path}.tar.gz", timeout=120) as response:
                archive.write_bytes(response.read())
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


main()
