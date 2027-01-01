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
enum { SMALL_CLASSES = 24 };

typedef struct BlockCache {
    void *head;    // blocks, each holding the next
    int32_t room;  // how many more it may hold before it gives a batch back
    int32_t limit; // how many it may hold: zero until it has held any
} BlockCache;

typedef struct SableThread {
    BlockCache blocks[SMALL_CLASSES];
    // The slab each cache takes blocks from, which no other thread does:
    // apart, so that a cache stays two words, as the allocations it is
    // part of everywhere address it.
    struct Slab *owned[SMALL_CLASSES];
    // Counted by this thread alone; another may have made what it frees.
    // Objects allocated, and objects gone less those made in frames: what is
    // alive is the one less the other, added up over the threads.
    int64_t allocations, gone_objects;
    int64_t frames_made, frame_chunks; // async frames (frames.c)
    int64_t tasks_spawned;
    int64_t threads_spawned;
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
    int32_t epoch_depth;
    uint32_t epoch_pins;
    // How deep its releases nest, and those put off past the limit
    // (memory.c): here rather than a _Thread_local, which on Apple's systems
    // is reached through a call, each last release.
    int32_t release_nesting;
    int32_t release_outer; // how deep outside the deinit that runs (sable_deinit_begin)
    int64_t release_deferred_count, release_deferred_capacity;
    struct SableObject **release_deferred;
    int64_t release_base; // how many were put off outside it
    struct CoverageCounts *coverage; // of the blocks it ran, in a coverage build (coverage.c)
    uintptr_t system;         // its own_thread, once it has rested
    bool rests;               // one of the runtime's own, it waits for work (thread_rests)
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

__attribute__((always_inline)) static inline SableThread *this_thread_get(void) {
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

__attribute__((always_inline)) static inline SableThread *this_thread_get(void) {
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

// A lock for a few instructions: a word, all zero where it is free, so that
// a static one needs no setting up, and one a thread may take before the
// runtime has begun. A thread that finds it held spins for a moment, as its
// holder is mostly done by then; a holder that is not has likely been
// preempted, and is waited for asleep, so that where there are more threads
// than cores those that wait leave the cores to those that work.
//
// The thread that takes it is the one that lets it go. Neither sleeping nor
// waking allocates: the allocator's own locks are these.
#if defined(__APPLE__)
// The system's lock of a word. It knows its holder, and has it run at the
// priority of the threads that wait for it: one of a low quality-of-service
// class would else keep them waiting for as long as others are busy.
#include <os/lock.h>

typedef struct SpinLock {
    os_unfair_lock system;
} SpinLock;

static inline bool spin_try_lock(SpinLock *lock) {
    return os_unfair_lock_trylock(&lock->system);
}

static inline bool spin_looks_held(SpinLock *lock) {
    (void)lock;
    return false; // it does not say
}

static void spin_lock_wait(SpinLock *lock) {
    os_unfair_lock_lock(&lock->system);
}

static inline void spin_unlock(SpinLock *lock) {
    os_unfair_lock_unlock(&lock->system);
}
#else
// 'held' says whether a thread has it, and no more: letting go is a plain
// store, as a lock that only spins has, then a look at whether any thread
// sleeps. An exchange that told of a sleeper in the same step would cost each
// release a locked instruction, as much as taking the lock, and it is the
// sleeper, who waits for microseconds anyway, that can pay.
//
// Those asleep, or about to be, count themselves outside the lock: it may be
// gone as soon as it is free, with what it is part of, so a release reads
// nothing of it after. They are counted in 'all', for every lock, which a
// release looks at (one load from a line that is seldom written), and by the
// lock's address, which it looks at only where that is not zero, so as not to
// ask the system to wake a thread of another lock. Two locks may share that
// one, which costs a wake of no one.
//
// - A release stores that the lock is free, then loads the counts; a sleeper
//   counts itself, then compares the lock ('word_wait', which compares and
//   sleeps as one step). A processor may do the release's load before others
//   see its store, so between the sleeper's two is a barrier on every
//   processor that runs this process (process_barrier). Where the barrier
//   finds a release past a load, its store is seen by the sleeper after,
//   who does not sleep; where it finds it before both loads, they come
//   after the counts were added to, and the release wakes. So none sleeps
//   through the release it waits for. It is enough once, before the first
//   sleep: the sleeper stays counted until it has the lock.
// - Waking one is enough, however many sleep. The one woken takes the lock, or
//   finds it taken by another that came and sleeps again; whichever holds it
//   sees, as it lets go, that some are counted, and wakes the next.
// - A holder that is preempted, for however long, is slept for, and wakes one
//   once it runs again. One preempted between its store and its wake
//   holds up those asleep alone, and only if none else comes: the lock is free,
//   and any that takes it wakes one as it lets go.
// - What one holder wrote the next one reads: the exchange that takes the lock
//   acquires what the store released. The sleep orders nothing.
//
// Where the system has no such barrier (an old Linux, a sandbox, WASI's
// threads) a release may miss a sleeper, so it sleeps a millisecond at most
// and looks again.
typedef struct SpinLock {
    int32_t held;
} SpinLock;

static struct {
    _Alignas(128) int32_t all;
    int32_t by_lock[64];
    _Alignas(128) char after[1];
} spin_sleepers;

static int32_t *spin_sleepers_of(const SpinLock *lock) {
    return &spin_sleepers.by_lock[((uint32_t)((uintptr_t)lock >> 2) * 0x9E3779B1u) >> 26];
}

static inline bool spin_try_lock(SpinLock *lock) {
    return __atomic_exchange_n(&lock->held, 1, __ATOMIC_ACQUIRE) == 0;
}

static inline bool spin_looks_held(SpinLock *lock) {
    return __atomic_load_n(&lock->held, __ATOMIC_RELAXED) != 0;
}

static void spin_lock_wait(SpinLock *lock) {
    int32_t *sleepers = spin_sleepers_of(lock);
    __atomic_fetch_add(sleepers, 1, __ATOMIC_SEQ_CST);
    __atomic_fetch_add(&spin_sleepers.all, 1, __ATOMIC_SEQ_CST);
    int64_t longest = process_barrier() ? -1 : 1000000;
    while (spin_looks_held(lock) || !spin_try_lock(lock)) {
        word_wait(&lock->held, 1, longest);
    }

    __atomic_fetch_sub(&spin_sleepers.all, 1, __ATOMIC_RELAXED);
    __atomic_fetch_sub(sleepers, 1, __ATOMIC_RELAXED);
}

__attribute__((noinline)) static void spin_wake(SpinLock *lock) {
    if (__atomic_load_n(spin_sleepers_of(lock), __ATOMIC_RELAXED) != 0) {
        word_wake(&lock->held);
    }
}

static inline void spin_unlock(SpinLock *lock) {
    __atomic_store_n(&lock->held, 0, __ATOMIC_RELEASE);
    __atomic_signal_fence(__ATOMIC_SEQ_CST);
    if (__builtin_expect(__atomic_load_n(&spin_sleepers.all, __ATOMIC_RELAXED) != 0, 0)) {
        spin_wake(lock);
    }
}
#endif

// How often a thread looks again before it sleeps, the pauses between
// doubling up to the most, and from there letting any other thread run that
// waits for the processor: some tens of microseconds in all, about what a
// sleep and its wake cost the two threads.
enum { SPIN_LOCK_TURNS = 24, SPIN_LOCK_PAUSES = 32 };

__attribute__((noinline)) static void spin_lock_held(SpinLock *lock) {
    int pauses = 1;
    for (int turn = 0; turn < SPIN_LOCK_TURNS; turn++) {
        for (int pause = 0; pause < pauses; pause++) {
            spin_pause();
        }

        if (pauses < SPIN_LOCK_PAUSES) {
            pauses *= 2;
        } else {
            thread_yield();
        }

        if (!spin_looks_held(lock) && spin_try_lock(lock)) {
            return;
        }
    }

    spin_lock_wait(lock);
}

static inline void spin_lock(SpinLock *lock) {
    if (__builtin_expect(!spin_try_lock(lock), 0)) {
        spin_lock_held(lock);
    }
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

// How many states there are, of threads at work and of those that ended,
// which the next ones are given: what a test counts.
int64_t sable_thread_states(void) {
    spin_lock(&threads_lock);
    int64_t count = all_threads == NULL ? 0 : all_threads->index + 1;
    spin_unlock(&threads_lock);
    return count;
}

// The calling thread's state, made the first time.
static inline SableThread *current_thread(void) {
    SableThread *thread = this_thread_get();
    return thread != NULL ? thread : make_thread();
}

// The calling thread, one of the runtime's own, waits for work from now on, or no longer does: in none of the program's code meanwhile, which its
// frames do not say where they have no names (watchdog.c).
static void thread_rests(bool rests) {
    SableThread *thread = current_thread();
    if (thread->system == 0) {
        thread->system = own_thread();
    }

    __atomic_store_n(&thread->rests, rests, __ATOMIC_RELEASE);
}

// Whether the thread, by its own_thread, does.
static bool thread_is_resting(uintptr_t system) {
    spin_lock(&threads_lock);
    SableThread *thread = all_threads;
    spin_unlock(&threads_lock);
    while (thread != NULL && !(__atomic_load_n(&thread->rests, __ATOMIC_ACQUIRE) && thread->system == system)) {
        thread = thread->next;
    }

    return thread != NULL;
}

// ---- Globals set up on first use ------------------------------------------------

// A library's global with an initializer is set up the first time code
// reaches it, not as the program starts (SilGen.setUpOnFirstUse): compiled
// code reads the global's token, and calls here unless it is 1, set up. The
// token is 0 until a thread starts the initializer, then that thread's state
// until it is done: another thread that reaches the global meanwhile waits,
// and the thread itself, reaching it again from its own initializer, is a
// cycle, which traps rather than waits for ever. An initializer that panics,
// where that is caught (traps.c's catch_trap), leaves the token 0 again: the
// next to reach the global, one that waits already too, starts it anew.
typedef struct GlobalMaking {
    struct GlobalMaking *outer; // the one whose initializer this one's is reached from
    int64_t *token;
} GlobalMaking;

static _Thread_local GlobalMaking *globals_making;

// Where threads sleep until a global that another is making is made: one
// place for them all, as few programs ever have a thread wait here. A token
// that stops naming its maker does so under the lock, and a sleeper looks at
// it under the lock, so none goes to sleep after the wake meant for it.
// Compiled code reads the token without the lock: what it reads the release
// here orders.
static PlatformMutex globals_made_lock = MUTEX_INITIALIZER;
static PlatformCondition globals_made = CONDITION_INITIALIZER;

// The global made (1), or to be made anew (0), by the thread that was making
// it; those asleep look again.
static void global_settle(int64_t *token, int64_t state) {
    mutex_lock(&globals_made_lock);
    __atomic_store_n(token, state, __ATOMIC_RELEASE);
    condition_broadcast(&globals_made);
    mutex_unlock(&globals_made_lock);
}

// Sleeps while the thread named is making the global.
static void global_await(int64_t *token, int64_t maker) {
    mutex_lock(&globals_made_lock);
    while (__atomic_load_n(token, __ATOMIC_RELAXED) == maker) {
        condition_wait(&globals_made, &globals_made_lock, -1);
    }

    mutex_unlock(&globals_made_lock);
}

__attribute__((noinline)) void sable_global_once(int64_t *token, void (*initializer)(void)) {
    int64_t self = (int64_t)(intptr_t)current_thread();
    for (int spins = 0;;) {
        int64_t seen = 0;
        if (__atomic_compare_exchange_n(token, &seen, self, false, __ATOMIC_ACQUIRE, __ATOMIC_ACQUIRE)) {
            GlobalMaking making = { globals_making, token };
            globals_making = &making;
            initializer();
            globals_making = making.outer;
            global_settle(token, 1);
            return;
        }

        if (seen == 1) {
            return;
        }

        if (seen == self) {
            sable_trap("a global's initial value needs the global itself");
        }

        // Most are made in less time than a sleep and its wake take.
        if (++spins > 64) {
            global_await(token, seen);
            spins = 0;
        } else {
            spin_pause();
        }
    }
}

// The initializers the thread was in, down to 'outer', left by a panic that
// was caught: their globals are not made, and may be tried again.
static void globals_unmake(GlobalMaking *outer) {
    while (globals_making != outer) {
        GlobalMaking *making = globals_making;
        globals_making = making->outer;
        global_settle(making->token, 0);
    }
}

// The deinits of the globals set up on first use that hold what is
// released, in the order they were set up: run as the program ends, the
// last first, before the leak check counts what is left (objects.c).
static SpinLock global_deinits_lock;
static void (**global_deinits)(void);
static int64_t global_deinit_count, global_deinit_room;

// The plugin whose globals this thread is ending, as it is unloaded, and
// nobody else's; 0 for the program, as it ends, which ends all there are.
static _Thread_local int64_t image_ending;
static int64_t plugin_holding(const void *address); // objects.c

static bool is_ending(void (*deinit)(void)) {
    return image_ending == 0 || plugin_holding((const void *)(uintptr_t)deinit) == image_ending;
}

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

// Those of globals that may run a deinit of the program's as they go, each
// with what keeps the global instead. A global's deinit takes its token back,
// so one read after it went is made anew, and given here again: it goes too,
// but only as many again as there were, as making one anew may be what its
// deinit does. One given once they are done stays, immortal.
typedef struct GlobalEnd {
    void (*deinit)(void);
    void (*keep)(void);
} GlobalEnd;

static GlobalEnd *global_ends;
static int64_t global_end_count, global_end_room;
static bool global_ends_done;

void sable_global_used_at_exit(void (*deinit)(void), void (*keep)(void)) {
    spin_lock(&global_deinits_lock);
    if (global_ends_done) {
        spin_unlock(&global_deinits_lock);
        keep();
        return;
    }

    if (global_end_count == global_end_room) {
        int64_t room = global_end_room == 0 ? 16 : global_end_room * 2;
        GlobalEnd *grown = realloc(global_ends, (size_t)room * sizeof *grown);
        if (grown == NULL) {
            spin_unlock(&global_deinits_lock);
            sable_trap("out of memory");
        }

        global_ends = grown;
        global_end_room = room;
    }

    global_ends[global_end_count++] = (GlobalEnd){ deinit, keep };
    spin_unlock(&global_deinits_lock);
}

// The last of those that end now, taken out; false where there is none.
static bool global_end_taken(GlobalEnd *end) {
    for (int64_t i = global_end_count - 1; i >= 0; i--) {
        if (is_ending(global_ends[i].deinit)) {
            *end = global_ends[i];
            global_end_count--;
            memmove(&global_ends[i], &global_ends[i + 1], (size_t)(global_end_count - i) * sizeof *global_ends);
            return true;
        }
    }

    return false;
}

// Called by the '$globals.deinit' of the program, or of a plugin as it is
// unloaded, between its own globals that no deinit reads and those that one
// may (SilGenGlobalEnds.sb), or else as it ends.
void sable_globals_end_used(void) {
    spin_lock(&global_deinits_lock);
    int64_t left = global_end_count * 2;
    GlobalEnd end;
    while (!global_ends_done && global_end_taken(&end)) {
        spin_unlock(&global_deinits_lock);
        (left-- > 0 ? end.deinit : end.keep)();
        spin_lock(&global_deinits_lock);
    }

    global_ends_done = global_ends_done || image_ending == 0;
    spin_unlock(&global_deinits_lock);
}

// The last of the other deinits that run now, taken out; null for none.
static void (*global_deinit_taken(void))(void) {
    void (*deinit)(void) = NULL;
    spin_lock(&global_deinits_lock);
    for (int64_t i = global_deinit_count - 1; i >= 0 && deinit == NULL; i--) {
        if (is_ending(global_deinits[i])) {
            deinit = global_deinits[i];
            global_deinit_count--;
            memmove(&global_deinits[i], &global_deinits[i + 1], (size_t)(global_deinit_count - i) * sizeof *global_deinits);
        }
    }

    spin_unlock(&global_deinits_lock);
    return deinit;
}

static void run_global_deinits(void) {
    sable_globals_end_used();
    for (void (*deinit)(void) = global_deinit_taken(); deinit != NULL; deinit = global_deinit_taken()) {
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
