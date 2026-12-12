// Hashing: the process's seed.
//
// Sable.Core's Hasher is Sable, a string's bytes too (String.hash(utf8From:
// to:key:)); what it asks of the runtime is a seed no one outside the
// process can know, so that keys chosen to collide in one run collide in no
// other (hash flooding). The interpreter fixes it the same way
// (SilInterpreter's hash_seed), so that with SABLE_DETERMINISTIC_HASHING=1 a
// program prints the same hashes natively and interpreted.

// The seed every Hasher starts from: random per process, read by compiled
// code as a global (LlvmEmitter's 'hash_seed') rather than through a call.
// SABLE_DETERMINISTIC_HASHING=1 fixes it, for runs that must repeat.
uint64_t sable_hash_seed;

// The seed fixed hashing uses: any constant would do; this is pi's digits.
#define SABLE_DETERMINISTIC_SEED 0x243F6A8885A308D3ull

static void hashing_start(void) {
    const char *deterministic = getenv("SABLE_DETERMINISTIC_HASHING");
    if (deterministic != NULL && strcmp(deterministic, "1") == 0) {
        sable_hash_seed = SABLE_DETERMINISTIC_SEED;
        return;
    }

    uint64_t seed = 0;
    if (!random_bytes(&seed, sizeof seed)) {
        // No entropy to be had: something no one else can predict well,
        // which is better than a constant.
        seed = (uint64_t)sable_time_monotonic() ^ ((uint64_t)process_id() << 32) ^ (uint64_t)(uintptr_t)&seed;
    }

    sable_hash_seed = seed;
}
