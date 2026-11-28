// Port of dot-f64.sb: the same loop, in order.
#include "../../support/c/bench.h"
#include "../../support/c/checked.h"

enum { COUNT = 16384 };

static double *xs, *ys;

static double dot(const double *a, const double *b, int64_t n) {
    double s = 0.0;
    for (int64_t i = 0; i < n; i++) s += a[i] * b[i];
    return s;
}

static void setup(void) {
    xs = xrealloc(NULL, COUNT * sizeof(double));
    ys = xrealloc(NULL, COUNT * sizeof(double));
    for (int i = 0; i < COUNT; i++) {
        xs[i] = (double)(i % 17) * 0.5;
        ys[i] = (double)(i % 13) * 0.25;
    }
}

static void run(void) {
    double total = 0.0;
    for (int round = 0; round < 2000; round++) total += dot(opaque(xs), ys, COUNT);
    bench_printf("%lld\n", (long long)total);
}

BENCH_MAIN_WITH(run, setup)
