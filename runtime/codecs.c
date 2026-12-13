// What Sable.Text's transcoding asks of the runtime: whole runs of UTF-8
// and UTF-16 put in each other, as many as there is room for, the rest
// being the portable code's (TranscodingKernels.sb). Sixteen units at a time
// while they are ASCII, and then a scalar at a time.
//
// (Base64 and Hex were here too; they are Sable.Text's BinaryTextKernels.sb.)

// The UTF-16 of well-formed UTF-8, with a unit's room for each byte: how many units.
int64_t sable_utf8_to_utf16(const SableArray *buffer, int64_t start, int64_t count, uint16_t *to, int64_t room) {
    if (count <= 0 || room < count) {
        return 0;
    }

    const uint8_t *from = slice_bytes(buffer, start);
    const uint8_t *end = from + count;
    uint16_t *first = to;
    while (from < end) {
        const uint8_t *until = end;
        if (end - from >= 16) {
            sable_bytes16 block = load16((const char *)from);
            if (!any16((sable_mask16)(block & 0x80))) {
                typedef uint16_t units16 __attribute__((vector_size(32)));
                units16 wide = __builtin_convertvector(block, units16);
                memcpy(to, &wide, sizeof wide);
                from += 16;
                to += 16;
                continue;
            }

            until = from + 16;
        }

        // The scalars that start in the block. Each is a branch, and not
        // the length of a run of them: text alternates, in ways a processor
        // foresees, and what it must wait for a length it cannot.
        while (from < until) {
            uint32_t lead = from[0];
            if (lead < 0x80) {
                *to++ = (uint16_t)lead;
                from += 1;
            } else if (lead < 0xE0) {
                *to++ = (uint16_t)((lead & 0x1F) << 6 | (from[1] & 0x3F));
                from += 2;
            } else if (lead < 0xF0) {
                *to++ = (uint16_t)((lead & 0x0F) << 12 | (from[1] & 0x3F) << 6 | (from[2] & 0x3F));
                from += 3;
            } else {
                uint32_t above = ((lead & 0x07) << 18 | (uint32_t)(from[1] & 0x3F) << 12 | (uint32_t)(from[2] & 0x3F) << 6 | (from[3] & 0x3F)) - 0x10000;
                to[0] = (uint16_t)(0xD800 | above >> 10);
                to[1] = (uint16_t)(0xDC00 | (above & 0x3FF));
                from += 4;
                to += 2;
            }
        }
    }

    return to - first;
}

// The UTF-8 of UTF-16, with room for three bytes a unit and sixteen more, as
// far as it is well-formed: how many units were read in the high 32 bits,
// and bytes written in the low, so at most 2^31 / 3 units at a time.
int64_t sable_utf16_to_utf8(const SableArray *buffer, int64_t start, int64_t count, uint8_t *to, int64_t room) {
    if (count <= 0 || count > INT32_MAX / 3 - 16 || room < 3 * count + 16) {
        return 0;
    }

    const uint16_t *from = (const uint16_t *)(const void *)buffer->elements + start;
    const uint16_t *begin = from, *end = from + count;
    uint8_t *first = to;
    while (from < end) {
        const uint16_t *until = end;
        if (end - from >= 8) {
            typedef uint16_t units8 __attribute__((vector_size(16)));
            typedef uint8_t bytes8 __attribute__((vector_size(8)));
            units8 block;
            memcpy(&block, from, sizeof block);
            if (!any16((sable_mask16)(block & 0xFF80))) {
                bytes8 narrow = __builtin_convertvector(block, bytes8);
                memcpy(to, &narrow, sizeof narrow);
                from += 8;
                to += 8;
                continue;
            }

            until = from + 8;
        }

        while (from < until) {
            uint32_t unit = *from;
            if (unit < 0x80) {
                *to++ = (uint8_t)unit;
                from++;
            } else if (unit < 0x800) {
                to[0] = (uint8_t)(0xC0 | unit >> 6);
                to[1] = (uint8_t)(0x80 | (unit & 0x3F));
                to += 2;
                from++;
            } else if (unit - 0xD800 >= 0x800) {
                to[0] = (uint8_t)(0xE0 | unit >> 12);
                to[1] = (uint8_t)(0x80 | (unit >> 6 & 0x3F));
                to[2] = (uint8_t)(0x80 | (unit & 0x3F));
                to += 3;
                from++;
            } else {
                if (unit >= 0xDC00 || end - from < 2 || (from[1] & 0xFC00) != 0xDC00) {
                    return (int64_t)((uint64_t)(from - begin) << 32 | (uint64_t)(to - first));
                }

                uint32_t code = 0x10000 + ((unit - 0xD800) << 10 | (from[1] - 0xDC00u));
                to[0] = (uint8_t)(0xF0 | code >> 18);
                to[1] = (uint8_t)(0x80 | (code >> 12 & 0x3F));
                to[2] = (uint8_t)(0x80 | (code >> 6 & 0x3F));
                to[3] = (uint8_t)(0x80 | (code & 0x3F));
                to += 4;
                from += 2;
            }
        }
    }

    return (int64_t)((uint64_t)(from - begin) << 32 | (uint64_t)(to - first));
}
