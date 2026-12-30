// The Sable runtime: exclusivity — the dynamic checks of exclusive access.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Exclusivity -----------------------------------------------------------

// The accesses in progress to storage more than one part of the program can
// reach — a global, a field of an object (docs/02 §2.3): an inout or ref
// argument's, for the length of its call. Another access to storage that
// overlaps one in progress, either of them a change, is a trap: one that
// begins (a second inout argument), or a plain read or write as it happens
// (a function given '&counter' that reads 'counter'). Storage is a range of
// bytes, so a struct and a field inside it overlap. Kept in checked builds
// only; the compiler proves what it can without them.
//
// The compiled code checks the count itself before a plain read or write,
// and calls in only when an access is in progress: most of the time none
// is. Accesses nest with calls, so the list stays short.
typedef struct SableAccess {
    char *storage;
    int64_t size;
    int32_t modify;
} SableAccess;

// A task's accesses, while it does not run; and a thread's own, while it
// runs a task. Empty for most.
typedef struct SableAccesses {
    SableAccess *list;
    int64_t count, capacity;
} SableAccesses;

// Those of what the thread runs now: a task's are its own, and go with it as
// it waits with one in progress — an async function's inout argument — and
// another thread goes on with it (tasks.c's step). One thread-local, whose
// address the compiled code asks for once a call and passes to each of
// these: on macOS a thread-local is found by a call (_tlv_get_addr), which,
// made for every access and every check, cost more than the checks (#346).
static _Thread_local SableAccesses sable_access_state;

// Where they are, for the compiled code: asked once a call.
SableAccesses *sable_access_state_here(void) {
    return &sable_access_state;
}

// The thread's accesses swapped for others.
static inline void accesses_swap(SableAccesses *other) {
    SableAccesses here = sable_access_state;
    sable_access_state = *other;
    *other = here;
}

// The accesses of a task run in the middle of other code (executors.c) put
// after that code's, which stay in progress: what it does then is checked
// against both. A thread's list ends an access by the last of its storage, so
// the code's stay where they are, before the task's.
static inline void accesses_join(SableAccesses *other) {
    if (other->count == 0) {
        return;
    }

    SableAccesses *state = &sable_access_state;
    int64_t count = state->count + other->count;
    if (count > state->capacity) {
        state->capacity = count * 2;
        state->list = realloc(state->list, (size_t)state->capacity * sizeof(SableAccess));
        if (state->list == NULL) {
            sable_trap("out of memory");
        }
    }

    memcpy(state->list + state->count, other->list, (size_t)other->count * sizeof(SableAccess));
    state->count = count;
    other->count = 0;
}

// And taken from it as the task waits, or finishes: those after the first 'around'.
static inline void accesses_part(SableAccesses *other, int64_t around) {
    SableAccesses *state = &sable_access_state;
    int64_t count = state->count - around;
    if (count <= 0) {
        return;
    }

    if (count > other->capacity) {
        other->capacity = count * 2;
        other->list = realloc(other->list, (size_t)other->capacity * sizeof(SableAccess));
        if (other->list == NULL) {
            sable_trap("out of memory");
        }
    }

    memcpy(other->list, state->list + around, (size_t)count * sizeof(SableAccess));
    other->count = count;
    state->count = around;
}

// A storage of no bytes is where the one after it is, and overlaps only
// another of none at the same place: a '@noncopy' value of an empty struct,
// lent and replaced.
static bool overlaps(const SableAccess *access, const char *storage, int64_t size) {
    if (size <= 0 || access->size <= 0) {
        return size <= 0 && access->size <= 0 && storage == access->storage;
    }

    return storage < access->storage + access->size && access->storage < storage + size;
}

_Noreturn void sable_trap_at(const char *message, const char *site); // traps.c

// 'site' is where in the source the access is, for the trap.
static inline void access_check(const SableAccesses *state, void *storage, int64_t size, int32_t modify, const char *site) {
    for (int64_t i = 0; i < state->count; i++) {
        if ((modify || (state->list[i].modify & 1) != 0) && overlaps(&state->list[i], storage, size)) {
            sable_trap_at("overlapping accesses to the same storage", site);
        }
    }
}

// A plain read ('modify' 0) or write of the storage, now. 'state' is the
// running thread's sable_access_state, as each of these is given it.
void sable_access_check(SableAccesses *state, void *storage, int64_t size, int32_t modify, const char *site) {
    access_check(state, storage, size, modify, site);
}

// Two places one call is given, one of them to change: a trap where they
// overlap, in every build (SharedStorage.apart).
void sable_storage_apart(void *first, int64_t first_size, void *second, int64_t second_size, const char *site) {
    SableAccess access = { first, first_size, 1 };
    if (overlaps(&access, second, second_size)) {
        sable_trap_at("overlapping accesses to the same storage", site);
    }
}

void sable_access_begin(SableAccesses *state, void *storage, int64_t size, int32_t modify, const char *site) {
    access_check(state, storage, size, modify, site);
    if (state->count == state->capacity) {
        state->capacity = state->capacity < 16 ? 16 : state->capacity * 2;
        state->list = realloc(state->list, (size_t)state->capacity * sizeof(SableAccess));
        if (state->list == NULL) {
            sable_trap("out of memory");
        }
    }

    state->list[state->count++] = (SableAccess){ storage, size, modify };
}

void sable_access_end(SableAccesses *state, void *storage) {
    for (int64_t i = state->count - 1; i >= 0; i--) {
        if (state->list[i].storage == storage) {
            state->list[i] = state->list[--state->count];
            return;
        }
    }
}

// ---- Loans over a wait -------------------------------------------------------

// A value that cannot be copied is lent where it is (docs/02 §2.3), and what
// would put another there meanwhile traps. While the task that is lent it
// waits, that may be another task, on any thread, whose own accesses say
// nothing of it: so a loan over a wait is noted for all of them, too, by the
// blocks of 64 bytes it is in. A place that may hold such a value is looked
// up before it is changed, no other; and with no such loan in the program,
// as mostly, that is one load.
#define LOAN_BLOCK 6
#define LOAN_BUCKETS 1024

// Beside 'modify' in the task's own list: noted here as well.
#define ACCESS_LOAN 2

typedef struct SableLoan {
    struct SableLoan *next;
    char *storage;
    int64_t size;
    int32_t modify;
} SableLoan;

typedef struct SableLoans {
    SpinLock lock;
    SableLoan *first;
    SableLoan *spare; // done with, for the next: as many as there were at once
} SableLoans;

static SableLoans loans[LOAN_BUCKETS];
static int64_t loans_open;

static inline SableLoans *loans_of(uintptr_t block) {
    return &loans[(block ^ (block >> 10)) % LOAN_BUCKETS];
}

static inline uintptr_t loan_first(const char *storage) {
    return (uintptr_t)storage >> LOAN_BLOCK;
}

static inline uintptr_t loan_last(const char *storage, int64_t size) {
    return ((uintptr_t)storage + (uintptr_t)(size > 0 ? size - 1 : 0)) >> LOAN_BLOCK;
}

static void loans_look(const char *storage, int64_t size, int32_t modify, const char *site) {
    if (__atomic_load_n(&loans_open, __ATOMIC_ACQUIRE) == 0) {
        return;
    }

    uintptr_t last = loan_last(storage, size);
    for (uintptr_t block = loan_first(storage); block <= last; block++) {
        SableLoans *bucket = loans_of(block);
        bool found = false;
        spin_lock(&bucket->lock);
        for (SableLoan *loan = bucket->first; loan != NULL && !found; loan = loan->next) {
            SableAccess lent = { loan->storage, loan->size, loan->modify };
            found = (modify || loan->modify) && overlaps(&lent, storage, size);
        }

        spin_unlock(&bucket->lock);
        if (found) {
            sable_trap_at("overlapping accesses to the same storage", site);
        }
    }
}

// Before a change of a place that may hold a value that cannot be copied.
void sable_loans_check(void *storage, int64_t size, const char *site) {
    loans_look(storage, size, 1, site);
}

void sable_loan_begin(SableAccesses *state, void *storage, int64_t size, int32_t modify, const char *site) {
    loans_look(storage, size, modify, site);
    sable_access_begin(state, storage, size, modify, site);
    state->list[state->count - 1].modify |= ACCESS_LOAN;
    uintptr_t last = loan_last(storage, size);
    for (uintptr_t block = loan_first(storage); block <= last; block++) {
        SableLoans *bucket = loans_of(block);
        spin_lock(&bucket->lock);
        SableLoan *loan = bucket->spare;
        if (loan != NULL) {
            bucket->spare = loan->next;
        } else {
            loan = malloc(sizeof(SableLoan));
            if (loan == NULL) {
                sable_trap("out of memory");
            }
        }

        *loan = (SableLoan){ bucket->first, storage, size, modify };
        bucket->first = loan;
        spin_unlock(&bucket->lock);
    }

    __atomic_add_fetch(&loans_open, 1, __ATOMIC_RELEASE);
}

static void loan_forget(const SableAccess *access) {
    uintptr_t last = loan_last(access->storage, access->size);
    for (uintptr_t block = loan_first(access->storage); block <= last; block++) {
        SableLoans *bucket = loans_of(block);
        spin_lock(&bucket->lock);
        for (SableLoan **at = &bucket->first; *at != NULL; at = &(*at)->next) {
            SableLoan *loan = *at;
            if (loan->storage == access->storage && loan->size == access->size && loan->modify == (access->modify & 1)) {
                *at = loan->next;
                loan->next = bucket->spare;
                bucket->spare = loan;
                break;
            }
        }

        spin_unlock(&bucket->lock);
    }

    __atomic_sub_fetch(&loans_open, 1, __ATOMIC_RELEASE);
}

void sable_loan_end(SableAccesses *state, void *storage) {
    for (int64_t i = state->count - 1; i >= 0; i--) {
        if (state->list[i].storage == storage && (state->list[i].modify & ACCESS_LOAN) != 0) {
            loan_forget(&state->list[i]);
            state->list[i] = state->list[--state->count];
            return;
        }
    }
}

// The loans after the first 'kept' of the accesses, which go with no one to
// end them: those a caught panic dropped (io.c), and those of a task that
// is gone (tasks.c).
static void loans_drop(const SableAccesses *state, int64_t kept) {
    for (int64_t i = kept; i < state->count; i++) {
        if ((state->list[i].modify & ACCESS_LOAN) != 0) {
            loan_forget(&state->list[i]);
        }
    }
}
