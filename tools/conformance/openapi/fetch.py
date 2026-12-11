#!/usr/bin/env python3
"""Downloads the OpenAPI 3.1 schemas Sable.Web's documents are validated
against, and the JSON Schema meta-schemas they refer to, into a directory.

    python3 -I tools/conformance/openapi/fetch.py <data>

Each file is checked against its SHA-256 and kept as <data>/<name>.json; a
file already there is checked, not fetched again. Nothing is run."""

import hashlib
import pathlib
import sys
import urllib.request

# name: (URL, SHA-256)
FILES = {
    "schema": ("https://spec.openapis.org/oas/3.1/schema/2025-09-15", "d0a3955182364c7b5fdebfd0583ecad259a870b4a2fe86a1b0fe8785f8224fed"),
    "schema-base": ("https://spec.openapis.org/oas/3.1/schema-base/2025-09-15", "740186b45574c93647b1ca6184a96310efd384fbeed16bebd07f572eedfbddd4"),
    "dialect": ("https://spec.openapis.org/oas/3.1/dialect/2024-11-10", "647f32dfff64949d5020a28ecd1af4ffeffb1e9c695f861a52255a8004e07460"),
    "meta": ("https://spec.openapis.org/oas/3.1/meta/2024-11-10", "80706a9a404affedbf84ac4dc1328c9ce0d2a00804cdfc4d95c0ddd0053121dd"),
    "json-schema": ("https://json-schema.org/draft/2020-12/schema", "41da76f5afb7ce062d248f762463a92f7ca47e4e0f905b224ba6afeef91ded0f"),
    "json-schema-core": ("https://json-schema.org/draft/2020-12/meta/core", "21f79d143fab1f180245c331e5657057045b36794d41fe151e6e4fed65035299"),
    "json-schema-applicator": ("https://json-schema.org/draft/2020-12/meta/applicator", "bf273b26f9f735b93ece78f2b61b36676e1d122ce78ab37ad5a2e45dfa1ca2b1"),
    "json-schema-unevaluated": ("https://json-schema.org/draft/2020-12/meta/unevaluated", "fc99f32188da41689a9382af174dd42e8b255e4374965c157b8286556b4ab2bc"),
    "json-schema-validation": ("https://json-schema.org/draft/2020-12/meta/validation", "e921c5b79264d3689af01c1af1ffdf692e09f1c45df90a0f08eb7288c9acdeab"),
    "json-schema-meta-data": ("https://json-schema.org/draft/2020-12/meta/meta-data", "c664d438a84d58889c8edecd248ce2f945a4bc0e3b087323b11303dc136abfbe"),
    "json-schema-format-annotation": ("https://json-schema.org/draft/2020-12/meta/format-annotation", "5c79404f831dd905c0f40fefac7c6f3e51bf3729b4a876a5c2020178d97f3bcc"),
    "json-schema-content": ("https://json-schema.org/draft/2020-12/meta/content", "a10456605b2b5bb12a1b4dcfc0300f02f54d3e8bb3646bed7724583866627682"),
}


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    data = pathlib.Path(sys.argv[1])
    data.mkdir(parents=True, exist_ok=True)
    for name, (url, digest) in FILES.items():
        path = data / f"{name}.json"
        if not path.exists():
            request = urllib.request.Request(url, headers={"User-Agent": "sable-conformance"})
            with urllib.request.urlopen(request, timeout=60) as response:
                path.write_bytes(response.read())
        found = hashlib.sha256(path.read_bytes()).hexdigest()
        if found != digest:
            path.unlink()
            sys.exit(f"{url}: SHA-256 {found}, not {digest}")
        print(f"{name}: ok")


main()
