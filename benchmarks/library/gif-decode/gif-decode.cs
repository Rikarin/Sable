using System.Buffers.Binary;

// A GIF of 1024 by 768 in 256 colours decoded four times to RGBA. .NET's own
// library has no GIF decoder (System.Drawing is Windows-only), so this is
// the decoder written as Sable's is: the blocks read, each LZW code's string
// copied from where the output has it already, and the indices drawn on the
// screen through the colour table. The file is encoded the same way as Sable's
// encoder does, byte for byte.
[Benchmark("library/gif-decode")]
static class LibraryGifDecode {
    const int Width = 1024;
    const int Height = 768;

    public static Func<string> Setup() {
        var bytes = Encode(Sample());
        return () => Run(bytes);
    }

    static string Run(byte[] bytes) {
        long check = 0;
        for (var round = 0; round < 4; round++) {
            var pixels = Decode(bytes, out _, out _);
            for (var i = 0; i < pixels.Length / 4; i += 97) {
                check += pixels[i * 4] + pixels[i * 4 + 1] + pixels[i * 4 + 2] + pixels[i * 4 + 3];
            }
        }

        return $"{check}";
    }

    static uint[] Sample() {
        var pixels = new uint[Width * Height];
        uint state = 1;
        for (var y = 0; y < Height; y++) {
            for (var x = 0; x < Width; x++) {
                state = unchecked(state * 1103515245 + 12345);
                var i = (y % 4) switch {
                    0 => x & 0xFF,
                    1 => (int)(state >> 24),
                    2 => x / 8 & 0xFF,
                    _ => 0,
                };
                // r, g, b, a, packed as Sable's quantizer keys them.
                pixels[y * Width + x] = (uint)i << 24 | (uint)(255 - i) << 16 | (uint)(i * 7 & 0xFF) << 8 | 0xFF;
            }
        }

        return pixels;
    }

    static byte[] Decode(byte[] bytes, out int width, out int height) {
        width = bytes[6] | bytes[7] << 8;
        height = bytes[8] | bytes[9] << 8;
        var packed = bytes[10];
        var at = 13;
        var tableAt = 13;
        var tableCount = 0;
        if ((packed & 0x80) != 0) {
            tableCount = 1 << ((packed & 7) + 1);
            at += 3 * tableCount;
        }

        var screen = new byte[width * height * 4];
        byte[] indices = [];
        while (at < bytes.Length && bytes[at] != 0x3B) {
            if (bytes[at] == 0x21) {
                at = Skip(bytes, at + 2);
                continue;
            }

            if (bytes[at] != 0x2C) {
                throw new InvalidDataException("block");
            }

            var left = bytes[at + 1] | bytes[at + 2] << 8;
            var top = bytes[at + 3] | bytes[at + 4] << 8;
            var w = bytes[at + 5] | bytes[at + 6] << 8;
            var h = bytes[at + 7] | bytes[at + 8] << 8;
            var flags = bytes[at + 9];
            at += 10;
            var table = tableAt;
            var count = tableCount;
            if ((flags & 0x80) != 0) {
                table = at;
                count = 1 << ((flags & 7) + 1);
                at += 3 * count;
            }

            if (indices.Length < w * h) {
                indices = new byte[w * h];
            }

            var decoded = Lzw(bytes, at, w * h, indices);
            at = Skip(bytes, at + 1);
            var right = Math.Min(left + w, width);
            var bottom = Math.Min(top + h, height);
            for (var row = 0; row < h; row++) {
                var y = top + row;
                var start = row * w;
                if (y >= bottom || start >= decoded) {
                    continue;
                }

                var end = Math.Min(start + w, decoded);
                for (int x = left, i = start; x < right && i < end; x++, i++) {
                    int index = indices[i];
                    if (index >= count) {
                        throw new InvalidDataException("colour");
                    }

                    var to = (y * width + x) * 4;
                    var from = table + 3 * index;
                    screen[to] = bytes[from];
                    screen[to + 1] = bytes[from + 1];
                    screen[to + 2] = bytes[from + 2];
                    screen[to + 3] = 255;
                }
            }

            // The first frame is the image: no delay, no loop, one image.
            break;
        }

        return screen;
    }

    static int Skip(byte[] bytes, int at) {
        while (true) {
            var length = bytes[at];
            at += 1 + length;
            if (length == 0) {
                return at;
            }
        }
    }

    static int Lzw(byte[] bytes, int start, int count, byte[] output) {
        int minimumBits = bytes[start];
        var clearCode = 1 << minimumBits;
        var endCode = clearCode + 1;
        // Each code's string is one the output has already: where it starts,
        // and its length.
        var starts = new uint[4096];
        var lengths = new ushort[4096];
        var width = minimumBits + 1;
        var next = clearCode + 2;
        var previousStart = 0;
        var previousLength = 0;
        var made = 0;
        ulong bits = 0;
        var held = 0;
        var at = start + 1;
        var blockEnd = at;
        while (made < count) {
            while (held < width) {
                if (at == blockEnd) {
                    int size = bytes[at];
                    if (size == 0) {
                        return made;
                    }

                    at += 1;
                    blockEnd = at + size;
                }

                if (blockEnd - at >= 8) {
                    bits |= BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at)) << held;
                    var taken = (63 - held) >> 3;
                    at += taken;
                    held += taken << 3;
                } else {
                    bits |= (ulong)bytes[at] << held;
                    at += 1;
                    held += 8;
                }
            }

            var code = (int)(bits & ((1UL << width) - 1));
            bits >>= width;
            held -= width;
            if (code == clearCode) {
                width = minimumBits + 1;
                next = clearCode + 2;
                previousLength = 0;
                continue;
            }

            if (code == endCode) {
                return made;
            }

            var length = 1;
            if (code < clearCode) {
                output[made] = (byte)code;
            } else if (previousLength == 0) {
                throw new InvalidDataException("first code");
            } else if (code < next) {
                length = lengths[code];
                var n = Math.Min(length, count - made);
                output.AsSpan((int)starts[code], n).CopyTo(output.AsSpan(made, n));
            } else if (code == next && next < 4096) {
                length = previousLength + 1;
                var n = Math.Min(previousLength, count - made);
                output.AsSpan(previousStart, n).CopyTo(output.AsSpan(made, n));
                if (made + previousLength < count) {
                    output[made + previousLength] = output[previousStart];
                }
            } else {
                throw new InvalidDataException("code");
            }

            if (previousLength > 0 && next < 4096) {
                starts[next] = (uint)previousStart;
                lengths[next] = (ushort)(previousLength + 1);
                next += 1;
            }

            if (next == 1 << width && width < 12) {
                width += 1;
            }

            previousStart = made;
            previousLength = length;
            made = Math.Min(made + length, count);
        }

        return made;
    }

    static byte[] Encode(uint[] pixels) {
        // The colours in the order first seen, as Sable's quantizer keeps them.
        var palette = new List<uint>();
        var index = new Dictionary<uint, byte>();
        var indices = new byte[pixels.Length];
        for (var i = 0; i < pixels.Length; i++) {
            if (!index.TryGetValue(pixels[i], out var found)) {
                found = (byte)palette.Count;
                index[pixels[i]] = found;
                palette.Add(pixels[i]);
            }

            indices[i] = found;
        }

        var bits = 1;
        while (1 << bits < palette.Count) {
            bits++;
        }

        var output = new MemoryStream();
        output.Write("GIF89a"u8);
        output.Write([(byte)(Width & 0xFF), (byte)(Width >> 8), (byte)(Height & 0xFF), (byte)(Height >> 8)]);
        output.Write([(byte)(0x80 | (bits - 1) << 4 | (bits - 1)), 0, 0]);
        for (var k = 0; k < 1 << bits; k++) {
            var c = k < palette.Count ? palette[k] : 0;
            output.Write([(byte)(c >> 24), (byte)(c >> 16), (byte)(c >> 8)]);
        }

        output.WriteByte(0x2C);
        output.Write([0, 0, 0, 0, (byte)(Width & 0xFF), (byte)(Width >> 8), (byte)(Height & 0xFF), (byte)(Height >> 8), 0]);
        LzwEncode(indices, Math.Max(2, bits), output);
        output.WriteByte(0x3B);
        return output.ToArray();
    }

    sealed class CodeWriter {
        readonly byte[] block = new byte[256];
        int filled;
        ulong bits;
        int held;

        public void Put(int code, int width, MemoryStream output) {
            bits |= (ulong)code << held;
            held += width;
            while (held >= 8) {
                filled++;
                block[filled] = (byte)(bits & 0xFF);
                bits >>= 8;
                held -= 8;
                if (filled == 255) {
                    block[0] = 255;
                    output.Write(block, 0, 256);
                    filled = 0;
                }
            }
        }

        public void Finish(MemoryStream output) {
            if (held > 0) {
                filled++;
                block[filled] = (byte)(bits & 0xFF);
            }

            if (filled > 0) {
                block[0] = (byte)filled;
                output.Write(block, 0, filled + 1);
            }
        }
    }

    static void LzwEncode(byte[] indices, int minimumBits, MemoryStream output) {
        output.WriteByte((byte)minimumBits);
        var clearCode = 1 << minimumBits;
        const int slots = 8191;
        var keys = new int[slots];
        Array.Fill(keys, -1);
        var codes = new ushort[slots];
        var writer = new CodeWriter();
        var width = minimumBits + 1;
        var next = clearCode + 2;
        writer.Put(clearCode, width, output);
        int parent = indices[0];
        for (var i = 1; i < indices.Length; i++) {
            int c = indices[i];
            var key = parent << 8 | c;
            var slot = (parent << 5 ^ c) % slots;
            var found = -1;
            while (keys[slot] >= 0) {
                if (keys[slot] == key) {
                    found = codes[slot];
                    break;
                }

                slot = slot + 1 == slots ? 0 : slot + 1;
            }

            if (found >= 0) {
                parent = found;
                continue;
            }

            writer.Put(parent, width, output);
            if (next < 4095) {
                keys[slot] = key;
                codes[slot] = (ushort)next;
                if (next == 1 << width) {
                    width++;
                }

                next++;
            } else {
                writer.Put(clearCode, width, output);
                Array.Fill(keys, -1);
                width = minimumBits + 1;
                next = clearCode + 2;
            }

            parent = c;
        }

        writer.Put(parent, width, output);
        if (next < 4095 && next == 1 << width) {
            width++;
        }

        writer.Put(clearCode + 1, width, output);
        writer.Finish(output);
        output.WriteByte(0);
    }
}
