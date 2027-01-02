// pthreads' locks and threads, for both platforms that have them
// (platform_posix.c, platform_wasi.c where a module has threads).

static void mutex_init(PlatformMutex *mutex) {
    pthread_mutex_init(mutex, NULL);
}

static void mutex_lock(PlatformMutex *mutex) {
    pthread_mutex_lock(mutex);
}

static void mutex_unlock(PlatformMutex *mutex) {
    pthread_mutex_unlock(mutex);
}

static bool mutex_try_lock(PlatformMutex *mutex) {
    return pthread_mutex_trylock(mutex) == 0;
}

// What it looks like now, without taking its cache line from the thread that
// holds it; true where the system's mutex does not say.
static bool mutex_looks_free(PlatformMutex *mutex) {
#if defined(__GLIBC__)
    return __atomic_load_n(&mutex->__data.__lock, __ATOMIC_RELAXED) == 0;
#else
    (void)mutex;
    return true;
#endif
}

// A timed wait counts on the monotonic clock: macOS waits for a relative
// time, and elsewhere the condition is made to use that clock.
static void condition_init(PlatformCondition *condition) {
#if defined(__APPLE__)
    pthread_cond_init(condition, NULL);
#else
    pthread_condattr_t attributes;
    pthread_condattr_init(&attributes);
    pthread_condattr_setclock(&attributes, CLOCK_MONOTONIC);
    pthread_cond_init(condition, &attributes);
    pthread_condattr_destroy(&attributes);
#endif
}

static void condition_wait(PlatformCondition *condition, PlatformMutex *mutex, int64_t until) {
    if (until < 0) {
        pthread_cond_wait(condition, mutex);
        return;
    }

#if defined(__APPLE__)
    int64_t left = until - sable_time_monotonic();
    if (left <= 0) {
        return;
    }

    if (left > 86400000000000) {
        left = 86400000000000; // a day at most: the caller waits again
    }

    struct timespec wait = { (time_t)(left / 1000000000), (long)(left % 1000000000) };
    pthread_cond_timedwait_relative_np(condition, mutex, &wait);
#else
    struct timespec deadline = { (time_t)(until / 1000000000), (long)(until % 1000000000) };
    pthread_cond_timedwait(condition, mutex, &deadline);
#endif
}

static void condition_signal(PlatformCondition *condition) {
    pthread_cond_signal(condition);
}

static void condition_broadcast(PlatformCondition *condition) {
    pthread_cond_broadcast(condition);
}

// What macOS's kernel keeps of them by their address goes too (#1249).
static void mutex_destroy(PlatformMutex *mutex) {
    pthread_mutex_destroy(mutex);
}

static void condition_destroy(PlatformCondition *condition) {
    pthread_cond_destroy(condition);
}

#if !defined(__wasi__)
// Whether the calling thread was given processors, or a priority, of its own.
// On Linux a thread it starts would have them too.
typedef struct Placed {
    bool bound, ranked;
} Placed;

static _Thread_local Placed placed_here;

// The calling thread, just started by one so placed, is where the program
// started, and as urgent: as on every other system.
static void placement_undo(Placed starter);
#endif

typedef struct ThreadStart {
    void (*run)(void *argument);
    void *argument;
#if !defined(__wasi__)
    Placed starter;
#endif
} ThreadStart;

static void *thread_main(void *pointer) {
    ThreadStart start = *(ThreadStart *)pointer;
    free(pointer);
#if defined(__wasi__)
    start.run(start.argument);
#else
    placement_undo(start.starter);
    // A stack for the overflow handler, for as long as the thread runs.
    char *memory = malloc(SIGNAL_STACK);
    stack_low = thread_stack_low();
    bool given = give_signal_stack(memory);
    start.run(start.argument);
    if (given) {
        stack_t none = { .ss_flags = SS_DISABLE, .ss_size = SIGNAL_STACK };
        sigaltstack(&none, NULL);
    }

    free(memory);
#endif
    return NULL;
}

static _Thread_local int thread_start_failure;

static int thread_start_error(char **text) {
    *text = copy_text(strerror(thread_start_failure));
    return thread_start_failure;
}

static bool thread_start_sized(void (*run)(void *argument), void *argument, size_t stack) {
    ThreadStart *start = malloc(sizeof *start);
    if (start == NULL) {
        thread_start_failure = ENOMEM;
        return false;
    }

    start->run = run;
    start->argument = argument;
    pthread_attr_t attributes;
    pthread_attr_init(&attributes);
    // Whole pages, and room for a handler's frames and the runtime's own. On
    // WASI it is the heap's, in the linear memory every thread shares.
    enum { LEAST = 256 * 1024 };
    stack = stack < LEAST ? LEAST : stack;
#if !defined(__wasi__)
    start->starter = placed_here;
    size_t page = (size_t)sysconf(_SC_PAGESIZE);
    stack = stack > SIZE_MAX - page ? SIZE_MAX / page * page : (stack + page - 1) / page * page;
#endif
    pthread_attr_setdetachstate(&attributes, PTHREAD_CREATE_DETACHED);
    pthread_t thread;
    thread_start_failure = pthread_attr_setstacksize(&attributes, stack);
    if (thread_start_failure == 0) {
        thread_start_failure = pthread_create(&thread, &attributes, thread_main, start);
    }

    pthread_attr_destroy(&attributes);
    if (thread_start_failure != 0) {
        free(start);
    }

    return thread_start_failure == 0;
}

// As large as the main thread's usually is: a task's calls run here.
static bool thread_start(void (*run)(void *argument), void *argument) {
    return thread_start_sized(run, argument, THREAD_STACK);
}

static void thread_yield(void) {
    sched_yield();
}

static void foreign_thread_end(void *pointer); // foreign.c

#if defined(__APPLE__)
// Run while the thread's own variables are still there, which a pthread key's
// destructor may come after.
void _tlv_atexit(void (*run)(void *value), void *value);

static void platform_at_thread_exit(void *value) {
    _tlv_atexit(foreign_thread_end, value);
}
#else
static pthread_key_t foreign_key;

static void foreign_key_make(void) {
    if (pthread_key_create(&foreign_key, foreign_thread_end) != 0) {
        sable_trap("no thread key is left");
    }
}

static void platform_at_thread_exit(void *value) {
    static pthread_once_t once = PTHREAD_ONCE_INIT;
    pthread_once(&once, foreign_key_make);
    pthread_setspecific(foreign_key, value);
}
#endif
