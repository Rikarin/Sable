// Port of array-contains.sb: C has no contains, so a loop.
#include "../../support/c/bench.h"
#include "../../support/c/checked.h"

enum { COUNT = 65536 };

static int64_t *values;

static int contains(const int64_t *a, int64_t n, int64_t value) {
    for (int64_t i = 0; i < n; i++) {
        if (a[i] == value) return 1;
    }
    return 0;
}

static void setup(void) {
    values = xrealloc(NULL, COUNT * sizeof(int64_t));
    for (int64_t i = 0; i < COUNT; i++) values[i] = i % 97;
    values[65530] = 999;
}

static void run(void) {
    int64_t total = 0;
    for (int64_t round = 0; round < 1000; round++) {
        const int64_t *array = opaque(values);
        total = add_i(total, contains(array, COUNT, 999) ? round : 0);
        total = add_i(total, contains(array, COUNT, -1) ? 1 : 0);
    }
    bench_printf("%lld\n", (long long)total);
}

BENCH_MAIN_WITH(run, setup)
