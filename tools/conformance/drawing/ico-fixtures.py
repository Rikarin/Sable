#!/usr/bin/env python3
"""Makes tests/lib/Sable.Drawing/images/ico-sips.png, a picture of 32 by 32
with alpha written here, and ico-sips.ico, macOS's `sips` icon of it, which
IcoTests reads and compares with the PNG.

    python3 -I tools/conformance/drawing/ico-fixtures.py

It needs macOS's sips (macOS 27.2, when it was run)."""

import argparse
import pathlib
import struct
import subprocess
import sys
import zlib

ROOT = pathlib.Path(__file__).resolve().parents[3]
IMAGES = ROOT / "tests/lib/Sable.Drawing/images"
SIZE = 32


def chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))


def main():
    argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter).parse_args()
    rows = b""
    for y in range(SIZE):
        rows += b"\0" + b"".join(bytes([x * 8, y * 8, (x * y) & 255, 255 if (x + y) % 5 else 0]) for x in range(SIZE))
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", SIZE, SIZE, 8, 6, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")
    (IMAGES / "ico-sips.png").write_bytes(png)
    subprocess.run(["sips", "-s", "format", "ico", str(IMAGES / "ico-sips.png"), "--out", str(IMAGES / "ico-sips.ico")], check=True, stdout=subprocess.DEVNULL)


if __name__ == "__main__":
    sys.exit(main())
