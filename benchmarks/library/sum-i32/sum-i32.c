// Port of sum-i32.sb: the same loop, its overflow checked.
#include "../../support/c/bench.h"
#include "../../support/c/checked.h"

enum { COUNT = 100000 };

static int32_t *xs;

static int32_t sum(const int32_t *a, int64_t n) {
    int32_t s = 0;
    for (int64_t i = 0; i < n; i++) {
        if (__builtin_add_overflow(s, a[i], &s)) trap("integer overflow");
    }
    return s;
}

static void setup(void) {
    xs = xrealloc(NULL, COUNT * sizeof(int32_t));
    for (int i = 0; i < COUNT; i++) xs[i] = i % 17 - 8;
}

static void run(void) {
    int64_t total = 0;
    for (int round = 0; round < 1000; round++) total = add_i(total, sum(opaque(xs), COUNT));
    bench_printf("%lld\n", (long long)total);
}

BENCH_MAIN_WITH(run, setup)
