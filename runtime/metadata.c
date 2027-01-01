// The Sable runtime: type metadata (docs/06 §6.2) — the value witnesses
// every trivial type and every single counted reference share, the ones
// the compiler's tables share, and what a program asks of a type's metadata.
// Part of sable_runtime.c, which includes every part in order (see there);
// the records themselves are objects.c's.

// ---- Value witnesses --------------------------------------------------------

// What the compiler's tables share: a value is moved by moving its bits, and
// assigning one destroys what is there first.
void sable_vw_take(void *destination, void *source, const SableTypeMetadata *type) {
    memmove(destination, source, (size_t)type->size);
}

void sable_vw_assign_with_take(void *destination, void *source, const SableTypeMetadata *type) {
    if (destination == source) {
        return;
    }

    SABLE_WITNESS(type, destroy)(destination, type);
    memcpy(destination, source, (size_t)type->size);
}

// The copy is made before what it replaces is destroyed: the source may be
// reachable only through the destination.
void sable_vw_assign_with_copy(void *destination, void *source, const SableTypeMetadata *type) {
    unsigned char small[256];
    void *copy = type->size <= (int64_t)sizeof small ? small : malloc((size_t)type->size);
    if (copy == NULL) {
        sable_trap("out of memory");
    }

    SABLE_WITNESS(type, initialize_with_copy)(copy, source, type);
    SABLE_WITNESS(type, destroy)(destination, type);
    memcpy(destination, copy, (size_t)type->size);
    if (copy != small) {
        free(copy);
    }
}

// A trivial value: its bits.
static void bits_copy(void *destination, void *source, const SableTypeMetadata *type) {
    memmove(destination, source, (size_t)type->size);
}

static void bits_destroy(void *value, const SableTypeMetadata *type) {
    (void)value;
    (void)type;
}

const SableValueWitnesses sable_bits_witnesses = {
    bits_copy, bits_copy, bits_copy, bits_copy, bits_destroy, bits_destroy,
};

// One counted reference, or null: an object, a string, an array, a region,
// an optional reference.
static void reference_copy(void *destination, void *source, const SableTypeMetadata *type) {
    (void)type;
    void *object = *(void **)source;
    sable_retain(object);
    *(void **)destination = object;
}

static void reference_take(void *destination, void *source, const SableTypeMetadata *type) {
    (void)type;
    *(void **)destination = *(void **)source;
}

static void reference_assign_copy(void *destination, void *source, const SableTypeMetadata *type) {
    (void)type;
    void *object = *(void **)source;
    sable_retain(object);
    void *old = *(void **)destination;
    *(void **)destination = object;
    sable_release(old);
}

// The source's reference is handed over: what the destination held is
// released, even the same object, which the source held a count of its own on.
static void reference_assign_take(void *destination, void *source, const SableTypeMetadata *type) {
    (void)type;
    if (destination == source) {
        return;
    }

    void *old = *(void **)destination;
    *(void **)destination = *(void **)source;
    sable_release(old);
}

static void reference_destroy(void *value, const SableTypeMetadata *type) {
    (void)type;
    sable_release(*(void **)value);
}

static void reference_visit(void *value, const SableTypeMetadata *type) {
    (void)type;
    sable_heap_visit(*(void **)value);
}

const SableValueWitnesses sable_reference_witnesses = {
    reference_copy, reference_take, reference_assign_copy, reference_assign_take, reference_destroy, reference_visit,
};

// ---- What a program asks of metadata ----------------------------------------

static const SableField *metadata_field(const SableTypeMetadata *type, int64_t index) {
    if (index < 0 || index >= type->field_count) {
        sable_trap("field index out of range");
    }

    return &type_fields(type)[index];
}

static SableString *metadata_text(const char *text) {
    return text == NULL ? make_string("", 0) : make_string(text, (int64_t)strlen(text));
}

SableString *sable_metadata_name(const SableTypeMetadata *type) {
    return metadata_text(type_name_of(type));
}

SableString *sable_metadata_field_name(const SableTypeMetadata *type, int64_t index) {
    return metadata_text(field_name(metadata_field(type, index)));
}

// -1 for a case with no payload, which has no type either.
int64_t sable_metadata_field_offset(const SableTypeMetadata *type, int64_t index) {
    const SableField *field = metadata_field(type, index);
    return field_type(field) == NULL ? -1 : field->offset;
}

const SableTypeMetadata *sable_metadata_field_type(const SableTypeMetadata *type, int64_t index) {
    const SableTypeMetadata *field = field_type(metadata_field(type, index));
    if (field == NULL) {
        sable_trap("the field has no type");
    }

    return field;
}

const SableTypeMetadata *sable_metadata_argument(const SableTypeMetadata *type, int64_t index) {
    if (index < 0 || index >= type->argument_count) {
        sable_trap("type argument index out of range");
    }

    return type_argument(type, index);
}

// Whether values of the type are objects, whose own class their headers
// say: a class's, and 'Object''s, which an 'AnyObject' is (#938).
static bool holds_object(const SableTypeMetadata *type) {
    return type->kind == SABLE_KIND_CLASS || (type->kind == SABLE_KIND_OPAQUE && type_name_of(type) != NULL && strcmp(type_name_of(type), "Object") == 0);
}

// 'any Error', which is held as an object of a class made for its type: not
// one of the program's. Its name alone tells: no class of a program has a
// space in its own.
static inline bool is_any_error(const SableTypeMetadata *type) {
    const char *name = type->kind == SABLE_KIND_CLASS ? type_name_of(type) : NULL;
    return name != NULL && name[0] == 'a' && strcmp(name, "any Error") == 0;
}

// Whether a type's name is in parentheses before '[]' and '?', as
// TypeMetadata.suffixedName has it: a function's, an existential's, and a
// union's that is no alias.
bool sable_is_name_wrapped(const SableTypeMetadata *type) {
    const char *name = type_name_of(type);
    return type->kind == SABLE_KIND_FUNCTION || type->kind == SABLE_KIND_EXISTENTIAL || is_any_error(type)
           || ((type->flags & SABLE_TYPE_STRUCTURAL) != 0 && name != NULL && strstr(name, " | ") != NULL);
}

// The class of the object a box of that class holds, its value. The class has
// a field, which the compiler is told, so as not to ask whether it has any.
static inline const SableTypeMetadata *box_object_type(const void *box, const SableTypeMetadata *box_type) {
    const SableField *fields = type_fields(box_type);
    if (fields == NULL) {
        __builtin_unreachable();
    }

    const void *object = *(const void *const *)((const char *)box + fields[0].offset);
    return object_type(object);
}

// What a box's value is, where its type, 'held', is opaque, or its object's
// class has an argument: less often, and out of line, so that what asks first
// saves no registers.
__attribute__((noinline)) static const SableTypeMetadata *box_other_type(const void *box, const SableTypeMetadata *box_type, const SableTypeMetadata *held) {
    return holds_object(held) && !is_any_error(held) ? box_object_type(box, box_type) : held;
}

// What an existential's box holds (docs/06 §6.2): its type's metadata — of
// the object's own class, for an object, which may be a subclass of the
// one the box was made for. A box's class has the held type as its one
// argument, and the value as its one field. An 'any Error' is held as one,
// and its object is a box too, of a class that has an argument: an object of a
// class with none is not one, which says so without a name being read.
const SableTypeMetadata *sable_box_value_metadata(const void *box) {
    const SableTypeMetadata *box_type = object_type(box);
    if (box_type->argument_count == 0) {
        return box_type;
    }

    const SableTypeMetadata *held = type_argument(box_type, 0);
    if (held->kind == SABLE_KIND_CLASS) {
        const SableTypeMetadata *type = box_object_type(box, box_type);
        if (type->argument_count == 0) {
            return type;
        }
    } else if (held->kind != SABLE_KIND_OPAQUE) {
        return held;
    }

    return box_other_type(box, box_type, held);
}

// The box of the value itself: that of the existential a box holds, where it
// holds one, 'any Producer<Dog>' given for an 'any Producer<any Pet>', whose
// witnesses convert what the other's give (#1399).
void *sable_box_innermost(const void *box) {
    for (;;) {
        const SableTypeMetadata *box_type = object_type(box);
        if (box_type->argument_count != 1 || type_argument(box_type, 0)->kind != SABLE_KIND_EXISTENTIAL) {
            return (void *)box;
        }

        box = *(void *const *)((const char *)box + type_fields(box_type)[0].offset);
    }
}

// That, or the object of the 'any Error' it holds, which is a box itself:
// its class has the error's type as its argument and the error as its field
// (#948).
static void *box_opened(const void *box) {
    box = sable_box_innermost(box);
    const SableTypeMetadata *box_type = object_type(box);
    if (box_type->argument_count == 1 && is_any_error(type_argument(box_type, 0))) {
        return *(void *const *)((const char *)box + type_fields(box_type)[0].offset);
    }

    return (void *)box;
}

// The type of what an existential's box or an 'any Error' holds, the error's
// own for an 'any Error' a box holds; and where it is.
const SableTypeMetadata *sable_box_dynamic_type(const void *box) {
    const SableTypeMetadata *box_type = object_type(box);
    const SableTypeMetadata *held = box_type->argument_count == 1 ? type_argument(box_type, 0) : NULL;
    if (held != NULL && held->kind == SABLE_KIND_CLASS) {
        const SableTypeMetadata *type = box_object_type(box, box_type);
        if (type->argument_count == 0) {
            return type;
        }
    }

    return sable_box_value_metadata(box_opened(box));
}

void *sable_box_held(const void *box) {
    char *opened = box_opened(box);
    return opened + type_fields(object_type(opened))[0].offset;
}

// ---- Types as values --------------------------------------------------------

// Whether two records describe one type (docs/06 §6.2): within an image the
// linker keeps one record per type, so its address is the type; a Sable
// shared library and the program that loads it each have their own, so
// across them a type is its kind, its size and its name.
bool sable_metadata_equal(const SableTypeMetadata *a, const SableTypeMetadata *b) {
    if (a == b) {
        return true;
    }

    return a != NULL && b != NULL && a->kind == b->kind && a->size == b->size && type_name_of(a) != NULL && type_name_of(b) != NULL
           && strcmp(type_name_of(a), type_name_of(b)) == 0;
}

// A hash of the type that agrees with sable_metadata_equal: FNV-1a over its
// name, as the interpreter computes it.
static uint64_t metadata_name_hash(const SableTypeMetadata *type) {
    uint64_t hash = 14695981039346656037ULL;
    for (const unsigned char *at = (const unsigned char *)(type_name_of(type) == NULL ? "" : type_name_of(type)); *at != 0; at++) {
        hash = (hash ^ *at) * 1099511628211ULL;
    }

    return hash;
}

// The hashes of the types asked for, each kept in a slot its record's
// address picks, so that a dictionary keyed by types (a service
// container's) hashes a name once, not at each lookup: a long generic
// type's is a hundred cycles. The first type to reach a free slot claims it
// and writes its hash, then itself; a type whose slot is another's is
// hashed each time. A slot is never given to another type, so the hash a
// reader finds beside its type is that type's: one of an image let go is
// left claimed (forget_image_types).
enum { METADATA_HASH_SLOTS = 1024 };

typedef struct {
    const SableTypeMetadata *type; // NULL while free, metadata_hash_claimed once claimed until the hash is in
    uint64_t hash;
} SableMetadataHash;

static SableMetadataHash metadata_hashes[METADATA_HASH_SLOTS];
static const char metadata_hash_claim;
#define metadata_hash_claimed ((const SableTypeMetadata *)(const void *)&metadata_hash_claim)

static inline SableMetadataHash *metadata_hash_slot(const SableTypeMetadata *type) {
    uint64_t mixed = (uint64_t)(uintptr_t)type * 0x9E3779B97F4A7C15ULL;
    return &metadata_hashes[mixed >> 54];
}

uint64_t sable_metadata_hash(const SableTypeMetadata *type) {
    SableMetadataHash *slot = metadata_hash_slot(type);
    const SableTypeMetadata *held = __atomic_load_n(&slot->type, __ATOMIC_ACQUIRE);
    if (held == type) {
        return slot->hash;
    }

    uint64_t hash = metadata_name_hash(type);
    const SableTypeMetadata *expected = NULL;
    if (held == NULL && __atomic_compare_exchange_n(&slot->type, &expected, metadata_hash_claimed, false, __ATOMIC_ACQUIRE, __ATOMIC_RELAXED)) {
        slot->hash = hash;
        __atomic_store_n(&slot->type, type, __ATOMIC_RELEASE);
    }

    return hash;
}

// Whether the type, or a superclass, conforms to the protocol named by the
// text's first length bytes.
static bool conforms_by_name(const SableTypeMetadata *type, const char *name, size_t length) {
    char room[PART_ROOM];
    char *part = part_text(room, name, length);
    // What a type is made of says it, and no record.
    bool conforms = ((type->flags & SABLE_TYPE_SENDABLE) != 0 && strcmp(part, "Sable.Core.Sendable") == 0)
                    || ((type->flags & SABLE_TYPE_PLAIN) != 0 && strcmp(part, "Sable.Core.PlainData") == 0);
    if (!conforms) {
        SableProtocol protocol;
        sable_set_ref(&protocol.name, part);
        conforms = type_conforms(type, &protocol);
    }

    part_done(room, part);
    return conforms;
}

// Whether a value of the first type is, as it is, one of the second: of the
// same type, or an object of a subclass of a class.
static bool is_same_or_derived(const SableTypeMetadata *type, const SableTypeMetadata *of) {
    if (sable_metadata_equal(type, of)) {
        return true;
    }

    // Every metatype's value is a 'Type'.
    if (type->kind == SABLE_KIND_METATYPE && of->kind == SABLE_KIND_METATYPE && of->argument_count == 0) {
        return true;
    }

    // Every object is an 'AnyObject', whose values are Objects (#938).
    if (type->kind == SABLE_KIND_CLASS && of->kind != SABLE_KIND_CLASS && holds_object(of)) {
        return true;
    }

    for (const SableTypeMetadata *at = superclass_of(type); at != NULL; at = superclass_of(at)) {
        if (sable_metadata_equal(at, of)) {
            return true;
        }
    }

    return false;
}

static bool is_told_one(const SableTypeMetadata *type, const SableTypeMetadata *of);

// Whether a value of the first type is one of the second — 't.isInstance(x)'
// with t known only at run time — as a cast of it finds: the same type; a
// subclass of a class, by its superclass chain; a type that conforms to each
// protocol an existential names ('any M.Shape & M.Named', read from its name,
// as protocols are known across images; every type is an 'any Any'). An
// instance of a generic protocol is not known to the registry by name: the
// teller the program made for the existential is asked. An optional has the
// values of what it wraps, and of an optional of those.
bool sable_metadata_is_subtype(const SableTypeMetadata *type, const SableTypeMetadata *of) {
    if (is_same_or_derived(type, of)) {
        return true;
    }

    // An error's object is one, as is a value of any type that conforms (#945).
    if (is_any_error(of) && conforms_by_name(type, "Sable.Core.Error", strlen("Sable.Core.Error"))) {
        return true;
    }

    if (of->kind == SABLE_KIND_OPTIONAL && of->argument_count == 1) {
        bool wrapped = type->kind == SABLE_KIND_OPTIONAL && type->argument_count == 1;
        return sable_metadata_is_subtype(wrapped ? type_argument(type, 0) : type, type_argument(of, 0));
    }

    if (of->kind == SABLE_KIND_EXISTENTIAL && type_name_of(of) != NULL && strncmp(type_name_of(of), "any ", 4) == 0) {
        const char *parts = type_name_of(of) + 4;
        if (strcmp(parts, "Any") == 0) {
            return true;
        }

        if (strchr(parts, '<') != NULL || strchr(parts, '$') != NULL) {
            return is_told_one(type, of);
        }

        for (;;) {
            const char *end = strstr(parts, " & ");
            size_t length = end == NULL ? strlen(parts) : (size_t)(end - parts);
            if (!conforms_by_name(type, parts, length)) {
                return false;
            }

            if (end == NULL) {
                return true;
            }

            parts = end + 3;
        }
    }

    // A value of one of a union's types is one of the union (#983).
    if ((of->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        for (int64_t i = 0; i < of->argument_count; i++) {
            if (sable_metadata_is_subtype(type, type_argument(of, i))) {
                return true;
            }
        }
    }

    return false;
}

// Whether a type is a value of a metatype: of 'Int.Type', Int alone; of 'any
// Named.Type', a type that conforms; of 'Type', any.
static bool is_metatype_value(const SableTypeMetadata *type, const SableTypeMetadata *metatype) {
    if (metatype->argument_count == 0) {
        return true;
    }

    const SableTypeMetadata *of = type_argument(metatype, 0);
    bool any = type_name_of(metatype) != NULL && strncmp(type_name_of(metatype), "any ", 4) == 0;
    return any ? sable_metadata_is_subtype(type, of) : sable_metadata_equal(type, of);
}

// ---- Unspecialized code ------------------------------------------------------

// What unspecialized generic code holds a value of a type parameter's type in
// (docs/06 §6.2, #297) is a buffer of the metadata's size: the value is its
// address, and it is copied, moved and destroyed by the value witnesses.

// A value's dynamic type, given the type parameter's metadata: for an
// object, its own class's, which may be a subclass of the one given.
const SableTypeMetadata *sable_opaque_type(const void *value, const SableTypeMetadata *type) {
    if (holds_object(type)) {
        const void *object = *(const void *const *)value;
        if (object != NULL) {
            if (is_any_error(type)) {
                return sable_box_value_metadata(object);
            }

            return object_type(object);
        }
    }

    // What an existential holds, as its metadata says.
    if (type->kind == SABLE_KIND_EXISTENTIAL) {
        const SableTypeMetadata *held = *(const SableTypeMetadata *const *)((const char *)value + sizeof(void *));
        return held == NULL ? type : sable_box_dynamic_type(*(const void *const *)value);
    }

    return type;
}

const SableTypeMetadata *sable_union_case_metadata(const void *value, const SableTypeMetadata *type);
void *sable_union_case_payload(void *value, const SableTypeMetadata *type);

// The type of what a value is asked by a cast or a test: its dynamic type,
// and for a union, that of what it holds (#983).
const SableTypeMetadata *sable_opaque_held_type(void *value, const SableTypeMetadata *type) {
    while ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        const SableTypeMetadata *held = sable_union_case_metadata(value, type);
        value = sable_union_case_payload(value, type);
        type = held;
    }

    return sable_opaque_type(value, type);
}

// Where what sable_opaque_held_type gives the type of is: the value, or what
// the existential, the 'any Error' or the union it is holds.
void *sable_opaque_held(void *value, const SableTypeMetadata *type) {
    while ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        const SableTypeMetadata *held = sable_union_case_metadata(value, type);
        value = sable_union_case_payload(value, type);
        type = held;
    }

    bool boxed = type->kind == SABLE_KIND_EXISTENTIAL || is_any_error(type);
    void *box = boxed ? *(void *const *)value : NULL;
    return box == NULL ? value : sable_box_held(box);
}

// What writes out a value of each type unspecialized code was given, as an
// interpolation would: registered by each image as it starts, with the
// type's metadata, and found by it (or, across images, by the type's name).
typedef SableString *(*SableDescriber)(void *value, const SableTypeMetadata *type);

// What an image registers of a type: a function for its values, of the
// registry's own type. A plugin's is found and called with the thread
// entered (objects.c), so that an unload waits for it to return.
typedef void (*SableTypeFunction)(void);

typedef struct SableTypeRecord {
    int64_t image;
    const SableTypeMetadata *type;
    SableTypeFunction function;
} SableTypeRecord;

// A registry for each kind of function, by its SABLE_REGISTERS_*; the places
// of the kinds that are not a type's function hold none. And the members of
// the types that ask for theirs to be callable, which no entry lists.
enum { REGISTERS_CALLABLE = SABLE_REGISTERS_ASKING_TEMPLATE + 1, FUNCTION_KINDS };

static SableRegistry type_functions[FUNCTION_KINDS];

static void register_function(int64_t kind, const SableTypeMetadata *type, SableTypeFunction function) {
    type_functions[kind].size = sizeof(SableTypeRecord);
    registry_add(&type_functions[kind], &(SableTypeRecord){ .type = type, .function = function });
}

// The function of a type, by its record or, of another image's, by its
// name; null where there is none. The thread stays 'entered' where it is a
// plugin's, until function_done says that it has been called.
static SableTypeFunction function_for(int64_t kind, const SableTypeMetadata *type, bool *entered) {
    *entered = false;
    if (linked_images) {
        const void *own = entry_made(type, kind, NULL);
        if (own != NULL) {
            return (SableTypeFunction)(uintptr_t)own;
        }
    }

    registry_enter();
    const SableTypeRecord *found = NULL;
    int64_t passed = 0;
    SableTypeWalk walk = walk_type(&type_functions[kind], type);
    for (const SableTypeRecord *at; (at = walk_next(&walk)) != NULL;) {
        if (at->type == type) {
            found = at;
            break;
        }

        if (!sable_metadata_equal(at->type, type)) {
            passed++;
        } else if (found == NULL && !image_leaves(at->image)) {
            found = at;
        }
    }

    records_pass(passed);

    SableTypeFunction function = found == NULL ? NULL : found->function;
    *entered = found != NULL && found->image != 0;
    if (!*entered) {
        registry_leave();
    }

    if (linked_images && function == NULL) {
        function = (SableTypeFunction)(uintptr_t)entry_made_for_equal(type, kind, NULL);
    }

    return function;
}

static inline void function_done(bool entered) {
    if (__builtin_expect(entered, 0)) {
        registry_leave();
    }
}

void sable_register_describer(const SableTypeMetadata *type, SableDescriber describe) {
    register_function(SABLE_REGISTERS_DESCRIBER, type, (SableTypeFunction)describe);
}

// A value of a type no image registered a describer for: one generic code
// compiled once made at run time (below).
static SableString *described_as_made(void *value, const SableTypeMetadata *type, bool debug);

// How many objects are being written out by the description the compiler
// writes for a class, one inside another, on this thread. Past eight one is
// '...', however the description came to it, so that a cycle through
// existentials ends (#824). Nothing else is counted: a value leads back to
// itself through an object alone, and what a type's own Debug or Formattable
// writes is the program's to end (#1860).
static _Thread_local int64_t describing_depth;
#define SABLE_DESCRIBING_DEPTH 8

// Around what a class's describer writes: whether it is to write the object,
// and, where it was, that it has.
bool sable_describe_enter(void) {
    if (describing_depth >= SABLE_DESCRIBING_DEPTH) {
        return false;
    }

    describing_depth++;
    return true;
}

void sable_describe_leave(void) {
    describing_depth--;
}

// The objects written out so far on this thread, while a description writes
// each once ('sable_describe_once_begin'): a hash table by address, half
// empty at least, each object kept so that no other has its address before
// the end. Objects that lead back to one another are otherwise written again
// wherever they are met, which grows with the paths between them (#1721).
typedef struct {
    int64_t scopes;
    int64_t count;
    int64_t capacity;
    void **objects;
} DescribedOnce;

static _Thread_local DescribedOnce described_once;

static void described_once_put(void **objects, int64_t capacity, void *object) {
    uint64_t at = ((uint64_t)(uintptr_t)object >> 4) * 0x9E3779B97F4A7C15u;
    at ^= at >> 32;
    while (objects[at & (uint64_t)(capacity - 1)] != NULL) {
        if (objects[at & (uint64_t)(capacity - 1)] == object) {
            return;
        }

        at++;
    }

    sable_retain(object);
    objects[at & (uint64_t)(capacity - 1)] = object;
    described_once.count++;
}

// Sable.Testing's, around a description for a report: until as many ends,
// an object met again is not written out again.
void sable_describe_once_begin(void) {
    described_once.scopes++;
}

void sable_describe_once_end(void) {
    if (--described_once.scopes > 0) {
        return;
    }

    // A deinit run here may describe something itself.
    DescribedOnce done = described_once;
    described_once = (DescribedOnce){0};
    for (int64_t i = 0; i < done.capacity; i++) {
        sable_release(done.objects[i]);
    }

    free(done.objects);
}

// What a caught panic is to put back of the descriptions it jumped out of
// (sable_panic_catch, #1861): how deep they were, and how many wrote each
// object once.
static void describing_as_it_was(int64_t depth, int64_t scopes) {
    describing_depth = depth;
    while (described_once.scopes > scopes) {
        sable_describe_once_end();
    }
}

// Asked by a class's describer: whether the object has been written out in
// this description, which it then has.
bool sable_describe_again(void *object) {
    DescribedOnce *once = &described_once;
    if (once->scopes == 0) {
        return false;
    }

    if (once->count * 2 >= once->capacity) {
        int64_t capacity = once->capacity == 0 ? 64 : once->capacity * 2;
        void **objects = calloc((size_t)capacity, sizeof(void *));
        if (objects == NULL) {
            sable_trap("out of memory");
        }

        once->count = 0;
        for (int64_t i = 0; i < once->capacity; i++) {
            if (once->objects[i] != NULL) {
                described_once_put(objects, capacity, once->objects[i]);
                sable_release(once->objects[i]);
            }
        }

        free(once->objects);
        once->objects = objects;
        once->capacity = capacity;
    }

    int64_t before = once->count;
    described_once_put(once->objects, once->capacity, object);
    return once->count == before;
}

static void no_description(const SableTypeMetadata *type) {
    char message[512];
    snprintf(message, sizeof message, "a '%s' with no description", type_name_of(type) == NULL ? "?" : type_name_of(type));
    trap_here(message);
}

static SableString *described_by(int64_t kind, void *value, const SableTypeMetadata *type, bool debug) {
    bool entered;
    SableDescriber describe = (SableDescriber)function_for(kind, type, &entered);
    SableString *text = describe != NULL ? describe(value, type) : described_as_made(value, type, debug);
    function_done(entered);
    if (text == NULL) {
        no_description(type);
    }

    return text;
}

// A value of a type a pass of the compiler named (DescribeBoxes), written
// from its parts: 'made' is the metadata made here of the same type.
SableString *sable_describe_made(void *value, const SableTypeMetadata *made, int64_t debug) {
    SableString *text = described_as_made(value, made, debug != 0);
    if (text == NULL) {
        no_description(made);
    }

    return text;
}

SableString *sable_opaque_describe(void *value, const SableTypeMetadata *type) {
    return described_by(SABLE_REGISTERS_DESCRIBER, value, type, false);
}

// The same for '"\(x:?)"': what writes a value out as Debug describes it.
void sable_register_debug_describer(const SableTypeMetadata *type, SableDescriber describe) {
    register_function(SABLE_REGISTERS_DEBUG_DESCRIBER, type, (SableTypeFunction)describe);
}

SableString *sable_opaque_debug_describe(void *value, const SableTypeMetadata *type) {
    return described_by(SABLE_REGISTERS_DEBUG_DESCRIBER, value, type, true);
}

int64_t sable_enum_tag(const void *value, const SableTypeMetadata *type);
void *sable_enum_payload(void *value, const SableTypeMetadata *type);
void sable_enum_inject(void *value, int64_t tag, const SableTypeMetadata *type);
void *sable_opaque_erase_error(void *value, const SableTypeMetadata *type);
static bool is_error_object(const SableTypeMetadata *type);

// What boxes an error of each type unspecialized code may throw on as
// 'any Error' (#297): registered by each image as it starts, as describers
// are. The eraser copies the value into a box of its type; the value, which
// the call takes, is then destroyed.
typedef void *(*SableErrorEraser)(void *value, const SableTypeMetadata *type);

void sable_register_error_eraser(const SableTypeMetadata *type, SableErrorEraser erase) {
    register_function(SABLE_REGISTERS_ERASER, type, (SableTypeFunction)erase);
}

// The value boxed by its type's eraser, or null where no image made one; by
// the one for a type made at run time (SilGen.madeErrorEraser), which is
// registered of a null type.
static void *erased_by(const SableTypeMetadata *registered, void *value, const SableTypeMetadata *type) {
    bool entered;
    SableErrorEraser erase = (SableErrorEraser)function_for(SABLE_REGISTERS_ERASER, registered, &entered);
    void *boxed = erase == NULL ? NULL : erase(value, type);
    function_done(entered);
    return boxed;
}

void *sable_opaque_erase_error(void *value, const SableTypeMetadata *type) {
    // One that is an 'any Error' already, and a union's case.
    if (is_any_error(type)) {
        return *(void **)value;
    }

    if ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        return sable_opaque_erase_error(sable_union_case_payload(value, type), sable_union_case_metadata(value, type));
    }

    void *boxed = erased_by(type, value, type);
    if (boxed == NULL) {
        sable_trap("an error with no way to box it as 'any Error'");
    }

    SABLE_WITNESS(type, destroy)(value, type);
    return boxed;
}

// The object a value is as an 'any Error', or null where its type does not
// conform to Error (#945): one that is an 'any Error' already, shared; a
// union's case, as one of its own type; any other, copied into an object by
// its type's eraser — for an object, its own class's, or the nearest one's
// above it. The value stays the caller's.
static void *error_made(void *value, const SableTypeMetadata *type) {
    if (is_error_object(type)) {
        sable_retain(*(void **)value);
        return *(void **)value;
    }

    if ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        return error_made(sable_union_case_payload(value, type), sable_union_case_metadata(value, type));
    }

    if (!conforms_by_name(type, "Sable.Core.Error", strlen("Sable.Core.Error"))) {
        return NULL;
    }

    for (const SableTypeMetadata *at = type; at != NULL; at = superclass_of(at)) {
        void *boxed = erased_by(at, value, at);
        if (boxed != NULL) {
            return boxed;
        }
    }

    void *boxed = erased_by(NULL, value, type);
    if (boxed == NULL) {
        sable_trap("an error with no way to box it as 'any Error'");
    }

    return boxed;
}

// What a box holds as an 'any Error' ('e as? any Error', #945), or null:
// the box itself, where it is an error's.
void *sable_box_error(void *box) {
    const SableTypeMetadata *box_type = object_type(box);
    if (is_error_object(box_type)) {
        sable_retain(box);
        return box;
    }

    return error_made((char *)box + type_fields(box_type)[0].offset, sable_box_value_metadata(box));
}

// ---- Structural unions of types known only at run time --------------------

// 'A | B' where A and B are type parameters or associated types (#297): the
// union the compiler makes of the types they are, as a symbol's is
// normalized — Never adds no case, two alike are one, a union's cases are
// its own, and with 'any Error' among them it is that — its cases in the
// order of their types' names, as the compiler lays one out it knows.
typedef struct SableStructuralUnion {
    int64_t count;
    const SableTypeMetadata **cases;
    SableTypeMetadata *type; // an aggregate made at run time
    struct SableStructuralUnion *next;
} SableStructuralUnion;

static SableStructuralUnion *structural_unions;

static const SableTypeMetadata *structural_union_made(const SableTypeMetadata *const *cases, int64_t count);
static const SableTypeMetadata *optional_made(const SableTypeMetadata *wrapped, int64_t *some);

// Never's metadata is '()'s.
static bool is_never(const SableTypeMetadata *type) {
    return type_name_of(type) != NULL && strcmp(type_name_of(type), "()") == 0;
}

// 'any Error''s own class, or the one an error of a type is held in.
static bool is_error_object(const SableTypeMetadata *type) {
    for (; type != NULL; type = superclass_of(type)) {
        if (is_any_error(type)) {
            return true;
        }
    }

    return false;
}

// The cases of a union being made: as many as it has, the first few with no
// allocation.
enum { UNION_FEW = 64 };

typedef struct UnionCases {
    int64_t count, capacity;
    const SableTypeMetadata **more; // null: they are in 'few'
    const SableTypeMetadata *few[UNION_FEW];
} UnionCases;

static const SableTypeMetadata **union_cases(UnionCases *cases) {
    return cases->more != NULL ? cases->more : cases->few;
}

static void union_insert(UnionCases *cases, int64_t at, const SableTypeMetadata *type) {
    if (cases->count == (cases->more != NULL ? cases->capacity : UNION_FEW)) {
        cases->capacity = cases->count * 2;
        const SableTypeMetadata **more = realloc(cases->more, (size_t)cases->capacity * sizeof *more);
        if (more == NULL) {
            sable_trap("out of memory");
        }

        if (cases->more == NULL) {
            memcpy(more, cases->few, sizeof cases->few);
        }

        cases->more = more;
    }

    const SableTypeMetadata **all = union_cases(cases);
    memmove(all + at + 1, all + at, (size_t)(cases->count - at) * sizeof *all);
    all[at] = type;
    cases->count++;
}

static void union_add(const SableTypeMetadata *type, UnionCases *cases) {
    if ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        for (int64_t i = 0; i < type->argument_count; i++) {
            union_add(type_argument(type, i), cases);
        }

        return;
    }

    if (is_never(type)) {
        return;
    }

    const SableTypeMetadata **all = union_cases(cases);
    int64_t at = 0;
    for (; at < cases->count; at++) {
        if (sable_metadata_equal(all[at], type)) {
            return;
        }

        if (strcmp(type_name_of(all[at]), type_name_of(type)) > 0) {
            break;
        }
    }

    for (int64_t i = at; i < cases->count; i++) {
        if (sable_metadata_equal(all[i], type)) {
            return;
        }
    }

    union_insert(cases, at, type);
}

const SableTypeMetadata *sable_structural_union_type(int64_t count, const SableTypeMetadata *const *members) {
    UnionCases cases;
    cases.count = 0;
    cases.more = NULL;
    for (int64_t i = 0; i < count; i++) {
        union_add(members[i], &cases);
    }

    const SableTypeMetadata **all = union_cases(&cases), *found = NULL;
    for (int64_t i = 0; i < cases.count && found == NULL; i++) {
        found = is_any_error(all[i]) ? all[i] : NULL;
    }

    if (found == NULL) {
        found = cases.count == 0 ? members[0] : cases.count == 1 ? all[0] : structural_union_made(all, cases.count);
    }

    free(cases.more);
    return found;
}

// A structural union as one made at run time, whoever made its metadata.
static const SableTypeMetadata *union_instance(const SableTypeMetadata *type) {
    UnionCases cases;
    cases.count = 0;
    cases.more = NULL;
    for (int64_t i = 0; i < type->argument_count; i++) {
        union_insert(&cases, i, type_argument(type, i));
    }

    const SableTypeMetadata *made = structural_union_made(union_cases(&cases), cases.count);
    free(cases.more);
    return made;
}

const SableTypeMetadata *sable_union_case_metadata(const void *value, const SableTypeMetadata *type) {
    return type_argument(type, sable_enum_tag(value, union_instance(type)));
}

void *sable_union_case_payload(void *value, const SableTypeMetadata *type) {
    return sable_enum_payload(value, union_instance(type));
}

// A value moved into a union it is a member of, or whose cases all are.
void sable_union_inject(void *value, const SableTypeMetadata *type, void *into, const SableTypeMetadata *to) {
    if (sable_metadata_equal(type, to)) {
        memcpy(into, value, (size_t)type->size);
        return;
    }

    if (is_any_error(to)) {
        *(void **)into = sable_opaque_erase_error(value, type);
        return;
    }

    if ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        sable_union_inject(sable_union_case_payload(value, type), sable_union_case_metadata(value, type), into, to);
        return;
    }

    for (int64_t i = 0; i < to->argument_count; i++) {
        if (sable_metadata_equal(type_argument(to, i), type)) {
            const SableTypeMetadata *instance = union_instance(to);
            memset(into, 0, (size_t)to->size);
            memcpy(sable_enum_payload(into, instance), value, (size_t)type->size);
            sable_enum_inject(into, i, instance);
            return;
        }
    }

    sable_trap("an error that is no case of the union thrown");
}

// ---- Opening a Type (#297 stage 6) -------------------------------------------

// Never's table of its conformance to Error, and to what Error refines: it
// has no values to call anything on, and no record. Its metadata is '()'s.
static const struct SableNothingTable {
    const SableProtocol *protocol;
    int64_t associated_type_count;
    const SableTypeMetadata *const *associated_types;
    int64_t associated_conformance_count;
    const SableAssociatedConformance *associated_conformances;
    int64_t base_count;
    const SableWitnessTable *const *bases;
    int64_t requirement_count;
    void *const requirements[8];
} nothing_table;

static const SableWitnessTable *const nothing_bases[8] = {
    (const SableWitnessTable *)&nothing_table, (const SableWitnessTable *)&nothing_table, (const SableWitnessTable *)&nothing_table,
    (const SableWitnessTable *)&nothing_table, (const SableWitnessTable *)&nothing_table, (const SableWitnessTable *)&nothing_table,
    (const SableWitnessTable *)&nothing_table, (const SableWitnessTable *)&nothing_table,
};

static const struct SableNothingTable nothing_table = {NULL, 0, NULL, 0, NULL, 8, nothing_bases, 8, {NULL}};

static bool is_nothing(const SableTypeMetadata *type, const SableProtocol *protocol) {
    return type->size == 0 && type_name_of(type) != NULL && strcmp(type_name_of(type), "()") == 0 && protocol_name(protocol) != NULL
           && (strcmp(protocol_name(protocol), "Sable.Core.Error") == 0 || strcmp(protocol_name(protocol), "Sable.Core.Debug") == 0);
}

// A call that opens a Type runs generic code compiled once with the type's
// metadata, and asks the registry for the tables of its conformances: a
// type that does not conform is a trap, naming both.
const SableWitnessTable *sable_witness_table_required(const SableTypeMetadata *type, const SableProtocol *protocol) {
    const SableWitnessTable *table = sable_witness_table(type, protocol);
    if (table == NULL && is_nothing(type, protocol)) {
        return (const SableWitnessTable *)&nothing_table;
    }

    if (table == NULL) {
        char message[512];
        snprintf(message, sizeof message, "'%s' does not conform to '%s'", type_name_of(type) == NULL ? "?" : type_name_of(type),
                 protocol_name(protocol) == NULL ? "?" : protocol_name(protocol));
        trap_here(message);
    }

    return table;
}

// The code a type is opened for is compiled once, and copies the type's
// values: one that is @noncopy has no copy to give.
void sable_opened_copyable(const SableTypeMetadata *type) {
    if ((type->flags & SABLE_TYPE_NONCOPYABLE) != 0) {
        char message[512];
        snprintf(message, sizeof message, "'%s' is @noncopy, so it cannot be opened: code compiled once for any type copies its values",
                 type_name_of(type) == NULL ? "?" : type_name_of(type));
        trap_here(message);
    }
}

// Code that asks its type to be Sendable or PlainData, the flag that says it:
// neither has a table a call could ask the registry for.
void sable_opened_meets(const SableTypeMetadata *type, int64_t flag) {
    if ((type->flags & flag) == 0) {
        char message[512];
        snprintf(message, sizeof message, "'%s' does not conform to 'Sable.Core.%s'", type_name_of(type) == NULL ? "?" : type_name_of(type),
                 flag == SABLE_TYPE_PLAIN ? "PlainData" : "Sendable");
        trap_here(message);
    }
}

// Where such a call's result of the opened type is written: a buffer the
// metadata sizes, all zeros, let go by sable_opaque_box or, when the call
// throws, sable_opaque_free.
void *sable_opaque_alloc(const SableTypeMetadata *type) {
    void *buffer = calloc(1, type->size > 0 ? (size_t)type->size : 1);
    if (buffer == NULL) {
        sable_trap("out of memory");
    }

    return buffer;
}

void sable_opaque_free(void *buffer) {
    free(buffer);
}

// What boxes a value of each type such a call may erase a result of as an
// existential: registered by each image as it starts, as describers are. The
// boxer copies the value into the box an existential keeps a value of its
// type in; the value, which the call takes, is then destroyed, and its
// buffer let go.
typedef void *(*SableBoxer)(void *value, const SableTypeMetadata *type);

void sable_register_boxer(const SableTypeMetadata *type, SableBoxer box) {
    register_function(SABLE_REGISTERS_BOXER, type, (SableTypeFunction)box);
}

// What converts the closures of a generic struct that holds closures of its
// type parameters ('Next<T> { let run: () -> T }', #883): code compiled once
// holds them in the generic convention, and an existential or a value of a
// type parameter in the convention of the types, where code that knows them
// reads them. Made by each image for the instances it knows, registered as
// boxers are, and asked only where code compiled once gives such a value
// away or takes one ('reconvene_known', 'reconvene_generic'): a type no image
// knows has none, and its value stays as it is, which only code compiled
// once can read, both ways alike.
typedef void (*SableReconvener)(void *value, int64_t to_known);

void sable_register_reconvener(const SableTypeMetadata *type, SableReconvener convert) {
    register_function(SABLE_REGISTERS_RECONVENER, type, (SableTypeFunction)convert);
}

// The value at 'value', of the type, its closures converted in place: to the
// convention of its types ('to_known') or to the generic one.
void sable_reconvene(void *value, const SableTypeMetadata *type, int64_t to_known) {
    bool entered;
    SableReconvener convert = (SableReconvener)function_for(SABLE_REGISTERS_RECONVENER, type, &entered);
    if (convert != NULL) {
        convert(value, to_known);
    }

    function_done(entered);
}

// The types that ask for their members to be callable ('@reflectable(callable)',
// docs/06 section 6.3), registered by each image as it starts, each with the
// function that gives its members' descriptors, an array.
typedef void *(*SableCallables)(void);

void sable_register_callable(const SableTypeMetadata *type, SableCallables members) {
    register_function(REGISTERS_CALLABLE, type, (SableTypeFunction)members);
}

// Those there were as this thread last asked how many, which its asking of
// each by its index reads: the thread stays pinned from the one to the last
// of the others (Type.callableMembers, PluginContext.types), so that a
// plugin loaded or unloaded meanwhile changes nothing under it.
static _Thread_local const SableTypeRecord *callables_counted;

int64_t sable_callable_type_count(void) {
    int64_t count;
    callables_counted = registry_read(&type_functions[REGISTERS_CALLABLE], &count);
    return count;
}

const SableTypeMetadata *sable_callable_type(int64_t index) {
    return callables_counted[index].type;
}

SableCallables sable_callable_members(int64_t index) {
    return (SableCallables)callables_counted[index].function;
}

// The image that registered it: 0, the program, or a plugin's (#243).
int64_t sable_callable_image(int64_t index) {
    return callables_counted[index].image;
}

static void *box_made(void *value, const SableTypeMetadata *type);

void *sable_opaque_box(void *buffer, const SableTypeMetadata *type) {
    // Of a union, the value it holds: no box holds a union (#983).
    while ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        const SableTypeMetadata *held = sable_union_case_metadata(buffer, type);
        void *own = sable_opaque_alloc(held);
        SABLE_WITNESS(held, initialize_with_take)(own, sable_union_case_payload(buffer, type), held);
        free(buffer);
        buffer = own;
        type = held;
    }

    // An existential's value is in a box already: that one, taken.
    if (type->kind == SABLE_KIND_EXISTENTIAL) {
        void *held = *(void **)buffer;
        free(buffer);
        return held;
    }

    // No image knows an instance of a generic type made at run time: its box's class is made here too.
    bool entered;
    SableBoxer box = (SableBoxer)function_for(SABLE_REGISTERS_BOXER, type, &entered);
    void *boxed = box != NULL ? box(buffer, type) : box_made(buffer, type);
    function_done(entered);
    SABLE_WITNESS(type, destroy)(buffer, type);
    free(buffer);
    return boxed;
}

// 'value as? P' of a type parameter's value that is an optional, at any
// depth: what it holds, boxed as sable_opaque_box boxes it, as a specialized
// build casts what an optional holds; null where it holds none. The buffer is
// taken, as sable_opaque_box takes it. An optional '()' is boxed as it is.
void *sable_opaque_box_unwrapped(void *buffer, const SableTypeMetadata *type) {
    while (type->kind == SABLE_KIND_OPTIONAL && type->argument_count == 1) {
        const SableTypeMetadata *wrapped = type_argument(type, 0);
        if (is_never(wrapped)) {
            break;
        }

        int64_t some;
        const SableTypeMetadata *optional = optional_made(wrapped, &some);
        if (sable_enum_tag(buffer, optional) != some) {
            free(buffer);
            return NULL;
        }

        void *held = sable_opaque_alloc(wrapped);
        SABLE_WITNESS(wrapped, initialize_with_take)(held, sable_enum_payload(buffer, optional), wrapped);
        free(buffer);
        buffer = held;
        type = wrapped;
    }

    return sable_opaque_box(buffer, type);
}

// What the optional a box holds does, in a box of its own, as 'e as? Int' of
// an 'any Any' made of an 'Int?' asks for it (#1386); null where the box holds
// no optional, or 'none'. The 'none' of an 'Int??' is an 'Int?' too, its 'none'.
void *sable_box_unwrapped(const void *box) {
    box = sable_box_innermost(box);
    const SableTypeMetadata *box_type = object_type(box);
    const SableTypeMetadata *type = box_type->argument_count == 1 ? type_argument(box_type, 0) : NULL;
    if (type == NULL || type->kind != SABLE_KIND_OPTIONAL || type->argument_count != 1) {
        return NULL;
    }

    const SableTypeMetadata *wrapped = type_argument(type, 0);
    if (is_never(wrapped)) {
        return NULL;
    }

    int64_t some;
    void *value = (char *)box + type_fields(box_type)[0].offset;
    const SableTypeMetadata *optional = optional_made(wrapped, &some);
    if (sable_enum_tag(value, optional) == some) {
        void *held = sable_opaque_alloc(wrapped);
        SABLE_WITNESS(wrapped, initialize_with_copy)(held, sable_enum_payload(value, optional), wrapped);
        void *outer = sable_opaque_box(held, wrapped);

        // Of an existential made of another instance's (#1399), that one's box.
        void *inner = sable_box_innermost(outer);
        if (inner != outer) {
            sable_retain(inner);
            sable_release(outer);
        }

        return inner;
    }

    if (wrapped->kind != SABLE_KIND_OPTIONAL || wrapped->argument_count != 1 || is_never(type_argument(wrapped, 0))) {
        return NULL;
    }

    void *held = sable_opaque_alloc(wrapped);
    const SableTypeMetadata *inner = optional_made(type_argument(wrapped, 0), &some);
    sable_enum_inject(held, 1 - some, inner);
    return sable_opaque_box(held, wrapped);
}

// Whether a box holds the 'none' of an optional, which is one of whichever
// optional a cast asks for (#1518).
bool sable_box_holds_none(const void *box) {
    box = sable_box_innermost(box);
    const SableTypeMetadata *box_type = object_type(box);
    const SableTypeMetadata *type = box_type->argument_count == 1 ? type_argument(box_type, 0) : NULL;
    if (type == NULL || type->kind != SABLE_KIND_OPTIONAL || type->argument_count != 1) {
        return false;
    }

    const SableTypeMetadata *wrapped = type_argument(type, 0);
    if (is_never(wrapped)) {
        return true;
    }

    int64_t some;
    const SableTypeMetadata *optional = optional_made(wrapped, &some);
    return sable_enum_tag((char *)box + type_fields(box_type)[0].offset, optional) != some;
}

// 'e as? T' in code that knows T only by its metadata (#297): an existential
// is asked of the caster the image made where the type was known, registered
// as boxers are, or, with none, of the registry; any other type is the one
// the box holds, or for a class one it derives from. The value is copied to
// 'into' when the box holds one.
typedef bool (*SableCaster)(void *box, void *into);

void sable_register_caster(const SableTypeMetadata *type, SableCaster cast) {
    register_function(SABLE_REGISTERS_CASTER, type, (SableTypeFunction)cast);
}

// Whether values of a type are of an existential one of whose protocols is an
// instance of a generic one, as the caster of that existential, made with it,
// finds of a box.
typedef bool (*SableTeller)(const SableTypeMetadata *type);

void sable_register_teller(const SableTypeMetadata *type, SableTeller tell) {
    register_function(SABLE_REGISTERS_TELLER, type, (SableTypeFunction)tell);
}

static bool is_told_one(const SableTypeMetadata *type, const SableTypeMetadata *of) {
    bool entered;
    SableTeller tell = (SableTeller)function_for(SABLE_REGISTERS_TELLER, of, &entered);
    bool is_one = tell != NULL && tell(type);
    function_done(entered);
    return is_one;
}

// The existential of a box's value, its protocols named by the type ('any
// M.Shape & M.Named'): the box, shared, the value's metadata and its tables.
static bool existential_made(void *box, const SableTypeMetadata *held, const SableTypeMetadata *to, void **into) {
    const char *parts = type_name_of(to) + 4;
    if (strchr(parts, '<') != NULL || strchr(parts, '$') != NULL) {
        return false;
    }

    // Nothing is written before each of the tables is found.
    const void *few[16];
    size_t count = 0;
    for (const char *at = strcmp(parts, "Any") == 0 ? NULL : parts; at != NULL; count++) {
        at = strstr(at, " & ");
        at = at == NULL ? NULL : at + 3;
    }

    const void **tables = count <= sizeof few / sizeof few[0] ? few : malloc(count * sizeof *tables);
    if (tables == NULL) {
        sable_trap("out of memory");
    }

    bool conforms = true;
    for (size_t i = 0; i < count && conforms; i++) {
        const char *end = strstr(parts, " & ");
        size_t length = end == NULL ? strlen(parts) : (size_t)(end - parts);
        char room[PART_ROOM];
        char *part = part_text(room, parts, length);
        SableProtocol protocol;
        sable_set_ref(&protocol.name, part);
        tables[i] = sable_witness_table(held, &protocol);
        part_done(room, part);
        conforms = tables[i] != NULL;
        parts += length + 3;
    }

    if (conforms) {
        sable_retain(box);
        into[0] = box;
        memcpy((char *)into + sizeof(void *), &held, sizeof held);
        memcpy(into + 2, tables, count * sizeof *tables);
    }

    if (tables != few) {
        free(tables);
    }

    return conforms;
}

static bool box_cast(void *box, const SableTypeMetadata *to, void *into);

// Where a box holds a value of the type: the header's end, rounded up to the
// type's alignment. The header is 16 bytes, but 12 on wasm32, where a value
// aligned to 8 is at 16 (#1863).
static inline int64_t box_offset(const SableTypeMetadata *type) {
    int64_t alignment = type->alignment < 1 ? 1 : type->alignment;
    return ((int64_t)sizeof(SableObject) + alignment - 1) & -alignment;
}

// Of a box, and where that is not one, of what an optional it holds does.
bool sable_existential_cast(void *box, const SableTypeMetadata *to, void *into) {
    if (box_cast(box, to, into)) {
        return true;
    }

    void *held = sable_box_unwrapped(box);
    if (held == NULL) {
        if (to->kind != SABLE_KIND_OPTIONAL || to->argument_count != 1 || !sable_box_holds_none(box)) {
            return false;
        }

        memset(into, 0, (size_t)to->size);
        if (!is_never(type_argument(to, 0))) {
            int64_t some;
            const SableTypeMetadata *optional = optional_made(type_argument(to, 0), &some);
            sable_enum_inject(into, 1 - some, optional);
        }

        return true;
    }

    bool is_one = sable_existential_cast(held, to, into);
    sable_release(held);
    return is_one;
}

static bool box_cast(void *box, const SableTypeMetadata *to, void *into) {
    // An 'any Error' a box holds is asked by its object, a box itself (#948).
    box = box_opened(box);

    // To 'any Error': the box itself, where it is one, or what it holds.
    if (is_any_error(to)) {
        void *error = sable_box_error(box);
        *(void **)into = error;
        return error != NULL;
    }

    const SableTypeMetadata *held = sable_box_value_metadata(box);
    // To a structural union: one of its cases' types, put in it, each asked
    // for as a cast to it asks.
    if ((to->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        const SableTypeMetadata *instance = union_instance(to);
        memset(into, 0, (size_t)to->size);
        for (int64_t i = 0; i < to->argument_count; i++) {
            if (sable_existential_cast(box, type_argument(to, i), sable_enum_payload(into, instance))) {
                sable_enum_inject(into, i, instance);
                return true;
            }
        }

        return false;
    }

    if (to->kind == SABLE_KIND_EXISTENTIAL && type_name_of(to) != NULL && strncmp(type_name_of(to), "any ", 4) == 0) {
        bool entered;
        SableCaster cast = (SableCaster)function_for(SABLE_REGISTERS_CASTER, to, &entered);
        bool is_one = cast != NULL ? cast(box, into) : existential_made(box, held, to, into);
        function_done(entered);
        return is_one;
    }

    // To an optional, 'as! T' with T an Int?, of a box holding no Int? but
    // an Int (#509): that Int, as some, laid out as the compiler lays out
    // the optional, which an optional made here from its wrapped type is.
    if (to->kind == SABLE_KIND_OPTIONAL && to->argument_count == 1 && !is_same_or_derived(held, to)) {
        int64_t some;
        const SableTypeMetadata *optional = optional_made(type_argument(to, 0), &some);
        memset(into, 0, (size_t)to->size);
        if (!sable_existential_cast(box, type_argument(to, 0), sable_enum_payload(into, optional))) {
            return false;
        }

        sable_enum_inject(into, some, optional);
        return true;
    }

    // To a metatype: the type the box holds, whichever it was given as (#6794).
    if (to->kind == SABLE_KIND_METATYPE) {
        const SableTypeMetadata *type = held->kind == SABLE_KIND_METATYPE ? *(const SableTypeMetadata *const *)((const char *)box + box_offset(held)) : NULL;
        if (type == NULL || !is_metatype_value(type, to)) {
            return false;
        }

        memcpy(into, &type, sizeof type);
        return true;
    }

    if (!is_same_or_derived(held, to)) {
        return false;
    }

    SABLE_WITNESS(to, initialize_with_copy)(into, (char *)box + box_offset(to), to);
    return true;
}

// The boxes that an existential has beside a witness table of a plugin's
// though their class is not the plugin's (sable_box_tabled). Each is held
// unowned: its memory stays until it is looked at again, to be seen gone.
typedef struct SableTabledBox {
    struct SableTabledBox *next;
    SableObject *box;
    int64_t image;
} SableTabledBox;

static SableTabledBox *tabled_boxes;
static int64_t tabled_count, tabled_many = 64; // looked through once there are so many
static SpinLock tabled_lock;

// Lets go of those that are gone, and of every one of the image's 'leaked'.
static void tabled_boxes_collect(int64_t leaked) {
    SableTabledBox *gone = NULL;
    spin_lock(&tabled_lock);
    for (SableTabledBox **link = &tabled_boxes; *link != NULL;) {
        SableTabledBox *each = *link;
        if ((object_flags(each->box) & SABLE_DEINITED) || (leaked != 0 && each->image == leaked)) {
            *link = each->next;
            each->next = gone;
            gone = each;
            tabled_count--;
        } else {
            link = &each->next;
        }
    }

    tabled_many = tabled_count < 32 ? 64 : tabled_count * 2;
    spin_unlock(&tabled_lock);
    while (gone != NULL) {
        SableTabledBox *next = gone->next;
        sable_unowned_release(gone->box);
        free(gone);
        gone = next;
    }
}

// Shared, as an unload on another thread looks at it.
static void box_table_noted(SableObject *box, int64_t image) {
    SableTabledBox *made = malloc(sizeof *made);
    if (made == NULL) {
        no_memory();
    }

    sable_share(box);
    sable_unowned_retain(box);
    spin_lock(&tabled_lock);
    *made = (SableTabledBox){ tabled_boxes, box, image };
    __atomic_store_n(&tabled_boxes, made, __ATOMIC_RELEASE);
    bool many = ++tabled_count > tabled_many;
    spin_unlock(&tabled_lock);
    if (many) {
        tabled_boxes_collect(0);
    }
}

static bool box_has_table_of(const SableObject *box, int64_t image) {
    bool found = false;
    spin_lock(&tabled_lock);
    for (const SableTabledBox *each = tabled_boxes; each != NULL && !found; each = each->next) {
        found = each->box == box && each->image == image;
    }

    spin_unlock(&tabled_lock);
    return found;
}

// 'fresh' takes the place of a box in an existential that keeps its tables.
static void box_tables_copied(const SableObject *box, SableObject *fresh) {
    if (__builtin_expect(__atomic_load_n(&tabled_boxes, __ATOMIC_ACQUIRE) == NULL, 1)) {
        return;
    }

    int64_t images[PLUGIN_IMAGES];
    int count = 0;
    spin_lock(&tabled_lock);
    for (const SableTabledBox *each = tabled_boxes; each != NULL && count < PLUGIN_IMAGES; each = each->next) {
        if (each->box == box) {
            images[count++] = each->image;
        }
    }

    spin_unlock(&tabled_lock);
    for (int i = 0; i < count; i++) {
        box_table_noted(fresh, images[i]);
    }
}

// The box at *slot made an existential's own before a witness changes the
// value it holds (#299: a mutating requirement, a setter): when another
// existential shares it, a new box of the same class, holding a copy of the
// value, takes its place. Returns where the value is: just past the
// header, aligned as its type is — what compiled code's 'box_project'
// computes inline.
void *sable_box_unique(void **slot, const SableTypeMetadata *type) {
    SableObject *box = *slot;
    int64_t offset = box_offset(type);
    if (strong_count(box) == 1) {
        return (char *)box + offset;
    }

    SableObject *fresh = sable_alloc(box->type, box->type->size);
    SABLE_WITNESS(type, initialize_with_copy)((char *)fresh + offset, (char *)box + offset, type);
    box_tables_copied(box, fresh);
    *slot = fresh;
    sable_release(box);
    return (char *)fresh + offset;
}

// The box of an existential a plugin makes with a witness table it asked the
// registry for, 'any' taken and given owned: that one, unless the table is a
// plugin's, and the box of a class that is not. An unload that counted the
// plugin's objects would not see that the existential needs it, so its box is
// a copy, which nothing but the existential and its copies has, and is noted.
void *sable_box_tabled(void *any, const SableWitnessTable *table) {
    SableObject *box = any;
    int64_t image = plugin_holding(table);
    if (image == 0 || image == plugin_holding(box->type) || box_has_table_of(box, image)) {
        return box;
    }

    const SableTypeMetadata *box_type = object_type(box);
    const SableTypeMetadata *held = box_type->argument_count == 1 ? type_argument(box_type, 0) : NULL;
    if (held == NULL || SABLE_WITNESS(held, initialize_with_copy) == NULL) {
        box_table_noted(box, image);
        return box;
    }

    int64_t offset = type_fields(box_type)[0].offset;
    SableObject *fresh = sable_alloc(box->type, box->type->size);
    SABLE_WITNESS(held, initialize_with_copy)((char *)fresh + offset, (char *)box + offset, held);
    box_tables_copied(box, fresh);
    box_table_noted(fresh, image);
    sable_release(box);
    return fresh;
}

// A call's cache of the registry's answer for the type it was first asked
// about (#297): the first table found is kept, once, and read without a
// lock; a call asked about another type asks the registry. Null is not kept,
// as a library loaded later may register the conformance.
typedef struct SableWitnessCacheEntry {
    const SableTypeMetadata *type;
    const SableWitnessTable *table;
    struct SableWitnessCacheEntry *made_before; // every entry made, for a plugin's to be forgotten
} SableWitnessCacheEntry;

static SableWitnessCacheEntry *witness_cache_entries;

const SableWitnessTable *sable_witness_table_cached(SableWitnessCacheEntry **cache, const SableTypeMetadata *type, const SableProtocol *protocol) {
    SableWitnessCacheEntry *entry = __atomic_load_n(cache, __ATOMIC_ACQUIRE);
    if (entry != NULL && entry->type == type) {
        return entry->table;
    }

    const SableWitnessTable *table = sable_witness_table(type, protocol);
    if (table == NULL || entry != NULL) {
        return table;
    }

    SableWitnessCacheEntry *made = malloc(sizeof *made);
    if (made == NULL) {
        return table;
    }

    made->type = type;
    made->table = table;
    SableWitnessCacheEntry *expected = NULL;
    if (!__atomic_compare_exchange_n(cache, &expected, made, false, __ATOMIC_RELEASE, __ATOMIC_RELAXED)) {
        free(made);
        return table;
    }

    made->made_before = __atomic_load_n(&witness_cache_entries, __ATOMIC_ACQUIRE);
    while (!__atomic_compare_exchange_n(&witness_cache_entries, &made->made_before, made, true, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) {
    }

    return table;
}

// ---- Optionals, enums, structs and tuples of a type known only at run time --

// An optional, an enum or union, a struct or a tuple with a type parameter's
// value among its parts (#297), as unspecialized code holds one: its metadata
// is made at run time from its parts' — once per set of parts, kept for the
// program's life and at each call that asks — and lays the value out as the
// compiler lays out the same type where it knows its parts (TypeLayout), so
// that code that knows the type passes its own value where unspecialized code
// takes one:
//
// - an enum of two cases, one holding an object or a string and the other
//   nothing, is the reference, null for the empty case;
// - one holding a Bool or a Char, the rest nothing, is that scalar, each empty
//   case one of the values it never takes, in order: 2 on, or U+110000 on;
// - any other is a tag (a byte, or four past 256 cases) and room for the
//   largest payload after it, aligned for the most aligned one;
// - a struct or a tuple is its fields, each at the next offset its alignment
//   allows, as C lays a struct out.
//
// Its copy and destroy go to the active case's payload or each field.
// What a type argument must be for a conditional conformance to hold:
// 'extension Box: P where T: P' requires argument 0 conform to P, 'where T ==
// Int' that it is Int, and 'where A == B' that argument 0 is argument 1.
enum { SHAPE_REQUIRES_PROTOCOL = -1, SHAPE_REQUIRES_TYPE = -2 };

typedef struct SableShapeRequirement {
    int32_t argument;
    int32_t same;    // SHAPE_REQUIRES_*, or the argument it is the same as
    SableRef wanted; // const SableProtocol *, const SableTypeMetadata *, or null
} SableShapeRequirement;

// A conformance a generic type's declaration has: one that always holds
// (no requirements), or one that holds where its arguments meet them.
typedef struct SableShapeConformance {
    SableRef protocol; // const SableProtocol *
    int64_t requirement_count;
    SableRef requirements; // const SableShapeRequirement *
} SableShapeConformance;

// Its pointers to data are SableRefs, as the metadata's are; what it points
// to code with (its vtable's slots, its superclass's accessor) SABLE_AT reads.
typedef struct SableAggregateShape {
    int64_t kind;              // SABLE_KIND_OPTIONAL, _ENUM, _UNION or _STRUCT
    int64_t flags;             // SABLE_TYPE_SENDABLE, of an instance whose type arguments are
    int64_t part_count;        // its cases or fields
    SableRef part_names;       // SableRef[]: each case's or field's name, a const char *
    SableRef name;             // const char *: a generic type's, without its arguments: 'Sable.Core.Outcome'
    int64_t argument_count;    // its type arguments, whose metadata follows the parts'
    int64_t conformance_count; // what its declaration conforms it to
    SableRef conformances;     // const SableShapeConformance *
    SableRef part_labels;      // SableRef[]: each case's payload's labels, 'width, height', or null, or who alone may read each field of a class (field_shown); null for a type with none
    int64_t vtable_count;      // a class's, in a hierarchy: its methods, in the convention of their slots
    SableRef vtable;           // void *const *
    const SableTypeMetadata *(*superclass)(const SableTypeMetadata *self); // and its superclass's metadata from its own; null for none
    SableRef instances;       // in a program of units, never read, so that the linker keeps what was made for its instances (sable.shaped.<hash>); else null
} SableAggregateShape;

// The shape's pointers, read (SableRef).
static inline const char *shape_name(const SableAggregateShape *shape) {
    return SABLE_REF(shape->name);
}

static inline const char *shape_part_name(const SableAggregateShape *shape, int64_t index) {
    return sable_ref((const SableRef *)SABLE_REF(shape->part_names) + index);
}

// Case 'index''s payload's labels, or null.
static inline const char *shape_part_labels(const SableAggregateShape *shape, int64_t index) {
    const SableRef *labels = SABLE_REF(shape->part_labels);
    return labels == NULL ? NULL : sable_ref(labels + index);
}

static bool meets_requirement(const SableTypeMetadata *type, const SableShapeRequirement *requirement) {
    if (requirement->argument >= type->argument_count || requirement->same >= type->argument_count) {
        return false;
    }

    const SableTypeMetadata *argument = type_argument(type, requirement->argument);
    if (requirement->same == SHAPE_REQUIRES_PROTOCOL) {
        return sable_type_conformance(argument, SABLE_REF(requirement->wanted)) != NULL;
    }

    return sable_metadata_equal(argument, requirement->same == SHAPE_REQUIRES_TYPE ? SABLE_REF(requirement->wanted) : type_argument(type, requirement->same));
}

// The conformance records of an instance of a generic type made at run time
// (#297): each its declaration has that holds for these arguments — a
// conditional one where each argument it constrains is what it asks — as the
// compiler gives an instance it knows the arguments of. The registry finds
// its declaration's template tables (sable_register_template).
static void instance_conformances(SableTypeMetadata *type, const SableAggregateShape *shape) {
    if (shape == NULL || shape->conformance_count == 0) {
        return;
    }

    SableConformance *records = calloc((size_t)shape->conformance_count, sizeof *records);
    if (records == NULL) {
        sable_trap("out of memory");
    }

    int64_t count = 0;
    for (int64_t i = 0; i < shape->conformance_count; i++) {
        const SableShapeConformance *conformance = (const SableShapeConformance *)SABLE_REF(shape->conformances) + i;
        bool holds = true;
        for (int64_t j = 0; j < conformance->requirement_count && holds; j++) {
            holds = meets_requirement(type, (const SableShapeRequirement *)SABLE_REF(conformance->requirements) + j);
        }

        if (holds) {
            sable_set_ref(&records[count].protocol, SABLE_REF(conformance->protocol));
            count++;
        }
    }

    type->conformance_count = count;
    sable_set_ref(&type->conformances, records);
}

// LAYOUT_TAG: an enum in its one payload's tag's spare values (#851), as
// the compiler's TypeLayout.tagNiche lays one out: the payload at the start,
// each empty case one of the values from 'spare' on, 'tag_bytes' wide.
enum { LAYOUT_TAGGED = 0, LAYOUT_NULLABLE = 1, LAYOUT_BOOL = 2, LAYOUT_CHAR = 3, LAYOUT_FIELDS = 4, LAYOUT_TAG = 5 };

typedef struct SableAggregateInstance {
    SableTypeMetadata type;
    const SableAggregateShape *shape; // null for a tuple
    int64_t layout;                   // LAYOUT_*
    int64_t payload_offset;           // where an enum's payload is
    int64_t tag_bytes;                // a tagged enum's tag
    int64_t some;                     // the case with the payload, for a nullable or niche layout
    int64_t spare;                    // a niche's first value no payload takes
    int64_t tag_limit;                // the values a tag holds, as far as spare ones go
    int64_t part_count;               // its cases or fields
    int64_t key_count;                // and its type arguments after them
    const SableTypeMetadata **parts;  // each case's payload or null, each field, then each type argument
    SableField *fields;
    struct SableAggregateInstance *next;
} SableAggregateInstance;

static const SableAggregateInstance *aggregate_of(const SableTypeMetadata *type) {
    return (const SableAggregateInstance *)(const void *)type;
}

static int64_t round_up(int64_t offset, int64_t align) {
    return (offset + align - 1) / align * align;
}

int64_t sable_enum_tag(const void *value, const SableTypeMetadata *type) {
    const SableAggregateInstance *instance = aggregate_of(type);
    switch (instance->layout) {
    case LAYOUT_NULLABLE:
        return *(void *const *)value == NULL ? 1 - instance->some : instance->some;
    case LAYOUT_BOOL:
    case LAYOUT_CHAR:
    case LAYOUT_TAG: {
        int64_t scalar = instance->layout == LAYOUT_BOOL || (instance->layout == LAYOUT_TAG && instance->tag_bytes == 1)
                             ? *(const uint8_t *)value
                             : *(const uint32_t *)value;
        if (scalar < instance->spare) {
            return instance->some;
        }

        // The (scalar - spare)th case without a payload.
        int64_t empty = scalar - instance->spare;
        for (int64_t i = 0; i < instance->part_count; i++) {
            if (instance->parts[i] == NULL && empty-- == 0) {
                return i;
            }
        }

        sable_trap("an enum holds no case");
    }
    default:
        return instance->tag_bytes == 1 ? *(const uint8_t *)value : *(const uint32_t *)value;
    }
}

void *sable_enum_payload(void *value, const SableTypeMetadata *type) {
    return (char *)value + aggregate_of(type)->payload_offset;
}

// The case written, once its payload is in place: its tag, or a niche's or a
// null reference's value for an empty case.
void sable_enum_inject(void *value, int64_t tag, const SableTypeMetadata *type) {
    const SableAggregateInstance *instance = aggregate_of(type);
    switch (instance->layout) {
    case LAYOUT_NULLABLE:
        if (tag != instance->some) {
            *(void **)value = NULL;
        }

        return;
    case LAYOUT_BOOL:
    case LAYOUT_CHAR:
    case LAYOUT_TAG: {
        if (tag == instance->some) {
            return;
        }

        int64_t scalar = instance->spare;
        for (int64_t i = 0; i < tag; i++) {
            scalar += instance->parts[i] == NULL;
        }

        if (instance->layout == LAYOUT_BOOL || (instance->layout == LAYOUT_TAG && instance->tag_bytes == 1)) {
            *(uint8_t *)value = (uint8_t)scalar;
        } else {
            *(uint32_t *)value = (uint32_t)scalar;
        }

        return;
    }
    default:
        if (instance->tag_bytes == 1) {
            *(uint8_t *)value = (uint8_t)tag;
        } else {
            *(uint32_t *)value = (uint32_t)tag;
        }
    }
}

// Where a struct's or a tuple's field is.
void *sable_field_address(void *value, int64_t index, const SableTypeMetadata *type) {
    return (char *)value + type_fields(type)[index].offset;
}

// The witnesses of a tagged enum, a struct or a tuple that holds references:
// the active case's payload's, or each field's, where it is.
static void aggregate_copy(void *destination, void *source, const SableTypeMetadata *type) {
    const SableAggregateInstance *instance = aggregate_of(type);
    memmove(destination, source, (size_t)type->size);
    if (instance->layout == LAYOUT_FIELDS) {
        for (int64_t i = 0; i < instance->part_count; i++) {
            const SableTypeMetadata *part = instance->parts[i];
            int64_t offset = type_fields(type)[i].offset;
            SABLE_WITNESS(part, initialize_with_copy)((char *)destination + offset, (char *)source + offset, part);
        }

        return;
    }

    const SableTypeMetadata *payload = instance->parts[sable_enum_tag(source, type)];
    if (payload != NULL) {
        int64_t offset = instance->payload_offset;
        SABLE_WITNESS(payload, initialize_with_copy)((char *)destination + offset, (char *)source + offset, payload);
    }
}

static void aggregate_destroy(void *value, const SableTypeMetadata *type) {
    const SableAggregateInstance *instance = aggregate_of(type);
    if (instance->layout == LAYOUT_FIELDS) {
        for (int64_t i = 0; i < instance->part_count; i++) {
            const SableTypeMetadata *part = instance->parts[i];
            SABLE_WITNESS(part, destroy)((char *)value + type_fields(type)[i].offset, part);
        }

        return;
    }

    const SableTypeMetadata *payload = instance->parts[sable_enum_tag(value, type)];
    if (payload != NULL) {
        SABLE_WITNESS(payload, destroy)((char *)value + instance->payload_offset, payload);
    }
}

static void aggregate_visit(void *value, const SableTypeMetadata *type) {
    const SableAggregateInstance *instance = aggregate_of(type);
    if (instance->layout == LAYOUT_FIELDS) {
        for (int64_t i = 0; i < instance->part_count; i++) {
            const SableTypeMetadata *part = instance->parts[i];
            SABLE_WITNESS(part, visit)((char *)value + type_fields(type)[i].offset, part);
        }

        return;
    }

    const SableTypeMetadata *payload = instance->parts[sable_enum_tag(value, type)];
    if (payload != NULL) {
        SABLE_WITNESS(payload, visit)((char *)value + instance->payload_offset, payload);
    }
}

static const SableValueWitnesses aggregate_witnesses = {
    aggregate_copy, sable_vw_take, sable_vw_assign_with_copy, sable_vw_assign_with_take, aggregate_destroy, aggregate_visit,
};

static SableAggregateInstance *aggregate_instances;

static size_t name_length(const SableTypeMetadata *type) {
    return type == NULL || type_name_of(type) == NULL ? 0 : strlen(type_name_of(type));
}

static const char *name_of(const SableTypeMetadata *type) {
    return type == NULL || type_name_of(type) == NULL ? "" : type_name_of(type);
}

// Whether a label is a field's position, '0', which has none.
static bool is_position(const char *label) {
    return *label >= '0' && *label <= '9';
}

// What a case's payload is, its labels written: '(width: Int, height: M.Label)'
// for 'width, height' and what they label: a tuple of them, or the one. None
// where a field has no label.
static char *labeled_name(const char *labels, const SableTypeMetadata *payload) {
    int64_t count = 1;
    if (is_position(labels)) {
        return NULL;
    }

    for (const char *at = labels; *at != 0; at++) {
        if (*at == ',') {
            count++;
            if (is_position(at + 2)) {
                return NULL;
            }
        }
    }

    if (count > 1 && payload->argument_count != count) {
        return NULL;
    }

    size_t length = strlen(labels) + 3;
    for (int64_t i = 0; i < count; i++) {
        length += 2 + name_length(count == 1 ? payload : type_argument(payload, i));
    }

    char *name = malloc(length);
    if (name == NULL) {
        sable_trap("out of memory");
    }

    char *to = name;
    *to++ = '(';
    const char *label = labels;
    for (int64_t i = 0; i < count; i++) {
        const char *end = strchr(label, ',');
        size_t label_length = end == NULL ? strlen(label) : (size_t)(end - label);
        const char *type = name_of(count == 1 ? payload : type_argument(payload, i));
        if (i > 0) {
            *to++ = ',';
            *to++ = ' ';
        }

        memcpy(to, label, label_length);
        to += label_length;
        *to++ = ':';
        *to++ = ' ';
        memcpy(to, type, strlen(type));
        to += strlen(type);
        label = end == NULL ? label : end + 2;
    }

    *to++ = ')';
    *to = 0;
    return name;
}

// The parts' names joined, between an opening and a closing text.
static char *joined_name(const char *before, int64_t count, const SableTypeMetadata *const *parts, const char *after) {
    size_t length = strlen(before) + strlen(after) + 1;
    for (int64_t i = 0; i < count; i++) {
        length += name_length(parts[i]) + 2;
    }

    char *name = malloc(length);
    if (name == NULL) {
        sable_trap("out of memory");
    }

    strcpy(name, before);
    for (int64_t i = 0; i < count; i++) {
        if (i > 0) {
            strcat(name, ", ");
        }

        strcat(name, name_of(parts[i]));
    }

    strcat(name, after);
    return name;
}

// The name it is written with: 'Int?', '(Int, String)', 'M.Box<Int>'.
static char *aggregate_name(const SableAggregateInstance *made) {
    const SableAggregateShape *shape = made->shape;
    if (shape == NULL) {
        return joined_name("(", made->part_count, made->parts, ")");
    }

    if (shape->kind == SABLE_KIND_OPTIONAL) {
        bool wrapped = sable_is_name_wrapped(made->parts[made->some]);
        return joined_name(wrapped ? "(" : "", 1, &made->parts[made->some], wrapped ? ")?" : "?");
    }

    if (shape->argument_count == 0) {
        return joined_name(shape_name(shape), 0, made->parts, "");
    }

    size_t base = strlen(shape_name(shape));
    char *before = malloc(base + 2);
    if (before == NULL) {
        sable_trap("out of memory");
    }

    memcpy(before, shape_name(shape), base);
    before[base] = '<';
    before[base + 1] = 0;
    char *name = joined_name(before, shape->argument_count, made->parts + made->part_count, ">");
    free(before);
    return name;
}

// That an enum's tag has values to spare from 'first' on, where it has, as
// TypeLayout.spareTag says: an optional of it takes them.
static void spare_tag(SableAggregateInstance *made, int64_t first) {
    if (first < made->tag_limit) {
        made->type.flags |= SABLE_TYPE_SPARE_TAG | (made->tag_bytes == 4 ? SABLE_TYPE_WIDE_TAG : 0) | (int64_t)((uint64_t)first << SABLE_TYPE_SPARE_SHIFT);
    }
}

static void lay_out_enum(SableAggregateInstance *made) {
    const SableTypeMetadata *payload = NULL;
    int64_t payloads = 0, empties = 0;
    for (int64_t i = 0; i < made->part_count; i++) {
        if (made->parts[i] != NULL) {
            payload = made->parts[i];
            made->some = i;
            payloads++;
        } else {
            empties++;
        }
    }

    SableTypeMetadata *type = &made->type;
    if (made->part_count == 2 && payloads == 1 && (payload->flags & SABLE_TYPE_NULLABLE) != 0) {
        made->layout = LAYOUT_NULLABLE;
        type->size = type->alignment = (int64_t)sizeof(void *);
        SABLE_PUT(type->witnesses, &sable_reference_witnesses);
        return;
    }

    if (payloads == 1 && (payload->flags & SABLE_TYPE_BOOL) != 0 && empties <= 254) {
        made->layout = LAYOUT_BOOL;
        made->spare = 2;
        type->size = type->alignment = 1;
        type->flags |= SABLE_TYPE_TRIVIAL;
        SABLE_PUT(type->witnesses, &sable_bits_witnesses);
        return;
    }

    if (payloads == 1 && (payload->flags & SABLE_TYPE_CHAR) != 0 && empties <= 0x7FFFFFFF - 0x110000) {
        made->layout = LAYOUT_CHAR;
        made->spare = 0x110000;
        type->size = type->alignment = 4;
        type->flags |= SABLE_TYPE_TRIVIAL;
        SABLE_PUT(type->witnesses, &sable_bits_witnesses);
        return;
    }

    // In its one payload's tag's spare values, as many as it has.
    if (payloads == 1 && (payload->flags & SABLE_TYPE_SPARE_TAG) != 0) {
        int64_t tag_bytes = (payload->flags & SABLE_TYPE_WIDE_TAG) != 0 ? 4 : 1;
        int64_t first = (int64_t)((uint64_t)payload->flags >> SABLE_TYPE_SPARE_SHIFT);
        int64_t limit = tag_bytes == 1 ? 256 : 0x7FFFFFFF;
        if (first + empties <= limit) {
            made->layout = LAYOUT_TAG;
            made->tag_bytes = tag_bytes;
            made->spare = first;
            made->tag_limit = limit;
            type->size = payload->size;
            type->alignment = payload->alignment;
            bool trivial = (payload->flags & SABLE_TYPE_TRIVIAL) != 0;
            type->flags |= trivial ? SABLE_TYPE_TRIVIAL : 0;
            SABLE_PUT(type->witnesses, trivial ? &sable_bits_witnesses : &aggregate_witnesses);
            spare_tag(made, first + empties);
            return;
        }
    }

    made->layout = LAYOUT_TAGGED;
    made->tag_bytes = made->part_count <= 256 ? 1 : 4;
    made->tag_limit = made->tag_bytes == 1 ? 256 : 0x7FFFFFFF;
    int64_t size = 0, unit = 1;
    bool trivial = true;
    for (int64_t i = 0; i < made->part_count; i++) {
        if (made->parts[i] != NULL) {
            size = made->parts[i]->size > size ? made->parts[i]->size : size;
            unit = made->parts[i]->alignment > unit ? made->parts[i]->alignment : unit;
            trivial = trivial && (made->parts[i]->flags & SABLE_TYPE_TRIVIAL) != 0;
        }
    }

    if (size == 0) {
        unit = 1;
    }

    // The area is aligned to 16 at most, whatever a payload is (a
    // SIMD<F32, 8>'s 32), as the compiler lays it out (TypeLayout.area).
    unit = unit > 16 ? 16 : unit;

    int64_t count = (size + unit - 1) / unit;
    made->payload_offset = round_up(made->tag_bytes, unit);
    int64_t align = unit > made->tag_bytes ? unit : made->tag_bytes;
    int64_t end = count == 0 ? made->tag_bytes : made->payload_offset + count * unit;
    type->size = round_up(end, align);
    type->alignment = align;
    type->flags |= trivial ? SABLE_TYPE_TRIVIAL : 0;
    SABLE_PUT(type->witnesses, trivial ? &sable_bits_witnesses : &aggregate_witnesses);
    if (made->part_count > 0) {
        spare_tag(made, made->part_count);
    }
}

static void lay_out_fields(SableAggregateInstance *made) {
    SableTypeMetadata *type = &made->type;
    int64_t end = 0, align = 1;
    bool trivial = true;
    for (int64_t i = 0; i < made->part_count; i++) {
        const SableTypeMetadata *part = made->parts[i];
        int64_t part_align = part->alignment < 1 ? 1 : part->alignment;
        int64_t at = round_up(end, part_align);
        made->fields[i].offset = at;
        end = at + part->size;
        align = part_align > align ? part_align : align;
        trivial = trivial && (part->flags & SABLE_TYPE_TRIVIAL) != 0;
    }

    made->layout = LAYOUT_FIELDS;
    type->size = round_up(end, align);
    type->alignment = align;
    type->flags |= trivial ? SABLE_TYPE_TRIVIAL : 0;
    SABLE_PUT(type->witnesses, trivial ? &sable_bits_witnesses : &aggregate_witnesses);
}

static bool aggregate_matches(const SableAggregateInstance *at, const SableAggregateShape *shape, int64_t count, const SableTypeMetadata *const *parts) {
    if (at->shape != shape || __atomic_load_n(&at->key_count, __ATOMIC_RELAXED) != count) {
        return false;
    }

    for (int64_t i = 0; i < count; i++) {
        if (at->parts[i] != parts[i]) {
            return false;
        }
    }

    return true;
}

// Whether a value of a type holds, in itself, a union of that name whose case
// is in a box, as the compiler lays one out that leads back to itself through
// its type arguments (TypeMetadata.boxedUnions): among the conformances of a
// type the compiler describes, and in the parts of one made here.
static bool holds_boxed_union(const SableTypeMetadata *type, const char *name) {
    if (type == NULL) {
        return false;
    }

    static const char prefix[] = "$boxed$";
    for (int64_t i = 0; i < type->conformance_count; i++) {
        const char *recorded = protocol_name(conformance_protocol(&type_conformances(type)[i]));
        if (recorded != NULL && strncmp(recorded, prefix, sizeof prefix - 1) == 0 && strcmp(recorded + sizeof prefix - 1, name) == 0) {
            return true;
        }
    }

    if (SABLE_AT(type->witnesses) != &aggregate_witnesses) {
        return false;
    }

    const SableAggregateInstance *instance = aggregate_of(type);
    for (int64_t i = 0; i < instance->part_count; i++) {
        if (holds_boxed_union(instance->parts[i], name)) {
            return true;
        }
    }

    return false;
}

// Code compiled once lays a union out with no case in a box: one the compiler
// put a case of in a box, for the type arguments it has, is not that union.
static void refuse_boxed_union(const SableAggregateInstance *made) {
    const char *name = type_name_of(&made->type);
    for (int64_t i = 0; i < made->part_count; i++) {
        if (holds_boxed_union(made->parts[i], name)) {
            size_t length = strlen(name) + name_length(made->parts[i]) + 160;
            char *message = malloc(length);
            if (message == NULL) {
                sable_trap("out of memory");
            }

            snprintf(message, length, "'%s' has a case in a box, since '%s' holds one, so it cannot be opened: code compiled once for any type has none in a box",
                     name, name_of(made->parts[i]));
            trap_here(message);
        }
    }
}

// SABLE_TYPE_SENDABLE where each of these types (null for none) has it.
static int64_t all_sendable(const SableTypeMetadata *const *types, int64_t count) {
    for (int64_t i = 0; i < count; i++) {
        if (types[i] != NULL && (types[i]->flags & SABLE_TYPE_SENDABLE) == 0) {
            return 0;
        }
    }

    return SABLE_TYPE_SENDABLE;
}

static SableAggregateInstance *aggregate_make(const SableAggregateShape *shape, int64_t count, const SableTypeMetadata *const *parts) {
    SableAggregateInstance *made = calloc(1, sizeof *made);
    const SableTypeMetadata **kept = calloc((size_t)(count > 0 ? count : 1), sizeof *kept);
    int64_t part_count = shape == NULL ? count : shape->part_count;
    SableField *fields = calloc((size_t)(part_count > 0 ? part_count : 1), sizeof *fields);
    if (made == NULL || kept == NULL || fields == NULL) {
        sable_trap("out of memory");
    }

    memcpy(kept, parts, (size_t)count * sizeof *kept);
    bool optional = shape != NULL && shape->kind == SABLE_KIND_OPTIONAL;
    bool enumeration = shape != NULL && shape->kind != SABLE_KIND_STRUCT;
    made->shape = shape;
    made->part_count = part_count;
    made->key_count = count;
    made->parts = kept;
    made->fields = fields;
    made->type.kind = shape == NULL ? SABLE_KIND_TUPLE : shape->kind;
    made->type.field_count = part_count;
    sable_set_ref(&made->type.fields, fields);
    made->type.flags = SABLE_TYPE_MADE | SABLE_TYPE_FIELDS | SABLE_TYPE_FIELD_TYPES;
    made->type.flags |= shape == NULL || optional ? all_sendable(parts, part_count) : shape->flags & all_sendable(parts + part_count, shape->argument_count);
    if (enumeration) {
        lay_out_enum(made);
    } else {
        lay_out_fields(made);
    }

    sable_set_ref(&made->type.name, aggregate_name(made));
    if (enumeration) {
        refuse_boxed_union(made);
    }

    made->type.argument_count = optional ? 1 : shape == NULL ? part_count : shape->argument_count;
    sable_set_ref(&made->type.arguments, sable_ref_array((const void *const *)(optional ? &kept[made->some] : shape == NULL ? kept : kept + part_count), made->type.argument_count));
    made->type.stride = round_up(made->type.size, made->type.alignment);
    instance_conformances(&made->type, optional ? NULL : shape);
    for (int64_t i = 0; i < part_count; i++) {
        sable_set_ref(&fields[i].type, parts[i]);
        sable_set_ref(&fields[i].type_name, name_of(parts[i]));
        fields[i].kind = parts[i] == NULL || (parts[i]->flags & SABLE_TYPE_TRIVIAL) != 0 ? SABLE_FIELD_DATA : SABLE_FIELD_AGGREGATE;
        if (enumeration) {
            fields[i].offset = made->payload_offset;
            const char *labels = shape == NULL ? NULL : shape_part_labels(shape, i);
            if (labels != NULL && parts[i] != NULL) {
                const char *labeled = labeled_name(labels, parts[i]);
                if (labeled != NULL) {
                    sable_set_ref(&fields[i].type_name, labeled);
                }
            }
        }

        if (shape != NULL) {
            sable_set_ref(&fields[i].name, shape_part_name(shape, i));
            continue;
        }

        char *index = malloc(24);
        if (index == NULL) {
            sable_trap("out of memory");
        }

        snprintf(index, 24, "%lld", (long long)i);
        sable_set_ref(&fields[i].name, index);
    }

    return made;
}

static const SableTypeMetadata *aggregate_instance(void **cache, const SableAggregateShape *shape, int64_t count, const SableTypeMetadata *const *parts) {
    SableAggregateInstance *known = __atomic_load_n((SableAggregateInstance **)cache, __ATOMIC_ACQUIRE);
    if (known != NULL && aggregate_matches(known, shape, count, parts)) {
        return &known->type;
    }

    SableAggregateInstance *found = NULL;
    for (SableAggregateInstance *at = __atomic_load_n(&aggregate_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (aggregate_matches(at, shape, count, parts)) {
            found = at;
            break;
        }
    }

    if (found == NULL) {
        found = aggregate_make(shape, count, parts);

        // Another thread may have made one meanwhile: either serves, and both are kept.
        found->next = __atomic_load_n(&aggregate_instances, __ATOMIC_ACQUIRE);
        while (!__atomic_compare_exchange_n(&aggregate_instances, &found->next, found, true, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) {
        }
    }

    // The first found is kept, until it is of an image let go.
    if (known == NULL || __atomic_load_n(&known->key_count, __ATOMIC_RELAXED) < 0) {
        __atomic_store_n((SableAggregateInstance **)cache, found, __ATOMIC_RELEASE);
    }

    return &found->type;
}

// An optional's, an enum's or a struct's metadata: its parts' (null for a
// case without a payload), then its type arguments'.
const SableTypeMetadata *sable_aggregate_type(void **cache, const SableAggregateShape *shape, const SableTypeMetadata *const *parts) {
    return aggregate_instance(cache, shape, shape->part_count + shape->argument_count, parts);
}

// An optional of a type, made here as unspecialized code makes one, so laid
// out as the compiler lays out the same optional; and which case is Some.
static const SableTypeMetadata *optional_made(const SableTypeMetadata *wrapped, int64_t *some) {
    static SableAggregateShape *shape;
    static void *cache;
    SableAggregateShape *known = __atomic_load_n(&shape, __ATOMIC_ACQUIRE);
    if (known == NULL) {
        SableAggregateShape *made = calloc(1, sizeof *made);
        const char **names = calloc(2, sizeof *names);
        if (made == NULL || names == NULL) {
            sable_trap("out of memory");
        }

        names[0] = "Some";
        names[1] = "None";
        made->kind = SABLE_KIND_OPTIONAL;
        made->part_count = 2;
        made->argument_count = 1;
        sable_set_ref(&made->part_names, sable_ref_array((const void *const *)names, 2));
        free(names);
        sable_set_ref(&made->name, "Optional");

        // Another thread may have made one meanwhile: either serves.
        if (!__atomic_compare_exchange_n(&shape, &known, made, false, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) {
            free(made);
        } else {
            known = made;
        }
    }

    const SableTypeMetadata *parts[3] = {wrapped, NULL, wrapped};
    const SableTypeMetadata *optional = aggregate_instance(&cache, known, 3, parts);
    *some = aggregate_of(optional)->some;
    return optional;
}

static const SableTypeMetadata *structural_union_made(const SableTypeMetadata *const *cases, int64_t count) {
    for (SableStructuralUnion *at = __atomic_load_n(&structural_unions, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (__atomic_load_n(&at->count, __ATOMIC_RELAXED) == count && memcmp(at->cases, cases, (size_t)count * sizeof *cases) == 0) {
            return at->type;
        }
    }

    SableStructuralUnion *made = calloc(1, sizeof *made);
    const SableTypeMetadata **kept = calloc((size_t)count, sizeof *kept);
    SableAggregateShape *shape = calloc(1, sizeof *shape);
    const char **names = calloc((size_t)count, sizeof *names);
    if (made == NULL || kept == NULL || shape == NULL || names == NULL) {
        sable_trap("out of memory");
    }

    size_t length = 1;
    for (int64_t i = 0; i < count; i++) {
        kept[i] = cases[i];
        names[i] = name_of(cases[i]);
        length += strlen(names[i]) + 3;
    }

    char *name = calloc(1, length);
    if (name == NULL) {
        sable_trap("out of memory");
    }

    for (int64_t i = 0; i < count; i++) {
        strcat(name, i == 0 ? "" : " | ");
        strcat(name, names[i]);
    }

    shape->kind = SABLE_KIND_UNION;
    shape->part_count = count;
    sable_set_ref(&shape->part_names, sable_ref_array((const void *const *)names, count));
    free(names);
    sable_set_ref(&shape->name, name);
    SableAggregateInstance *instance = aggregate_make(shape, count, kept);
    instance->type.flags |= SABLE_TYPE_STRUCTURAL | all_sendable(kept, count);
    instance->type.argument_count = count;
    sable_set_ref(&instance->type.arguments, sable_ref_array((const void *const *)kept, instance->type.argument_count));
    made->count = count;
    made->cases = kept;
    made->type = &instance->type;

    // Another thread may have made one meanwhile: either serves, and both are kept.
    made->next = __atomic_load_n(&structural_unions, __ATOMIC_ACQUIRE);
    while (!__atomic_compare_exchange_n(&structural_unions, &made->next, made, true, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) {
    }

    return made->type;
}

const SableTypeMetadata *sable_tuple_type(void **cache, int64_t count, const SableTypeMetadata *const *elements) {
    return aggregate_instance(cache, NULL, count, elements);
}

// A closure's type made at run time from its parameters', its result's and
// its error's (#894): a field of a struct laid out at run time, 'run: () ->
// T', named by its real signature as the compiler names one it knows,
// '() -> Int[]', so a struct no image knows is written with it. Held as any
// closure is, as 'like' (the compiler's '() -> ()') is.
typedef struct SableFunctionInstance {
    struct SableFunctionInstance *next;
    SableTypeMetadata type;
    const SableTypeMetadata *like;
    int64_t count;                   // -1: of an image let go, never found again
    const SableTypeMetadata **parts; // the parameters, the result, then the error, if it throws
    int64_t thrown;
    int64_t inouts;   // bit i: parameter i is inout; FUNCTION_ASYNC: it is async
    int64_t consumed; // bit i: parameter i is consuming
} SableFunctionInstance;

#define FUNCTION_ASYNC INT64_MIN // bit 63, which is no parameter's (FunctionEmitter's partMetadata)

static SableFunctionInstance *function_instances;

static bool function_matches(const SableFunctionInstance *at, const SableTypeMetadata *like, int64_t count, const SableTypeMetadata *const *parts, int64_t thrown,
                             int64_t inouts, int64_t consumed) {
    if (at->like != like || __atomic_load_n(&at->count, __ATOMIC_RELAXED) != count || at->thrown != thrown || at->inouts != inouts || at->consumed != consumed) {
        return false;
    }

    for (int64_t i = 0; i < count + 1 + thrown; i++) {
        if (at->parts[i] != parts[i]) {
            return false;
        }
    }

    return true;
}

// 'async (A, inout B) throws(E) -> R', as TypeMetadata.functionName writes one.
static char *function_name(int64_t count, const SableTypeMetadata *const *parts, int64_t thrown, int64_t inouts, int64_t consumed) {
    const char *result = name_of(parts[count]);
    const char *error = thrown != 0 ? name_of(parts[count + 1]) : "";
    size_t length = strlen(result) + strlen(error) + 32;
    for (int64_t i = 0; i < count; i++) {
        length += name_length(parts[i]) + 12;
    }

    char *name = malloc(length);
    if (name == NULL) {
        sable_trap("out of memory");
    }

    strcpy(name, (inouts & FUNCTION_ASYNC) != 0 ? "async (" : "(");
    for (int64_t i = 0; i < count; i++) {
        if (i > 0) {
            strcat(name, ", ");
        }

        if (i < 63 && (inouts & ((int64_t)1 << i)) != 0) {
            strcat(name, "inout ");
        } else if (i < 63 && (consumed & ((int64_t)1 << i)) != 0) {
            strcat(name, "consuming ");
        }

        strcat(name, name_of(parts[i]));
    }

    strcat(name, ")");
    if (thrown != 0) {
        strcat(name, " throws(");
        strcat(name, error);
        strcat(name, ")");
    }

    strcat(name, " -> ");
    strcat(name, result);
    return name;
}

static SableFunctionInstance *function_make(const SableTypeMetadata *like, int64_t count, const SableTypeMetadata *const *parts, int64_t thrown, int64_t inouts,
                                            int64_t consumed) {
    SableFunctionInstance *made = calloc(1, sizeof *made);
    const SableTypeMetadata **kept = calloc((size_t)(count + 1 + thrown), sizeof *kept);
    if (made == NULL || kept == NULL) {
        sable_trap("out of memory");
    }

    memcpy(kept, parts, (size_t)(count + 1 + thrown) * sizeof *kept);
    made->like = like;
    made->count = count;
    made->parts = kept;
    made->thrown = thrown;
    made->inouts = inouts;
    made->consumed = consumed;
    made->type.kind = like->kind;
    sable_set_ref(&made->type.name, function_name(count, parts, thrown, inouts, consumed));
    made->type.size = like->size;
    made->type.alignment = like->alignment;
    made->type.stride = like->stride;
    made->type.flags = like->flags;
    SABLE_PUT(made->type.witnesses, SABLE_AT(like->witnesses));
    made->type.argument_count = count + 1;
    sable_set_ref(&made->type.arguments, sable_ref_array((const void *const *)kept, count + 1));
    return made;
}

const SableTypeMetadata *sable_function_type(void **cache, const SableTypeMetadata *like, int64_t count, const SableTypeMetadata *const *parts, int64_t thrown,
                                             int64_t inouts, int64_t consumed) {
    SableFunctionInstance *known = __atomic_load_n((SableFunctionInstance **)cache, __ATOMIC_ACQUIRE);
    if (known != NULL && function_matches(known, like, count, parts, thrown, inouts, consumed)) {
        return &known->type;
    }

    SableFunctionInstance *found = NULL;
    for (SableFunctionInstance *at = __atomic_load_n(&function_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (function_matches(at, like, count, parts, thrown, inouts, consumed)) {
            found = at;
            break;
        }
    }

    if (found == NULL) {
        found = function_make(like, count, parts, thrown, inouts, consumed);

        // Another thread may have made one meanwhile: either serves, and both are kept.
        found->next = __atomic_load_n(&function_instances, __ATOMIC_ACQUIRE);
        while (!__atomic_compare_exchange_n(&function_instances, &found->next, found, true, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) {
        }
    }

    if (known == NULL || __atomic_load_n(&known->count, __ATOMIC_RELAXED) < 0) {
        __atomic_store_n((SableFunctionInstance **)cache, found, __ATOMIC_RELEASE);
    }

    return &found->type;
}

// ---- Writing out a value of a type made at run time -------------------------

// A type generic code compiled once makes at run time — '[T]' of a T it was
// given, in a function that recurses polymorphically (#650, #719) — has no
// describer: no image knew it. Its value is written as the compiler writes
// one of the same type where it knows it: an array, a slice or a tuple as
// its parts as Debug writes them, in brackets or parentheses; an optional
// as what it holds, or 'none'; a type that is Debug, by its table's
// 'debugDescription' — the first requirement, in a describer's convention —
// where a plain description is not its 'format''s; a struct, an object and a
// union by its name and its fields (#1862). Each part is found by
// its own describer, so the types it is made of are the compiler's to
// register (SilGen.partDescribers). Null for any other.

static bool is_made_aggregate(const SableTypeMetadata *type) {
    return (type->flags & SABLE_TYPE_MADE) != 0;
}

static const SableWitnessTable *table_by_name(const SableTypeMetadata *type, const char *name) {
    SableProtocol protocol;
    sable_set_ref(&protocol.name, name);
    return sable_witness_table(type, &protocol);
}

// The parts, each as Debug writes it, between 'open' and 'close' and
// separated by ', '.
static SableString *parts_described(void *first, const SableTypeMetadata *const *types, const int64_t *offsets, int64_t stride, int64_t count, const char *open, const char *close) {
    int64_t piece_count = count == 0 ? 2 : 2 * count + 1;
    SableString **pieces = calloc((size_t)piece_count, sizeof *pieces);
    if (pieces == NULL) {
        sable_trap("out of memory");
    }

    pieces[0] = make_cstring(open);
    for (int64_t i = 0; i < count; i++) {
        char *at = (char *)first + (offsets == NULL ? i * stride : offsets[i]);
        pieces[2 * i + 1] = sable_opaque_debug_describe(at, types == NULL ? NULL : types[offsets == NULL ? 0 : i]);
        pieces[2 * i + 2] = make_cstring(i == count - 1 ? close : ", ");
    }

    if (count == 0) {
        pieces[1] = make_cstring(close);
    }

    SableString *joined = sable_string_concat_many(piece_count, pieces);
    for (int64_t i = 0; i < piece_count; i++) {
        sable_release(&pieces[i]->header);
    }

    free(pieces);
    return joined;
}

// A type's name as source writes it, without the modules: 'Box<Box<Int>>',
// for the caller to free.
static char *bare_name(const SableTypeMetadata *type) {
    const char *name = name_of(type);
    size_t length = strlen(name);
    char *bare = malloc(length + 1);
    if (bare == NULL) {
        sable_trap("out of memory");
    }

    // A run of a name's characters that a '.' ends is a module's: dropped.
    size_t written = 0, run = 0;
    bool in_run = false;
    for (size_t i = 0; i < length; i++) {
        char c = name[i];
        if (c == '.') {
            written = run;
            in_run = false;
            continue;
        }

        bool part = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || (unsigned char)c >= 0x80;
        if (part && !in_run) {
            run = written;
        }

        in_run = part;
        bare[written++] = c;
    }

    bare[written] = 0;
    return bare;
}

// Texts written one after another; a value's description is one of its own.
static void text_described(Buffer *text, void *value, const SableTypeMetadata *type) {
    SableString *described = sable_opaque_debug_describe(value, type);
    buffer_add(text, described->bytes, (size_t)described->length);
    sable_release(&described->header);
}

static SableString *text_made(Buffer *text) {
    SableString *made = make_string(text->bytes, (int64_t)text->length);
    free(text->bytes);
    return made;
}

static const SableField *class_fields(const SableTypeMetadata *type);
static const SableAggregateShape *class_shape(const SableTypeMetadata *type);
bool sable_task_on_actor(void *actor); // tasks.c

// Whether a description of an object says its field 'index': the shape's
// labels name those that an actor alone may read, "actor" or "main", which
// are said only where the running code is on it (#2190), and the actor's own
// executor, "hidden".
static bool field_shown(void *object, const SableAggregateShape *shape, const SableField *fields, int64_t index) {
    const char *label = shape == NULL ? NULL : shape_part_labels(shape, index);
    if (label == NULL) {
        return true;
    }

    if (strcmp(label, "main") == 0) {
        return sable_task_on_actor((void *)1);
    }

    if (strcmp(label, "actor") != 0) {
        return false;
    }

    for (int64_t i = 0; i < shape->part_count; i++) {
        if (strcmp(shape_part_name(shape, i), "$executor") == 0) {
            return sable_task_on_actor((char *)object + fields[i].offset);
        }
    }

    return false;
}

// A struct or an object as Reflect.describe writes one: its name, and each
// field named and as Debug writes it: 'Box<Int>(item: 1)'. 'first' is where
// the fields' offsets are from.
static SableString *fields_described(void *first, const SableTypeMetadata *type, const SableField *fields) {
    const SableAggregateShape *shape = type->kind == SABLE_KIND_CLASS ? class_shape(type) : NULL;
    bool any = false;
    Buffer text = { 0 };
    char *bare = bare_name(type);
    buffer_text(&text, bare);
    buffer_text(&text, "(");
    free(bare);
    for (int64_t i = 0; i < type->field_count; i++) {
        const SableField *field = &fields[i];
        if (!field_shown(first, shape, fields, i)) {
            continue;
        }

        buffer_text(&text, any ? ", " : "");
        any = true;
        buffer_text(&text, field_name(field) == NULL ? "" : field_name(field));
        buffer_text(&text, ": ");
        text_described(&text, (char *)first + field->offset, field_type(field));
    }

    buffer_text(&text, ")");
    return text_made(&text);
}

// An object of a class made at run time, which was written out already
// where a description writes each once ('sable_describe_again').
static SableString *object_described(void *object, const SableTypeMetadata *type, const SableField *fields) {
    if (!sable_describe_again(object)) {
        return fields_described(object, type, fields);
    }

    Buffer text = { 0 };
    char *bare = bare_name(type);
    buffer_text(&text, bare);
    buffer_text(&text, "(...)");
    free(bare);
    return text_made(&text);
}

// A union's or an enum's value: 'Tree<Int>.Leaf', 'Tree<Int>.Node(1)',
// 'Shape<Int>.Rect(width: 2, height: 3)'. A case's fields are its payload,
// or, of several, the elements of the tuple that is; its labels say which,
// where any has one or the one field is a tuple itself, a field with none
// by its position. A payload that would hold the union itself is in a box.
static SableString *case_described(void *value, const SableTypeMetadata *type) {
    int64_t tag = sable_enum_tag(value, type);
    const SableAggregateInstance *instance = aggregate_of(type);
    const SableTypeMetadata *payload = instance->parts[tag];
    Buffer text = { 0 };
    char *bare = bare_name(type);
    buffer_text(&text, bare);
    buffer_text(&text, ".");
    buffer_text(&text, shape_part_name(instance->shape, tag));
    free(bare);
    if (payload == NULL) {
        return text_made(&text);
    }

    char *held = sable_enum_payload(value, type);
    if (payload->kind == SABLE_KIND_CLASS && strncmp(name_of(payload), "$box<", 5) == 0) {
        const SableField *boxed = class_fields(payload);
        if (boxed == NULL) {
            free(text.bytes);
            return NULL;
        }

        held = *(char **)held + boxed->offset;
        payload = field_type(boxed);
    }

    const char *label = shape_part_labels(instance->shape, tag);
    bool several = label != NULL ? strchr(label, ',') != NULL : payload->kind == SABLE_KIND_TUPLE && payload->field_count > 1;
    int64_t count = several ? payload->field_count : 1;
    buffer_text(&text, "(");
    for (int64_t i = 0; i < count; i++) {
        buffer_text(&text, i == 0 ? "" : ", ");
        if (label != NULL) {
            size_t length = strcspn(label, ",");
            if (!is_position(label)) {
                buffer_add(&text, label, length);
                buffer_text(&text, ": ");
            }

            label += length + (label[length] == ',' ? 2 : 0);
        }

        const SableField *field = several ? &type_fields(payload)[i] : NULL;
        text_described(&text, held + (several ? field->offset : 0), several ? field_type(field) : payload);
    }

    buffer_text(&text, ")");
    return text_made(&text);
}

static SableString *described_as_made(void *value, const SableTypeMetadata *type, bool debug) {
    // A closure, a field of a struct made here (#883): its type, as
    // Reflect.describe writes one, '<() -> Int[]>', named by its real
    // signature (sable_function_type, #894).
    if (type->kind == SABLE_KIND_FUNCTION) {
        const char *name = name_of(type);
        size_t length = strlen(name);
        char *written = malloc(length + 3);
        if (written == NULL) {
            sable_trap("out of memory");
        }

        written[0] = '<';
        memcpy(written + 1, name, length);
        written[length + 1] = '>';
        written[length + 2] = 0;
        SableString *described = make_cstring(written);
        free(written);
        return described;
    }

    if (type->kind == SABLE_KIND_ARRAY || type->kind == SABLE_KIND_SLICE) {
        const SableTypeMetadata *element = type_argument(type, 0);
        char *first = NULL;
        int64_t count = 0;
        if (type->kind == SABLE_KIND_ARRAY) {
            const SableArray *array = *(const SableArray *const *)value;
            first = array == NULL ? NULL : array->elements;
            count = array == NULL ? 0 : array->count;
        } else {
            const SableSlice *slice = value;
            first = slice->buffer == NULL ? NULL : slice->buffer->elements + slice->start * element->stride;
            count = slice->count;
        }

        return parts_described(first, &element, NULL, element->stride, count, "[", "]");
    }

    if (is_made_aggregate(type) && type->kind == SABLE_KIND_TUPLE) {
        int64_t count = type->field_count;
        const SableTypeMetadata **types = calloc((size_t)(count > 0 ? count : 1), sizeof *types);
        int64_t *offsets = calloc((size_t)(count > 0 ? count : 1), sizeof *offsets);
        if (types == NULL || offsets == NULL) {
            sable_trap("out of memory");
        }

        for (int64_t i = 0; i < count; i++) {
            types[i] = field_type(&type_fields(type)[i]);
            offsets[i] = type_fields(type)[i].offset;
        }

        SableString *described = parts_described(value, types, offsets, 0, count, "(", ")");
        free(types);
        free(offsets);
        return described;
    }

    if (is_made_aggregate(type) && type->kind == SABLE_KIND_OPTIONAL) {
        const SableAggregateInstance *instance = aggregate_of(type);
        if (sable_enum_tag(value, type) != instance->some) {
            return make_cstring("none");
        }

        void *payload = sable_enum_payload(value, type);
        const SableTypeMetadata *wrapped = instance->parts[instance->some];
        return debug ? sable_opaque_debug_describe(payload, wrapped) : sable_opaque_describe(payload, wrapped);
    }

    // One that is Formattable, by what calls its table's 'format', which is
    // registered of a null type (SilGen.madeFormatter, #6687).
    if (!debug && table_by_name(type, "Sable.Core.Formattable") != NULL) {
        bool entered;
        SableDescriber format = (SableDescriber)function_for(SABLE_REGISTERS_DESCRIBER, NULL, &entered);
        SableString *text = format == NULL ? NULL : format(value, type);
        function_done(entered);
        return text;
    }

    const SableWitnessTable *table = table_by_name(type, "Sable.Core.Debug");
    if (table != NULL && table->requirement_count >= 1 && SABLE_AT(table->requirements[0]) != NULL) {
        return ((SableDescriber)SABLE_AT(table->requirements[0]))(value, type);
    }

    const SableField *fields = class_fields(type);
    if (fields != NULL) {
        return object_described(*(void **)value, type, fields);
    }

    // 'A | B': the value it holds, as its description is.
    if ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
        void *held = sable_union_case_payload(value, type);
        const SableTypeMetadata *of = sable_union_case_metadata(value, type);
        return debug ? sable_opaque_debug_describe(held, of) : sable_opaque_describe(held, of);
    }

    if (is_made_aggregate(type) && type->kind == SABLE_KIND_STRUCT) {
        return fields_described(value, type, type_fields(type));
    }

    if (is_made_aggregate(type) && (type->kind == SABLE_KIND_UNION || type->kind == SABLE_KIND_ENUM)) {
        return case_described(value, type);
    }

    return NULL;
}

// ---- Generic classes of a type known only at run time ---------------------

// A generic class whose code is compiled once (#297): its metadata — the
// class's type metadata and its object metadata — made at run time from its
// fields' and its type arguments' metadata, laid out as the compiler lays out
// an object where it knows the types (TypeLayout.Object): the header, then
// each field at the next offset its alignment allows. Such a class is never
// inherited from, so its object metadata has no vtable, and its destroy runs
// its deinit, when it has one — compiled once for every instance, and
// registered by its generic class's name as an image starts — and then
// destroys its fields, through their value witnesses.
//
// An instance the program's own code made where it knew the types — a static
// 'Sable.Collections.Deque<Int>' — is registered as the image starts, and is
// what the runtime gives for those arguments: a class's metadata is its
// identity to 'is' and 'as?', so there is one per set of arguments.
typedef struct SableClassInstance {
    SableTypeMetadata type; // first: what the object metadata's 'type' points to
    const SableAggregateShape *shape;
    const SableTypeMetadata **parts; // each field's, then each type argument's
    SableField *fields;
    void (*deinit)(void *object); // null: it has none
    struct SableClassInstance *next;
    SableMetadata object; // and, after it, its vtable
} SableClassInstance;

static SableClassInstance *class_instances;
static SpinLock class_lock;

typedef struct SableDeinitRecord {
    int64_t image;
    const char *name; // 'M.Cell'
    void (*deinit)(void *object);
} SableDeinitRecord;

static SableRegistry generic_deinits = { NULL, sizeof(SableDeinitRecord) };

void sable_register_generic_deinit(const char *name, void (*deinit)(void *object)) {
    registry_add(&generic_deinits, &(SableDeinitRecord){ .name = name, .deinit = deinit });
}

// Its fields with their types, which an image's own record does not say
// (SABLE_TYPE_FIELD_TYPES): of the parts it was first asked for with, for a
// description of an object of it (#1862).
typedef struct SableClassFields {
    const SableField *fields; // null: not asked for yet
} SableClassFields;

typedef struct SableClassRecord {
    int64_t image;
    const SableAggregateShape *shape;
    const SableTypeMetadata *type;
    SableClassFields *described; // of its own: a record is copied as the registry grows
} SableClassRecord;

static SableRegistry registered_classes = { NULL, sizeof(SableClassRecord) };

void sable_register_generic_class(const SableAggregateShape *shape, const SableTypeMetadata *type) {
    SableClassFields *described = calloc(1, sizeof *described);
    if (described == NULL) {
        sable_trap("out of memory");
    }

    registry_add(&registered_classes, &(SableClassRecord){ .shape = shape, .type = type, .described = described });
}

static bool same_shape(const SableAggregateShape *a, const SableAggregateShape *b) {
    return a == b || (shape_name(a) != NULL && shape_name(b) != NULL && strcmp(shape_name(a), shape_name(b)) == 0 && a->argument_count == b->argument_count);
}

// Whether the class's metadata has these type arguments: the same records,
// or, for one made elsewhere, records of the same types.
static bool class_arguments_are(const SableTypeMetadata *type, int64_t count, const SableTypeMetadata *const *arguments, bool exactly) {
    if (__atomic_load_n(&type->argument_count, __ATOMIC_RELAXED) != count) {
        return false;
    }

    for (int64_t i = 0; i < count; i++) {
        if (type_argument(type, i) != arguments[i] && (exactly || !sable_metadata_equal(type_argument(type, i), arguments[i]))) {
            return false;
        }
    }

    return true;
}

static const SableClassInstance *class_instance_of(const void *object) {
    return (const SableClassInstance *)(const void *)object_type(object);
}

// Runs an object's deinit, unless its initializer threw, and destroys its
// fields, last first, as a class's compiled destroy does.
static void class_destroy(void *object) {
    const SableClassInstance *instance = class_instance_of(object);
    if (instance->deinit != NULL && (__atomic_load_n(&((SableObject *)object)->flags, __ATOMIC_RELAXED) & SABLE_UNMADE) == 0) {
        int64_t scope = sable_deinit_begin();
        instance->deinit(object);
        sable_deinit_end(scope);
    }

    for (int64_t i = instance->shape->part_count - 1; i >= 0; i--) {
        const SableTypeMetadata *part = instance->parts[i];
        SABLE_WITNESS(part, destroy)((char *)object + instance->fields[i].offset, part);
    }
}

static void class_visit(void *object) {
    const SableClassInstance *instance = class_instance_of(object);
    for (int64_t i = 0; i < instance->shape->part_count; i++) {
        const SableTypeMetadata *part = instance->parts[i];
        SABLE_WITNESS(part, visit)((char *)object + instance->fields[i].offset, part);
    }
}

// An object's fields laid out one after another, after its header: its type,
// its strong count, its weak count and flags. What it ends at is 'end'.
static SableField *class_layout(const SableAggregateShape *shape, const SableTypeMetadata *const *parts, int64_t *end, int64_t *align) {
    SableField *fields = calloc((size_t)(shape->part_count > 0 ? shape->part_count : 1), sizeof *fields);
    if (fields == NULL) {
        sable_trap("out of memory");
    }

    *end = (int64_t)(sizeof(void *) + 2 * sizeof(uint32_t));
    *align = (int64_t)sizeof(void *);
    for (int64_t i = 0; i < shape->part_count; i++) {
        const SableTypeMetadata *part = parts[i];
        int64_t part_align = part->alignment < 1 ? 1 : part->alignment;
        int64_t at = round_up(*end, part_align);
        sable_set_ref(&fields[i].name, shape_part_name(shape, i));
        sable_set_ref(&fields[i].type_name, name_of(part));
        fields[i].offset = at;
        fields[i].kind = (part->flags & SABLE_TYPE_TRIVIAL) != 0 ? SABLE_FIELD_DATA
                         : part->kind == SABLE_KIND_CLASS ? SABLE_FIELD_STRONG
                         : SABLE_FIELD_AGGREGATE;
        sable_set_ref(&fields[i].type, part);
        *end = at + part->size;
        *align = part_align > *align ? part_align : *align;
    }

    return fields;
}

// The fields of an object of a generic class with their types: of one made
// here, or of an image's asked for here; null where they are not known. On a
// thread that is in the registries (registry_enter).
static const SableField *class_fields(const SableTypeMetadata *type) {
    if (type->kind != SABLE_KIND_CLASS || type->argument_count <= 0) {
        return NULL;
    }

    if (type_object(type) != NULL && SABLE_AT(type_object(type)->destroy) == class_destroy) {
        return type_fields(type);
    }

    int64_t count;
    const SableClassRecord *registered = registry_read(&registered_classes, &count);
    for (int64_t i = 0; i < count; i++) {
        if (registered[i].type == type) {
            return __atomic_load_n(&registered[i].described->fields, __ATOMIC_ACQUIRE);
        }
    }

    return NULL;
}

// The shape of a class whose fields 'class_fields' has.
static const SableAggregateShape *class_shape(const SableTypeMetadata *type) {
    if (type_object(type) != NULL && SABLE_AT(type_object(type)->destroy) == class_destroy) {
        return ((const SableClassInstance *)(const void *)type)->shape;
    }

    int64_t count;
    const SableClassRecord *registered = registry_read(&registered_classes, &count);
    for (int64_t i = 0; i < count; i++) {
        if (registered[i].type == type) {
            return registered[i].shape;
        }
    }

    return NULL;
}

static SableClassInstance *class_make(const SableAggregateShape *shape, const SableTypeMetadata *const *parts, const SableTypeMetadata *superclass) {
    int64_t field_count = shape->part_count, count = field_count + shape->argument_count;
    SableClassInstance *made = calloc(1, sizeof *made + (size_t)shape->vtable_count * sizeof(void *));
    const SableTypeMetadata **kept = calloc((size_t)(count > 0 ? count : 1), sizeof *kept);
    if (made == NULL || kept == NULL) {
        sable_trap("out of memory");
    }

    memcpy(kept, parts, (size_t)count * sizeof *kept);
    int64_t end, align;
    SableField *fields = class_layout(shape, kept, &end, &align);
    made->shape = shape;
    made->parts = kept;
    made->fields = fields;
    if (shape->vtable_count > 0) {
        void **slots = (void **)(void *)(&made->object + 1);
        void *const *methods = SABLE_REF(shape->vtable);
        for (int64_t i = 0; i < shape->vtable_count; i++) {
            SABLE_PUT(slots[i], SABLE_AT(methods[i]));
        }
    }

    int64_t deinit_count;
    const SableDeinitRecord *deinits = registry_read(&generic_deinits, &deinit_count);
    for (int64_t i = 0; i < deinit_count && made->deinit == NULL; i++) {
        if (strcmp(deinits[i].name, shape_name(shape)) == 0) {
            made->deinit = deinits[i].deinit;
        }
    }

    SableTypeMetadata *type = &made->type;
    type->kind = SABLE_KIND_CLASS;
    type->field_count = field_count;
    sable_set_ref(&type->fields, fields);
    type->size = type->alignment = type->stride = (int64_t)sizeof(void *);
    type->flags = SABLE_TYPE_NULLABLE | SABLE_TYPE_FIELDS | SABLE_TYPE_FIELD_TYPES | (shape->flags & all_sendable(kept + field_count, shape->argument_count));
    SABLE_PUT(type->witnesses, &sable_reference_witnesses);
    type->argument_count = shape->argument_count;
    sable_set_ref(&type->arguments, sable_ref_array((const void *const *)(kept + field_count), type->argument_count));
    sable_set_ref(&type->object, &made->object);
    instance_conformances(type, shape);

    size_t base = strlen(shape_name(shape));
    char *before = malloc(base + 2);
    if (before == NULL) {
        sable_trap("out of memory");
    }

    memcpy(before, shape_name(shape), base);
    before[base] = '<';
    before[base + 1] = 0;
    sable_set_ref(&type->name, shape->argument_count == 0 ? shape_name(shape) : joined_name(before, shape->argument_count, kept + field_count, ">"));
    free(before);

    SableMetadata *object = &made->object;
    SABLE_PUT(object->destroy, class_destroy);
    SABLE_PUT(object->copy_element, superclass == NULL ? NULL : type_object(superclass));
    SABLE_PUT(object->name, type_name_of(type));
    object->size = round_up(end, align);
    object->alignment = align;
    SABLE_PUT(object->visit, class_visit);
    SABLE_PUT(object->type, type);
    return made;
}

// A generic class's metadata for these fields' and type arguments' metadata
// (the fields' first): the program's own, registered as it started, or one
// made the first time it is asked for and kept for the program's life — and
// at the call that asked, for the next time, unless it is in a plugin's image
// (cache_may_keep). One made of a plugin's types has -1 arguments once the
// plugin is let go, so that no call that keeps it takes it for another's.
const SableTypeMetadata *sable_class_type(void **cache, const SableAggregateShape *shape, const SableTypeMetadata *const *parts) {
    const SableTypeMetadata *const *arguments = parts + shape->part_count;
    const SableTypeMetadata *known = __atomic_load_n((const SableTypeMetadata **)cache, __ATOMIC_ACQUIRE);
    if (known != NULL && class_arguments_are(known, shape->argument_count, arguments, true)) {
        return known;
    }

    // Its superclass's, read from its own arguments, as they will be in its record.
    const SableTypeMetadata *superclass = NULL;
    if (SABLE_AT(shape->superclass) != NULL) {
        SableTypeMetadata own = {0};
        own.kind = SABLE_KIND_CLASS;
        own.argument_count = shape->argument_count;
        SableRef *refs = sable_ref_array((const void *const *)arguments, shape->argument_count);
        sable_set_ref(&own.arguments, refs);
        superclass = SABLE_AT(shape->superclass)(&own);
        free(refs);
    }

    // Found or made under a lock: two threads asking at once for the same
    // arguments must get the one record, the class's identity.
    const SableTypeMetadata *found = NULL;
    int64_t count;
    registry_enter();
    spin_lock(&class_lock);
    const SableClassRecord *registered = registry_read(&registered_classes, &count);
    int64_t passed = 0;
    for (int64_t i = 0; i < count && found == NULL; i++, passed++) {
        if (same_shape(registered[i].shape, shape) && class_arguments_are(registered[i].type, shape->argument_count, arguments, false)
            && (registered[i].shape == shape || !image_leaves(registered[i].image))) {
            found = registered[i].type;
            if (registered[i].described->fields == NULL) {
                int64_t end, align;
                __atomic_store_n(&registered[i].described->fields, class_layout(shape, parts, &end, &align), __ATOMIC_RELEASE);
            }
        }
    }

    for (SableClassInstance *at = class_instances; at != NULL && found == NULL; at = at->next, passed++) {
        if (same_shape(at->shape, shape) && class_arguments_are(&at->type, shape->argument_count, arguments, false)) {
            found = &at->type;
        }
    }

    records_pass(passed);
    if (found == NULL) {
        SableClassInstance *made = class_make(shape, parts, superclass);
        made->next = class_instances;
        class_instances = made;
        found = &made->type;
    }

    spin_unlock(&class_lock);
    registry_leave();

    if ((known == NULL || __atomic_load_n(&known->argument_count, __ATOMIC_RELAXED) < 0) && cache_may_keep(cache, found)) {
        __atomic_store_n((const SableTypeMetadata **)cache, found, __ATOMIC_RELEASE);
    }

    return found;
}

// The class of an object, or the one it inherits from, that is an instance
// of the generic class of this name: what a method in another's slot reads
// its type arguments from.
const SableTypeMetadata *sable_object_ancestor(const void *object, const char *name) {
    size_t length = strlen(name);
    for (const SableTypeMetadata *type = object_type(object); type != NULL; type = superclass_of(type)) {
        if (type_name_of(type) != NULL && strncmp(type_name_of(type), name, length) == 0 && type_name_of(type)[length] == '<') {
            return type;
        }
    }

    sable_trap("an object that is not of the class its method is of");
}

// A box for a value of a type no image boxes, an instance of a generic type
// made at run time (#297): an object of a class made here for the type, laid
// out as a compiled box is, its one field the value and its one type argument
// the type, so that what it holds is found as any box's is. The class is found
// by the type's address the next time: sable_class_type looks through all.
typedef struct SableBoxClass {
    const SableTypeMetadata *type; // null once it is let go
    const SableTypeMetadata *made;
    struct SableBoxClass *next;
} SableBoxClass;

enum { BOX_CLASS_LISTS = 256 };
static SableBoxClass *box_classes[BOX_CLASS_LISTS];

static const SableTypeMetadata *box_class_make(const SableTypeMetadata *type) {
    // Its shape's pointers are SableRefs, which C cannot write as constants: made once, here.
    static SableAggregateShape shape;
    static SableRef names[1];
    static SpinLock shape_lock;
    static bool shape_made;
    if (!__atomic_load_n(&shape_made, __ATOMIC_ACQUIRE)) {
        spin_lock(&shape_lock);
        if (!shape_made) {
            sable_set_ref(&names[0], "value");
            shape.kind = SABLE_KIND_CLASS;
            shape.part_count = 1;
            sable_set_ref(&shape.part_names, names);
            sable_set_ref(&shape.name, "any$box$of");
            shape.argument_count = 1;
            __atomic_store_n(&shape_made, true, __ATOMIC_RELEASE);
        }

        spin_unlock(&shape_lock);
    }

    void *cache = NULL;
    const SableTypeMetadata *parts[] = {type, type};
    return sable_class_type(&cache, &shape, parts);
}

static const SableTypeMetadata *box_class(const SableTypeMetadata *type) {
    SableBoxClass **list = &box_classes[((uint64_t)(uintptr_t)type * 0x9E3779B97F4A7C15ULL) >> 56];
    for (SableBoxClass *at = __atomic_load_n(list, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (__atomic_load_n(&at->type, __ATOMIC_ACQUIRE) == type) {
            return at->made;
        }
    }

    SableBoxClass *kept = malloc(sizeof *kept);
    if (kept == NULL) {
        sable_trap("out of memory");
    }

    // Another thread may keep one too: of a type there is one class.
    kept->type = type;
    kept->made = box_class_make(type);
    kept->next = __atomic_load_n(list, __ATOMIC_ACQUIRE);
    while (!__atomic_compare_exchange_n(list, &kept->next, kept, true, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) {
    }

    return kept->made;
}

static void *box_made(void *value, const SableTypeMetadata *type) {
    const SableTypeMetadata *made = box_class(type);
    void *box = sable_alloc(type_object(made), type_object(made)->size);
    SABLE_WITNESS(type, initialize_with_copy)((char *)box + type_fields(made)[0].offset, value, type);
    return box;
}

// ---- Images forgotten -----------------------------------------------------------

// What was made for every instance of a generic type, by the type's name.
typedef struct SableGenericRecord {
    const char *name;
    const void *what;
    const SableAssociatedAccessor *associated; // a template's, or null
    const char *asks;                          // an asking template's; no other record has it
} SableGenericRecord;

void sable_register_generic(int64_t kind, const SableGenericRecord *made) {
    if (kind == SABLE_REGISTERS_TEMPLATE) {
        sable_register_template(SABLE_AT(made->name), SABLE_AT(made->what), SABLE_AT(made->associated));
    } else if (kind == SABLE_REGISTERS_ASKING_TEMPLATE) {
        sable_register_asking_template(SABLE_AT(made->name), SABLE_AT(made->what), SABLE_AT(made->associated), SABLE_AT(made->asks));
    } else {
        sable_register_generic_deinit(SABLE_AT(made->name), (void (*)(void *))(uintptr_t)SABLE_AT(made->what));
    }
}

static void register_made(const SableTypeMetadata *type, int64_t kind, const void *what) {
    switch (kind) {
    case SABLE_REGISTERS_TABLE:
        sable_register_witness_table(type, what);
        break;
    case SABLE_REGISTERS_KEPT:
        break;
    case SABLE_REGISTERS_TEMPLATE:
    case SABLE_REGISTERS_ASKING_TEMPLATE:
    case SABLE_REGISTERS_DEINIT:
        sable_register_generic(kind, what);
        break;
    default:
        register_function(kind, type, (SableTypeFunction)(uintptr_t)what);
        break;
    }
}

void sable_register_types(const SableTypeEntry *at, const SableTypeEntry *end) {
    if (linked_images) {
        entries_come(at, end);
    }

    for (; at < end; at++) {
        if (SABLE_REF(at->shape) != NULL) {
            sable_register_generic_class(SABLE_REF(at->shape), SABLE_REF(at->type));
        }

        // Read where it is, by the type's record, where that is the image's.
        const SableTypeMetadata *type = SABLE_REF(at->type);
        if (linked_images && type != NULL && SABLE_REF(type->entry) == at) {
            continue;
        }

        const SableRegistered *made = SABLE_REF(at->registered);
        for (int64_t i = 0; made != NULL && i < made->count; i++) {
            register_made(type, made->each[i].kind, SABLE_AT(made->each[i].what));
        }
    }
}

// What a plugin's image registered here is forgotten as it is unloaded (#243),
// and what was made of its types never found again: code elsewhere may still
// point at a record made of them, so none is freed, but a type of another
// image loaded at the same address must not find it.
static const SableAggregateShape dead_shape;
static const SableTypeMetadata dead_element = { .kind = SABLE_KIND_OPAQUE, .flags = SABLE_TYPE_TRIVIAL, .witnesses = &sable_bits_witnesses };

static bool parts_owned(int64_t image, const SableTypeMetadata *const *parts, int64_t count) {
    for (int64_t i = 0; i < count; i++) {
        // Of the image, or made of what is: 'T[]' of its type.
        if (parts[i] != NULL && (image_owns(image, parts[i]) || parts[i]->argument_count < 0)) {
            return true;
        }
    }

    return false;
}

// A record made as the program ran, of a type let go: known by its -1
// arguments to what is made of it, and to a call that keeps it.
static bool forget_type(SableTypeMetadata *type) {
    __atomic_store_n(&type->argument_count, -1, __ATOMIC_RELAXED);
    return true;
}

// What was made of the image's types forgotten, or of what is forgotten
// already: whether there was any.
static bool forget_made_types(int64_t image) {
    bool any = false;
    spin_lock(&class_lock);
    for (SableClassInstance *at = class_instances; at != NULL; at = at->next) {
        if (at->shape != &dead_shape
            && (image_owns(image, at->shape) || image_owns(image, (const void *)at->deinit)
                || parts_owned(image, at->parts, at->shape->part_count + at->shape->argument_count))) {
            at->shape = &dead_shape;
            at->deinit = NULL;
            any = forget_type(&at->type);
        }
    }

    spin_unlock(&class_lock);

    for (SableAggregateInstance *at = __atomic_load_n(&aggregate_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (at->key_count >= 0 && (image_owns(image, at->shape) || parts_owned(image, at->parts, at->key_count))) {
            __atomic_store_n(&at->key_count, -1, __ATOMIC_RELAXED);
            any = forget_type(&at->type);
        }
    }

    for (SableFunctionInstance *at = __atomic_load_n(&function_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (at->count >= 0 && (image_owns(image, at->like) || parts_owned(image, at->parts, at->count + 1 + at->thrown))) {
            __atomic_store_n(&at->count, -1, __ATOMIC_RELAXED);
            any = forget_type(&at->type);
        }
    }

    // An array's, a slice's (arrays.c): its element's stride and name are in it.
    for (SableArrayInstance *at = __atomic_load_n(&array_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        const SableTypeMetadata *element = at->element;
        if (element != &dead_element && parts_owned(image, &element, 1)) {
            __atomic_store_n(&at->element, &dead_element, __ATOMIC_RELAXED);
            any = forget_type(&at->type) && forget_type(&at->slice);
        }
    }

    for (SableStructuralUnion *at = __atomic_load_n(&structural_unions, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (at->count >= 0 && parts_owned(image, at->cases, at->count)) {
            __atomic_store_n(&at->count, -1, __ATOMIC_RELAXED);
            any = forget_type(at->type);
        }
    }

    return any;
}

static bool parts_leave(int64_t image, const ObjectSet *leaving, const SableTypeMetadata *const *parts, int64_t count) {
    for (int64_t i = 0; i < count; i++) {
        if (parts[i] != NULL && (image_owns(image, parts[i]) || set_contains(leaving, (const SableObject *)(const void *)parts[i]))) {
            return true;
        }
    }

    return false;
}

static void type_leaves(ObjectSet *leaving, const SableTypeMetadata *type) {
    if (!set_contains(leaving, (const SableObject *)(const void *)type)) {
        set_insert(leaving, (SableObject *)(uintptr_t)type, 1);
    }
}

// The types made as the program ran that go with the image: those
// forget_made_types forgets, of which an object may be alive.
static ObjectSet types_leaving(int64_t image) {
    ObjectSet leaving = { 0 };
    for (size_t before = SIZE_MAX; before != leaving.count;) {
        before = leaving.count;
        spin_lock(&class_lock);
        for (SableClassInstance *at = class_instances; at != NULL; at = at->next) {
            if (at->shape != &dead_shape
                && (image_owns(image, at->shape) || image_owns(image, (const void *)at->deinit)
                    || parts_leave(image, &leaving, at->parts, at->shape->part_count + at->shape->argument_count))) {
                type_leaves(&leaving, &at->type);
            }
        }

        spin_unlock(&class_lock);
        for (SableAggregateInstance *at = __atomic_load_n(&aggregate_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
            if (at->key_count >= 0 && (image_owns(image, at->shape) || parts_leave(image, &leaving, at->parts, at->key_count))) {
                type_leaves(&leaving, &at->type);
            }
        }

        for (SableFunctionInstance *at = __atomic_load_n(&function_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
            if (at->count >= 0 && (image_owns(image, at->like) || parts_leave(image, &leaving, at->parts, at->count + 1 + at->thrown))) {
                type_leaves(&leaving, &at->type);
            }
        }

        for (SableArrayInstance *at = __atomic_load_n(&array_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
            if (parts_leave(image, &leaving, &at->argument, 1) && at->element != &dead_element) {
                type_leaves(&leaving, &at->type);
                type_leaves(&leaving, &at->slice);
            }
        }

        for (SableStructuralUnion *at = __atomic_load_n(&structural_unions, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
            if (at->count >= 0 && parts_leave(image, &leaving, at->cases, at->count)) {
                type_leaves(&leaving, at->type);
            }
        }
    }

    return leaving;
}

// Whether an object of this metadata needs the image to be destroyed.
static bool object_needs_image(int64_t image, const ObjectSet *leaving, const SableMetadata *type) {
    if (image_owns(image, type)) {
        return true;
    }

    if (SABLE_AT(type->destroy_element) == witnessed_element_destroy) {
        const SableTypeMetadata *element = witnessed_element(type);
        return parts_leave(image, leaving, &element, 1);
    }

    return SABLE_AT(type->destroy) == class_destroy && set_contains(leaving, (const SableObject *)(const void *)SABLE_AT(type->type));
}

// The fields kept of other images' classes whose types are the image's own
// copies, or made of them: asked for again, they are kept anew.
static void forget_class_fields(int64_t image) {
    int64_t count;
    const SableClassRecord *registered = registry_read(&registered_classes, &count);
    spin_lock(&class_lock);
    for (int64_t i = 0; i < count; i++) {
        const SableField *fields = registered[i].described->fields;
        bool gone = false;
        for (int64_t j = 0; fields != NULL && j < registered[i].shape->part_count && !gone; j++) {
            const SableTypeMetadata *part = field_type(&fields[j]);
            gone = image_owns(image, field_name(&fields[j])) || parts_owned(image, &part, 1);
        }

        if (gone) {
            __atomic_store_n(&registered[i].described->fields, NULL, __ATOMIC_RELEASE);
        }
    }

    spin_unlock(&class_lock);
}

static void forget_image_metadata(int64_t image) {
    for (int64_t kind = 0; kind < FUNCTION_KINDS; kind++) {
        registry_forget(&type_functions[kind], image);
    }

    registry_forget(&generic_deinits, image);
    registry_forget(&registered_classes, image);
    forget_class_fields(image);
}

static void forget_image_types(int64_t image) {
    // Until what is made of the last forgotten is: a list is its latest first.
    while (forget_made_types(image)) {
    }

    forget_class_fields(image);

    // A class kept for a type of the image, or for one made of it.
    for (int64_t i = 0; i < BOX_CLASS_LISTS; i++) {
        for (SableBoxClass *at = __atomic_load_n(&box_classes[i], __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
            if (at->type != NULL && (image_owns(image, at->type) || at->type->argument_count < 0 || at->made->argument_count < 0)) {
                __atomic_store_n(&at->type, NULL, __ATOMIC_RELEASE);
            }
        }
    }

    for (SableWitnessCacheEntry *at = __atomic_load_n(&witness_cache_entries, __ATOMIC_ACQUIRE); at != NULL; at = at->made_before) {
        if (image_owns(image, at->type) || image_owns(image, at->table)) {
            at->type = NULL;
        }
    }

    // Its types' hashes: another image's type may be loaded where one was.
    for (int i = 0; i < METADATA_HASH_SLOTS; i++) {
        const SableTypeMetadata *held = __atomic_load_n(&metadata_hashes[i].type, __ATOMIC_ACQUIRE);
        if (held != NULL && held != metadata_hash_claimed && image_owns(image, held)) {
            __atomic_store_n(&metadata_hashes[i].type, metadata_hash_claimed, __ATOMIC_RELEASE);
        }
    }
}
