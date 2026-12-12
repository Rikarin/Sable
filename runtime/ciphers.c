// ChaCha20 and Poly1305 in whatever vectors there are, for Sable.Crypto's
// ChaCha20-Poly1305; and the cipher of the runtime's own generator of random
// bytes (below). AES and its modes, and GHASH, are Sable.Crypto's, over the
// processor's instructions (AesInstructions.sb).
//
// As with Montgomery's product (crypto.c), the portable code is
// Sable.Crypto's, each kernel does exactly what it does, and none branches or
// indexes on the key or the data: only on their lengths.

#if defined(SABLE_CRYPTO_ARM64) || defined(SABLE_CRYPTO_X64)

// What 'kind' names. Sable.Crypto's Cipher has the same.
enum {
    SABLE_CIPHER_POLY_SEAL = 17,    // 'work' is the nonce's 12 bytes; the tag is made 16 bytes on
    SABLE_CIPHER_POLY_OPEN = 18,
};

void sable_secure_zero(void *bytes, int64_t count);

#define SABLE_INLINE static inline __attribute__((always_inline))

// ---- ChaCha20 ---------------------------------------------------------------------------

#define NAME(x) x##_x4
#define TARGET
#define N 4
#include "cipher_chacha.h"

#if defined(SABLE_CRYPTO_ARM64)

// Two registers to a word: the rounds of a block wait for each other more
// than for the registers.
#define NAME(x) x##_x8
#define TARGET
#define N 8
#include "cipher_chacha.h"

#else

#define NAME(x) x##_x8
#define TARGET SABLE_TARGET_AVX2
#define N 8
#include "cipher_chacha.h"

#define NAME(x) x##_x16
#define TARGET SABLE_TARGET_AVX512
#define N 16
#include "cipher_chacha.h"

#endif

// The bytes and the stream from the block 'state' is of on, exclusive or;
// the state is then the next block's.
static void chacha(uint32_t *state, const uint8_t *in, uint8_t *out, int64_t count) {
    int64_t done = 0;
#if defined(SABLE_CRYPTO_X64)
    if (crypto_available() & CRYPTO_WIDE) {
        done += chacha_x16(state, in, out, count);
    }
    if (crypto_available() & CRYPTO_AVX2) {
        done += chacha_x8(state, in + done, out + done, count - done);
    }
#else
    done += chacha_x8(state, in, out, count);
#endif
    done += chacha_x4(state, in + done, out + done, count - done);
    if (done < count) {
        uint8_t stream[256] = {0};
        uint32_t next = state[12];
        chacha_x4(state, stream, stream, 256);
        for (int64_t i = 0; done < count; done++, i++) {
            out[done] = in[done] ^ stream[i];
            state[12] = next + 1 + (uint32_t)(i / 64);
        }

        sable_secure_zero(stream, sizeof stream);
    }
}

static void chacha_state(uint32_t *state, const uint8_t *key, uint32_t number, const uint8_t *nonce) {
    static const uint32_t constants[4] = {0x61707865, 0x3320646e, 0x79622d32, 0x6b206574};
    memcpy(state, constants, 16);
    memcpy(state + 4, key, 32);
    state[12] = number;
    memcpy(state + 13, nonce, 12);
}

// ---- Poly1305 ---------------------------------------------------------------------------

#define SABLE_POLY_MASK 0xFFFFFFFFFFF

// The sum and r in limbs of 44, 44 and 42 bits; r's powers, as far as they
// have been wanted, in limbs of 26.
typedef struct {
    uint64_t h[3];
    uint64_t r[3];
    uint64_t pad[2];
    uint64_t last[3];       // the last power made
    uint32_t power[16][5];
    int powers;
} Poly1305;

static void poly1305_limbs(uint32_t *limbs, const uint64_t *h) {
    const uint64_t mask = 0x3FFFFFF;
    limbs[0] = (uint32_t)(h[0] & mask);
    limbs[1] = (uint32_t)((h[0] >> 26 | h[1] << 18) & mask);
    limbs[2] = (uint32_t)(h[1] >> 8 & mask);
    limbs[3] = (uint32_t)((h[1] >> 34 | h[2] << 10) & mask);
    limbs[4] = (uint32_t)(h[2] >> 16);
}

static void poly1305_start(Poly1305 *poly, const uint8_t *key) {
    uint64_t low, high;
    memcpy(&low, key, 8);
    memcpy(&high, key + 8, 8);
    memcpy(poly->pad, key + 16, 16);
    low &= 0x0FFFFFFC0FFFFFFF, high &= 0x0FFFFFFC0FFFFFFC;
    poly->r[0] = low & SABLE_POLY_MASK;
    poly->r[1] = (low >> 44 | high << 20) & SABLE_POLY_MASK;
    poly->r[2] = high >> 24;
    memcpy(poly->last, poly->r, sizeof poly->r);
    memset(poly->h, 0, sizeof poly->h);
    poly1305_limbs(poly->power[0], poly->r);
    poly->powers = 1;
}

// h * r, its limbs carried: the first two are then less than 2^44, and the
// third at most one more than 42 bits are.
SABLE_INLINE void poly1305_multiply(uint64_t *h, const uint64_t *r) {
    typedef unsigned __int128 Wide;
    uint64_t s1 = r[1] * 20, s2 = r[2] * 20;
    Wide d0 = (Wide)h[0] * r[0] + (Wide)h[1] * s2 + (Wide)h[2] * s1;
    Wide d1 = (Wide)h[0] * r[1] + (Wide)h[1] * r[0] + (Wide)h[2] * s2;
    Wide d2 = (Wide)h[0] * r[2] + (Wide)h[1] * r[1] + (Wide)h[2] * r[0];
    d1 += (uint64_t)(d0 >> 44);
    d2 += (uint64_t)(d1 >> 44);
    uint64_t carry = (uint64_t)(d2 >> 42);
    h[2] = (uint64_t)d2 & 0x3FFFFFFFFFF;
    uint64_t low = ((uint64_t)d0 & SABLE_POLY_MASK) + carry * 5;
    uint64_t middle = ((uint64_t)d1 & SABLE_POLY_MASK) + (low >> 44);
    h[0] = low & SABLE_POLY_MASK;
    h[1] = middle & SABLE_POLY_MASK;
    h[2] += middle >> 44;
}

static void poly1305_powers(Poly1305 *poly, int count) {
    for (; poly->powers < count; poly->powers++) {
        poly1305_multiply(poly->last, poly->r);
        poly1305_limbs(poly->power[poly->powers], poly->last);
    }
}

// The sum, from limbs of 26 bits with some more in each.
static void poly1305_set(Poly1305 *poly, uint64_t *limb) {
    const uint64_t mask = 0x3FFFFFF;
    for (int pass = 0; pass < 2; pass++) {
        for (int i = 0; i < 4; i++) {
            limb[i + 1] += limb[i] >> 26, limb[i] &= mask;
        }

        limb[0] += (limb[4] >> 26) * 5, limb[4] &= mask;
    }

    // The first may have one bit more again; the sum is of values, not bits.
    uint64_t first = limb[0] + (limb[1] << 26);
    uint64_t second = (first >> 44) + (limb[2] << 8) + (limb[3] << 34 & SABLE_POLY_MASK);
    poly->h[0] = first & SABLE_POLY_MASK;
    poly->h[1] = second & SABLE_POLY_MASK;
    poly->h[2] = (second >> 44) + (limb[3] >> 10) + (limb[4] << 16);
}

static void poly1305_blocks(Poly1305 *poly, const uint8_t *data, int64_t count) {
    uint64_t h[3] = {poly->h[0], poly->h[1], poly->h[2]};
    for (; count >= 16; data += 16, count -= 16) {
        uint64_t low, high;
        memcpy(&low, data, 8);
        memcpy(&high, data + 8, 8);
        h[0] += low & SABLE_POLY_MASK;
        h[1] += (low >> 44 | high << 20) & SABLE_POLY_MASK;
        h[2] += high >> 24 | (uint64_t)1 << 40;
        poly1305_multiply(h, poly->r);
    }

    memcpy(poly->h, h, sizeof h);
}

#if defined(SABLE_CRYPTO_ARM64)

#define NAME(x) x##_x2
#define TARGET
#define L 2
#define FACTOR uint32x2_t
#define FACTOR_OF(v) vmovn_u64((uint64x2_t)(v))
#define FACTOR_ALL(word) vdup_n_u32(word)
#define MULTIPLY(a, b) ((LANES)vmull_u32(a, b))
#define MULTIPLY_ADD(sum, a, b) ((LANES)vmlal_u32((uint64x2_t)(sum), a, b))
#define LOAD_BLOCKS(low, high, p) \
    do { \
        uint8x16_t one = vld1q_u8(p), other = vld1q_u8((p) + 16); \
        low = (LANES)vzip1q_u64(vreinterpretq_u64_u8(one), vreinterpretq_u64_u8(other)); \
        high = (LANES)vzip2q_u64(vreinterpretq_u64_u8(one), vreinterpretq_u64_u8(other)); \
    } while (0)
#define ORDER {0, 1}
#include "cipher_poly.h"

#else

#define NAME(x) x##_x4
#define TARGET SABLE_TARGET_AVX2
#define L 4
#define FACTOR LANES
#define FACTOR_OF(v) (v)
#define FACTOR_ALL(word) ((LANES)_mm256_set1_epi64x(word))
#define MULTIPLY(a, b) ((LANES)_mm256_mul_epu32((__m256i)(a), (__m256i)(b)))
#define MULTIPLY_ADD(sum, a, b) ((sum) + MULTIPLY(a, b))
#define LOAD_BLOCKS(low, high, p) \
    do { \
        __m256i one = _mm256_loadu_si256((const __m256i *)(p)), other = _mm256_loadu_si256((const __m256i *)((p) + 32)); \
        low = (LANES)_mm256_unpacklo_epi64(one, other); \
        high = (LANES)_mm256_unpackhi_epi64(one, other); \
    } while (0)
#define ORDER {0, 2, 1, 3}
#include "cipher_poly.h"

#define NAME(x) x##_x8
#define TARGET SABLE_TARGET_AVX512
#define L 8
#define FACTOR LANES
#define FACTOR_OF(v) (v)
#define FACTOR_ALL(word) ((LANES)_mm512_set1_epi64(word))
#define MULTIPLY(a, b) ((LANES)_mm512_mul_epu32((__m512i)(a), (__m512i)(b)))
#define MULTIPLY_ADD(sum, a, b) ((sum) + MULTIPLY(a, b))
#define LOAD_BLOCKS(low, high, p) \
    do { \
        __m512i one = _mm512_loadu_si512(p), other = _mm512_loadu_si512((p) + 64); \
        low = (LANES)_mm512_unpacklo_epi64(one, other); \
        high = (LANES)_mm512_unpackhi_epi64(one, other); \
    } while (0)
#define ORDER {0, 4, 1, 5, 2, 6, 3, 7}
#include "cipher_poly.h"

#endif

// The bytes, with zeros to a whole block after them, worked into the sum.
static void poly1305(Poly1305 *poly, const uint8_t *data, int64_t count) {
    // Not worth r's powers, for a message that is short.
    if (count >= 512) {
        int64_t done = 0;
#if defined(SABLE_CRYPTO_X64)
        if (crypto_available() & CRYPTO_WIDE) {
            done += poly1305_x8(poly, data, count);
        }
        if (crypto_available() & CRYPTO_AVX2) {
            done += poly1305_x4(poly, data + done, count - done);
        }
#else
        done += poly1305_x2(poly, data, count);
#endif
        data += done, count -= done;
    }

    poly1305_blocks(poly, data, count);
    if (count % 16 != 0) {
        uint8_t last[16] = {0};
        memcpy(last, data + count - count % 16, (size_t)(count % 16));
        poly1305_blocks(poly, last, 16);
    }
}

static void poly1305_finish(Poly1305 *poly, uint8_t *tag) {
    // The sum less the prime, if that is not negative, chosen without a branch.
    uint64_t h0 = poly->h[0], h1 = poly->h[1], h2 = poly->h[2];
    uint64_t carry = h2 >> 42;
    h2 &= 0x3FFFFFFFFFF;
    h0 += carry * 5, carry = h0 >> 44, h0 &= SABLE_POLY_MASK;
    h1 += carry, carry = h1 >> 44, h1 &= SABLE_POLY_MASK;
    h2 += carry, carry = h2 >> 42, h2 &= 0x3FFFFFFFFFF;
    h0 += carry * 5, carry = h0 >> 44, h0 &= SABLE_POLY_MASK;
    h1 += carry;
    uint64_t g0 = h0 + 5;
    carry = g0 >> 44, g0 &= SABLE_POLY_MASK;
    uint64_t g1 = h1 + carry;
    carry = g1 >> 44, g1 &= SABLE_POLY_MASK;
    uint64_t g2 = h2 + carry - ((uint64_t)1 << 42);
    uint64_t smaller = (g2 >> 63) - 1;   // all ones when the prime came off
    h0 = (h0 & ~smaller) | (g0 & smaller);
    h1 = (h1 & ~smaller) | (g1 & smaller);
    h2 = (h2 & ~smaller) | (g2 & smaller);
    uint64_t low = h0 | h1 << 44, high = h1 >> 20 | h2 << 24;
    unsigned __int128 sum = (unsigned __int128)low + poly->pad[0];
    low = (uint64_t)sum;
    high += poly->pad[1] + (uint64_t)(sum >> 64);
    memcpy(tag, &low, 8);
    memcpy(tag + 8, &high, 8);
}

// ChaCha20-Poly1305, RFC 8439: 'work' has the nonce, and 16 bytes on room for the tag.
static void chacha_poly(const uint8_t *key, bool open, uint8_t *work, const uint8_t *ad, int64_t ad_count, const uint8_t *in, uint8_t *out, int64_t count) {
    struct {
        uint32_t state[16];
        uint8_t stream[256];
        Poly1305 poly;
    } secret;
    chacha_state(secret.state, key, 0, work);

    // Poly1305's key is the stream's first block, and what comes after it is
    // the message's: made at once, for that a message is often short.
    memset(secret.stream, 0, sizeof secret.stream);
    chacha_x4(secret.state, secret.stream, secret.stream, sizeof secret.stream);
    poly1305_start(&secret.poly, secret.stream);
    poly1305(&secret.poly, ad, ad_count);
    int64_t first = count < 192 ? count : 192;
    if (open) {
        // The tag's part first, as the ciphertext may be where the plaintext will.
        for (int64_t done = 0; done < count; ) {
            int64_t taken = count - done < 16384 ? count - done : 16384;
            poly1305(&secret.poly, in + done, taken);
            if (done == 0) {
                for (int64_t i = 0; i < first; i++) {
                    out[i] = in[i] ^ secret.stream[64 + i];
                }

                chacha(secret.state, in + first, out + first, taken - first);
            } else {
                chacha(secret.state, in + done, out + done, taken);
            }

            done += taken;
        }
    } else {
        for (int64_t done = 0; done < count; ) {
            int64_t taken = count - done < 16384 ? count - done : 16384;
            if (done == 0) {
                for (int64_t i = 0; i < first; i++) {
                    out[i] = in[i] ^ secret.stream[64 + i];
                }

                chacha(secret.state, in + first, out + first, taken - first);
            } else {
                chacha(secret.state, in + done, out + done, taken);
            }

            poly1305(&secret.poly, out + done, taken);
            done += taken;
        }
    }

    uint64_t lengths[2] = {(uint64_t)ad_count, (uint64_t)count};
    poly1305_blocks(&secret.poly, (const uint8_t *)lengths, 16);
    poly1305_finish(&secret.poly, work + 16);
    sable_secure_zero(&secret, sizeof secret);
}

#endif

// ---- Choosing ---------------------------------------------------------------------------

// What 'kind' says done to the 'count' bytes at 'in', to those at 'out', which
// are the same ones or none of them; false, with nothing done, when there is
// no kernel for it here.
static bool cipher_run(int64_t kind, void *key, uint8_t *work, const uint8_t *ad, int64_t ad_count, const uint8_t *in, uint8_t *out, int64_t count) {
#if defined(SABLE_CRYPTO_ARM64) || defined(SABLE_CRYPTO_X64)
    if (!(crypto_available() & CRYPTO_VECTORS)) {
        return false;
    }

    switch (kind) {
        case SABLE_CIPHER_POLY_SEAL: chacha_poly(key, false, work, ad, ad_count, in, out, count); return true;
        case SABLE_CIPHER_POLY_OPEN: chacha_poly(key, true, work, ad, ad_count, in, out, count); return true;
    }
#else
    (void)kind, (void)key, (void)work, (void)ad, (void)ad_count, (void)in, (void)out, (void)count;
#endif
    return false;
}

// The same of slices of bytes (each its buffer, where it starts in it, and how
// many), the input where the output is when it starts at -1.
bool sable_crypto_cipher(int64_t kind, void *key, uint8_t *work, const SableArray *ad, int64_t ad_start, int64_t ad_count, const SableArray *in, int64_t in_start, int64_t count, uint8_t *out) {
    return cipher_run(kind, key, work, slice_bytes(ad, ad_start), ad_count, in_start < 0 ? out : slice_bytes(in, in_start), out, count);
}

// ---- The system's random bytes, in the process ----------------------------------------
//
// On Linux the kernel's getrandom gives a few hundred megabytes a second,
// each call a system call, where .NET draws from OpenSSL's generator in the
// process (AES-256 in counter mode, seeded by the kernel), as macOS's
// arc4random and Windows' BCryptGenRandom are generators in the process. So
// here, with AES in the processor, each thread has such a generator of its
// own (#598): a key and a counter from the kernel, the stream of them, and
// after each request a new key taken from the stream before anything else is
// given ("fast key erasure", as OpenBSD's arc4random and Linux's vDSO
// getrandom), so that what was given cannot be made again from what is left.
// It is seeded by the kernel again after each mebibyte, and after a fork:
// the count of forks moves on in a child, by pthread_atfork and where a page
// the kernel wipes in a child (MADV_WIPEONFORK) is found wiped, so that a
// child never gives its parent's bytes. Elsewhere, and without AES, false:
// random.c asks the system each time.

#if defined(__linux__) && (defined(SABLE_CRYPTO_ARM64) || defined(SABLE_CRYPTO_X64))

// ---- AES-256 in counter mode, the generator's ----------------------------------------
//
// The generator is C's, the runtime's own source of random bytes below the
// language (each thread's, seeded again after a fork, for random.c), so its
// cipher is here with it: AES-256's key expansion and its stream, by the
// processor's instructions. It is not Sable.Crypto's AES, which is Sable's.

typedef struct {
    uint8_t keys[240];   // fifteen round keys
} StreamKey;

static inline uint32_t load_big32(const uint8_t *bytes) {
    uint32_t word;
    memcpy(&word, bytes, 4);
    return __builtin_bswap32(word);
}

static inline void store_big32(uint8_t *bytes, uint32_t word) {
    word = __builtin_bswap32(word);
    memcpy(bytes, &word, 4);
}

#if defined(SABLE_CRYPTO_ARM64)

#if defined(__clang__)
#define SABLE_TARGET_AES __attribute__((target("aes")))
#else
#define SABLE_TARGET_AES __attribute__((target("+crypto")))
#endif

typedef uint8x16_t Block;

SABLE_TARGET_AES SABLE_INLINE Block block_load(const uint8_t *p) { return vld1q_u8(p); }
SABLE_TARGET_AES SABLE_INLINE void block_store(uint8_t *p, Block b) { vst1q_u8(p, b); }

// AESE adds the key first, so a round has the key the one before does on x86.
#define SABLE_ROUND_BEFORE 1
SABLE_TARGET_AES SABLE_INLINE Block block_start(Block b, Block key) { (void)key; return b; }
SABLE_TARGET_AES SABLE_INLINE Block block_round(Block b, Block before) { return vaesmcq_u8(vaeseq_u8(b, before)); }
SABLE_TARGET_AES SABLE_INLINE Block block_last(Block b, Block before, Block last) { return veorq_u8(vaeseq_u8(b, before), last); }

// The S-box of each byte of a word: the rows shifted are of four columns that are the same.
SABLE_TARGET_AES SABLE_INLINE uint32_t block_substitute(uint32_t word) {
    return vgetq_lane_u32(vreinterpretq_u32_u8(vaeseq_u8(vreinterpretq_u8_u32(vdupq_n_u32(word)), vdupq_n_u8(0))), 0);
}

// Counter blocks, their last word kept so that it can be added to.
SABLE_TARGET_AES SABLE_INLINE Block counter_load(const uint8_t *p) { return vrev32q_u8(vld1q_u8(p)); }
SABLE_TARGET_AES SABLE_INLINE Block counter_add(Block counter, uint32_t n) {
    uint32x4_t by = {0, 0, 0, n};
    return vreinterpretq_u8_u32(vaddq_u32(vreinterpretq_u32_u8(counter), by));
}
SABLE_TARGET_AES SABLE_INLINE Block counter_block(Block counter) { return vrev32q_u8(counter); }

#else

#define SABLE_TARGET_AES __attribute__((target("aes,ssse3")))

typedef __m128i Block;

SABLE_TARGET_AES SABLE_INLINE Block block_load(const uint8_t *p) { return _mm_loadu_si128((const __m128i *)p); }
SABLE_TARGET_AES SABLE_INLINE void block_store(uint8_t *p, Block b) { _mm_storeu_si128((__m128i *)p, b); }

#define SABLE_ROUND_BEFORE 0
SABLE_TARGET_AES SABLE_INLINE Block block_start(Block b, Block key) { return _mm_xor_si128(b, key); }
SABLE_TARGET_AES SABLE_INLINE Block block_round(Block b, Block key) { return _mm_aesenc_si128(b, key); }
SABLE_TARGET_AES SABLE_INLINE Block block_last(Block b, Block before, Block last) { (void)before; return _mm_aesenclast_si128(b, last); }

// The S-box of each byte of a word: the rows shifted are of four columns that are the same.
SABLE_TARGET_AES SABLE_INLINE uint32_t block_substitute(uint32_t word) {
    return (uint32_t)_mm_cvtsi128_si32(_mm_aesenclast_si128(_mm_set1_epi32((int)word), _mm_setzero_si128()));
}

// Counter blocks, the whole of them reversed, so that their last word can be added to.
SABLE_TARGET_AES SABLE_INLINE Block block_reverse(Block b) {
    return _mm_shuffle_epi8(b, _mm_set_epi64x(0x0001020304050607ll, 0x08090a0b0c0d0e0fll));
}
SABLE_TARGET_AES SABLE_INLINE Block counter_load(const uint8_t *p) { return block_reverse(block_load(p)); }
SABLE_TARGET_AES SABLE_INLINE Block counter_add(Block counter, uint32_t n) { return _mm_add_epi32(counter, _mm_set_epi32(0, 0, 0, (int)n)); }
SABLE_TARGET_AES SABLE_INLINE Block counter_block(Block counter) { return block_reverse(counter); }

#endif

// FIPS 197's key expansion of a key of 32 bytes.
SABLE_TARGET_AES static void stream_key(StreamKey *key, const uint8_t *bytes) {
    uint32_t w[60];
    memcpy(w, bytes, 32);
    uint32_t constant = 1;
    for (int i = 8; i < 60; i++) {
        uint32_t word = w[i - 1];
        if (i % 8 == 0) {
            word = block_substitute(word >> 8 | word << 24) ^ constant;
            constant <<= 1;
        } else if (i % 8 == 4) {
            word = block_substitute(word);
        }

        w[i] = w[i - 8] ^ word;
    }

    memcpy(key->keys, w, sizeof w);
    sable_secure_zero(w, sizeof w);
}

// The 128-bit big-endian counter at 'counter' moved on by 'n'.
static void stream_count(uint8_t *counter, uint32_t n) {
    uint32_t low = load_big32(counter + 12);
    store_big32(counter + 12, low + n);
    if (low + n < low) {
        for (int i = 11; i >= 0 && ++counter[i] == 0; i--) {
        }
    }
}

// 'count' bytes of the stream from the counter block on, eight blocks at a
// time; the counter is then the block's after the last one used.
SABLE_TARGET_AES static void stream_out(const StreamKey *key, uint8_t *counter, uint8_t *out, size_t count) {
    while (count > 0) {
        Block b[8];
        uint32_t blocks = count >= 128 ? 8 : (uint32_t)((count + 15) / 16);
        if (load_big32(counter + 12) <= UINT32_MAX - 8) {
            Block next = counter_load(counter);
            SABLE_UNROLL
            for (int i = 0; i < 8; i++) {
                b[i] = counter_block(counter_add(next, (uint32_t)i));
            }

            stream_count(counter, blocks);
        } else {
            // Where the last word wraps, a block at a time.
            for (uint32_t i = 0; i < 8; i++) {
                b[i] = block_load(counter);
                if (i < blocks) {
                    stream_count(counter, 1);
                }
            }
        }

        SABLE_UNROLL
        for (int i = 0; i < 8; i++) {
            b[i] = block_start(b[i], block_load(key->keys));
        }

        for (int round = 1; round < 14; round++) {
            Block k = block_load(key->keys + 16 * (round - SABLE_ROUND_BEFORE));
            SABLE_UNROLL
            for (int i = 0; i < 8; i++) {
                b[i] = block_round(b[i], k);
            }
        }

        Block before = block_load(key->keys + 16 * 13), last = block_load(key->keys + 16 * 14);
        SABLE_UNROLL
        for (int i = 0; i < 8; i++) {
            b[i] = block_last(b[i], before, last);
        }

        for (uint32_t i = 0; i < blocks; i++) {
            size_t taken = count < 16 ? count : 16;
            if (taken == 16) {
                block_store(out, b[i]);
            } else {
                uint8_t part[16];
                block_store(part, b[i]);
                memcpy(out, part, taken);
                sable_secure_zero(part, sizeof part);
            }

            out += taken;
            count -= taken;
        }
    }
}

enum { RANDOM_BUFFER = 512, RANDOM_RESEED = 1 << 20 };

typedef struct RandomStream {
    StreamKey key;
    uint8_t counter[16];
    uint8_t buffer[RANDOM_BUFFER];
    size_t left;            // the buffer's last 'left' bytes are not given yet
    uint64_t forks;         // the count of forks it was seeded in; 0 never seeded
    uint64_t given;         // bytes given since it was seeded
} RandomStream;

static _Thread_local RandomStream random_stream;

// How many forks led to this process, as far as it knows: never 0. A fork
// moves it on in the child twice over: by the fork handler, and when the
// child finds the marker page wiped (a fork by a raw system call runs no
// handler). The child's count then differs from the one the forking
// thread's stream, which the child has a copy of, was seeded in.
static uint64_t random_forks = 1;
static uint64_t *random_marker;
static pthread_once_t random_marker_once = PTHREAD_ONCE_INIT;

static void random_forked(void) {
    __atomic_fetch_add(&random_forks, 1, __ATOMIC_SEQ_CST);
}

static void random_marker_setup(void) {
    void *page = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (page != MAP_FAILED) {
#if defined(MADV_WIPEONFORK)
        if (madvise(page, 4096, MADV_WIPEONFORK) == 0) {
            random_marker = page;
            __atomic_store_n(random_marker, 1, __ATOMIC_SEQ_CST);
        } else {
            munmap(page, 4096);
        }
#else
        munmap(page, 4096);
#endif
    }

    pthread_atfork(NULL, NULL, random_forked);
}

static uint64_t random_forks_now(void) {
    pthread_once(&random_marker_once, random_marker_setup);
    if (random_marker != NULL && __atomic_load_n(random_marker, __ATOMIC_SEQ_CST) == 0) {
        uint64_t zero = 0;
        if (__atomic_compare_exchange_n(random_marker, &zero, 1, false, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) {
            __atomic_fetch_add(&random_forks, 1, __ATOMIC_SEQ_CST);
        }
    }

    return __atomic_load_n(&random_forks, __ATOMIC_SEQ_CST);
}

// The stream's next bytes into 'out', and then its new key, from the stream.
static void random_stream_out(RandomStream *stream, uint8_t *out, size_t count) {
    stream_out(&stream->key, stream->counter, out, count);
    uint8_t key[32];
    stream_out(&stream->key, stream->counter, key, sizeof key);
    stream_key(&stream->key, key);
    sable_secure_zero(key, sizeof key);
}

static bool random_stream_fill(void *bytes, size_t count) {
    if (!(crypto_available() & CRYPTO_AES)) {
        return false;
    }

    RandomStream *stream = &random_stream;
    uint64_t forks = random_forks_now();
    if (stream->forks != forks || stream->given >= RANDOM_RESEED) {
        uint8_t seed[48];
        if (!random_bytes(seed, sizeof seed)) {
            return false;
        }

        stream_key(&stream->key, seed);
        memcpy(stream->counter, seed + 32, 16);
        sable_secure_zero(seed, sizeof seed);
        sable_secure_zero(stream->buffer, sizeof stream->buffer);
        stream->left = 0;
        stream->forks = forks;
        stream->given = 0;
    }

    stream->given += count;
    uint8_t *out = bytes;
    if (count > RANDOM_BUFFER / 2) {
        random_stream_out(stream, out, count);
        return true;
    }

    while (count > 0) {
        if (stream->left == 0) {
            random_stream_out(stream, stream->buffer, RANDOM_BUFFER);
            stream->left = RANDOM_BUFFER;
        }

        size_t taken = count < stream->left ? count : stream->left;
        uint8_t *from = stream->buffer + RANDOM_BUFFER - stream->left;
        memcpy(out, from, taken);
        sable_secure_zero(from, (int64_t)taken);
        stream->left -= taken;
        out += taken;
        count -= taken;
    }

    return true;
}

#else

static bool random_stream_fill(void *bytes, size_t count) {
    (void)bytes, (void)count;
    return false;
}

#endif
