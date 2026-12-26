// The Sable runtime: epochs — freeing raw memory that another thread may be
// reading yet, for the lock-free collections (Sable.Concurrency's
// ConcurrentQueue). Part of sable_runtime.c, which includes every part in
// order (see there).
//
// A lock-free collection unlinks a block (a queue's segment) that another
// thread may have loaded a moment before and still be reading. Reference
// counting cannot tell: the thread that loaded the pointer and the one that
// drops the last reference race. So, as Rust's crossbeam-epoch does:
//
// - A thread pins itself for one operation (sable_epoch_pin), and only then
//   reads the collection's shared pointers; it unpins as the operation ends,
//   with no suspension between, so a task moving between threads is no
//   matter.
// - A block unlinked is retired (sable_epoch_retire) rather than freed: it
//   is kept with the global epoch it was retired in.
// - The global epoch moves on only when every pinned thread has pinned in
//   it. A block retired in epoch e is freed once the global epoch is e + 2:
//   a thread that could have loaded it pinned in e or before, and the epoch
//   could not have reached e + 2 while that thread stayed pinned.
//
// The threads are the runtime's own (threads.c's SableThread, all_threads),
// which last as long as the program. Retiring is rare (a segment of many
// values at a time), so the retired blocks are one list behind a spin lock;
// pinning is common, so it is a store and a fence on the thread's own line,
// and every so many pins a thread tries to free what has waited long enough.

typedef struct RetiredBlock {
    void *block;
    int64_t epoch;
    struct RetiredBlock *next;
} RetiredBlock;

static int64_t global_epoch;
static SpinLock retired_lock;
static RetiredBlock *retired_blocks;
// How many are waiting, read without the lock; and, for SABLE_STATS and
// Runtime.memoryStatistic, how many were retired and freed, and how many
// times the epoch moved on.
static int64_t retired_waiting, blocks_retired, blocks_reclaimed, epochs_advanced;

// How many pins between a thread's tries at freeing what is waiting.
enum { EPOCH_COLLECT_EVERY = 64 };

// The global epoch moved on, if every pinned thread has pinned in it: what
// it is now.
//
// Its loads acquire rather than lean on a fence after them: each pinned
// thread's pin or unpin it reads then happens before what the epoch's
// moving on lets be freed, as ThreadSanitizer, which does not model a lone
// fence, can see (tools/tsan/queue.sb). Moving on is rare; the cost is none.
static int64_t epoch_try_advance(void) {
    int64_t epoch = __atomic_load_n(&global_epoch, __ATOMIC_ACQUIRE);
    // Ordered with each pinning thread's own fence: either this sees its pin,
    // or it sees every block unlinked before this.
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    spin_lock(&threads_lock);
    SableThread *thread = all_threads;
    spin_unlock(&threads_lock);
    for (; thread != NULL; thread = thread->next) {
        int64_t local = __atomic_load_n(&thread->epoch_local, __ATOMIC_ACQUIRE);
        if ((local & 1) != 0 && (local >> 1) != epoch) {
            return epoch;
        }
    }

    if (__atomic_compare_exchange_n(&global_epoch, &epoch, epoch + 1, false, __ATOMIC_ACQ_REL, __ATOMIC_ACQUIRE)) {
        __atomic_fetch_add(&epochs_advanced, 1, __ATOMIC_RELAXED);
        return epoch + 1;
    }

    return epoch; // another thread moved it on, to what it holds now
}

// Frees the retired blocks no pinned thread can reach, moving the epoch on
// first if it can; nothing if another thread is at it already.
static void epoch_collect(void) {
    if (!spin_try_lock(&retired_lock)) {
        return;
    }

    int64_t epoch = epoch_try_advance();
    RetiredBlock *free_these = NULL;
    RetiredBlock **link = &retired_blocks;
    while (*link != NULL) {
        RetiredBlock *retired = *link;
        if (epoch - retired->epoch >= 2) {
            *link = retired->next;
            retired->next = free_these;
            free_these = retired;
        } else {
            link = &retired->next;
        }
    }

    spin_unlock(&retired_lock);
    int64_t freed = 0;
    while (free_these != NULL) {
        RetiredBlock *next = free_these->next;
        sable_raw_free(free_these->block);
        free(free_these);
        free_these = next;
        freed++;
    }

    if (freed != 0) {
        __atomic_fetch_sub(&retired_waiting, freed, __ATOMIC_RELAXED);
        __atomic_fetch_add(&blocks_reclaimed, freed, __ATOMIC_RELAXED);
    }
}

void sable_epoch_pin(void) {
    SableThread *thread = current_thread();
    if (thread->epoch_depth++ != 0) {
        return;
    }

    int64_t local = __atomic_load_n(&global_epoch, __ATOMIC_RELAXED) * 2 + 1;
#if defined(__x86_64__) || defined(__i386__)
    // A locked exchange is a full fence on x86, and cheaper than mfence.
    (void)__atomic_exchange_n(&thread->epoch_local, local, __ATOMIC_SEQ_CST);
#else
    __atomic_store_n(&thread->epoch_local, local, __ATOMIC_RELEASE);
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
#endif
    if (++thread->epoch_pins % EPOCH_COLLECT_EVERY == 0 && __atomic_load_n(&retired_waiting, __ATOMIC_RELAXED) != 0) {
        epoch_collect();
    }
}

void sable_epoch_unpin(void) {
    SableThread *thread = this_thread_get();
    if (thread == NULL || thread->epoch_depth == 0) {
        sable_trap("unpinning a thread that is not pinned");
    }

    if (--thread->epoch_depth == 0) {
        __atomic_store_n(&thread->epoch_local, 0, __ATOMIC_RELEASE);
    }
}

// A block of raw memory (sable_raw_alloc's) that no thread will load again,
// freed once none that loaded it before can still be reading it. The calling
// thread is pinned.
void sable_epoch_retire(void *block) {
    RetiredBlock *retired = malloc(sizeof(RetiredBlock));
    if (retired == NULL) {
        sable_trap("out of memory");
    }

    // After the block was unlinked: a thread that pins later cannot load it.
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    retired->block = block;
    retired->epoch = __atomic_load_n(&global_epoch, __ATOMIC_RELAXED);
    spin_lock(&retired_lock);
    retired->next = retired_blocks;
    retired_blocks = retired;
    spin_unlock(&retired_lock);
    __atomic_fetch_add(&retired_waiting, 1, __ATOMIC_RELAXED);
    __atomic_fetch_add(&blocks_retired, 1, __ATOMIC_RELAXED);
    epoch_collect();
}

// The global epoch, moved on first if every pinned thread has pinned in it:
// for a collection that keeps what it unlinked itself, because what is in
// it must be destroyed too. What it unlinked before this, tagged with what
// this returns, no pinned thread can reach once the epoch is two more.
int64_t sable_epoch_advance(void) {
    // After what was unlinked, as for a block retired.
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    return epoch_try_advance();
}

// How many pauses epoch_quiet waits, for all the threads together, for those
// pinned to unpin: a pin lasts for one operation, so for most this is long
// enough, and one that was put to sleep while pinned is not waited out.
enum { QUIET_PAUSES = 64 };

// Whether no thread can still be reading what was unlinked before this: each
// was seen unpinned, or pinned anew, since. For a collection that is to
// destroy what it unlinked at once, where sable_epoch_advance's is destroyed
// two epochs later. It writes nothing that other threads read, so that the
// ones that pin go on undisturbed. False too where the calling thread itself
// is pinned.
bool sable_epoch_quiet(void) {
    SableThread *self = this_thread_get();
    if (self != NULL && self->epoch_depth != 0) {
        return false;
    }

    // Ordered with each pinning thread's own fence: either this sees its pin,
    // or it sees what was unlinked.
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    spin_lock(&threads_lock);
    SableThread *thread = all_threads;
    spin_unlock(&threads_lock);
    int pauses = QUIET_PAUSES;
    for (; thread != NULL; thread = thread->next) {
        int64_t first = __atomic_load_n(&thread->epoch_local, __ATOMIC_ACQUIRE);
        int64_t local = first;
        while ((local & 1) != 0 && local == first) {
            if (pauses-- == 0) {
                return false;
            }

            spin_pause();
            local = __atomic_load_n(&thread->epoch_local, __ATOMIC_ACQUIRE);
        }
    }

    return true;
}

static void report_epochs(void) {
    int64_t retired = __atomic_load_n(&blocks_retired, __ATOMIC_RELAXED);
    if (retired != 0) {
        fprintf(stderr, "sable: epochs %lld, blocks retired %lld, freed %lld\n", (long long)__atomic_load_n(&epochs_advanced, __ATOMIC_RELAXED),
            (long long)retired, (long long)__atomic_load_n(&blocks_reclaimed, __ATOMIC_RELAXED));
    }
}
