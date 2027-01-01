// The Sable runtime: leaks — which objects are alive, for SABLE_CHECK_LEAKS
// and for a watch of the heap (Sable.Diagnostics' Heap).
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Leaks -----------------------------------------------------------------

// With SABLE_CHECK_LEAKS set — to anything but '0', which is as unset: what
// a test that leaks by design asks, as a caught panic does — every live
// object is kept in a set, so that a program ending with objects alive can say which (docs/02 §2.2): how many
// of each type, and the reference cycles among them — under ARC the usual
// reason an object outlives the program. The walk follows each object's
// strong references through its metadata's visitor, which the compiler
// writes per class and per array element type; weak and unowned
// references keep nothing alive, and are not followed.
//
// A watch (sable_heap_watch) keeps a set of its own, of the objects made
// while it is open, so that the program can ask which of them outlived what
// it watched, and the cycles among those (sable_heap_report): a test's
// "this leaks nothing". Watches nest; each sees what was made since it
// opened. Every object is numbered as it is made, which orders a report:
// a cycle is written from the object made first, and the reference back to
// that object is the one suggested to be weak.

// Open addressing, by address; a removed object leaves a tombstone, and the
// set is built again as large as those in it ask for, as the weak references'
// tables are (references.c). Every thread makes and frees objects, so the sets
// are taken under a lock.
typedef struct ObjectSet {
    SableObject **slots;
    uint64_t *serials; // the number each was made with; in birth_set, the address of its frames
    size_t capacity, count, used; // 'used' counts the tombstones too
} ObjectSet;

static SpinLock tracked_lock;

// Who asks for retains, releases and bytes to be counted: the program or its
// run (SABLE_STATS, a benchmark's memory pass), and a tool that looks at it
// (diagnostics.c), for a while.
static bool counting_own, counting_lent;
static ObjectSet leak_set, watch_set, birth_set;
static uint64_t births;
#define TRACKED_GONE ((SableObject *)1)

// The watches open: what each is asked for by, the number of the last object
// made before it opened, and whether it wants to know where each object was
// made; and how many of them do.
typedef struct HeapWatch {
    int64_t number;
    uint64_t start;
    bool wants_births;
} HeapWatch;

enum { WATCHES_MOST = 16, WATCH_KINDS = 4 };
static HeapWatch watches[WATCHES_MOST];
static int64_t watch_depth, watch_births;

// Where each object was made, when asked (SABLE_CHECK_LEAKS=backtraces, or
// a watch's 'backtraces'): the return addresses of the calls that made it,
// in birth_set, a malloc'd count and then the frames. It costs a backtrace
// for every object, and is for finding where a leak's objects come from.
enum { BIRTH_FRAMES = 24 };
static bool births_checked;

static size_t pointer_slot(const void *pointer, size_t capacity) {
    uint64_t h = (uintptr_t)pointer;
    h ^= h >> 33;
    h *= 0xff51afd7ed558ccdULL;
    h ^= h >> 33;
    return (size_t)h & (capacity - 1);
}

enum { SET_LEAST = 1024 };

// An object into the set, which has room for it.
static void set_place(ObjectSet *set, SableObject *object, uint64_t serial) {
    size_t i = pointer_slot(object, set->capacity);
    while (set->slots[i] != NULL && set->slots[i] != TRACKED_GONE) {
        i = (i + 1) & (set->capacity - 1);
    }

    set->used += set->slots[i] == NULL;
    set->count++;
    set->slots[i] = object;
    set->serials[i] = serial;
}

// The set built again with so many places and no tombstones: false, and as it
// was, where there is no memory for them.
static bool set_build(ObjectSet *set, size_t capacity) {
    ObjectSet built = { .slots = calloc(capacity, sizeof(SableObject *)), .serials = calloc(capacity, sizeof(uint64_t)), .capacity = capacity };
    if (built.slots == NULL || built.serials == NULL) {
        free(built.slots);
        free(built.serials);
        return false;
    }

    for (size_t i = 0; i < set->capacity; i++) {
        if (set->slots[i] != NULL && set->slots[i] != TRACKED_GONE) {
            set_place(&built, set->slots[i], set->serials[i]);
        }
    }

    free(set->slots);
    free(set->serials);
    *set = built;
    return true;
}

static void set_insert(ObjectSet *set, SableObject *object, uint64_t serial) {
    if ((set->used + 1) * 2 > set->capacity) {
        size_t capacity = set->capacity == 0 ? SET_LEAST : set->capacity;
        if (!set_build(set, set->count > capacity / 8 * 3 ? capacity * 2 : capacity)) {
            sable_trap("out of memory");
        }
    }

    set_place(set, object, serial);
}

// Out of the set: what was kept with it, or 0 when it was not there.
static uint64_t set_remove(ObjectSet *set, const SableObject *object) {
    if (set->capacity == 0) {
        return 0;
    }

    for (size_t i = pointer_slot(object, set->capacity); set->slots[i] != NULL; i = (i + 1) & (set->capacity - 1)) {
        if (set->slots[i] == object) {
            uint64_t serial = set->serials[i];
            set->slots[i] = TRACKED_GONE;
            set->count--;
            if (set->count < set->capacity / 16 && set->capacity > SET_LEAST) {
                set_build(set, set->capacity / 4 > SET_LEAST ? set->capacity / 4 : SET_LEAST); // or it stays as large as it is
            }

            return serial;
        }
    }

    return 0;
}

// What is kept with the object, or 0.
static uint64_t set_find(const ObjectSet *set, const SableObject *object) {
    if (set->capacity == 0) {
        return 0;
    }

    for (size_t i = pointer_slot(object, set->capacity); set->slots[i] != NULL; i = (i + 1) & (set->capacity - 1)) {
        if (set->slots[i] == object) {
            return set->serials[i];
        }
    }

    return 0;
}

static bool set_contains(const ObjectSet *set, const SableObject *object) {
    if (set->capacity == 0) {
        return false;
    }

    for (size_t i = pointer_slot(object, set->capacity); set->slots[i] != NULL; i = (i + 1) & (set->capacity - 1)) {
        if (set->slots[i] == object) {
            return true;
        }
    }

    return false;
}

static void set_clear(ObjectSet *set) {
    free(set->slots);
    free(set->serials);
    *set = (ObjectSet){ 0 };
}

static void leaks_start(void) {
    const char *leaks = getenv("SABLE_CHECK_LEAKS");
    tracking_all = check_asked("SABLE_CHECK_LEAKS");
    sable_heap_tracked = tracking_all;
    births_checked = leaks != NULL && strcmp(leaks, "backtraces") == 0;
    tracking = tracking_all;
    checking_shared = check_asked("SABLE_CHECK_SHARED");
}

// Whether a plugin is loaded, whose objects are kept (plugins.c).
static bool plugins_tracked(void) {
    for (int i = 0; i < PLUGIN_IMAGES; i++) {
        if (__atomic_load_n(&plugin_ranges[i].image, __ATOMIC_ACQUIRE) != 0) {
            return true;
        }
    }

    return false;
}

// Into the sets, or out of them: apart, as hardly any program runs with it.
// With no leak check, only what may be a plugin's is kept in the leak set:
// the objects whose metadata is in a plugin's image, which hold its code, and
// those whose metadata was made as the program ran, perhaps of a plugin's
// types (plugins.c).
static void class_destroy(void *object);

static bool made_at_run_time(const SableMetadata *type) {
    return SABLE_AT(type->destroy) == class_destroy || SABLE_AT(type->destroy_element) == witnessed_element_destroy;
}

__attribute__((noinline)) static void track(SableObject *object, bool born) {
    void **frames = NULL;
    if (born && (births_checked || __atomic_load_n(&watch_births, __ATOMIC_RELAXED) > 0)) {
        frames = malloc((BIRTH_FRAMES + 1) * sizeof(void *));
        if (frames != NULL) {
            frames[0] = (void *)(intptr_t)capture_frames(frames + 1, BIRTH_FRAMES);
        }
    }

    spin_lock(&tracked_lock);
    void *gone = NULL;
    if (born) {
        if (frames != NULL) {
            // An address used before, by an object that went untracked.
            gone = (void *)(uintptr_t)set_remove(&birth_set, object);
            set_insert(&birth_set, object, (uint64_t)(uintptr_t)frames);
        }

        uint64_t serial = ++births;
        if (tracking_all || plugin_owns(object->type) || made_at_run_time(object->type)) {
            set_insert(&leak_set, object, serial);
        }

        if (watch_depth > 0) {
            set_insert(&watch_set, object, serial);
        }
    } else {
        set_remove(&leak_set, object);
        set_remove(&watch_set, object);
        gone = (void *)(uintptr_t)set_remove(&birth_set, object);
    }

    spin_unlock(&tracked_lock);
    free(gone);
}

// A walk of the heap holds the lock throughout and reads what other threads
// go on writing. So one that has let go of memory a walk may have come to —
// an array's elements, put elsewhere or destroyed — calls this before it
// frees it: a walk begun before has ended, and a later one sees what was
// written before. Where objects are tracked alone.
static void walks_passed(void) {
    __atomic_thread_fence(__ATOMIC_SEQ_CST);
    spin_lock(&tracked_lock);
    spin_unlock(&tracked_lock);
}

// A watch opened, or closed: 'asked' is the number whoever opens it gives it,
// which no other open has, times WATCH_KINDS, and 0 to close it, 1 to open it,
// 2 to open one that wants to know where each object was made. They close in
// any order, as tasks end in any. When the last closes, the set of what they
// saw goes, and objects are tracked only as SABLE_CHECK_LEAKS asks.
void sable_heap_watch(int64_t asked) {
    int64_t how = asked % WATCH_KINDS, number = asked / WATCH_KINDS;
    spin_lock(&tracked_lock);
    int64_t at = 0;
    while (at < watch_depth && watches[at].number != number) {
        at++;
    }

    if (how != 0) {
        if (watch_depth == WATCHES_MOST) {
            spin_unlock(&tracked_lock);
            sable_trap("more than 16 heap watches open at once");
        }

        watches[watch_depth++] = (HeapWatch){ .number = number, .start = births, .wants_births = how == 2 };
        watch_births += how == 2;
    } else if (at < watch_depth) {
        watch_births -= watches[at].wants_births;
        watches[at] = watches[--watch_depth];
        if (watch_depth == 0) {
            set_clear(&watch_set);
            // Objects are no longer followed to their end: where they were
            // made goes too, unless the leak check keeps it.
            if (!births_checked) {
                for (size_t i = 0; i < birth_set.capacity; i++) {
                    if (birth_set.slots[i] != NULL && birth_set.slots[i] != TRACKED_GONE) {
                        free((void *)(uintptr_t)birth_set.serials[i]);
                    }
                }

                set_clear(&birth_set);
            }
        }
    }

    tracking = tracking_all || watch_depth > 0 || plugins_tracked();
    observing = tracking || sable_counting;
    spin_unlock(&tracked_lock);
}

// A program that ends with objects alive under SABLE_CHECK_LEAKS ends with
// the status, not 0, rather than the one it gave: a test's process asks it
// (Sable.Testing's runNamed), so that a test that leaks fails. 0 takes it
// back. Below 0 the program is to leak, and one that leaves nothing alive
// ends with the negation: a test marked '@test(leaks:)', which leaks by
// design, fails where it leaks nothing.
void sable_leaks_exit_status(int64_t status) {
    leaks_exit_status = (int)status;
}

// The last test of this process has been said to have ended, and main is about
// to return the status: on Windows the process then ends with none of its
// libraries' destructors run (end_tested, objects.c).
void sable_test_over(int64_t status) {
    test_over_status = (int)status;
    test_over = true;
}

// The program is a tool, the compiler in Sable (compiler/src/main.sb calls
// this first): SABLE_CHECK_LEAKS and SABLE_STATS are for the programs it
// builds and runs, which are given them, not for its own objects. What was
// tracked before is forgotten, nothing is counted or tracked from now on but
// for a heap watch or a plugin, and nothing is reported as it exits.
void sable_runtime_tool(void) {
    spin_lock(&tracked_lock);
    runtime_tool = true;
    tracking_all = false;
    sable_heap_tracked = false;
    births_checked = false;
    set_clear(&leak_set);
    if (watch_depth == 0) {
        for (size_t i = 0; i < birth_set.capacity; i++) {
            if (birth_set.slots[i] != NULL && birth_set.slots[i] != TRACKED_GONE) {
                free((void *)(uintptr_t)birth_set.serials[i]);
            }
        }

        set_clear(&birth_set);
    }

    counting_own = false;
    sable_counting = counting_lent;
    tracking = watch_depth > 0 || plugins_tracked();
    observing = tracking || sable_counting;
    spin_unlock(&tracked_lock);
}

// Counted while either asks: 'which' is counting_own or counting_lent.
static void counting_set(bool *which, bool on) {
    spin_lock(&tracked_lock);
    *which = on;
    sable_counting = counting_own || counting_lent;
    observing = tracking || sable_counting;
    spin_unlock(&tracked_lock);
}

// An object made in a frame, which no allocation counts, is alive: counted, and kept in the set when leaks are checked.
static void object_born(SableObject *object) {
    thread_count(&current_thread()->gone_objects, -1);
    if (tracking) {
        track(object, true);
    }
}

// An object's memory is no longer the program's.
static inline void object_gone_on(SableThread *thread, SableObject *object) {
    thread_count(&thread->gone_objects, 1);
    if (tracking) {
        track(object, false);
    }
}

static void object_gone(SableObject *object) {
    object_gone_on(current_thread(), object);
}

// Some of the set's objects made in frames between the two addresses, at
// most as many as asked for: how many. Under the set's lock.
static int set_between(const ObjectSet *set, uintptr_t low, uintptr_t high, SableObject **found, int most) {
    int count = 0;
    for (size_t i = 0; i < set->capacity && count < most; i++) {
        uintptr_t at = (uintptr_t)set->slots[i];
        if (at > low && at < high) {
            found[count++] = set->slots[i];
        }
    }

    return count;
}

// A caught panic drops the frames between the two addresses (traps.c's
// catch_trap): the objects made in them are gone, nothing having said so, and
// no leak. A walk that still had one would read what later calls write there.
static void frames_dropped(uintptr_t low, uintptr_t high) {
    enum { AT_ONCE = 64 };
    SableObject *found[AT_ONCE];
    for (int count = 1; tracking && count > 0;) {
        spin_lock(&tracked_lock);
        count = set_between(&leak_set, low, high, found, AT_ONCE);
        if (count == 0) {
            count = set_between(&watch_set, low, high, found, AT_ONCE);
        }

        spin_unlock(&tracked_lock);
        for (int i = 0; i < count; i++) {
            object_gone(found[i]);
        }
    }
}

// The walk: the objects looked at sorted by address, with the number each
// was made with, and the references found from the one being visited.
static SableObject **leaked;
static uint64_t *leaked_serials;
static int64_t leaked_count, visiting;
static int64_t *edge_from, *edge_to;
static int64_t edge_count, edge_capacity;

typedef struct NumberedObject {
    SableObject *object;
    uint64_t serial;
} NumberedObject;

static int compare_addresses(const void *a, const void *b) {
    uintptr_t x = (uintptr_t)((const NumberedObject *)a)->object, y = (uintptr_t)((const NumberedObject *)b)->object;
    return x < y ? -1 : x > y;
}

static int64_t leaked_index(const void *object) {
    int64_t low = 0, high = leaked_count - 1;
    while (low <= high) {
        int64_t middle = low + (high - low) / 2;
        if ((const void *)leaked[middle] == object) {
            return middle;
        }

        if ((uintptr_t)leaked[middle] < (uintptr_t)object) {
            low = middle + 1;
        } else {
            high = middle - 1;
        }
    }

    return -1;
}


// With SABLE_CHECK_SHARED set, whether what an object reachable from more than
// one thread holds is counted atomically too, looked at as the object goes: a
// store that should have shared it did not, and its counts may be wrong.
static void expect_shared(void *pointer) {
    if (pointer != NULL && !(object_flags(pointer) & (SABLE_IMMORTAL | SABLE_SHARED | SABLE_DEINITED))) {
        static _Thread_local char message[256];
        snprintf(message, sizeof message, "an object reachable from more than one thread held %s counted by one",
            SABLE_AT(((SableObject *)pointer)->type->name));
        sable_trap(message);
    }
}

// A strong reference the object being visited holds: what its visitor,
// the compiler's, calls for each. Only references between leaked objects
// are kept; the rest of the heap is gone by now.
static _Thread_local void (*visit_hook)(void *pointer);

static void share_unowned(void *pointer);

void sable_heap_visit(void *pointer) {
    if (visit_hook != NULL) {
        visit_hook(pointer);
        return;
    }

    int64_t to = pointer == NULL ? -1 : leaked_index(pointer);
    if (to < 0) {
        return;
    }

    if (edge_count == edge_capacity) {
        edge_capacity = edge_capacity < 64 ? 64 : edge_capacity * 2;
        edge_from = realloc(edge_from, (size_t)edge_capacity * sizeof(int64_t));
        edge_to = realloc(edge_to, (size_t)edge_capacity * sizeof(int64_t));
        if (edge_from == NULL || edge_to == NULL) {
            return;
        }
    }

    edge_from[edge_count] = visiting;
    edge_to[edge_count] = to;
    edge_count++;
}

// An unowned reference the object being visited holds, which keeps nothing
// alive, but through which another thread may retain the object it names: for
// a walk that shares what it reaches (tasks.c), or makes it every thread's.
void sable_heap_visit_unowned(void *pointer) {
    if (visit_hook == expect_shared) {
        expect_shared(pointer);
    } else if (visit_hook != NULL) {
        share_unowned(pointer);
    }
}

void sable_array_destroy(void *pointer);

static void visit_object(SableObject *object);

static void check_shared(SableObject *object) {
    void (*saved)(void *) = visit_hook;
    visit_hook = expect_shared;
    visit_object(object);
    visit_hook = saved;
}

// Each strong reference the object holds: a class's fields, an array's
// elements. An array whose elements there is something to destroy of has a
// visitor for them, be it one that finds nothing: the runtime's own metadata
// without one would leave what the array holds counted by one thread as the
// array is shared, with nothing to say so (#1809).
static void visit_object(SableObject *object) {
    const SableMetadata *type = object->type;
    if (type == NULL || (object_flags(object) & SABLE_DEINITED)) {
        return;
    }

    if (SABLE_AT(type->visit) == NULL) {
        if (SABLE_AT(type->destroy) == sable_array_destroy && SABLE_AT(type->destroy_element) != NULL) {
            sable_trap("an array's type destroys its elements and visits none");
        }

        return;
    }

    if (SABLE_AT(type->destroy) == sable_array_destroy) {
        // Another thread may be growing it, or taking elements out, while the
        // heap is walked: as many as were there both before and after it is
        // seen where they are, which are there still (walks_passed).
        SableArray *array = (SableArray *)object;
        int64_t count = __atomic_load_n(&array->count, __ATOMIC_ACQUIRE);
        char *elements = __atomic_load_n(&array->elements, __ATOMIC_ACQUIRE);
        int64_t after = __atomic_load_n(&array->count, __ATOMIC_ACQUIRE);
        count = elements == NULL ? 0 : after < count ? after : count;
        for (int64_t i = 0; i < count; i++) {
            // An array of a type known only at run time visits by the element's witnesses.
            element_visit(type, elements + i * type->element_size);
        }
    } else {
        SABLE_AT(type->visit)(object);
    }
}

// How many of each type, and the bytes they take.
typedef struct LeakedType {
    const char *name;
    int64_t count, bytes;
} LeakedType;

static int compare_leaked_types(const void *a, const void *b) {
    const LeakedType *x = a, *y = b;
    if (x->count != y->count) {
        return x->count > y->count ? -1 : 1;
    }

    return strcmp(x->name, y->name);
}

static const char *type_name(const SableObject *object) {
    return object->type != NULL && SABLE_AT(object->type->name) != NULL ? SABLE_AT(object->type->name) : "?";
}

// The bytes an object takes, its header's among them: its class's size; a
// string's and an array's, by what they hold (an array's elements are a
// block of their own). Its block may be a little larger.
static int64_t object_bytes(const SableObject *object) {
    const SableMetadata *type = object->type;
    if (type == &sable_string_metadata) {
        return (int64_t)sizeof(SableString) + ((const SableString *)object)->length;
    }

    if (type != NULL && SABLE_AT(type->destroy) == sable_array_destroy) {
        return (int64_t)sizeof(SableArray) + ((const SableArray *)object)->capacity * type->element_size;
    }

    return type != NULL && type->size > 0 ? type->size : (int64_t)sizeof(SableObject);
}

// The gathered objects by type, the most first, in memory the caller frees:
// NULL where there is none. A type is known by where its name is, as every
// object of it names it by the same metadata, and by the name itself the first
// time one is met: two images may each have the type's.
static LeakedType *heap_by_type(int64_t *found) {
    *found = 0;
    size_t capacity = 256, used = 0;
    LeakedType *types = NULL;
    const char **names = calloc(capacity, sizeof *names); // open addressing, at most half full
    int64_t *indices = malloc(capacity * sizeof *indices);
    int64_t count = 0, room = 0;
    for (int64_t i = 0; i < leaked_count && names != NULL && indices != NULL; i++) {
        const char *name = type_name(leaked[i]);
        size_t at = pointer_slot(name, capacity);
        while (names[at] != NULL && names[at] != name) {
            at = (at + 1) & (capacity - 1);
        }

        if (names[at] == NULL) {
            int64_t t = 0;
            while (t < count && strcmp(types[t].name, name) != 0) {
                t++;
            }

            if (t == room) {
                room = room == 0 ? 64 : room * 2;
                LeakedType *grown = realloc(types, (size_t)room * sizeof *types);
                if (grown == NULL) {
                    break;
                }

                types = grown;
            }

            if (t == count) {
                types[count++] = (LeakedType){ .name = name };
            }

            names[at] = name;
            indices[at] = t;
            if (++used * 2 > capacity) {
                const char **wider = calloc(capacity * 2, sizeof *wider);
                int64_t *moved = malloc(capacity * 2 * sizeof *moved);
                if (wider == NULL || moved == NULL) {
                    free(wider);
                    free(moved);
                    break;
                }

                for (size_t from = 0; from < capacity; from++) {
                    if (names[from] != NULL) {
                        size_t to = pointer_slot(names[from], capacity * 2);
                        while (wider[to] != NULL) {
                            to = (to + 1) & (capacity * 2 - 1);
                        }

                        wider[to] = names[from];
                        moved[to] = indices[from];
                    }
                }

                free(names);
                free(indices);
                names = wider;
                indices = moved;
                capacity *= 2;
            }

            types[t].count++;
            types[t].bytes += object_bytes(leaked[i]);
            continue;
        }

        types[indices[at]].count++;
        types[indices[at]].bytes += object_bytes(leaked[i]);
    }

    free(names);
    free(indices);
    if (types != NULL) {
        qsort(types, (size_t)count, sizeof(LeakedType), compare_leaked_types);
    }

    *found = count;
    return types;
}

// The objects of the set made after 'after' to look at, at most 'most' of
// them, sorted by address. Under the set's lock, which whoever looks at them
// keeps until it is done: an object leaves the set before its memory goes.
static bool heap_gather(const ObjectSet *set, uint64_t after, int64_t most) {
    NumberedObject *found = malloc((set->capacity > 0 ? set->capacity : 1) * sizeof(NumberedObject));
    int64_t count = 0;
    for (size_t i = 0; i < set->capacity && found != NULL && count < most; i++) {
        if (set->slots[i] != NULL && set->slots[i] != TRACKED_GONE && set->serials[i] > after) {
            found[count++] = (NumberedObject){ set->slots[i], set->serials[i] };
        }
    }

    if (found == NULL) {
        return false;
    }

    qsort(found, (size_t)count, sizeof(NumberedObject), compare_addresses);
    leaked = malloc((size_t)(count > 0 ? count : 1) * sizeof(SableObject *));
    leaked_serials = malloc((size_t)(count > 0 ? count : 1) * sizeof(uint64_t));
    if (leaked == NULL || leaked_serials == NULL) {
        free(found);
        return false;
    }

    for (int64_t i = 0; i < count; i++) {
        leaked[i] = found[i].object;
        leaked_serials[i] = found[i].serial;
    }

    leaked_count = count;
    free(found);
    return true;
}

// The strongly connected components of the references, by Tarjan's
// algorithm without recursion: a leak can be a long list.
static int64_t *component_of;

static void find_components(const int64_t *first_edge, const int64_t *targets) {
    int64_t n = leaked_count;
    size_t size = (size_t)(n > 0 ? n : 1);
    int64_t *index = malloc(size * sizeof(int64_t));
    int64_t *low = malloc(size * sizeof(int64_t));
    bool *on_stack = calloc(size, sizeof(bool));
    int64_t *stack = malloc(size * sizeof(int64_t));
    int64_t *calls = malloc(size * sizeof(int64_t)); // the node, on the call stack
    int64_t *next_edge = malloc(size * sizeof(int64_t));
    component_of = malloc(size * sizeof(int64_t));
    if (index == NULL || low == NULL || on_stack == NULL || stack == NULL || calls == NULL || next_edge == NULL || component_of == NULL) {
        free(component_of);
        component_of = NULL;
        goto done;
    }

    for (int64_t i = 0; i < n; i++) {
        index[i] = -1;
    }

    int64_t counter = 0, depth = 0, top = 0, components = 0;
    for (int64_t root = 0; root < n; root++) {
        if (index[root] >= 0) {
            continue;
        }

        calls[depth++] = root;
        index[root] = low[root] = counter++;
        next_edge[root] = first_edge[root];
        stack[top++] = root;
        on_stack[root] = true;
        while (depth > 0) {
            int64_t v = calls[depth - 1];
            if (next_edge[v] < first_edge[v + 1]) {
                int64_t w = targets[next_edge[v]++];
                if (index[w] < 0) {
                    index[w] = low[w] = counter++;
                    next_edge[w] = first_edge[w];
                    stack[top++] = w;
                    on_stack[w] = true;
                    calls[depth++] = w;
                } else if (on_stack[w] && index[w] < low[v]) {
                    low[v] = index[w];
                }

                continue;
            }

            depth--;
            if (depth > 0 && low[v] < low[calls[depth - 1]]) {
                low[calls[depth - 1]] = low[v];
            }

            if (low[v] == index[v]) {
                int64_t w;
                do {
                    w = stack[--top];
                    on_stack[w] = false;
                    component_of[w] = components;
                } while (w != v);
                components++;
            }
        }
    }

done:
    free(index);
    free(low);
    free(on_stack);
    free(stack);
    free(calls);
    free(next_edge);
}

// One cycle through 'start', inside its component: the shortest way back,
// found breadth first. 'path' has room for every object; it is filled with
// the objects along the cycle, 'start' first, and their count returned.
// 'parent' and 'queue' have that room too, for the search: 'parent' is -1 of
// every object, and is left so, by way of those it came to alone, as a search
// of a small component among many objects is to take the component's time.
static int64_t find_cycle(int64_t start, const int64_t *first_edge, const int64_t *targets, int64_t *path, int64_t *parent, int64_t *queue) {
    int64_t head = 0, tail = 0, back = -1;
    queue[tail++] = start;
    while (head < tail && back < 0) {
        int64_t v = queue[head++];
        for (int64_t e = first_edge[v]; e < first_edge[v + 1]; e++) {
            int64_t w = targets[e];
            if (component_of[w] != component_of[start]) {
                continue;
            }

            if (w == start) {
                back = v;
                break;
            }

            if (parent[w] < 0) {
                parent[w] = v;
                queue[tail++] = w;
            }
        }
    }

    // The way back, from its end (start ← … ← back), turned around.
    int64_t length = 0;
    for (int64_t v = back; v >= 0 && v != start; v = parent[v]) {
        path[length++] = v;
    }

    path[length++] = start;
    for (int64_t i = 0, j = length - 1; i < j; i++, j--) {
        int64_t swap = path[i];
        path[i] = path[j];
        path[j] = swap;
    }

    for (int64_t i = 0; i < tail; i++) {
        parent[queue[i]] = -1;
    }

    return length;
}

// How often a visitor comes to one object: what count_held is given.
static _Thread_local const void *held_sought;
static _Thread_local int64_t held_found;

static void count_held(void *pointer) {
    held_found += pointer == held_sought;
}

static int64_t times_held(SableObject *object, const SableObject *held) {
    void (*saved)(void *) = visit_hook;
    held_sought = held;
    held_found = 0;
    visit_hook = count_held;
    SABLE_AT(object->type->visit)(object);
    visit_hook = saved;
    return held_found;
}

// Whether a field that is a value with references in it — a struct, a union,
// a closure, an inline array — holds the next object strongly: whether the
// object's visitor comes to it less often without what the field's bytes,
// from 'offset' to 'end', have of it. A weak reference to it, or a number that
// is its address, says nothing.
static bool holds_within(const SableObject *object, int64_t bytes, int64_t offset, int64_t end, const SableObject *next) {
    SableObject *without = NULL;
    for (int64_t at = offset; at + (int64_t)sizeof(void *) <= end; at += (int64_t)sizeof(void *)) {
        if (*(const void *const *)((const char *)object + at) != next) {
            continue;
        }

        if (without == NULL) {
            // One with a relative reference in it cannot be read elsewhere.
            if ((object_flags(object) & SABLE_LINKED) != 0 || (without = malloc((size_t)bytes)) == NULL) {
                return true;
            }

            memcpy(without, object, (size_t)bytes);
        }

        *(const void **)((char *)without + at) = NULL;
    }

    bool holds = without != NULL && times_held(without, next) < times_held((SableObject *)object, next);
    free(without);
    return holds;
}

// The field by which an object holds the next, or null where an array holds it
// as an element. Its superclasses' fields are the class's own, at the same
// offsets.
static const SableField *field_holding(const SableObject *object, const SableObject *next) {
    const SableTypeMetadata *type = object->type == NULL ? NULL : SABLE_AT(object->type->type);
    if (type == NULL || SABLE_AT(object->type->visit) == NULL) {
        return NULL;
    }

    const SableField *fields = type_fields(type);
    for (int64_t i = 0; i < type->field_count; i++) {
        const SableField *field = &fields[i];
        if (field->kind == SABLE_FIELD_STRONG && *(const void *const *)((const char *)object + field->offset) == next) {
            return field;
        }

        if (field->kind != SABLE_FIELD_AGGREGATE) {
            continue;
        }

        // Its bytes end where another field's begin, or the object's do.
        int64_t bytes = object_bytes(object), end = bytes;
        for (int64_t j = 0; j < type->field_count; j++) {
            if (fields[j].offset > field->offset && fields[j].offset < end) {
                end = fields[j].offset;
            }
        }

        if (holds_within(object, bytes, field->offset, end, next)) {
            return field;
        }
    }

    return NULL;
}

// Whether an object is the box an existential holds a value in, which the
// program did not make and names nowhere.
static bool is_existential_box(const SableObject *object) {
    return strncmp(type_name(object), "any$box$of", 10) == 0;
}

// Its name, when its metadata has it.
static const char *step_field(const SableObject *object, const SableObject *next) {
    const SableField *field = field_holding(object, next);
    return field != NULL ? field_name(field) : NULL;
}

static void buffer_text(Buffer *out, const char *text) {
    buffer_add(out, text, strlen(text));
}

// Whether an object is what a closure captured, whose class the compiler
// names for the function it is in ('Test.main$closure0$context').
static bool is_closure_context(const SableObject *object) {
    const char *name = type_name(object), *end = strstr(name, "$context");
    return end != NULL && strcmp(end, "$context") == 0;
}

// The object's type as the program would say it: a closure's as the function
// it is written in.
static void buffer_type(Buffer *out, const SableObject *object) {
    const char *name = type_name(object);
    if (!is_closure_context(object)) {
        buffer_text(out, name);
        return;
    }

    size_t length = strcspn(name, "$");
    buffer_text(out, length > 0 ? "a closure in " : "a closure");
    buffer_add(out, name, length);
}

// An object on the way and the field that holds the next, or the variable a
// closure captured it in.
static void buffer_step(Buffer *out, const SableObject *object, const char *field) {
    buffer_type(out, object);
    if (field != NULL) {
        buffer_text(out, is_closure_context(object) ? " capturing " : ".");
        buffer_text(out, field);
    }
}

// Whether the object is of a class of the program's: one the compiler made,
// for an existential or a captured variable ('any$box$of$Int', 'Box$of$Int'),
// has a name with no module's before its first '$'; a generic class's
// instance ('Test.Pair$of$Int') has.
static bool of_a_named_class(const SableObject *object) {
    const char *name = type_name(object), *made = strchr(name, '$'), *module = strchr(name, '.');
    return made == NULL || (module != NULL && module < made && strncmp(made, "$of$", 4) == 0);
}

// An object on a cycle, the field of it that holds the next object, null for
// an array's element, and that next object.
typedef struct CyclePart {
    const SableObject *object;
    const SableField *field;
    const SableObject *next;
} CyclePart;

// The field's name, when its metadata has it.
static const char *part_field(const CyclePart *part) {
    return part->field != NULL ? field_name(part->field) : NULL;
}

// Whether the reference by which an object holds the next can be made weak
// where the program names it: a field of a class that holds an object of
// one, not an array, a closure or a box; or anything a closure captured but
// an array.
static bool step_can_be_weak(const CyclePart *part) {
    if (part_field(part) == NULL || SABLE_AT(part->next->type->destroy) == sable_array_destroy) {
        return false;
    }

    return is_closure_context(part->object) || (of_a_named_class(part->object) && of_a_named_class(part->next) && !is_closure_context(part->next));
}

static void buffer_number(Buffer *out, int64_t number) {
    char text[32];
    snprintf(text, sizeof text, "%lld", (long long)number);
    buffer_text(out, text);
}

// A cyclic component, by the first object made of it.
typedef struct HeapCycle {
    uint64_t serial;
    int64_t start;
} HeapCycle;

static int compare_cycles(const void *a, const void *b) {
    uint64_t x = ((const HeapCycle *)a)->serial, y = ((const HeapCycle *)b)->serial;
    return x < y ? -1 : x > y;
}

enum { CYCLES_SHOWN = 5, CYCLE_LENGTH_SHOWN = 8 };

// Where the object was made, a frame each, written to 'out' as 'prefix',
// the frame and 'suffix': at most 'most' frames, the runtime's that made it
// left out — those up to its entry point the compiled code called (a
// "sable_" function), or the two of the tracking where no name says. None
// when it was not asked for.
static void write_birth(Buffer *out, const SableObject *object, const char *prefix, const char *suffix, int most) {
    void *frames[BIRTH_FRAMES];
    int count = 0;
    void **kept = (void **)(uintptr_t)set_find(&birth_set, object);
    if (kept != NULL) {
        count = (int)(intptr_t)kept[0];
        memcpy(frames, kept + 1, (size_t)count * sizeof(void *));
    }

    char names[BIRTH_FRAMES][320];
    int first = count > 2 ? 2 : count;
    for (int i = 0; i < count; i++) {
        name_frame(frames[i], names[i], sizeof names[i]);
        if (i < 8 && strncmp(names[i], "sable_", 6) == 0) {
            first = i + 1;
        }
    }

    for (int i = first, written = 0; i < count && written < most; i++, written++) {
        buffer_text(out, prefix);
        buffer_text(out, names[i]);
        buffer_text(out, suffix);
    }
}

// One cycle written: for a person, the types along it, each step naming the
// field that holds the next object where the metadata's field descriptors
// say which (Test.Pet.toy -> Test.Toy.pet -> Test.Pet), then the reference
// that could be weak, or captured so; for Sable.Diagnostics, "cycle", the step suggested
// (-1 for none), and each step's type and field, tab-separated, then "within"
// and a step for each whose field is no reference but a value that has it.
// An existential's box is no step: the field that is the existential holds
// what is in it.
static void write_cycle(Buffer *out, const int64_t *path, int64_t length, bool human) {
    CyclePart *parts = malloc((size_t)length * sizeof *parts);
    if (parts == NULL) {
        return;
    }

    int64_t count = 0;
    for (int64_t i = 0; i < length; i++) {
        const SableObject *object = leaked[path[i]];
        if (!is_existential_box(object)) {
            parts[count++] = (CyclePart){ object, field_holding(object, leaked[path[(i + 1) % length]]), NULL };
        }
    }

    // Boxes alone make none: a value is in itself through an object only.
    if (count == 0) {
        free(parts);
        return;
    }

    for (int64_t i = 0; i < count; i++) {
        parts[i].next = parts[(i + 1) % count].object;
    }

    // The reference back to the first object made is most likely the one
    // from a child to its parent: of the named, the last.
    int64_t suggested = -1;
    for (int64_t i = count - 1; i >= 0 && suggested < 0; i--) {
        if (step_can_be_weak(&parts[i])) {
            suggested = i;
        }
    }

    if (!human) {
        buffer_text(out, "cycle\t");
        buffer_number(out, suggested);
        for (int64_t i = 0; i < count; i++) {
            const char *field = part_field(&parts[i]);
            buffer_text(out, "\t");
            buffer_type(out, parts[i].object);
            buffer_text(out, "\t");
            buffer_text(out, field != NULL ? field : "");
        }

        buffer_text(out, "\n");
        for (int64_t i = 0; i < count; i++) {
            if (parts[i].field != NULL && parts[i].field->kind != SABLE_FIELD_STRONG && !is_closure_context(parts[i].object)) {
                buffer_text(out, "within\t");
                buffer_number(out, i);
                buffer_text(out, "\n");
            }
        }

        for (int64_t i = 0; i < count; i++) {
            char prefix[48];
            snprintf(prefix, sizeof prefix, "made\t%lld\t", (long long)i);
            write_birth(out, parts[i].object, prefix, "\n", 16);
        }

        free(parts);
        return;
    }

    buffer_text(out, "  a reference cycle: ");
    for (int64_t i = 0; i < count; i++) {
        if (i > 0) {
            buffer_text(out, " -> ");
        }

        if (i == CYCLE_LENGTH_SHOWN) {
            char more[64];
            snprintf(more, sizeof more, "… (%lld more)", (long long)(count - i));
            buffer_text(out, more);
            break;
        }

        buffer_step(out, parts[i].object, part_field(&parts[i]));
    }

    buffer_text(out, " -> ");
    buffer_type(out, parts[0].object);
    buffer_text(out, "\n");
    if (suggested >= 0) {
        const CyclePart *held = &parts[suggested];
        const char *field = part_field(held);
        if (is_closure_context(held->object)) {
            buffer_text(out, "    to break it, capture ");
            buffer_text(out, field);
            buffer_text(out, " weakly in the closure's capture list: [weak ");
            buffer_text(out, field);
            buffer_text(out, "]\n");
        } else {
            buffer_text(out, held->field->kind == SABLE_FIELD_STRONG ? "    to break it, make " : "    to break it, make the reference in ");
            buffer_step(out, held->object, field);
            buffer_text(out, " weak or unowned\n");
        }
    }

    for (int64_t i = 0; i < count && i < CYCLE_LENGTH_SHOWN; i++) {
        Buffer made = { 0 };
        write_birth(&made, parts[i].object, "        ", "\n", 4);
        if (made.length > 0) {
            buffer_text(out, is_closure_context(parts[i].object) ? "    " : "    a ");
            buffer_type(out, parts[i].object);
            buffer_text(out, " made at\n");
            buffer_add(out, made.bytes, made.length);
        }

        free(made.bytes);
    }

    free(parts);
}

// Each type written, "type<TAB>count<TAB>name" to a line, or as a person reads it.
static void write_types(Buffer *out, const LeakedType *types, int64_t count, bool human) {
    for (int64_t t = 0; t < count; t++) {
        buffer_text(out, human ? "  " : "type\t");
        buffer_number(out, types[t].count);
        buffer_text(out, human ? " " : "\t");
        buffer_text(out, types[t].name);
        buffer_text(out, "\n");
    }
}

// What the gathered objects are: each type and how many, then the cycles
// that keep them, written as write_cycle says. Under the set's lock.
static void heap_write(Buffer *out, bool human, bool cycles) {
    int64_t type_count;
    LeakedType *types = heap_by_type(&type_count);
    write_types(out, types, type_count, human);
    free(types);
    if (!cycles || leaked_count == 0) {
        return;
    }

    // The references among them, grouped by where they start.
    edge_count = 0;
    for (visiting = 0; visiting < leaked_count; visiting++) {
        visit_object(leaked[visiting]);
    }

    int64_t *first_edge = calloc((size_t)leaked_count + 1, sizeof(int64_t));
    int64_t *targets = malloc((size_t)(edge_count > 0 ? edge_count : 1) * sizeof(int64_t));
    int64_t *filled = calloc((size_t)leaked_count + 1, sizeof(int64_t));
    if (first_edge == NULL || targets == NULL || filled == NULL) {
        goto done;
    }

    for (int64_t e = 0; e < edge_count; e++) {
        first_edge[edge_from[e] + 1]++;
    }

    for (int64_t i = 0; i < leaked_count; i++) {
        first_edge[i + 1] += first_edge[i];
    }

    for (int64_t e = 0; e < edge_count; e++) {
        targets[first_edge[edge_from[e]] + filled[edge_from[e]]++] = edge_to[e];
    }

    find_components(first_edge, targets);
    if (component_of == NULL) {
        goto done;
    }

    // A component of more than one object is a cycle, and so is one object
    // that refers to itself: each written from the first object made of it,
    // the first made first.
    HeapCycle *found = malloc((size_t)leaked_count * sizeof(HeapCycle));
    int64_t *first_of = malloc((size_t)leaked_count * sizeof(int64_t));
    bool *cyclic = calloc((size_t)leaked_count, sizeof(bool));
    int64_t *path = malloc((size_t)leaked_count * sizeof(int64_t));
    int64_t *parent = malloc((size_t)leaked_count * sizeof(int64_t));
    int64_t *queue = malloc((size_t)leaked_count * sizeof(int64_t));
    if (found != NULL && first_of != NULL && cyclic != NULL && path != NULL && parent != NULL && queue != NULL) {
        for (int64_t c = 0; c < leaked_count; c++) {
            first_of[c] = -1;
            parent[c] = -1;
        }

        for (int64_t i = 0; i < leaked_count; i++) {
            int64_t component = component_of[i];
            if (first_of[component] < 0 || leaked_serials[i] < leaked_serials[first_of[component]]) {
                first_of[component] = i;
            }

            for (int64_t e = first_edge[i]; e < first_edge[i + 1]; e++) {
                cyclic[component] |= component_of[targets[e]] == component;
            }
        }

        int64_t count = 0;
        for (int64_t c = 0; c < leaked_count; c++) {
            if (first_of[c] >= 0 && cyclic[c]) {
                found[count++] = (HeapCycle){ leaked_serials[first_of[c]], first_of[c] };
            }
        }

        qsort(found, (size_t)count, sizeof(HeapCycle), compare_cycles);
        for (int64_t c = 0; c < count && (!human || c < CYCLES_SHOWN); c++) {
            int64_t length = find_cycle(found[c].start, first_edge, targets, path, parent, queue);
            if (length > 0) {
                write_cycle(out, path, length, human);
            }
        }

        if (human && count > CYCLES_SHOWN) {
            char more[96];
            snprintf(more, sizeof more, "  and %lld more reference cycle(s)\n", (long long)(count - CYCLES_SHOWN));
            buffer_text(out, more);
        }
    }

    free(found);
    free(first_of);
    free(cyclic);
    free(path);
    free(parent);
    free(queue);

done:
    free(first_edge);
    free(targets);
    free(filled);
}

// The walk's memory, given back.
static void heap_forget(void) {
    free(leaked);
    free(leaked_serials);
    free(component_of);
    leaked = NULL;
    leaked_serials = NULL;
    component_of = NULL;
    leaked_count = 0;
    edge_count = 0;
}

// The lock that makes one walk at a time: its globals are the walk's.
static SpinLock walk_lock;

// What leaked: each type and how many, then the cycles that keep them.
static void report_leaks(void) {
    spin_lock(&walk_lock);
    Buffer out = { 0 };
    spin_lock(&tracked_lock);
    if (heap_gather(&leak_set, 0, live_object_count())) {
        heap_write(&out, true, true);
    }

    spin_unlock(&tracked_lock);
    heap_forget();
    spin_unlock(&walk_lock);
    if (out.length > 0) {
        fwrite(out.bytes, 1, out.length, stderr);
        // What a caught panic's calls held is leaked, as Task.catchingPanic says.
        int64_t caught = __atomic_load_n(&panics_caught, __ATOMIC_RELAXED);
        if (caught > 0) {
            fprintf(stderr, "note: %lld panic(s) caught by Task.catchingPanic leaked what their calls held\n", (long long)caught);
        }
    }

    free(out.bytes);
}

enum { RETAINERS_SHOWN = 10 };

// The retainers heap_snapshot writes: node n is the root, which holds the
// first made of each component nothing outside it holds (an object nothing
// holds is such a component). Dominators by Cooper, Harvey and Kennedy's
// iteration over the reverse postorder from the root; each object's
// retained bytes summed up its dominator tree; the way to it the depth-first
// walk's, from the root.
static void heap_retainers(Buffer *out, int64_t n, const int64_t *bytes, const char **names, const int64_t *first_edge, const int64_t *targets, const char **fields) {
    find_components(first_edge, targets);
    int64_t edges = first_edge[n];
    size_t nodes = (size_t)n + 1;
    bool *entered = calloc((size_t)n, sizeof(bool));         // per component: held from outside it
    int64_t *entry = malloc((size_t)n * sizeof(int64_t));    // per component: its first made
    int64_t *first = calloc(nodes + 1, sizeof(int64_t));     // the graph with the root, node n
    int64_t *to = malloc((size_t)(edges + n + 1) * sizeof(int64_t));
    const char **via = malloc((size_t)(edges + n + 1) * sizeof(char *));
    int64_t *order = malloc(nodes * sizeof(int64_t));
    int64_t *number = malloc(nodes * sizeof(int64_t));
    int64_t *parent = malloc(nodes * sizeof(int64_t));
    const char **parent_field = calloc(nodes, sizeof(char *));
    int64_t *idom = malloc(nodes * sizeof(int64_t));
    int64_t *kept = malloc(nodes * sizeof(int64_t));
    int64_t *stack = malloc(nodes * sizeof(int64_t));
    int64_t *next = malloc(nodes * sizeof(int64_t));
    int64_t *preds_first = calloc(nodes + 1, sizeof(int64_t));
    int64_t *preds = malloc((size_t)(edges + n + 1) * sizeof(int64_t));
    int64_t *filled = calloc(nodes + 1, sizeof(int64_t));
    bool *written = calloc(nodes, sizeof(bool));
    int64_t *way = malloc(nodes * sizeof(int64_t));
    if (component_of == NULL || entered == NULL || entry == NULL || first == NULL || to == NULL || via == NULL || order == NULL || number == NULL
        || parent == NULL || parent_field == NULL || idom == NULL || kept == NULL || stack == NULL || next == NULL || preds_first == NULL
        || preds == NULL || filled == NULL || written == NULL || way == NULL) {
        goto done;
    }

    for (int64_t c = 0; c < n; c++) {
        entry[c] = -1;
    }

    for (int64_t v = 0; v < n; v++) {
        int64_t c = component_of[v];
        if (entry[c] < 0 || leaked_serials[v] < leaked_serials[entry[c]]) {
            entry[c] = v;
        }

        for (int64_t e = first_edge[v]; e < first_edge[v + 1]; e++) {
            if (component_of[targets[e]] != c) {
                entered[component_of[targets[e]]] = true;
            }
        }
    }

    // The objects' edges, then the root's: to each entry nothing outside
    // its component holds.
    int64_t at = 0;
    for (int64_t v = 0; v < n; v++) {
        first[v] = at;
        for (int64_t e = first_edge[v]; e < first_edge[v + 1]; e++) {
            to[at] = targets[e];
            via[at++] = fields[e];
        }
    }

    first[n] = at;
    for (int64_t c = 0; c < n; c++) {
        if (entry[c] >= 0 && !entered[c]) {
            to[at] = entry[c];
            via[at++] = NULL;
        }
    }

    first[n + 1] = at;

    // The depth-first walk from the root: postorder numbers, and parents.
    for (size_t v = 0; v < nodes; v++) {
        number[v] = -1;
        parent[v] = -1;
        idom[v] = -1;
    }

    int64_t count = 0, depth = 0;
    stack[depth++] = n;
    next[n] = first[n];
    number[n] = -2; // on the walk
    while (depth > 0) {
        int64_t v = stack[depth - 1];
        if (next[v] < first[v + 1]) {
            int64_t e = next[v]++, w = to[e];
            if (number[w] == -1) {
                number[w] = -2;
                parent[w] = v;
                parent_field[w] = via[e];
                next[w] = first[w];
                stack[depth++] = w;
            }

            continue;
        }

        depth--;
        number[v] = count;
        order[count++] = v;
    }

    // Each node's predecessors among those reached.
    for (int64_t v = 0; v <= n; v++) {
        for (int64_t e = first[v]; e < first[v + 1] && number[v] >= 0; e++) {
            preds_first[to[e] + 1]++;
        }
    }

    for (int64_t v = 0; v <= n; v++) {
        preds_first[v + 1] += preds_first[v];
    }

    for (int64_t v = 0; v <= n; v++) {
        for (int64_t e = first[v]; e < first[v + 1] && number[v] >= 0; e++) {
            preds[preds_first[to[e]] + filled[to[e]]++] = v;
        }
    }

    // Dominators: iterate in reverse postorder until nothing changes.
    idom[n] = n;
    for (bool changed = true; changed;) {
        changed = false;
        for (int64_t k = count - 2; k >= 0; k--) {
            int64_t v = order[k], found = -1;
            for (int64_t p = preds_first[v]; p < preds_first[v + 1]; p++) {
                int64_t u = preds[p];
                if (idom[u] < 0) {
                    continue;
                }

                if (found < 0) {
                    found = u;
                    continue;
                }

                int64_t a = u, b = found;
                while (a != b) {
                    while (number[a] < number[b]) {
                        a = idom[a];
                    }

                    while (number[b] < number[a]) {
                        b = idom[b];
                    }
                }

                found = a;
            }

            if (found >= 0 && idom[v] != found) {
                idom[v] = found;
                changed = true;
            }
        }
    }

    // Retained: each node's bytes added to its dominator's, children first.
    for (int64_t v = 0; v < n; v++) {
        kept[v] = bytes[v];
    }

    for (int64_t k = 0; k < count; k++) {
        int64_t v = order[k];
        if (v != n && idom[v] >= 0 && idom[v] != n) {
            kept[idom[v]] += kept[v];
        }
    }

    // The most kept, each with the way to it.
    for (int shown = 0; shown < RETAINERS_SHOWN; shown++) {
        int64_t best = -1;
        for (int64_t v = 0; v < n; v++) {
            if (!written[v] && number[v] >= 0 && (best < 0 || kept[v] > kept[best])) {
                best = v;
            }
        }

        if (best < 0) {
            break;
        }

        written[best] = true;
        int64_t length = 0;
        for (int64_t v = best; v >= 0 && v != n && length <= n; v = parent[v]) {
            way[length++] = v;
        }

        buffer_text(out, "retainer\t");
        buffer_number(out, kept[best]);
        buffer_text(out, "\t");
        buffer_number(out, bytes[best]);
        for (int64_t i = length - 1; i >= 0; i--) {
            buffer_text(out, "\t");
            buffer_text(out, names[way[i]]);
            buffer_text(out, "\t");
            const char *field = i > 0 ? parent_field[way[i - 1]] : NULL;
            buffer_text(out, field != NULL ? field : "");
        }

        buffer_text(out, "\n");
    }

done:
    free(entered);
    free(entry);
    free(first);
    free(to);
    free(via);
    free(order);
    free(number);
    free(parent);
    free(parent_field);
    free(idom);
    free(kept);
    free(stack);
    free(next);
    free(preds_first);
    free(preds);
    free(filled);
    free(written);
    free(way);
}

// Every object alive by type, a "type<TAB>count<TAB>name" line each, the
// most first, "unavailable" where SABLE_CHECK_LEAKS keeps no set of them;
// then in the same order, a line each, "bytes", a type's name and the bytes its objects take;
// and with 'retained', "retainer", the bytes an object keeps alive (its own
// and those only it holds: its dominator tree's, from the roots — the
// objects nothing holds, and the first made of each cycle nothing outside
// holds), its own bytes, then the way to it from a root, each step's type
// and field as a cycle's are, its own type last with an empty field: the
// RETAINERS_SHOWN that keep the most. Read with every allocation and free
// held at the set's lock, but other threads still store to the objects: a
// program at rest is read right, a busy one roughly. What is read is memory
// of the objects' own all the same: an object is empty as it enters the set,
// a buffer's room as it is made, and neither is freed while the walk holds
// the lock (track, buffer_alloc_observed, walks_passed).
static void heap_snapshot(Buffer *out, bool retained) {
    if (!tracking_all) {
        buffer_text(out, "unavailable\n");
        return;
    }

    spin_lock(&walk_lock);
    spin_lock(&tracked_lock);
    if (!heap_gather(&leak_set, 0, INT64_MAX) || leaked_count == 0) {
        spin_unlock(&tracked_lock);
        heap_forget();
        spin_unlock(&walk_lock);
        return;
    }

    int64_t n = leaked_count;
    int64_t *bytes = malloc((size_t)n * sizeof(int64_t));
    const char **names = malloc((size_t)n * sizeof(char *));
    if (bytes == NULL || names == NULL) {
        spin_unlock(&tracked_lock);
        free(bytes);
        free(names);
        heap_forget();
        spin_unlock(&walk_lock);
        return;
    }

    int64_t type_count;
    LeakedType *types = heap_by_type(&type_count);
    write_types(out, types, type_count, false);
    for (int64_t t = 0; t < type_count; t++) {
        buffer_text(out, "bytes\t");
        buffer_text(out, types[t].name);
        buffer_text(out, "\t");
        buffer_number(out, types[t].bytes);
        buffer_text(out, "\n");
    }

    free(types);
    for (int64_t i = 0; i < n; i++) {
        bytes[i] = object_bytes(leaked[i]);
        names[i] = type_name(leaked[i]);
    }

    edge_count = 0;
    if (retained) {
        for (visiting = 0; visiting < n; visiting++) {
            visit_object(leaked[visiting]);
        }
    }

    // The fields along the way, named while the objects are sure to be there.
    int64_t *first_edge = calloc((size_t)n + 1, sizeof(int64_t));
    int64_t *targets = malloc((size_t)(edge_count > 0 ? edge_count : 1) * sizeof(int64_t));
    const char **fields = malloc((size_t)(edge_count > 0 ? edge_count : 1) * sizeof(char *));
    int64_t *filled = calloc((size_t)n + 1, sizeof(int64_t));
    if (first_edge != NULL && targets != NULL && fields != NULL && filled != NULL) {
        for (int64_t e = 0; e < edge_count; e++) {
            first_edge[edge_from[e] + 1]++;
        }

        for (int64_t i = 0; i < n; i++) {
            first_edge[i + 1] += first_edge[i];
        }

        for (int64_t e = 0; e < edge_count; e++) {
            int64_t at = first_edge[edge_from[e]] + filled[edge_from[e]]++;
            targets[at] = edge_to[e];
            fields[at] = step_field(leaked[edge_from[e]], leaked[edge_to[e]]);
        }
    }

    spin_unlock(&tracked_lock);

    if (retained && first_edge != NULL && targets != NULL && fields != NULL && filled != NULL) {
        heap_retainers(out, n, bytes, names, first_edge, targets, fields);
    }

    free(first_edge);
    free(targets);
    free(fields);
    free(filled);
    free(bytes);
    free(names);
    heap_forget();
    spin_unlock(&walk_lock);
}

// The heap as Sable.Diagnostics' Heap reads it, a line each, tab-separated:
// "type", a count and a type's name; "cycle", as write_cycle has it.
// WATCH_KINDS times a watch's number is what it saw made and still alive, with
// its cycles and, last, "total" and the bytes those objects take (object_bytes);
// 1 every object alive, by type, with their bytes, and 2 with the objects
// that keep the most alive too (heap_snapshot). Taken while other threads
// change what is looked at, a report may be wrong, but it is safe
// (walks_passed).
SableString *sable_heap_report(int64_t which) {
    Buffer out = { 0 };
    if (which == 1 || which == 2) {
        heap_snapshot(&out, which == 2);
    } else if (which >= WATCH_KINDS) {
        spin_lock(&walk_lock);
        spin_lock(&tracked_lock);
        int64_t at = 0;
        while (at < watch_depth && watches[at].number != which / WATCH_KINDS) {
            at++;
        }

        if (at < watch_depth && heap_gather(&watch_set, watches[at].start, INT64_MAX)) {
            heap_write(&out, false, true);
            int64_t total = 0;
            for (int64_t i = 0; i < leaked_count; i++) {
                total += object_bytes(leaked[i]);
            }

            buffer_text(&out, "total\t");
            buffer_number(&out, total);
            buffer_text(&out, "\n");
        }

        spin_unlock(&tracked_lock);
        heap_forget();
        spin_unlock(&walk_lock);
    }

    SableString *text = make_string(out.bytes != NULL ? out.bytes : "", (int64_t)out.length);
    free(out.bytes);
    return text;
}

// ---- Immortal objects ------------------------------------------------------

// '@immortal static let' (docs/02 §2.2): each object the global's value holds
// is made immortal once the global is set. Its count is set to one no check
// of uniqueness passes, so that a copy of the global's value that is changed
// is copied first (#1026), and never touched again (sable_retain and
// sable_release, and compiled code's inline forms, skip an object with the
// flag), and it is never released, so it is no longer one of
// the live objects a leak is counted from. What it keeps alive is no leak
// either: those objects are found at exit, by walking from the immortal
// ones, before anything is reported. What it holds is shared as a global's
// value is, as the first thread but the main one starts, or at once after
// that (share_held, tasks.c): the walk that shares stops at an immortal
// object, so it would never reach them.
static SableObject **immortals;
static int64_t immortal_count, immortal_capacity;

extern bool sable_threaded;
static void share_held(SableObject *object);

void sable_make_immortal(void *pointer) {
    SableObject *object = pointer;
    // A string literal is immortal already, and in read-only memory.
    if (object == NULL || (object->flags & SABLE_IMMORTAL)) {
        return;
    }

    __atomic_store_n(&object->strong, SABLE_IMMORTAL_COUNT, __ATOMIC_RELAXED);
    flags_set(object, SABLE_IMMORTAL);
    object_gone(object);
    spin_lock(&tracked_lock);
    if (immortal_count == immortal_capacity) {
        immortal_capacity = immortal_capacity < 16 ? 16 : immortal_capacity * 2;
        immortals = realloc(immortals, (size_t)immortal_capacity * sizeof(SableObject *));
        if (immortals == NULL) {
            sable_trap("out of memory");
        }
    }

    immortals[immortal_count++] = object;
    spin_unlock(&tracked_lock);
    if (__atomic_load_n(&sable_threaded, __ATOMIC_RELAXED)) {
        share_held(object);
    }
}

// The walk from the immortal objects: each live object found is taken out
// of the count, and its own references followed in turn.
static SableObject **reached;
static int64_t reached_count, reached_capacity;

static void reach_from_immortal(void *pointer) {
    SableObject *object = pointer;
    if (object == NULL || (object->flags & SABLE_IMMORTAL) || !set_contains(&leak_set, object)) {
        return;
    }

    set_remove(&leak_set, object);
    thread_count(&current_thread()->gone_objects, 1);
    if (reached_count == reached_capacity) {
        reached_capacity = reached_capacity < 64 ? 64 : reached_capacity * 2;
        reached = realloc(reached, (size_t)reached_capacity * sizeof(SableObject *));
        if (reached == NULL) {
            return;
        }
    }

    reached[reached_count++] = object;
}

static void forget_immortal_reach(void) {
    if (!tracking_all || immortal_count == 0) {
        return;
    }

    // Other threads may still run, as the program ends.
    spin_lock(&tracked_lock);
    visit_hook = reach_from_immortal;
    for (int64_t i = 0; i < immortal_count; i++) {
        visit_object(immortals[i]);
    }

    for (int64_t i = 0; i < reached_count; i++) {
        visit_object(reached[i]);
    }

    visit_hook = NULL;
    spin_unlock(&tracked_lock);
}
