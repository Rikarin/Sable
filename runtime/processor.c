// What an x86-64 processor has beyond the baseline every one has (SSE2), found
// once and kept. A kernel for more is a function compiled for it, chosen where
// it is called; the portable code runs everywhere else and does the same.

enum {
    PROCESSOR_AVX2 = 1,     // AVX2, BMI1, BMI2, POPCNT, FMA and F16C, and a system that keeps the registers
    PROCESSOR_AVX512 = 2,   // those, and AVX-512's F, VL, BW and DQ, and its registers kept as well
    PROCESSOR_ASKED = 128,
};

#if defined(__x86_64__) && !defined(__wasi__)

#include <cpuid.h>
#include <immintrin.h>

#define SABLE_X64 1
#define SABLE_TARGET_AVX2 __attribute__((target("avx2,bmi,bmi2")))
#define SABLE_TARGET_AVX512 __attribute__((target("avx2,bmi,bmi2,avx512f,avx512vl,avx512bw,avx512dq")))

#if defined(__APPLE__)
#include <sys/sysctl.h>

static bool processor_sysctl(const char *name) {
    int value = 0;
    size_t size = sizeof value;
    return sysctlbyname(name, &value, &size, NULL, 0) == 0 && value != 0;
}
#endif

// Whether the system keeps AVX-512's registers, 'kept' being XCR0's low half.
// macOS sets its bits there only as a thread first uses such an instruction,
// and keeps the registers from then on: it is asked by name instead. Before
// Darwin 21.3 (macOS 12.2) a signal could leave a thread's mask registers
// wrong, so there it has none.
static bool processor_keeps_avx512(unsigned int kept) {
#if defined(__APPLE__)
    (void)kept;
    char release[32] = "";
    size_t size = sizeof release - 1;
    int major = 0, minor = 0;
    if (sysctlbyname("kern.osrelease", release, &size, NULL, 0) != 0 || sscanf(release, "%d.%d", &major, &minor) != 2
        || major < 21 || (major == 21 && minor < 3)) {
        return false;
    }

    return processor_sysctl("hw.optional.avx512f") && processor_sysctl("hw.optional.avx512bw") && processor_sysctl("hw.optional.avx512dq")
           && processor_sysctl("hw.optional.avx512vl");
#else
    return (kept & 0xE6) == 0xE6;
#endif
}

static int processor_features(void) {
    unsigned int a, b, c, d;
    // OSXSAVE, AVX, POPCNT, FMA and F16C (every processor with AVX2 but a
    // few has the last two); then that the system saves the upper halves.
    if (!__get_cpuid(1, &a, &b, &c, &d) || !(c >> 27 & 1) || !(c >> 28 & 1) || !(c >> 23 & 1) || !(c >> 12 & 1) || !(c >> 29 & 1)) {
        return 0;
    }

    unsigned int low, high;
    __asm__ __volatile__("xgetbv" : "=a"(low), "=d"(high) : "c"(0));
    if ((low & 6) != 6 || !__get_cpuid_count(7, 0, &a, &b, &c, &d)) {
        return 0;
    }

    if (!(b >> 5 & 1) || !(b >> 3 & 1) || !(b >> 8 & 1)) {
        return 0;
    }

    // F, DQ, BW and VL: every processor with VL has the other two.
    bool avx512 = (b >> 16 & 1) && (b >> 17 & 1) && (b >> 30 & 1) && (b >> 31 & 1);
    return PROCESSOR_AVX2 | (avx512 && processor_keeps_avx512(low) ? PROCESSOR_AVX512 : 0);
}

#endif

// What has been found, or 0: read by a program's '@vectorized' functions too
// (compiler/src/CodeGen/LlvmEmitterVectorized.sb), which ask sable_vector_available where it is 0.
int32_t sable_processor_known;

// Two threads that look at once find the same. SABLE_PORTABLE=1 says the
// processor has nothing more, so that the tests can run the portable code
// where the kernels would; SABLE_PORTABLE=avx2, that it has no more than AVX2,
// so that they can run the AVX2 code on a processor with AVX-512.
static inline int processor_known(void) {
#if defined(SABLE_X64)
    int features = __atomic_load_n(&sable_processor_known, __ATOMIC_RELAXED);
    if (features == 0) {
        const char *portable = getenv("SABLE_PORTABLE");
        features = portable != NULL && strcmp(portable, "1") == 0 ? 0 : processor_features();
        if (portable != NULL && strcmp(portable, "avx2") == 0) {
            features &= PROCESSOR_AVX2;
        }

        features |= PROCESSOR_ASKED;
        __atomic_store_n(&sable_processor_known, features, __ATOMIC_RELAXED);
    }

    return features;
#else
    return 0;
#endif
}

static inline bool processor_has_avx2(void) {
    return (processor_known() & PROCESSOR_AVX2) != 0;
}

// What a '@vectorized' function's dispatch asks where the word is still 0:
// whether the processor has AVX2, the word set by the asking.
bool sable_vector_available(void) {
    return processor_has_avx2();
}

// The size of the vector registers of the build of a '@vectorized' function
// this processor runs (compiler/src/CodeGen/LlvmEmitterVectorized.sb chooses by the same word):
// 64 with AVX-512, 32 with AVX2, and the baseline's 16 otherwise and on every
// other processor, as SABLE_PORTABLE leaves them (Platform.processorVectorBytes).
static int64_t processor_vector_bytes(void) {
    int features = processor_known();
    return (features & PROCESSOR_AVX512) != 0 ? 64 : (features & PROCESSOR_AVX2) != 0 ? 32 : 16;
}

// ---- The instructions the library reaches by builtins ----------------------
//
// Platform.processorHas: whether the processor has a family of instructions
// that builtins of Sable.Core lower to (docs/06 §6.4, "Processor
// instructions"), by its ProcessorInstructions case's number. A function
// using one is compiled for the family's features (FunctionEmitter's
// 'instructionFeatures'): on x86-64 with the SSSE3 and SSE4.1 that every
// processor with the family has too, which each answer here asks for as
// well. Found once and kept; SABLE_PORTABLE=1 says there are none, so that
// the tests can run the portable code where the instructions would be.

enum {
    INSTRUCTIONS_CARRYLESS_MULTIPLY = 1 << 0,   // PCLMULQDQ; PMULL
    INSTRUCTIONS_AES = 1 << 1,                  // AES-NI; ARMv8's AES
    INSTRUCTIONS_SHA1 = 1 << 2,                 // the SHA extensions; ARMv8's SHA1
    INSTRUCTIONS_SHA256 = 1 << 3,               // the SHA extensions; ARMv8's SHA256
    INSTRUCTIONS_SHA512 = 1 << 4,               // ARMv8.2's SHA512, and SHA3, which LLVM gives with it
    INSTRUCTIONS_CRC32 = 1 << 5,                // ARMv8's CRC32 of IEEE 802.3's polynomial
    INSTRUCTIONS_CRC32C = 1 << 6,               // SSE4.2's CRC32; ARMv8's CRC32C
    INSTRUCTIONS_AES256 = 1 << 7,               // VAES and VPCLMULQDQ with AVX2: two blocks at a time
    INSTRUCTIONS_AES512 = 1 << 8,               // those with AVX-512: four
    INSTRUCTIONS_SHA3 = 1 << 9,                 // ARMv8.2's SHA3: Keccak's steps
    INSTRUCTIONS_IFMA = 1 << 10,                // AVX-512's IFMA: eight products of 52 bits
    INSTRUCTIONS_ASKED = 1 << 30,
};

#if defined(SABLE_X64)

static int32_t instructions_found(void) {
    unsigned int a, b, c, d;
    if (!__get_cpuid(1, &a, &b, &c, &d)) {
        return 0;
    }

    // SSSE3 and SSE4.1, which every function using one is compiled for too;
    // SSE4.2 for its CRC32.
    bool vectors = (c >> 9 & 1) && (c >> 19 & 1);
    int32_t found = 0;
    found |= vectors && (c >> 1 & 1) ? INSTRUCTIONS_CARRYLESS_MULTIPLY : 0;
    found |= vectors && (c >> 25 & 1) ? INSTRUCTIONS_AES : 0;
    found |= vectors && (c >> 20 & 1) ? INSTRUCTIONS_CRC32C : 0;
    if (vectors && __get_cpuid_count(7, 0, &a, &b, &c, &d) && (b >> 29 & 1)) {
        found |= INSTRUCTIONS_SHA1 | INSTRUCTIONS_SHA256;
    }

    // VAES and VPCLMULQDQ, on registers the system keeps (processor_known,
    // which SABLE_PORTABLE=avx2 holds to AVX2's).
    int features = processor_known();
    bool aes = (found & INSTRUCTIONS_AES) && (found & INSTRUCTIONS_CARRYLESS_MULTIPLY);
    if (aes && (features & PROCESSOR_AVX2) && __get_cpuid_count(7, 0, &a, &b, &c, &d) && (c >> 9 & 1) && (c >> 10 & 1)) {
        found |= INSTRUCTIONS_AES256 | ((features & PROCESSOR_AVX512) ? INSTRUCTIONS_AES512 : 0);
    }

    if (vectors && (features & PROCESSOR_AVX512) && __get_cpuid_count(7, 0, &a, &b, &c, &d) && (b >> 21 & 1)) {
        found |= INSTRUCTIONS_IFMA;
    }

    return found;
}

#elif (defined(__aarch64__) || defined(_M_ARM64)) && defined(__APPLE__)

#include <sys/sysctl.h>

static bool instructions_sysctl(const char *name) {
    int value = 0;
    size_t size = sizeof value;
    return sysctlbyname(name, &value, &size, NULL, 0) == 0 && value != 0;
}

static int32_t instructions_found(void) {
    // Every 64-bit Apple processor has AES, PMULL, SHA-1, SHA-256 and CRC32.
    int32_t found = INSTRUCTIONS_CARRYLESS_MULTIPLY | INSTRUCTIONS_AES | INSTRUCTIONS_SHA1 | INSTRUCTIONS_SHA256 | INSTRUCTIONS_CRC32 | INSTRUCTIONS_CRC32C;
    bool sha3 = instructions_sysctl("hw.optional.arm.FEAT_SHA3");
    if (sha3 && instructions_sysctl("hw.optional.arm.FEAT_SHA512")) {
        found |= INSTRUCTIONS_SHA512;
    }

    return found | (sha3 ? INSTRUCTIONS_SHA3 : 0);
}

#elif (defined(__aarch64__) || defined(_M_ARM64)) && defined(__linux__)

#include <sys/auxv.h>

static int32_t instructions_found(void) {
    // HWCAP_AES, HWCAP_PMULL, HWCAP_SHA1, HWCAP_SHA2, HWCAP_CRC32, HWCAP_SHA3
    // and HWCAP_SHA512, by number, which older headers lack.
    unsigned long has = getauxval(AT_HWCAP);
    int32_t found = 0;
    found |= (has >> 4 & 1) ? INSTRUCTIONS_CARRYLESS_MULTIPLY : 0;
    found |= (has >> 3 & 1) ? INSTRUCTIONS_AES : 0;
    found |= (has >> 5 & 1) ? INSTRUCTIONS_SHA1 : 0;
    found |= (has >> 6 & 1) ? INSTRUCTIONS_SHA256 : 0;
    found |= (has >> 7 & 1) ? INSTRUCTIONS_CRC32 | INSTRUCTIONS_CRC32C : 0;
    found |= (has >> 17 & 1) && (has >> 21 & 1) ? INSTRUCTIONS_SHA512 : 0;
    found |= (has >> 17 & 1) ? INSTRUCTIONS_SHA3 : 0;
    return found;
}

#elif (defined(__aarch64__) || defined(_M_ARM64)) && defined(_WIN32)

static int32_t instructions_found(void) {
    // PF_ARM_V8_CRYPTO_INSTRUCTIONS_AVAILABLE (AES, PMULL, SHA-1, SHA-256),
    // PF_ARM_V8_CRC32_INSTRUCTIONS_AVAILABLE, PF_ARM_SHA3_INSTRUCTIONS_AVAILABLE
    // and PF_ARM_SHA512_INSTRUCTIONS_AVAILABLE, by number, which older headers
    // lack.
    int32_t found = 0;
    found |= IsProcessorFeaturePresent(30) ? INSTRUCTIONS_CARRYLESS_MULTIPLY | INSTRUCTIONS_AES | INSTRUCTIONS_SHA1 | INSTRUCTIONS_SHA256 : 0;
    found |= IsProcessorFeaturePresent(31) ? INSTRUCTIONS_CRC32 | INSTRUCTIONS_CRC32C : 0;
    found |= IsProcessorFeaturePresent(64) && IsProcessorFeaturePresent(65) ? INSTRUCTIONS_SHA512 : 0;
    found |= IsProcessorFeaturePresent(64) ? INSTRUCTIONS_SHA3 : 0;
    return found;
}

#else

// WebAssembly, and any system above whose way of asking is not known here:
// none of them.
static int32_t instructions_found(void) {
    return 0;
}

#endif

static int32_t instructions_known;

// Whether the processor has the family a ProcessorInstructions case numbers
// (0, carry-less multiplication, and on, as the enum above has them).
bool sable_processor_has(int64_t which) {
    int32_t found = __atomic_load_n(&instructions_known, __ATOMIC_RELAXED);
    if (found == 0) {
        const char *portable = getenv("SABLE_PORTABLE");
        found = (portable != NULL && strcmp(portable, "1") == 0 ? 0 : instructions_found()) | INSTRUCTIONS_ASKED;
        __atomic_store_n(&instructions_known, found, __ATOMIC_RELAXED);
    }

    return which >= 0 && which < 30 && (found >> which & 1) != 0;
}
