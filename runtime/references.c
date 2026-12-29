// The Sable runtime: classes, regions, and unowned and weak references.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Classes ---------------------------------------------------------------

// Whether two records of one name and kind describe values laid out alike: a
// module that two images do not share may be two versions of itself (a plugin
// built again, a struct an entry of a session writes once more), whose types
// of one name are not one type.
static bool laid_out_alike(const SableTypeMetadata *a, const SableTypeMetadata *b) {
    if (a->size != b->size || a->alignment != b->alignment || a->argument_count != b->argument_count
        || ((a->flags ^ b->flags) & (SABLE_TYPE_TRIVIAL | SABLE_TYPE_NONCOPYABLE | SABLE_TYPE_HAS_DEINIT)) != 0) {
        return false;
    }

    // An image whose code reads no fields may have left them out.
    if ((a->flags & b->flags & SABLE_TYPE_FIELDS) == 0) {
        return true;
    }

    if (a->field_count != b->field_count) {
        return false;
    }

    for (int64_t i = 0; i < a->field_count; i++) {
        const SableField *x = &type_fields(a)[i], *y = &type_fields(b)[i];
        if (x->offset != y->offset || x->kind != y->kind
            || (field_type_name(x) != NULL && field_type_name(y) != NULL && strcmp(field_type_name(x), field_type_name(y)) != 0)) {
            return false;
        }
    }

    return true;
}

// Whether a class's metadata, or a superclass's, is another image's record of
// the target: a class of its name. A value type is one by the class of the
// box that holds it, whose record's argument is the value's own type.
SABLE_SLOW static bool class_is_named(const SableMetadata *type, const SableMetadata *target) {
    for (; type != NULL; type = (const SableMetadata *)(const void *)SABLE_AT(type->copy_element)) {
        const SableTypeMetadata *a = SABLE_AT(type->type), *b = SABLE_AT(target->type);
        if (type->size != target->size || SABLE_AT(type->name) == NULL || SABLE_AT(target->name) == NULL || strcmp(SABLE_AT(type->name), SABLE_AT(target->name)) != 0 || a == NULL || b == NULL
            || !laid_out_alike(a, b)) {
            continue;
        }

        const SableTypeMetadata *held = a->argument_count == 1 ? type_argument(a, 0) : NULL;
        const SableTypeMetadata *wanted = b->argument_count == 1 ? type_argument(b, 0) : NULL;
        if (held == wanted || (held != NULL && wanted != NULL && held->kind == wanted->kind && laid_out_alike(held, wanted))) {
            return true;
        }
    }

    return false;
}

// 'x is Dog': whether the metadata is the class's, or a subclass's. A class's
// metadata keeps its superclass's where an array's keeps its element copier.
// Within an image the address is the class; a program of one image asks no
// more. The compiler compares in place, with no call, where the class has no
// subclass and the program can have no other image.
bool sable_class_is(const SableMetadata *type, const SableMetadata *target) {
    for (const SableMetadata *at = type; at != NULL; at = (const SableMetadata *)(const void *)SABLE_AT(at->copy_element)) {
        if (at == target) {
            return true;
        }
    }

    return __builtin_expect(__atomic_load_n(&several_images, __ATOMIC_RELAXED), 0) && class_is_named(type, target);
}

// ---- Regions -------------------------------------------------------------

// A region (docs/02 §2.1): chunks values are bumped into, and the destroys of
// those that hold references, run last first when the region goes.
typedef struct SableChunk {
    struct SableChunk *next;
    size_t used, size;
    _Alignas(16) char bytes[];
} SableChunk;

typedef struct SableCleanup {
    void *value;
    void (*destroy)(void *value);
} SableCleanup;

// With SABLE_CHECK_REGIONS set, a region checks how its memory is used
// (docs/02 §2.1): each value is followed by guard bytes, looked at when the
// value is given back, and what is given back — by a reset, the end of a
// 'region frame = pool' block, or the region's end — is poisoned, so that a
// raw address kept past it reads REGION_POISON rather than the old value.
#define REGION_GUARD_SIZE 16
#define REGION_GUARD 0xFD
#define REGION_POISON 0xDE

// Checking: where a value's guard bytes are, and how big the value is.
typedef struct SableRegionGuard {
    unsigned char *at;
    size_t size;
} SableRegionGuard;

typedef struct SableRegion {
    SableObject header;
    SableChunk *chunk;
    SableCleanup *cleanups;
    int64_t cleanup_count, cleanup_capacity;
    bool checking, ended; // 'ended': the block it was made for has
    int emptying; // how many of region_destroy_from are running
    SableRegionGuard *guards;
    int64_t guard_count, guard_capacity;
    // The newest of the arrays whose elements are in its memory (arrays.c's
    // region arrays), linked newest first: one leaves the list as it goes,
    // and those still held as their memory is given back are moved out.
    struct RegionArray *arrays;
    // 'region frame = pool { … }': the block has a region of its own, which
    // bumps on in the pool's chunk from where the pool was ('base'), and in
    // chunks of its own after it. The pool has no chunk meanwhile, so that an
    // allocation in it, by whatever name or field it is reached, comes to the
    // slow path, which finds it lent and traps: what it allocated would go
    // with the block, and the references into it stay. That costs the fast
    // path nothing.
    struct SableRegion *lent; // to this one, whose block is running; not counted
    struct SableRegion *from; // the pool it was lent by, kept while the block runs
    SableChunk *base;
    size_t base_used;
    struct SableRegion *spare; // the last block's, kept for the next
    // Among those begun in a call whose panics are caught (region_loans).
    struct SableRegion *older_loan, *newer_loan;
    struct SableRegion **loans;
} SableRegion;

// Defined with the arrays (arrays.c): the region arrays still held as their
// memory is given back, moved to the heap; and those of a block that a caught
// panic left, made its pool's.
static void region_arrays_leave(SableRegion *region);
static void region_arrays_give(SableRegion *region, SableRegion *to);

// The blocks' regions begun in the innermost call whose panics are caught
// (sable_panic_catch), newest first: a caught panic runs no block's end, so
// their pools are given back what was lent then. The list is the thread's
// that catches; a block of a task may end on another, hence the lock.
static _Thread_local SableRegion **region_loans;
static SpinLock region_loans_lock;

static void region_loan_note(SableRegion *frame) {
    if (__builtin_expect(region_loans == NULL, 1)) {
        return;
    }

    spin_lock(&region_loans_lock);
    frame->loans = region_loans;
    frame->older_loan = *region_loans;
    frame->newer_loan = NULL;
    if (frame->older_loan != NULL) {
        frame->older_loan->newer_loan = frame;
    }

    *region_loans = frame;
    spin_unlock(&region_loans_lock);
}

static void region_loan_forget(SableRegion *frame) {
    if (__builtin_expect(__atomic_load_n(&frame->loans, __ATOMIC_RELAXED) == NULL, 1)) {
        return;
    }

    spin_lock(&region_loans_lock);
    if (frame->loans != NULL) {
        if (frame->newer_loan != NULL) {
            frame->newer_loan->older_loan = frame->older_loan;
        } else {
            *frame->loans = frame->older_loan;
        }

        if (frame->older_loan != NULL) {
            frame->older_loan->newer_loan = frame->newer_loan;
        }

        __atomic_store_n(&frame->loans, NULL, __ATOMIC_RELAXED);
    }

    spin_unlock(&region_loans_lock);
}

// A chunk of at least 'capacity' bytes, zero: the thread's spare, if it is
// as large — the last region's newest, kept as it went, so that a region
// made and ended each frame bumps into memory already the program's and in
// the cache — else a new one.
static SableChunk *chunk_take(size_t capacity) {
    SableThread *thread = this_thread_get();
    SableChunk *spare = thread == NULL ? NULL : thread->spare_chunk;
    if (spare != NULL && spare->size >= capacity) {
        thread->spare_chunk = NULL;
        return spare;
    }

    SableChunk *fresh = calloc(1, sizeof(SableChunk) + capacity);
    if (fresh == NULL) {
        sable_trap("out of memory");
    }

    fresh->size = capacity;
    return fresh;
}

// The spare's most: a larger chunk goes back to malloc.
#define REGION_SPARE_MOST ((size_t)1 << 20)

// A chunk the region is done with: kept as the thread's spare, zeroed, when
// it is larger than the one kept and not too large; else freed. Checking,
// it is poisoned and freed, so that what kept its address reads the poison.
static void chunk_give_back(SableRegion *region, SableChunk *chunk) {
    SableThread *thread = this_thread_get();
    if (region->checking) {
        memset(chunk->bytes, REGION_POISON, chunk->size);
    } else if (thread != NULL && chunk->size <= REGION_SPARE_MOST
               && (thread->spare_chunk == NULL || thread->spare_chunk->size < chunk->size)) {
        memset(chunk->bytes, 0, chunk->used);
        chunk->used = 0;
        chunk->next = NULL;
        free(thread->spare_chunk);
        thread->spare_chunk = chunk;
        return;
    }

    free(chunk);
}

// Traps unless every guard from 'count' on is as it was put.
static void region_check_guards(SableRegion *region, int64_t count) {
    for (int64_t i = region->guard_count - 1; i >= count; i--) {
        for (int k = 0; k < REGION_GUARD_SIZE; k++) {
            if (region->guards[i].at[k] != REGION_GUARD) {
                char message[160];
                snprintf(message, sizeof message, "a write ran past a value of %lld bytes in a region: the guard bytes after it were overwritten",
                    (long long)region->guards[i].size);
                sable_trap(message);
            }
        }
    }

    region->guard_count = count;
}

// Destroys what was allocated since cleanup 'count', last first. Each is
// taken off the list before its destroy is called: a 'deinit' that runs may
// allocate in the region too, which is destroyed next, and none runs twice.
static void region_destroy_from(SableRegion *region, int64_t count) {
    region->emptying++;
    while (region->cleanup_count > count) {
        SableCleanup last = region->cleanups[--region->cleanup_count];
        last.destroy(last.value);
    }

    region->emptying--;
}

void sable_region_end(void *pointer);

static void sable_region_destroy(void *pointer) {
    SableRegion *region = pointer;
    // A block's, let go of by a frame that never came to the block's end.
    if (region->from != NULL) {
        sable_region_end(region);
    }

    region_destroy_from(region, 0);
    region_arrays_leave(region);
    if (region->checking) {
        region_check_guards(region, 0);
    }

    sable_release(region->spare);
    free(region->cleanups);
    free(region->guards);
    for (SableChunk *chunk = region->chunk; chunk != NULL;) {
        SableChunk *next = chunk->next;
        chunk_give_back(region, chunk);
        chunk = next;
    }
}

static const SableMetadata region_metadata = { sable_region_destroy, "Region", 0, NULL, NULL, sizeof(SableRegion), _Alignof(SableRegion), NULL, NULL };

// Whether SABLE_CHECK_REGIONS is set: -1 until a region asks.
static int region_checking = -1;

void *sable_region_create(void) {
    SableRegion *region = sable_alloc(&region_metadata, (int64_t)sizeof(SableRegion));
    int checking = __atomic_load_n(&region_checking, __ATOMIC_RELAXED);
    if (checking < 0) {
        checking = check_asked("SABLE_CHECK_REGIONS");
        __atomic_store_n(&region_checking, checking, __ATOMIC_RELAXED);
    }

    region->checking = checking != 0;
    return region;
}

// Traps where the region is lent to a block's, or was a block's that ended:
// at 'site', the place in the source, which the caller gives as an argument
// since a thread's variable written at each allocation would cost more.
static void region_check_open(const SableRegion *region, const char *site) {
    if (region->lent != NULL) {
        sable_trap_at("a region is used while a block has it lent ('region frame = pool'): allocate through the block's region, whose allocations end with the block", site);
    }

    if (region->ended) {
        sable_trap_at("a region is used after the block it was made for ended", site);
    }
}

// Room for a value of 'size' bytes, aligned to 16; with a destroy, it is
// destroyed when the region goes. The memory is zero: empty, until stored.
void *sable_region_alloc(void *pointer, int64_t size, void (*destroy)(void *value), const char *site) {
    SableRegion *region = pointer;
    size_t rounded = ((size_t)size + (region->checking ? REGION_GUARD_SIZE : 0) + 15) & ~(size_t)15;
    SableChunk *chunk = region->chunk;
    if (chunk == NULL || chunk->used + rounded > chunk->size) {
        region_check_open(region, site);
        // Twice the value at least: what grows where it is (a region
        // array's elements, arrays.c) then has room to, once.
        size_t capacity = chunk == NULL ? 4096 : chunk->size * 2;
        if (capacity < rounded * 2) {
            capacity = rounded * 2;
        }

        SableChunk *fresh = chunk_take(capacity);
        fresh->next = chunk;
        region->chunk = chunk = fresh;
    }

    void *value = chunk->bytes + chunk->used;
    chunk->used += rounded;
    if (region->checking) {
        // Poisoned when it was last given back: zero again, then the guard.
        unsigned char *guard = (unsigned char *)value + size;
        memset(value, 0, rounded);
        memset(guard, REGION_GUARD, REGION_GUARD_SIZE);
        if (region->guard_count == region->guard_capacity) {
            region->guard_capacity = region->guard_capacity == 0 ? 16 : region->guard_capacity * 2;
            region->guards = realloc(region->guards, (size_t)region->guard_capacity * sizeof(SableRegionGuard));
            if (region->guards == NULL) {
                sable_trap("out of memory");
            }
        }

        region->guards[region->guard_count++] = (SableRegionGuard){ guard, (size_t)size };
    }

    if (destroy != NULL) {
        if (region->cleanup_count == region->cleanup_capacity) {
            region->cleanup_capacity = region->cleanup_capacity == 0 ? 16 : region->cleanup_capacity * 2;
            region->cleanups = realloc(region->cleanups, (size_t)region->cleanup_capacity * sizeof(SableCleanup));
            if (region->cleanups == NULL) {
                sable_trap("out of memory");
            }
        }

        region->cleanups[region->cleanup_count++] = (SableCleanup){ value, destroy };
    }

    return value;
}

// Destroys what was allocated in it, last first, moves the arrays still held
// out of its memory, and frees its chunks but 'chunk' and those before that,
// bumping back to 'used' in it. Checking, the guards are looked at first, and
// what is given back is poisoned rather than zeroed.
static void region_back_to(SableRegion *region, SableChunk *chunk, size_t used) {
    region_destroy_from(region, 0);
    region_arrays_leave(region);
    if (region->checking) {
        region_check_guards(region, 0);
    }

    while (region->chunk != chunk) {
        SableChunk *next = region->chunk->next;
        chunk_give_back(region, region->chunk);
        region->chunk = next;
    }

    if (chunk != NULL) {
        memset(chunk->bytes + used, region->checking ? REGION_POISON : 0, chunk->used - used);
        chunk->used = used;
    }
}

// 'arena.reset()': everything in it destroyed; the newest chunk kept, empty,
// for what comes next — a frame's worth of churn in one store. A block's
// region goes back to where the block began.
void sable_region_reset(void *pointer, const char *site) {
    SableRegion *region = pointer;
    region_check_open(region, site);
    if (region->emptying > 0) {
        sable_trap("a region is reset by a 'deinit' of what is in it, run as that is destroyed");
    }

    // First, as a 'deinit' may allocate, and begin a chunk.
    region_destroy_from(region, 0);
    SableChunk *newest = region->chunk;
    region_back_to(region, newest, newest == region->base ? region->base_used : 0);
    if (newest != region->base) {
        for (SableChunk *older = newest->next; older != region->base;) {
            SableChunk *next = older->next;
            chunk_give_back(region, older);
            older = next;
        }

        newest->next = region->base;
    }

    // The pool's own chunk, before a newer one that is kept.
    if (region->base != NULL && newest != region->base) {
        SableChunk *base = region->base;
        memset(base->bytes + region->base_used, region->checking ? REGION_POISON : 0, base->used - region->base_used);
        base->used = region->base_used;
    }
}

// 'region frame = pool': the region the block allocates in, the pool lent to
// it until 'sable_region_end'.
void *sable_region_lend(void *pointer, const char *site) {
    SableRegion *region = pointer;
    region_check_open(region, site);
    SableRegion *frame = region->spare;
    region->spare = NULL;
    if (frame != NULL && strong_count(&frame->header) != 1) {
        // Kept past its block by something, for which it has ended.
        sable_release(frame);
        frame = NULL;
    }

    if (frame == NULL) {
        frame = sable_region_create();
    }

    frame->ended = false;
    sable_retain(region);
    frame->from = region;
    frame->chunk = frame->base = region->chunk;
    frame->base_used = region->chunk == NULL ? 0 : region->chunk->used;
    region->chunk = NULL;
    region->lent = frame;
    region_loan_note(frame);
    return frame;
}

// The frame's memory and its pool are apart again: what the pool is given to
// go on in is 'chunk'.
static void region_part(SableRegion *frame, SableChunk *chunk) {
    SableRegion *region = frame->from;
    region_loan_forget(frame);
    frame->from = NULL;
    frame->chunk = frame->base = NULL;
    frame->base_used = 0;
    frame->ended = true;
    region->chunk = chunk;
    region->lent = NULL;
}

// The end of a 'region frame = pool' block: what it allocated is destroyed,
// its memory given back, and the pool is where it was.
void sable_region_end(void *pointer) {
    SableRegion *frame = pointer;
    if (frame->from == NULL) {
        return;
    }

    // One in it that never came to its end.
    if (frame->lent != NULL) {
        sable_region_end(frame->lent);
    }

    SableRegion *region = frame->from;
    region_back_to(frame, frame->base, frame->base_used);
    region_part(frame, frame->base);
    // Once nothing but the block's variable holds it.
    if (region->spare == NULL && strong_count(&frame->header) == 1) {
        sable_retain(frame);
        region->spare = frame;
    }

    sable_release(region);
}

// A call whose panics are caught returned, or was left by one ('caught'):
// the pools lent in it are the program's again, with what the blocks put in
// them, which is leaked as all that the frames dropped held is. 'loans' is
// the call's list, 'outer' the one around it.
static void region_loans_close(SableRegion **loans, SableRegion **outer, bool caught) {
    region_loans = outer;
    while (*loans != NULL) {
        SableRegion *frame = *loans;
        if (!caught) {
            region_loan_forget(frame);
            continue;
        }

        SableRegion *region = frame->from;
        region_arrays_give(frame, region);
        region_part(frame, frame->chunk);
        frame->cleanup_count = 0;
        frame->guard_count = 0;
        sable_release(region);
    }
}

// ---- Unowned references --------------------------------------------------

// An object's flags have room for a million unowned references, near enough,
// and a tree whose every node names its root has more (#1810). Where half of
// that room is taken, UNOWNED_MOVED of the count is moved to a record in a
// list, under a lock, and SABLE_UNOWNED_SPILLED says that there is one; where
// little of what the flags have is left, as much is moved back. The flags
// themselves are thus never near their end or zero while there is a record,
// however many threads are between reading them and counting, and an object
// of few references asks for neither the list nor the lock.
enum { UNOWNED_MOVED = 1 << 18, UNOWNED_FEW = 1 << 17 };

typedef struct UnownedSpill {
    struct UnownedSpill *next;
    SableObject *object;
    uint64_t count; // of UNOWNED_MOVED each
} UnownedSpill;

static UnownedSpill *unowned_spills;
static _Alignas(128) SpinLock unowned_spills_lock;

// How much of the unowned count the flags have.
static inline uint32_t unowned_here(uint32_t flags) {
    return (flags & ~SABLE_UNOWNED_SPILLED) >> SABLE_UNOWNED_SHIFT;
}

static UnownedSpill **unowned_spill_of(const SableObject *object) {
    UnownedSpill **at = &unowned_spills;
    while (*at != NULL && (*at)->object != object) {
        at = &(*at)->next;
    }

    return at;
}

// Before one more is counted: room made for it in the flags.
SABLE_SLOW static void unowned_spill(SableObject *object) {
    spin_lock(&unowned_spills_lock);
    uint32_t flags = object_flags(object);
    if (flags & SABLE_UNOWNED_MANY) {
        UnownedSpill **at = unowned_spill_of(object);
        if (*at == NULL) {
            UnownedSpill *made = malloc(sizeof *made);
            if (made == NULL) {
                spin_unlock(&unowned_spills_lock);
                no_memory();
            }

            *made = (UnownedSpill){ .object = object };
            *at = made;
        }

        (*at)->count++;
        while (!__atomic_compare_exchange_n(&object->flags, &flags, (flags - UNOWNED_MOVED * SABLE_UNOWNED_ONE) | SABLE_UNOWNED_SPILLED, true,
                                            __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
        }
    }

    spin_unlock(&unowned_spills_lock);
}

// Before one is let go of: some of those in the record moved back, where the
// flags have few. The caller's own reference is among them all, so the object
// is there.
SABLE_SLOW static void unowned_unspill(SableObject *object) {
    spin_lock(&unowned_spills_lock);
    uint32_t flags = object_flags(object);
    if ((flags & SABLE_UNOWNED_SPILLED) && unowned_here(flags) < UNOWNED_FEW) {
        UnownedSpill **at = unowned_spill_of(object), *spill = *at;
        uint32_t left = SABLE_UNOWNED_SPILLED;
        if (--spill->count == 0) {
            left = 0;
            *at = spill->next;
            free(spill);
        }

        while (!__atomic_compare_exchange_n(&object->flags, &flags, ((flags & ~SABLE_UNOWNED_SPILLED) + UNOWNED_MOVED * SABLE_UNOWNED_ONE) | left, true,
                                            __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
        }
    }

    spin_unlock(&unowned_spills_lock);
}

void sable_unowned_retain(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL) {
        return;
    }

    uint32_t flags = object_flags(object);
    if (__builtin_expect(flags & (SABLE_IMMORTAL | SABLE_UNOWNED_MANY), 0)) {
        if (flags & SABLE_IMMORTAL) {
            return;
        }

        unowned_spill(object);
    }

    __atomic_fetch_add(&object->flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
}

void sable_unowned_release(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL) {
        return;
    }

    uint32_t before = object_flags(object);
    if (__builtin_expect(before & (SABLE_IMMORTAL | SABLE_UNOWNED_SPILLED), 0)) {
        if (before & SABLE_IMMORTAL) {
            return;
        }

        if (unowned_here(before) < UNOWNED_FEW) {
            unowned_unspill(object);
        }
    }

    uint32_t flags = __atomic_sub_fetch(&object->flags, SABLE_UNOWNED_ONE, __ATOMIC_ACQ_REL);
    if ((flags >> SABLE_UNOWNED_SHIFT) == 0 && (flags & SABLE_DEINITED)) {
        SableThread *thread = current_thread();
        object_gone_on(thread, object);
        object_free(thread, object);
    }
}

_Noreturn SABLE_SLOW static void unowned_gone(uint32_t strong) {
    count_not_too_many(strong);
    trap_here("read an unowned reference to an object that is gone");
}

// Reading an unowned reference: the object, retained — or a trap, if it is
// gone: deinited, waiting with its count zero to be (memory.c's
// release_defer), or in its deinit, which nothing may keep it past. Another
// thread may be letting go of a shared one meanwhile: the check and the
// retain are one step (#1982).
void sable_unowned_load(void *pointer) {
    SableObject *object = pointer;
    uint32_t flags = object_flags(object);
    if (flags & SABLE_IMMORTAL) {
        return;
    }

    uint32_t strong = __atomic_load_n(&object->strong, __ATOMIC_RELAXED);
    if (__builtin_expect(!count_alive(strong), 0)) {
        unowned_gone(strong);
    }

    if (flags & SABLE_SHARED) {
        while (!__atomic_compare_exchange_n(&object->strong, &strong, strong + 1, true, __ATOMIC_RELAXED, __ATOMIC_RELAXED)) {
            if (!count_alive(strong)) {
                unowned_gone(strong);
            }
        }
    } else {
        object->strong = strong + 1;
    }

    count_retain();
}

// ---- Weak references -------------------------------------------------------

// A weak reference points to its object's entry, not the object: the entry
// outlives the object, and says it is gone. It is freed with the last weak
// reference. Entries are found by object in an open-addressed table, which
// only objects that are alive and have weak references are in.
//
// There are several such tables, each under a lock of its own and on cache
// lines of its own, an object's entry in the one its address gives: threads
// that read weak references to different objects (the compiler's passes, every
// instruction of which refers to its block) would else all wait for one lock.
// An entry keeps which table is its, as it outlives its object: whatever
// is done to the two is done under that table's lock.
//
// A table's size follows how many are in it, not how many ever were (#957):
//
// - An entry taken out leaves a mark, SIDE_GONE, where a search for another
//   may have to go past it, and none where the next place is free. Moving the
//   entries after it back would leave none ever, but reads each of those
//   entries for its object, which costs a last release more than the marks do.
// - Half of the places at most are taken or marked. Where one more would pass
//   that, the table is built again without the marks: twice as large where
//   more than three eighths of its places have entries, else as large as it was.
//   Where fewer than a sixteenth have, as one is taken out, it is built a
//   quarter as large, its memory given back.
// - Between two times it is built, at least an eighth of its places are taken or
//   freed, so that a count that goes up and down around a limit does not have
//   it built over and over.
// - Building is the longest a lock is held, and longest where it is built
//   twice as large, as it ever was: else it has fewer entries to place and
//   fewer places to clear.
// - The least is kept for good, 64 places a table: a program with few such
//   objects, or with one at a time, asks for no table again.
enum { SIDE_TABLES = 64, SIDE_LEAST = 64 };

typedef struct SableWeakEntry {
    SableObject *object;
    uint32_t count;
    uint32_t side; // in 'side_tables'; never changed, so read without the lock
} SableWeakEntry;

typedef struct SideTable {
    _Alignas(128) SpinLock lock;
    SableWeakEntry **entries;
    size_t capacity;    // how many places: a power of two, or none yet
    size_t count, used; // those with an entry; those with an entry or a mark
} SideTable;

static SideTable side_tables[SIDE_TABLES];

#define SIDE_GONE ((SableWeakEntry *)1)

static uint64_t side_hash(const SableObject *object) {
    uint64_t key = (uintptr_t)object;
    key ^= key >> 33;
    key *= 0xff51afd7ed558ccdULL;
    key ^= key >> 33;
    return key;
}

static SideTable *side_of(const SableObject *object) {
    return &side_tables[side_hash(object) >> 58];
}

// The object's entry's place, or NULL where it has none.
static SableWeakEntry **side_find(const SideTable *side, const SableObject *object) {
    for (size_t i = (size_t)side_hash(object);; i++) {
        i &= side->capacity - 1;
        SableWeakEntry *entry = side->entries[i];
        if (entry == NULL) {
            return NULL;
        }

        if (entry != SIDE_GONE && entry->object == object) {
            return &side->entries[i];
        }
    }
}

// An entry into the table, which has room for it and none of its object.
static void side_place(SideTable *side, SableWeakEntry *entry) {
    size_t i = (size_t)side_hash(entry->object) & (side->capacity - 1);
    while (side->entries[i] != NULL && side->entries[i] != SIDE_GONE) {
        i = (i + 1) & (side->capacity - 1);
    }

    side->used += side->entries[i] == NULL;
    side->count++;
    side->entries[i] = entry;
}

// The table built again with so many places and no marks: false, and as it
// was, where there is no memory for them.
static bool side_build(SideTable *side, size_t capacity) {
    SableWeakEntry **old = side->entries;
    size_t old_capacity = side->capacity;
    SableWeakEntry **entries = calloc(capacity, sizeof *entries);
    if (entries == NULL) {
        return false;
    }

    side->entries = entries;
    side->capacity = capacity;
    side->count = side->used = 0;
    for (size_t i = 0; i < old_capacity; i++) {
        if (old[i] != NULL && old[i] != SIDE_GONE) {
            side_place(side, old[i]);
        }
    }

    free(old);
    return true;
}

// Room for one more: false where there is no memory for it.
static inline bool side_make_room(SideTable *side) {
    if ((side->used + 1) * 2 <= side->capacity) {
        return true;
    }

    size_t capacity = side->capacity == 0 ? SIDE_LEAST : side->capacity;
    return side_build(side, side->count > capacity / 8 * 3 ? capacity * 2 : capacity);
}

// The entry at the place taken out: its object is gone, or its last weak
// reference.
static void side_remove(SideTable *side, SableWeakEntry **slot) {
    size_t mask = side->capacity - 1;
    size_t i = (size_t)(slot - side->entries);
    side->entries[i] = SIDE_GONE;
    side->count--;
    if (side->entries[(i + 1) & mask] == NULL) {
        // No search goes past it, nor past the marks before it.
        for (; side->entries[i] == SIDE_GONE; i = (i - 1) & mask) {
            side->entries[i] = NULL;
            side->used--;
        }
    }

    if (side->count < side->capacity / 16 && side->capacity > SIDE_LEAST) {
        side_build(side, side->capacity / 4 > SIDE_LEAST ? side->capacity / 4 : SIDE_LEAST); // or it stays as large as it is
    }
}

// For Sable.Concurrency's tests, which find it by its name: how many objects
// are in the tables, and, in 'places', how many there is room for.
int64_t sable_weak_tables(int64_t *places) {
    int64_t count = 0;
    *places = 0;
    for (int i = 0; i < SIDE_TABLES; i++) {
        spin_lock(&side_tables[i].lock);
        count += (int64_t)side_tables[i].count;
        *places += (int64_t)side_tables[i].capacity;
        spin_unlock(&side_tables[i].lock);
    }

    return count;
}

// A trap may be caught (Task.catchingPanic), so the lock is let go of first.
_Noreturn static void side_trap(SideTable *side, const char *message) {
    spin_unlock(&side->lock);
    sable_trap(message);
}

static void weak_count_up(SideTable *side, SableWeakEntry *entry) {
    if (__builtin_expect(entry->count == UINT32_MAX, 0)) {
        side_trap(side, "too many weak references to one object");
    }

    entry->count++;
}

// The entry for an object, retained: made, and the object marked, the first time.
// A weak reference may be read on any thread — whoever holds it, an object
// or a closure another task reaches — so the object it names is shared
// from the first, while only the thread making it holds it, and counted
// atomically from then on: a load through it on another thread never races
// a plain count.
void sable_share(void *pointer);

void *sable_weak_entry(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL) {
        return NULL;
    }

    if (!(object_flags(object) & SABLE_HAS_SIDE)) {
        sable_share(object);
    }

    SideTable *side = side_of(object);
    spin_lock(&side->lock);
    SableWeakEntry *entry;
    if (object_flags(object) & SABLE_HAS_SIDE) {
        entry = *side_find(side, object);
    } else {
        if (!side_make_room(side)) {
            side_trap(side, "out of memory");
        }

        entry = malloc(sizeof *entry);
        if (entry == NULL) {
            side_trap(side, "out of memory");
        }

        entry->object = object;
        entry->count = 0;
        entry->side = (uint32_t)(side - side_tables);
        side_place(side, entry);
        flags_set(object, SABLE_HAS_SIDE);
    }

    weak_count_up(side, entry);
    spin_unlock(&side->lock);
    return entry;
}

void sable_weak_retain(void *pointer) {
    SableWeakEntry *entry = pointer;
    if (entry != NULL) {
        SideTable *side = &side_tables[entry->side];
        spin_lock(&side->lock);
        weak_count_up(side, entry);
        spin_unlock(&side->lock);
    }
}

void sable_weak_release(void *pointer) {
    SableWeakEntry *entry = pointer;
    if (entry == NULL) {
        return;
    }

    SideTable *side = &side_tables[entry->side];
    spin_lock(&side->lock);
    if (--entry->count > 0) {
        spin_unlock(&side->lock);
        return;
    }

    if (entry->object != NULL) {
        side_remove(side, side_find(side, entry->object));
        // The last this thread has to do with the object: another that lets go
        // of it sees that it has none (release_freed's load), and frees it.
        __atomic_fetch_and(&entry->object->flags, ~(uint32_t)SABLE_HAS_SIDE, __ATOMIC_RELEASE);
    }

    spin_unlock(&side->lock);
    free(entry);
}

// Reading a weak reference: its object, retained, or null once it is gone.
// Another thread may be releasing it at the same time: a count that has
// reached zero is never raised again, and the dying object is taken out of
// its entry, under the same lock, before its deinit runs. An entry made in
// the deinit reads as none too, by the count (SABLE_DYING_COUNT).
void *sable_weak_load(void *pointer) {
    SableWeakEntry *entry = pointer;
    if (entry == NULL) {
        return NULL;
    }

    SideTable *side = &side_tables[entry->side];
    spin_lock(&side->lock);
    SableObject *object = entry->object;
    // An immortal object's count is never touched, and never goes.
    bool counted = object != NULL && !(object_flags(object) & SABLE_IMMORTAL);
    uint32_t gone = 0;
    if (counted) {
        uint32_t strong = __atomic_load_n(&object->strong, __ATOMIC_RELAXED);
        do {
            if (!count_alive(strong)) {
                gone = strong;
                object = NULL;
                break;
            }
        } while (!__atomic_compare_exchange_n(&object->strong, &strong, strong + 1, true, __ATOMIC_RELAXED, __ATOMIC_RELAXED));
    }

    spin_unlock(&side->lock);
    if (__builtin_expect(gone != 0, 0)) {
        count_not_too_many(gone);
    }

    if (counted && object != NULL) {
        count_retain();
    }

    return object;
}

// The object is dying: its weak references now read as none. The last of them
// may have gone since the caller saw that it has any, and its entry with it.
// Few objects have any, so it is kept out of the last release (memory.c).
__attribute__((noinline)) static void sable_weak_object_died(SableObject *object) {
    SideTable *side = side_of(object);
    spin_lock(&side->lock);
    SableWeakEntry **slot = side_find(side, object);
    if (slot != NULL) {
        (*slot)->object = NULL;
        side_remove(side, slot);
    }

    flags_clear(object, SABLE_HAS_SIDE);
    spin_unlock(&side->lock);
}
