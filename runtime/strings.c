// The Sable runtime: strings — UTF-8 text, its scalars, and text built from values
// (and joined, in arrays.c, which it needs).
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Strings -----------------------------------------------------------

// UTF-8 bytes, their number, and the number of Unicode scalars they hold —
// equal for ASCII, which makes indexing by scalar a matter of indexing bytes.
typedef struct SableString {
    SableObject header;
    int64_t length;
    int64_t count;
    char bytes[];
} SableString;

const SableMetadata sable_string_metadata = { NULL, "String", 0, NULL, NULL, 0, _Alignof(SableObject), NULL, NULL };

// Sixteen bytes as one value, with clang's portable vector types: each
// machine compiles them to its own SIMD (SSE2, NEON). See Searching, below.
typedef uint8_t sable_bytes16 __attribute__((vector_size(16)));
typedef int8_t sable_mask16 __attribute__((vector_size(16)));

static inline sable_bytes16 load16(const char *p) {
    sable_bytes16 v;
    memcpy(&v, p, sizeof v);
    return v;
}

static inline bool any16(sable_mask16 mask) {
    uint64_t words[2];
    memcpy(words, &mask, sizeof words);
    return (words[0] | words[1]) != 0;
}

// A mask's lanes as bits, one bit set for each lane set, lane k's at bit
// k * MASK16_LANE_BITS: on ARM four bits to a lane (the "shift right and
// narrow" of each half-word), the top one kept; on x86 one (movemask);
// elsewhere one, gathered lane by lane.
#if defined(__ARM_NEON)
#include <arm_neon.h>
enum { MASK16_LANE_BITS = 4 };
static inline uint64_t mask16_bits(sable_mask16 mask) {
    return vget_lane_u64(vreinterpret_u64_u8(vshrn_n_u16(vreinterpretq_u16_s8((int8x16_t)mask), 4)), 0)
           & 0x8888888888888888ull;
}
#elif defined(__SSE2__)
#include <emmintrin.h>
enum { MASK16_LANE_BITS = 1 };
static inline uint64_t mask16_bits(sable_mask16 mask) {
    return (uint64_t)(uint32_t)_mm_movemask_epi8((__m128i)mask);
}
#else
enum { MASK16_LANE_BITS = 1 };
static inline uint64_t mask16_bits(sable_mask16 mask) {
    uint64_t bits = 0;
    for (int k = 0; k < 16; k++) {
        bits |= (uint64_t)(mask[k] != 0) << k;
    }

    return bits;
}
#endif

static int64_t count_scalars(const char *bytes, int64_t length) {
    // Every byte but a continuation starts a scalar: sixteen a step, each
    // lane counting up to 255 before they are gathered, as two sums of
    // eight bytes apiece (a byte pair's sum fits sixteen bits, and so do four).
    int64_t count = 0, i = 0;
    while (i + 16 <= length) {
        sable_bytes16 lanes = { 0 };
        int64_t end = i + 16 * 255 < length ? i + 16 * 255 : length;
        for (; i + 16 <= end; i += 16) {
            lanes -= (sable_bytes16)((sable_mask16)load16(bytes + i) >= (sable_mask16){ 0 } + (int8_t)-64);
        }

        uint64_t halves[2];
        memcpy(halves, &lanes, sizeof halves);
        for (int k = 0; k < 2; k++) {
            uint64_t pairs = (halves[k] & 0x00FF00FF00FF00FFull) + (halves[k] >> 8 & 0x00FF00FF00FF00FFull);
            count += (int64_t)(pairs * 0x0001000100010001ull >> 48);
        }
    }

    for (; i < length; i++) {
        count += ((unsigned char)bytes[i] & 0xC0) != 0x80;
    }

    return count;
}

// A string of 'length' bytes still to be written, holding 'count' scalars:
// the bytes are not zeroed first, as every caller writes them all.
static SableString *new_string(int64_t length, int64_t count) {
    SableString *string = alloc_object(&sable_string_metadata, (int64_t)sizeof(SableString) + length, false);
    string->length = length;
    string->count = count;
    return string;
}

// Bytes copied to a new string's: most strings are short, and copied by a
// word at each end, which meet or overlap, with no call to make.
static inline void copy_bytes_to(char *to, const char *from, int64_t length) {
    if (length > 16) {
        memcpy(to, from, (size_t)length);
    } else if (length >= 8) {
        uint64_t first, last;
        memcpy(&first, from, 8);
        memcpy(&last, from + length - 8, 8);
        memcpy(to, &first, 8);
        memcpy(to + length - 8, &last, 8);
    } else if (length >= 4) {
        uint32_t first, last;
        memcpy(&first, from, 4);
        memcpy(&last, from + length - 4, 4);
        memcpy(to, &first, 4);
        memcpy(to + length - 4, &last, 4);
    } else if (length > 0) {
        char middle = from[length >> 1], last = from[length - 1];
        to[0] = from[0];
        to[length >> 1] = middle;
        to[length - 1] = last;
    }
}

// A string of bytes whose scalars are known to number 'count'.
static SableString *make_counted(const char *bytes, int64_t length, int64_t count) {
    SableString *string = new_string(length, count);
    copy_bytes_to(string->bytes, bytes, length);
    return string;
}

static SableString *make_string(const char *bytes, int64_t length) {
    return make_counted(bytes, length, count_scalars(bytes, length));
}

static SableString *make_cstring(const char *text) {
    return make_string(text, (int64_t)strlen(text));
}

// ---- Strings written in place
//
// What StringBuffer is: a string whose bytes are set through their address
// before anything else has it, its length the room there is until it is
// taken.

static SableString *string_of_bytes(char *bytes) {
    return (SableString *)(void *)(bytes - offsetof(SableString, bytes));
}

char *sable_string_buffer_make(int64_t capacity) {
    return new_string(capacity, 0)->bytes;
}

char *sable_string_buffer_grow(char *bytes, int64_t used, int64_t capacity) {
    char *moved = sable_string_buffer_make(capacity);
    memcpy(moved, bytes, (size_t)used);
    sable_release(&string_of_bytes(bytes)->header);
    return moved;
}

// The first 'length' bytes as a string of 'count' scalars, or as many as they
// are when that is negative: the string itself, unless it would keep much
// more room than it has use for.
SableString *sable_string_buffer_take(char *bytes, int64_t length, int64_t count) {
    if (count < 0) {
        count = count_scalars(bytes, length);
    }

    SableString *string = string_of_bytes(bytes);
    if (string->length - length > 32 + length / 4) {
        SableString *fitted = make_counted(bytes, length, count);
        sable_release(&string->header);
        return fitted;
    }

    string->length = length;
    string->count = count;
    return string;
}

// The length of the well-formed UTF-8 sequence starting at bytes[i], or 0 if
// none does: no overlong forms, no surrogates, nothing past U+10FFFF.
static int utf8_sequence(const uint8_t *bytes, int64_t i, int64_t length) {
    uint8_t b = bytes[i];
    int need = b < 0x80 ? 0 : b >= 0xC2 && b <= 0xDF ? 1 : b >= 0xE0 && b <= 0xEF ? 2 : b >= 0xF0 && b <= 0xF4 ? 3 : -1;
    if (need < 0 || i + need >= length) {
        return 0;
    }

    for (int k = 1; k <= need; k++) {
        uint8_t c = bytes[i + k];
        uint8_t low = 0x80, high = 0xBF;
        if (k == 1 && b == 0xE0) low = 0xA0;
        if (k == 1 && b == 0xED) high = 0x9F;
        if (k == 1 && b == 0xF0) low = 0x90;
        if (k == 1 && b == 0xF4) high = 0x8F;
        if (c < low || c > high) {
            return 0;
        }
    }

    return need + 1;
}

// Bytes from outside the program — a file, a line, an argument, the
// environment — as a string. A String holds well-formed UTF-8, which its
// scalar count and indexing rely on, so each byte of an ill-formed sequence
// becomes U+FFFD, as inline layout's text does. Well-formed input, the usual
// case, is copied as it is.
static SableString *make_text(const char *text, int64_t length) {
    const uint8_t *bytes = (const uint8_t *)text;
    int64_t count = 0, size = 0;
    for (int64_t i = 0; i < length;) {
        // Sixteen ASCII bytes at once, the usual run: each its own scalar.
        if (i + 16 <= length && !any16((sable_mask16)(load16(text + i) & (uint8_t)0x80))) {
            i += 16;
            count += 16;
            size += 16;
            continue;
        }

        int width = utf8_sequence(bytes, i, length);
        size += width == 0 ? 3 : width;
        i += width == 0 ? 1 : width;
        count++;
    }

    if (size == length) {
        return make_counted(text, length, count);
    }

    SableString *string = new_string(size, count);
    char *out = string->bytes;
    for (int64_t i = 0; i < length;) {
        int width = utf8_sequence(bytes, i, length);
        if (width == 0) {
            memcpy(out, "\xEF\xBF\xBD", 3);
            out += 3;
            i++;
        } else {
            memcpy(out, text + i, (size_t)width);
            out += width;
            i += width;
        }
    }

    return string;
}

static SableString *make_ctext(const char *text) {
    return make_text(text, (int64_t)strlen(text));
}

// ---- Scalar positions
//
// A String is indexed by scalar, and a UTF-8 scalar is one to four bytes, so
// the byte offset of scalar i is found by counting. Counting from the start
// every time makes the usual loop — at(0), at(1), at(2)... over a string
// that is not ASCII — quadratic. So the runtime remembers where it last
// was in a few strings, and finds the next position by stepping from the
// nearest of that, the start and the end. Every thread shares the table, a
// lock to each entry, since a string may be freed on another thread than
// the one that read it; a string whose memory is given back is forgotten,
// since the memory may become another string.

enum { CURSORS = 8 };

static struct {
    SpinLock lock;
    const SableString *string;
    int64_t index;
    int64_t offset;
} cursors[CURSORS];

static unsigned cursor_slot(const void *string) {
    // Objects are 8-byte aligned at least: the low bits say nothing.
    return (unsigned)((((uintptr_t)string >> 3) * 0x9E3779B97F4A7C15ull) >> 61);
}

static void forget_string(const SableObject *object) {
    unsigned slot = cursor_slot(object);
    if ((const void *)__atomic_load_n(&cursors[slot].string, __ATOMIC_RELAXED) == (const void *)object) {
        spin_lock(&cursors[slot].lock);
        if ((const void *)cursors[slot].string == (const void *)object) {
            cursors[slot].string = NULL;
        }

        spin_unlock(&cursors[slot].lock);
    }
}

static bool is_continuation(char byte) {
    return ((unsigned char)byte & 0xC0) == 0x80;
}

// The byte offset of scalar 'index', from 0 to the scalar count; the count
// gives the length.
static int64_t offset_of(const SableString *s, int64_t index) {
    if (s->count == s->length) {
        return index;
    }

    if (index >= s->count) {
        return s->length;
    }

    // The nearest known position: the start, the end, or where this string was last read.
    int64_t at = 0, offset = 0;
    if (s->count - index < index) {
        at = s->count;
        offset = s->length;
    }

    unsigned slot = cursor_slot(s);
    spin_lock(&cursors[slot].lock);
    if (cursors[slot].string == s) {
        int64_t distance = cursors[slot].index > index ? cursors[slot].index - index : index - cursors[slot].index;
        int64_t best = at > index ? at - index : index - at;
        if (distance < best) {
            at = cursors[slot].index;
            offset = cursors[slot].offset;
        }
    }

    spin_unlock(&cursors[slot].lock);

    while (at < index) {
        offset++;
        while (is_continuation(s->bytes[offset])) {
            offset++;
        }
        at++;
    }

    while (at > index) {
        offset--;
        while (is_continuation(s->bytes[offset])) {
            offset--;
        }
        at--;
    }

    spin_lock(&cursors[slot].lock);
    cursors[slot].string = s;
    cursors[slot].index = index;
    cursors[slot].offset = offset;
    spin_unlock(&cursors[slot].lock);
    return offset;
}

static int32_t decode(const char *bytes, int64_t *width) {
    const unsigned char *b = (const unsigned char *)bytes;
    if (b[0] < 0x80) {
        *width = 1;
        return b[0];
    }

    if (b[0] < 0xE0) {
        *width = 2;
        return ((b[0] & 0x1F) << 6) | (b[1] & 0x3F);
    }

    if (b[0] < 0xF0) {
        *width = 3;
        return ((b[0] & 0x0F) << 12) | ((b[1] & 0x3F) << 6) | (b[2] & 0x3F);
    }

    *width = 4;
    return ((b[0] & 0x07) << 18) | ((b[1] & 0x3F) << 12) | ((b[2] & 0x3F) << 6) | (b[3] & 0x3F);
}

static int encode(int32_t scalar, char *out) {
    if (scalar < 0x80) {
        out[0] = (char)scalar;
        return 1;
    }

    if (scalar < 0x800) {
        out[0] = (char)(0xC0 | (scalar >> 6));
        out[1] = (char)(0x80 | (scalar & 0x3F));
        return 2;
    }

    if (scalar < 0x10000) {
        out[0] = (char)(0xE0 | (scalar >> 12));
        out[1] = (char)(0x80 | ((scalar >> 6) & 0x3F));
        out[2] = (char)(0x80 | (scalar & 0x3F));
        return 3;
    }

    out[0] = (char)(0xF0 | (scalar >> 18));
    out[1] = (char)(0x80 | ((scalar >> 12) & 0x3F));
    out[2] = (char)(0x80 | ((scalar >> 6) & 0x3F));
    out[3] = (char)(0x80 | (scalar & 0x3F));
    return 4;
}

// A line at a time, whatever other threads print meanwhile.
void sable_print_string(const SableString *s) {
    flockfile(stdout);
    fwrite(s->bytes, 1, (size_t)s->length, stdout);
    fputc('\n', stdout);
    funlockfile(stdout);
}

// Byte-for-byte equality: strings compare by content, not identity.
// The bytes of two short runs compared a word at each end, which meet or
// overlap: most strings that are compared are short, and have no call to make.
static inline bool same_bytes(const char *a, const char *b, int64_t length) {
    if (length > 16) {
        return memcmp(a, b, (size_t)length) == 0;
    }

    if (length >= 8) {
        uint64_t x, y, u, v;
        memcpy(&x, a, 8);
        memcpy(&y, b, 8);
        memcpy(&u, a + length - 8, 8);
        memcpy(&v, b + length - 8, 8);
        return ((x ^ y) | (u ^ v)) == 0;
    }

    if (length >= 4) {
        uint32_t x, y, u, v;
        memcpy(&x, a, 4);
        memcpy(&y, b, 4);
        memcpy(&u, a + length - 4, 4);
        memcpy(&v, b + length - 4, 4);
        return ((x ^ y) | (u ^ v)) == 0;
    }

    return length == 0 || (a[0] == b[0] && a[length >> 1] == b[length >> 1] && a[length - 1] == b[length - 1]);
}

bool sable_string_equal(const SableString *a, const SableString *b) {
    return a->length == b->length && same_bytes(a->bytes, b->bytes, a->length);
}

// The pieces end to end, in one allocation: an interpolation, or 'a + b + c',
// rather than a string for every '+'.
SableString *sable_string_concat_many(int64_t n, SableString *const *pieces) {
    int64_t length = 0, count = 0;
    for (int64_t i = 0; i < n; i++) {
        length += pieces[i]->length;
        count += pieces[i]->count;
    }

    SableString *s = new_string(length, count);
    char *end = s->bytes;
    for (int64_t i = 0; i < n; i++) {
        copy_bytes_to(end, pieces[i]->bytes, pieces[i]->length);
        end += pieces[i]->length;
    }

    return s;
}

// Eight bytes from 'p' as one number whose order is the bytes' order: the
// first byte the most significant.
static inline uint64_t load_ordered(const char *p) {
    uint64_t word;
    memcpy(&word, p, sizeof word);
#if defined(__BYTE_ORDER__) && __BYTE_ORDER__ == __ORDER_LITTLE_ENDIAN__
    word = __builtin_bswap64(word);
#endif
    return word;
}

// -1, 0 or 1 as 'a' orders before, with or after 'b': byte by byte, which
// for UTF-8 is scalar by scalar, a prefix first. Eight bytes are compared at
// a time, as numbers whose order is the bytes' (a sort's keys are mostly
// short and the byte loop's branches mispredict); the last eight end at the
// shorter's end, reaching back over bytes already found equal or, when it is
// shorter than eight, into the 'count' field before the bytes, which the
// shift then drops.
int64_t sable_string_compare(const SableString *a, const SableString *b) {
    int64_t shorter = a->length < b->length ? a->length : b->length;
    if (shorter > 0) {
        int64_t i = 0;
        for (; i + 8 < shorter; i += 8) {
            uint64_t x = load_ordered(a->bytes + i), y = load_ordered(b->bytes + i);
            if (x != y) {
                return x < y ? -1 : 1;
            }
        }

        unsigned drop = (unsigned)(8 - (shorter - i)) * 8;
        uint64_t x = load_ordered(a->bytes + shorter - 8), y = load_ordered(b->bytes + shorter - 8);
        if (drop != 0) {
            x <<= drop;
            y <<= drop;
        }
        if (x != y) {
            return x < y ? -1 : 1;
        }
    }

    return a->length < b->length ? -1 : a->length > b->length ? 1 : 0;
}

// ---- Searching
//
// Sixteen bytes at a time (sable_bytes16, above), a scalar loop after for
// what is left. A UTF-8 needle found byte for byte starts at a
// scalar's first byte, and matches scalar for scalar, so a byte search is a
// scalar search; the interpreter searches by scalar and finds the same place.

// Where the needle first occurs in the haystack, or null. Each block of
// sixteen candidate starts is tested at once on the needle's first and last
// bytes, which rarely both match by chance; only a candidate that passes is
// compared whole (Muła's "generic SIMD" search).
static const char *find_bytes(const char *haystack, int64_t length, const char *needle, int64_t size) {
    if (size > length) {
        return NULL;
    }

    if (size == 1) {
        return memchr(haystack, needle[0], (size_t)length);
    }

    int64_t i = 0;
    sable_bytes16 first = (sable_bytes16){ 0 } + (uint8_t)needle[0];
    sable_bytes16 last = (sable_bytes16){ 0 } + (uint8_t)needle[size - 1];
    for (; i + size - 1 + 16 <= length; i += 16) {
        sable_mask16 both = (sable_mask16)((load16(haystack + i) == first) & (load16(haystack + i + size - 1) == last));
        // Only the candidates, by their bits: in text where the needle's
        // first and last bytes often stand that far apart, most blocks
        // have one or two.
        for (uint64_t bits = mask16_bits(both); bits != 0; bits &= bits - 1) {
            int k = __builtin_ctzll(bits) / MASK16_LANE_BITS;
            if (memcmp(haystack + i + k + 1, needle + 1, (size_t)(size - 2)) == 0) {
                return haystack + i + k;
            }
        }
    }

    for (; i + size <= length; i++) {
        if (haystack[i] == needle[0] && memcmp(haystack + i, needle, (size_t)size) == 0) {
            return haystack + i;
        }
    }

    return NULL;
}

// Where 'part' next occurs in 'text' at or after scalar 'from' (taken as 0
// when negative): its scalar index, or -1. Sable.Text's find, contains,
// replacing, splitting and occurrences are written over it.
int64_t sable_string_find(const SableString *text, const SableString *part, int64_t from) {
    if (from < 0) {
        from = 0;
    }

    if (from > text->count) {
        return -1;
    }

    if (part->length == 0) {
        return from;
    }

    int64_t start = offset_of(text, from);
    const char *found = find_bytes(text->bytes + start, text->length - start, part->bytes, part->length);
    if (found == NULL) {
        return -1;
    }

    int64_t offset = found - text->bytes;
    return text->count == text->length ? offset : from + count_scalars(text->bytes + start, offset - start);
}

SableString *sable_string_concat(const SableString *a, const SableString *b) {
    SableString *s = new_string(a->length + b->length, a->count + b->count);
    copy_bytes_to(s->bytes, a->bytes, a->length);
    copy_bytes_to(s->bytes + a->length, b->bytes, b->length);
    return s;
}

int64_t sable_string_count(const SableString *s) {
    return s->count;
}

int32_t sable_string_at(const SableString *s, int64_t index) {
    if (index < 0 || index >= s->count) {
        trap_here("string index out of range");
    }

    int64_t width;
    return decode(s->bytes + offset_of(s, index), &width);
}

SableString *sable_string_slice(const SableString *s, int64_t from, int64_t to) {
    if (from < 0 || to > s->count || from > to) {
        trap_here("string slice out of range");
    }

    // Of an ASCII string, scalars are bytes: nothing to count.
    if (s->count == s->length) {
        return make_counted(s->bytes + from, to - from, to - from);
    }

    int64_t start = offset_of(s, from);
    int64_t end = offset_of(s, to);
    return make_string(s->bytes + start, end - start);
}

// A cursor over a string's scalars is a byte offset: the next scalar starts
// there, and the one after it past that scalar's bytes. A loop over a string
// is then linear, where indexing by scalar would count from the start.
int64_t sable_string_cursor_end(const SableString *s) {
    return s->length;
}

int32_t sable_string_cursor_scalar(const SableString *s, int64_t cursor) {
    int64_t width;
    return decode(s->bytes + cursor, &width);
}

int64_t sable_string_cursor_next(const SableString *s, int64_t cursor) {
    int64_t width;
    decode(s->bytes + cursor, &width);
    return cursor + width;
}

// ---- Byte positions
//
// A String.Index is a byte offset: where a scalar starts, or the length.
// Reading at one, or stepping from one, is then constant time whatever the
// text, where a scalar index must be counted to. An index is a plain number
// a program can carry from one string to another, so each of these checks
// that it is in range and on a scalar's first byte, and traps if not, rather
// than decode from the middle of a scalar or past the end.

static bool is_boundary(const SableString *s, int64_t offset) {
    return offset >= 0 && offset <= s->length && (offset == s->length || !is_continuation(s->bytes[offset]));
}

static void check_scalar_start(const SableString *s, int64_t offset) {
    if (offset < 0 || offset >= s->length) {
        trap_here("string index out of range");
    }

    if (is_continuation(s->bytes[offset])) {
        trap_here("string index not on a character boundary");
    }
}

int64_t sable_string_utf8_count(const SableString *s) {
    return s->length;
}

int32_t sable_string_index_scalar(const SableString *s, int64_t offset) {
    check_scalar_start(s, offset);
    int64_t width;
    return decode(s->bytes + offset, &width);
}

int64_t sable_string_index_after(const SableString *s, int64_t offset) {
    check_scalar_start(s, offset);
    int64_t width;
    decode(s->bytes + offset, &width);
    return offset + width;
}

int64_t sable_string_index_before(const SableString *s, int64_t offset) {
    if (offset <= 0 || offset > s->length) {
        trap_here("string index out of range");
    }

    if (!is_boundary(s, offset)) {
        trap_here("string index not on a character boundary");
    }

    do {
        offset--;
    } while (is_continuation(s->bytes[offset]));
    return offset;
}

// Where the scalar before the cursor starts: the iterator's step back, its
// cursor known to be good.
int64_t sable_string_cursor_previous(const SableString *s, int64_t cursor) {
    do {
        cursor--;
    } while (cursor > 0 && is_continuation(s->bytes[cursor]));
    return cursor;
}

// The bytes from one index up to another, as a string of their own.
SableString *sable_string_utf8_slice(const SableString *s, int64_t from, int64_t to) {
    if (from < 0 || to > s->length || from > to) {
        trap_here("string slice out of range");
    }

    if (!is_boundary(s, from) || !is_boundary(s, to)) {
        trap_here("string index not on a character boundary");
    }

    return s->count == s->length ? make_counted(s->bytes + from, to - from, to - from) : make_string(s->bytes + from, to - from);
}

// Where 'part' next starts in 'text' at or after byte 'from' (taken as 0
// when negative): a byte offset, or -1. The vectorised find_bytes, with no
// scalars counted, which is what makes String's own search linear.
int64_t sable_string_utf8_find(const SableString *text, const SableString *part, int64_t from) {
    if (from < 0) {
        from = 0;
    }

    if (from > text->length) {
        return -1;
    }

    if (part->length == 0) {
        return from;
    }

    const char *found = find_bytes(text->bytes + from, text->length - from, part->bytes, part->length);
    return found == NULL ? -1 : found - text->bytes;
}

// Where the last occurrence of 'part' that ends at or before byte 'to'
// starts: a byte offset, or -1. Searched backwards on the needle's first
// byte with memrchr where there is one; a match is rare enough that the
// compare after it is not the cost.
int64_t sable_string_utf8_find_last(const SableString *text, const SableString *part, int64_t to) {
    if (to > text->length) {
        to = text->length;
    }

    int64_t start = to - part->length;
    if (start < 0) {
        return -1;
    }

    if (part->length == 0) {
        return to;
    }

    for (int64_t i = start; i >= 0; i--) {
        if (text->bytes[i] == part->bytes[0] && memcmp(text->bytes + i, part->bytes, (size_t)part->length) == 0) {
            return i;
        }
    }

    return -1;
}

// ---- Byte ranges
//
// What a Substring is read through: a range of a string's bytes, its owner
// and two offsets, which the library has checked are scalar boundaries
// inside it. Each is its whole-string form over the range, so a piece of a
// text is counted, compared, searched and hashed where it lies.

// How many scalars the bytes from one offset up to another hold.
int64_t sable_string_count_range(const SableString *s, int64_t from, int64_t to) {
    if (s->count == s->length) {
        return to - from;
    }

    return count_scalars(s->bytes + from, to - from);
}

// Negative, zero or positive as one range of bytes orders before, with or
// after the other: by the bytes, a prefix first, as sable_string_compare.
int64_t sable_string_compare_range(const SableString *a, int64_t aFrom, int64_t aTo, const SableString *b, int64_t bFrom, int64_t bTo) {
    int64_t aLength = aTo - aFrom, bLength = bTo - bFrom;
    int64_t shorter = aLength < bLength ? aLength : bLength;
    int order = shorter > 0 ? memcmp(a->bytes + aFrom, b->bytes + bFrom, (size_t)shorter) : 0;
    if (order != 0) {
        return order < 0 ? -1 : 1;
    }

    return aLength < bLength ? -1 : aLength > bLength ? 1 : 0;
}

// Where the part's range of bytes first occurs inside the text's range: a
// byte offset in the text, or -1.
int64_t sable_string_utf8_find_range(const SableString *text, int64_t from, int64_t to, const SableString *part, int64_t partFrom, int64_t partTo) {
    int64_t size = partTo - partFrom;
    if (size > to - from) {
        return -1;
    }

    if (size == 0) {
        return from;
    }

    const char *found = find_bytes(text->bytes + from, to - from, part->bytes + partFrom, size);
    return found == NULL ? -1 : found - text->bytes;
}

// Where the first byte of the text's range is that is in one of the ranges of
// bytes, each the least and the greatest of it: an offset in the text, or -1.
// Up to four of them are tested at once, sixteen bytes at a time.
int64_t sable_string_utf8_find_any(const SableString *text, int64_t from, int64_t to, const SableString *ranges) {
    const char *bytes = text->bytes;
    const uint8_t *pairs = (const uint8_t *)ranges->bytes;
    int64_t count = ranges->length / 2;
    if (count == 0 || from >= to) {
        return -1;
    }

    if (count == 1 && pairs[0] == pairs[1]) {
        const char *found = memchr(bytes + from, pairs[0], (size_t)(to - from));
        return found == NULL ? -1 : found - bytes;
    }

    int64_t i = from;
    if (count <= 4) {
        sable_bytes16 low[4], span[4];
        for (int k = 0; k < 4; k++) {
            int64_t pair = k < count ? k : count - 1;
            low[k] = (sable_bytes16){ 0 } + pairs[2 * pair];
            span[k] = (sable_bytes16){ 0 } + (uint8_t)(pairs[2 * pair + 1] - pairs[2 * pair]);
        }

        for (; i + 16 <= to; i += 16) {
            sable_bytes16 v = load16(bytes + i);
            sable_mask16 in = (sable_mask16)((v - low[0] <= span[0]) | (v - low[1] <= span[1]) | (v - low[2] <= span[2]) | (v - low[3] <= span[3]));
            uint64_t bits = mask16_bits(in);
            if (bits != 0) {
                return i + __builtin_ctzll(bits) / MASK16_LANE_BITS;
            }
        }
    }

    for (; i < to; i++) {
        uint8_t byte = (uint8_t)bytes[i];
        for (int64_t k = 0; k < count; k++) {
            if ((uint8_t)(byte - pairs[2 * k]) <= (uint8_t)(pairs[2 * k + 1] - pairs[2 * k])) {
                return i;
            }
        }
    }

    return -1;
}

// Where the part's range of bytes last occurs inside the text's range: a
// byte offset in the text, or -1.
int64_t sable_string_utf8_find_last_range(const SableString *text, int64_t from, int64_t to, const SableString *part, int64_t partFrom, int64_t partTo) {
    int64_t size = partTo - partFrom;
    if (size > to - from) {
        return -1;
    }

    if (size == 0) {
        return to;
    }

    const char *needle = part->bytes + partFrom;
    for (int64_t i = to - size; i >= from; i--) {
        if (text->bytes[i] == needle[0] && memcmp(text->bytes + i, needle, (size_t)size) == 0) {
            return i;
        }
    }

    return -1;
}

// ---- Validating UTF-8
//
// Where the first ill-formed sequence in the bytes starts, or -1 when there
// is none: no overlong forms, no surrogates, nothing past U+10FFFF, nothing
// cut short (utf8_sequence, above). Sixteen ASCII bytes are passed over at
// once, the common run, so ASCII text is checked at memory speed.
//
// Where the machine can look sixteen bytes up in a sixteen-entry table at
// once (NEON's tbl, SSSE3's pshufb — compiled for whether or not every
// machine the program may run on has it, and asked for as it runs —
// WebAssembly's swizzle), whole blocks of
// any text are checked first, sixteen bytes a step (lookup16_utf8_fine,
// below). The first block that is not fine, and what is left at the end, is
// walked byte by byte from the start of the sequence it is in, which finds
// the exact place.
#if defined(__ARM_NEON) || defined(__SSSE3__) || defined(__x86_64__) || defined(__wasm_simd128__)
#define SABLE_LOOKUP16 1
#if defined(__ARM_NEON)
#include <arm_neon.h>
#elif defined(__SSSE3__)
#include <tmmintrin.h>
#elif defined(__x86_64__)
#include <cpuid.h>
#include <tmmintrin.h>
#define SABLE_LOOKUP16_TARGET __attribute__((target("ssse3")))
#define SABLE_LOOKUP16_ASKED 1
#else
#include <wasm_simd128.h>
#endif

#ifndef SABLE_LOOKUP16_TARGET
#define SABLE_LOOKUP16_TARGET
#endif

// Each byte of 'indices', each under 16, replaced by that entry of 'table'.
SABLE_LOOKUP16_TARGET static inline sable_bytes16 lookup16(sable_bytes16 table, sable_bytes16 indices) {
#if defined(__ARM_NEON)
    return (sable_bytes16)vqtbl1q_u8((uint8x16_t)table, (uint8x16_t)indices);
#elif defined(__SSSE3__) || defined(__x86_64__)
    return (sable_bytes16)_mm_shuffle_epi8((__m128i)table, (__m128i)indices);
#else
    return (sable_bytes16)wasm_i8x16_swizzle((v128_t)table, (v128_t)indices);
#endif
}

// The block's bytes moved along by one, two or three, the previous block's
// last bytes coming in first: each byte beside the one before it.
#define SABLE_BEHIND(block, previous, n) \
    __builtin_shufflevector(previous, block, 16 - (n), 17 - (n), 18 - (n), 19 - (n), 20 - (n), 21 - (n), 22 - (n), \
                            23 - (n), 24 - (n), 25 - (n), 26 - (n), 27 - (n), 28 - (n), 29 - (n), 30 - (n), 31 - (n))

// Whether every sequence that ends in the block, or is cut by its start, is
// well-formed: Keiser and Lemire's check ("Validating UTF-8 in less than one
// instruction per byte", 2021). Three tables, looked up by the high and low
// halves of each byte and by the high half of the byte after it, each give
// the errors that pair could be; a pair is wrong where all three agree. A
// third or fourth byte must be a continuation, which the tables leave to the
// bytes two and three back.
SABLE_LOOKUP16_TARGET static inline bool lookup16_utf8_fine(sable_bytes16 block, sable_bytes16 previous) {
    enum {
        TOO_SHORT = 1 << 0, TOO_LONG = 1 << 1, OVERLONG_3 = 1 << 2, TOO_LARGE = 1 << 3,
        SURROGATE = 1 << 4, OVERLONG_2 = 1 << 5, TOO_LARGE_1000 = 1 << 6, OVERLONG_4 = 1 << 6,
        TWO_CONTS = 1 << 7, CARRY = TOO_SHORT | TOO_LONG | TWO_CONTS,
    };
    const sable_bytes16 firstHigh = {
        TOO_LONG, TOO_LONG, TOO_LONG, TOO_LONG, TOO_LONG, TOO_LONG, TOO_LONG, TOO_LONG,
        TWO_CONTS, TWO_CONTS, TWO_CONTS, TWO_CONTS,
        TOO_SHORT | OVERLONG_2,
        TOO_SHORT,
        TOO_SHORT | OVERLONG_3 | SURROGATE,
        TOO_SHORT | TOO_LARGE | TOO_LARGE_1000 | OVERLONG_4,
    };
    const sable_bytes16 firstLow = {
        CARRY | OVERLONG_3 | OVERLONG_2 | OVERLONG_4,
        CARRY | OVERLONG_2,
        CARRY,
        CARRY,
        CARRY | TOO_LARGE,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000 | SURROGATE,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
        CARRY | TOO_LARGE | TOO_LARGE_1000,
    };
    const sable_bytes16 secondHigh = {
        TOO_SHORT, TOO_SHORT, TOO_SHORT, TOO_SHORT, TOO_SHORT, TOO_SHORT, TOO_SHORT, TOO_SHORT,
        TOO_LONG | OVERLONG_2 | TWO_CONTS | OVERLONG_3 | TOO_LARGE_1000 | OVERLONG_4,
        TOO_LONG | OVERLONG_2 | TWO_CONTS | OVERLONG_3 | TOO_LARGE,
        TOO_LONG | OVERLONG_2 | TWO_CONTS | SURROGATE | TOO_LARGE,
        TOO_LONG | OVERLONG_2 | TWO_CONTS | SURROGATE | TOO_LARGE,
        TOO_SHORT, TOO_SHORT, TOO_SHORT, TOO_SHORT,
    };

    sable_bytes16 one = SABLE_BEHIND(block, previous, 1);
    sable_bytes16 special = lookup16(firstHigh, one >> 4) & lookup16(firstLow, one & 0x0F) & lookup16(secondHigh, block >> 4);
    sable_bytes16 two = SABLE_BEHIND(block, previous, 2);
    sable_bytes16 three = SABLE_BEHIND(block, previous, 3);
    sable_bytes16 continuing = (sable_bytes16)((two >= 0xE0) | (three >= 0xF0)) & 0x80;
    return !any16((sable_mask16)(continuing ^ special));
}

// How many of the bytes, sixteen at a time, are well-formed, but for a
// sequence that the last of them may cut short.
SABLE_LOOKUP16_TARGET static int64_t utf8_fine_blocks(const uint8_t *bytes, int64_t length) {
    int64_t i = 0;
    sable_bytes16 previous = { 0 };
    while (i + 16 <= length) {
        sable_bytes16 block = load16((const char *)bytes + i);
        if (!any16((sable_mask16)(block & 0x80))) {
            // ASCII, the usual block: fine unless the one before ends
            // in a sequence it cuts short.
            if (previous[15] >= 0xC0 || previous[14] >= 0xE0 || previous[13] >= 0xF0) {
                break;
            }

            // And those that follow it, with nothing to carry between them.
            do {
                i += 16;
            } while (i + 16 <= length && !any16((sable_mask16)(load16((const char *)bytes + i) & (uint8_t)0x80)));
            previous = (sable_bytes16){ 0 };
            continue;
        }

        if (!lookup16_utf8_fine(block, previous)) {
            break;
        }

        previous = block;
        i += 16;
    }

    return i;
}

#ifdef SABLE_LOOKUP16_ASKED
static bool lookup16_available(void) {
    static int known = -1;
    int available = __atomic_load_n(&known, __ATOMIC_RELAXED);
    if (available < 0) {
        unsigned a, b, c, d;
        available = __get_cpuid(1, &a, &b, &c, &d) && (c >> 9 & 1);
        __atomic_store_n(&known, available, __ATOMIC_RELAXED);
    }

    return available;
}
#else
static bool lookup16_available(void) {
    return true;
}
#endif
#endif

static int64_t first_invalid_utf8(const uint8_t *bytes, int64_t length) {
    int64_t i = 0;
#ifdef SABLE_LOOKUP16
    if (length >= 16 && lookup16_available()) {
        i = utf8_fine_blocks(bytes, length);

        // Everything before 'i' is well-formed but for a sequence the block's
        // start may cut: back to where that sequence starts.
        int64_t start = i < 3 ? 0 : i - 3;
        while (start < i && (bytes[start] & 0xC0) == 0x80) {
            start++;
        }

        i = start;
    }
#endif
    while (i < length) {
        if (i + 16 <= length && !any16((sable_mask16)(load16((const char *)bytes + i) & (uint8_t)0x80))) {
            i += 16;
            continue;
        }

        if (bytes[i] < 0x80) {
            i++;
            continue;
        }

        int width = utf8_sequence(bytes, i, length);
        if (width == 0) {
            return i;
        }

        i += width;
    }

    return -1;
}

bool sable_string_buffer_valid(const char *bytes, int64_t length) {
    return first_invalid_utf8((const uint8_t *)bytes, length) < 0;
}

// Where the scalar first occurs in the bytes, or null: its UTF-8 encoding
// searched for byte for byte (Searching, above), which, as UTF-8 is
// self-synchronising, is found only where the whole scalar is. A value that
// is no scalar's is found nowhere.
static const char *find_scalar(const char *bytes, int64_t length, int32_t scalar) {
    if (scalar < 0 || scalar > 0x10FFFF) {
        return NULL;
    }

    char needle[4];
    return find_bytes(bytes, length, needle, encode(scalar, needle));
}

int64_t sable_string_index_of(const SableString *s, int32_t scalar) {
    const char *found = find_scalar(s->bytes, s->length, scalar);
    if (found == NULL) {
        return -1;
    }

    // Of an ASCII string, scalars are bytes: nothing to count.
    int64_t offset = found - s->bytes;
    return s->count == s->length ? offset : count_scalars(s->bytes, offset);
}

bool sable_string_contains(const SableString *s, int32_t scalar) {
    return find_scalar(s->bytes, s->length, scalar) != NULL;
}

// Unicode's White_Space property (PropList.txt, 16.0): the scalars
// Char.isWhitespace, generated from the same file, answers true for.
// Trimming is the runtime's, so it keeps its own copy of this short list.
static bool is_white_space(int32_t c) {
    return (c >= 0x09 && c <= 0x0D) || c == 0x20 || c == 0x85 || c == 0xA0 || c == 0x1680
        || (c >= 0x2000 && c <= 0x200A) || c == 0x2028 || c == 0x2029 || c == 0x202F || c == 0x205F || c == 0x3000;
}

SableString *sable_string_trimmed(const SableString *s) {
    int64_t start = 0;
    int64_t end = s->length;
    int64_t width;
    while (start < end && is_white_space(decode(s->bytes + start, &width))) {
        start += width;
    }

    while (end > start) {
        int64_t last = end - 1;
        while (is_continuation(s->bytes[last])) {
            last--;
        }

        if (!is_white_space(decode(s->bytes + last, &width))) {
            break;
        }

        end = last;
    }

    return make_string(s->bytes + start, end - start);
}

SableString *sable_string_from_char(int32_t scalar) {
    char bytes[4];
    return make_string(bytes, encode(scalar, bytes));
}

// Digits written straight into the string, not through snprintf: an
// interpolated number is common, and the format machinery is most of its cost.
static SableString *string_from_magnitude(uint64_t magnitude, bool negative) {
    int length = count_digits(magnitude) + negative;
    SableString *string = new_string(length, length);
    write_digits(magnitude, string->bytes + length);
    if (negative) {
        string->bytes[0] = '-';
    }

    return string;
}

SableString *sable_string_from_int(int64_t value) {
    return string_from_magnitude(value < 0 ? 0 - (uint64_t)value : (uint64_t)value, value < 0);
}

static SableString *make_ascii(const char *text, int length) {
    return make_counted(text, length, length);
}

SableString *sable_string_from_f64(double value) {
    char text[FLOAT_TEXT];
    return make_ascii(text, format_f64(value, text));
}

SableString *sable_string_from_f32(float value) {
    char text[FLOAT_TEXT];
    return make_ascii(text, format_f32(value, text));
}

// A finite float rounded to the nearest half (ties to even) and widened
// back: what '(float)(_Float16)value' is, done by hand, since not every
// target has _Float16 in C (WebAssembly has not).
static float round_to_half(float value) {
    uint32_t bits;
    memcpy(&bits, &value, sizeof bits);
    uint32_t sign = bits & 0x80000000u;
    float magnitude = fabsf(value);
    float rounded;
    if (magnitude >= 65520.0f) {
        // Past the largest half and the halfway point beyond it.
        rounded = INFINITY;
    } else if (magnitude < 0x1p-14f) {
        // A subnormal half: a multiple of 2^-24, which the scaling keeps exact.
        rounded = rintf(magnitude * 0x1p24f) * 0x1p-24f;
    } else {
        // A normal one keeps ten of the float's 23 fraction bits.
        uint32_t kept = ((bits & 0x7fffffffu) + 0x0fffu + ((bits >> 13) & 1u)) & ~0x1fffu;
        memcpy(&rounded, &kept, sizeof rounded);
    }

    return sign != 0 ? -rounded : rounded;
}

// F16 the same way, against a half: 0.1, not 0.0999755859375. It comes as
// the float it widens to exactly; the digits are the fewest that round back
// to it as a half, and five always do.
static int format_f16(float value, char *text) {
    int special = format_special(value, text);
    if (special != 0) {
        return special;
    }

    char scientific[FLOAT_TEXT];
    for (int precision = 1; precision <= 5; precision++) {
        snprintf(scientific, sizeof scientific, "%.*e", precision - 1, (double)value);
        if (precision == 5 || round_to_half(strtof(scientific, NULL)) == value) {
            break;
        }
    }

    return layout_float(value < 0, decimal_of_scientific(scientific), text);
}

SableString *sable_string_from_f16(float value) {
    char text[FLOAT_TEXT];
    return make_ascii(text, format_f16(value, text));
}

// A 128-bit integer arrives as its two halves, low first, and is written in
// decimal from the magnitude up.
static void format_128(uint64_t low, uint64_t high, bool is_signed, char *text, size_t size) {
    unsigned __int128 magnitude = ((unsigned __int128)high << 64) | low;
    bool negative = is_signed && (int64_t)high < 0;
    if (negative) {
        magnitude = 0 - magnitude;
    }

    char digits[48];
    char *end = digits + sizeof digits, *start = end;

    // Nineteen digits at a time, as many as 64 bits hold.
    const uint64_t power = 10000000000000000000u;
    while (magnitude >= power) {
        end -= 19;
        start = write_digits((uint64_t)(magnitude % power), start);
        magnitude /= power;
        while (start > end) {
            *--start = '0';
        }
    }

    start = write_digits((uint64_t)magnitude, start);
    end = digits + sizeof digits;
    if (negative) {
        *--start = '-';
    }

    snprintf(text, size, "%.*s", (int)(end - start), start);
}

SableString *sable_string_from_i128(uint64_t low, uint64_t high) {
    char text[48];
    format_128(low, high, true, text, sizeof text);
    return make_cstring(text);
}

SableString *sable_string_from_u128(uint64_t low, uint64_t high) {
    char text[48];
    format_128(low, high, false, text, sizeof text);
    return make_cstring(text);
}

SableString *sable_string_from_uint(uint64_t value) {
    return string_from_magnitude(value, false);
}

// ---- A number's text in the frame
//
// Where the compiler found that nothing keeps a number's text past the
// function that made it (docs/04 §3.7), it is written into the caller's
// frame: 'memory' is the room of a string's header and SABLE_FRAME_TEXT
// bytes more, enough for any integer of 64 bits and any F64. Like every
// object made there, it is never freed, and its last release only ends it.
// It is ASCII, so no scalar position is ever remembered for it.

enum { SABLE_FRAME_TEXT = 32 };
_Static_assert(FLOAT_TEXT <= SABLE_FRAME_TEXT, "an F64's text fits in a frame's string");

static SableString *frame_header(void *memory, int length) {
    SableString *string = sable_stack_object(memory, &sable_string_metadata, (int64_t)sizeof(SableString));
    string->length = length;
    string->count = length;
    return string;
}

static SableString *frame_magnitude(void *memory, uint64_t magnitude, bool negative) {
    int length = count_digits(magnitude) + negative;
    SableString *string = frame_header(memory, length);
    write_digits(magnitude, string->bytes + length);
    if (negative) {
        string->bytes[0] = '-';
    }

    return string;
}

SableString *sable_string_from_int_in(void *memory, int64_t value) {
    return frame_magnitude(memory, value < 0 ? 0 - (uint64_t)value : (uint64_t)value, value < 0);
}

SableString *sable_string_from_uint_in(void *memory, uint64_t value) {
    return frame_magnitude(memory, value, false);
}

static int format_bf16(float value, char *text);

static SableString *frame_text(void *memory, const char *text, int length) {
    SableString *string = frame_header(memory, length);
    memcpy(string->bytes, text, (size_t)length);
    return string;
}

SableString *sable_string_from_f64_in(void *memory, double value) {
    char text[FLOAT_TEXT];
    return frame_text(memory, text, format_f64(value, text));
}

// A narrower float, as the float it widens to exactly.
SableString *sable_string_from_f32_in(void *memory, float value) {
    char text[FLOAT_TEXT];
    return frame_text(memory, text, format_f32(value, text));
}

SableString *sable_string_from_f16_in(void *memory, float value) {
    char text[FLOAT_TEXT];
    return frame_text(memory, text, format_f16(value, text));
}

SableString *sable_string_from_bf16_in(void *memory, float value) {
    char text[FLOAT_TEXT];
    return frame_text(memory, text, format_bf16(value, text));
}

SableString *sable_string_from_bool(bool value) {
    return make_cstring(value ? "true" : "false");
}

// An optional sign and decimal digits, and nothing else.
bool sable_string_to_int(const SableString *s, int64_t *out) {
    char text[32];
    int64_t i = s->length > 0 && (s->bytes[0] == '+' || s->bytes[0] == '-') ? 1 : 0;
    if (i >= s->length || s->length >= (int64_t)sizeof text) {
        return false;
    }

    for (int64_t j = i; j < s->length; j++) {
        if (s->bytes[j] < '0' || s->bytes[j] > '9') {
            return false;
        }
    }

    memcpy(text, s->bytes, (size_t)s->length);
    text[s->length] = '\0';
    errno = 0;
    long long value = strtoll(text, NULL, 10);
    if (errno == ERANGE) {
        return false;
    }

    *out = value;
    return true;
}

// A decimal number that is finite as a double, rounded to the nearest one.
bool sable_string_to_f64(const SableString *s, int64_t from, int64_t to, double *out) {
    return parse_f64(s->bytes + from, to - from, out);
}

bool sable_string_to_f32(const SableString *s, int64_t from, int64_t to, float *out) {
    return parse_f32(s->bytes + from, to - from, out);
}

int64_t sable_char_to_int(int32_t c) {
    return c;
}

// The scalar for a code point, if it is one: not a surrogate, not past U+10FFFF.
bool sable_char_from_int(int64_t code, int32_t *out) {
    if (code < 0 || code > 0x10FFFF || (code >= 0xD800 && code <= 0xDFFF)) {
        *out = 0;
        return false;
    }

    *out = (int32_t)code;
    return true;
}

bool sable_char_is_digit(int32_t c) {
    return c >= '0' && c <= '9';
}

void sable_print_int(int64_t value) {
    printf("%lld\n", (long long)value);
}

void sable_print_uint(uint64_t value) {
    printf("%llu\n", (unsigned long long)value);
}

void sable_print_i128(uint64_t low, uint64_t high) {
    char text[48];
    format_128(low, high, true, text, sizeof text);
    puts(text);
}

void sable_print_u128(uint64_t low, uint64_t high) {
    char text[48];
    format_128(low, high, false, text, sizeof text);
    puts(text);
}

void sable_print_f16(float value) {
    char text[FLOAT_TEXT];
    text[format_f16(value, text)] = '\0';
    puts(text);
}

void sable_print_char(int32_t scalar) {
    char bytes[5];
    int length = encode(scalar, bytes);
    bytes[length] = '\n';
    fwrite(bytes, 1, (size_t)length + 1, stdout);
}

void sable_print_f32(float value) {
    char text[FLOAT_TEXT];
    text[format_f32(value, text)] = '\0';
    puts(text);
}

void sable_print_f64(double value) {
    char text[FLOAT_TEXT];
    text[format_f64(value, text)] = '\0';
    puts(text);
}

void sable_print_bool(bool value) {
    fputs(value ? "true\n" : "false\n", stdout);
}

// BF16: a float's top sixteen bits, rounded to nearest, ties to even, as
// LLVM narrows a float to a bfloat; a NaN stays one.
static float round_to_bf16(float value) {
    if (isnan(value)) {
        return value;
    }
    uint32_t bits;
    memcpy(&bits, &value, sizeof bits);
    bits = (bits + 0x7fffu + ((bits >> 16) & 1u)) & 0xffff0000u;
    float rounded;
    memcpy(&rounded, &bits, sizeof rounded);
    return rounded;
}

// BF16 the way F16 is written: the fewest digits that round back to it as a
// bfloat, which four always are. It comes as the float it widens to exactly.
static int format_bf16(float value, char *text) {
    int special = format_special(value, text);
    if (special != 0) {
        return special;
    }

    char scientific[FLOAT_TEXT];
    for (int precision = 1; precision <= 4; precision++) {
        snprintf(scientific, sizeof scientific, "%.*e", precision - 1, (double)value);
        if (precision == 4 || round_to_bf16(strtof(scientific, NULL)) == value) {
            break;
        }
    }

    return layout_float(value < 0, decimal_of_scientific(scientific), text);
}

SableString *sable_string_from_bf16(float value) {
    char text[FLOAT_TEXT];
    return make_ascii(text, format_bf16(value, text));
}

void sable_print_bf16(float value) {
    char text[FLOAT_TEXT];
    text[format_bf16(value, text)] = '\0';
    puts(text);
}
