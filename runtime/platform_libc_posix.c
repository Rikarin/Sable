// What both platforms with a POSIX C library have (platform_posix.c,
// platform_wasi.c) and say alike: the heap, the clocks, the arguments, the
// environment and the working directory.

static inline void *alloc_aligned(size_t alignment, size_t size) {
    void *block = NULL;
    return posix_memalign(&block, alignment, size) == 0 ? block : NULL;
}

static inline void free_aligned(void *block) {
    free(block);
}

static inline size_t block_size(void *block) {
#if defined(__APPLE__)
    return malloc_size(block);
#else
    return malloc_usable_size(block);
#endif
}

// ---- Time (Sable.Time's floor) ------------------------------------------

// macOS has CLOCK_MONOTONIC in whole microseconds, and CLOCK_MONOTONIC_RAW,
// which counts through a sleep as it does, as fine as the processor's counter.
int64_t sable_time_monotonic(void) {
#if defined(__APPLE__)
    return (int64_t)clock_gettime_nsec_np(CLOCK_MONOTONIC_RAW);
#else
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
#endif
}

// WASI has one monotonic clock, and does not say whether it stops in a sleep.
// macOS counts CLOCK_MONOTONIC_RAW through a sleep, and CLOCK_UPTIME_RAW not;
// Linux's CLOCK_MONOTONIC already stops while the machine is suspended (its
// CLOCK_BOOTTIME is the one that does not).
int64_t sable_time_suspending(void) {
#if defined(__APPLE__)
    return (int64_t)clock_gettime_nsec_np(CLOCK_UPTIME_RAW);
#else
    return sable_time_monotonic();
#endif
}

int64_t sable_time_wall_clock(void) {
    struct timespec now;
    clock_gettime(CLOCK_REALTIME, &now);
    return (int64_t)now.tv_sec * 1000000000 + now.tv_nsec;
}

// At least as long as asked: nanosleep resumes after a signal.
void sable_time_sleep(int64_t nanoseconds) {
    if (nanoseconds <= 0) {
        return;
    }

    struct timespec wait = { (time_t)(nanoseconds / 1000000000), (long)(nanoseconds % 1000000000) };
    while (nanosleep(&wait, &wait) != 0 && errno == EINTR) {
    }
}

// ---- Arguments and the environment -------------------------------------------

static char **platform_arguments(int argc, char **argv, int *count) {
    *count = argc;
    return argv;
}

static char *environment_variable(const char *name) {
    const char *value = getenv(name);
    return value == NULL ? NULL : copy_text(value);
}

static char *current_directory(void) {
    // Of any length: a path walked down to may be longer than one that a
    // call takes.
    for (size_t size = 4096;; size *= 2) {
        char *path = malloc(size);
        if (path == NULL) {
            sable_trap("out of memory");
        }

        if (getcwd(path, size) != NULL) {
            return path;
        }

        // ENOENT: the directory is there no more.
        free(path);
        if (errno != ERANGE) {
            return NULL;
        }
    }
}
