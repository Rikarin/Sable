// The Sable runtime: memory — size classes, allocation, retain and release.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Memory ------------------------------------------------------------

// Small blocks — most objects, and the elements of most arrays — come from
// size classes kept here rather than from malloc. Programs that make and
// drop many small strings and arrays otherwise spend most of their time in
// malloc and free, where a .NET program bumps a pointer (docs/04 §4.1 names
// a size-class allocator).
//
// Tasks run on several threads (tasks.c), and an object made on one may be
// freed on another. Each thread keeps free blocks of each class of its own
// (threads.c's SableThread), and allocates from them and frees to them
// without a lock; only as they run out, or grow past a limit, does it take a
// batch from its slabs or give one back.
//
// Each class has slabs of its own, taken from the system aligned to their
// size, so a block's slab is its address with the low bits cleared. A slab
// is owned by one thread at a time, which alone takes blocks from it — those
// given back to it, then those it carves in order — without a lock: what
// threads make apart lies apart, and no thread writes a cache line that
// another's objects are in (#1250: eight threads making objects took four
// times the processor time of eight processes, their blocks mixed). A block
// given back by another thread goes on a list of the slab's of its own,
// under its class's lock, which the owner takes whole as it runs out. A
// thread holds the lock for a few instructions a slab, never to walk blocks,
// nor to ask the system for a slab or give it one: the threads that make
// objects of one size would all wait for that call (#1850).
//
// A slab counts the blocks it has out: when that reaches zero and no thread
// owns it, it is given back, unless it is the only one its class has room in
// — a program that makes and drops one object at a time would otherwise map
// and unmap a slab each time. A slab given back is kept as a spare for any
// class, up to SPARE_SLABS of them (8 MiB), and past that goes back to the
// system: a program that once held a million small objects and dropped them
// holds their memory no longer, once the threads that freed them have
// finished their burst of work (cache_flush).
//
// An object records its class in its flags, and an array's elements are
// freed with their size, which the array knows.

// Classes up to a kilobyte: an array of a hundred numbers is as common as a
// small object. An object's class is one of the first fourteen, each step at
// most half again the one before, so no more than a third of a block is
// ever wasted: the class is in four bits of its flags. An array's elements
// are freed with their size, and have the classes between those too (at the
// end of the table), from 16 bytes, each step at most a quarter again the
// one before above 64, so that elements sized as asked (a reserve, a copy)
// waste less than a fifth of their block there. An array grown by appending
// starts at 32 bytes (arrays.c), as it did with those classes alone.
//
// Up to 64 bytes an object has a class for each multiple of eight from 24
// (#1669): most are a header and one to five words. The blocks of 24, 40 and
// 56 bytes are 8-aligned, where every other class's are 16-aligned. That is
// all such an object needs: one with a field aligned to 16 is itself a
// multiple of 16 bytes, and compiled code takes an object to be aligned as
// its fields need and no more (LlvmEmitter.addressAlign). An array's elements,
// which it takes to be 16-aligned, are never in one. An array's header is 40
// bytes, and in that class (ARRAY_CLASS, array_alloc, #1251).

// Built with AddressSanitizer ('sable fuzz'), every block is malloc's: ASan
// knows nothing of the blocks of a slab, and would see neither a read past
// one's end nor one after it was freed.
#if defined(__SANITIZE_ADDRESS__)
#define SABLE_ASAN 1
#elif defined(__has_feature)
#if __has_feature(address_sanitizer)
#define SABLE_ASAN 1
#endif
#endif
#ifndef SABLE_ASAN
#define SABLE_ASAN 0
#endif

enum { SMALL_TABLED = 256, SMALL_LARGEST = 1024 };

// How many free blocks of a class go between a thread and the rest at once;
// how many a thread keeps at first, before giving a batch back; and how many
// bytes of a class it keeps at most. A thread that runs out of a class while
// it gives batches of it back — that makes and drops a thousand objects at a
// time — keeps twice as many each time it runs out, up to CACHE_MOST bytes,
// so that in time it makes and drops them without a lock (#1250). It keeps
// as few again once it has given all it held back (cache_flush).
enum { CACHE_BATCH = 32, CACHE_FIRST = 2 * CACHE_BATCH, CACHE_MOST = 64 * 1024 };

static const int64_t small_sizes[SMALL_CLASSES] = {
    0, 32, 48, 64, 96, 128, 192, 256, 384, 512, 768, 1024,
    40, 24, 56, 16, 80, 112, 160, 224, 320, 448, 640, 896,
};

enum { ARRAY_CLASS = 12 };
_Static_assert(ARRAY_CLASS <= SABLE_CLASS_MASK >> SABLE_CLASS_SHIFT, "an object's flags hold its class");

// The class for a size up to 256, by eighths: the smallest that holds it.
static const uint8_t small_class_of[SMALL_TABLED / 8 + 1] = {
    13, 13, 13, 13, 1, 12, 2, 14, 3, 4, 4, 4, 4, 5, 5, 5, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7, 7, 7, 7, 7, 7, 7, 7,
};

// The same of elements, up to 256 by sixteenths and on to 1024 by
// sixty-fourths.
static const uint8_t buffer_class_of[SMALL_TABLED / 16 + 1] = { 15, 15, 1, 2, 3, 16, 4, 17, 5, 18, 18, 6, 6, 19, 19, 7, 7 };
static const uint8_t buffer_class_above[SMALL_LARGEST / 64 + 1] = {
    0, 0, 0, 0, 0, 20, 8, 21, 9, 22, 22, 10, 10, 23, 23, 11, 11,
};

// 64 KiB: sixty-three of the largest blocks, and Windows' allocation
// granularity, so a slab is aligned as the system gives it there. The
// header takes the first 64 bytes, which keeps the blocks 16-aligned
// (those of 24, 40 and 56 bytes 8-aligned). Blocks of a multiple of 128 bytes
// start at 128, so that each is aligned so, on cache lines no other block is
// on, whichever the processor's are: a lock is in one (locks.c). A slab has as
// many of them so.
enum { SLAB_SIZE = 64 * 1024, SLAB_HEADER = 64, SLAB_LINES = 128 };

typedef struct Slab {
    // Among its class's slabs with room, while it has some and no thread
    // owns it.
    struct Slab *next, *previous;
    // Blocks given back, to hand out again before carving more: by the
    // thread that owns it, which alone takes from them, without the lock.
    void *free;
    // Blocks given back by other threads, under the lock, for the owner to
    // take whole as it runs out.
    void *returned;
    // The first block never handed out.
    char *carved;
    // The cache of the thread that takes blocks from it, or none: set under
    // the lock.
    BlockCache *owner;
    // Blocks handed out and not given back, counted by the threads at once.
    uint32_t live;
    bool listed;
} Slab;

_Static_assert(sizeof(Slab) <= SLAB_HEADER, "a slab's header fits before its first block");

// Each class's slabs with room that no thread owns, and the lock they are
// taken and let go of under, and blocks given back to a slab another thread
// owns. A thread holds its class's lock only for a few instructions a slab:
// its walks of blocks are of its own, outside it.
static struct {
    _Alignas(128) Slab *with_room; // a class's on cache lines of its own
    SpinLock lock;
} classes[SMALL_CLASSES];

_Noreturn void sable_trap(const char *message);

// Every size asked of the system goes through these two, so that one the
// machine cannot hold ends the program as one it has no memory for does,
// and is never cut down to a small block with a large count. A size is 64
// bits here and an address 32 on wasm32; a 64-bit system says itself that it
// has not so much, a negative size among them.
__attribute__((noinline, cold)) _Noreturn static void no_memory(void) {
    sable_trap("out of memory");
}

static inline size_t memory_size(int64_t size) {
#if SIZE_MAX < UINT64_MAX
    if (__builtin_expect((uint64_t)size > SIZE_MAX, 0)) {
        no_memory();
    }
#endif

    return (size_t)size;
}

// The bytes 'count' elements of 'size' bytes take.
static inline int64_t elements_size(int64_t count, int64_t size) {
    int64_t bytes;
    if (__builtin_expect(__builtin_mul_overflow(count, size, &bytes), 0)) {
        no_memory();
    }

    return bytes;
}

// The class for 'size' bytes, or zero: too large, or nothing at all.
static inline unsigned small_class(int64_t size) {
    if (SABLE_ASAN || size <= 0 || size > SMALL_LARGEST) {
        return 0;
    }

    if (size <= SMALL_TABLED) {
        return small_class_of[(size + 7) >> 3];
    }

    return size <= 384 ? 8 : size <= 512 ? 9 : size <= 768 ? 10 : 11;
}

// The class for an array's 'size' bytes of elements, or zero.
static inline unsigned buffer_class(int64_t size) {
    if (SABLE_ASAN || size <= 0 || size > SMALL_LARGEST) {
        return 0;
    }

    if (size <= SMALL_TABLED) {
        return buffer_class_of[(size + 15) >> 4];
    }

    return buffer_class_above[(size + 63) >> 6];
}

static inline Slab *slab_of(void *block) {
    return (Slab *)((uintptr_t)block & ~(uintptr_t)(SLAB_SIZE - 1));
}

// Where the slab a thread's cache of the class takes blocks from is kept.
static inline Slab **cache_slab(BlockCache *cache, unsigned class) {
    SableThread *thread = (SableThread *)(void *)((char *)(cache - class) - offsetof(SableThread, blocks));
    return &thread->owned[class];
}

static inline bool slab_owned_by(Slab *slab, BlockCache *cache) {
    return __atomic_load_n(&slab->owner, __ATOMIC_RELAXED) == cache;
}

static void slab_list(Slab *slab, unsigned class) {
    slab->previous = NULL;
    slab->next = classes[class].with_room;
    if (slab->next != NULL) {
        slab->next->previous = slab;
    }

    classes[class].with_room = slab;
    slab->listed = true;
}

static void slab_unlist(Slab *slab, unsigned class) {
    if (slab->previous != NULL) {
        slab->previous->next = slab->next;
    } else {
        classes[class].with_room = slab->next;
    }

    if (slab->next != NULL) {
        slab->next->previous = slab->previous;
    }

    slab->listed = false;
}

// Empty slabs kept for the next burst, of any class, each holding the next:
// a program that makes and drops many objects a round at a time would
// otherwise have the system map, and fault in, its slabs afresh each round.
// Past SPARE_SLABS an empty slab goes back to the system.
//
// The system is asked for one slab at a time at first, then for an eighth of
// those held, up to MAPPED_SLABS (1 MiB): threads that all build up objects
// wait for each other in the system otherwise, whose lock of the address space
// each call takes (#1850). Those over are spares.
enum { SPARE_SLABS = 128, MAPPED_SLABS = 16 };
static Slab *spare_slabs;
static int64_t spare_count;
static _Alignas(128) SpinLock spare_slabs_lock;

static bool spare_let_go(void);

// A slab carving from its start, owned by no thread and on no list. No lock is
// held: it may call the system, and the first write to the slab faults.
__attribute__((noinline)) static Slab *slab_new(void) {
    spin_lock(&spare_slabs_lock);
    Slab *slab = spare_slabs;
    if (slab != NULL) {
        spare_slabs = slab->next;
        spare_count--;
    }

    spin_unlock(&spare_slabs_lock);
    if (slab == NULL) {
        int64_t eighth = __atomic_load_n(&slabs_held, __ATOMIC_RELAXED) / 8;
        int count;
        do {
            count = eighth < 1 ? 1 : eighth > MAPPED_SLABS ? MAPPED_SLABS : (int)eighth;
            slab = map_slabs(SLAB_SIZE, &count);
        } while (slab == NULL && spare_let_go());
        if (slab == NULL) {
            sable_trap("out of memory");
        }

        // Counted by the threads at once.
        int64_t held = __atomic_add_fetch(&slabs_held, count, __ATOMIC_RELAXED);
        int64_t most = __atomic_load_n(&slabs_most, __ATOMIC_RELAXED);
        while (held > most && !__atomic_compare_exchange_n(&slabs_most, &most, held, true, __ATOMIC_RELAXED, __ATOMIC_RELAXED)) {
        }

        if (count > 1) {
            // Linked before the lock is taken: each write is a page's first.
            Slab *first = (Slab *)((char *)slab + SLAB_SIZE), *last = first;
            for (int i = 2; i < count; i++) {
                last->next = (Slab *)((char *)last + SLAB_SIZE);
                last = last->next;
            }

            spin_lock(&spare_slabs_lock);
            last->next = spare_slabs;
            spare_slabs = first;
            spare_count += count - 1;
            spin_unlock(&spare_slabs_lock);
        }
    }

    slab->free = NULL;
    slab->returned = NULL;
    slab->carved = (char *)slab + SLAB_HEADER;
    slab->owner = NULL;
    slab->live = 0;
    slab->listed = false;
    return slab;
}

// Empty slabs, each holding the next: kept as spares, or back to the system
// when there are spares enough. No lock is held. Seldom come to, so kept out
// of the loops that give back.
__attribute__((noinline)) static void slabs_retire(Slab *empty) {
    spin_lock(&spare_slabs_lock);
    while (empty != NULL && spare_count < SPARE_SLABS) {
        Slab *next = empty->next;
        empty->next = spare_slabs;
        spare_slabs = empty;
        spare_count++;
        empty = next;
    }

    spin_unlock(&spare_slabs_lock);
    while (empty != NULL) {
        Slab *next = empty->next;
        unmap_slab(empty, SLAB_SIZE);
        __atomic_fetch_sub(&slabs_held, 1, __ATOMIC_RELAXED);
        __atomic_fetch_add(&slabs_returned, 1, __ATOMIC_RELAXED);
        empty = next;
    }
}

// A slab no thread owns, whose blocks have come back or that has been let
// go of: if it is empty and its class has room in another it is no thread's
// and on no list, and goes to 'empty', for slabs_retire once the lock is let
// go of; else it is on its class's list if it has room. Its class's lock held.
static void slab_settle(Slab *slab, unsigned class, Slab **empty) {
    bool alone = slab->listed ? slab->next == NULL && slab->previous == NULL : classes[class].with_room == NULL;
    if (__atomic_load_n(&slab->live, __ATOMIC_RELAXED) == 0 && !alone) {
        if (slab->listed) {
            slab_unlist(slab, class);
        }

        slab->next = *empty;
        *empty = slab;
    } else if (!slab->listed
               && (slab->free != NULL || slab->returned != NULL || (char *)slab + SLAB_SIZE - slab->carved >= small_sizes[class])) {
        slab_list(slab, class);
    }
}

// The slab a thread's cache of the class took blocks from let go of, and
// another of the class's with room taken; none where there is no such slab.
// Its class's lock held.
static Slab *slab_take(BlockCache *cache, unsigned class, Slab **empty) {
    Slab **own = cache_slab(cache, class);
    Slab *old = *own;
    if (old != NULL) {
        __atomic_store_n(&old->owner, NULL, __ATOMIC_RELAXED);
        *own = NULL;
        // It has no room — it is let go of as it runs out — until its blocks
        // come back, which then settle it.
        slab_settle(old, class, empty);
    }

    Slab *slab = classes[class].with_room;
    if (slab != NULL) {
        slab_unlist(slab, class);
        __atomic_store_n(&slab->owner, cache, __ATOMIC_RELAXED);
        *own = slab;
    }

    return slab;
}

// A batch taken by a thread that had none of the class: it may hold twice as
// many as it did, up to CACHE_MOST bytes, the first time CACHE_FIRST.
static void cache_filled(BlockCache *cache, unsigned class) {
    int32_t limit = cache->limit * 2;
    if (cache->limit == 0) {
        limit = CACHE_FIRST;
    } else if (limit * small_sizes[class] > CACHE_MOST) {
        limit = cache->limit;
    }

    cache->limit = limit;
    cache->room = limit - CACHE_BATCH;
}

// The thread's blocks of the class ran out: a batch from the slab it owns,
// without the lock — those given back to it, then those never handed out —
// and, as that runs out, from those other threads gave back to it, or
// another slab. A slab is the one thread's that owns it to take from, so
// that what threads make apart lies apart, and no thread writes a cache
// line another's objects are in.
__attribute__((noinline)) static void cache_fill(BlockCache *cache, unsigned class) {
    int64_t size = small_sizes[class];
    int wanted = CACHE_BATCH;
    void *head = cache->head;
    Slab *slab = *cache_slab(cache, class);
    while (wanted > 0) {
        if (slab == NULL || (slab->free == NULL && (char *)slab + SLAB_SIZE - slab->carved < size)) {
            Slab *empty = NULL;
            spin_lock(&classes[class].lock);
            if (slab == NULL || slab->returned == NULL) {
                slab = slab_take(cache, class, &empty);
            }

            if (slab != NULL && slab->free == NULL) {
                slab->free = slab->returned;
                slab->returned = NULL;
            }

            spin_unlock(&classes[class].lock);
            if (empty != NULL) {
                slabs_retire(empty);
            }

            if (slab == NULL) {
                // One no other thread has seen, so it takes no lock to own.
                slab = slab_new();
                slab->carved = (char *)slab + (size % SLAB_LINES == 0 ? SLAB_LINES : SLAB_HEADER);
                __atomic_store_n(&slab->owner, cache, __ATOMIC_RELAXED);
                *cache_slab(cache, class) = slab;
            }
        }

        // Those given back, each in the order it is in, then those never
        // handed out, a run at a time.
        int before = wanted;
        void *free_blocks = slab->free;
        if (free_blocks != NULL) {
            void *last = free_blocks;
            for (wanted--; wanted > 0 && *(void **)last != NULL; wanted--) {
                last = *(void **)last;
            }

            slab->free = *(void **)last;
            *(void **)last = head;
            head = free_blocks;
        }

        char *carved = slab->carved, *end = (char *)slab + SLAB_SIZE;
        if (wanted > 0 && end - carved >= size) {
            void *first = carved, *last;
            do {
                last = carved;
                carved += size;
                *(void **)last = carved;
                wanted--;
            } while (wanted > 0 && end - carved >= size);

            *(void **)last = head;
            head = first;
            slab->carved = carved;
        }

        __atomic_fetch_add(&slab->live, (uint32_t)(before - wanted), __ATOMIC_RELAXED);
    }

    cache->head = head;
    cache_filled(cache, class);
}

// A run of blocks of one slab, linked from the first to the last.
typedef struct BlockRun {
    Slab *slab;
    void *first, *last;
    uint32_t count;
} BlockRun;

// Blocks, each holding the next and the last none, back to their slabs: to
// one the thread owns as its own, without the lock, and to the rest, under
// it, on the list the slab's owner takes whole. Those one after another that
// are one slab's go back to it at once: what was freed together was, mostly,
// allocated together. The runs are found before the lock is taken,
// CACHE_BATCH of them at a time.
static void blocks_to_slabs(BlockCache *cache, void *block, unsigned class) {
    BlockRun runs[CACHE_BATCH];
    while (block != NULL) {
        int count = 0;
        while (block != NULL && count < CACHE_BATCH) {
            Slab *slab = slab_of(block);
            void *first = block, *last = block;
            uint32_t run = 1;
            block = *(void **)block;
            while (block != NULL && slab_of(block) == slab) {
                last = block;
                block = *(void **)block;
                run++;
            }

            if (slab_owned_by(slab, cache)) {
                *(void **)last = slab->free;
                slab->free = first;
                __atomic_fetch_sub(&slab->live, run, __ATOMIC_RELAXED);
            } else {
                runs[count++] = (BlockRun){ slab, first, last, run };
            }
        }

        if (count == 0) {
            continue;
        }

        Slab *empty = NULL;
        spin_lock(&classes[class].lock);
        for (int i = 0; i < count; i++) {
            Slab *slab = runs[i].slab;
            *(void **)runs[i].last = slab->returned;
            slab->returned = runs[i].first;
            __atomic_fetch_sub(&slab->live, runs[i].count, __ATOMIC_RELAXED);
            if (__atomic_load_n(&slab->owner, __ATOMIC_RELAXED) == NULL) {
                slab_settle(slab, class, &empty);
            }
        }

        spin_unlock(&classes[class].lock);
        if (empty != NULL) {
            slabs_retire(empty);
        }
    }
}

// The thread holds too many blocks of the class: a batch of them, cut off
// from the most recently freed, given back. One that has held none of the
// class holds the one it was given.
__attribute__((noinline)) static void cache_drain(BlockCache *cache, unsigned class) {
    if (cache->limit == 0) {
        cache->limit = CACHE_FIRST;
        cache->room = CACHE_FIRST - 1;
        return;
    }

    void *batch = cache->head, *last = batch;
    for (int i = 1; i < CACHE_BATCH; i++) {
        last = *(void **)last;
    }

    cache->head = *(void **)last;
    cache->room += CACHE_BATCH;
    *(void **)last = NULL;
    blocks_to_slabs(cache, batch, class);
}

static inline void *small_alloc(SableThread *thread, unsigned class) {
    BlockCache *cache = &thread->blocks[class];
    if (cache->head == NULL) {
        cache_fill(cache, class);
    }

    void *block = cache->head;
    cache->head = *(void **)block;
    cache->room++;
    return block;
}

static inline void small_release(SableThread *thread, void *block, unsigned class) {
    BlockCache *cache = &thread->blocks[class];
    *(void **)block = cache->head;
    cache->head = block;
    if (--cache->room < 0) {
        cache_drain(cache, class);
    }
}

// Every block the thread keeps, given back, and the slabs it owns let go
// of: as a thread finishes with a burst of work, or ends, so that what it
// freed can go back to the system, and another thread take from its slabs.
static void cache_flush(SableThread *thread) {
    for (unsigned class = 1; class < SMALL_CLASSES; class++) {
        BlockCache *cache = &thread->blocks[class];
        void *blocks = cache->head;
        cache->head = NULL;
        cache->room = 0;
        cache->limit = 0;
        if (blocks != NULL) {
            blocks_to_slabs(cache, blocks, class);
        }

        Slab *slab = thread->owned[class];
        if (slab != NULL) {
            Slab *empty = NULL;
            spin_lock(&classes[class].lock);
            __atomic_store_n(&slab->owner, NULL, __ATOMIC_RELAXED);
            thread->owned[class] = NULL;
            slab_settle(slab, class, &empty);
            spin_unlock(&classes[class].lock);
            if (empty != NULL) {
                slabs_retire(empty);
            }
        }
    }
}

// The large buffer freed last, kept rather than given back to the system: a
// program that builds a large array, drops it and builds another — as a
// loop over batches does — would otherwise have the system map and zero the
// same memory afresh each time, which costs more than filling it. A
// collected heap keeps its memory the same way. Its size is the block's own,
// not what its last owner asked for, which may have been half as much. One
// past SPARE_MOST goes back to the system: a program that held one array of
// a gigabyte does not hold the gigabyte after. An array of ten million words
// grown by appending is within it (128 MiB, and what malloc rounds that to).
// Not with AddressSanitizer, which would not see it freed.
enum { LARGE_BUFFER = SABLE_ASAN ? 0x7fffffff : 1 << 20, SPARE_MOST = (128 << 20) + (64 << 10) };
static void *large_spare;
static int64_t large_spare_size;
static _Alignas(128) SpinLock large_spare_lock;

// The spare, if it holds 'size' bytes without wasting more than as much again.
static void *take_spare(int64_t size) {
    spin_lock(&large_spare_lock);
    void *buffer = NULL;
    if (large_spare != NULL && large_spare_size >= size && large_spare_size - size <= size) {
        buffer = large_spare;
        large_spare = NULL;
    }

    spin_unlock(&large_spare_lock);
    return buffer;
}

// A large buffer let go: kept as the spare if it is the larger, freed otherwise.
static void keep_spare(void *buffer) {
    int64_t size = (int64_t)block_size(buffer);
    if (size > SPARE_MOST) {
        free(buffer);
        return;
    }

    spin_lock(&large_spare_lock);
    void *freed = buffer;
    if (large_spare == NULL || large_spare_size < size) {
        freed = large_spare;
        large_spare = buffer;
        large_spare_size = size;
    }

    spin_unlock(&large_spare_lock);
    free(freed);
}

// The spare given back, as the system has no memory left; false where there
// is none, and nothing to try again for.
__attribute__((noinline, cold)) static bool spare_let_go(void) {
    spin_lock(&large_spare_lock);
    void *spare = large_spare;
    large_spare = NULL;
    spin_unlock(&large_spare_lock);
    free(spare);
    return spare != NULL;
}

// The same where allocations are looked at: counted, and all zero where
// objects are tracked, as a walk of the heap may come to an element before
// it is stored (visit_object).
__attribute__((noinline, cold)) static void *buffer_alloc_observed(int64_t size, unsigned class) {
    if (sable_counting) {
        count_allocated(class != 0 ? small_sizes[class] : size);
    }

    void *buffer = class != 0 ? small_alloc(current_thread(), class) : size >= LARGE_BUFFER ? take_spare(size) : NULL;
    if (buffer != NULL) {
        if (tracking) {
            memset(buffer, 0, (size_t)size);
        }

        return buffer;
    }

    size_t room = size == 0 ? 1 : (size_t)memory_size(size);
    do {
        buffer = tracking ? calloc(1, room) : malloc(room);
    } while (buffer == NULL && spare_let_go());
    if (buffer == NULL) {
        no_memory();
    }

    return buffer;
}

// An array's elements: 'size' bytes, uninitialized.
static void *buffer_alloc(int64_t size) {
    unsigned class = buffer_class(size);
    if (__builtin_expect(observing, 0)) {
        return buffer_alloc_observed(size, class);
    }

    if (class != 0) {
        return small_alloc(current_thread(), class);
    }

    void *buffer = size >= LARGE_BUFFER ? take_spare(size) : NULL;
    while (buffer == NULL) {
        buffer = malloc(size == 0 ? 1 : memory_size(size));
        if (buffer == NULL && !spare_let_go()) {
            no_memory();
        }
    }

    return buffer;
}

static void buffer_free(void *buffer, int64_t size) {
    if (buffer == NULL) {
        return;
    }

    unsigned class = buffer_class(size);
    if (class != 0) {
        small_release(current_thread(), buffer, class);
    } else if (size >= LARGE_BUFFER) {
        keep_spare(buffer);
    } else {
        free(buffer);
    }
}

// Elements grown from 'old' bytes to 'size', kept as they were.
static void *buffer_resize(void *buffer, int64_t old, int64_t size) {
    unsigned from = buffer == NULL ? 0 : buffer_class(old), to = buffer_class(size);
    if (buffer != NULL && from == 0 && to == 0) {
        if (__builtin_expect(sable_counting, 0)) {
            count_allocated(size);
        }

        // Into the spare, when it fits: its pages are already the program's.
        void *spare = size >= LARGE_BUFFER ? take_spare(size) : NULL;
        if (spare != NULL) {
            memcpy(spare, buffer, (size_t)(old < size ? old : size));
            buffer_free(buffer, old);
            return spare;
        }

        // Never of nothing, which is not to have a buffer: an array of
        // elements of no size has one, and has no need of it.
        void *grown;
        do {
            grown = realloc(buffer, size == 0 ? 1 : memory_size(size));
        } while (grown == NULL && spare_let_go());
        if (grown == NULL) {
            no_memory();
        }

        return grown;
    }

    if (buffer != NULL && from == to) {
        return buffer;
    }

    void *grown = buffer_alloc(size);
    if (buffer != NULL) {
        memcpy(grown, buffer, (size_t)(old < size ? old : size));
        buffer_free(buffer, old);
    }

    return grown;
}

static void forget_string(const SableObject *object);

// An object's memory, given back: to its class, or to malloc.
static inline void object_free(SableThread *thread, SableObject *object) {
    if (__builtin_expect((object->flags & SABLE_WALKED) != 0, 0)) {
        forget_string(object);
    }

    unsigned class = (object->flags & SABLE_CLASS_MASK) >> SABLE_CLASS_SHIFT;
    if (class != 0) {
        small_release(thread, object, class);
    } else {
        free(object);
    }
}

// What is asked of an allocation but the memory: leaks' list, and the bytes
// (a large object's counted by its maker, who knows its size). A walk of the
// heap may come to it from now on, before its maker has written its fields:
// they are empty (a large object's maker has seen to it).
__attribute__((noinline)) static void observe_born(SableObject *object, unsigned class) {
    if (tracking) {
        if (class != 0) {
            memset(object + 1, 0, (size_t)small_sizes[class] - sizeof(SableObject));
        }

        track(object, true);
    }

    if (sable_counting && class != 0) {
        count_allocated(small_sizes[class]);
    }
}

// A new object's header, the rest being as it is: counted, and alive.
static inline void *object_begin(SableThread *thread, SableObject *object, const SableMetadata *type, unsigned class) {
    object->type = type;
    object->strong = 1;
    object->flags = class << SABLE_CLASS_SHIFT;
    thread_count(&thread->allocations, 1);
    if (__builtin_expect(observing, 0)) {
        observe_born(object, class);
    }

    return object;
}

// From malloc: an object too large for a class.
__attribute__((noinline)) static void *large_object(const SableMetadata *type, int64_t size, bool zero) {
    SableObject *object;
    do {
        object = zero || tracking ? calloc(1, memory_size(size)) : malloc(memory_size(size));
    } while (object == NULL && spare_let_go());
    if (object == NULL) {
        no_memory();
    }

    if (__builtin_expect(sable_counting, 0)) {
        count_allocated(size);
    }

    return object_begin(current_thread(), object, type, 0);
}

// The thread has no block of the class, or no state yet.
__attribute__((noinline)) static void *small_object_filling(const SableMetadata *type, unsigned class) {
    SableThread *thread = current_thread();
    return object_begin(thread, small_alloc(thread, class), type, class);
}

// A new object from a size class, its count one. With none of a call's frame
// where the thread has a block of it.
static void *small_object(const SableMetadata *type, unsigned class) {
    SableThread *thread = this_thread_get();
    if (__builtin_expect(thread == NULL || thread->blocks[class].head == NULL, 0)) {
        return small_object_filling(type, class);
    }

    return object_begin(thread, small_alloc(thread, class), type, class);
}

// A new object, its count one; the rest zero when 'zero' is set, and
// otherwise whatever was there, for the caller to write. Part of its caller,
// where the size is as often as not a constant and the class then one too.
__attribute__((always_inline)) static inline void *alloc_object(const SableMetadata *type, int64_t size, bool zero) {
    unsigned class = small_class(size);
    if (class == 0) {
        return large_object(type, size, zero);
    }

    SableObject *object = small_object(type, class);
    if (zero) {
        // A block's size is a multiple of eight. Most objects are a few
        // words, cleared here rather than by a call — where the header is
        // whole words: wasm32's is twelve bytes, and a word from the eighth
        // would clear its flags, its size class with them.
        if (size <= 64 && sizeof(SableObject) % 8 == 0) {
            uint64_t *words = (uint64_t *)(void *)object;
            for (int64_t i = (int64_t)sizeof(SableObject) / 8; i < (size + 7) / 8; i++) {
                words[i] = 0;
            }
        } else {
            memset(object + 1, 0, (size_t)size - sizeof(SableObject));
        }
    }

    return object;
}

// How many objects this thread has allocated since it started: what a test
// that something allocates nothing compares before and after.
int64_t sable_memory_allocations(void) {
    return current_thread()->allocations;
}

// A new object, its count one and the rest of it zero: every field empty.
void *sable_alloc(const SableMetadata *type, int64_t size) {
    return alloc_object(type, size, true);
}

// An array's header, its count one and the rest of it zero: no elements, and
// no room for any. Its size is SableArray's (arrays.c, which holds the two to
// one another).
static void *array_alloc(const SableMetadata *type) {
    if (SABLE_ASAN) {
        return large_object(type, small_sizes[ARRAY_CLASS], true);
    }

    char *array = small_object(type, ARRAY_CLASS);
    memset(array + sizeof(SableObject), 0, (size_t)small_sizes[ARRAY_CLASS] - sizeof(SableObject));
    return array;
}

// A new object, its count one, for compiled code that clears the rest itself:
// its fields' initial stores, which follow, are then the only ones made.
void *sable_alloc_uninitialized(const SableMetadata *type, int64_t size) {
    return alloc_object(type, size, false);
}

// An object in the caller's frame: the header, and the rest zero.
void *sable_stack_object(void *memory, const SableMetadata *type, int64_t size) {
    memset(memory, 0, (size_t)size);
    SableObject *object = memory;
    object->type = type;
    object->strong = 1;
    object->flags = SABLE_STACK;
    object_born(object);
    return object;
}

// Compiled code does what these two do inline (LlvmEmitter's sable.retain
// and sable.release), so that a build without link-time optimization keeps
// its retains and releases out of calls; the runtime's own code calls them.
void sable_retain(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL) {
        return;
    }

    uint32_t flags = object_flags(object);
    if (flags & SABLE_IMMORTAL) {
        return;
    }

    if (flags & SABLE_SHARED) {
        __atomic_fetch_add(&object->strong, 1, __ATOMIC_RELAXED);
    } else {
        object->strong++;
    }

    count_retain();
}

void sable_release_last(void *pointer);
static bool array_kept_for_lender(SableObject *object);
extern const SableMetadata sable_lent_array_metadata;

// With a profile's arc-checks, compiled code's retain and release call this
// for an object whose count is already zero: its deinit has run, and the
// reference counted outlived it. Counting it would write what may be freed
// memory, so the program stops instead. operation is 0 for a retain, 1 for
// a release.
_Noreturn void sable_arc_dead(void *pointer, int32_t operation) {
    (void)pointer;
    sable_trap(operation == 0
        ? "retain of an object whose deinit has run"
        : "release of an object whose deinit has run");
}

void sable_release(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL) {
        return;
    }

    uint32_t flags = object_flags(object);
    if (flags & SABLE_IMMORTAL) {
        return;
    }

    count_release();
    if (flags & SABLE_SHARED) {
        // The last release sees every write the others made before theirs:
        // acquire and release in the one operation, rather than a fence
        // after, which ThreadSanitizer does not see.
        if (__atomic_fetch_sub(&object->strong, 1, __ATOMIC_ACQ_REL) != 1) {
            return;
        }
    } else if (--object->strong > 0) {
        return;
    }

    sable_release_last(object);
}

// What is wrong with the count of an object whose deinit has run, and of which
// type it is: more than there were, something kept a reference to it; fewer,
// something let go of one more than it had, as two tasks do that let go of one
// reference at the same time.
SABLE_SLOW _Noreturn static void trap_outlived(const SableObject *object, uint32_t strong) {
    static _Thread_local char message[256];
    const char *name = SABLE_AT(object->type->name);
    snprintf(message, sizeof message, "an object %s: '%s'",
        strong > SABLE_DYING_COUNT ? "outlived its deinit" : "was released once more as its deinit ran", name != NULL ? name : "?");
    sable_trap(message);
}

// The deinit, and the destruction of the fields, which may retain and release
// the object but not keep it. No weak or unowned reference reads it from here
// on (SABLE_DYING_COUNT): some of its fields may be gone already (#1981).
static inline void destroy_contents(SableObject *object) {
    __atomic_store_n(&object->strong, SABLE_DYING_COUNT, __ATOMIC_RELAXED);
    SABLE_AT(object->type->destroy)(object);
    uint32_t strong = __atomic_load_n(&object->strong, __ATOMIC_RELAXED);
    if (__builtin_expect(strong != SABLE_DYING_COUNT, 0)) {
        trap_outlived(object, strong);
    }
}

// How many panics have been caught (traps.c).
static int64_t panics_caught;

// The only reference to an object made in a frame (docs/04 §3.7), which the
// compiler found nothing ever copied, held weakly or unowned, or kept: its
// count is one and stays so, and it is destroyed where it is without being
// counted down — compiled code's 'destroy_value [uncounted]'. One that is on
// the heap after all, a block that outgrew its room in the frame, is
// released as any is.
//
// A closure copies what it captured for the length of a change of it, and
// gives the copy up after: one a caught panic dropped the frames of never
// did. The count is of references that are gone with those frames, so the
// object is still nothing else's, and is destroyed whatever its count: what
// it holds is counted as ever, so another who holds that too keeps it
// (#6437). After a panic is caught anywhere the check says nothing any more:
// a count does not tell a reference dropped from one the compiler missed,
// the frames a panic drops leave no record of what they had copied, and the
// object is of a frame that is still there, not of one of those. The check
// is of the compiler alone; a program without a caught panic has it whole.
void sable_destroy_uncounted(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL) {
        return;
    }

    if (!(object_flags(object) & SABLE_STACK)) {
        sable_release(object);
        return;
    }

    // Never born, so never gone: nothing to do (sable_frame_block_metadata).
    if (object->type == &sable_frame_block_metadata) {
        return;
    }

    if (object->strong != 1 && (object->strong < 1 || __atomic_load_n(&panics_caught, __ATOMIC_RELAXED) == 0)) {
        sable_trap("an uncounted object was shared");
    }

    if (SABLE_AT(object->type->destroy) != NULL) {
        destroy_contents(object);
    }

    object->strong = 0;
    object_gone(object);
}

// An object whose initializer threw, before the object was made (docs/02):
// never made, so when it goes its class's destroy function runs no deinit
// and only destroys the fields — those set before the throw; the rest are
// still empty.
void sable_object_unmade(void *pointer) {
    flags_set(pointer, SABLE_UNMADE);
}

// An object made in the frame whose fields were taken into one on the
// heap, where it escaped on a path that does not return (#638): gone, with
// neither its deinit nor its fields' releases, which are the new object's
// now. Whatever else still refers to it is never used again.
void sable_object_moved_out(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL || !(object_flags(object) & SABLE_STACK) || object->type == &sable_frame_block_metadata) {
        return;
    }

    object->strong = 0;
    object_gone(object);
}

// The end of a deinited object there is more to than giving its block back.
__attribute__((noinline)) static void release_rest(SableObject *object) {
    // Those made before its deinit read as none since before it; its deinit
    // may have made one more, which would name memory that is another's.
    if (object_flags(object) & SABLE_HAS_SIDE) {
        sable_weak_object_died(object);
    }

    // Unowned references hold the memory, not the object, until they go;
    // the last of them, on another thread, frees it once it sees it deinited.
    uint32_t flags = __atomic_load_n(&object->flags, __ATOMIC_ACQUIRE);
    if ((flags >> SABLE_UNOWNED_SHIFT) > 0) {
        flags = __atomic_fetch_or(&object->flags, SABLE_DEINITED, __ATOMIC_ACQ_REL);
        if ((flags >> SABLE_UNOWNED_SHIFT) > 0) {
            return;
        }
    }

    SableThread *thread = current_thread();
    object_gone_on(thread, object);
    if (!(flags & SABLE_STACK)) {
        object_free(thread, object);
    }
}

// The end of an object whose fields are destroyed: its count goes to zero
// and its memory goes when no unowned reference holds it. Part of the last
// release itself: a call would be a tenth of what an object costs.
__attribute__((always_inline)) static inline void release_freed(SableObject *object) {
    object->strong = 0;
    // Most objects' end: nothing has the object and nothing can come to, so
    // that it is deinited need not be said, which would be an atomic
    // operation each, and its block goes back to the thread's. What is
    // tested with it is what only some objects have.
    uint32_t flags = __atomic_load_n(&object->flags, __ATOMIC_ACQUIRE);
    unsigned class = (flags & SABLE_CLASS_MASK) >> SABLE_CLASS_SHIFT;
    SableThread *thread = this_thread_get();
    bool plain = flags < SABLE_UNOWNED_ONE && (flags & (SABLE_HAS_SIDE | SABLE_STACK | SABLE_WALKED)) == 0 && class != 0;
    if (__builtin_expect(!plain || thread == NULL || tracking, 0)) {
        release_rest(object);
        return;
    }

    thread_count(&thread->gone_objects, 1);
    small_release(thread, object, class);
}

static inline void release_destroyed(SableObject *object) {
    destroy_contents(object);
    release_freed(object);
}

// A last release destroys the object's fields, and the last release of
// what they hold is made inside it: a chain of objects a million long,
// let go of from its head, would nest a million releases and overflow the
// stack (#510). So releases nest at most RELEASE_NESTING deep on a thread:
// past that an object whose count reaches zero is put on the thread's list
// (CPython's "trashcan"), and the outermost release destroys what is on it,
// the latest first, each at the nesting of one. A structure no deeper than
// the limit never sees the list; one deeper is destroyed in the same order
// along each chain, but a subtree past the limit after its siblings.
// Weak references to an object on the list already read as none, and an
// unowned one traps, as its count is zero (sable_unowned_load).
//
// Only what an object's fields hold is put off so. The code of a deinit
// counts from none again (sable_deinit_begin), with what it puts off
// destroyed before the release in it that did: a lock's guard it makes and
// drops is let go of there, however deep the object is. Deinits that let go
// of one another in their code nest too, and past RELEASE_DEPTH releases in
// all theirs are put off as the fields' are.
enum { RELEASE_NESTING = 64, RELEASE_DEPTH = 256 };

__attribute__((noinline, cold)) static void release_defer(SableThread *thread, SableObject *object) {
    if (thread->release_deferred_count == thread->release_deferred_capacity) {
        int64_t capacity = thread->release_deferred_capacity == 0 ? 64 : thread->release_deferred_capacity * 2;
        SableObject **grown = realloc(thread->release_deferred, (size_t)capacity * sizeof(SableObject *));
        if (grown == NULL) {
            sable_trap("out of memory");
        }

        thread->release_deferred = grown;
        thread->release_deferred_capacity = capacity;
    }

    thread->release_deferred[thread->release_deferred_count++] = object;
}

__attribute__((noinline, cold)) static void release_deferred_destroy(SableThread *thread) {
    // Those from before the deinit that runs wait for the release outside it.
    while (thread->release_deferred_count > thread->release_base) {
        release_destroyed(thread->release_deferred[--thread->release_deferred_count]);
    }

    if (thread->release_deferred_count > 0) {
        return;
    }

    free(thread->release_deferred);
    thread->release_deferred = NULL;
    thread->release_deferred_capacity = 0;
}

// Around the code of a deinit, by what destroys its object: the releases in
// it nest from none, and leave those put off outside it. What it was is given
// back at the end: a word of how deep, how deep outside, and how many were
// put off; negative where nothing changed.
enum { SCOPE_BITS = 12 };
_Static_assert(RELEASE_DEPTH + RELEASE_NESTING < 1 << SCOPE_BITS, "a word holds how deep releases nest");

int64_t sable_deinit_begin(void) {
    SableThread *thread = this_thread_get();
    if (thread == NULL || thread->release_nesting == 0 || thread->release_outer + thread->release_nesting >= RELEASE_DEPTH) {
        return -1;
    }

    int64_t scope = thread->release_base << (2 * SCOPE_BITS) | (int64_t)thread->release_outer << SCOPE_BITS | thread->release_nesting;
    thread->release_outer += thread->release_nesting;
    thread->release_nesting = 0;
    thread->release_base = thread->release_deferred_count;
    return scope;
}

void sable_deinit_end(int64_t scope) {
    if (scope >= 0) {
        SableThread *thread = this_thread_get();
        thread->release_nesting = (int32_t)(scope & ((1 << SCOPE_BITS) - 1));
        thread->release_outer = (int32_t)(scope >> SCOPE_BITS & ((1 << SCOPE_BITS) - 1));
        thread->release_base = scope >> (2 * SCOPE_BITS);
    }
}

// The last strong reference gone: its count is zero, and it is counted.
// The deinit runs, the fields are destroyed, and the memory goes when no
// unowned reference holds it. No other thread can reach it now but through
// a weak reference, which reads as none from here on.
void sable_release_last(void *pointer) {
    SableObject *object = pointer;
    // An array's buffer lent with a range of it (sable_array_lend_range) is
    // kept, elements and all, for the array it was lent from to take back.
    if (__builtin_expect(object_flags(object) >= SABLE_UNOWNED_ONE, 0) && array_kept_for_lender(object)) {
        return;
    }

    // A header compiled code made in its frame to lend an inline array's
    // elements to change, its count one (fixed_lend_mut): a callee that let
    // go of the view — put another slice in its place, or copied a run it
    // shared — let go of nothing that was made. The elements are the
    // array's, which has them back.
    if (object->type == &sable_lent_array_metadata) {
        return;
    }

    if (object_flags(object) & SABLE_HAS_SIDE) {
        sable_weak_object_died(object);
    }

    if (checking_shared && (object_flags(object) & SABLE_SHARED)) {
        check_shared(object);
    }

    // An unowned reference may lead a walk that shares (tasks.c) here as the
    // fields go: it stops at an object that is shared.
    if ((object_flags(object) >> SABLE_UNOWNED_SHIFT) > 0) {
        flags_set(object, SABLE_SHARED);
    }

    if (SABLE_AT(object->type->destroy) == NULL) {
        release_freed(object);
        return;
    }

    // Past RELEASE_NESTING releases inside one another, the object waits on
    // the thread's list, its count zero, for the outermost to destroy it.
    // An object made in a frame is not put off: its frame may be gone by then.
    SableThread *thread = current_thread();
    if (__builtin_expect(thread->release_nesting >= RELEASE_NESTING, 0) && !(object_flags(object) & SABLE_STACK)) {
        release_defer(thread, object);
        return;
    }

    thread->release_nesting++;
    release_destroyed(object);
    if (__builtin_expect(thread->release_nesting == 1 && thread->release_deferred_count > 0, 0)) {
        release_deferred_destroy(thread);
    }

    thread->release_nesting--;
}

// ---- Reuse ---------------------------------------------------------------

// Whether 'sable_release_reuse' of the object, for an allocation of 'size'
// bytes, will keep its memory: the release is its last, of an object only
// this thread reaches that nothing holds weakly or unowned. Compiled code
// asks before a release that takes fields (Perceus's drop specialization):
// where it will, the fields copied out are emptied rather than retained,
// and released with nothing. Reads only; what it answers holds as long as
// nothing but this thread's code runs, and the release is right either way.
bool sable_reuse_unique(void *pointer, int64_t size) {
    SableObject *object = pointer;
    if (object == NULL) {
        return false;
    }

    unsigned class = small_class(size);
    SableThread *thread = this_thread_get();
    return class != 0 && object_flags(object) == class << SABLE_CLASS_SHIFT && object->strong == 1 && thread != NULL
        && thread->release_nesting < RELEASE_NESTING && object->type != &sable_lent_array_metadata;
}

// The end of an object whose block is not kept after all, out of line so that
// the release that keeps one saves no registers for it.
__attribute__((noinline, cold)) static void release_not_reused(SableObject *object) {
    release_freed(object);
}

// Compiled code's 'destroy_value [reuse]' (ReuseMemory, docs/04 §3.7): a
// release followed in its block by the allocation of an object of 'size'
// bytes. An object of the same size class that this is the last release of,
// which only this thread reaches and nothing holds weakly or unowned, is
// destroyed as its last release destroys it — the deinit, then the fields —
// and its block is kept for that allocation rather than given back: the
// memory, which the allocation makes the new object in
// (sable_alloc_reusing). Any other is released as any is, and null is
// kept. Neither the object's going nor the new one's making is counted an
// allocation, so that the live count stays the difference of the two.
void *sable_release_reuse(void *pointer, int64_t size) {
    SableObject *object = pointer;
    if (object == NULL) {
        return NULL;
    }

    unsigned class = small_class(size);
    uint32_t flags = object_flags(object);
    SableThread *thread = this_thread_get();
    // The class's bits alone: not shared, in the frame, held weakly or
    // unowned, immortal or deinited.
    if (class == 0 || flags != class << SABLE_CLASS_SHIFT || object->strong != 1 || thread == NULL
        || thread->release_nesting >= RELEASE_NESTING || object->type == &sable_lent_array_metadata) {
        sable_release(object);
        return NULL;
    }

    count_release();
    if (SABLE_AT(object->type->destroy) != NULL) {
        thread->release_nesting++;
        destroy_contents(object);
        if (__builtin_expect(thread->release_nesting == 1 && thread->release_deferred_count > 0, 0)) {
            release_deferred_destroy(thread);
        }

        thread->release_nesting--;
        // A deinit that let a weak or unowned reference to it be made: its
        // end is a release's.
        if (__builtin_expect(object_flags(object) != class << SABLE_CLASS_SHIFT, 0)) {
            release_not_reused(object);
            return NULL;
        }
    }

    object->strong = 0;
    if (__builtin_expect(tracking, 0)) {
        track(object, false);
    }

    return object;
}

// Compiled code's 'alloc_ref [reuse]': the object made in the block
// 'sable_release_reuse' kept, its count one and the rest whatever was there,
// for the caller to clear; or, given null, a new one.
void *sable_alloc_reusing(void *token, const SableMetadata *type, int64_t size) {
    if (token == NULL) {
        return alloc_object(type, size, false);
    }

    SableObject *object = token;
    object->type = type;
    object->strong = 1;
    object->flags = small_class(size) << SABLE_CLASS_SHIFT;
    if (__builtin_expect(tracking, 0)) {
        memset(object + 1, 0, (size_t)size - sizeof(SableObject));
        track(object, true);
    }

    return object;
}

// ---- Raw memory ----------------------------------------------------------

// RawPtr's and NativeMemory's (lib/Sable.Core/RawPtr.sb): room of any size
// at any power-of-two alignment, from malloc, with the block malloc gave
// recorded just before the room so that it can be given back. Not an object:
// counted apart from objects (count_native, while counting), and freed only
// when the program says so.

// 'zeroed' has the room hold zeros, which a large block has from the system:
// calloc writes none of its pages, and none is resident until it is used.
static void *raw_room(int64_t size, int64_t alignment, bool zeroed) {
    if (size < 0) {
        sable_trap("cannot allocate a negative number of bytes");
    }
    if (alignment <= 0 || (alignment & (alignment - 1)) != 0) {
        sable_trap("an allocation's alignment must be a power of two");
    }
    if (alignment < (int64_t)sizeof(void *)) {
        alignment = (int64_t)sizeof(void *);
    }
    if (size > INT64_MAX - alignment - (int64_t)sizeof(void *)) {
        sable_trap("out of memory");
    }

#if SABLE_ASAN
    // Nothing after the room, which ASan would take for part of it.
    size_t whole = memory_size(alignment + size);
    void *start;
    do {
        start = alloc_aligned((size_t)alignment, whole);
    } while (start == NULL && spare_let_go());
    if (start == NULL) {
        sable_trap("out of memory");
    }

    void *place = (char *)start + alignment;
    ((void **)place)[-1] = start;
    if (zeroed) {
        memset(place, 0, memory_size(size));
    }
    if (__builtin_expect(sable_counting, 0)) {
        count_native(alignment + size);
    }
    return place;
#endif

    char *block;
    do {
        size_t whole = memory_size(size + alignment + (int64_t)sizeof(void *));
        block = zeroed ? calloc(1, whole) : malloc(whole);
    } while (block == NULL && spare_let_go());
    if (block == NULL) {
        sable_trap("out of memory");
    }
    if (__builtin_expect(sable_counting, 0)) {
        count_native(size + alignment + (int64_t)sizeof(void *));
    }

    uintptr_t room = ((uintptr_t)block + sizeof(void *) + (uintptr_t)alignment - 1) & ~((uintptr_t)alignment - 1);
    ((void **)room)[-1] = block;
    return (void *)room;
}

void *sable_raw_alloc(int64_t size, int64_t alignment) {
    return raw_room(size, alignment, false);
}

// The room's address as a number, as every '@builtin' function of Ints gives
// one: a compiler that knows nothing else of it calls it so.
int64_t sable_raw_alloc_zeroed(int64_t size, int64_t alignment) {
    return (int64_t)(uintptr_t)raw_room(size, alignment, true);
}

void sable_raw_free(void *room) {
    if (room != NULL) {
#if SABLE_ASAN
        free_aligned(((void **)room)[-1]);
#else
        free(((void **)room)[-1]);
#endif
    }
}
