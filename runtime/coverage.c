// The Sable runtime: coverage — how often each block ran, for 'sable test --coverage'.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Coverage --------------------------------------------------------------

// A program built for coverage starts each block of the measured code with
// a call here, with the block's counter (compiler/src/SIL/Coverage.sb). The
// counts go to the file SABLE_COVERAGE names when the program ends —
// normally (sable_report, after the globals' deinits, which run measured
// code too) or by a trap, since a test that traps ran code too — one line
// 'counter count' per counter that ran. Several test processes append to
// one file; 'sable test' adds their lines up.

// Each thread counts the blocks it runs by itself (SableThread's
// 'coverage'), with no lock and no atomic step: a line of a tight loop is
// counted as often as it runs, and tests that run beside each other run the
// same lines, whose counts, were they shared, the cores would pass from one
// to the other. A count is written by its thread alone, and the threads'
// are added up at the end, so none is lost. Those of a thread that ended are
// kept with its state, which the next one is given and counts on from.
//
// The counts are in blocks made as they are first needed, and never moved:
// whoever adds them up reads them as their threads go on.
enum { COVERAGE_BLOCK_BITS = 11, COVERAGE_BLOCK = 1 << COVERAGE_BLOCK_BITS, COVERAGE_BLOCKS = 1 << 13 };

typedef struct CoverageCounts {
    int64_t *blocks[COVERAGE_BLOCKS];
} CoverageCounts;

// Set as the counts are written: a trap during exit does not write them
// again, and a block run after it is in none.
static bool coverage_written;

// The counter's block in the thread's counts, made; NULL where there is no
// memory for it, and nothing is counted.
__attribute__((noinline)) static int64_t *coverage_block(SableThread *thread, uint64_t index) {
    if (index >= COVERAGE_BLOCKS) {
        sable_trap("a program has too many blocks to count for its coverage");
    }

    if (thread->coverage == NULL) {
        CoverageCounts *counts = calloc(1, sizeof *counts);
        if (counts == NULL) {
            return NULL;
        }

        __atomic_store_n(&thread->coverage, counts, __ATOMIC_RELEASE);
    }

    int64_t *block = thread->coverage->blocks[index];
    if (block == NULL) {
        block = calloc(COVERAGE_BLOCK, sizeof *block);
        __atomic_store_n(&thread->coverage->blocks[index], block, __ATOMIC_RELEASE);
    }

    return block;
}

// A program that is measured is mostly built unoptimized, its runtime too: the
// way that is taken nearly always is of few steps, and calls nothing.
void sable_coverage_hit(int64_t id) {
    SableThread *thread = this_thread_get();
    uint64_t index = (uint64_t)id >> COVERAGE_BLOCK_BITS;
    int64_t *block;
    if (thread == NULL || thread->coverage == NULL || index >= COVERAGE_BLOCKS || (block = thread->coverage->blocks[index]) == NULL) {
        block = coverage_block(current_thread(), index);
        if (block == NULL) {
            return;
        }
    }

    // No other thread writes it; whoever adds them up may read it now.
    block += id & (COVERAGE_BLOCK - 1);
    __atomic_store_n(block, __atomic_load_n(block, __ATOMIC_RELAXED) + 1, __ATOMIC_RELAXED);
}

// Every thread's counts of a block of counters, added up: whether any is
// not zero.
static bool coverage_sum(SableThread *threads, int64_t index, int64_t sums[COVERAGE_BLOCK]) {
    bool any = false;
    memset(sums, 0, COVERAGE_BLOCK * sizeof *sums);
    for (SableThread *thread = threads; thread != NULL; thread = thread->next) {
        CoverageCounts *counts = __atomic_load_n(&thread->coverage, __ATOMIC_ACQUIRE);
        int64_t *block = counts == NULL ? NULL : __atomic_load_n(&counts->blocks[index], __ATOMIC_ACQUIRE);
        if (block != NULL) {
            any = true;
            for (int i = 0; i < COVERAGE_BLOCK; i++) {
                sums[i] += __atomic_load_n(&block[i], __ATOMIC_RELAXED);
            }
        }
    }

    return any;
}

static void coverage_write(void) {
    if (__atomic_exchange_n(&coverage_written, true, __ATOMIC_ACQ_REL)) {
        return;
    }

    const char *path = getenv("SABLE_COVERAGE");
    if (path == NULL || path[0] == '\0') {
        return;
    }

    // Those made from now on are put before it.
    spin_lock(&threads_lock);
    SableThread *threads = all_threads;
    spin_unlock(&threads_lock);

    // One append, so that processes appending at once neither interleave
    // lines nor write over each other's (append_file).
    char *text = NULL;
    size_t length = 0, capacity = 0;
    for (int64_t index = 0; index < COVERAGE_BLOCKS; index++) {
        static int64_t sums[COVERAGE_BLOCK]; // not on the stack a trap may have run out of
        if (!coverage_sum(threads, index, sums)) {
            continue;
        }

        for (int64_t i = 0; i < COVERAGE_BLOCK; i++) {
            if (sums[i] == 0) {
                continue;
            }

            char line[48];
            int n = snprintf(line, sizeof line, "%lld %lld\n", (long long)(index * COVERAGE_BLOCK + i), (long long)sums[i]);
            if (length + (size_t)n + 1 > capacity) {
                size_t larger = (capacity + (size_t)n + 1) * 2;
                char *grown = realloc(text, larger);
                if (grown == NULL) {
                    break;
                }

                text = grown;
                capacity = larger;
            }

            memcpy(text + length, line, (size_t)n);
            length += (size_t)n;
        }
    }

    if (text != NULL) {
        append_file(path, text, length);
        free(text);
    }
}
