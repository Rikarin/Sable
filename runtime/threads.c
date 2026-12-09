// The Sable runtime: threads — what every part shares now that tasks run on
// several of them at once.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Threads -----------------------------------------------------------------

// Tasks run on a pool of threads, one per core (tasks.c), and the program's
// own thread runs its entry and the main executor. Each thread has a state
// of its own (SableThread): the blocks its allocations come from first
// (memory.c), and what it has counted for SABLE_STATS and SABLE_CHECK_LEAKS,
// added up as the program ends. A thread's state is made the first time it
// asks for it and kept for as long as the program runs: the pool's threads
// never end.
//
// What the threads share is guarded by a spin lock where the work under it
// is a few instructions — a size class's slabs, the weak references' table,
// the set of live objects — and by the platform's mutex where a thread may
// wait for a while (the executor's).

// Sizes of the allocator's classes (memory.c), which each thread keeps blocks of.
enum { SMALL_CLASSES = 21 };

typedef struct BlockCache {
    void *head;    // blocks, each holding the next
    int32_t count;
} BlockCache;

typedef struct SableThread {
    BlockCache blocks[SMALL_CLASSES];
    // Counted by this thread alone; another may have made what it frees.
    // Objects allocated, and objects gone less those made in frames: what is
    // alive is the one less the other, added up over the threads.
    int64_t allocations, gone_objects;
    int64_t frames_made, frame_chunks; // async frames (frames.c)
    int64_t tasks_spawned;
    struct SableThread *next; // every thread's, the latest first
    int32_t index;            // how many were made before it
    int32_t local_count;      // the places of its table of thread-locals, and
    int32_t last_local;       // the place last made in it, and one (parallel.c)
    struct ThreadLocalValue *locals;
    struct OsThread *os;      // what Thread.current is, once asked for; counted
    bool attached;            // its thread is one C may call into: foreign.c
    bool ends;                // its thread may end while the program runs on (foreign.c)
    struct SableChunk *spare_chunk; // a region's chunk, zero, kept for the next region (references.c)
    // Its epoch (epochs.c): 0 while it is not pinned, else the global epoch
    // it pinned in, twice, plus one; how deep it is pinned, and how many
    // times it has pinned.
    int64_t epoch_local;
    int32_t epoch_depth, epoch_pins;
} SableThread;

static SableThread *all_threads;

// Where each thread finds its state. On Apple's systems a _Thread_local is
// reached through a call (_tlv_get_addr), and every allocation and every
// free asks: there it is a pthread key's slot instead, read straight from
// the thread's own table, whose address the machine keeps in a register.
// That is all pthread_getspecific does (libpthread's
// _pthread_getspecific_direct), less the call.
#if defined(__APPLE__) && (defined(__aarch64__) || defined(__x86_64__))
#include <pthread.h>

static pthread_key_t thread_key;
static bool thread_key_made;

static void make_thread_key(void) {
    if (pthread_key_create(&thread_key, NULL) != 0) {
        abort();
    }

    __atomic_store_n(&thread_key_made, true, __ATOMIC_RELEASE);
}

static inline SableThread *this_thread_get(void) {
    if (__builtin_expect(!__atomic_load_n(&thread_key_made, __ATOMIC_ACQUIRE), 0)) {
        static pthread_once_t once = PTHREAD_ONCE_INIT;
        pthread_once(&once, make_thread_key);
    }

#if defined(__aarch64__)
    uintptr_t base;
    __asm__("mrs %0, tpidrro_el0" : "=r"(base));
    return ((SableThread *const *)(base & ~(uintptr_t)7))[thread_key];
#else
    SableThread *thread;
    __asm__("movq %%gs:(,%1,8), %0" : "=r"(thread) : "r"((uintptr_t)thread_key));
    return thread;
#endif
}

static inline void this_thread_set(SableThread *thread) {
    pthread_setspecific(thread_key, thread);
}
#else
static _Thread_local SableThread *this_thread;

static inline SableThread *this_thread_get(void) {
    return this_thread;
}

static inline void this_thread_set(SableThread *thread) {
    this_thread = thread;
}
#endif

// A pause in a spin: the processor's hint that this is a wait loop. On ARM
// 'yield' does nothing on most cores, and 'isb' is as long as x86's 'pause'.
static inline void spin_pause(void) {
#if defined(__aarch64__)
    __asm__ __volatile__("isb");
#elif defined(__x86_64__) || defined(__i386__)
    __builtin_ia32_pause();
#endif
}

// A lock for a few instructions: taken by spinning, then by letting
// another thread run, since its holder may have been preempted.
typedef struct SpinLock {
    int32_t held;
} SpinLock;

__attribute__((noinline)) static void spin_lock_held(SpinLock *lock) {
    int spins = 0;
    do {
        while (__atomic_load_n(&lock->held, __ATOMIC_RELAXED)) {
            if (++spins > 64) {
                thread_yield();
                spins = 0;
            } else {
                spin_pause();
            }
        }
    } while (__atomic_exchange_n(&lock->held, 1, __ATOMIC_ACQUIRE));
}

static inline void spin_lock(SpinLock *lock) {
    if (__builtin_expect(__atomic_exchange_n(&lock->held, 1, __ATOMIC_ACQUIRE), 0)) {
        spin_lock_held(lock);
    }
}

static inline void spin_unlock(SpinLock *lock) {
    __atomic_store_n(&lock->held, 0, __ATOMIC_RELEASE);
}

static SpinLock threads_lock;

_Noreturn void sable_trap(const char *message);

__attribute__((noinline)) static SableThread *make_thread(void) {
    // On cache lines of its own: the thread writes it all the time, and what
    // malloc puts beside it may be another's. It lasts as long as the program.
    enum { LINE = 128 };
    char *block = calloc(1, sizeof(SableThread) + 2 * LINE);
    if (block == NULL) {
        sable_trap("out of memory");
    }

    SableThread *thread = (SableThread *)(((uintptr_t)block + LINE - 1) & ~(uintptr_t)(LINE - 1));

    spin_lock(&threads_lock);
    thread->next = all_threads;
    thread->index = all_threads != NULL ? all_threads->index + 1 : 0;
    all_threads = thread;
    spin_unlock(&threads_lock);
    this_thread_set(thread);
    return thread;
}

// The calling thread's state, made the first time.
static inline SableThread *current_thread(void) {
    SableThread *thread = this_thread_get();
    return thread != NULL ? thread : make_thread();
}

// ---- Globals set up on first use ------------------------------------------------

// A library's global with an initialiser is set up the first time code
// reaches it, not as the program starts (SilGen.setUpOnFirstUse): compiled
// code reads the global's token, and calls here unless it is 1, set up. The
// token is 0 until a thread starts the initialiser, then that thread's state
// until it is done: another thread that reaches the global meanwhile waits,
// and the thread itself, reaching it again from its own initialiser, is a
// cycle, which traps rather than waits for ever.
__attribute__((noinline)) void sable_global_once(int64_t *token, void (*initialiser)(void)) {
    int64_t self = (int64_t)(intptr_t)current_thread();
    int64_t seen = 0;
    if (__atomic_compare_exchange_n(token, &seen, self, false, __ATOMIC_ACQUIRE, __ATOMIC_ACQUIRE)) {
        initialiser();
        __atomic_store_n(token, 1, __ATOMIC_RELEASE);
        return;
    }

    if (seen == self) {
        sable_trap("a global's initial value needs the global itself");
    }

    int spins = 0;
    while (__atomic_load_n(token, __ATOMIC_ACQUIRE) != 1) {
        if (++spins > 64) {
            thread_yield();
            spins = 0;
        } else {
            spin_pause();
        }
    }
}

// The deinits of the globals set up on first use that hold what is
// released, in the order they were set up: run as the program ends, the
// last first, before the leak check counts what is left (objects.c).
static SpinLock global_deinits_lock;
static void (**global_deinits)(void);
static int64_t global_deinit_count, global_deinit_room;

void sable_global_at_exit(void (*deinit)(void)) {
    spin_lock(&global_deinits_lock);
    if (global_deinit_count == global_deinit_room) {
        int64_t room = global_deinit_room == 0 ? 16 : global_deinit_room * 2;
        void (**grown)(void) = realloc(global_deinits, (size_t)room * sizeof *grown);
        if (grown == NULL) {
            spin_unlock(&global_deinits_lock);
            sable_trap("out of memory");
        }

        global_deinits = grown;
        global_deinit_room = room;
    }

    global_deinits[global_deinit_count++] = deinit;
    spin_unlock(&global_deinits_lock);
}

static void run_global_deinits(void) {
    for (;;) {
        spin_lock(&global_deinits_lock);
        if (global_deinit_count == 0) {
            spin_unlock(&global_deinits_lock);
            return;
        }

        void (*deinit)(void) = global_deinits[--global_deinit_count];
        spin_unlock(&global_deinits_lock);
        deinit();
    }
}

// A count only its thread changes, read by another as the program ends.
static inline void thread_count(int64_t *count, int64_t by) {
    __atomic_store_n(count, *count + by, __ATOMIC_RELAXED);
}

// Whether SABLE_STATS asked for counts of retains and releases: compiled
// code counts only then (LlvmEmitter's sable.retain), each with an atomic
// add, so that a program that does not ask shares no counter between cores.
bool sable_counting;
int64_t sable_retains, sable_releases;
// Counted while sable_counting: the bytes asked for, objects' and buffers';
// and raw memory's (NativeMemory, RawPtr), blocks and bytes as malloc is
// asked for them, which no object holds.
static int64_t bytes_allocated;
static int64_t native_allocations, native_bytes;

static inline void count_retain(void) {
    if (sable_counting) {
        __atomic_fetch_add(&sable_retains, 1, __ATOMIC_RELAXED);
    }
}

__attribute__((noinline)) static void count_allocated(int64_t size) {
    __atomic_fetch_add(&bytes_allocated, size, __ATOMIC_RELAXED);
}

__attribute__((noinline)) static void count_native(int64_t size) {
    __atomic_fetch_add(&native_allocations, 1, __ATOMIC_RELAXED);
    __atomic_fetch_add(&native_bytes, size, __ATOMIC_RELAXED);
}

static inline void count_release(void) {
    if (sable_counting) {
        __atomic_fetch_add(&sable_releases, 1, __ATOMIC_RELAXED);
    }
}
