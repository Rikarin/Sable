// Port of mutex-threads.sb: threads and a pthread mutex.
#include <pthread.h>
#include "../../support/c/bench.h"
#include "../../support/c/checked.h"

static pthread_mutex_t gate = PTHREAD_MUTEX_INITIALIZER;
static int64_t count;
static int threads = 8;

static void *work(void *unused) {
    (void)unused;
    for (int i = 0; i < 1000000 / threads; i++) {
        pthread_mutex_lock(&gate);
        count = add_i(count, 1);
        pthread_mutex_unlock(&gate);
    }
    return NULL;
}

static void run(void) {
    count = 0;
    pthread_t running[100];
    for (int t = 0; t < threads; t++) {
        if (pthread_create(&running[t], NULL, work, NULL) != 0) trap("pthread_create");
    }
    for (int t = 0; t < threads; t++) pthread_join(running[t], NULL);
    bench_printf("%lld\n", (long long)count);
}

int main(int argc, char **argv) {
    for (int i = 1; i + 1 < argc; i++) {
        if (strcmp(argv[i], "--case") == 0) {
            threads = atoi(argv[i + 1] + (argv[i + 1][0] == '('));
        }
    }

    return bench_main(argc, argv, run);
}
