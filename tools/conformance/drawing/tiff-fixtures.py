#!/usr/bin/env python3
"""Makes the small TIFFs of tests/lib/Sable.Drawing/images/ that TiffTests
reads: each of a picture of 19 by 13 whose pixels TiffTests works out
again, written uncompressed here and copied by libtiff's tiffcp into each
of the other compressions and layouts.

    python3 -I tools/conformance/drawing/tiff-fixtures.py

It needs tiffcp on PATH (libtiff 4.7.2, Homebrew, macOS, when it was run).

    python3 -I tools/conformance/drawing/tiff-fixtures.py --pillow

makes instead those that Pillow writes with its libtiff (Pillow 12.3.0 with
libtiff 4.7.1 when it was run)."""

import argparse
import pathlib
import struct
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[3]
IMAGES = ROOT / "tests/lib/Sable.Drawing/images"
WIDTH, HEIGHT = 19, 13


def rgb(x, y):
    """The picture, as TiffTests' rgb works it out."""
    return ((x * 13 + y * 7) & 255, (x * y * 3) & 255, ((x ^ y) * 9) & 255)


def write(path, bits, photometric, samples, extra=None, color_map=None):
    """An uncompressed, little-endian TIFF of one strip: `samples` gives
    each pixel's samples."""
    data = bytearray()
    for y in range(HEIGHT):
        row = []
        for x in range(WIDTH):
            row += samples(x, y)
        if bits == 16:
            data += struct.pack(f"<{len(row)}H", *row)
        elif bits == 8:
            data += bytes(row)
        else:
            # Packed, the high bits first, each row to a byte.
            packed, acc, held = bytearray(), 0, 0
            for v in row:
                acc = acc << bits | v
                held += bits
                if held == 8:
                    packed.append(acc)
                    acc, held = 0, 0
            if held:
                packed.append(acc << (8 - held))
            data += packed
    count = len(samples(0, 0))
    tags = [(256, 3, [WIDTH]), (257, 3, [HEIGHT]), (258, 3, [bits] * count), (259, 3, [1]), (262, 3, [photometric]),
            (273, 4, [0]), (277, 3, [count]), (278, 3, [HEIGHT]), (279, 4, [len(data)]), (284, 3, [1])]
    if color_map is not None:
        tags.append((320, 3, color_map))
    if extra is not None:
        tags.append((338, 3, [extra]))
    out = bytearray(b"II*\0" + struct.pack("<I", 8 + len(data)) + data)
    ifd = len(out)
    later = ifd + 2 + 12 * len(tags) + 4
    tail = bytearray()
    out += struct.pack("<H", len(tags))
    for tag, kind, values in tags:
        size = 2 if kind == 3 else 4
        if tag == 273:
            values = [8]
        packed = struct.pack(f"<{len(values)}{'H' if kind == 3 else 'I'}", *values)
        if len(packed) <= 4:
            out += struct.pack("<HHI", tag, kind, len(values)) + packed.ljust(4, b"\0")
        else:
            out += struct.pack("<HHII", tag, kind, len(values), later + len(tail))
            tail += packed
    out += b"\0\0\0\0" + tail
    path.write_bytes(out)


def ink(x, y):
    """Whether the faxes' picture is black there, as TiffTests' ink works it
    out: runs of 1 to 2,600 pixels, of three rows each two pixels apart."""
    run = 1 + (y // 3) ** 2 * 60
    return (x + y % 3 * 2) // run % 2 == 1


def pillow():
    from PIL import Image

    fax = Image.new("1", (2600, 24))
    fax.putdata([0 if ink(x, y) else 255 for y in range(24) for x in range(2600)])
    # T4Options 1 is two-dimensional, 4 end-of-line codes that end a byte.
    for name, compression, tags in (
        ("rle", "tiff_ccitt", {}),
        ("g3", "group3", {}),
        ("g3-2d", "group3", {292: 5, 278: 24}),
        ("g4", "group4", {278: 10}),
    ):
        path = IMAGES / f"tiff-fax-{name}.tif"
        fax.save(path, compression=compression, tiffinfo={262: 0, **tags})
        print(path.name, path.stat().st_size)
    # Heights of 32-bit floats, with the floating-point predictor.
    heights = Image.new("F", (19, 13))
    heights.putdata([x * 100.25 - y * 1000.5 for y in range(13) for x in range(19)])
    path = IMAGES / "tiff-float32-lzw-predictor.tif"
    heights.save(path, compression="tiff_lzw", tiffinfo={317: 3})
    print(path.name, path.stat().st_size)
    # JPEG of YCbCr, chroma halved each way, in strips of 16 rows whose tables
    # are the page's.
    slope = Image.new("RGB", (60, 40))
    slope.putdata([(x * 4, y * 6, 255 - x * 2 - y * 3) for y in range(40) for x in range(60)])
    path = IMAGES / "tiff-jpeg-ycbcr.tif"
    slope.save(path, compression="jpeg", quality=95, tiffinfo={278: 16})
    print(path.name, path.stat().st_size)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--pillow", action="store_true", help="make those that Pillow writes")
    if parser.parse_args().pillow:
        pillow()
        return
    with tempfile.TemporaryDirectory() as directory:
        scratch = pathlib.Path(directory)
        bases = {
            "rgb8": (8, 2, lambda x, y: list(rgb(x, y))),
            "rgba8": (8, 2, lambda x, y: list(rgb(x, y)) + [(x * 20) & 255], 2),
            "rgb16": (16, 2, lambda x, y: [c * 256 + x for c in rgb(x, y)]),
            "gray8": (8, 1, lambda x, y: [rgb(x, y)[0]]),
            "gray16": (16, 1, lambda x, y: [rgb(x, y)[0] * 251]),
            "white1": (1, 0, lambda x, y: [(x + y) % 3 == 0]),
            "gray2": (2, 1, lambda x, y: [(x + y) % 4]),
            "palette4": (4, 3, lambda x, y: [(x + 2 * y) % 16]),
            "cmyk8": (8, 5, lambda x, y: list(rgb(x, y)) + [(y * 19) & 255]),
        }
        palette = [i * 4000 for i in range(16)] + [65535 - i * 4000 for i in range(16)] + [(i * 9000) & 0xFFFF for i in range(16)]
        for name, base in bases.items():
            bits, photometric, samples = base[:3]
            write(scratch / f"{name}.tif", bits, photometric, samples, base[3] if len(base) > 3 else None, palette if photometric == 3 else None)
        copies = [
            ("rgb8", "tiff-rgb8.tif", []),
            ("rgb8", "tiff-rgb8-lzw-predictor-tiles-be.tif", ["-c", "lzw:2", "-t", "-w", "16", "-l", "16", "-B"]),
            ("rgb8", "tiff-rgb8-packbits-planar.tif", ["-c", "packbits", "-p", "separate", "-r", "5"]),
            ("rgb8", "tiff-rgb8-deflate.tif", ["-c", "zip", "-r", "4"]),
            ("rgba8", "tiff-rgba8-lzw.tif", ["-c", "lzw"]),
            ("rgb16", "tiff-rgb16-deflate-predictor-be.tif", ["-c", "zip:2", "-B"]),
            ("gray8", "tiff-gray8-lzw-tiles.tif", ["-c", "lzw", "-t", "-w", "16", "-l", "16"]),
            ("gray16", "tiff-gray16.tif", []),
            ("white1", "tiff-white1-packbits.tif", ["-c", "packbits"]),
            ("gray2", "tiff-gray2.tif", []),
            ("palette4", "tiff-palette4-lzw.tif", ["-c", "lzw"]),
            ("cmyk8", "tiff-cmyk8-deflate.tif", ["-c", "zip"]),
        ]
        for base, name, options in copies:
            subprocess.run(["tiffcp", *options, str(scratch / f"{base}.tif"), str(IMAGES / name)], check=True)
            print(name, (IMAGES / name).stat().st_size)
        # Two pages, of the gray and the color picture.
        subprocess.run(["tiffcp", "-c", "zip", str(scratch / "gray8.tif"), str(scratch / "rgb8.tif"), str(IMAGES / "tiff-pages.tif")], check=True)


if __name__ == "__main__":
    sys.exit(main())
