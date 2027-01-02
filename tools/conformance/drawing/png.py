"""PNG, read and written by the scripts beside this one, apart from Sable's
code: a reader of every color type, bit depth and interlacing, written from
the specification on Python's zlib, and a writer of 8-bit RGBA. Nothing is
done with gamma or color profiles."""

import struct
import zlib

SIGNATURE = b"\x89PNG\r\n\x1a\n"
ADAM7 = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
CHANNELS = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}


def paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    return a if pa <= pb and pa <= pc else (b if pb <= pc else c)


def chunks_of(data):
    """The chunks, each its kind and its data, in order."""
    at = 8
    found = []
    while at < len(data):
        length, kind = struct.unpack(">I4s", data[at:at + 8])
        found.append((kind, data[at + 8:at + 8 + length]))
        at += 12 + length
        if kind == b"IEND":
            break
    return found


def parts(data):
    """The image's width, height and chunks by their kinds, the first of each,
    but for IDAT's, whose data is joined."""
    chunks = {}
    idat = b""
    for kind, body in chunks_of(data):
        if kind == b"IDAT":
            idat += body
        else:
            chunks.setdefault(kind, body)
    width, height, _, _, _, _, _ = struct.unpack(">IIBBBBB", chunks[b"IHDR"])
    return width, height, chunks, idat


def reference(data):
    """The image's width, height and 16-bit RGBA pixels, big-endian."""
    width, height, chunks, idat = parts(data)
    return width, height, b"".join(struct.pack(">4H", *p) for p in raster(chunks, width, height, idat))


def decoded(data):
    """The image's width, height and straight 8-bit RGBA pixels, a tuple each:
    of a sample of 16 bits, the high byte."""
    width, height, chunks, idat = parts(data)
    return width, height, [tuple(v >> 8 for v in p) for p in raster(chunks, width, height, idat)]


def raster(chunks, width, height, idat):
    """The pixels, 16-bit RGBA, of an image of the size, the IHDR's depth and
    color type and the palette and key of the chunks, whose data is idat."""
    _, _, depth, color, _, _, interlace = struct.unpack(">IIBBBBB", chunks[b"IHDR"])
    channels = CHANNELS[color]
    bits = channels * depth
    stride = max(1, bits // 8)
    raw = zlib.decompress(idat)
    palette = chunks.get(b"PLTE", b"")
    trns = chunks.get(b"tRNS", b"")
    alphas = list(trns) if color == 3 else []
    key = struct.unpack(">%dH" % (len(trns) // 2), trns) if color in (0, 2) and trns else None
    top = (1 << depth) - 1
    out = [None] * (width * height)
    pos = 0
    for x0, y0, dx, dy in (ADAM7 if interlace else [(0, 0, 1, 1)]):
        w = (width - x0 + dx - 1) // dx
        h = (height - y0 + dy - 1) // dy
        if w == 0 or h == 0:
            continue
        size = (w * bits + 7) // 8
        above = bytearray(size)
        for j in range(h):
            kind = raw[pos]
            row = bytearray(raw[pos + 1:pos + 1 + size])
            pos += 1 + size
            for i in range(size):
                left = row[i - stride] if i >= stride else 0
                corner = above[i - stride] if i >= stride else 0
                row[i] = (row[i] + [0, left, above[i], (left + above[i]) // 2, paeth(left, above[i], corner)][kind]) & 255
            above = row

            def sample(n):
                if depth == 16:
                    return row[2 * n] << 8 | row[2 * n + 1]
                if depth == 8:
                    return row[n]
                bit = n * depth
                return row[bit // 8] >> (8 - depth - bit % 8) & top

            for i in range(w):
                s = [sample(i * channels + k) for k in range(channels)]
                if color == 3:
                    r, g, b = palette[3 * s[0]:3 * s[0] + 3]
                    a = alphas[s[0]] if s[0] < len(alphas) else 255
                    pixel = [v * 257 for v in (r, g, b, a)]
                elif depth == 16:
                    if color == 0:
                        pixel = [s[0]] * 3 + [0 if key == (s[0],) else 65535]
                    elif color == 2:
                        pixel = s + [0 if key == tuple(s) else 65535]
                    elif color == 4:
                        pixel = [s[0]] * 3 + [s[1]]
                    else:
                        pixel = s
                else:
                    if color == 0:
                        pixel = [s[0] * 255 // top * 257] * 3 + [0 if key == (s[0],) else 65535]
                    elif color == 2:
                        pixel = [v * 257 for v in s] + [0 if key == tuple(s) else 65535]
                    elif color == 4:
                        pixel = [s[0] * 257] * 3 + [s[1] * 257]
                    else:
                        pixel = [v * 257 for v in s]
                out[(y0 + j * dy) * width + x0 + i * dx] = pixel
    return out


def encoded(width, height, pixels, level=9):
    """An 8-bit RGBA PNG of the straight pixels, its rows not filtered."""
    raw = bytearray()
    for y in range(height):
        raw.append(0)
        for pixel in pixels[y * width:(y + 1) * width]:
            raw.extend(pixel)

    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    head = struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0)
    return SIGNATURE + chunk(b"IHDR", head) + chunk(b"IDAT", zlib.compress(bytes(raw), level)) + chunk(b"IEND", b"")
