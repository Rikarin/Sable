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
    CRYPTO_ASKED = 128,
    CRYPTO_AES = 256,          // AES, for the runtime's random generator (ciphers.c)
    CRYPTO_ADX = 8192,         // MULX, ADCX and ADOX, for Montgomery multiplication
};

#if defined(SABLE_CRYPTO_ARM64)

// ---- What the processor has --------------------------------------------------

static int crypto_features(void) {
#if defined(__APPLE__)
    // Every 64-bit ARM Apple has made has AES.
    return CRYPTO_AES;
#elif defined(__linux__)
    // HWCAP_AES and HWCAP_PMULL, which older headers lack.
    unsigned long has = getauxval(AT_HWCAP);
    return (has >> 3 & 3) == 3 ? CRYPTO_AES : 0;
#elif defined(_WIN32)
    // PF_ARM_V8_CRYPTO_INSTRUCTIONS_AVAILABLE, which older headers lack.
    return IsProcessorFeaturePresent(30) ? CRYPTO_AES : 0;
#else
    return 0;
#endif
}

#elif defined(SABLE_CRYPTO_X64)

// ---- What the processor has --------------------------------------------------

static int crypto_features(void) {
    unsigned int a, b, c, d;
    if (!__get_cpuid(1, &a, &b, &c, &d)) {
        return 0;
    }

    bool vectors = (c >> 9 & 1) && (c >> 19 & 1);   // SSSE3 and SSE4.1
    int features = (vectors && (c >> 25 & 1) && (c >> 1 & 1) ? CRYPTO_AES : 0);
    if (!__get_cpuid_count(7, 0, &a, &b, &c, &d)) {
        b = c = 0;
    }

    features |= (b >> 8 & 1) && (b >> 19 & 1) ? CRYPTO_ADX : 0;   // BMI2 and ADX
    return features;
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

// The same for n a multiple of 8, as the lengths of RSA's numbers are: eight
// limbs of b at a time over eight of a, the eight limbs between one row and
// the next in r8 to r15 all along, so that only a row's lowest is stored. Every
// row is written out, and the loops are over the eights of a and b alone.

// rdx times a limb of a, its halves added to two of the eight.
#define SABLE_STEP(at, low, high) \
    "mulxq " at "(%[a]), %%rax, %%rcx\n\t" \
    "adcxq %%rax, %%" low "\n\t" \
    "adoxq %%rcx, %%" high "\n\t"

// rdx times the limb that makes the top one of the eight, with both carries
// let out into it.
#define SABLE_TOP(at, low, high) \
    "mulxq " at "(%[a]), %%rax, %%" high "\n\t" \
    "adcxq %%rax, %%" low "\n\t" \
    "movl $0, %%eax\n\t" \
    "adcxq %%rax, %%" high "\n\t" \
    "adoxq %%rax, %%" high "\n\t"

// rdx times eight limbs of a added to the eight in the registers, the lowest
// of which is then done, and kept as 'keep' says; its register has the new
// top one.
#define SABLE_ROW(keep, r0, r1, r2, r3, r4, r5, r6, r7) \
    "xorl %%eax, %%eax\n\t" \
    SABLE_STEP("0", r0, r1) keep \
    SABLE_STEP("8", r1, r2) SABLE_STEP("16", r2, r3) SABLE_STEP("24", r3, r4) \
    SABLE_STEP("32", r4, r5) SABLE_STEP("40", r5, r6) SABLE_STEP("48", r6, r7) \
    SABLE_TOP("56", r7, r0)

// A row by a limb of b, its lowest stored in t.
#define SABLE_ROW_OF_B(at, r0, r1, r2, r3, r4, r5, r6, r7) \
    "movq " at "(%[b]), %%rdx\n\t" \
    SABLE_ROW("movq %%" r0 ", " at "(%[t])\n\t", r0, r1, r2, r3, r4, r5, r6, r7)

// A row by the multiple of the modulus that makes its lowest zero, which is
// stored in t in place of that zero, for the rest of the modulus.
#define SABLE_ROW_OF_M(at, r0, r1, r2, r3, r4, r5, r6, r7) \
    "movq %%" r0 ", %%rdx\n\t" \
    "imulq %[factor], %%rdx\n\t" \
    "movq %%rdx, " at "(%[t])\n\t" \
    SABLE_ROW("", r0, r1, r2, r3, r4, r5, r6, r7)

#define SABLE_EIGHT_ROWS(row) \
    row("0", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15") \
    row("8", "r9", "r10", "r11", "r12", "r13", "r14", "r15", "r8") \
    row("16", "r10", "r11", "r12", "r13", "r14", "r15", "r8", "r9") \
    row("24", "r11", "r12", "r13", "r14", "r15", "r8", "r9", "r10") \
    row("32", "r12", "r13", "r14", "r15", "r8", "r9", "r10", "r11") \
    row("40", "r13", "r14", "r15", "r8", "r9", "r10", "r11", "r12") \
    row("48", "r14", "r15", "r8", "r9", "r10", "r11", "r12", "r13") \
    row("56", "r15", "r8", "r9", "r10", "r11", "r12", "r13", "r14")

#define SABLE_LOAD_EIGHT \
    "movq 0(%[t]), %%r8\n\t" "movq 8(%[t]), %%r9\n\t" "movq 16(%[t]), %%r10\n\t" "movq 24(%[t]), %%r11\n\t" \
    "movq 32(%[t]), %%r12\n\t" "movq 40(%[t]), %%r13\n\t" "movq 48(%[t]), %%r14\n\t" "movq 56(%[t]), %%r15\n\t"

// On to the next eight limbs of a and t: those of t added to the eight in the
// registers, with the carry of the last time, 0 or 1, and this one kept.
#define SABLE_NEXT_EIGHT \
    "leaq 64(%[t]), %[t]\n\t" \
    "leaq 64(%[a]), %[a]\n\t" \
    "xorl %%eax, %%eax\n\t" \
    "subq %[carry], %%rax\n\t" \
    "adcq 0(%[t]), %%r8\n\t" "adcq 8(%[t]), %%r9\n\t" "adcq 16(%[t]), %%r10\n\t" "adcq 24(%[t]), %%r11\n\t" \
    "adcq 32(%[t]), %%r12\n\t" "adcq 40(%[t]), %%r13\n\t" "adcq 48(%[t]), %%r14\n\t" "adcq 56(%[t]), %%r15\n\t" \
    "movl $0, %%eax\n\t" \
    "adcq %%rax, %%rax\n\t" \
    "movq %%rax, %[carry]\n\t"

// The eight in the registers stored as the top ones, with 'over' added.
#define SABLE_STORE_EIGHT \
    "xorl %%eax, %%eax\n\t" \
    "addq %[over], %%r8\n\t" "adcq %%rax, %%r9\n\t" "adcq %%rax, %%r10\n\t" "adcq %%rax, %%r11\n\t" \
    "adcq %%rax, %%r12\n\t" "adcq %%rax, %%r13\n\t" "adcq %%rax, %%r14\n\t" "adcq %%rax, %%r15\n\t" \
    "adcq %%rax, %[carry]\n\t" \
    "movq %%r8, 0(%[t])\n\t" "movq %%r9, 8(%[t])\n\t" "movq %%r10, 16(%[t])\n\t" "movq %%r11, 24(%[t])\n\t" \
    "movq %%r12, 32(%[t])\n\t" "movq %%r13, 40(%[t])\n\t" "movq %%r14, 48(%[t])\n\t" "movq %%r15, 56(%[t])\n\t"

#define SABLE_EIGHTS_CLOBBER "rax", "rcx", "rdx", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15", "cc", "memory"

// t[0, n + 8) += a[0, n)·b[0, 8), n being 8 times 'eights', and the limb
// carried out of it.
__attribute__((target("bmi2,adx"))) static uint64_t addmul_eights(uint64_t *t, const uint64_t *a, const uint64_t *b, int64_t eights) {
    uint64_t carry = 0, over = 0;
    __asm__ __volatile__(
        SABLE_LOAD_EIGHT
        "1:\n\t"
        SABLE_EIGHT_ROWS(SABLE_ROW_OF_B)
        SABLE_NEXT_EIGHT
        "decq %[left]\n\t"
        "jnz 1b\n\t"
        SABLE_STORE_EIGHT
        : [carry] "+m"(carry), [t] "+&r"(t), [a] "+&r"(a), [left] "+m"(eights)
        : [b] "r"(b), [over] "m"(over)
        : SABLE_EIGHTS_CLOBBER);
    return carry;
}

// t[0, n + 8) += a[0, n)·q + 2^(64n)·over, q being the eight limbs that make
// the lowest eight of t zeros, which are left there instead; and the limb
// carried out of it. a is the modulus, and 'over' what the last eight
// carried.
__attribute__((target("bmi2,adx"))) static uint64_t reduce_eights(uint64_t *t, const uint64_t *a, uint64_t factor, int64_t eights, uint64_t over) {
    uint64_t carry = 0;
    const uint64_t *b = t;
    __asm__ __volatile__(
        SABLE_LOAD_EIGHT
        SABLE_EIGHT_ROWS(SABLE_ROW_OF_M)
        SABLE_NEXT_EIGHT
        "decq %[left]\n\t"
        "jz 2f\n\t"
        "1:\n\t"
        SABLE_EIGHT_ROWS(SABLE_ROW_OF_B)
        SABLE_NEXT_EIGHT
        "decq %[left]\n\t"
        "jnz 1b\n\t"
        "2:\n\t"
        SABLE_STORE_EIGHT
        : [carry] "+m"(carry), [t] "+&r"(t), [a] "+&r"(a), [left] "+m"(eights)
        : [b] "r"(b), [over] "m"(over), [factor] "m"(factor)
        : SABLE_EIGHTS_CLOBBER);
    return carry;
}

// t[0, 16) = the products of every two limbs of a[0, 8) that are not the same
// one, each once: the first row's eight limbs, and then a row a limb shorter
// each time, two limbs done after every one.
__attribute__((target("bmi2,adx"))) static void triangle_of_eight(uint64_t *t, const uint64_t *a) {
    __asm__ __volatile__(
        "movq 0(%[a]), %%rdx\n\t"
        "movq $0, 0(%[t])\n\t"
        "mulxq 8(%[a]), %%r8, %%r9\n\t"
        "mulxq 16(%[a]), %%rax, %%r10\n\t" "addq %%rax, %%r9\n\t"
        "mulxq 24(%[a]), %%rax, %%r11\n\t" "adcq %%rax, %%r10\n\t"
        "mulxq 32(%[a]), %%rax, %%r12\n\t" "adcq %%rax, %%r11\n\t"
        "mulxq 40(%[a]), %%rax, %%r13\n\t" "adcq %%rax, %%r12\n\t"
        "mulxq 48(%[a]), %%rax, %%r14\n\t" "adcq %%rax, %%r13\n\t"
        "mulxq 56(%[a]), %%rax, %%r15\n\t" "adcq %%rax, %%r14\n\t"
        "adcq $0, %%r15\n\t"
        "movq %%r8, 8(%[t])\n\t" "movq %%r9, 16(%[t])\n\t"
        "movq 8(%[a]), %%rdx\n\t" "xorl %%eax, %%eax\n\t"
        SABLE_STEP("16", "r10", "r11") SABLE_STEP("24", "r11", "r12") SABLE_STEP("32", "r12", "r13")
        SABLE_STEP("40", "r13", "r14") SABLE_STEP("48", "r14", "r15") SABLE_TOP("56", "r15", "r8")
        "movq %%r10, 24(%[t])\n\t" "movq %%r11, 32(%[t])\n\t"
        "movq 16(%[a]), %%rdx\n\t" "xorl %%eax, %%eax\n\t"
        SABLE_STEP("24", "r12", "r13") SABLE_STEP("32", "r13", "r14") SABLE_STEP("40", "r14", "r15")
        SABLE_STEP("48", "r15", "r8") SABLE_TOP("56", "r8", "r9")
        "movq %%r12, 40(%[t])\n\t" "movq %%r13, 48(%[t])\n\t"
        "movq 24(%[a]), %%rdx\n\t" "xorl %%eax, %%eax\n\t"
        SABLE_STEP("32", "r14", "r15") SABLE_STEP("40", "r15", "r8") SABLE_STEP("48", "r8", "r9") SABLE_TOP("56", "r9", "r10")
        "movq %%r14, 56(%[t])\n\t" "movq %%r15, 64(%[t])\n\t"
        "movq 32(%[a]), %%rdx\n\t" "xorl %%eax, %%eax\n\t"
        SABLE_STEP("40", "r8", "r9") SABLE_STEP("48", "r9", "r10") SABLE_TOP("56", "r10", "r11")
        "movq %%r8, 72(%[t])\n\t" "movq %%r9, 80(%[t])\n\t"
        "movq 40(%[a]), %%rdx\n\t" "xorl %%eax, %%eax\n\t"
        SABLE_STEP("48", "r10", "r11") SABLE_TOP("56", "r11", "r12")
        "movq %%r10, 88(%[t])\n\t" "movq %%r11, 96(%[t])\n\t"
        "movq 48(%[a]), %%rdx\n\t"
        "mulxq 56(%[a]), %%rax, %%r13\n\t" "addq %%rax, %%r12\n\t" "adcq $0, %%r13\n\t"
        "movq %%r12, 104(%[t])\n\t" "movq %%r13, 112(%[t])\n\t" "movq $0, 120(%[t])\n\t"
        :
        : [t] "r"(t), [a] "r"(a)
        : SABLE_EIGHTS_CLOBBER);
}

// Two limbs of t doubled through CF, and a limb of a squared added to them
// through OF.
#define SABLE_TWICE(at, low, high) \
    "movq " at "(%[a]), %%rdx\n\t" \
    "mulxq %%rdx, %%rax, %%rdx\n\t" \
    "movq " low "(%[t]), %%r8\n\t" \
    "movq " high "(%[t]), %%r9\n\t" \
    "adcxq %%r8, %%r8\n\t" \
    "adoxq %%rax, %%r8\n\t" \
    "adcxq %%r9, %%r9\n\t" \
    "adoxq %%rdx, %%r9\n\t" \
    "movq %%r8, " low "(%[t])\n\t" \
    "movq %%r9, " high "(%[t])\n\t"

// t[0, 2n) = twice itself and the squares of a's limbs, n being 8 times
// 'eights'. LEA and JRCXZ leave both flags.
__attribute__((target("bmi2,adx"))) static void twice_and_squares(uint64_t *t, const uint64_t *a, int64_t eights) {
    __asm__ __volatile__(
        "xorl %%eax, %%eax\n\t"
        "1:\n\t"
        SABLE_TWICE("0", "0", "8") SABLE_TWICE("8", "16", "24") SABLE_TWICE("16", "32", "40") SABLE_TWICE("24", "48", "56")
        SABLE_TWICE("32", "64", "72") SABLE_TWICE("40", "80", "88") SABLE_TWICE("48", "96", "104") SABLE_TWICE("56", "112", "120")
        "leaq 64(%[a]), %[a]\n\t"
        "leaq 128(%[t]), %[t]\n\t"
        "leaq -1(%[left]), %[left]\n\t"
        "jrcxz 2f\n\t"
        "jmp 1b\n\t"
        "2:\n\t"
        : [t] "+&r"(t), [a] "+&r"(a), [left] "+&c"(eights)
        :
        : "rax", "rdx", "r8", "r9", "cc", "memory");
}

// r = a·b/R modulo m, as 'montgomery_adx' has it, n a multiple of 8.
static void montgomery_eights(uint64_t *r, const uint64_t *a, const uint64_t *b, const uint64_t *m, uint64_t factor, uint64_t *t, int64_t n) {
    for (int64_t i = 0; i < 2 * n; i++) {
        t[i] = 0;
    }

    uint64_t over = 0;
    for (int64_t i = 0; i < n; i += 8) {
        // Of the two carries, at most one is there: what the window has is
        // under 2m·2^512.
        uint64_t carry = addmul_eights(t + i, a, b + i, n >> 3);
        over = carry + reduce_eights(t + i, m, factor, n >> 3, over);
    }

    montgomery_finish(r, t + n, over, m, n);
}

// r = a·a/R modulo m, n a multiple of 8: the square whole first, each product
// of two limbs that are not the same one worked out once and doubled, and
// then reduced eight limbs at a time, what each time carries added at the
// next one's top.
static void montgomery_square_eights(uint64_t *r, const uint64_t *a, const uint64_t *m, uint64_t factor, uint64_t *t, int64_t n) {
    for (int64_t i = 0; i < n; i += 8) {
        triangle_of_eight(t + 2 * i, a + i);
    }

    for (int64_t i = 0; i + 8 < n; i += 8) {
        uint64_t carry = addmul_eights(t + 2 * i + 8, a + i + 8, a + i, (n - i - 8) >> 3);
        for (int64_t k = i + n + 8; k < 2 * n; k++) {
            unsigned __int128 sum = (unsigned __int128)t[k] + carry;
            t[k] = (uint64_t)sum;
            carry = (uint64_t)(sum >> 64);
        }
    }

    twice_and_squares(t, a, n >> 3);
    uint64_t over = 0;
    for (int64_t i = 0; i < n; i += 8) {
        over = reduce_eights(t + i, m, factor, n >> 3, over);
    }

    montgomery_finish(r, t + n, over, m, n);
}

#endif

// ---- Choosing ------------------------------------------------------------------

#if defined(SABLE_CRYPTO_ARM64) || defined(SABLE_CRYPTO_X64)

// What the processor has kernels for, found once and kept. Two threads that
// look at once find the same. SABLE_CRYPTO_PORTABLE=1 says it has none, so
// that the tests can run the portable code where the kernels would.
static int crypto_available(void) {
    static int known;
    int features = __atomic_load_n(&known, __ATOMIC_RELAXED);
    if (features == 0) {
        const char *portable = getenv("SABLE_CRYPTO_PORTABLE");
        features = CRYPTO_ASKED | (portable != NULL && strcmp(portable, "1") == 0 ? 0 : crypto_features());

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
        uint64_t *to = (uint64_t *)(intptr_t)r, *t = (uint64_t *)(intptr_t)scratch;
        const uint64_t *x = (const uint64_t *)(intptr_t)a, *y = (const uint64_t *)(intptr_t)b, *modulus = (const uint64_t *)(intptr_t)m;
        if (n % 8 != 0) {
            montgomery_adx(to, x, y, modulus, (uint64_t)factor, t, n);
        } else if (a == b) {
            montgomery_square_eights(to, x, modulus, (uint64_t)factor, t, n);
        } else {
            montgomery_eights(to, x, y, modulus, (uint64_t)factor, t, n);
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
