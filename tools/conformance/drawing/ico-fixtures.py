#!/usr/bin/env python3
"""Makes tests/lib/Sable.Drawing/images/ico-sips.png, a picture of 32 by 32
with alpha written here, and ico-sips.ico, macOS's `sips` icon of it, which
IcoTests reads and compares with the PNG.

    python3 -I tools/conformance/drawing/ico-fixtures.py

It needs macOS's sips (macOS 27.2, when it was run)."""

import argparse
import pathlib
import subprocess
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import png  # noqa: E402

ROOT = pathlib.Path(__file__).resolve().parents[3]
IMAGES = ROOT / "tests/lib/Sable.Drawing/images"
SIZE = 32


def main():
    argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter).parse_args()
    pixels = [(x * 8, y * 8, (x * y) & 255, 255 if (x + y) % 5 else 0) for y in range(SIZE) for x in range(SIZE)]
    (IMAGES / "ico-sips.png").write_bytes(png.encoded(SIZE, SIZE, pixels, level=6))
    subprocess.run(["sips", "-s", "format", "ico", str(IMAGES / "ico-sips.png"), "--out", str(IMAGES / "ico-sips.ico")], check=True, stdout=subprocess.DEVNULL)


if __name__ == "__main__":
    sys.exit(main())
