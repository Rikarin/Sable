// The cipher of the runtime's own generator of random bytes (below). AES
// and its modes, GHASH, ChaCha20 and Poly1305 are Sable.Crypto's, in
// Sable (AesInstructions.sb, ChaChaStream.sb, Poly1305.sb).

void sable_secure_zero(void *bytes, int64_t count);

#define SABLE_INLINE static inline __attribute__((always_inline))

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
