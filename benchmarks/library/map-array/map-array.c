// Port of map-array.sb: a new array each round, written by a loop.
#include "../../support/c/bench.h"
#include "../../support/c/checked.h"

enum { COUNT = 16384 };

static int64_t *values;

static void setup(void) {
    values = xrealloc(NULL, COUNT * sizeof(int64_t));
    for (int64_t i = 0; i < COUNT; i++) values[i] = i * 7919 % 4001 - 2000;
}

static void run(void) {
    int64_t total = 0;
    for (int64_t round = 0; round < 2000; round++) {
        const int64_t *from = opaque(values);
        int64_t *mapped = xrealloc(NULL, COUNT * sizeof(int64_t));
        for (int64_t i = 0; i < COUNT; i++) mapped[i] = add_i(mul_i(from[i], 2), 1);
        total = add_i(total, add_i(mapped[round % COUNT], COUNT));
        free(mapped);
    }
    bench_printf("%lld\n", (long long)total);
}

BENCH_MAIN_WITH(run, setup)
