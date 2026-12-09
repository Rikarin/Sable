// The system's random numbers, for Sable: what SystemRandomNumberGenerator
// and SecureRandom draw. Where ciphers.c has a generator in the process for
// them (random_stream_fill: Linux, with AES in the processor), they come
// from it, seeded by the system; elsewhere from the system each time.

#if SABLE_RUNTIME_STANDARD
static bool random_stream_fill(void *bytes, size_t count); // ciphers.c
#endif

// 'count' bytes from the system's secure random source. A program is never
// given fewer, or other ones: when the system has none to give, it stops.
void sable_random_fill(void *bytes, int64_t count) {
    if (count <= 0) {
        return;
    }

#if SABLE_RUNTIME_STANDARD
    if (random_stream_fill(bytes, (size_t)count)) {
        return;
    }
#endif

    if (!random_bytes(bytes, (size_t)count)) {
        sable_trap("the system's random source failed");
    }
}

int64_t sable_random_bits(void) {
    int64_t bits = 0;
    sable_random_fill(&bits, sizeof bits);
    return bits;
}
