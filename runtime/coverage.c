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

// Blocks run on every thread: the table grows, and counts, under a lock.
static SpinLock coverage_lock;
static int64_t *coverage_counts;
static int64_t coverage_size;
// Set once the counts are written: a block run after that (by a handler
// the C runtime runs later) is not counted, and a trap during exit does not
// write the counts again.
static bool coverage_written;

static void coverage_write(void) {
    spin_lock(&coverage_lock);
    int64_t *counts = coverage_counts;
    int64_t size = coverage_size;
    coverage_counts = NULL;
    coverage_size = 0;
    coverage_written = true;
    spin_unlock(&coverage_lock);
    if (counts == NULL) {
        return;
    }

    const char *path = getenv("SABLE_COVERAGE");
    if (path == NULL || path[0] == '\0') {
        free(counts);
        return;
    }

    // One append, so that processes appending at once neither interleave
    // lines nor write over each other's (append_file).
    char *text = NULL;
    size_t length = 0, capacity = 0;
    for (int64_t id = 0; id < size; id++) {
        if (counts[id] == 0) {
            continue;
        }

        char line[48];
        int n = snprintf(line, sizeof line, "%lld %lld\n", (long long)id, (long long)counts[id]);
        if (length + (size_t)n + 1 > capacity) {
            capacity = (capacity + (size_t)n + 1) * 2;
            char *grown = realloc(text, capacity);
            if (grown == NULL) {
                break;
            }

            text = grown;
        }

        memcpy(text + length, line, (size_t)n);
        length += (size_t)n;
    }

    if (text != NULL) {
        append_file(path, text, length);
        free(text);
    }

    free(counts);
}

void sable_coverage_hit(int64_t id) {
    spin_lock(&coverage_lock);
    if (coverage_written) {
        spin_unlock(&coverage_lock);
        return;
    }

    if (id >= coverage_size) {
        int64_t size = coverage_size == 0 ? 1024 : coverage_size;
        while (size <= id) {
            size *= 2;
        }

        int64_t *grown = realloc(coverage_counts, (size_t)size * sizeof *grown);
        if (grown == NULL) {
            spin_unlock(&coverage_lock);
            return;
        }

        memset(grown + coverage_size, 0, (size_t)(size - coverage_size) * sizeof *grown);
        coverage_counts = grown;
        coverage_size = size;
    }

    coverage_counts[id]++;
    spin_unlock(&coverage_lock);
}
