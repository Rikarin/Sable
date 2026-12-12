// What Sable.Crypto and the runtime's own ciphers (ciphers.c) ask of the
// processor here: which of its instructions the kernels in C may use,
// Montgomery multiplication by MULX, ADCX and ADOX, and zeroing that is not
// optimised away. (Random bytes are random.c's.)
//
// The hashes' compression functions are Sable.Crypto's, by the processor's
// instructions where it has them (ShaInstructions.sb). Montgomery's product
// stays here: its two chains of carries at once, one through CF and one
// through OF, are instructions LLVM has no intrinsic for, written in
// assembly. It does exactly what Sable.Crypto's portable code does, which
// runs wherever this file has nothing better: on a processor without the
// instructions, on WASI, and in the interpreter.

#if defined(__aarch64__) || defined(_M_ARM64)
// Compilers that give a function instructions its file is not compiled for.
#if defined(__ARM_FEATURE_SHA512) || (defined(__clang_major__) && __clang_major__ >= 16) || (!defined(__clang__) && defined(__GNUC__) && __GNUC__ >= 9)
#define SABLE_CRYPTO_ARM64 1
#endif
#elif defined(SABLE_X64)
#define SABLE_CRYPTO_X64 1
#endif

// Every round written out (ciphers.c's), so that what each works on stays in
// registers.
#if defined(__clang__)
#define SABLE_UNROLL _Pragma("clang loop unroll(full)")
#else
#define SABLE_UNROLL _Pragma("GCC unroll 64")
#endif

#if defined(SABLE_CRYPTO_ARM64)

#include <arm_neon.h>

#if defined(__linux__)
#include <sys/auxv.h>
#endif

#elif defined(SABLE_CRYPTO_X64)

#include <cpuid.h>
#include <immintrin.h>

#endif

// What the processor has kernels for.
enum {
    CRYPTO_WIDE = 16,          // of ChaCha20's, the AVX-512 ones
    CRYPTO_ASKED = 128,
    CRYPTO_AES = 256,          // AES, for the runtime's random generator (ciphers.c)
    CRYPTO_VECTORS = 2048,     // what ChaCha20 and Poly1305 need, which every one has
    CRYPTO_AVX2 = 4096,
    CRYPTO_ADX = 8192,         // MULX, ADCX and ADOX, for Montgomery multiplication
};

#if defined(SABLE_CRYPTO_ARM64)

// ---- What the processor has --------------------------------------------------

static int crypto_features(void) {
#if defined(__APPLE__)
    // Every 64-bit ARM Apple has made has AES.
    return CRYPTO_VECTORS | CRYPTO_AES;
#elif defined(__linux__)
    // HWCAP_AES and HWCAP_PMULL, which older headers lack.
    unsigned long has = getauxval(AT_HWCAP);
    return CRYPTO_VECTORS | ((has >> 3 & 3) == 3 ? CRYPTO_AES : 0);
#elif defined(_WIN32)
    // PF_ARM_V8_CRYPTO_INSTRUCTIONS_AVAILABLE, which older headers lack.
    return CRYPTO_VECTORS | (IsProcessorFeaturePresent(30) ? CRYPTO_AES : 0);
#else
    return CRYPTO_VECTORS;
#endif
}

#elif defined(SABLE_CRYPTO_X64)

// ---- What the processor has --------------------------------------------------

static int crypto_features(void) {
    unsigned int a, b, c, d;
    if (!__get_cpuid(1, &a, &b, &c, &d)) {
        return CRYPTO_VECTORS;
    }

    bool vectors = (c >> 9 & 1) && (c >> 19 & 1);   // SSSE3 and SSE4.1
    int features = CRYPTO_VECTORS | (vectors && (c >> 25 & 1) && (c >> 1 & 1) ? CRYPTO_AES : 0);
    if (!__get_cpuid_count(7, 0, &a, &b, &c, &d)) {
        b = c = 0;
    }

    features |= (b >> 8 & 1) && (b >> 19 & 1) ? CRYPTO_ADX : 0;   // BMI2 and ADX
    bool wide = (processor_known() & PROCESSOR_AVX512) != 0;
    if (processor_has_avx2()) {
        features |= CRYPTO_AVX2;
    }

    return features | (wide ? CRYPTO_WIDE : 0);
}

// ---- Montgomery multiplication, by MULX, ADCX and ADOX -------------------------

// The limbs of the most limbs a modulus has here (16384 bits).
#define SABLE_MONTGOMERY_LIMBS 256

// t[0, n) += a[0, n)·d, and the limb carried out of it. Each product's low
// half is added to the high half of the one before by ADCX, which carries
// through CF, and to t by ADOX, which carries through OF: two chains that
// do not wait for each other. Four limbs a turn, then one; LEA, MOV and
// JRCXZ leave both flags.
__attribute__((target("bmi2,adx"))) static uint64_t addmul_adx(uint64_t *t, const uint64_t *a, uint64_t d, int64_t n) {
    uint64_t carry, low, high, zero;
    int64_t left = n >> 2;
    int64_t rest = n & 3;
    __asm__ __volatile__(
        "xorl %k[carry], %k[carry]\n\t"
        "jrcxz 2f\n\t"
        "1:\n\t"
        "mulxq 0(%[a]), %[low], %[high]\n\t"
        "adcxq %[carry], %[low]\n\t"
        "adoxq 0(%[t]), %[low]\n\t"
        "movq %[low], 0(%[t])\n\t"
        "mulxq 8(%[a]), %[low], %[carry]\n\t"
        "adcxq %[high], %[low]\n\t"
        "adoxq 8(%[t]), %[low]\n\t"
        "movq %[low], 8(%[t])\n\t"
        "mulxq 16(%[a]), %[low], %[high]\n\t"
        "adcxq %[carry], %[low]\n\t"
        "adoxq 16(%[t]), %[low]\n\t"
        "movq %[low], 16(%[t])\n\t"
        "mulxq 24(%[a]), %[low], %[carry]\n\t"
        "adcxq %[high], %[low]\n\t"
        "adoxq 24(%[t]), %[low]\n\t"
        "movq %[low], 24(%[t])\n\t"
        "leaq 32(%[a]), %[a]\n\t"
        "leaq 32(%[t]), %[t]\n\t"
        "leaq -1(%[left]), %[left]\n\t"
        "jrcxz 2f\n\t"
        "jmp 1b\n\t"
        "2:\n\t"
        "movq %[rest], %[left]\n\t"
        "jrcxz 4f\n\t"
        "3:\n\t"
        "mulxq 0(%[a]), %[low], %[high]\n\t"
        "adcxq %[carry], %[low]\n\t"
        "adoxq 0(%[t]), %[low]\n\t"
        "movq %[low], 0(%[t])\n\t"
        "movq %[high], %[carry]\n\t"
        "leaq 8(%[a]), %[a]\n\t"
        "leaq 8(%[t]), %[t]\n\t"
        "leaq -1(%[left]), %[left]\n\t"
        "jrcxz 4f\n\t"
        "jmp 3b\n\t"
        "4:\n\t"
        "movl $0, %k[zero]\n\t"
        "adcxq %[zero], %[carry]\n\t"
        "adoxq %[zero], %[carry]\n\t"
        : [carry] "=&r"(carry), [low] "=&r"(low), [high] "=&r"(high), [zero] "=&r"(zero), [t] "+r"(t), [a] "+r"(a), [left] "+c"(left)
        : "d"(d), [rest] "r"(rest)
        : "cc", "memory");
    return carry;
}

// r = u - m, unless u, of n limbs with a limb 'over' it of 0 or 1, is under
// m; u is under 2m and lies apart from r.
static void montgomery_finish(uint64_t *r, const uint64_t *u, uint64_t over, const uint64_t *m, int64_t n) {
    uint64_t borrow = 0;
    for (int64_t i = 0; i < n; i++) {
        unsigned __int128 difference = (unsigned __int128)u[i] - m[i] - borrow;
        r[i] = (uint64_t)difference;
        borrow = (uint64_t)(difference >> 64) & 1;
    }

    uint64_t keep = 0 - (borrow & (1 ^ over));
    __asm__("" : "+r"(keep));
    for (int64_t i = 0; i < n; i++) {
        r[i] = (u[i] & keep) | (r[i] & ~keep);
    }
}

// r = a·b/R modulo m, all of n limbs and a and b under m, R being 2^(64n);
// 'factor' is -m⁻¹ modulo 2^64. A limb of b at a time, a·b[i] added and
// then the multiple of m that makes the lowest limb zero, in a window of
// t, 2n + 2 limbs of scratch, that moves up a limb each time instead of
// shifting it. r may lie where a or b does: it is written last.
__attribute__((target("bmi2,adx"))) static void montgomery_adx(uint64_t *r, const uint64_t *a, const uint64_t *b, const uint64_t *m, uint64_t factor, uint64_t *t, int64_t n) {
    for (int64_t i = 0; i < 2 * n + 2; i++) {
        t[i] = 0;
    }

    for (int64_t i = 0; i < n; i++) {
        uint64_t *window = t + i;
        unsigned __int128 sum = (unsigned __int128)window[n] + addmul_adx(window, a, b[i], n);
        window[n] = (uint64_t)sum;
        window[n + 1] += (uint64_t)(sum >> 64);
        sum = (unsigned __int128)window[n] + addmul_adx(window, m, window[0] * factor, n);
        window[n] = (uint64_t)sum;
        window[n + 1] += (uint64_t)(sum >> 64);
    }

    montgomery_finish(r, t + n, t[2 * n], m, n);
}

// r = a·a/R modulo m, as 'montgomery_adx' has it: the square whole first,
// each product of two limbs that are not the same one worked out once and
// doubled, and then reduced a limb at a time, what each carries out of its
// window added at the next one's top.
__attribute__((target("bmi2,adx"))) static void montgomery_square_adx(uint64_t *r, const uint64_t *a, const uint64_t *m, uint64_t factor, uint64_t *t, int64_t n) {
    for (int64_t i = 0; i < 2 * n; i++) {
        t[i] = 0;
    }

    for (int64_t i = 0; i + 1 < n; i++) {
        t[i + n] = addmul_adx(t + 2 * i + 1, a + i + 1, a[i], n - i - 1);
    }

    uint64_t shifted = 0;
    for (int64_t i = 0; i < 2 * n; i++) {
        uint64_t limb = t[i];
        t[i] = limb << 1 | shifted;
        shifted = limb >> 63;
    }

    uint64_t carry = 0;
    for (int64_t i = 0; i < n; i++) {
        unsigned __int128 square = (unsigned __int128)a[i] * a[i];
        unsigned __int128 sum = (unsigned __int128)t[2 * i] + (uint64_t)square + carry;
        t[2 * i] = (uint64_t)sum;
        sum = (unsigned __int128)t[2 * i + 1] + (uint64_t)(square >> 64) + (uint64_t)(sum >> 64);
        t[2 * i + 1] = (uint64_t)sum;
        carry = (uint64_t)(sum >> 64);
    }

    carry = 0;
    for (int64_t i = 0; i < n; i++) {
        unsigned __int128 sum = (unsigned __int128)t[i + n] + addmul_adx(t + i, m, t[i] * factor, n) + carry;
        t[i + n] = (uint64_t)sum;
        carry = (uint64_t)(sum >> 64);
    }

    montgomery_finish(r, t + n, carry, m, n);
}

#endif

// ---- Choosing ------------------------------------------------------------------

#if defined(SABLE_CRYPTO_ARM64) || defined(SABLE_CRYPTO_X64)

// What the processor has kernels for, found once and kept. Two threads that
// look at once find the same. SABLE_CRYPTO_PORTABLE=1 says it has none, so
// that the tests can run the portable code where the kernels would;
// SABLE_CRYPTO_NARROW=1 that it has no AVX-512, so that they can run AVX2's,
// and SABLE_CRYPTO_NARROW=2 that ChaCha20 has no AVX2 either.
static int crypto_available(void) {
    static int known;
    int features = __atomic_load_n(&known, __ATOMIC_RELAXED);
    if (features == 0) {
        const char *portable = getenv("SABLE_CRYPTO_PORTABLE");
        const char *narrow = getenv("SABLE_CRYPTO_NARROW");
        features = CRYPTO_ASKED | (portable != NULL && strcmp(portable, "1") == 0 ? 0 : crypto_features());
        if (narrow != NULL && (strcmp(narrow, "1") == 0 || strcmp(narrow, "2") == 0)) {
            features &= ~(CRYPTO_WIDE | (narrow[0] == '2' ? CRYPTO_AVX2 : 0));
        }

        __atomic_store_n(&known, features, __ATOMIC_RELAXED);
    }

    return features;
}

#endif

// ---- Montgomery multiplication ---------------------------------------------------

// r = a·b/R modulo the modulus m, as MontgomeryModulus's 'multiply' has it, by
// the processor's own instructions: addresses of n limbs each, n up to 256,
// 'factor' -m⁻¹ modulo 2^64, and 2n + 2 limbs of scratch, which are left as
// they are (their owner zeroes them); a square where a and b are one. False,
// with nothing done, where there is no kernel for it here, and
// Sable.Crypto's portable code is to be run. The time depends on n alone.
bool sable_crypto_montgomery(int64_t r, int64_t a, int64_t b, int64_t m, int64_t factor, int64_t scratch, int64_t n) {
#if defined(SABLE_CRYPTO_X64)
    if (n >= 1 && n <= SABLE_MONTGOMERY_LIMBS && (crypto_available() & CRYPTO_ADX)) {
        if (a == b) {
            montgomery_square_adx((uint64_t *)(intptr_t)r, (const uint64_t *)(intptr_t)a, (const uint64_t *)(intptr_t)m, (uint64_t)factor, (uint64_t *)(intptr_t)scratch, n);
        } else {
            montgomery_adx((uint64_t *)(intptr_t)r, (const uint64_t *)(intptr_t)a, (const uint64_t *)(intptr_t)b, (const uint64_t *)(intptr_t)m, (uint64_t)factor, (uint64_t *)(intptr_t)scratch, n);
        }
        return true;
    }
#else
    (void)r;
    (void)a;
    (void)b;
    (void)m;
    (void)factor;
    (void)scratch;
    (void)n;
#endif
    return false;
}

// ---- Zeroing --------------------------------------------------------------------

// The bytes set to zero whether or not anything reads them after: the
// assembly may, for all the compiler (link-time optimisation included)
// knows, so the store to memory about to be freed is kept.
void sable_secure_zero(void *bytes, int64_t count) {
    if (count > 0) {
        memset(bytes, 0, (size_t)count);
        __asm__ __volatile__("" : : "r"(bytes) : "memory");
    }
}
