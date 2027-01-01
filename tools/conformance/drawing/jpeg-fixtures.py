#!/usr/bin/env python3
"""Makes the small JPEGs of tests/lib/Sable.Drawing/images/ and what
libjpeg-turbo decodes them to.

    python3 -I tools/conformance/drawing/jpeg-fixtures.py
    python3 -I tools/conformance/drawing/jpeg-fixtures.py --samples

It needs libjpeg-turbo's cjpeg and djpeg on PATH (they were 3.2.1 when the
files were made), and, for jpeg-cmyk.jpg alone, Pillow, as cjpeg reads no
CMYK. The image is drawn here, 37 by 23 so that no MCU is whole at the right
and the bottom: a gradient, noise and hard edges. Each JPEG is written as
cjpeg makes it with the options below, and its pixels as `djpeg -dct int
-ppm` decodes them, beside it as .ppm: that is what CodecTests compares
with, and the baseline ones are what JpegEncoderTests expects Jpeg.encode
to write of the same picture, byte for byte. jpeg-exif6.jpg is jpeg-420.jpg with an APP1 of EXIF saying
orientation 6, and jpeg-icc.jpg with an ICC profile of two APP2 chunks.

The .pam files are the samples Jpeg.decodeSamples gives, as the libjpeg-turbo
in Pillow decodes them (Pillow 12.3.0 with libjpeg-turbo 3.1.4.1 when they
were made): with the color space of the file and of the output the same, so
that nothing is converted (-raw), or with YCbCr made RGB and YCCK CMYK.
jpeg-ycck.jpg is a CMYK JPEG of Pillow's, subsampled, whose Adobe marker says
the transform 2. --samples makes these alone, which needs no cjpeg.

--reduced writes no file, and prints what JpegTests expects of the images
made at an eighth, a quarter and a half: the CRC-32 of the RGB pixels that
the libjpeg-turbo in Pillow (as above) makes with scale_denom 8, 4 and 2."""

import argparse
import pathlib
import shutil
import struct
import subprocess
import sys
import tempfile
import zlib

ROOT = pathlib.Path(__file__).resolve().parents[3]
IMAGES = ROOT / "tests/lib/Sable.Drawing/images"
WIDTH, HEIGHT = 37, 23

VARIANTS = {
    "444": ["-sample", "1x1"],
    "422": ["-sample", "2x1"],
    "440": ["-sample", "1x2"],
    "420": ["-sample", "2x2"],
    "411": ["-sample", "4x1"],
    "gray": ["-grayscale"],
    "rgb": ["-rgb"],
    "restart": ["-sample", "2x2", "-restart", "1"],
    "scans": ["-sample", "2x2", "-scans", "SCANS"],
    "progressive": ["-progressive"],
    "progressive-bits": ["-sample", "2x2", "-scans", "BITS"],
    "progressive-restart": ["-progressive", "-restart", "2B"],
    "progressive-gray": ["-grayscale", "-scans", "BITS-GRAY", "-restart", "1"],
    "arithmetic": ["-arithmetic"],
    "q1": ["-baseline", "-quality", "1", "-sample", "1x1"],
    "q100": ["-quality", "100", "-sample", "2x2"],
    "optimized": ["-optimize", "-quality", "90", "-sample", "2x2", "-restart", "2B"],
    "optimized-gray": ["-grayscale", "-optimize", "-quality", "50"],
}


# Scan scripts of successive approximation: DC first and refined, AC of
# bands first and refined down to their last bit.
BITS = """0 1 2: 0 0 0 2;
0: 1 5 0 3;
1: 1 63 0 1;
2: 1 63 0 1;
0: 6 63 0 2;
0 1 2: 0 0 2 1;
0: 1 5 3 2;
0: 1 5 2 1;
0: 6 63 2 1;
0 1 2: 0 0 1 0;
1: 1 63 1 0;
0: 1 63 1 0;
2: 1 63 1 0;
"""
BITS_GRAY = """0: 0 0 0 1;
0: 1 2 0 4;
0: 3 63 0 2;
0: 1 2 4 3;
0: 1 2 3 2;
0: 1 2 2 1;
0: 3 63 2 1;
0: 0 0 1 0;
0: 1 63 1 0;
"""


def picture():
    state = 1
    rows = bytearray()
    for y in range(HEIGHT):
        for x in range(WIDTH):
            state = (state * 1103515245 + 12345) & 0xFFFFFFFF
            noise = state >> 24
            if y < 8:
                rows += bytes((x * 7 & 255, y * 11 & 255, 200 - x * 3))
            elif y < 16:
                rows += bytes((noise, noise // 2, 255 - noise))
            else:
                rows += bytes((255, 0, 0) if (x // 4 + y // 4) % 2 else (0, 0, 255))
    return b"P6\n%d %d\n255\n" % (WIDTH, HEIGHT) + bytes(rows)


def segment(marker, body):
    return bytes((0xFF, marker)) + struct.pack(">H", len(body) + 2) + body


def exif(orientation):
    """An APP1 of EXIF, big-endian, whose first IFD has the orientation."""
    tiff = b"MM\x00\x2a" + struct.pack(">I", 8) + struct.pack(">H", 1)
    tiff += struct.pack(">HHI", 0x0112, 3, 1) + struct.pack(">HH", orientation, 0) + struct.pack(">I", 0)
    return segment(0xE1, b"Exif\x00\x00" + tiff)


def icc(profile):
    """The profile in two APP2 chunks."""
    half = len(profile) // 2
    parts = [profile[:half], profile[half:]]
    return b"".join(segment(0xE2, b"ICC_PROFILE\x00" + bytes((i + 1, len(parts))) + p) for i, p in enumerate(parts))


def samples(name, jpeg_space, output_space, out):
    """The JPEG's samples as libjpeg gives them, told which color space the
    file is in and which to give, as a PAM."""
    from PIL import Image
    with Image.open(IMAGES / f"{name}.jpg") as im:
        depth = len(im.getbands())
        # The raw mode is libjpeg's out_color_space, and its companion the
        # jpeg_color_space it is told instead of guessing.
        codec, extents, offset, _ = im.tile[0]
        im.tile = [(codec, extents, offset, (output_space, jpeg_space))]
        data = im.tobytes()
        header = f"P7\nWIDTH {im.width}\nHEIGHT {im.height}\nDEPTH {depth}\nMAXVAL 255\nTUPLTYPE {output_space}\nENDHDR\n"
        assert len(data) == im.width * im.height * depth
        (IMAGES / f"{out}.pam").write_bytes(header.encode() + data)


def make_samples(scratch):
    from PIL import Image
    source = scratch / "source.ppm"
    source.write_bytes(picture())
    made = scratch / "cmyk.jpg"
    Image.open(source).convert("CMYK").save(made, quality=90, subsampling="4:2:0")
    data = made.read_bytes()
    at = data.index(b"\xff\xee\x00\x0eAdobe") + 15
    (IMAGES / "jpeg-ycck.jpg").write_bytes(data[:at] + b"\x02" + data[at + 1:])
    samples("jpeg-cmyk", "CMYK", "CMYK", "jpeg-cmyk-raw")
    samples("jpeg-ycck", "CMYK", "CMYK", "jpeg-ycck-raw")
    samples("jpeg-ycck", "YCbCrK", "CMYK", "jpeg-ycck")
    samples("jpeg-420", "RGB", "RGB", "jpeg-420-raw")
    samples("jpeg-rgb", "YCbCr", "RGB", "jpeg-rgb-converted")


def reduced():
    from PIL import Image

    for name in VARIANTS:
        if name != "arithmetic":
            sums = []
            for denominator in (8, 4, 2):
                with Image.open(IMAGES / f"jpeg-{name}.jpg") as img:
                    img.draft("RGB", (WIDTH // denominator, HEIGHT // denominator))
                    assert img.size == (-(-WIDTH // denominator), -(-HEIGHT // denominator))
                    sums.append(f"0x{zlib.crc32(img.convert('RGB').tobytes()):08X}")
            print(f'    ("{name}", [{", ".join(sums)}]),')


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    alone = parser.add_mutually_exclusive_group()
    alone.add_argument("--samples", action="store_true", help="make the .pam files alone")
    alone.add_argument("--reduced", action="store_true", help="write no file, and print what JpegTests expects")
    options = parser.parse_args()
    if options.reduced:
        reduced()
        return

    if options.samples:
        with tempfile.TemporaryDirectory() as scratch:
            make_samples(pathlib.Path(scratch))
        return
    for tool in ("cjpeg", "djpeg"):
        if shutil.which(tool) is None:
            sys.exit(f"{tool} is not on PATH")
    with tempfile.TemporaryDirectory() as scratch:
        scratch = pathlib.Path(scratch)
        source = scratch / "source.ppm"
        source.write_bytes(picture())
        (scratch / "scans.txt").write_text("0;\n1;\n2;\n", encoding="utf-8", newline="\n")
        (scratch / "bits.txt").write_text(BITS, encoding="utf-8", newline="\n")
        (scratch / "bits-gray.txt").write_text(BITS_GRAY, encoding="utf-8", newline="\n")
        scripts = {"SCANS": scratch / "scans.txt", "BITS": scratch / "bits.txt", "BITS-GRAY": scratch / "bits-gray.txt"}
        made = {}
        for name, options in VARIANTS.items():
            options = [str(scripts.get(o, o)) for o in options]
            out = IMAGES / f"jpeg-{name}.jpg"
            subprocess.run(["cjpeg", *options, "-outfile", str(out), str(source)], check=True)
            made[name] = out
        base = made["420"].read_bytes()
        (IMAGES / "jpeg-exif6.jpg").write_bytes(base[:2] + exif(6) + base[2:])
        (IMAGES / "jpeg-icc.jpg").write_bytes(base[:2] + icc(bytes(range(256)) * 3) + base[2:])
        try:
            from PIL import Image
            Image.open(source).convert("CMYK").save(IMAGES / "jpeg-cmyk.jpg", quality=90)
            made["cmyk"] = IMAGES / "jpeg-cmyk.jpg"
        except ImportError:
            print("no Pillow: jpeg-cmyk.jpg and the .pam files are left as they are")
        for name, path in made.items():
            if name == "arithmetic":
                continue
            subprocess.run(["djpeg", "-dct", "int", "-ppm", "-outfile", str(path.with_suffix(".ppm")), str(path)], check=True)
        if "cmyk" in made:
            make_samples(scratch)


if __name__ == "__main__":
    main()
