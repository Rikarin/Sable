// The Sable runtime: locks — the system's mutex and condition variable, as
// handles, for Sable.Concurrency's Mutex, Condition, Semaphore, Barrier and
// CountdownLatch and the collections built on them; and RwLock's lock. Part
// of sable_runtime.c, which includes every part in order (see there).
//
// A thread that waits on one blocks: it is the system's, not a task's
// suspension, as .NET's Monitor and Rust's Mutex block. A task that must not
// hold a worker while it waits uses an actor (AsyncMutex, AsyncSemaphore).

// Each lock on cache lines of its own: locks made one after another (a
// sharded collection's) would otherwise share a line, and threads taking
// different locks would still pass it between their cores. Before the mutex,
// on the same line, is room for what it guards, the maker's to use
// (Runtime.lockRoom): whoever takes the lock has that line already.
//
// The memory is a small block, which is aligned so (SLAB_LINES): malloc would
// take twice a lock's size to align it.
enum { LOCK_ALIGNMENT = 128, LOCK_ROOM = 24 };
_Static_assert(SLAB_LINES % LOCK_ALIGNMENT == 0, "a small block of a lock's size is aligned as a lock is");

static inline int64_t lock_size(size_t size) {
    return ((int64_t)size + LOCK_ALIGNMENT - 1) / LOCK_ALIGNMENT * LOCK_ALIGNMENT;
}

static void *lock_memory(size_t size) {
    int64_t whole = lock_size(size);
    unsigned class = small_class(whole);
    if (class == 0 || small_sizes[class] % LOCK_ALIGNMENT != 0) {
        return sable_raw_alloc(whole, LOCK_ALIGNMENT);
    }

    if (__builtin_expect(sable_counting, 0)) {
        count_native(small_sizes[class]);
    }

    return small_alloc(current_thread(), class);
}

static void lock_memory_free(void *memory, size_t size) {
    unsigned class = small_class(lock_size(size));
    if (class == 0 || small_sizes[class] % LOCK_ALIGNMENT != 0) {
        sable_raw_free(memory);
    } else {
        small_release(current_thread(), memory, class);
    }
}

// A timed acquire (sable_lock_acquire_within): glibc's mutex waits until a
// time of the monotonic clock itself (pthread_mutex_clocklock). Elsewhere —
// macOS has no timed lock, Windows' slim lock none, musl and Bionic count
// on the wall clock — a thread that waits with a deadline waits on a
// condition beside the mutex, made by the first that does, and tries the
// mutex each time it wakes; a release that finds such a thread there wakes
// it. A release it does not hear of (inside a condition's wait, or one that
// raced its arrival) it finds within a slice of its wait, two milliseconds
// at most: it sleeps, it does not spin. (-DLOCK_TIMED_NATIVE=0 builds the
// second on Linux too, to test there what macOS and Windows run; so does
// ThreadSanitizer, which does not see a mutex taken by clocklock.)
#if defined(__has_feature)
#if __has_feature(thread_sanitizer) && !defined(LOCK_TIMED_NATIVE)
#define LOCK_TIMED_NATIVE 0
#endif
#endif
#ifdef LOCK_TIMED_NATIVE
#elif defined(__GLIBC__) && (__GLIBC__ > 2 || (__GLIBC__ == 2 && __GLIBC_MINOR__ >= 30))
#define LOCK_TIMED_NATIVE 1
#else
#define LOCK_TIMED_NATIVE 0
#endif

typedef struct TimedWaiters {
    int32_t count; // those waiting, changed under 'lock', read without it
    PlatformMutex lock;
    PlatformCondition freed;
} TimedWaiters;

// Where a lock keeps its TimedWaiters: the pointer after the mutex, in the
// lock's own memory, NULL until a timed acquire makes them. A mutex that is
// part of a structure (RwLock's 'exclusive') has the pointer after it there.
#define TIMED_OFFSET ((sizeof(PlatformMutex) + sizeof(void *) - 1) / sizeof(void *) * sizeof(void *))

static inline TimedWaiters **timed_slot(void *mutex) {
    return (TimedWaiters **)((char *)mutex + TIMED_OFFSET);
}

#define LOCK_BYTES (LOCK_ROOM + TIMED_OFFSET + sizeof(TimedWaiters *))

void *sable_lock_new(void) {
    char *room = lock_memory(LOCK_BYTES);
    mutex_init((PlatformMutex *)(room + LOCK_ROOM));
    *timed_slot(room + LOCK_ROOM) = NULL;
    return room + LOCK_ROOM;
}

static void timed_waiters_free(TimedWaiters *waiters) {
    mutex_destroy(&waiters->lock);
    condition_destroy(&waiters->freed);
    free(waiters);
}

static void timed_free(void *mutex) {
    TimedWaiters *waiters = *timed_slot(mutex);
    if (waiters != NULL) {
        timed_waiters_free(waiters);
    }
}

void sable_lock_free(void *mutex) {
    timed_free(mutex);
    mutex_destroy(mutex);
    lock_memory_free((char *)mutex - LOCK_ROOM, LOCK_BYTES);
}

// The mutex let go: a thread waiting for it with a deadline is woken. A lock
// no timed acquire has met pays a load from its own cache line.
static inline void lock_wake_timed(void *mutex) {
#if LOCK_TIMED_NATIVE
    (void)mutex;
#else
    TimedWaiters *waiters = __atomic_load_n(timed_slot(mutex), __ATOMIC_ACQUIRE);
    if (__builtin_expect(waiters != NULL, 0)) {
        __atomic_thread_fence(__ATOMIC_SEQ_CST);
        if (__atomic_load_n(&waiters->count, __ATOMIC_RELAXED) != 0) {
            mutex_lock(&waiters->lock);
            condition_broadcast(&waiters->freed);
            mutex_unlock(&waiters->lock);
        }
    }
#endif
}

// A lock held by another thread is usually let go within a few hundred
// nanoseconds — a collection's shard, a queue's end — so a thread tries
// again a few times before it asks the system to put it to sleep, which
// costs the sleeper and the thread that wakes it each a call into the kernel.
//
// The pause between is short on ARM ('yield'): a thread that waits out the
// holder awake there only passes the lock to and fro, where asleep it leaves
// the holder to take it again and again. On x86, where a sleep and its wake
// cost more, the pause is twice as long each time instead, up to some
// microseconds: long enough for the holder to take the lock many times over
// with no one else at its cache line. With an eighth of that, eight threads
// at one lock took half as much of the processor's time again (#871). From
// LOCK_YIELDS_FROM pauses on, the thread lets any other run between two: with
// more threads than cores that may be the holder (#931). And the lock is
// looked at before it is tried (mutex_looks_free), as a try that fails takes
// the line from the holder too.
//
// Measured on Intel's and AMD's processors, a desktop's among them, and on
// ARM (#1023; the table is benchmarks/README.md's, 'Locks'): the longest
// pause costs two threads that only hand over to each other up to a tenth on
// some of AMD's, and halves what eight at one lock take.
#if defined(__aarch64__)
enum { LOCK_SPINS = 40, LOCK_FIRST_PAUSES = 8, LOCK_MOST_PAUSES = 8, LOCK_YIELDS_FROM = 9 };
#else
enum { LOCK_SPINS = 14, LOCK_FIRST_PAUSES = 1, LOCK_MOST_PAUSES = 256, LOCK_YIELDS_FROM = 16 };
#endif

static inline void lock_pause(void) {
#if defined(__aarch64__)
    __asm__ __volatile__("yield");
#else
    spin_pause();
#endif
}

static __attribute__((noinline)) void lock_acquire_held(void *mutex) {
    count_executor(&locks_contended);
    int pauses = LOCK_FIRST_PAUSES;
    for (int spin = 0; spin < LOCK_SPINS; spin++) {
        for (int pause = 0; pause < pauses; pause++) {
            lock_pause();
        }

        if (pauses >= LOCK_YIELDS_FROM) {
            thread_yield();
        }

        if (pauses < LOCK_MOST_PAUSES) {
            pauses *= 2;
        }

        if (mutex_looks_free(mutex) && mutex_try_lock(mutex)) {
            return;
        }
    }

    count_executor(&locks_slept);
    mutex_lock(mutex);
}

void sable_lock_acquire(void *mutex) {
    if (!mutex_try_lock(mutex)) {
        lock_acquire_held(mutex);
    }
}

// For a thread that takes the lock to have many things at once of those the
// threads it meets there add one at a time: if it is held, one of them is at
// it now, and a wait of a microsecond or two, away from its cache line, finds
// many more. Back at once, the thread would find a few and soon be back
// again, and each of the two would wait for the line at each. Four turns is
// the steadiest measured: with two, Intel's threads still meet that way.
enum { LATER_TURNS = 4 };

void sable_lock_acquire_later(void *mutex) {
    if (mutex_try_lock(mutex)) {
        return;
    }

    for (int turn = 0; turn < LATER_TURNS; turn++) {
        spin_turn();
    }

    sable_lock_acquire(mutex);
}

bool sable_lock_try_acquire(void *mutex) {
    return mutex_try_lock(mutex);
}

void sable_lock_release(void *mutex) {
    mutex_unlock(mutex);
    lock_wake_timed(mutex);
}

void *sable_condition_new(void) {
    PlatformCondition *condition = malloc(sizeof *condition);
    if (condition == NULL) {
        sable_trap("out of memory");
    }
    condition_init(condition);
    return condition;
}

void sable_condition_free(void *condition) {
    condition_destroy(condition);
    free(condition);
}

// Waits, the mutex held, until signaled — or, 'until' not negative, until
// that time of the monotonic clock at the latest. May wake for no reason:
// the caller looks again at what it waits for.
void sable_condition_wait(void *condition, void *mutex, int64_t until) {
    condition_wait(condition, mutex, until);
}

void sable_condition_signal(void *condition) {
    condition_signal(condition);
}

void sable_condition_broadcast(void *condition) {
    condition_broadcast(condition);
}

// ---- Reader/writer locks ---------------------------------------------------------

// Readers count themselves in and out, and then look whether a writer is
// there; a writer says it is there, and then waits for the readers to be
// gone. Each does its first before its second in the one order of the
// sequentially consistent operations, so of a reader and a writer that come
// at once, at least one sees the other: the reader then takes itself out
// again and waits for the writers to be gone. So a writer waiting goes
// before readers that come after it.
//
// Nor do writers that follow one another keep the readers out (#1849): one
// that is done, alone still, lets in the readers that sleep by then. It
// counts them in 'readers' itself, before the next writer can look, which so
// waits for them, and says so by a new 'turn'. Those that come after that
// wait for the next writer, or the one after it: a reader waits for the
// writes that begin before it sleeps, and one more, however many there are,
// and a writer for the readers of one turn.
//
// 'writers' counts those waiting and the one writing; 'exclusive', a lock,
// lets one in at a time. Readers count themselves in 'readers' until
// several are found there at once often: then in 'slots', one for each core
// on cache lines of its own, a thread always in the same — else every
// reader on every core would pass one line around, at a hundred times the
// cost of counting. The slots stay for as long as the lock does; a reader
// counts itself out where it counted itself in, which 'sable_rwlock_read'
// returns. A reader that came by a slot before a writer said it was there
// is seen by it: the writer reads 'slots' after, in that one order.
//
// Whoever finds it must wait looks again a few times, then sleeps: the
// readers until no writer is left or they are let in, the writer until no
// reader is. Each says
// it sleeps ('readers_asleep', 'writer_asleep') and then looks once more,
// under 'inner'; whoever changes what is waited for does so and then looks
// who sleeps: again one sees the other.
//
// tools/bench/rw-lock-model.py goes through every order of these steps, for a
// few threads: it is changed with them.
enum { RW_CROWDED = 64, RW_MOST_SLOTS = 64 };

typedef struct RwSlot {
    int64_t readers;
    char padding[LOCK_ALIGNMENT - sizeof(int64_t)];
} RwSlot;

typedef struct SableRwLock {
    int64_t readers;
    RwSlot *slots;
    int32_t writers;
    int32_t crowded;        // how often a reader found another
    int32_t writer_asleep;  // these three under 'inner', and but for 'turn' read without it
    int32_t readers_asleep;
    uint32_t turn;          // how often a writer has let in the readers asleep
    PlatformMutex inner;
    PlatformCondition readers_go, writer_goes;
    _Alignas(void *) PlatformMutex exclusive; // Android's is aligned to 4 bytes alone
    TimedWaiters *exclusive_waiters;          // its timed_slot
} SableRwLock;

_Static_assert(offsetof(SableRwLock, exclusive_waiters) - offsetof(SableRwLock, exclusive) == TIMED_OFFSET, "a timed acquire finds 'exclusive_waiters' after 'exclusive'");

// How many slots: one a core, and a power of two.
static int rw_slot_count(void) {
    static int count;
    int known = __atomic_load_n(&count, __ATOMIC_RELAXED);
    if (known == 0) {
        int cores = processor_count();
        for (known = 1; known < cores && known < RW_MOST_SLOTS; known *= 2) {
        }

        __atomic_store_n(&count, known, __ATOMIC_RELAXED);
    }

    return known;
}

void *sable_rwlock_new(void) {
    SableRwLock *lock = lock_memory(sizeof(SableRwLock));
    memset(lock, 0, sizeof *lock);
    mutex_init(&lock->inner);
    condition_init(&lock->readers_go);
    condition_init(&lock->writer_goes);
    mutex_init(&lock->exclusive);
    return lock;
}

void sable_rwlock_free(void *pointer) {
    SableRwLock *lock = pointer;
    if (lock->slots != NULL) {
        sable_raw_free(lock->slots);
    }

    timed_free(&lock->exclusive);
    mutex_destroy(&lock->inner);
    condition_destroy(&lock->readers_go);
    condition_destroy(&lock->writer_goes);
    mutex_destroy(&lock->exclusive);
    lock_memory_free(lock, sizeof(SableRwLock));
}

// The wait before a thread looks again at what it waits for: twice as long
// each time, up to a point, so that threads that wait leave the one that
// does not, and the cache line it works on, alone. Whether to look again:
// a wait longer than a few microseconds is the system's.
enum { SPIN_ROUNDS = 8, SPIN_LONGEST = 4 };

static inline bool spin_backoff(int *round) {
    if (*round == SPIN_ROUNDS) {
        return false;
    }

    int pauses = 1 << (*round < SPIN_LONGEST ? *round : SPIN_LONGEST);
    (*round)++;
    for (int i = 0; i < pauses; i++) {
        spin_pause();
    }

    return true;
}

static bool rw_has_readers(SableRwLock *lock) {
    if (__atomic_load_n(&lock->readers, __ATOMIC_SEQ_CST) != 0) {
        return true;
    }

    RwSlot *slots = __atomic_load_n(&lock->slots, __ATOMIC_SEQ_CST);
    for (int i = slots != NULL ? rw_slot_count() : 0; --i >= 0;) {
        if (__atomic_load_n(&slots[i].readers, __ATOMIC_SEQ_CST) != 0) {
            return true;
        }
    }

    return false;
}

// A reader counted out: a writer may be waiting for it.
static inline void rw_reader_gone(SableRwLock *lock, int64_t *counted) {
    __atomic_fetch_sub(counted, 1, __ATOMIC_SEQ_CST);
    if (__builtin_expect(__atomic_load_n(&lock->writer_asleep, __ATOMIC_SEQ_CST), 0)) {
        mutex_lock(&lock->inner);
        condition_signal(&lock->writer_goes);
        mutex_unlock(&lock->inner);
    }
}

// Slots for a lock whose readers meet.
static __attribute__((noinline)) void rw_make_slots(SableRwLock *lock) {
    size_t size = (size_t)rw_slot_count() * sizeof(RwSlot);
    RwSlot *slots = lock_memory(size);
    memset(slots, 0, size);
    __atomic_store_n(&lock->slots, slots, __ATOMIC_SEQ_CST);
}

// How a reader's wait for the writers ended.
typedef enum { RW_GONE, RW_LET_IN, RW_LATE } RwWait;

// Waits until no writer is there, or one has let this reader in: counted in
// 'readers', it reads. Or, 'until' not negative, until that time of the
// monotonic clock at the latest.
static __attribute__((noinline)) RwWait rw_await_writers(SableRwLock *lock, int64_t until) {
    for (int round = 0; spin_backoff(&round);) {
        if (__atomic_load_n(&lock->writers, __ATOMIC_RELAXED) == 0) {
            return RW_GONE;
        }
    }

    RwWait ended = RW_GONE;
    mutex_lock(&lock->inner);
    uint32_t turn = lock->turn;
    __atomic_fetch_add(&lock->readers_asleep, 1, __ATOMIC_SEQ_CST);
    while (__atomic_load_n(&lock->writers, __ATOMIC_SEQ_CST) != 0) {
        if (until >= 0 && sable_time_monotonic() >= until) {
            ended = RW_LATE;
            break;
        }

        condition_wait(&lock->readers_go, &lock->inner, until);
        if (lock->turn != turn) {
            // Counted no longer among those asleep, whatever else is so.
            mutex_unlock(&lock->inner);
            return RW_LET_IN;
        }
    }

    __atomic_fetch_sub(&lock->readers_asleep, 1, __ATOMIC_RELAXED);
    mutex_unlock(&lock->inner);
    return ended;
}

// The readers asleep, let in by the writer that is done, while 'exclusive'
// is its own still.
static SABLE_SLOW void rw_let_readers_in(SableRwLock *lock) {
    mutex_lock(&lock->inner);
    int32_t asleep = __atomic_load_n(&lock->readers_asleep, __ATOMIC_RELAXED);
    if (asleep > 0) {
        __atomic_fetch_add(&lock->readers, asleep, __ATOMIC_SEQ_CST);
        __atomic_store_n(&lock->readers_asleep, 0, __ATOMIC_RELAXED);
        lock->turn++;
        condition_broadcast(&lock->readers_go);
    }

    mutex_unlock(&lock->inner);
}

// Counted in to read, if no writer is there: where, for
// 'sable_rwlock_read_done'; NULL, counted out again, if one is.
static inline int64_t *rw_try_read(SableRwLock *lock) {
    RwSlot *slots = __atomic_load_n(&lock->slots, __ATOMIC_SEQ_CST);
    int64_t *counted = slots != NULL ? &slots[current_thread()->index & (rw_slot_count() - 1)].readers : &lock->readers;
    int64_t others = __atomic_fetch_add(counted, 1, __ATOMIC_SEQ_CST);
    if (__builtin_expect(__atomic_load_n(&lock->writers, __ATOMIC_SEQ_CST) == 0, 1)) {
        // One reader alone counts to RW_CROWDED: it makes the slots.
        if (slots == NULL && others != 0 && PLATFORM_THREADS && __atomic_add_fetch(&lock->crowded, 1, __ATOMIC_RELAXED) == RW_CROWDED) {
            rw_make_slots(lock);
        }

        return counted;
    }

    rw_reader_gone(lock, counted);
    return NULL;
}

// In to read: where it counted itself, for 'sable_rwlock_read_done'.
void *sable_rwlock_read(void *pointer) {
    SableRwLock *lock = pointer;
    for (;;) {
        int64_t *counted = rw_try_read(lock);
        if (__builtin_expect(counted != NULL, 1)) {
            return counted;
        }

        if (rw_await_writers(lock, -1) == RW_LET_IN) {
            return &lock->readers;
        }
    }
}

void sable_rwlock_read_done(void *lock, void *counted) {
    rw_reader_gone(lock, counted);
}

// In to write, alone.
void sable_rwlock_write(void *pointer) {
    SableRwLock *lock = pointer;
    __atomic_fetch_add(&lock->writers, 1, __ATOMIC_SEQ_CST);
    sable_lock_acquire(&lock->exclusive);
    for (int round = 0; rw_has_readers(lock);) {
        if (spin_backoff(&round)) {
            continue;
        }

        mutex_lock(&lock->inner);
        __atomic_store_n(&lock->writer_asleep, 1, __ATOMIC_SEQ_CST);
        while (rw_has_readers(lock)) {
            condition_wait(&lock->writer_goes, &lock->inner, -1);
        }

        __atomic_store_n(&lock->writer_asleep, 0, __ATOMIC_RELAXED);
        mutex_unlock(&lock->inner);
        break;
    }
}

// A writer counted out, writing or not: the readers it held back go.
static void rw_writer_gone(SableRwLock *lock) {
    if (__atomic_sub_fetch(&lock->writers, 1, __ATOMIC_SEQ_CST) == 0 && __atomic_load_n(&lock->readers_asleep, __ATOMIC_SEQ_CST) > 0) {
        mutex_lock(&lock->inner);
        condition_broadcast(&lock->readers_go);
        mutex_unlock(&lock->inner);
    }
}

void sable_rwlock_write_done(void *pointer) {
    SableRwLock *lock = pointer;
    if (__builtin_expect(__atomic_load_n(&lock->readers_asleep, __ATOMIC_SEQ_CST) > 0, 0)) {
        rw_let_readers_in(lock);
    }

    mutex_unlock(&lock->exclusive);
    lock_wake_timed(&lock->exclusive);
    rw_writer_gone(lock);
}

// ---- Tried and timed acquires ------------------------------------------------------

#if !LOCK_TIMED_NATIVE
// The mutex's TimedWaiters, made by the first that needs them.
static TimedWaiters *timed_waiters(void *mutex) {
    TimedWaiters *waiters = __atomic_load_n(timed_slot(mutex), __ATOMIC_ACQUIRE);
    if (waiters != NULL) {
        return waiters;
    }

    TimedWaiters *made = malloc(sizeof *made);
    if (made == NULL) {
        sable_trap("out of memory");
    }

    made->count = 0;
    mutex_init(&made->lock);
    condition_init(&made->freed);
    if (__atomic_compare_exchange_n(timed_slot(mutex), &waiters, made, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        return made;
    }

    timed_waiters_free(made);
    return waiters;
}
#endif

// The longest a thread waiting with a deadline sleeps before it tries the
// mutex again, unwoken; the first sleep is shorter, each twice the last.
enum { TIMED_FIRST_SLICE = 100000, TIMED_LONGEST_SLICE = 2000000 };

// Takes the mutex by 'until', a time of the monotonic clock: whether it did.
static bool lock_acquire_until(PlatformMutex *mutex, int64_t until) {
    if (mutex_try_lock(mutex)) {
        return true;
    }

    for (int round = 0; spin_backoff(&round);) {
        if (mutex_looks_free(mutex) && mutex_try_lock(mutex)) {
            return true;
        }
    }

#if LOCK_TIMED_NATIVE
    struct timespec deadline = { (time_t)(until / 1000000000), (long)(until % 1000000000) };
    int result;
    do {
        result = pthread_mutex_clocklock(mutex, CLOCK_MONOTONIC, &deadline);
    } while (result == EINTR);
    return result == 0;
#else
    TimedWaiters *waiters = timed_waiters(mutex);
    bool taken = false;
    int64_t slice = TIMED_FIRST_SLICE;
    mutex_lock(&waiters->lock);
    __atomic_fetch_add(&waiters->count, 1, __ATOMIC_SEQ_CST);
    for (;;) {
        if (mutex_try_lock(mutex)) {
            taken = true;
            break;
        }

        int64_t now = sable_time_monotonic();
        if (now >= until) {
            break;
        }

        condition_wait(&waiters->freed, &waiters->lock, until - now > slice ? now + slice : until);
        slice = slice * 2 < TIMED_LONGEST_SLICE ? slice * 2 : TIMED_LONGEST_SLICE;
    }

    __atomic_fetch_sub(&waiters->count, 1, __ATOMIC_RELAXED);
    mutex_unlock(&waiters->lock);
    return taken;
#endif
}

// The rest are called by '@builtin' declarations of Runtime (Sable.Core),
// which give a lock as the Int it is held in.

// Takes the lock, waiting no longer than so many nanoseconds (none: it only
// tries): whether it did.
bool sable_lock_acquire_within(int64_t lock, int64_t nanoseconds) {
    PlatformMutex *mutex = (PlatformMutex *)(intptr_t)lock;
    return nanoseconds <= 0 ? mutex_try_lock(mutex) : lock_acquire_until(mutex, time_after(nanoseconds));
}

// In to read if no writer is there or waits: where it counted itself, for
// 'sable_rwlock_read_done'; 0 if one is.
int64_t sable_rwlock_try_read(int64_t pointer) {
    SableRwLock *lock = (SableRwLock *)(intptr_t)pointer;
    if (__atomic_load_n(&lock->writers, __ATOMIC_RELAXED) != 0) {
        return 0;
    }

    return (int64_t)(intptr_t)rw_try_read(lock);
}

// In to read, waiting for the writers no longer than so many nanoseconds:
// as sable_rwlock_try_read.
int64_t sable_rwlock_read_within(int64_t pointer, int64_t nanoseconds) {
    SableRwLock *lock = (SableRwLock *)(intptr_t)pointer;
    int64_t until = time_after(nanoseconds > 0 ? nanoseconds : 0);
    for (;;) {
        int64_t *counted = rw_try_read(lock);
        if (counted != NULL) {
            return (int64_t)(intptr_t)counted;
        }

        if (nanoseconds <= 0 || sable_time_monotonic() >= until) {
            return 0;
        }

        RwWait ended = rw_await_writers(lock, until);
        if (ended != RW_GONE) {
            return ended == RW_LET_IN ? (int64_t)(intptr_t)&lock->readers : 0;
        }
    }
}

// In to write if no one reads or writes: whether it is.
bool sable_rwlock_try_write(int64_t pointer) {
    SableRwLock *lock = (SableRwLock *)(intptr_t)pointer;
    if (__atomic_load_n(&lock->writers, __ATOMIC_RELAXED) != 0) {
        return false;
    }

    __atomic_fetch_add(&lock->writers, 1, __ATOMIC_SEQ_CST);
    if (!mutex_try_lock(&lock->exclusive)) {
        rw_writer_gone(lock);
        return false;
    }

    if (rw_has_readers(lock)) {
        sable_rwlock_write_done(lock);
        return false;
    }

    return true;
}

// In to write, waiting for the others no longer than so many nanoseconds:
// whether it is. While it waits, readers that come wait too, as for
// sable_rwlock_write; once it gives up they go on.
bool sable_rwlock_write_within(int64_t pointer, int64_t nanoseconds) {
    if (nanoseconds <= 0) {
        return sable_rwlock_try_write(pointer);
    }

    SableRwLock *lock = (SableRwLock *)(intptr_t)pointer;
    int64_t until = time_after(nanoseconds);
    __atomic_fetch_add(&lock->writers, 1, __ATOMIC_SEQ_CST);
    if (!lock_acquire_until(&lock->exclusive, until)) {
        rw_writer_gone(lock);
        return false;
    }

    for (int round = 0; rw_has_readers(lock);) {
        if (spin_backoff(&round)) {
            continue;
        }

        bool gone = true;
        mutex_lock(&lock->inner);
        __atomic_store_n(&lock->writer_asleep, 1, __ATOMIC_SEQ_CST);
        while (rw_has_readers(lock)) {
            if (sable_time_monotonic() >= until) {
                gone = false;
                break;
            }

            condition_wait(&lock->writer_goes, &lock->inner, until);
        }

        __atomic_store_n(&lock->writer_asleep, 0, __ATOMIC_RELAXED);
        mutex_unlock(&lock->inner);
        if (!gone) {
            sable_rwlock_write_done(lock);
            return false;
        }

        break;
    }

    return true;
}
