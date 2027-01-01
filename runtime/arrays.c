// The Sable runtime: arrays — copy-on-write arrays, and strings joined from one.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Arrays ------------------------------------------------------------

// A counted buffer of elements, copied before it is changed while shared.
// The empty array is no buffer: a null pointer.
typedef struct SableArray {
    SableObject header;
    int64_t count;
    int64_t capacity;
    char *elements;
} SableArray;

_Static_assert(sizeof(SableArray) <= 40 && _Alignof(SableArray) <= 8, "an array's header is made in its class's blocks (array_alloc)");

// A slice: a view of a run of an array's elements (see "Slices" below).
typedef struct SableSlice {
    SableArray *buffer;
    int64_t start;
    int64_t count;
} SableSlice;

// ---- Arrays of a type known only at run time (#297) -------------------------

// An array of a type parameter's values, made by unspecialized generic code:
// its object metadata is made at run time from the element's type metadata,
// and its elements are copied, destroyed and visited by the element's value
// witnesses. The copy, destroy and visit entries name the functions below,
// which stand for that: the runtime's array code calls the witnesses instead
// (element_copy, element_destroy, element_visit), and nothing else calls them.
// With it, the array type's own metadata, [T] — an array's argument is its
// element — for generic code to pass on as a type argument. Each is made once
// per element type, kept for the program's life, and found again by it.
typedef struct SableArrayInstance {
    SableMetadata elements;            // the array object's metadata
    const SableTypeMetadata *element;  // the element's, which the witnesses take
    SableTypeMetadata type;            // the array type's, [T]
    const SableTypeMetadata *argument; // its one type argument: the element
    SableRef argument_ref;             // the same, as its metadata's arguments hold it
    SableTypeMetadata slice;           // a slice's of it, [T:], which has the same argument
    struct SableArrayInstance *next;
} SableArrayInstance;

// A slice's value witnesses: its buffer is one counted reference, and its
// start and count are bits. Defined with the slice, below.
static const SableValueWitnesses slice_witnesses;

static void witnessed_element_copy(void *destination, const void *source) {
    (void)destination;
    (void)source;
    sable_trap("an element copied without its type");
}

static void witnessed_element_destroy(void *element) {
    (void)element;
    sable_trap("an element destroyed without its type");
}

static void witnessed_element_visit(void *element) {
    (void)element;
    sable_trap("an element visited without its type");
}

static const SableTypeMetadata *witnessed_element(const SableMetadata *type) {
    return ((const SableArrayInstance *)(const void *)type)->element;
}

// What copies an array's element of a @noncopy type: nothing may. An array
// written while a slice holds its buffer would copy the elements, and both
// would then destroy each (#1046). At the write, whose place the compiled
// code has stored.
void sable_array_refuse_copy(void *destination, const void *source) {
    (void)destination;
    (void)source;
    trap_here("an array of @noncopy values changed while a slice of it is kept");
}

static void element_copy(const SableMetadata *type, void *destination, const void *source) {
    if (SABLE_AT(type->copy_element) == witnessed_element_copy) {
        const SableTypeMetadata *element = witnessed_element(type);
        SABLE_WITNESS(element, initialize_with_copy)(destination, (void *)source, element);
    } else if (SABLE_AT(type->copy_element) != NULL) {
        SABLE_AT(type->copy_element)(destination, source);
    } else {
        memcpy(destination, source, (size_t)type->element_size);
    }
}

// A run of elements copied to where none are yet: at once where each is
// copied by its bits, whether the array's type says so or its element's does.
static void elements_copy(const SableMetadata *type, char *destination, const char *source, int64_t count) {
    int64_t size = type->element_size;
    bool bits = SABLE_AT(type->copy_element) == NULL
                || (SABLE_AT(type->copy_element) == witnessed_element_copy && (witnessed_element(type)->flags & SABLE_TYPE_TRIVIAL) != 0);
    if (bits) {
        if (count > 0 && size > 0) {
            memcpy(destination, source, (size_t)(count * size));
        }

        return;
    }

    for (int64_t i = 0; i < count; i++) {
        element_copy(type, destination + i * size, source + i * size);
    }
}

static bool uniquely_held(const SableArray *array);

// A run of elements moved or copied to storage that holds none yet. They are
// moved where the buffer they are in is given up for it and nothing else
// holds it: it is left with none, and frees its room as it is let go of.
static void elements_take(const SableMetadata *type, char *destination, SableArray *buffer, int64_t start, int64_t count) {
    int64_t size = type->element_size;
    if (start != 0 || count != buffer->count || buffer->header.type == &sable_lent_array_metadata || !uniquely_held(buffer)) {
        elements_copy(type, destination, buffer->elements + start * size, count);
        return;
    }

    memcpy(destination, buffer->elements, (size_t)(count * size));
    buffer->count = 0;
}

static void element_destroy(const SableMetadata *type, void *element) {
    if (SABLE_AT(type->destroy_element) == witnessed_element_destroy) {
        const SableTypeMetadata *of = witnessed_element(type);
        SABLE_WITNESS(of, destroy)(element, of);
    } else if (SABLE_AT(type->destroy_element) != NULL) {
        SABLE_AT(type->destroy_element)(element);
    }
}

static void element_visit(const SableMetadata *type, void *element) {
    if (SABLE_AT(type->visit) == witnessed_element_visit) {
        const SableTypeMetadata *of = witnessed_element(type);
        SABLE_WITNESS(of, visit)(element, of);
    } else if (SABLE_AT(type->visit) != NULL) {
        SABLE_AT(type->visit)(element);
    }
}

void sable_array_destroy(void *pointer);
extern const SableValueWitnesses sable_reference_witnesses;

static SableArrayInstance *array_instances;

bool sable_is_name_wrapped(const SableTypeMetadata *type);

static SableArrayInstance *array_instance(const SableTypeMetadata *element) {
    for (SableArrayInstance *at = __atomic_load_n(&array_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (at->element == element) {
            return at;
        }
    }

    // Named as Sable writes it, as the compiler names one it knows
    // (TypeMetadata.displayName, #894): 'Int[]', 'Int[:]', '(() -> Int)[]'.
    SableArrayInstance *made = calloc(1, sizeof *made);
    const char *element_name = type_name_of(element) == NULL ? "" : type_name_of(element);
    size_t length = strlen(element_name);
    bool wrapped = sable_is_name_wrapped(element);
    size_t start = wrapped ? 1 : 0;
    size_t end = start + length + (wrapped ? 1 : 0);
    char *name = malloc(end + 3);
    char *slice_name = malloc(end + 4);
    if (made == NULL || name == NULL || slice_name == NULL) {
        sable_trap("out of memory");
    }

    if (wrapped) {
        name[0] = '(';
        name[end - 1] = ')';
    }

    memcpy(name + start, element_name, length);
    memcpy(slice_name, name, end);
    memcpy(name + end, "[]", 3);
    memcpy(slice_name + end, "[:]", 4);

    bool trivial = (element->flags & SABLE_TYPE_TRIVIAL) != 0;
    made->element = element;
    SABLE_PUT(made->elements.destroy, sable_array_destroy);
    SABLE_PUT(made->elements.name, name);
    made->elements.element_size = element->stride;
    SABLE_PUT(made->elements.copy_element, trivial ? NULL : witnessed_element_copy);
    SABLE_PUT(made->elements.destroy_element, trivial ? NULL : witnessed_element_destroy);
    made->elements.size = (int64_t)sizeof(SableArray);
    made->elements.alignment = (int64_t)_Alignof(SableArray);
    SABLE_PUT(made->elements.visit, trivial ? NULL : witnessed_element_visit);
    made->argument = element;
    sable_set_ref(&made->argument_ref, element);
    made->type.kind = SABLE_KIND_ARRAY;
    made->type.flags = made->slice.flags = element->flags & SABLE_TYPE_SENDABLE;
    sable_set_ref(&made->type.name, name);
    made->type.size = (int64_t)sizeof(void *);
    made->type.alignment = (int64_t)_Alignof(void *);
    made->type.stride = (int64_t)sizeof(void *);
    SABLE_PUT(made->type.witnesses, &sable_reference_witnesses);
    made->type.argument_count = 1;
    sable_set_ref(&made->type.arguments, &made->argument_ref);
    made->slice.kind = SABLE_KIND_SLICE;
    sable_set_ref(&made->slice.name, slice_name);
    made->slice.size = (int64_t)sizeof(SableSlice);
    made->slice.alignment = (int64_t)_Alignof(SableSlice);
    made->slice.stride = (int64_t)sizeof(SableSlice);
    SABLE_PUT(made->slice.witnesses, &slice_witnesses);
    made->slice.argument_count = 1;
    sable_set_ref(&made->slice.arguments, &made->argument_ref);

    // Another thread may have made one meanwhile: either serves, and both are kept.
    made->next = __atomic_load_n(&array_instances, __ATOMIC_ACQUIRE);
    while (!__atomic_compare_exchange_n(&array_instances, &made->next, made, true, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) {
    }

    return made;
}

// A call's cache of the instance for the element it was first asked about.
static SableArrayInstance *array_instance_cached(SableArrayInstance **cache, const SableTypeMetadata *element) {
    SableArrayInstance *known = __atomic_load_n(cache, __ATOMIC_ACQUIRE);
    if (known != NULL && known->element == element) {
        return known;
    }

    SableArrayInstance *found = array_instance(element);
    if (known == NULL) {
        __atomic_store_n(cache, found, __ATOMIC_RELEASE);
    }

    return found;
}

// The object metadata of an array of the element type: what array code is given.
const SableMetadata *sable_array_metadata(SableArrayInstance **cache, const SableTypeMetadata *element) {
    return &array_instance_cached(cache, element)->elements;
}

// The type metadata of an array of the element type, [T].
const SableTypeMetadata *sable_array_type(SableArrayInstance **cache, const SableTypeMetadata *element) {
    return &array_instance_cached(cache, element)->type;
}

// The type metadata of a slice of the element type, [T:].
const SableTypeMetadata *sable_slice_type(SableArrayInstance **cache, const SableTypeMetadata *element) {
    return &array_instance_cached(cache, element)->slice;
}

// An array literal that does not escape its frame (docs/04 §3.7) is made
// there whole: the header, and its elements after it at this offset, which
// the compiler's code stores. Counted as any array is, its last release
// destroys the elements and frees neither. Grown past them, its elements
// move to the heap; the header stays where it is.
enum { SABLE_FRAME_ELEMENTS = 48 };
_Static_assert(sizeof(SableArray) <= SABLE_FRAME_ELEMENTS, "a frame's array header fits before its elements");

static bool elements_in_frame(const SableArray *array) {
    return (object_flags(&array->header) & SABLE_STACK) && array->elements == (const char *)array + SABLE_FRAME_ELEMENTS;
}

void *sable_stack_array(void *memory, const SableMetadata *type, int64_t count) {
    SableArray *array = memory;
    memset(array, 0, sizeof *array);
    if (__builtin_expect(tracking, 0)) {
        memset((char *)memory + SABLE_FRAME_ELEMENTS, 0, (size_t)(count * type->element_size)); // as buffer_alloc_observed's
    }

    array->header.type = type;
    array->header.strong = 1;
    array->header.flags = SABLE_STACK;
    array->count = count;
    array->capacity = count;
    array->elements = (char *)memory + SABLE_FRAME_ELEMENTS;
    object_born(&array->header);
    return array;
}

// ---- Foreign arrays -------------------------------------------------------

// An array whose elements are memory C owns (Sable.Core's
// 'Element[](adopting:)' and 'withForeignArray'): 'count' plain values at an
// address, the array's own metadata copied into the object with this
// destroy. The memory is never freed, grown or moved by the runtime: its
// last release calls 'release' with 'context' (none for memory only lent
// for a call). A write is made in place while the array is the only
// reference to its buffer, as any array's is; anything that would grow it
// first moves the elements to memory of the runtime's, releasing C's then,
// and from then on it is an array as any other (`owned`).
typedef struct ForeignArray {
    SableArray array;
    SableMetadata metadata;
    void (*release)(void *context);
    void *context;
    bool owned;
} ForeignArray;

// The release of memory lent for a call (withForeignArray), which stays C's:
// 'context' is where the lend keeps the array it lent, and is told that none
// has C's memory any more. It holds no reference, which would have every
// write by the body copy the array first.
static void foreign_lend_over(void *context) {
    *(ForeignArray **)context = NULL;
}

// What sable_array_foreign is given as the release of memory only lent.
enum { FOREIGN_LENT = -1 };

static void foreign_array_destroy(void *pointer) {
    ForeignArray *foreign = pointer;
    if (foreign->owned) {
        buffer_free(foreign->array.elements, foreign->array.capacity * foreign->metadata.element_size);
    } else if (foreign->release != NULL) {
        foreign->release(foreign->context);
    }
}

static bool is_foreign(const SableArray *array) {
    return SABLE_AT(array->header.type->destroy) == foreign_array_destroy;
}

// The runtime's own room for a foreign array's elements, C's let go of:
// before the array grows, or as a lent buffer's call ends with copies of the
// array still about.
static void foreign_take_over(SableArray *array) {
    ForeignArray *foreign = (ForeignArray *)array;
    int64_t size = foreign->metadata.element_size;
    char *own = buffer_alloc(elements_size(array->capacity, size));
    memcpy(own, array->elements, (size_t)(array->count * size));
    array->elements = own;
    if (foreign->release != NULL) {
        foreign->release(foreign->context);
    }
    foreign->release = NULL;
    foreign->owned = true;
}

// An array of 'count' plain values of 'size' bytes each (copied and
// destroyed as their bits) at 'elements', which C owns, written to '*cell'
// (an uninitialized slot of the array's type, which the library then takes
// the array from): 'release(context)' is called when its last reference
// goes, if given. Its metadata is its own, in the object. For FOREIGN_LENT
// the array is kept in the word after the cell too, for sable_array_foreign_end.
// (The addresses are integers, as the library passes them.)
void sable_array_foreign(int64_t at, int64_t start, int64_t count, int64_t size, int64_t alignment, int64_t releasing, int64_t context_at) {
    void **cell = (void **)(intptr_t)at;
    void *elements = (void *)(intptr_t)start;
    bool lent = releasing == FOREIGN_LENT;
    void (*release)(void *) = lent ? foreign_lend_over : (void (*)(void *))(intptr_t)releasing;
    void *context = lent ? cell + 1 : (void *)(intptr_t)context_at;
    if (count < 0 || size <= 0 || (count > 0 && elements == NULL)) {
        trap_here("a foreign array of no memory, a negative count or no size");
    }

    if (alignment <= 0 || ((uintptr_t)elements & (uintptr_t)(alignment - 1)) != 0) {
        trap_here("a foreign array's elements are not aligned for their type");
    }

    static const SableMetadata foreign_metadata = {
        foreign_array_destroy, "[foreign]", 1, NULL, NULL, sizeof(ForeignArray), _Alignof(ForeignArray), NULL, NULL,
    };
    ForeignArray *foreign = sable_alloc(&foreign_metadata, (int64_t)sizeof(ForeignArray));
    foreign->metadata = (SableMetadata){ .element_size = size, .size = sizeof(ForeignArray), .alignment = _Alignof(ForeignArray) };
    SABLE_PUT(foreign->metadata.destroy, foreign_array_destroy);
    SABLE_PUT(foreign->metadata.name, "[foreign]");
    foreign->array.header.type = &foreign->metadata;
    foreign->array.elements = elements;
    foreign->array.count = count;
    foreign->array.capacity = count;
    foreign->release = release;
    foreign->context = context;
    foreign->owned = false;
    if (lent) {
        cell[1] = foreign;
    }

    *cell = count == 0 ? NULL : &foreign->array;
    if (count == 0) {
        // The empty array is no buffer: C's memory is let go of at once.
        sable_release(foreign);
    }
}

// The end of a lend of C's memory: the array moved out of '*cell', the
// call's own reference, goes. If the one that was lent, in the word
// after the cell, still has C's memory then, something the body kept holds it,
// whatever the body left in the cell: its elements are moved to the
// runtime's own, so that what was kept stays good once C has its memory
// back. (A copy of it kept by another thread is not safe: lent memory is the
// thread's it was lent to.)
void sable_array_foreign_end(int64_t at) {
    void **cell = (void **)(intptr_t)at;
    SableArray *array = *cell;
    *cell = NULL;
    sable_release(array);
    ForeignArray *lent = cell[1];
    if (lent != NULL) {
        foreign_take_over(&lent->array);
    }
}

// ---- Region arrays --------------------------------------------------------

// A growable array held in a region ('arena.alloc(Token[]())', docs/02
// §2.1): compiled code hands the array it moved into the region's memory to
// sable_region_array, which makes it one of these. Its header is counted on
// the heap as any array's is — a copy of the array, a slice of it, may be
// kept past the region — and its elements are in the region's memory,
// bumped there: growing takes a new block of the region and leaves the old
// one (poisoned under SABLE_CHECK_REGIONS, and guarded as any value in the
// region is), and nothing but the region frees them, as it ends, resets or
// a nested block of it ends. The header says so by SABLE_REGION_ELEMENTS,
// which only the slow paths test — growing, the last release, sharing — so
// that a heap array's are as they were and the fast paths compiled code
// takes inline are the same for both. Its last release destroys its
// elements, as any array's does (a loop that trivially destructible
// elements skip), and takes its entry out of the region's list.
//
// What is still held as its memory is given back — a copy kept outside the
// region, a slice — is moved to the heap then (region_arrays_leave), and is
// an array as any other from then on. A copy written to while shared is
// copied to the heap, as any array's is (copy-on-write), as is one grown in
// a nested block of its region, which gives its memory back first, or
// shared with another thread, as a region is the thread's that made it.
typedef struct RegionArray {
    SableArray array;
    SableRegion *region;
    struct RegionArray *older, *newer; // the region's list of them
} RegionArray;

static void share_copy(SableArray *copy, const SableArray *array);

static inline bool in_region(const SableArray *array) {
    return (object_flags(&array->header) & SABLE_REGION_ELEMENTS) != 0;
}

// Out of its region's list: no longer the region's to move out.
static void region_array_forget(RegionArray *held) {
    if (held->newer != NULL) {
        held->newer->older = held->older;
    } else {
        held->region->arrays = held->older;
    }

    if (held->older != NULL) {
        held->older->newer = held->newer;
    }

    flags_clear(&held->array.header, SABLE_REGION_ELEMENTS);
}

// The elements moved to the heap's memory, kept as they are.
static void region_array_move_out(RegionArray *held) {
    SableArray *array = &held->array;
    int64_t size = array->header.type->element_size;
    char *own = array->capacity == 0 ? NULL : buffer_alloc(array->capacity * size);
    if (array->count > 0 && size > 0) {
        memcpy(own, array->elements, (size_t)(array->count * size));
    }

    array->elements = own;
}

static void region_arrays_leave(SableRegion *region) {
    bool moved = false;
    while (region->arrays != NULL) {
        RegionArray *held = region->arrays;
        region_array_move_out(held);
        region_array_forget(held);
        moved = true;
    }

    // Before the region's memory goes.
    if (__builtin_expect(moved && tracking, 0)) {
        walks_passed();
    }
}

// A block's arrays made its pool's, whose memory they are in from now on.
static void region_arrays_give(SableRegion *region, SableRegion *to) {
    RegionArray *last = NULL;
    for (RegionArray *held = region->arrays; held != NULL; held = held->older) {
        held->region = to;
        last = held;
    }

    if (last != NULL) {
        last->older = to->arrays;
        if (to->arrays != NULL) {
            to->arrays->newer = last;
        }

        to->arrays = region->arrays;
        region->arrays = NULL;
    }
}

// A region array about to be reached by another thread: on the heap first.
// (tasks.c's, which a minimal runtime leaves out.)
__attribute__((unused)) static void region_array_share(SableObject *object) {
    if ((object_flags(object) & SABLE_REGION_ELEMENTS) && SABLE_AT(object->type->destroy) == sable_array_destroy) {
        RegionArray *held = (RegionArray *)(void *)object;
        region_array_move_out(held);
        region_array_forget(held);
    }
}

// The size, where the region's sums of it (twice it, and some bytes more) fit.
static int64_t region_size(int64_t size) {
    if ((uint64_t)size > SIZE_MAX / 4) {
        no_memory();
    }

    return size;
}

// Room for 'size' bytes of elements in the region: none for none.
static char *region_elements(SableRegion *region, int64_t size) {
    char *elements = size == 0 ? NULL : sable_region_alloc(region, region_size(size), NULL, NULL);
    if (__builtin_expect(tracking && elements != NULL, 0)) {
        memset(elements, 0, (size_t)size); // as buffer_alloc_observed's
    }

    return elements;
}

// An array of the region, empty, with room for 'capacity' elements.
static SableArray *region_array_make(SableRegion *region, const SableMetadata *type, int64_t capacity) {
    RegionArray *held = sable_alloc(type, (int64_t)sizeof(RegionArray));
    held->array.header.flags |= SABLE_REGION_ELEMENTS;
    held->region = region;
    held->older = region->arrays;
    if (held->older != NULL) {
        held->older->newer = held;
    }
    region->arrays = held;
    held->array.elements = region_elements(region, elements_size(capacity, type->element_size));
    held->array.capacity = capacity;
    return &held->array;
}

// The array at '*slot', which 'arena.alloc' has just moved into the region's
// memory, made the region's: its elements moved to the region — or copied,
// where another reference shares its buffer — and from then on grown there.
void sable_region_array(void *pointer, SableArray **slot, const SableMetadata *type) {
    SableRegion *region = pointer;
    SableArray *array = *slot;
    if (array != NULL && in_region(array)) {
        return;
    }

    int64_t count = array == NULL ? 0 : array->count;
    SableArray *made = region_array_make(region, type, count);
    if (array != NULL) {
        if (uniquely_held(array)) {
            if (count > 0 && type->element_size > 0) {
                memcpy(made->elements, array->elements, (size_t)(count * type->element_size));
            }

            // Moved: the old buffer goes with nothing left in it to destroy.
            array->count = 0;
        } else {
            elements_copy(type, made->elements, array->elements, count);
        }

        made->count = count;
        share_copy(made, array);
        sable_release(array);
    }

    *slot = made;
}

// Whether the block of 'old' bytes at 'at' is the last the region bumped and
// has room after it to be 'size': it is then made so, as nothing follows it.
// (Not where regions are checked, which puts guard bytes after it.)
static bool region_grow_in_place(SableRegion *region, char *at, int64_t old, int64_t size) {
    SableChunk *chunk = region->chunk;
    if (at == NULL || region->checking || chunk == NULL) {
        return false;
    }

    size_t from = ((size_t)old + 15) & ~(size_t)15, to = ((size_t)size + 15) & ~(size_t)15;
    if (at + from != chunk->bytes + chunk->used || chunk->used - from + to > chunk->size) {
        return false;
    }

    chunk->used = chunk->used - from + to;
    return true;
}

// A region array's elements given room for 'size' bytes, keeping the first
// 'old': where it is, when it is the last thing in the region and there is
// room after it; else a new block of the region, the old one left to it; or,
// while the region is lent to a nested block, the heap's, as the block gives
// back its memory before the array goes.
static char *region_array_grow(SableArray *array, int64_t old, int64_t size) {
    RegionArray *held = (RegionArray *)array;
    SableRegion *region = held->region;
    int64_t kept = old < size ? old : size;
    char *grown;
    if (region->lent != NULL) {
        grown = buffer_alloc(size);
        region_array_forget(held);
    } else if (region_grow_in_place(region, array->elements, old, region_size(size))) {
        return array->elements;
    } else {
        grown = region_elements(region, size);
    }

    if (kept > 0) {
        memcpy(grown, array->elements, (size_t)kept);
    }

    char *from = array->elements;
    array->elements = grown;
    if (__builtin_expect(tracking, 0)) {
        walks_passed();
    }

    if (region->checking && old > 0) {
        memset(from, REGION_POISON, (size_t)old);
    }

    return grown;
}

// The elements given room for 'size' bytes, keeping the first 'old': out of
// the frame, the first time an array made there grows; out of C's memory,
// the first time a foreign one does; into a new block of its region, for a
// region array.
static char *resize_elements(SableArray *array, int64_t old, int64_t size) {
    if (in_region(array)) {
        return region_array_grow(array, old, size);
    }

    if (is_foreign(array) && !((ForeignArray *)array)->owned) {
        ForeignArray *foreign = (ForeignArray *)array;
        char *own = buffer_alloc(size);
        memcpy(own, array->elements, (size_t)(old < size ? old : size));
        if (foreign->release != NULL) {
            foreign->release(foreign->context);
        }
        foreign->release = NULL;
        foreign->owned = true;
        return own;
    }

    if (!elements_in_frame(array)) {
        return buffer_resize(array->elements, old, size);
    }

    char *grown = buffer_alloc(size);
    memcpy(grown, array->elements, (size_t)(old < size ? old : size));
    return grown;
}

// ---- Mapped arrays --------------------------------------------------------

// An array of a file's bytes mapped into memory (MappedFile): its elements
// are the mapping, and its capacity the mapping's length. Its last release
// unmaps them. It is never the only reference to its buffer, whatever its
// count says — the mapping is not the array's to grow or free — so a
// change to it is made to a copy, as a change to a shared array is: its
// bytes are written through the runtime's calls alone. Its elements start
// 'lead' bytes into the mapping, which begins at a multiple of
// file_map_granularity in the file while the array begins where asked.
typedef struct MappedArray {
    SableArray array;
    int64_t lead;
} MappedArray;

static void mapped_array_destroy(void *pointer) {
    MappedArray *mapped = pointer;
    file_unmap(mapped->array.elements - mapped->lead, mapped->array.capacity + mapped->lead);
}

static const SableMetadata mapped_metadata = {
    mapped_array_destroy, "[U8]", 1, NULL, NULL, sizeof(MappedArray), _Alignof(MappedArray), NULL, NULL,
};
// One mapped to be written: its bytes may be changed in place by
// sable_file_map_store.
static const SableMetadata mapped_writable_metadata = {
    mapped_array_destroy, "[U8]", 1, NULL, NULL, sizeof(MappedArray), _Alignof(MappedArray), NULL, NULL,
};

static bool is_mapped(const SableArray *array) {
    return array->header.type == &mapped_metadata || array->header.type == &mapped_writable_metadata;
}

// Whether the array is the only reference to a buffer it may change: never
// so for an immortal one, whose count is not one.
static bool uniquely_held(const SableArray *array) {
    return strong_count(&array->header) == 1 && !is_mapped(array);
}

void sable_array_destroy(void *pointer) {
    SableArray *array = pointer;
    const SableMetadata *type = array->header.type;
    if (SABLE_AT(type->destroy_element) != NULL) {
        for (int64_t i = 0; i < array->count; i++) {
            element_destroy(type, array->elements + i * type->element_size);
        }
    }

    // Out of sight of a walk of the heap before they are freed.
    char *elements = array->elements;
    if (__builtin_expect(tracking && SABLE_AT(type->visit) != NULL, 0)) {
        array->count = 0;
        walks_passed();
    }

    // A frame's elements or a region's are not the heap's to free.
    uint32_t flags = object_flags(&array->header);
    if (__builtin_expect((flags & (SABLE_STACK | SABLE_REGION_ELEMENTS)) != 0, 0)) {
        if (flags & SABLE_REGION_ELEMENTS) {
            region_array_forget((RegionArray *)array);
            return;
        }

        if (elements_in_frame(array)) {
            return;
        }
    }

    buffer_free(elements, array->capacity * type->element_size);
}

int64_t sable_array_count(const SableArray *array) {
    return array == NULL ? 0 : array->count;
}

void *sable_array_element(const SableArray *array, int64_t index) {
    if (array == NULL || index < 0 || index >= array->count) {
        trap_here("array index out of range");
    }

    return array->elements + index * array->header.type->element_size;
}

// A buffer reachable from more than one thread holds only what is counted
// atomically (SABLE_SHARED): what is put into one is shared first. Compiled
// code shares the element it stores (LlvmEmitter's ShareIntoArray); these
// are the elements copied in here.
static void share_run(const SableMetadata *type, char *elements, int64_t count);

static inline void share_stored(const SableArray *array, const SableMetadata *type, char *elements, int64_t count) {
    if ((object_flags(&array->header) & SABLE_SHARED) != 0 && SABLE_AT(type->visit) != NULL) {
        share_run(type, elements, count);
    }
}

// A copy of a buffer that takes its place: shared if it was, as what it is
// held by may be. What it holds is shared already.
static void share_copy(SableArray *copy, const SableArray *array) {
    if ((object_flags(&array->header) & SABLE_SHARED) != 0) {
        flags_set(&copy->header, SABLE_SHARED);
    }
}

// The same where objects are tracked and a walk of the heap may be reading
// the elements (visit_object): the old ones are freed once it sees the new.
__attribute__((noinline, cold)) static void array_resize_walked(SableArray *array, int64_t capacity, int64_t size) {
    int64_t old = array->capacity * size, room = elements_size(capacity, size);
    int64_t kept = old < room ? old : room;
    char *from = array->elements;
    bool ours = !elements_in_frame(array);
    if (in_region(array) || (ours && from != NULL && buffer_class(old) != 0 && buffer_class(old) == buffer_class(room))) {
        array->elements = resize_elements(array, old, room);
        if (room > old) {
            memset(array->elements + old, 0, (size_t)(room - old));
        }
    } else {
        char *grown = buffer_alloc(room);
        if (kept > 0) {
            memcpy(grown, from, (size_t)kept);
        }

        array->elements = grown;
        walks_passed();
        if (ours) {
            buffer_free(from, old);
        }
    }

    array->capacity = capacity;
}

// The array's buffer given room for 'capacity' elements.
static inline void array_resize(SableArray *array, int64_t capacity, int64_t size) {
    if (__builtin_expect(tracking && SABLE_AT(array->header.type->visit) != NULL, 0)) {
        array_resize_walked(array, capacity, size);
        return;
    }

    array->elements = resize_elements(array, array->capacity * size, elements_size(capacity, size));
    array->capacity = capacity;
}

// A copy of the array's first 'kept' elements, with room for 'capacity', in
// its place at '*slot', the other references keeping it.
static SableArray *replace_by_copy(SableArray **slot, const SableMetadata *type, int64_t kept, int64_t capacity) {
    SableArray *array = *slot, *copy = array_alloc(type);
    copy->elements = buffer_alloc(elements_size(capacity, type->element_size));
    copy->capacity = capacity;
    elements_copy(type, copy->elements, array->elements, kept);
    copy->count = kept;
    share_copy(copy, array);
    sable_release(array);
    *slot = copy;
    return copy;
}

// The array at '*slot', made the only reference to its buffer, so that it
// can be changed: a fresh one for the empty array, a copy of a shared one.
static SableArray *unique(SableArray **slot, const SableMetadata *type, int64_t room) {
    SableArray *array = *slot;
    if (array != NULL && uniquely_held(array)) {
        return array;
    }

    if (array != NULL) {
        return replace_by_copy(slot, type, array->count, array->count + room);
    }

    return *slot = array_alloc(type);
}

// No longer marked shared, if this is the only reference to the buffer:
// what a pool other threads reach calls on a buffer it has just taken out
// into a local (BufferPool's rentKept, #749), which no other thread can
// reach. A count of one, read with an acquire, is every other thread's
// releases seen. What the buffer holds stays shared, as a buffer that is
// not may hold; stored anywhere another thread reaches, it is shared again.
// A foreign array's elements are shared with who made them, whom no count
// knows: they are moved to the runtime's own memory, C's let go of.
void sable_array_unshare(SableArray *array) {
    if (array != NULL && strong_count(&array->header) == 1) {
        flags_clear(&array->header, SABLE_SHARED);
        if (is_foreign(array) && !((ForeignArray *)array)->owned) {
            foreign_take_over(array);
        }
    }
}

// Made the only reference to its buffer, before a loop that writes it in
// place: the empty array stays empty, and the loop's index checks trap.
SABLE_SLOW void sable_array_make_unique(SableArray **slot, const SableMetadata *type) {
    if (*slot != NULL && !uniquely_held(*slot)) {
        unique(slot, type, 0);
    }
}

// The fewest elements an array grown by appending has room for: four, or
// as many as 32 bytes hold. Its elements have a block of 32 bytes at least,
// as when that was the smallest class, so that the first appends of a few
// bytes at a time grow them in place; the 16-byte class (memory.c) is for
// elements whose number is asked for, as a reserve's.
static inline int64_t growth_least(int64_t size) {
    return size > 0 && size < 8 ? 32 / size : 4;
}

// Room for one more element at the end; the caller stores it.
SABLE_SLOW void *sable_array_append_slot(SableArray **slot, const SableMetadata *type) {
    SableArray *array = unique(slot, type, 1);
    if (array->count == array->capacity) {
        int64_t size = type->element_size;
        array_resize(array, array->capacity < 4 ? growth_least(size) : array->capacity * 2, size);
    }

    return array->elements + array->count++ * type->element_size;
}

// A frame array with no runtime header (StackHeaders.findArrays: one that
// grows), in 'slot', given room for 'capacity' elements. 'room' is where they
// start in the frame, which is never freed. They move to a buffer of their
// own, which the frame's header points to, or that buffer is resized. Where
// every object is tracked (sable_heap_tracked, for the heap's snapshots) they
// move instead to an array of the heap, the slot's from then on: one as any
// other, which the snapshots see holding them and a release lets go of. Its
// header is the frame's in layout, so what reads the frame's reads it.
static void frame_array_resize(SableArray **slot, const SableMetadata *type, SableArray *frame, const char *room, int64_t capacity) {
    SableArray *array = *slot;
    int64_t size = type->element_size;
    if (array != frame) {
        array_resize(array, capacity, size);
        return;
    }

    if (sable_heap_tracked) {
        SableArray *heap = array_alloc(type);
        heap->elements = buffer_alloc(elements_size(capacity, size));
        memcpy(heap->elements, frame->elements, (size_t)(frame->count * size));
        heap->count = frame->count;
        heap->capacity = capacity;
        if (frame->elements != room) {
            buffer_free(frame->elements, frame->capacity * size);
            frame->elements = (char *)room;
        }

        *slot = heap;
        return;
    }

    if (frame->elements == room) {
        char *grown = buffer_alloc(elements_size(capacity, size));
        memcpy(grown, frame->elements, (size_t)(frame->count * size));
        frame->elements = grown;
    } else {
        frame->elements = buffer_resize(frame->elements, frame->capacity * size, elements_size(capacity, size));
    }

    frame->capacity = capacity;
}

// Its elements filling its room, room for one more, by the rule any append
// grows an array by. Leaving the frame's room, which holds as many as fit in
// its bytes (5 of 24), it is given what an array of the heap would have by
// then (8), not twice the room (10): doubled from there, the room would
// outgrow the heap's by as much as the two differ (1280 for 1024), and an
// array its own frame keeps would take more than one the heap held (#807).
SABLE_SLOW void sable_frame_array_grow(SableArray **slot, const SableMetadata *type, SableArray *frame, const char *room) {
    int64_t capacity = (*slot)->capacity;
    int64_t grown = growth_least(type->element_size);
    if (*slot == frame && frame->elements == room) {
        while (grown <= capacity) {
            grown *= 2;
        }
    } else if (capacity >= 4) {
        grown = capacity * 2;
    }

    frame_array_resize(slot, type, frame, room, grown);
}

// Room for at least 'minimum' elements in all (sable_array_reserve).
void sable_frame_array_reserve(SableArray **slot, const SableMetadata *type, SableArray *frame, const char *room, int64_t minimum) {
    if (minimum > (*slot)->capacity) {
        frame_array_resize(slot, type, frame, room, minimum);
    }
}

// The first 'count' elements kept and the rest destroyed (sable_array_truncate),
// of the array the slot holds, in the frame or moved to the heap: the only
// reference to it either way.
void sable_frame_array_truncate(SableArray *array, const SableMetadata *type, int64_t count) {
    if (count < 0 || count > array->count) {
        trap_here("array index out of range");
    }

    if (SABLE_AT(type->destroy_element) != NULL) {
        for (int64_t i = count; i < array->count; i++) {
            element_destroy(type, array->elements + i * type->element_size);
        }
    }

    array->count = count;
}

// Room for so many elements more in a frame array, grown as
// sable_array_append_all grows an array. Leaving the frame's room, it is grown
// from what it holds, as an array of the heap holding as many, its capacity
// its count, would be: not by half the room again, which an array of the
// heap never had (19 Ints appended to '[]' took 24, not 19), as
// sable_frame_array_grow does for one element (#807).
static void frame_array_make_room(SableArray **slot, const SableMetadata *type, SableArray *frame, const char *room, int64_t count) {
    SableArray *array = *slot;
    if (array->count + count > array->capacity) {
        int64_t held = array == frame && frame->elements == room ? array->count : array->capacity;
        int64_t wanted = held + held / 2;
        wanted = wanted < array->count + count ? array->count + count : wanted;
        frame_array_resize(slot, type, frame, room, wanted < 4 ? 4 : wanted);
    }
}

// A run of another array's elements added at the end, each copied. The run is
// never its own: one that is sliced and grows is moved to the heap before it
// grows while a slice holds it (StackHeaders.findArrays).
void sable_frame_array_append_all(SableArray **slot, const SableMetadata *type, SableArray *frame, const char *room, const SableArray *buffer, int64_t start, int64_t count) {
    if (count == 0) {
        return;
    }

    frame_array_make_room(slot, type, frame, room, count);
    int64_t size = type->element_size;
    SableArray *array = *slot;
    elements_copy(type, array->elements + array->count * size, buffer->elements + start * size, count);
    array->count += count;
}

// The same, of a run given up: moved where it can be (elements_take), and
// the buffer it is in let go of.
void sable_frame_array_append_taken(SableArray **slot, const SableMetadata *type, SableArray *frame, const char *room, SableArray *buffer, int64_t start, int64_t count) {
    if (count != 0) {
        frame_array_make_room(slot, type, frame, room, count);
        SableArray *array = *slot;
        elements_take(type, array->elements + array->count * type->element_size, buffer, start, count);
        array->count += count;
    }

    sable_release(buffer);
}

// So many holes added at the end (sable_array_append_holes), which a loop
// then writes.
void sable_frame_array_append_holes(SableArray **slot, const SableMetadata *type, SableArray *frame, const char *room, int64_t count) {
    if (count < 0) {
        trap_here("cannot append a negative number of elements");
    }

    if (count == 0) {
        return;
    }

    int64_t size = type->element_size;
    if (count > INT64_MAX / 4 / (size > 0 ? size : 1) - (*slot)->count) {
        trap_here("cannot append so many elements");
    }

    frame_array_make_room(slot, type, frame, room, count);
    SableArray *array = *slot;
    if (SABLE_AT(type->copy_element) != NULL) {
        memset(array->elements + array->count * size, 0, (size_t)(count * size));
    }

    array->count += count;
}

// A frame array with no runtime header that its slices hold
// (StackHeaders.findArrays), in 'slot', written while a slice still does:
// its elements copied to an array of the heap the slot holds from then on,
// so that the slices see the frame's as they were. The frame's count of
// its holders is the compiler's to lower.
SABLE_SLOW void sable_frame_array_copy(SableArray **slot, const SableMetadata *type) {
    SableArray *frame = *slot;
    int64_t size = type->element_size;
    SableArray *heap = array_alloc(type);
    heap->elements = frame->count == 0 ? NULL : buffer_alloc(frame->count * size);
    elements_copy(type, heap->elements, frame->elements, frame->count);
    heap->count = frame->count;
    heap->capacity = frame->count;
    *slot = heap;
}

// The buffer such an array's elements moved to, freed as it is destroyed.
void sable_frame_array_free(SableArray *array, int64_t element_size) {
    buffer_free(array->elements, array->capacity * element_size);
}

SABLE_SLOW void *sable_array_mutable_element(SableArray **slot, const SableMetadata *type, int64_t index) {
    if (*slot == NULL || index < 0 || index >= (*slot)->count) {
        trap_here("array index out of range");
    }

    SableArray *array = unique(slot, type, 0);
    return array->elements + index * type->element_size;
}

int64_t sable_array_capacity(const SableArray *array) {
    return array == NULL ? 0 : array->capacity;
}

// Room for at least 'minimum' elements in all, so that appends up to it do
// not grow the buffer. Asking for no more than it holds changes nothing. An
// array that shares its buffer is copied for more, whatever room the buffer
// has, which is as much the other references': into one of the size asked.
void sable_array_reserve(SableArray **slot, const SableMetadata *type, int64_t minimum) {
    int64_t held = sable_array_count(*slot);
    if (minimum <= held) {
        return;
    }

    SableArray *array = unique(slot, type, minimum - held);
    if (array->capacity < minimum) {
        array_resize(array, minimum, type->element_size);
    }
}

// The first 'count' elements kept and the rest destroyed, the buffer and its
// room kept, so the array can be filled again without growing: what a
// pooled buffer is emptied with. The array made the only reference to it: of
// a shared one the elements kept are copied, with room for no more, or where
// none is kept with as much room as there was.
void sable_array_truncate(SableArray **slot, const SableMetadata *type, int64_t count) {
    if (*slot == NULL) {
        if (count != 0) {
            trap_here("array index out of range");
        }
        return;
    }
    if (count < 0 || count > (*slot)->count) {
        trap_here("array index out of range");
    }

    SableArray *array = *slot;
    if (!uniquely_held(array)) {
        replace_by_copy(slot, type, count, count == 0 ? array->capacity : count);
        return;
    }

    if (SABLE_AT(type->destroy_element) != NULL) {
        for (int64_t i = count; i < array->count; i++) {
            element_destroy(type, array->elements + i * type->element_size);
        }
    }
    array->count = count;
}

// The string's UTF-8 bytes [from, to) added at the end of a byte array,
// copied at once: the array made the only reference to its buffer, grown
// by half again at least, as appending one at a time grows it.
void sable_array_append_utf8(SableArray **slot, const SableMetadata *type, const SableString *text, int64_t from, int64_t to) {
    if (from < 0 || to < from || to > text->length) {
        trap_here("UTF-8 offsets out of range");
    }

    int64_t length = to - from;
    if (length == 0) {
        return;
    }

    SableArray *array = unique(slot, type, length);
    if (array->count + length > array->capacity) {
        int64_t wanted = array->capacity + array->capacity / 2;
        wanted = wanted < array->count + length ? array->count + length : wanted;
        array_resize(array, wanted < 16 ? 16 : wanted, 1);
    }

    memcpy(array->elements + array->count, text->bytes + from, (size_t)length);
    array->count += length;
}

// The array at '*slot', made the only reference to its buffer, with room for
// 'count' more elements at its end: grown by half as much again at least,
// so that adding a few at a time copies each a bounded number of times.
static SableArray *with_room(SableArray **slot, const SableMetadata *type, int64_t count) {
    int64_t size = type->element_size;
    SableArray *array = unique(slot, type, count);
    if (array->count + count > array->capacity) {
        int64_t wanted = array->capacity + array->capacity / 2;
        wanted = wanted < array->count + count ? array->count + count : wanted;
        array_resize(array, wanted < 4 ? 4 : wanted, size);
    }

    return array;
}

// The elements of a run of another array added at the end, each copied: the
// buffer it is in is held by the slice that views it, so an array's own run
// is added to a copy of the array.
void sable_array_append_all(SableArray **slot, const SableMetadata *type, const SableArray *buffer, int64_t start, int64_t count) {
    if (count == 0) {
        return;
    }

    const char *source = buffer->elements + start * type->element_size;
    SableArray *array = with_room(slot, type, count);
    char *added = array->elements + array->count * type->element_size;
    elements_copy(type, added, source, count);
    share_stored(array, type, added, count);
    array->count += count;
}

// The same, of a run given up: its elements moved where nothing else holds
// the buffer it is in (elements_take), which is let go of.
void sable_array_append_taken(SableArray **slot, const SableMetadata *type, SableArray *buffer, int64_t start, int64_t count) {
    if (count != 0) {
        SableArray *array = with_room(slot, type, count);
        char *added = array->elements + array->count * type->element_size;
        elements_take(type, added, buffer, start, count);
        share_stored(array, type, added, count);
        array->count += count;
    }

    sable_release(buffer);
}

// 'count' holes added at the end at once: zeros, which destroying, copying
// and sharing an element pass over, as they do an object's field not set yet.
void sable_array_append_holes(SableArray **slot, const SableMetadata *type, int64_t count) {
    if (count < 0) {
        trap_here("cannot append a negative number of elements");
    }

    if (count == 0) {
        return;
    }

    int64_t size = type->element_size;
    int64_t held = *slot == NULL ? 0 : (*slot)->count;
    if (count > INT64_MAX / 4 / (size > 0 ? size : 1) - held) {
        trap_here("cannot append so many elements");
    }

    SableArray *array = with_room(slot, type, count);
    if (SABLE_AT(type->copy_element) != NULL) {
        memset(array->elements + array->count * size, 0, (size_t)(count * size));
    }

    array->count += count;
}

// So many bytes at an address added at the end of a byte array, grown as
// appending them one at a time grows it.
void sable_array_append_raw(SableArray **slot, const SableMetadata *type, const void *source, int64_t count) {
    if (count < 0) {
        trap_here("cannot append a negative number of elements");
    }

    if (count == 0) {
        return;
    }

    SableArray *array = with_room(slot, type, count);
    memcpy(array->elements + array->count, source, (size_t)count);
    array->count += count;
}

// 'count' copies of the element at 'value' written to the storage at
// 'start', which holds none yet. A trivial element is copied as bytes — by
// memset when its bytes are all one, as a byte's always are, else by
// doubling memcpy — and any other by its copy witness, once for each.
static void fill_copies(const SableMetadata *type, char *start, const void *value, int64_t count) {
    int64_t size = type->element_size;
    if (SABLE_AT(type->copy_element) != NULL) {
        for (int64_t i = 0; i < count; i++) {
            element_copy(type, start + i * size, value);
        }
    } else if (size > 0) {
        const unsigned char *bytes = value;
        bool same = true;
        for (int64_t i = 1; i < size && same; i++) {
            same = bytes[i] == bytes[0];
        }

        if (same) {
            memset(start, bytes[0], (size_t)(count * size));
        } else {
            memcpy(start, value, (size_t)size);
            int64_t done = 1;
            while (done < count) {
                int64_t run = done < count - done ? done : count - done;
                memcpy(start + done * size, start, (size_t)(run * size));
                done += run;
            }
        }
    }
}

// 'count' copies of the element at 'value' added at the end at once
// (fill_copies): the array made the only reference to its buffer, grown as
// appending them one at a time grows it.
void sable_array_append_repeating(SableArray **slot, const SableMetadata *type, const void *value, int64_t count) {
    if (count < 0) {
        trap_here("cannot append a negative number of elements");
    }

    if (count == 0) {
        return;
    }

    // No buffer is this long: checked before the sizes below can overflow.
    int64_t size = type->element_size;
    int64_t held = *slot == NULL ? 0 : (*slot)->count;
    if (count > INT64_MAX / 4 / (size > 0 ? size : 1) - held) {
        trap_here("cannot append so many elements");
    }

    SableArray *array = with_room(slot, type, count);

    char *start = array->elements + array->count * size;
    fill_copies(type, start, value, count);
    if (SABLE_AT(type->copy_element) != NULL) {
        share_stored(array, type, start, 1);
    }

    array->count += count;
}

// The last element, moved out: the caller loads it, and owns it.
SABLE_SLOW void *sable_array_remove_last(SableArray **slot, const SableMetadata *type) {
    if (*slot == NULL || (*slot)->count == 0) {
        trap_here("removeLast of an empty array");
    }

    SableArray *array = unique(slot, type, 0);
    return array->elements + --array->count * type->element_size;
}

// ---- Slices ------------------------------------------------------------

// A slice, 'T[:]': a run of an array's elements, seen where they are — the
// buffer, which it holds a strong reference to, where the run starts and
// how many elements it has. The empty slice is no buffer. Taking one, and
// reading through one, is code the compiler writes in place; only a write,
// which may need a copy, calls here.

void sable_heap_visit(void *pointer);

// A slice moved, copied, assigned, destroyed and visited as a value of a type
// known only by its metadata (#297): its buffer counted, its run's bits copied.
static void slice_copy(void *destination, void *source, const SableTypeMetadata *type) {
    (void)type;
    SableSlice *from = source;
    sable_retain(from->buffer);
    memmove(destination, source, sizeof(SableSlice));
}

static void slice_take(void *destination, void *source, const SableTypeMetadata *type) {
    (void)type;
    memmove(destination, source, sizeof(SableSlice));
}

static void slice_assign_copy(void *destination, void *source, const SableTypeMetadata *type) {
    (void)type;
    SableArray *old = ((SableSlice *)destination)->buffer;
    sable_retain(((SableSlice *)source)->buffer);
    memmove(destination, source, sizeof(SableSlice));
    sable_release(old);
}

static void slice_assign_take(void *destination, void *source, const SableTypeMetadata *type) {
    (void)type;
    if (destination == source) {
        return;
    }

    SableArray *old = ((SableSlice *)destination)->buffer;
    memmove(destination, source, sizeof(SableSlice));
    sable_release(old);
}

static void slice_destroy(void *value, const SableTypeMetadata *type) {
    (void)type;
    sable_release(((SableSlice *)value)->buffer);
}

static void slice_visit(void *value, const SableTypeMetadata *type) {
    (void)type;
    sable_heap_visit(((SableSlice *)value)->buffer);
}

static const SableValueWitnesses slice_witnesses = {
    slice_copy, slice_take, slice_assign_copy, slice_assign_take, slice_destroy, slice_visit,
};

// The slice at '*slice', made the only reference to its buffer, so that an
// element can be changed: a shared buffer gives way to a copy of the run
// alone, as an array's copy is of its own elements.
void sable_slice_make_unique(SableSlice *slice, const SableMetadata *type) {
    SableArray *buffer = slice->buffer;
    if (buffer == NULL || uniquely_held(buffer)) {
        return;
    }

    int64_t size = type->element_size;
    SableArray *copy = array_alloc(type);
    copy->capacity = slice->count;
    copy->count = slice->count;
    copy->elements = buffer_alloc(copy->capacity * size);
    elements_copy(type, copy->elements, buffer->elements + slice->start * size, copy->count);

    share_copy(copy, buffer);
    sable_release(buffer);
    slice->buffer = copy;
    slice->start = 0;
}

// Whether the run is all a buffer holds, of elements as large as the type's.
static bool whole_buffer(const SableArray *buffer, int64_t start, int64_t count, const SableMetadata *type) {
    return start == 0 && count == buffer->count && buffer->header.type->element_size == type->element_size;
}

// A slice as an array again: the buffer itself, retained, when the slice is
// the whole of it — what a mutating member of 'Element[:]' hands back to the
// array it was called on, which costs nothing — else a copy of its run. A
// slice that sees a buffer's bytes as another type's (Array+Views.sb) is the
// whole of it only where the two types are as large: a buffer's room is
// counted in its own elements, which an array of another size would misread.
// One in a frame goes with the frame, and is not given out: its elements are
// copied, so that whoever is lent it may keep the array made of it.
SableArray *sable_array_of_slice(SableArray *buffer, int64_t start, int64_t count, const SableMetadata *type) {
    if (buffer == NULL || count == 0) {
        return NULL;
    }

    if (whole_buffer(buffer, start, count, type) && !(object_flags(&buffer->header) & SABLE_STACK)) {
        sable_retain(buffer);
        return buffer;
    }

    int64_t size = type->element_size;
    SableArray *copy = array_alloc(type);
    copy->capacity = count;
    copy->count = count;
    copy->elements = buffer_alloc(count * size);
    elements_copy(type, copy->elements, buffer->elements + start * size, count);

    return copy;
}

// The same for an array read once and let go of while the slice is there
// ('array_of_slice_read'): the frame's buffer too, retained.
SableArray *sable_array_of_slice_read(SableArray *buffer, int64_t start, int64_t count, const SableMetadata *type) {
    if (buffer != NULL && count != 0 && whole_buffer(buffer, start, count, type)) {
        sable_retain(buffer);
        return buffer;
    }

    return sable_array_of_slice(buffer, start, count, type);
}

// The run of a slice whose elements' bytes are to be seen as another type's,
// for which they are not aligned where they are: in a buffer of its own,
// aligned for any. What is in the frame (an inline array lent), a text's
// bytes and a small block of the heap may be so; a slice is a value, and one
// written is stored back. C's memory is refused: what is written through the
// view is to be written there.
SableArray *sable_slice_aligned(SableArray *buffer, int64_t start, int64_t count, const SableMetadata *type) {
    if (is_foreign(buffer) && !((ForeignArray *)buffer)->owned) {
        trap_here("a slice of C's memory reinterpreted as a type it is not aligned for");
    }

    // A block of a multiple of 16 bytes is aligned to 16.
    int64_t size = type->element_size;
    int64_t capacity = count;
    while (capacity * size % 16 != 0) {
        capacity++;
    }

    SableArray *copy = array_alloc(type);
    copy->capacity = capacity;
    copy->count = count;
    copy->elements = buffer_alloc(capacity * size);
    memcpy(copy->elements, buffer->elements + start * size, (size_t)(count * size));
    return copy;
}

static SableArray *array_of_view(const SableSlice *view, const SableMetadata *type) {
    SableArray *buffer = view->buffer;
    if (buffer == NULL || (view->start == 0 && view->count == buffer->count && buffer->header.type == type)) {
        return buffer;
    }

    return sable_array_of_slice(buffer, view->start, view->count, type);
}

void *sable_slice_mutable_element(SableSlice *slice, const SableMetadata *type, int64_t index) {
    if (index < 0 || index >= slice->count) {
        trap_here("array index out of range");
    }

    sable_slice_make_unique(slice, type);
    return slice->buffer->elements + (slice->start + index) * type->element_size;
}

// The 'count' elements of the run at 'buffer', from 'start', stored over
// those at 'destination', each replaced: what 'f(&xs[1..<3])' writes back,
// and 'xs[1..<3] = s'. The caller has made the destination's buffer the
// only reference to it, so the two runs are not one buffer's.
static void store_run(char *destination, const SableMetadata *type, const SableArray *buffer, int64_t start, int64_t count) {
    int64_t size = type->element_size;
    if (SABLE_AT(type->copy_element) == NULL && SABLE_AT(type->destroy_element) == NULL) {
        if (count > 0 && size > 0) {
            memmove(destination, buffer->elements + start * size, (size_t)(count * size));
        }

        return;
    }

    for (int64_t i = 0; i < count; i++) {
        char *element = destination + i * size;
        element_destroy(type, element);
        element_copy(type, element, buffer->elements + (start + i) * size);
    }
}

// The range [from, to) of a run of 'count' elements checked, and that the
// slice stored over it is as long.
static void check_store(int64_t from, int64_t to, int64_t count, int64_t stored) {
    if (from < 0 || to > count || from > to) {
        trap_here("array slice out of range");
    }

    if (stored != to - from) {
        char message[96];
        snprintf(message, sizeof message, "a slice of count %lld stored over a range of count %lld", (long long)stored, (long long)(to - from));
        trap_here(message);
    }
}

// The slice 'buffer'/'start'/'count' stored over elements [from, to) of the
// array at '*slot', in place: nothing when it is still the view of that
// range, whose elements are the range's already; else the array made the
// only reference to its buffer, and each element replaced.
void sable_array_store_slice(SableArray **slot, const SableMetadata *type, int64_t from, int64_t to, SableArray *buffer, int64_t start, int64_t count) {
    check_store(from, to, sable_array_count(*slot), count);
    if (count == 0 || (buffer == *slot && start == from)) {
        return;
    }

    SableArray *array = unique(slot, type, 0);
    char *stored = array->elements + from * type->element_size;
    store_run(stored, type, buffer, start, count);
    share_stored(array, type, stored, count);
}

// The same, over elements [from, to) of the slice at '*slice'.
void sable_slice_store_slice(SableSlice *slice, const SableMetadata *type, int64_t from, int64_t to, SableArray *buffer, int64_t start, int64_t count) {
    check_store(from, to, slice->count, count);
    if (count == 0 || (buffer == slice->buffer && start == slice->start + from)) {
        return;
    }

    sable_slice_make_unique(slice, type);
    char *stored = slice->buffer->elements + (slice->start + from) * type->element_size;
    store_run(stored, type, buffer, start, count);
    share_stored(slice->buffer, type, stored, count);
}

// ---- A range of an array lent for a call ---------------------------------

// 'f(&xs[a..<b])': the array, made the only reference to its buffer, lent
// to the call as a view of the range — the place keeps the buffer, but its
// one reference is the view's for the call — so that a write through the
// view changes the array where it is, with nothing copied. The buffer is
// marked lent by an unowned count, which no array has otherwise: should
// the callee let the view's reference go (another slice put in its place,
// or a write that copied a run the callee had shared), the last release
// keeps the buffer, elements and all, for sable_array_return_range.
void sable_array_lend_range(SableArray **slot, const SableMetadata *type, int64_t from, int64_t to) {
    if (from < 0 || to > sable_array_count(*slot) || from > to) {
        trap_here("array slice out of range");
    }

    if (*slot == NULL) {
        return;
    }

    SableArray *array = unique(slot, type, 0);
    __atomic_fetch_add(&array->header.flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
}

// The same, where nothing can let the view's reference go before the call is
// over (HeldStorage.keepRanges): no mark, and nothing to give back.
void sable_array_view_range(SableArray **slot, const SableMetadata *type, int64_t from, int64_t to) {
    if (from < 0 || to > sable_array_count(*slot) || from > to) {
        trap_here("array slice out of range");
    }

    if (*slot != NULL) {
        unique(slot, type, 0);
    }
}

// What the last release of a lent buffer does instead of destroying it:
// hands the mark back, for the lender to take the buffer up again.
static bool array_kept_for_lender(SableObject *object) {
    void (*destroy)(void *) = SABLE_AT(object->type->destroy);
    if (destroy != sable_array_destroy && destroy != foreign_array_destroy) {
        return false;
    }

    __atomic_fetch_sub(&object->flags, SABLE_UNOWNED_ONE, __ATOMIC_RELEASE);
    return true;
}

// The lent buffer the array's again: a reference to it taken while
// anything still holds it, else the one its last release kept for it.
//
// 'others' is how many lenders the buffer had before this one (a range of
// a slice lent while the slice was itself a lent view): the last release
// hands back one mark, and only the others' are left.
static void take_back_lent(SableArray *array, uint32_t others) {
    SableObject *object = &array->header;
    uint32_t strong = strong_count(object);
    while (strong != 0) {
        if (__atomic_compare_exchange_n(&object->strong, &strong, strong + 1, true, __ATOMIC_ACQUIRE, __ATOMIC_ACQUIRE)) {
            __atomic_fetch_sub(&object->flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
            return;
        }
    }

    // Let go of by everything: the last release, which may be another
    // thread's, hands the mark back before it is done with the buffer.
    while ((object_flags(object) >> SABLE_UNOWNED_SHIFT) > others) {
    }

    object->strong = 1;
}

// After the call: the slice that came back, 'buffer'/'start'/'count', given
// back to the array at '*slot' whose range [from, to) was lent. Still the
// view, its reference is the array's again; anything else — of another
// buffer, or this one's elsewhere — is stored over the range, of the
// range's count or a trap, as a slice written back is, and let go.
void sable_array_return_range(SableArray **slot, const SableMetadata *type, int64_t from, int64_t to, SableArray *buffer, int64_t start, int64_t count) {
    SableArray *array = *slot;
    if (array != NULL && buffer == array && start == from && count == to - from) {
        __atomic_fetch_sub(&array->header.flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
        return;
    }

    if (array != NULL) {
        take_back_lent(array, 0);
    }

    sable_array_store_slice(slot, type, from, to, buffer, start, count);
    sable_release(buffer);
}

// 'f(&slice[a..<b])': the same, of a slice in a place, itself perhaps a
// view an array lent: the slice made the only reference to its buffer
// (a copy of its run alone, if shared), and that reference the view's for
// the call. '*lenders' is how many marks the buffer had before, for
// sable_slice_return_range to tell its own from theirs.
void sable_slice_lend_range(SableSlice *slice, const SableMetadata *type, int64_t from, int64_t to, int64_t *lenders) {
    if (from < 0 || to > slice->count || from > to) {
        trap_here("array slice out of range");
    }

    *lenders = 0;
    if (slice->buffer == NULL) {
        return;
    }

    sable_slice_make_unique(slice, type);
    // An inline array's elements lent as a view (fixed_lend_mut): a header
    // in a frame, never freed, which takes no mark; -1 says so.
    if (slice->buffer->header.type == &sable_lent_array_metadata) {
        *lenders = -1;
        return;
    }

    uint32_t before = __atomic_fetch_add(&slice->buffer->header.flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
    *lenders = (int64_t)(before >> SABLE_UNOWNED_SHIFT);
    if (__builtin_expect(before + SABLE_UNOWNED_ONE < before, 0)) {
        sable_trap("a range of one array is lent too many times at once");
    }
}

// The same, as sable_array_view_range is of an array.
void sable_slice_view_range(SableSlice *slice, const SableMetadata *type, int64_t from, int64_t to) {
    if (from < 0 || to > slice->count || from > to) {
        trap_here("array slice out of range");
    }

    if (slice->buffer != NULL) {
        sable_slice_make_unique(slice, type);
    }
}

// After the call: the slice that came back given back to the slice at
// '*slice' whose range [from, to) was lent, as sable_array_return_range
// gives one back to an array.
void sable_slice_return_range(SableSlice *slice, const SableMetadata *type, int64_t from, int64_t to, int64_t lenders, SableArray *buffer, int64_t start, int64_t count) {
    SableArray *lent = slice->buffer;
    if (lent != NULL && buffer == lent && start == slice->start + from && count == to - from) {
        if (lenders >= 0) {
            __atomic_fetch_sub(&lent->header.flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
        }

        return;
    }

    if (lent != NULL && lenders >= 0) {
        take_back_lent(lent, (uint32_t)lenders);
    } else if (lent != NULL) {
        // The frame's header, let go of or not: the slice's reference again.
        uint32_t strong = strong_count(&lent->header);
        lent->header.strong = strong + 1;
    }

    sable_slice_store_slice(slice, type, from, to, buffer, start, count);
    sable_release(buffer);
}

// The buffer lent by the array or slice at the place, given back as the call
// that has the view of it at '*view' was left by a panic: the view's
// reference is the lender's again, or, where the call let that go, another is
// taken, or the buffer that was kept is taken up. What the view holds instead
// is leaked, as what the call held is. 'lenders' is as sable_slice_lend_range
// gives it, and 0 of an array's range.
static void lent_range_back(const void *place, bool of_slice, int64_t lenders, const SableSlice *view) {
    SableArray *lender = of_slice ? ((const SableSlice *)place)->buffer : *(SableArray *const *)place;
    if (lender == NULL) {
        return;
    }

    if (view->buffer == lender) {
        if (lenders >= 0) {
            __atomic_fetch_sub(&lender->header.flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
        }
    } else if (lenders >= 0) {
        take_back_lent(lender, (uint32_t)lenders);
    } else {
        lender->header.strong = strong_count(&lender->header) + 1;
    }
}

// A range lent for a call that will not return: an async frame dropped
// while the call waits (its drop function, #1248). The view at '*view' —
// all zeros where nothing is lent, or the lend ended — is given back to the
// array at '*slot' with nothing stored, and the view emptied: its reference
// the array's again while it is still of the array's buffer, else the
// buffer taken back and the view let go. The array is destroyed after, as
// the frame's other values are, and its buffer with it.
void sable_array_end_lend(SableArray **slot, SableSlice *view) {
    SableArray *buffer = view->buffer;
    if (buffer == NULL) {
        return;
    }

    *view = (SableSlice){ 0 };
    SableArray *array = *slot;
    if (array == buffer) {
        __atomic_fetch_sub(&array->header.flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
        return;
    }

    if (array != NULL) {
        take_back_lent(array, 0);
    }

    sable_release(buffer);
}

// The same, of a range of the slice at '*slice' (sable_slice_lend_range),
// which had 'lenders' marks before (-1: an inline array's, which takes none).
void sable_slice_end_lend(SableSlice *slice, int64_t lenders, SableSlice *view) {
    SableArray *buffer = view->buffer;
    if (buffer == NULL) {
        return;
    }

    *view = (SableSlice){ 0 };
    SableArray *lent = slice->buffer;
    if (lent == buffer) {
        if (lenders >= 0) {
            __atomic_fetch_sub(&lent->header.flags, SABLE_UNOWNED_ONE, __ATOMIC_RELAXED);
        }

        return;
    }

    if (lent != NULL && lenders >= 0) {
        take_back_lent(lent, (uint32_t)lenders);
    } else if (lent != NULL) {
        lent->header.strong = strong_count(&lent->header) + 1;
    }

    sable_release(buffer);
}

// ---- Inline arrays (#304)-------------------------------------------------

// 'T[k]' and 'T[..k]' hold their elements where they are — in a frame, a
// field, a payload — with no buffer; compiled code reads and writes them in
// place. Viewed as a slice for a call, one is lent: a header in the
// caller's frame, of this metadata, whose elements are the array's own
// storage, and whose count is one for the view. Nothing the view is handed
// to keeps it (the compiler proves so, or copies the elements out instead),
// so the header is never freed; were the last reference to it let go — a
// callee that put another slice in its view's place — it destroys nothing,
// as the elements are the array's.
const SableMetadata sable_lent_array_metadata = { NULL, "lent inline array", 0, NULL, NULL, 0, _Alignof(SableObject), NULL, NULL };

// An inline array's elements copied out into a buffer of their own: what a
// slice of one is where the compiler cannot lend it, and 'toArray()'.
SableArray *sable_array_from_elements(const char *elements, int64_t count, const SableMetadata *type) {
    if (count <= 0) {
        return NULL;
    }

    SableArray *copy = array_alloc(type);
    copy->capacity = count;
    copy->count = count;
    copy->elements = buffer_alloc(count * type->element_size);
    elements_copy(type, copy->elements, elements, count);
    return copy;
}

// The elements of a bounded inline array past the first 'keep' destroyed,
// and its count, at '*count', made 'keep': more than it has traps.
void sable_inline_truncate(char *elements, int64_t *count, const SableMetadata *type, int64_t keep) {
    if (keep < 0 || keep > *count) {
        trap_here("cannot keep more elements than the array has");
    }

    for (int64_t i = keep; i < *count; i++) {
        element_destroy(type, elements + i * type->element_size);
    }

    *count = keep;
}

// Room made at the end of a bounded inline array of 'capacity' for 'added'
// more elements, its count, at '*count', raised: a negative number, or more
// than there is room for, traps before anything changes. Where they go.
static char *inline_room(char *elements, int64_t *count, int64_t capacity, const SableMetadata *type, int64_t added) {
    if (added < 0) {
        trap_here("cannot append a negative number of elements");
    }

    if (added > capacity - *count) {
        trap_here("inline array is full");
    }

    char *at = elements + *count * type->element_size;
    *count += added;
    return at;
}

// The slice 'buffer'/'start'/'scount' appended to a bounded inline array of
// 'capacity' whose count is at '*count', each element copied as an
// assignment copies it; past the capacity traps. Compiled code copies
// elements that are only their bits itself.
void sable_inline_append_all(char *elements, int64_t *count, int64_t capacity, const SableMetadata *type, const SableArray *buffer, int64_t start,
                             int64_t scount) {
    char *at = inline_room(elements, count, capacity, type, scount);
    if (scount > 0) {
        elements_copy(type, at, buffer->elements + start * type->element_size, scount);
    }
}

// 'added' copies of the element at 'value' appended to a bounded inline
// array of 'capacity' whose count is at '*count' (fill_copies); a negative
// number, or one past the capacity, traps.
void sable_inline_append_repeating(char *elements, int64_t *count, int64_t capacity, const SableMetadata *type, const void *value, int64_t added) {
    fill_copies(type, inline_room(elements, count, capacity, type, added), value, added);
}

// The slice 'buffer'/'start'/'scount' stored over elements [from, to) of an
// inline array's 'count', each replaced: nothing when it is still the view
// of that range, its elements the range's already.
void sable_inline_store_slice(char *elements, int64_t count, const SableMetadata *type, int64_t from, int64_t to, SableArray *buffer, int64_t start,
                              int64_t scount) {
    check_store(from, to, count, scount);
    char *stored = elements + from * type->element_size;
    if (scount == 0 || buffer->elements + start * type->element_size == stored) {
        return;
    }

    store_run(stored, type, buffer, start, scount);
}

// The slice an inline array lent to a mutating member of 'Element[:]' gives
// back, after the call (the view it was, or what the callee put in its
// place), taken: nothing to do when it is still the view of the elements,
// which were changed where they are; else its elements stored over the
// array's — as many, or a trap — and the slice let go of: an empty one may
// have a buffer too. Compiled code sees to the view itself.
void sable_inline_restore(char *elements, int64_t count, const SableMetadata *type, SableArray *buffer, int64_t start, int64_t scount) {
    check_store(0, count, count, scount);
    if (count > 0) {
        if (buffer->elements + start * type->element_size == elements) {
            return;
        }

        store_run(elements, type, buffer, start, scount);
    }

    sable_release(buffer);
}

static void copy_string_element(void *destination, const void *source) {
    memcpy(destination, source, sizeof(void *));
    sable_retain(*(void *const *)source);
}

static void destroy_string_element(void *element) {
    sable_release(*(void **)element);
}

static void visit_string_element(void *element) {
    sable_heap_visit(*(void **)element);
}

// ---- Bytes as text (first_invalid_utf8 and make_string are in strings.c)

// A slice of bytes reaches the runtime as its buffer (null when empty),
// where the slice starts in it, and how many bytes it has.
static const uint8_t *slice_bytes(const SableArray *buffer, int64_t start) {
    return buffer == NULL ? NULL : (const uint8_t *)buffer->elements + start;
}

int64_t sable_utf8_validate(const SableArray *buffer, int64_t start, int64_t count) {
    return count == 0 ? -1 : first_invalid_utf8(slice_bytes(buffer, start), count);
}

// ---- Searching bytes (U8[:]'s own contains, firstIndex and count)

// Where the byte first is in the slice, or -1: memchr, which the C library
// vectorizes.
int64_t sable_bytes_find(const SableArray *buffer, int64_t start, int64_t count, uint8_t byte) {
    if (count == 0) {
        return -1;
    }

    const uint8_t *bytes = slice_bytes(buffer, start);
    const uint8_t *found = memchr(bytes, byte, (size_t)count);
    return found == NULL ? -1 : found - bytes;
}

// Where the first byte of the set is in the slice, or -1 (.NET's
// IndexOfAny): memchr for a set of one, a table of the set's bytes
// otherwise.
int64_t sable_bytes_find_any(const SableArray *buffer, int64_t start, int64_t count, const SableArray *setBuffer, int64_t setStart, int64_t setCount) {
    if (count == 0 || setCount == 0) {
        return -1;
    }

    const uint8_t *set = slice_bytes(setBuffer, setStart);
    if (setCount == 1) {
        return sable_bytes_find(buffer, start, count, set[0]);
    }

    bool member[256] = { false };
    for (int64_t i = 0; i < setCount; i++) {
        member[set[i]] = true;
    }

    const uint8_t *bytes = slice_bytes(buffer, start);
    for (int64_t i = 0; i < count; i++) {
        if (member[bytes[i]]) {
            return i;
        }
    }

    return -1;
}

// How many times the byte is in the bytes: four vectors compared a step, the
// matches added up in byte lanes and gathered before they can overflow.
#define SABLE_COUNT_BYTES(attributes, name, V)                                              \
    attributes static int64_t name(const uint8_t *bytes, int64_t count, uint8_t byte) {     \
        const V wanted = (V){ 0 } + byte;                                                   \
        const int64_t width = (int64_t)sizeof(V);                                           \
        int64_t total = 0, i = 0;                                                           \
        while (i + 4 * width <= count) {                                                    \
            V a = { 0 }, b = { 0 }, c = { 0 }, d = { 0 };                                   \
            /* Each lane counts up to 63 in each of the four, and 252 in all. */            \
            int64_t end = i + 4 * width * 63 < count ? i + 4 * width * 63 : count;          \
            for (; i + 4 * width <= end; i += 4 * width) {                                  \
                V p, q, r, s;                                                               \
                memcpy(&p, bytes + i, sizeof p);                                            \
                memcpy(&q, bytes + i + width, sizeof q);                                    \
                memcpy(&r, bytes + i + 2 * width, sizeof r);                                \
                memcpy(&s, bytes + i + 3 * width, sizeof s);                                \
                a -= (V)(p == wanted);                                                      \
                b -= (V)(q == wanted);                                                      \
                c -= (V)(r == wanted);                                                      \
                d -= (V)(s == wanted);                                                      \
            }                                                                               \
            a += b + c + d;                                                                 \
            for (int k = 0; k < (int)sizeof(V); k++) {                                      \
                total += a[k];                                                              \
            }                                                                               \
        }                                                                                   \
        V lanes = { 0 };                                                                    \
        for (; i + width <= count; i += width) {                                            \
            V p;                                                                            \
            memcpy(&p, bytes + i, sizeof p);                                                \
            lanes -= (V)(p == wanted);                                                      \
        }                                                                                   \
        for (int k = 0; k < (int)sizeof(V); k++) {                                          \
            total += lanes[k];                                                              \
        }                                                                                   \
        for (; i < count; i++) {                                                            \
            total += bytes[i] == byte;                                                      \
        }                                                                                   \
        return total;                                                                       \
    }

SABLE_COUNT_BYTES(, count_bytes, sable_bytes16)

#if defined(SABLE_X64)
typedef uint8_t sable_bytes32 __attribute__((vector_size(32)));
SABLE_COUNT_BYTES(SABLE_TARGET_AVX2, count_bytes_avx2, sable_bytes32)
#endif

int64_t sable_bytes_count(const SableArray *buffer, int64_t start, int64_t count, uint8_t byte) {
    const uint8_t *bytes = slice_bytes(buffer, start);
#if defined(SABLE_X64)
    if (count >= 256 && processor_has_avx2()) {
        return count_bytes_avx2(bytes, count, byte);
    }
#endif
    return count_bytes(bytes, count, byte);
}

// Bytes already known to be well-formed UTF-8, as a string: what
// String.fromUtf8 makes once it has validated them.
//
// Kept in C (#871): making a string is the runtime's (make_string), and the
// scalars it counts for the header are counted there.
SableString *sable_string_from_utf8_unchecked(const SableArray *buffer, int64_t start, int64_t count) {
    return count == 0 ? make_counted("", 0, 0) : make_string((const char *)slice_bytes(buffer, start), count);
}

// The first 'count' bytes of the words, ASCII and at most forty, as a string.
//
// Kept in C (#871): making a string is the runtime's; the words come in
// registers, so a number's digits are written to no buffer first.
SableString *sable_string_from_ascii_words(uint64_t a, uint64_t b, uint64_t c, uint64_t d, uint64_t e, int64_t count) {
    uint64_t words[5] = { a, b, c, d, e };
#if defined(__BYTE_ORDER__) && __BYTE_ORDER__ == __ORDER_BIG_ENDIAN__
    for (int i = 0; i < 5; i++) {
        words[i] = __builtin_bswap64(words[i]);
    }
#endif
    return make_counted((const char *)words, count, count);
}

static const SableMetadata string_array_metadata = {
    sable_array_destroy, "[String]", sizeof(void *), copy_string_element, destroy_string_element,
    sizeof(SableArray), _Alignof(SableArray), visit_string_element, NULL,
};

// The first of the byte from 'at' up to 'end', or NULL: what memchr finds, and
// is asked to where it is far off, without a call for each of the many short
// pieces a text splits into.
static inline const char *next_byte(const char *at, const char *end, char byte) {
    sable_bytes16 wanted;
    memset(&wanted, byte, sizeof wanted);
    for (const char *distant = at + 64; end - at >= 16; at += 16) {
        if (at == distant) {
            return memchr(at, byte, (size_t)(end - at));
        }

        sable_mask16 found = (sable_mask16)(load16(at) == wanted);
        if (any16(found)) {
            return at + (int64_t)(__builtin_ctzll(mask16_bits(found)) / MASK16_LANE_BITS);
        }
    }

    for (; at < end; at++) {
        if (*at == byte) {
            return at;
        }
    }

    return NULL;
}

// The runs of the text between each of an ASCII separator, a byte that never
// occurs inside another scalar's encoding: the parts are found with memchr,
// counted first so that the array is made once at its size, and an ASCII
// string's parts need no scalars counted. Another separator is searched for
// in Sable (String+Runs.sb's pieces).
//
// Kept in C (#871): in Sable the same two passes took a tenth more
// instructions on a line of four fields and seven in a hundred more on a long
// text, as each part is stored with the array asked whether it is shared and
// has room, and is made by a call that this has inlined.
SableArray *sable_string_split(const SableString *s, int32_t separator) {
    int64_t n = 1;
    for (const char *at = s->bytes, *end = s->bytes + s->length;
         (at = next_byte(at, end, (char)separator)) != NULL; at++) {
        n++;
    }

    SableArray *parts = array_alloc(&string_array_metadata);
    parts->elements = buffer_alloc(n * (int64_t)sizeof(SableString *));
    parts->capacity = n;
    bool ascii = s->count == s->length;
    const char *start = s->bytes, *end = s->bytes + s->length;
    for (int64_t i = 0; i < n; i++) {
        const char *stop = i + 1 < n ? next_byte(start, end, (char)separator) : end;
        int64_t length = stop - start;
        ((SableString **)parts->elements)[i] = ascii ? make_counted(start, length, length) : make_string(start, length);
        parts->count = i + 1;
        start = stop + 1;
    }

    return parts;
}
