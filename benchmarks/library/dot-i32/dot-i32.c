// Port of dot-i32.sb: the same loop, its overflow checked.
#include "../../support/c/bench.h"
#include "../../support/c/checked.h"

enum { COUNT = 16384 };

static int32_t *xs, *ys;

static int32_t dot(const int32_t *a, const int32_t *b, int64_t n) {
    int32_t s = 0;
    for (int64_t i = 0; i < n; i++) {
        int32_t product;
        if (__builtin_mul_overflow(a[i], b[i], &product) || __builtin_add_overflow(s, product, &s)) trap("integer overflow");
    }
    return s;
}

static void setup(void) {
    xs = xrealloc(NULL, COUNT * sizeof(int32_t));
    ys = xrealloc(NULL, COUNT * sizeof(int32_t));
    for (int i = 0; i < COUNT; i++) {
        xs[i] = i % 17 - 8;
        ys[i] = i % 13 - 5;
    }
}

static void run(void) {
    int64_t total = 0;
    for (int round = 0; round < 4000; round++) total = add_i(total, dot(opaque(xs), ys, COUNT));
    bench_printf("%lld\n", (long long)total);
}

BENCH_MAIN_WITH(run, setup)
