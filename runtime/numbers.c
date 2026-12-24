// Numbers as decimal text, for what the released compiler that builds
// compiler/ compiles: its programs call these for a number's text, where those
// of the compiler here call Sable.Core's (NumberText.sb, #872), which gives the
// same. Left out otherwise (SABLE_SINCE_0_26, memory.c); once a release that has
// NumberText.sb is pinned, this file, number_tables.h and what writes that in
// tools/float-tables.py go.

#include "number_tables.h"

// ---- Integers ---------------------------------------------------------------

static const char digit_pairs[201] =
    "00010203040506070809101112131415161718192021222324252627282930313233343536373839404142434445464748495051525354555657585960616263646566676869"
    "707172737475767778798081828384858687888990919293949596979899";

// The digits of a number, two at a time, ending before 'end'; where they start.
static inline char *write_digits(uint64_t value, char *end) {
    while (value >= 100) {
        uint64_t rest = value / 100;
        end -= 2;
        memcpy(end, digit_pairs + 2 * (value - rest * 100), 2);
        value = rest;
    }

    if (value >= 10) {
        end -= 2;
        memcpy(end, digit_pairs + 2 * value, 2);
    } else {
        *--end = (char)('0' + value);
    }

    return end;
}

// A number below 10^19 is as long as its bits say, give or take one digit.
static inline int count_digits(uint64_t value) {
    static const uint64_t powers[] = {
        0, 10, 100, 1000, 10000, 100000, 1000000, 10000000, 100000000, 1000000000, 10000000000, 100000000000,
        1000000000000, 10000000000000, 100000000000000, 1000000000000000, 10000000000000000, 100000000000000000,
        1000000000000000000, 10000000000000000000u,
    };
    int bits = 64 - __builtin_clzll(value | 1);
    int estimate = bits * 1233 >> 12;
    return estimate + (value >= powers[estimate]);
}

// ---- Writing floats ---------------------------------------------------------

// A finite positive float as decimal: digits * 10^exponent.
typedef struct {
    uint64_t digits;
    int32_t exponent;
} Decimal;

// Both floors, for every exponent of ten or two that a double has.
static inline int32_t floor_log2_power_of_ten(int32_t e) {
    return (int32_t)(((int64_t)e * 1741647) >> 19);
}

static inline int32_t floor_log10_power_of_two(int32_t e) {
    return (int32_t)(((int64_t)e * 1262611) >> 22);
}

// Of 3/4 * 2^e.
static inline int32_t floor_log10_three_quarters(int32_t e) {
    return (int32_t)(((int64_t)e * 1262611 - 524031) >> 22);
}

// The high 64 bits of a 128 by 64-bit product, its last bit set if what is
// below is more than the rounding of the power can account for.
static inline uint64_t round_to_odd(const uint64_t power[2], uint64_t factor) {
    unsigned __int128 low = (unsigned __int128)power[1] * factor;
    unsigned __int128 high = (unsigned __int128)power[0] * factor + (uint64_t)(low >> 64);
    return (uint64_t)(high >> 64) | ((uint64_t)high > 1);
}

// The shortest decimal between the midpoints to a float's neighbours, the
// nearest to the float where there are more, for a float significand * 2^exponent:
// R. Giulietti's Schubfach ("The Schubfach way to render doubles", 2020). With k
// the floor of log10 of what is between the midpoints, one at most of the
// multiples of 10^(k + 1) is between them, and one at least of 10^k's. The
// midpoints are too when the significand is even, as text at one reads back as
// the even neighbour.
//
// A power of two is 'close_below': its neighbour below is half as far as the one
// above, so the midpoint there is a quarter of the spacing away, not half.
static Decimal shortest_decimal(uint64_t significand, int32_t exponent, bool close_below) {
    uint64_t odd = significand & 1;
    int32_t k = close_below ? floor_log10_three_quarters(exponent) : floor_log10_power_of_two(exponent);
    int32_t shift = exponent + floor_log2_power_of_ten(-k) + 1;
    const uint64_t *power = powers_of_ten[-k - POWER_LEAST];

    // Four times the value and its midpoints, over 10^k.
    uint64_t four = significand << 2;
    uint64_t lower = round_to_odd(power, (four - 2 + close_below) << shift);
    uint64_t value = round_to_odd(power, four << shift);
    uint64_t upper = round_to_odd(power, (four + 2) << shift);
    lower += odd;
    upper -= odd;
    uint64_t s = value >> 2;
    uint64_t ten = s / 10;
    bool ten_down = lower <= 40 * ten, ten_up = 40 * ten + 40 <= upper;
    if (s >= 10 && ten_down != ten_up) {
        Decimal decimal = { ten + ten_up, k + 1 };
        return decimal;
    }

    bool down = lower <= 4 * s, up = 4 * s + 4 <= upper;
    if (down == up) {
        uint64_t middle = 4 * s + 2;
        up = value > middle || (value == middle && (s & 1) != 0);
    }

    Decimal decimal = { s + up, k };
    return decimal;
}

// Whether a finite float other than zero is written as a decimal of its own
// digits: an integer below 2^53, between whose neighbours there is no shorter
// decimal but its own without its trailing zeros, as they are at most one away.
static inline bool small_integer(double magnitude, Decimal *decimal) {
    if (magnitude >= 9007199254740992.0 || (double)(uint64_t)magnitude != magnitude) {
        return false;
    }

    decimal->digits = (uint64_t)magnitude;
    decimal->exponent = 0;
    return true;
}

// A decimal laid out the way Python's repr does: plain decimal with a point
// for exponents -4 through 15 (100.0, 4.0, -0.0, 0.0001), and scientific
// outside them (1e+20, 1.5e-07). The point keeps a whole float from reading as
// an integer. The interpreter formats the same way. How many bytes.
static int layout_float(bool negative, Decimal decimal, char *text) {
    uint64_t n = decimal.digits;
    int32_t exponent = decimal.exponent;
    while (n >= 10 && n % 10 == 0) {
        n /= 10;
        exponent++;
    }

    char *out = text;
    if (negative) {
        *out++ = '-';
    }

    int count = count_digits(n);
    // The exponent of the first digit.
    int first = count - 1 + exponent;
    if (first < -4 || first >= 16) {
        // The digits a place on, and then the first one back over the point.
        write_digits(n, out + 1 + count);
        out[0] = out[1];
        if (count > 1) {
            out[1] = '.';
            out += count + 1;
        } else {
            out++;
        }

        *out++ = 'e';
        *out++ = first < 0 ? '-' : '+';
        int size = first < 0 ? -first : first;
        if (size >= 100) {
            *out++ = (char)('0' + size / 100);
            size %= 100;
        }

        memcpy(out, digit_pairs + 2 * size, 2);
        return (int)(out + 2 - text);
    }

    if (first < 0) {
        memcpy(out, "0.0000", 6);
        out += 1 - first;
        write_digits(n, out + count);
        return (int)(out + count - text);
    }

    if (exponent >= 0) {
        write_digits(n, out + count);
        out += count;
        memset(out, '0', (size_t)exponent);
        out += exponent;
        memcpy(out, ".0", 2);
        return (int)(out + 2 - text);
    }

    // The digits a place on, and then those before the point back over it.
    write_digits(n, out + 1 + count);
    memmove(out, out + 1, (size_t)first + 1);
    out[first + 1] = '.';
    return (int)(out + 1 + count - text);
}

// NaN, an infinity or a zero, which have no digits to find; 0 for another.
static int format_special(double value, char *text) {
    const char *special;
    if (isnan(value)) {
        special = "nan";
    } else if (value == 0) {
        special = signbit(value) ? "-0.0" : "0.0";
    } else if (isinf(value)) {
        special = value > 0 ? "inf" : "-inf";
    } else {
        return 0;
    }

    size_t length = strlen(special);
    memcpy(text, special, length);
    return (int)length;
}

// What a float's text fits in: a sign, 17 digits, a point and an exponent.
enum { FLOAT_TEXT = 32 };

// A float is written as its shortest digits that read back as it, the nearest
// to it of those of as many digits: 0.1, not 0.10000000000000001. How many bytes.
static int format_f64(double value, char *text) {
    int special = format_special(value, text);
    if (special != 0) {
        return special;
    }

    uint64_t bits;
    memcpy(&bits, &value, sizeof bits);
    uint64_t fraction = bits & 0xfffffffffffffu;
    int32_t exponent = (int32_t)(bits >> 52 & 0x7ff);
    double magnitude = fabs(value);
    Decimal decimal;
    if (small_integer(magnitude, &decimal)) {
        return layout_float(value < 0, decimal, text);
    }

    bool close_below = fraction == 0 && exponent > 1;
    if (exponent != 0) {
        fraction |= 0x10000000000000u;
    } else {
        exponent = 1;
    }

    return layout_float(value < 0, shortest_decimal(fraction, exponent - 1075, close_below), text);
}

// F32 the same way, against a float: 1.1, not 1.10000002.
static int format_f32(float value, char *text) {
    int special = format_special(value, text);
    if (special != 0) {
        return special;
    }

    uint32_t bits;
    memcpy(&bits, &value, sizeof bits);
    uint32_t fraction = bits & 0x7fffffu;
    int32_t exponent = (int32_t)(bits >> 23 & 0xff);
    float magnitude = fabsf(value);
    Decimal decimal;
    if (magnitude < 16777216.0f && small_integer(magnitude, &decimal)) {
        return layout_float(value < 0, decimal, text);
    }

    bool close_below = fraction == 0 && exponent > 1;
    if (exponent != 0) {
        fraction |= 0x800000u;
    } else {
        exponent = 1;
    }

    return layout_float(value < 0, shortest_decimal(fraction, exponent - 150, close_below), text);
}

// A float of fewer bits, F16 or BF16, against its own neighbours: 0.1 for the
// half 0.0999755859375. It comes as the F32 it widens to exactly; 'precision' is
// the bits of its significand, the leading one among them, and 'least' the
// exponent of two of its least normal number.
static int format_narrow(float value, int32_t precision, int32_t least, char *text) {
    int special = format_special(value, text);
    if (special != 0) {
        return special;
    }

    uint32_t bits;
    memcpy(&bits, &value, sizeof bits);
    uint32_t fraction = bits & 0x7fffffu;
    int32_t exponent = (int32_t)(bits >> 23 & 0xff);
    if (exponent != 0) {
        fraction |= 0x800000u;
    } else {
        exponent = 1;
    }

    // The spacing of its neighbours, 2^spacing: below the least normal number
    // it stays what it is there.
    exponent -= 150;
    int32_t spacing = exponent + 24 - precision, finest = least + 1 - precision;
    bool close_below = fraction == 0x800000u && spacing > finest;
    spacing = spacing > finest ? spacing : finest;
    return layout_float(value < 0, shortest_decimal(fraction >> (spacing - exponent), spacing, close_below), text);
}

// ---- Strings of them -------------------------------------------------------

_Static_assert(FLOAT_TEXT <= SABLE_FRAME_TEXT, "an F64's text fits in a frame's string");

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

SableString *sable_string_from_f64(double value) {
    char text[FLOAT_TEXT];
    return sable_string_from_ascii(text, format_f64(value, text));
}

SableString *sable_string_from_f32(float value) {
    char text[FLOAT_TEXT];
    return sable_string_from_ascii(text, format_f32(value, text));
}

// F16 the same way, against a half: 0.1, not 0.0999755859375.
static int format_f16(float value, char *text) {
    return format_narrow(value, 11, -14, text);
}

SableString *sable_string_from_f16(float value) {
    char text[FLOAT_TEXT];
    return sable_string_from_ascii(text, format_f16(value, text));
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

// BF16, a float's top sixteen bits, the way F16 is written.
static int format_bf16(float value, char *text) {
    return format_narrow(value, 8, -126, text);
}

SableString *sable_string_from_bf16(float value) {
    char text[FLOAT_TEXT];
    return sable_string_from_ascii(text, format_bf16(value, text));
}

static SableString *frame_magnitude(void *memory, uint64_t magnitude, bool negative) {
    int length = count_digits(magnitude) + negative;
    SableString *string = sable_string_in_frame(memory, length);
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

static SableString *frame_text(void *memory, const char *text, int length) {
    SableString *string = sable_string_in_frame(memory, length);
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
