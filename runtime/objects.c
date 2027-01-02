// The Sable runtime: objects — the header every counted object starts with, and what is counted.
// Part of sable_runtime.c, which includes every part in order (see there).

// ---- Images ------------------------------------------------------------------

// The images a program is made of: the program, 0, and each plugin loaded as
// it runs (plugins.c, #243), numbered from 1. What an image registers as it
// starts — describers, boxers, callables, witness tables, … — is tagged with
// the image starting, so that a plugin's are forgotten as it is unloaded.
static int64_t registering_image;

// Whether the program has had another image than itself: a plugin, a patch, a
// session's entry (host_symbol). Each image has its own record of a type both
// have, so from then on a type is asked for by its name too.
static bool several_images;

// Whether this is the runtime of a program linked against shared libraries of
// Sable's own (#6554, docs/06 §6.3): one image has the runtime, and records
// of one image refer to another's. Never written: the compiler makes it true
// in the runtime it links into such a library (LlvmNative.shareRuntime), and
// in any other all that asks it is left out as constant.
static bool linked_images;

// ---- Registries ----------------------------------------------------------------

// A registry: records of one size, each starting with the number of its
// image. The program's own are registered before anything reads them, but a
// plugin's, a patch's or a session entry's are added, and a plugin's
// forgotten, while other threads read (#1865). So a block of records changes
// only by one added past its count; one too small, or with records to
// forget, is replaced whole, and freed once no thread that may have loaded
// it reads on (epochs.c). Only one thread at a time registers or forgets
// (images_take).
//
// Readers take no lock. In a program that may load an image as it runs they
// pin the thread's epoch, between registry_enter and registry_leave; any
// other program's records never change, and it pays a test of a flag.
//
// A record of a type has the type's metadata after the number. Those are
// found by a hash table of the records' block, by the types' names, made the
// first time the block is asked for a type (registry_index).
typedef struct SableRecordIndex {
    int64_t count;                  // the block's first so many are in it
    struct SableRecordIndex *older; // what it took the place of, freed with the block
    size_t mask;
    int32_t slots[]; // a record's place and 1, or 0
} SableRecordIndex;

typedef struct SableRecords {
    int64_t count, capacity;
    SableRecordIndex *index;
    int64_t epoch;             // once replaced: when, and the one replaced before
    struct SableRecords *next;
} SableRecords; // and the records after it

typedef struct SableRegistry {
    SableRecords *records;
    size_t size; // a record's
} SableRegistry;

// Whether the program may load an image as it runs: set as it starts
// (sable_plugin_host).
static bool images_come;

// Replaced blocks that a thread may be reading yet.
static SableRecords *replaced_records;

void sable_epoch_pin(void);
void sable_epoch_unpin(void);
int64_t sable_epoch_advance(void);

static inline void registry_enter(void) {
    if (__builtin_expect(images_come, 0)) {
        sable_epoch_pin();
    }
}

static inline void registry_leave(void) {
    if (__builtin_expect(images_come, 0)) {
        sable_epoch_unpin();
    }
}

// The records there are now, and how many.
static inline const void *registry_read(const SableRegistry *registry, int64_t *count) {
    const SableRecords *records = __atomic_load_n(&registry->records, __ATOMIC_ACQUIRE);
    *count = records == NULL ? 0 : __atomic_load_n(&records->count, __ATOMIC_ACQUIRE);
    return records == NULL ? NULL : records + 1;
}

static SableRecords *records_make(const SableRegistry *registry, int64_t capacity) {
    SableRecords *made = malloc(sizeof *made + (size_t)capacity * registry->size);
    if (made == NULL) {
        sable_trap("out of memory");
    }

    made->count = 0;
    made->capacity = capacity;
    made->index = NULL;
    return made;
}

static void records_free(SableRecords *records) {
    for (SableRecordIndex *at = records == NULL ? NULL : records->index, *older; at != NULL; at = older) {
        older = at->older;
        free(at);
    }

    free(records);
}

static void registry_replace(SableRegistry *registry, SableRecords *with) {
    SableRecords *old = registry->records;
    __atomic_store_n(&registry->records, with, __ATOMIC_RELEASE);
    if (old == NULL || !__atomic_load_n(&several_images, __ATOMIC_RELAXED)) {
        records_free(old); // before another image came, nothing reads as something registers
        return;
    }

    old->epoch = sable_epoch_advance();
    old->next = replaced_records;
    replaced_records = old;
}

// Frees the replaced blocks no thread can be reading any more.
static void registries_collect(void) {
    int64_t epoch = sable_epoch_advance();
    for (SableRecords **link = &replaced_records; *link != NULL;) {
        SableRecords *old = *link;
        if (epoch - old->epoch >= 2) {
            *link = old->next;
            records_free(old);
        } else {
            link = &old->next;
        }
    }
}

// Adds a record, as the image that is starting's.
static void registry_add(SableRegistry *registry, const void *record) {
    SableRecords *records = registry->records;
    if (records == NULL || records->count == records->capacity) {
        SableRecords *grown = records_make(registry, records == NULL ? 16 : records->capacity * 2);
        if (records != NULL) {
            memcpy(grown + 1, records + 1, (size_t)records->count * registry->size);
            grown->count = records->count;
        }

        registry_replace(registry, grown);
        records = grown;
    }

    char *at = (char *)(records + 1) + (size_t)records->count * registry->size;
    memcpy(at, record, registry->size);
    *(int64_t *)(void *)at = registering_image;
    __atomic_store_n(&records->count, records->count + 1, __ATOMIC_RELEASE);
}

// The registry without an image's records.
static void registry_forget(SableRegistry *registry, int64_t image) {
    const SableRecords *records = registry->records;
    const char *all = (const char *)(records + 1);
    int64_t kept = 0, count = records == NULL ? 0 : records->count;
    for (int64_t i = 0; i < count; i++) {
        kept += *(const int64_t *)(const void *)(all + (size_t)i * registry->size) != image;
    }

    if (kept == count) {
        return;
    }

    SableRecords *without = records_make(registry, records->capacity);
    for (int64_t i = 0; i < count; i++) {
        const char *record = all + (size_t)i * registry->size;
        if (*(const int64_t *)(const void *)record != image) {
            memcpy((char *)(without + 1) + (size_t)without->count++ * registry->size, record, registry->size);
        }
    }

    registry_replace(registry, without);
}

// One thread at a time loads or unloads an image, or applies a patch. The
// start of a plugin, or its globals' deinit, may load another, on the same
// thread: how many it is in.
static SpinLock images_lock;
static SableThread *images_thread;
static int32_t images_depth;

static int32_t images_held(void) {
    return __atomic_load_n(&images_thread, __ATOMIC_RELAXED) == current_thread() ? images_depth : 0;
}

// The plugins whose start a trap that was caught left (plugins.c): those
// loaded in more images than so many, stopped, and let go where they can be.
static void plugins_abandon(int32_t held);

static void images_take(void) {
    if (images_held() == 0) {
        spin_lock(&images_lock);
        __atomic_store_n(&images_thread, current_thread(), __ATOMIC_RELAXED);
    }

    images_depth++;
}

// Back in as many as given: one fewer as one ends, or, where a trap in one
// was caught (io.c), as many as before.
static void images_restore(int32_t depth) {
    if (images_held() == 0) {
        return;
    }

    images_depth = depth;
    if (depth == 0) {
        image_ending = 0;
        __atomic_store_n(&images_thread, NULL, __ATOMIC_RELAXED);
        spin_unlock(&images_lock);
    }
}

// ---- Where the images are --------------------------------------------------------

enum { PLUGIN_IMAGES = 64 };

// Where each loaded plugin lies, for whether an object's metadata is a
// plugin's: written by the loader alone, read by anyone.
static struct {
    int64_t image; // 0: the slot is free
    uintptr_t low, high;
    bool leaving;  // stopped, to be unloaded once none of its objects is alive
} plugin_ranges[PLUGIN_IMAGES];

static bool plugin_owns(const void *address) {
    uintptr_t at = (uintptr_t)address;
    for (int i = 0; i < PLUGIN_IMAGES; i++) {
        if (__atomic_load_n(&plugin_ranges[i].image, __ATOMIC_ACQUIRE) != 0 && at >= plugin_ranges[i].low && at < plugin_ranges[i].high) {
            return true;
        }
    }

    return false;
}

// Whether an address lies in the image of one plugin.
static bool image_owns(int64_t image, const void *address) {
    uintptr_t at = (uintptr_t)address;
    for (int i = 0; i < PLUGIN_IMAGES; i++) {
        if (plugin_ranges[i].image == image) {
            return at >= plugin_ranges[i].low && at < plugin_ranges[i].high;
        }
    }

    return false;
}

// Whether the image is of a plugin that is stopped: what it registered serves
// its own types, by their records, for as long as its objects need it, and
// no longer another image's of the same name, which would make new ones.
static bool image_leaves(int64_t image) {
    for (int i = 0; i < PLUGIN_IMAGES && image != 0; i++) {
        if (__atomic_load_n(&plugin_ranges[i].image, __ATOMIC_ACQUIRE) == image) {
            return __atomic_load_n(&plugin_ranges[i].leaving, __ATOMIC_RELAXED);
        }
    }

    return false;
}

// The plugin an address lies in, or 0 where it lies in none: the program's, or
// made as it runs.
static int64_t plugin_holding(const void *address) {
    uintptr_t at = (uintptr_t)address;
    for (int i = 0; i < PLUGIN_IMAGES; i++) {
        int64_t image = __atomic_load_n(&plugin_ranges[i].image, __ATOMIC_ACQUIRE);
        if (image != 0 && at >= plugin_ranges[i].low && at < plugin_ranges[i].high) {
            return image;
        }
    }

    return 0;
}

// Whether a call may keep the record found for it at 'cache' for the next
// time: not one in a plugin's image, which goes with the plugin (#1864),
// unless the call is in that plugin too.
static bool cache_may_keep(const void *cache, const void *record) {
    int64_t image = plugin_holding(record);
    return image == 0 || image == plugin_holding(cache);
}

// ---- Objects -----------------------------------------------------------

// What a type is to the runtime (docs/06 §6.2): its kind, its layout, how
// its values are copied and destroyed, its fields, the protocols it
// conforms to, its type arguments and its name. The compiler emits one per
// type a program asks about, makes, or boxes in an existential — a class's
// is its object metadata's 'type' (SableMetadata below) — once per program:
// a unit's copy is linkonce_odr in a COMDAT, so its address is the type's
// identity. The format only grows, at the end.
enum {
    SABLE_KIND_CLASS = 1,
    SABLE_KIND_STRUCT = 2,
    SABLE_KIND_ENUM = 3,
    SABLE_KIND_UNION = 4,
    SABLE_KIND_OPTIONAL = 5,
    SABLE_KIND_TUPLE = 6,
    SABLE_KIND_FUNCTION = 7,
    SABLE_KIND_ARRAY = 8,
    SABLE_KIND_SLICE = 9,
    SABLE_KIND_EXISTENTIAL = 10,
    SABLE_KIND_METATYPE = 11,
    SABLE_KIND_SCALAR = 12,
    SABLE_KIND_STRING = 13,
    SABLE_KIND_REFERENCE = 14,
    SABLE_KIND_OPAQUE = 15,
    SABLE_KIND_INLINE_ARRAY = 16, // T[k] or T[..k]: elements held where the value is; its argument is the element
};

enum {
    SABLE_TYPE_TRIVIAL = 1,      // copied by copying its bits; destroying it does nothing
    SABLE_TYPE_NONCOPYABLE = 2,  // move-only: the copy witnesses are null
    SABLE_TYPE_HAS_DEINIT = 4,   // destroying one runs a deinit
    SABLE_TYPE_FIELDS = 8,       // the metadata carries its field descriptors
    SABLE_TYPE_FIELD_TYPES = 16, // and each names its field's type's metadata
    SABLE_TYPE_NULLABLE = 32,    // one counted reference, never null: an optional of it is null for none
    SABLE_TYPE_BOOL = 64,        // a Bool: an enum of it and empty cases takes its spare values, 2 on
    SABLE_TYPE_STRUCTURAL = 256, // a structural union, 'A | B': its arguments its cases' types, by name
    SABLE_TYPE_CHAR = 128,       // a Char: an enum of it and empty cases takes the values past U+10FFFF
    SABLE_TYPE_SPARE_TAG = 512,  // an enum whose tag, at its start, has values to spare: an enum of it and
                                 // empty cases takes them, from the first, which the flags hold from bit 32
    SABLE_TYPE_WIDE_TAG = 1024,  // with SABLE_TYPE_SPARE_TAG: the tag is four bytes, not one
    SABLE_TYPE_SENDABLE = 2048,  // its values may cross an isolation boundary
    SABLE_TYPE_PLAIN = 4096,     // a value is its bytes and nothing else: PlainData; never said of a generic type laid out here
    SABLE_TYPE_MADE = 8192,      // the record of a SableAggregateInstance (metadata.c), made as the program runs
};

// The first value a tag with SABLE_TYPE_SPARE_TAG never takes.
#define SABLE_TYPE_SPARE_SHIFT 32

// A stored field: where it is in an instance, and what it holds. The names
// are null in a program built with --deny-reflection. An enum's are its
// cases: each case's name, and its payload's type and offset.
enum {
    SABLE_FIELD_DATA = 0,      // nothing the runtime follows
    SABLE_FIELD_STRONG = 1,    // a strong reference to an object, or null
    SABLE_FIELD_AGGREGATE = 2, // a value holding references: a struct, a union, a closure, ...
    SABLE_FIELD_WEAK = 3,      // a weak or unowned reference: it keeps nothing alive
};

struct SableTypeMetadata;

// A pointer in a record to data (#300): where the object format relocates
// the difference of two addresses at link time — Mach-O and ELF, in 64 bits —
// the distance from the field itself to what it points at, so that a record
// the compiler writes needs no fixup as the program loads and can be
// read-only; elsewhere (COFF, which relocates such a difference only within
// a section, and WebAssembly, which has no fixups to save) the address. 0 is
// null either way, as no field points at itself. The runtime makes its own
// records' the same way (sable_set_ref), any distance apart. Read with
// sable_ref; a record holding one is never copied as it is, since a
// distance means something only where it is. Pointers to code are absolute
// in a program that is one file, where a call through one is as quick as
// ever, and SABLE_AT's elsewhere.
typedef struct SableRef {
    uintptr_t bits;
} SableRef;

#if UINTPTR_MAX > UINT32_MAX && !defined(_WIN32)
#define SABLE_RELATIVE_REFS 1
#else
#define SABLE_RELATIVE_REFS 0
#endif

// A reference to a record of another image, which only the loader knows the
// place of, is the distance to a word that holds its address, with this bit
// set: no distance has it (LlvmNative.redirect).
#define SABLE_REF_ELSEWHERE ((intptr_t)1 << 62)

static inline const void *sable_ref(const SableRef *ref) {
#if SABLE_RELATIVE_REFS
    if (linked_images && (intptr_t)ref->bits > SABLE_REF_ELSEWHERE >> 1) {
        return *(const void *const *)(const void *)((const char *)ref + ((intptr_t)ref->bits - SABLE_REF_ELSEWHERE));
    }

    return ref->bits == 0 ? NULL : (const char *)ref + (intptr_t)ref->bits;
#else
    return (const void *)ref->bits;
#endif
}

static inline void sable_set_ref(SableRef *ref, const void *pointer) {
#if SABLE_RELATIVE_REFS
    ref->bits = pointer == NULL ? 0 : (uintptr_t)((const char *)pointer - (const char *)ref);
#else
    ref->bits = (uintptr_t)pointer;
#endif
}

// What a field points at, read: SABLE_REF(type->name).
#define SABLE_REF(field) sable_ref(&(field))

// What is called through, and the metadata an object's first word points at: a
// type's value witnesses and those themselves, a witness table's requirements,
// a class's vtable, and SableMetadata's own pointers. Addresses, for a load
// and a call; but where images are linked (linked_images) as SableRefs are,
// so that the loader writes to none of a library's tables, which every
// process then shares (#6587). The compiler makes those of the tables it
// emits distances, and of the runtime's own (LlvmNative.placeTables). In
// compiled code a call through one adds the distance and does not look for
// another image's: such a function is reached through one of the table's own
// image, which only jumps to it.
static inline const void *sable_at(const void *place) {
    return linked_images ? sable_ref(place) : *(const void *const *)place;
}

#define SABLE_AT(field) ((__typeof__(field))(uintptr_t)sable_at(&(field)))

// A value witness of the type's: SABLE_WITNESS(type, destroy)(value, type).
#define SABLE_WITNESS(of, witness) SABLE_AT(SABLE_AT((of)->witnesses)->witness)

// Makes a table's pointer, 'field', to 'pointer'.
static inline void sable_put(void *field, const void *pointer) {
    if (linked_images) {
        sable_set_ref(field, pointer);
    } else {
        *(const void **)field = pointer;
    }
}

#define SABLE_PUT(field, pointer) sable_put(&(field), (const void *)(uintptr_t)(pointer))

// An array of SableRefs to each of 'count' records, made where it stays.
static SableRef *sable_ref_array(const void *const *pointers, int64_t count) {
    SableRef *refs = calloc((size_t)(count > 0 ? count : 1), sizeof *refs);
    if (refs == NULL) {
        abort();
    }

    for (int64_t i = 0; i < count; i++) {
        sable_set_ref(&refs[i], pointers[i]);
    }

    return refs;
}

typedef struct SableField {
    SableRef name;      // const char *
    SableRef type_name; // const char *
    int64_t offset;     // from the start of the value — of an object, its header's bytes among them
    int64_t kind;       // SABLE_FIELD_*
    SableRef type;      // const SableTypeMetadata *: null unless SABLE_TYPE_FIELD_TYPES, and for a case with no payload
} SableField;

// A protocol, identified by its descriptor's address, or — across images,
// each of which has its own copy — by its name.
typedef struct SableProtocol {
    SableRef name; // const char *
} SableProtocol;

// What an associated type must conform to: its index, and the protocol.
typedef struct SableAssociatedConformance {
    int64_t associated_type;
    SableRef protocol; // const SableProtocol *
} SableAssociatedConformance;

// A conformance's witness table (#299): its associated types' metadata and
// what each must conform to (found in this registry from that metadata),
// the conformer's tables of the protocols this one refines directly, in the
// order it names them, and then, inline, the requirements the protocol
// itself declares, in declaration order, each in the one calling convention
// both unspecialized code and a call through an existential use: given self
// and the arguments where the caller holds them, where a result of Self
// goes, and Self's metadata. An existential holds a pointer to one per
// protocol, so a call through it is two loads: the table, then the entry.
typedef struct SableWitnessTable {
    SableRef protocol; // const SableProtocol *
    int64_t associated_type_count;
    SableRef associated_types; // SableRef[]: each const SableTypeMetadata *
    int64_t associated_conformance_count;
    SableRef associated_conformances; // const SableAssociatedConformance *
    int64_t base_count;
    SableRef bases; // SableRef[]: each const SableWitnessTable *, or null
    int64_t requirement_count;
    void *const requirements[];
} SableWitnessTable;

// That a type conforms to a protocol: the record a dynamic cast looks up,
// with the witness table an existential of the protocol is built from — or
// null, where the program builds none.
typedef struct SableConformance {
    SableRef protocol;  // const SableProtocol *
    SableRef witnesses; // const SableWitnessTable *, or null
} SableConformance;

// How a value of a type is copied, moved and destroyed in memory, given its
// metadata (which generic code knows a type by). The take witnesses move the
// bits: every Sable value may be moved by copying them. A move-only type's
// copy witnesses are null.
typedef struct SableValueWitnesses {
    void (*initialize_with_copy)(void *destination, void *source, const struct SableTypeMetadata *type);
    void (*initialize_with_take)(void *destination, void *source, const struct SableTypeMetadata *type);
    void (*assign_with_copy)(void *destination, void *source, const struct SableTypeMetadata *type);
    void (*assign_with_take)(void *destination, void *source, const struct SableTypeMetadata *type);
    void (*destroy)(void *value, const struct SableTypeMetadata *type);
    // Hands each strong reference the value holds to sable_heap_visit.
    void (*visit)(void *value, const struct SableTypeMetadata *type);
} SableValueWitnesses;

struct SableMetadata;

typedef struct SableTypeMetadata {
    int64_t kind; // SABLE_KIND_*
    int64_t field_count;
    SableRef fields; // const SableField *: a class's (its superclass's first) always; another type's with SABLE_TYPE_FIELDS
    int64_t conformance_count;
    SableRef conformances; // const SableConformance *: a class's own: its superclass's are the superclass's
    SableRef name; // const char *: as Sable writes it: 'Zoo.Animal?', 'Sable.Collections.Deque<String>'
    int64_t size;
    int64_t alignment;
    int64_t stride;
    int64_t flags; // SABLE_TYPE_*
    const SableValueWitnesses *witnesses;
    // A generic type's arguments; an optional's wrapped type, an array's
    // element, a tuple's elements, a function's parameters and result.
    int64_t argument_count;
    SableRef arguments; // SableRef[]: each const SableTypeMetadata *
    SableRef object;    // const SableMetadata *: a class's object metadata: its vtable, its superclass's; else null
    SableRef entry;     // const SableTypeEntry *: in a program of units, so that the linker keeps it with the type (metadata.c); else null
} SableTypeMetadata;

// What a counted object is (docs/06 §6.2): how to destroy what it holds,
// and, for an array, how its elements are copied and destroyed; how large
// and how aligned an instance is; what it keeps alive; and, for a class,
// its type's metadata. The compiler emits one per class and per array
// element type; a class's vtable follows.
typedef struct SableMetadata {
    void (*destroy)(void *object); // destroys the contents; not the memory
    const char *name;
    int64_t element_size;
    void (*copy_element)(void *destination, const void *source); // null: copy the bits; a class's superclass
    void (*destroy_element)(void *element);                       // null: nothing to do
    int64_t size;                                                 // an instance's bytes, the header's among them; 0 when it varies (a string)
    int64_t alignment;
    // Calls sable_heap_visit with each strong reference an object holds —
    // for an array, an element holds. Null: none.
    void (*visit)(void *object);
    const SableTypeMetadata *type; // a class's; null for an array and the runtime's own objects
} SableMetadata;

// An inline block in a frame that one slot holds all its life (inline_layout.c).
extern const SableMetadata sable_frame_block_metadata;

// The class of an object that has one: its metadata's.
static inline const SableTypeMetadata *object_type(const void *object) {
    return SABLE_AT((*(const SableMetadata *const *)object)->type);
}

// The records' pointers, read (SableRef).
static inline const char *type_name_of(const SableTypeMetadata *type) {
    return SABLE_REF(type->name);
}

static inline const SableField *type_fields(const SableTypeMetadata *type) {
    return SABLE_REF(type->fields);
}

static inline const SableConformance *type_conformances(const SableTypeMetadata *type) {
    return SABLE_REF(type->conformances);
}

static inline const SableMetadata *type_object(const SableTypeMetadata *type) {
    return SABLE_REF(type->object);
}

// Type argument 'index': an element of an array of SableRefs, which the
// runtime's own arrays of pointers are too, each being absolute.
static inline const SableTypeMetadata *type_argument(const SableTypeMetadata *type, int64_t index) {
    return sable_ref((const SableRef *)SABLE_REF(type->arguments) + index);
}

static inline const char *field_name(const SableField *field) {
    return SABLE_REF(field->name);
}

static inline const char *field_type_name(const SableField *field) {
    return SABLE_REF(field->type_name);
}

static inline const SableTypeMetadata *field_type(const SableField *field) {
    return SABLE_REF(field->type);
}

static inline const char *protocol_name(const SableProtocol *protocol) {
    return SABLE_REF(protocol->name);
}

static inline const SableProtocol *conformance_protocol(const SableConformance *conformance) {
    return SABLE_REF(conformance->protocol);
}

static inline const SableWitnessTable *conformance_witnesses(const SableConformance *conformance) {
    return SABLE_REF(conformance->witnesses);
}

static inline const SableProtocol *table_protocol(const SableWitnessTable *table) {
    return SABLE_REF(table->protocol);
}

static inline const SableTypeMetadata *table_associated_type(const SableWitnessTable *table, int64_t index) {
    return sable_ref((const SableRef *)SABLE_REF(table->associated_types) + index);
}

static inline const SableWitnessTable *table_base(const SableWitnessTable *table, int64_t index) {
    return sable_ref((const SableRef *)SABLE_REF(table->bases) + index);
}

static inline const SableAssociatedConformance *table_associated_conformances(const SableWitnessTable *table) {
    return SABLE_REF(table->associated_conformances);
}

// ---- Conformances -----------------------------------------------------------

static bool same_protocol(const SableProtocol *a, const SableProtocol *b) {
    return a == b || (a != NULL && b != NULL && protocol_name(a) != NULL && protocol_name(b) != NULL && strcmp(protocol_name(a), protocol_name(b)) == 0);
}

// The superclass's metadata, for a class's; of a metatype, 'Int.Type', that of
// 'Type', whose conformances it has, which is after its one argument
// (LlvmEmitter.typeMetadataName); null for any other type.
static const SableTypeMetadata *superclass_of(const SableTypeMetadata *type) {
    if (type->kind == SABLE_KIND_METATYPE && type->argument_count == 1) {
        return type_argument(type, 1);
    }

    if (type->kind != SABLE_KIND_CLASS || type_object(type) == NULL) {
        return NULL;
    }

    // A class keeps its superclass where an array keeps its element copier.
    const SableMetadata *super = (const SableMetadata *)(const void *)SABLE_AT(type_object(type)->copy_element);
    return super == NULL ? NULL : SABLE_AT(super->type);
}

// The witness tables a program built in units registers as it starts: a
// unit's copy of a type's conformance records leaves their tables null, since
// which tables a unit makes depends on its own code and every unit's copy of
// a record must be the same. A program compiled whole registers none.
typedef struct SableTableRecord {
    int64_t image;
    const SableTypeMetadata *type;
    const SableWitnessTable *table;
} SableTableRecord;

static SableRegistry registered_tables = { NULL, sizeof(SableTableRecord) };

// What is registered of a type a program built in units has left (metadata.c).
enum {
    SABLE_REGISTERS_TABLE = 0,           // const SableWitnessTable *
    SABLE_REGISTERS_DESCRIBER = 1,       // SableDescriber
    SABLE_REGISTERS_DEBUG_DESCRIBER = 2, // SableDescriber
    SABLE_REGISTERS_ERASER = 3,          // SableErrorEraser
    SABLE_REGISTERS_BOXER = 4,           // SableBoxer
    SABLE_REGISTERS_RECONVENER = 5,      // SableReconvener
    SABLE_REGISTERS_CASTER = 6,          // SableCaster
    SABLE_REGISTERS_TEMPLATE = 7,        // const SableGenericRecord *: its table
    SABLE_REGISTERS_DEINIT = 8,          // const SableGenericRecord *: its function
    SABLE_REGISTERS_KEPT = 9,            // const SableTypeMetadata *: nothing to register, named for the linker
    SABLE_REGISTERS_TELLER = 10,         // SableTeller
    SABLE_REGISTERS_ASKING_TEMPLATE = 11, // const SableGenericRecord *: its table, and the tables its entries ask for
};

// What a type nothing was made for is given: Windows' objects have no weak
// definition of their own.
extern const int64_t sable_nothing_registered;
const int64_t sable_nothing_registered = 0;

// What a program built in units registers of a type as it starts (#4323): an
// entry each unit's copy of the type's metadata points at, in a section the
// linker joins into one array, so that there is one of each type the program
// has left and none of any other. 'registered' has what the program's units
// made for the type, which the object the build links last says
// (LlvmEmitter.registrationsUnit); 'shape' a generic class's.
typedef struct SableRegistered {
    int64_t count;
    struct {
        int64_t kind; // SABLE_REGISTERS_*
        const void *what;
    } each[];
} SableRegistered;

typedef struct SableTypeEntry {
    SableRef type;       // const SableTypeMetadata *; null for a generic type, and in the array's first and last
    SableRef registered; // const SableRegistered *, or null
    SableRef shape;      // const SableAggregateShape *, or null
    SableRef generic;    // const SableTypeEntry *: its generic type's, so that the linker keeps it; or null
} SableTypeEntry;

// In a program of several linked images (linked_images) a library has the
// types of every module of it, thousands, of which a program uses few: nothing
// is copied from their entries as it starts. What an image made for a type of
// its own is found by the type's record, which points at its entry; and for
// one of the types made as the program runs, which only equal it, by their
// names, in an index made the first time that is asked.
typedef struct SableEntryRange {
    int64_t image;
    const SableTypeEntry *first, *last;
} SableEntryRange;

static SableRegistry entry_ranges = { NULL, sizeof(SableEntryRange) };

static void entries_come(const SableTypeEntry *first, const SableTypeEntry *last) {
    registry_add(&entry_ranges, &(SableEntryRange){ .first = first, .last = last });
}

// Of what a list says was made for its type, that of the kind, and of a table
// the protocol's; or null.
static const void *made_in(const SableRegistered *made, int64_t kind, const SableProtocol *protocol) {
    for (int64_t i = 0; made != NULL && i < made->count; i++) {
        if (made->each[i].kind == kind && (protocol == NULL || same_protocol(table_protocol(SABLE_AT(made->each[i].what)), protocol))) {
            return SABLE_AT(made->each[i].what);
        }
    }

    return NULL;
}

static const void *entry_made(const SableTypeMetadata *type, int64_t kind, const SableProtocol *protocol) {
    const SableTypeEntry *entry = type == NULL ? NULL : SABLE_REF(type->entry);
    return entry == NULL ? NULL : made_in(SABLE_REF(entry->registered), kind, protocol);
}

bool sable_metadata_equal(const SableTypeMetadata *a, const SableTypeMetadata *b);
uint64_t sable_metadata_hash(const SableTypeMetadata *type);
static uint64_t metadata_name_hash(const SableTypeMetadata *type);

// The entries of types that one made as the program runs may equal, those
// with type arguments: a hash table by their names, half empty at least.
typedef struct SableEntryIndex {
    size_t mask;
    const SableTypeEntry *slots[];
} SableEntryIndex;

static const SableEntryIndex *entry_index;
static SpinLock entry_index_lock;

static bool may_be_equaled(const SableTypeEntry *entry) {
    const SableTypeMetadata *type = SABLE_REF(entry->type);
    return type != NULL && type->argument_count > 0 && SABLE_REF(entry->registered) != NULL;
}

static const SableEntryIndex *entries_by_name(void) {
    const SableEntryIndex *known = __atomic_load_n(&entry_index, __ATOMIC_ACQUIRE);
    if (known != NULL) {
        return known;
    }

    spin_lock(&entry_index_lock);
    if (entry_index == NULL) {
        int64_t ranges;
        const SableEntryRange *all = registry_read(&entry_ranges, &ranges);
        size_t count = 0, size = 16;
        for (int64_t i = 0; i < ranges; i++) {
            for (const SableTypeEntry *at = all[i].first; at < all[i].last; at++) {
                count += may_be_equaled(at);
            }
        }

        while (size < count * 2) {
            size *= 2;
        }

        SableEntryIndex *made = calloc(1, sizeof *made + size * sizeof made->slots[0]);
        if (made == NULL) {
            sable_trap("out of memory");
        }

        made->mask = size - 1;
        for (int64_t i = 0; i < ranges; i++) {
            for (const SableTypeEntry *at = all[i].first; at < all[i].last; at++) {
                if (may_be_equaled(at)) {
                    size_t slot = (size_t)metadata_name_hash(SABLE_REF(at->type)) & made->mask;
                    while (made->slots[slot] != NULL) {
                        slot = (slot + 1) & made->mask;
                    }

                    made->slots[slot] = at;
                }
            }
        }

        __atomic_store_n(&entry_index, made, __ATOMIC_RELEASE);
    }

    spin_unlock(&entry_index_lock);
    return entry_index;
}

// The same for a type that only equals the ones images made it for.
static const void *entry_made_for_equal(const SableTypeMetadata *type, int64_t kind, const SableProtocol *protocol) {
    if (type == NULL || type->argument_count <= 0) {
        return NULL;
    }

    const SableEntryIndex *index = entries_by_name();
    for (size_t slot = (size_t)sable_metadata_hash(type) & index->mask; index->slots[slot] != NULL; slot = (slot + 1) & index->mask) {
        const SableTypeEntry *entry = index->slots[slot];
        const void *found = sable_metadata_equal(SABLE_REF(entry->type), type) ? made_in(SABLE_REF(entry->registered), kind, protocol) : NULL;
        if (found != NULL) {
            return found;
        }
    }

    return NULL;
}

// ---- Records of types ------------------------------------------------------------

// What a record of a type begins with.
typedef struct SableTypeHead {
    int64_t image;
    const SableTypeMetadata *type; // null: of what serves every type made as the program runs
} SableTypeHead;

static inline const SableTypeHead *type_record(const SableRegistry *registry, const SableRecords *records, int64_t i) {
    return (const SableTypeHead *)(const void *)((const char *)(records + 1) + (size_t)i * registry->size);
}

static SpinLock record_index_lock;

// The block's index, of every record but a few added since: one that has more
// than so many is made again, so that a plugin's are soon in it.
enum { RECORDS_PAST_INDEX = 16 };

static const SableRecordIndex *registry_index(const SableRegistry *registry, SableRecords *records, int64_t count) {
    SableRecordIndex *known = __atomic_load_n(&records->index, __ATOMIC_ACQUIRE);
    if (__builtin_expect(known != NULL && count - known->count <= RECORDS_PAST_INDEX, 1)) {
        return known;
    }

    spin_lock(&record_index_lock);
    known = records->index;
    if (known == NULL || count - known->count > RECORDS_PAST_INDEX) {
        size_t size = 16;
        while (size < (size_t)count * 2) {
            size *= 2;
        }

        SableRecordIndex *made = calloc(1, sizeof *made + size * sizeof made->slots[0]);
        if (made == NULL) {
            sable_trap("out of memory");
        }

        made->count = count;
        made->older = known;
        made->mask = size - 1;
        for (int64_t i = 0; i < count; i++) {
            const SableTypeMetadata *type = type_record(registry, records, i)->type;
            size_t slot = (size_t)(type == NULL ? 0 : metadata_name_hash(type)) & made->mask;
            while (made->slots[slot] != 0) {
                slot = (slot + 1) & made->mask;
            }

            made->slots[slot] = (int32_t)i + 1;
        }

        __atomic_store_n(&records->index, made, __ATOMIC_RELEASE);
        known = made;
    }

    spin_unlock(&record_index_lock);
    return known;
}

// How many records of other types were looked at for one that was asked for,
// by function_for and sable_class_type: what 'SABLE_STATS=1' says, for a test
// that no lookup goes through all there are.
static int64_t records_passed;

static inline void records_pass(int64_t count) {
    if (__builtin_expect(count != 0, 0)) {
        __atomic_fetch_add(&records_passed, count, __ATOMIC_RELAXED);
    }
}

// A walk over the records that may be of a type, in the order they were
// added: those its name's hash leads to, then the few past the index.
typedef struct SableTypeWalk {
    const SableRegistry *registry;
    const SableRecords *records; // null: there are none
    const SableRecordIndex *index;
    size_t slot;
    int64_t count, past;
} SableTypeWalk;

static SableTypeWalk walk_type(const SableRegistry *registry, const SableTypeMetadata *type) {
    SableTypeWalk walk = { .registry = registry, .records = __atomic_load_n(&registry->records, __ATOMIC_ACQUIRE) };
    if (walk.records != NULL) {
        walk.count = __atomic_load_n(&walk.records->count, __ATOMIC_ACQUIRE);
        walk.index = registry_index(registry, (SableRecords *)walk.records, walk.count);
        walk.slot = (size_t)(type == NULL ? 0 : sable_metadata_hash(type)) & walk.index->mask;
        walk.past = walk.index->count;
    }

    return walk;
}

// The next record whose type may be the one walked for, or null.
static inline const void *walk_next(SableTypeWalk *walk) {
    if (walk->records == NULL) {
        return NULL;
    }

    int32_t at = walk->index->slots[walk->slot];
    if (at != 0) {
        walk->slot = (walk->slot + 1) & walk->index->mask;
        return type_record(walk->registry, walk->records, at - 1);
    }

    return walk->past < walk->count ? type_record(walk->registry, walk->records, walk->past++) : NULL;
}

void sable_register_witness_table(const SableTypeMetadata *type, const SableWitnessTable *table) {
    registry_add(&registered_tables, &(SableTableRecord){ .type = type, .table = table });
}

static const SableWitnessTable *registered_table(const SableTypeMetadata *type, const SableProtocol *protocol) {
    const SableWitnessTable *own = linked_images ? entry_made(type, SABLE_REGISTERS_TABLE, protocol) : NULL;
    if (own != NULL) {
        return own;
    }

    SableTypeWalk walk = walk_type(&registered_tables, type);
    for (const SableTableRecord *at; (at = walk_next(&walk)) != NULL;) {
        if (at->type == type && same_protocol(table_protocol(at->table), protocol)) {
            return at->table;
        }
    }

    return NULL;
}

// The table registered for a type the program names, for the same type made as it runs.
static const SableWitnessTable *registered_for_equal(const SableTypeMetadata *type, const SableProtocol *protocol) {
    SableTypeWalk walk = walk_type(&registered_tables, type);
    for (const SableTableRecord *at; (at = walk_next(&walk)) != NULL;) {
        if (same_protocol(table_protocol(at->table), protocol) && sable_metadata_equal(at->type, type)) {
            return at->table;
        }
    }

    return linked_images ? entry_made_for_equal(type, SABLE_REGISTERS_TABLE, protocol) : NULL;
}

// The template tables of generic types' conformances (#297, #299): one for
// every instance whose type arguments are known only at run time, by the
// generic type's name, registered by each image as it starts. Its entries
// read the type arguments from Self's metadata. One with associated types
// gives the functions that make their metadata from Self's: an instance then
// has a table of its own, made once, with those metadata in it.
typedef const SableTypeMetadata *(*SableAssociatedAccessor)(const SableTypeMetadata *self);

typedef struct SableTemplateRecord {
    int64_t image;
    const char *name; // 'M.Box', of 'M.Box<M.Label>'
    size_t length;
    const SableWitnessTable *table;
    const SableAssociatedAccessor *associated; // null: the table is every instance's
    const char *asks;                          // the tables its entries ask for: '0 Sable.Core.Hashable;', or null
} SableTemplateRecord;

static SableRegistry templates = { NULL, sizeof(SableTemplateRecord) };

void sable_register_asking_template(const char *name, const SableWitnessTable *table, const SableAssociatedAccessor *associated, const char *asks) {
    registry_add(&templates, &(SableTemplateRecord){ .name = name, .length = strlen(name), .table = table, .associated = associated, .asks = asks });
}

void sable_register_template(const char *name, const SableWitnessTable *table, const SableAssociatedAccessor *associated) {
    sable_register_asking_template(name, table, associated, NULL);
}

// The conformances of generic types that no template serves, by the generic
// type's name: code compiled once cannot run their witnesses, so an instance
// made at run time, which has a record of what its declaration says, does
// not conform (#1759). An array, a slice or an optional is named by its kind,
// as a template's is (is_instance_of), and one that no unit made a table of
// is a trap (#6537). Few, and asked only where a record names no table.
typedef struct SableUntemplatedRecord {
    int64_t image;
    const char *name;
    size_t length;
    const SableProtocol *protocol;
} SableUntemplatedRecord;

static SableRegistry untemplated = { NULL, sizeof(SableUntemplatedRecord) };

void sable_register_untemplated(const char *name, const SableProtocol *protocol) {
    registry_add(&untemplated, &(SableUntemplatedRecord){ .name = name, .length = strlen(name), .protocol = protocol });
}

typedef struct SableTemplateInstance {
    const SableTypeMetadata *type;
    const SableWitnessTable *template_table;
    const SableWitnessTable *table;
    struct SableTemplateInstance *next;
} SableTemplateInstance;

static SableTemplateInstance *template_instances;

const SableWitnessTable *sable_witness_table(const SableTypeMetadata *type, const SableProtocol *protocol);

// The table an instance has of its own: the template's, its associated types' metadata and its bases' tables the instance's.
static const SableWitnessTable *template_instance(const SableTypeMetadata *type, const SableWitnessTable *of, const SableAssociatedAccessor *associated) {
    for (SableTemplateInstance *at = __atomic_load_n(&template_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (at->type == type && at->template_table == of) {
            return at->table;
        }
    }

    size_t size = sizeof(SableWitnessTable) + (size_t)of->requirement_count * sizeof of->requirements[0];
    SableWitnessTable *table = malloc(size);
    SableRef *types = calloc((size_t)of->associated_type_count + 1, sizeof *types);
    SableRef *bases = calloc((size_t)of->base_count + 1, sizeof *bases);
    SableTemplateInstance *made = malloc(sizeof *made);
    if (table == NULL || types == NULL || bases == NULL || made == NULL) {
        sable_trap("out of memory");
    }

    memcpy(table, of, size);
    // Its pointers to data made absolute: a relative one means something only where it is.
    sable_set_ref(&table->protocol, table_protocol(of));
    sable_set_ref(&table->associated_conformances, table_associated_conformances(of));
    for (int64_t i = 0; i < of->associated_type_count; i++) {
        sable_set_ref(&types[i], SABLE_AT(associated[i])(type));
    }

    for (int64_t i = 0; i < of->base_count; i++) {
        sable_set_ref(&bases[i], table_base(of, i) == NULL ? NULL : sable_witness_table(type, table_protocol(table_base(of, i))));
    }

    for (int64_t i = 0; i < of->requirement_count; i++) {
        SABLE_PUT(table->requirements[i], SABLE_AT(of->requirements[i]));
    }

    sable_set_ref(&table->associated_types, types);
    sable_set_ref(&table->bases, bases);
    made->type = type;
    made->template_table = of;
    made->table = table;
    made->next = __atomic_load_n(&template_instances, __ATOMIC_ACQUIRE);
    while (!__atomic_compare_exchange_n(&template_instances, &made->next, made, true, __ATOMIC_RELEASE, __ATOMIC_ACQUIRE)) {
    }

    return table;
}

// The most types a pattern may leave open (SilModule.mostOpen).
enum { MOST_OPEN = 32 };

// Matches a type with a pattern, from where that is on: whether the type is as
// it says, and the types it leaves open (SilModule.patternOf, #6609). A sign
// for each array, slice, optional and tuple ("(,)" of two), or a generic type's
// name with '<', each before what it is of; "$0" for the first type left open,
// "$1" for the next, the same type wherever it is there again; and "=Int;" for
// one known. Where it ends, at '|' too, the rest is the first left open:
// "[][]" for 'E[][]', "[](,)$0$1" for '(K, V)[]'.
static bool match_pattern(const SableTypeMetadata *type, const char **pattern, const SableTypeMetadata **open) {
    const char *at = *pattern;
    if (*at == '\0' || *at == '|' || *at == '$') {
        int index = *at == '$' ? at[1] - '0' : 0;
        *pattern = *at == '$' ? at + 2 : at;
        if (open[index] == NULL) {
            open[index] = type;
        }

        return open[index] == type || sable_metadata_equal(open[index], type);
    }

    const char *name = type_name_of(type);
    if (*at == '=') {
        size_t length = strcspn(at, ";") - 1;
        *pattern = at + length + 2;
        return name != NULL && strncmp(name, at + 1, length) == 0 && name[length] == '\0';
    }

    if (*at == '(') {
        size_t length = strcspn(at, ")") + 1;
        *pattern = at + length;
        if (type->kind != SABLE_KIND_TUPLE || type->argument_count != (int64_t)length - 1) {
            return false;
        }
    } else {
        const char *sign = type->kind == SABLE_KIND_ARRAY ? "[]" : type->kind == SABLE_KIND_SLICE ? "[:]" : type->kind == SABLE_KIND_OPTIONAL ? "?" : name;
        size_t length = sign == name ? strcspn(at, "<") + 1 : strlen(sign);
        *pattern = at + length;
        if (type->argument_count < 1 || sign == NULL || strncmp(sign, at, length) != 0) {
            return false;
        }
    }

    for (int64_t i = 0; i < type->argument_count; i++) {
        if (!match_pattern(type_argument(type, i), pattern, open)) {
            return false;
        }
    }

    return true;
}

// Whether a template's name is the type's: the pattern of an array, a slice or
// an optional ("[]", "[:]", "?" for every one), a structural union's "|".
static bool is_instance_of(const SableTypeMetadata *type, const char *name, size_t length) {
    switch (type->kind) {
    case SABLE_KIND_ARRAY:
    case SABLE_KIND_SLICE:
    case SABLE_KIND_OPTIONAL: {
        const SableTypeMetadata *open[MOST_OPEN] = { NULL };
        return match_pattern(type, &name, open);
    }
    default:
        if ((type->flags & SABLE_TYPE_STRUCTURAL) != 0) {
            return strcmp(name, "|") == 0;
        }

        return strncmp(type_name_of(type), name, length) == 0 && type_name_of(type)[length] == '<';
    }
}

// The text's first length bytes with a zero after them: in 'room', or where
// they do not fit there, allocated ('part_done').
enum { PART_ROOM = 256 };

static char *part_text(char room[PART_ROOM], const char *text, size_t length) {
    char *part = length < PART_ROOM ? room : malloc(length + 1);
    if (part == NULL) {
        sable_trap("out of memory");
    }

    memcpy(part, text, length);
    part[length] = 0;
    return part;
}

static void part_done(const char room[PART_ROOM], char *part) {
    if (part != room) {
        free(part);
    }
}

// Whether each table that a template of a named type asks for of the type's
// arguments, as its entries run, is there to be found.
static bool template_asked(const SableTypeMetadata *type, const char *asks) {
    bool found = true;
    while (asks != NULL && *asks != '\0' && found) {
        char *name;
        long index = strtol(asks, &name, 10);
        name++;
        size_t length = strcspn(name, ";");
        char room[PART_ROOM];
        char *part = part_text(room, name, length);
        SableProtocol wanted;
        sable_set_ref(&wanted.name, part);
        found = index < type->argument_count && sable_witness_table(type_argument(type, index), &wanted) != NULL;
        part_done(room, part);
        asks = name + length + 1;
    }

    return found;
}

// The template's table for the type. Its entries need the tables of what the
// type is of. A program that has loaded a plugin may have none for its own
// types where only the plugin asks for the protocol (S3692), and then has none
// for this one.
static const SableWitnessTable *template_table(const SableTypeMetadata *type, const SableProtocol *protocol) {
    int64_t count;
    const SableTemplateRecord *all = registry_read(&templates, &count);
    for (int64_t i = 0; i < count; i++) {
        if (same_protocol(table_protocol(all[i].table), protocol) && is_instance_of(type, all[i].name, all[i].length)) {
            if (__atomic_load_n(&several_images, __ATOMIC_RELAXED) && !template_asked(type, all[i].asks)) {
                return NULL;
            }

            return all[i].associated == NULL ? all[i].table : template_instance(type, all[i].table, all[i].associated);
        }
    }

    return NULL;
}

// What every array, slice, optional and structural union conforms to, by its
// kind: where each type it is of meets what is asked. Their metadata, the same in every unit
// and made as the program runs, carries no records; each image that asks the
// registry gives it the list of what it sees declared.
typedef struct SableStructuralConformance {
    SableConformance record; // its witnesses null: a table registered, or a template's
    int64_t kind;
    int64_t requirement_count; // of each type argument
    SableRef requirements;     // SableRef[]: each const SableProtocol *
    SableRef type;             // const SableTypeMetadata *: the one an extension names, 'Int[]' (#6546), or null for every one
    SableRef pattern;          // const char *: what its element is, "[]" of 'E[][]' (match_pattern), or null for any; after '|' the open type each requirement is of
} SableStructuralConformance;

typedef struct SableStructuralRecord {
    int64_t image;
    const SableStructuralConformance *list;
    int64_t count;
} SableStructuralRecord;

static SableRegistry structural = { NULL, sizeof(SableStructuralRecord) };

void sable_register_structural(const SableStructuralConformance *list, int64_t count) {
    registry_add(&structural, &(SableStructuralRecord){ .list = list, .count = count });
}

// What a plugin's image registered here, forgotten as it is unloaded.
static void forget_image_tables(int64_t image) {
    registry_forget(&registered_tables, image);
    registry_forget(&templates, image);
    registry_forget(&untemplated, image);
    registry_forget(&structural, image);
}

// The tables made of its templates never found again: code elsewhere may
// still point at one, so it is not freed, but a type of another image at the
// same address must not find it.
static void forget_template_instances(int64_t image) {
    for (SableTemplateInstance *at = __atomic_load_n(&template_instances, __ATOMIC_ACQUIRE); at != NULL; at = at->next) {
        if (image_owns(image, at->type) || image_owns(image, at->template_table)) {
            at->type = NULL;
            at->template_table = NULL;
        }
    }
}

const SableConformance *sable_type_conformance(const SableTypeMetadata *type, const SableProtocol *protocol);

// The record for such a type, or null when it does not conform. With 'tabled'
// each type it asks something of must also have a table of it.
static const SableConformance *structural_conformance(const SableTypeMetadata *type, const SableProtocol *protocol, bool tabled) {
    bool is_union = (type->flags & SABLE_TYPE_STRUCTURAL) != 0;
    if ((type->kind != SABLE_KIND_ARRAY && type->kind != SABLE_KIND_SLICE && type->kind != SABLE_KIND_OPTIONAL && !is_union) || type->argument_count < 1) {
        return NULL;
    }

    registry_enter();
    const SableConformance *found = NULL;
    int64_t count;
    const SableStructuralRecord *all = registry_read(&structural, &count);
    for (int64_t i = 0; i < count && found == NULL; i++) {
        for (int64_t j = 0; j < all[i].count && found == NULL; j++) {
            const SableStructuralConformance *each = &all[i].list[j];
            if (each->kind != type->kind || !same_protocol(conformance_protocol(&each->record), protocol)) {
                continue;
            }

            // What is asked is asked of the types its pattern leaves open.
            const SableTypeMetadata *open[MOST_OPEN] = { NULL };
            const char *pattern = SABLE_REF(each->pattern);
            bool holds = pattern == NULL ? SABLE_REF(each->type) == NULL || sable_metadata_equal(SABLE_REF(each->type), type) : match_pattern(type_argument(type, 0), &pattern, open);
            for (int64_t k = 0; k < each->requirement_count && holds; k++) {
                for (int64_t m = 0; m < (is_union ? type->argument_count : 1) && holds; m++) {
                    int asked = pattern != NULL && *pattern == '|' ? pattern[1 + k] - '0' : 0;
                    const SableTypeMetadata *part = pattern == NULL ? type_argument(type, m) : open[asked];
                    const SableProtocol *wanted = sable_ref((const SableRef *)SABLE_REF(each->requirements) + k);
                    holds = tabled ? sable_witness_table(part, wanted) != NULL : sable_type_conformance(part, wanted) != NULL;
                }
            }

            if (holds) {
                found = &each->record;
            }
        }
    }

    registry_leave();
    return found;
}

// What an image declares that a type of another conforms to, whose record is
// not its to add to: 'extension Int: Priced' in a program that has 'Int' from
// a shared library. Registered by each image as it starts.
typedef struct SableGivenRecord {
    int64_t image;
    const SableTypeMetadata *type;
    const SableConformance *conformances;
    int64_t count;
} SableGivenRecord;

static SableRegistry given = { NULL, sizeof(SableGivenRecord) };

void sable_register_conformances(const SableTypeMetadata *type, const SableConformance *conformances, int64_t count) {
    registry_add(&given, &(SableGivenRecord){ .type = type, .conformances = conformances, .count = count });
}

static const SableConformance *given_conformance(const SableTypeMetadata *type, const SableProtocol *protocol) {
    int64_t count;
    const SableGivenRecord *all = registry_read(&given, &count);
    for (int64_t i = 0; i < count; i++) {
        if (all[i].type != type && !sable_metadata_equal(all[i].type, type)) {
            continue;
        }

        for (int64_t j = 0; j < all[i].count; j++) {
            if (same_protocol(conformance_protocol(&all[i].conformances[j]), protocol)) {
                return &all[i].conformances[j];
            }
        }
    }

    return NULL;
}

// The record of the type's conformance to the protocol — its own, or for a
// class one it inherits from a superclass — or null when it does not
// conform. This is the conformance registry: each type's metadata carries
// its records, so a lookup walks the type and its superclasses, and nothing
// is built as the program starts (but for the tables a program built in
// units registers, above).
const SableConformance *sable_type_conformance(const SableTypeMetadata *type, const SableProtocol *protocol) {
    for (; type != NULL; type = superclass_of(type)) {
        for (int64_t i = 0; i < type->conformance_count; i++) {
            if (same_protocol(conformance_protocol(&type_conformances(type)[i]), protocol)) {
                return &type_conformances(type)[i];
            }
        }

        const SableConformance *shared = structural_conformance(type, protocol, false);
        if (shared != NULL) {
            return shared;
        }

        const SableConformance *elsewhere = linked_images ? given_conformance(type, protocol) : NULL;
        if (elsewhere != NULL) {
            return elsewhere;
        }
    }

    return NULL;
}

// The same, for a class by its object metadata.
const SableConformance *sable_conformance(const SableMetadata *type, const SableProtocol *protocol) {
    return type == NULL ? NULL : sable_type_conformance(SABLE_AT(type->type), protocol);
}

// Whether a protocol is the instance of a generic one a cast is to.
static bool is_cast_name(const SableProtocol *protocol) {
    return protocol_name(protocol) != NULL && strstr(protocol_name(protocol), "$cast$") != NULL;
}

// Whether the generic type the type is an instance of is registered as one
// whose conformance to the protocol no template serves.
static bool is_untemplated(const SableTypeMetadata *type, const SableProtocol *protocol) {
    bool found = false;
    registry_enter();
    int64_t count;
    const SableUntemplatedRecord *all = registry_read(&untemplated, &count);
    for (int64_t i = 0; i < count && !found; i++) {
        found = same_protocol(all[i].protocol, protocol) && is_instance_of(type, all[i].name, all[i].length);
    }

    registry_leave();
    return found;
}

// An array, a slice or an optional made as the program runs, which conforms by
// code that is not compiled once: no table can be found, and to answer that it
// does not conform would be wrong (#6537).
SABLE_SLOW static void refuse_untemplated(const SableTypeMetadata *type, const SableProtocol *protocol) {
    if (!is_untemplated(type, protocol)) {
        return;
    }

    char message[512];
    snprintf(message, sizeof message, "'%s' conforms to '%s' by code that cannot be compiled once for every type, and the program names no '%s' to compile it for",
             type_name_of(type) == NULL ? "?" : type_name_of(type), protocol_name(protocol) == NULL ? "?" : protocol_name(protocol),
             type_name_of(type) == NULL ? "?" : type_name_of(type));
    sable_trap(message);
}

// The witness table of the type's conformance to the protocol — its own,
// or for a class a superclass's — or null: what 'e as? any Q' builds the
// existential from.
const SableWitnessTable *sable_witness_table(const SableTypeMetadata *type, const SableProtocol *protocol) {
    for (; type != NULL; type = superclass_of(type)) {
        bool conforms = false;
        for (int64_t i = 0; i < type->conformance_count; i++) {
            if (same_protocol(conformance_protocol(&type_conformances(type)[i]), protocol)) {
                if (conformance_witnesses(&type_conformances(type)[i]) != NULL) {
                    return conformance_witnesses(&type_conformances(type)[i]);
                }

                conforms = true;
            }
        }

        registry_enter();
        bool by_kind = !conforms && structural_conformance(type, protocol, false) != NULL;
        conforms = conforms || by_kind || (linked_images && given_conformance(type, protocol) != NULL);
        const SableWitnessTable *table = registered_table(type, protocol);
        if (table == NULL && type->argument_count > 0 && type_name_of(type) != NULL) {
            // An array's, as a named type's (template_table).
            bool served = conforms && (!by_kind || !__atomic_load_n(&several_images, __ATOMIC_RELAXED) || structural_conformance(type, protocol, true) != NULL);
            table = served ? template_table(type, protocol) : NULL;
            // A cast to an instance of a generic protocol asks by a name no
            // record has (SilGenCastTables.sb).
            if (table == NULL && (conforms || is_cast_name(protocol))) {
                table = registered_for_equal(type, protocol);
            }
        }

        registry_leave();
        if (table != NULL) {
            return table;
        }

        if (by_kind) {
            refuse_untemplated(type, protocol);
        }
    }

    return NULL;
}

// Whether the type conforms to the protocol, so that its requirements can be
// called: it has a record, and where that names no table and no template
// serves the type's instances, a table of the very type's own.
static bool type_conforms(const SableTypeMetadata *type, const SableProtocol *protocol) {
    const SableConformance *record = sable_type_conformance(type, protocol);
    if (record == NULL || conformance_witnesses(record) != NULL || __atomic_load_n(&untemplated.records, __ATOMIC_RELAXED) == NULL) {
        return record != NULL;
    }

    for (const SableTypeMetadata *at = type; at != NULL; at = superclass_of(at)) {
        if (at->argument_count != 0 && type_name_of(at) != NULL && is_untemplated(at, protocol)) {
            return sable_witness_table(type, protocol) != NULL;
        }
    }

    return true;
}

// Whether the object's dynamic type conforms to the protocol: 'x is P' on a class reference.
bool sable_conforms(const void *object, const SableProtocol *protocol) {
    const SableMetadata *metadata = object == NULL ? NULL : *(const SableMetadata *const *)object;
    return metadata != NULL && type_conforms(SABLE_AT(metadata->type), protocol);
}

// The header of docs/06 §6.2: metadata (null in a string literal, which never
// goes: nothing asks), the strong count, and a word of
// flags in its low byte with the unowned count above them.
typedef struct SableObject {
    const SableMetadata *type;
    uint32_t strong;
    uint32_t flags;
} SableObject;

enum {
    // Never counted, never freed: string literals live in read-only memory.
    // Its strong count is never one (SABLE_IMMORTAL_COUNT, or two in a
    // literal), so a check of uniqueness, which asks for one, finds it
    // shared without looking at this flag, and a change copies it first.
    SABLE_IMMORTAL = 1u,

    // The last strong reference has gone and the deinit has run; unowned
    // references still hold the memory.
    SABLE_DEINITED = 2u,

    // Weak references to it share an entry in the side table.
    SABLE_HAS_SIDE = 4u,

    // Made in a frame it does not outlive (docs/04 §3.7): counted as any
    // object is, its contents destroyed at the last release, never freed.
    SABLE_STACK = 8u,

    // An inline block that may hold a relative reference: one has been set
    // in it, or it came from bytes or another block. A block without one
    // changes size without walking itself for references to measure again.
    SABLE_LINKED = 16u,

    // The same bit on an array, which is never an inline block: its elements
    // are in a region's memory (arrays.c's region arrays), never freed by
    // it. Tested only where a buffer is grown, copied or let go of.
    SABLE_REGION_ELEMENTS = SABLE_LINKED,

    // Bits 5 to 8: the size class the object's memory came from (see
    // Memory, below); zero for memory from malloc.
    SABLE_CLASS_SHIFT = 5,
    SABLE_CLASS_MASK = 15u << SABLE_CLASS_SHIFT,

    // More than one thread may reach it: its counts are atomic (docs/02
    // §2.7). Set as a value crosses from one task to another — into a
    // task's closure, through an actor's call, as a task's result — on the
    // object and on everything it reaches (sable_share). An object only one
    // task can reach is counted with plain loads and stores; one task runs
    // on one thread at a time, and a task moving to another thread is
    // handed over with a release and an acquire.
    SABLE_SHARED = 1u << 9,

    // Its initializer threw: it was never made, so no deinit of its runs
    // when it goes, though the fields set so far are destroyed as ever.
    // Compiled code's class destroy functions test this bit (1024).
    SABLE_UNMADE = 1u << 10,

    // The same bit on a string, which has no initializer: a position in it is
    // remembered (strings.c's cursors), or was, to be forgotten as it goes.
    SABLE_WALKED = SABLE_UNMADE,

    // The unowned count, above the flags: 20 bits of it, and in the last bit
    // that there is more of it in a table (references.c), so that all of them
    // are zero where the object has no unowned reference. An array's buffer
    // counts its lenders in all 21 (arrays.c), with none in a table.
    SABLE_UNOWNED_SHIFT = 11,
    SABLE_UNOWNED_ONE = 1u << SABLE_UNOWNED_SHIFT,
    SABLE_UNOWNED_MANY = 1u << 30, // half of what the 20 bits hold

    // The strong count an object is given as it is made immortal: so far
    // from one that no release another thread had begun by then takes it
    // there.
    SABLE_IMMORTAL_COUNT = 1u << 30,
};

// There is more of the unowned count in a table: bit 31, which no
// enumerator has, an int.
#define SABLE_UNOWNED_SPILLED (1u << 31)

// The strong count of an object from the start of its deinit until its fields
// are destroyed: what retains and releases it meanwhile counts from here, and
// never comes to a last release. A count of zero, or from here on, is one that
// a weak or unowned reference does not raise: the object is gone, or going.
// No program has so many references to one object: they are 30 GiB.
#define SABLE_DYING_COUNT (15u << 28)

// The most references a living object is to have (docs/02 §2.1). A retain does
// not look, which would cost every one of them an instruction: a reference has
// eight bytes, so that these are 16 GiB, and what holds an object with none
// (Unmanaged) looks itself. A weak or unowned reference read past it traps.
#define SABLE_MOST_REFERENCES ((1u << 31) - 1)

// Whether a strong count is of an object that is alive, and may be retained.
static inline bool count_alive(uint32_t strong) {
    return strong - 1 < SABLE_MOST_REFERENCES;
}

// The flags, read while another thread may change the unowned count.
static inline uint32_t object_flags(const SableObject *object) {
    return __atomic_load_n(&object->flags, __ATOMIC_RELAXED);
}

// The flags, changed: atomically, as another thread may change them too.
static inline void flags_set(SableObject *object, uint32_t bits) {
    __atomic_fetch_or(&object->flags, bits, __ATOMIC_RELAXED);
}

static inline void flags_clear(SableObject *object, uint32_t bits) {
    __atomic_fetch_and(&object->flags, ~bits, __ATOMIC_RELAXED);
}

// The strong count, as a check of uniqueness reads it: the releases other
// threads made before it are seen. One is the only reference to an object
// that may be changed: an immortal object's is never one.
static inline uint32_t strong_count(const SableObject *object) {
    return __atomic_load_n(&object->strong, __ATOMIC_ACQUIRE);
}

_Noreturn void sable_trap(const char *message);

// Of a count that is not of an object alive (count_alive): traps where that is
// for too many references, and not as the object is gone, or going.
SABLE_SLOW static void count_not_too_many(uint32_t strong) {
    if (strong > SABLE_MOST_REFERENCES && strong < SABLE_DYING_COUNT) {
        sable_trap("an object has too many references");
    }
}

_Noreturn static void trap_here(const char *message);
static void sable_weak_object_died(SableObject *object);

static void track(SableObject *object, bool born);
static void walks_passed(void);
static void object_born(SableObject *object);
static void object_gone(SableObject *object);
static inline void object_gone_on(SableThread *thread, SableObject *object);
static void report_leaks(void);
static void report_frames(void);
static void report_tasks(void);
static void report_epochs(void);
static void forget_immortal_reach(void);
static void trap_hook_forget(void);
// Whether the environment asks for a check: its variable set, and neither
// empty nor '0'. The library asks through Runtime.checksShared (io.c's
// sable_system_number).
static bool check_asked(const char *variable) {
    const char *value = getenv(variable);
    return value != NULL && *value != 0 && strcmp(value, "0") != 0;
}

// Whether objects are kept in a set: for SABLE_CHECK_LEAKS, a plugin's, or a
// watch of the heap (leaks.c).
static bool tracking, checking_shared;
// Whether every object is tracked, for SABLE_CHECK_LEAKS; else only those of
// a plugin's types are, once one is loaded (plugins.c), and those made
// while a watch of the heap is open.
static bool tracking_all;
// The same, read by compiled code: a frame array with no header that holds
// counted elements (StackHeaders.findArrays) is given no room in the frame
// then, so that its first append makes it an array of the heap, which the
// heap's snapshots see holding them.
bool sable_heap_tracked;
// Whether the program is a tool whose own objects SABLE_CHECK_LEAKS and
// SABLE_STATS do not ask about (sable_runtime_tool, leaks.c).
static bool runtime_tool;

// Whether an allocation is looked at: tracked, or its bytes counted.
static bool observing;
static void check_shared(SableObject *object);

// What ARC did: the counts the benchmarks track, and what the ARC passes are
// measured by. Retains and releases count only those that touch a count —
// not null, not immortal — and only under SABLE_STATS (threads.c). The two
// are the program's to count too: compiled code retains and releases
// inline, calling here only for an object's last release
// (sable_release_last), and keeps these counts as the runtime does.
// Allocations and the objects alive are counted by each thread (threads.c).
static int64_t thread_sum(size_t offset) {
    int64_t sum = 0;
    spin_lock(&threads_lock);
    for (SableThread *thread = all_threads; thread != NULL; thread = thread->next) {
        sum += __atomic_load_n((int64_t *)((char *)thread + offset), __ATOMIC_RELAXED);
    }

    spin_unlock(&threads_lock);
    return sum;
}

// The program ended by Process.exit: what it left alive is no leak.
static bool process_exiting;
static int exiting_status; // what it is to end with

// The status a program that leaks under SABLE_CHECK_LEAKS ends with, where
// it is above 0 (sable_leaks_exit_status, leaks.c): a test's process, which
// fails for what its test left alive. Below 0, the program is to leak, and
// ends with the negation where it leaves nothing alive: a test that leaks
// by design ('@test(leaks:)'), which fails where it does not.
static int leaks_exit_status;

// A process that runs tests has run its last (sable_test_over): once its
// tasks have ended main returns, with this status.
static bool test_over;
static int test_over_status;

static int64_t live_object_count(void) {
    return thread_sum(offsetof(SableThread, allocations)) - thread_sum(offsetof(SableThread, gone_objects));
}

// What a library does as the process exits — destroy its globals — given by
// its start-up (LlvmEmitter's LibraryLifetime). Run here, before the report,
// rather than as destructors of their own: the order of one image's
// destructors is the linker's, and the report must come after them.
// A plugin's (plugins.c) are its image's, run as it is unloaded instead.
static struct {
    void (*hook)(void);
    int64_t image;
} exit_hooks[PLUGIN_IMAGES + 8];
static int exit_hook_count;

void sable_runtime_at_exit(void (*hook)(void)) {
    if (exit_hook_count < (int)(sizeof exit_hooks / sizeof exit_hooks[0])) {
        exit_hooks[exit_hook_count].hook = hook;
        exit_hooks[exit_hook_count].image = registering_image;
        exit_hook_count++;
    }
}

// An image's exit hooks run, latest first, and forgotten.
static void run_image_exit_hooks(int64_t image) {
    for (int i = exit_hook_count - 1; i >= 0; i--) {
        if (exit_hooks[i].image == image) {
            void (*hook)(void) = exit_hooks[i].hook;
            memmove(&exit_hooks[i], &exit_hooks[i + 1], (size_t)(exit_hook_count - i - 1) * sizeof exit_hooks[0]);
            exit_hook_count--;
            hook();
        }
    }
}

// The small blocks' slabs (memory.c): how many are held now and were at
// most, and how many were given back to the system.
static int64_t slabs_held, slabs_most, slabs_returned;

// Writes the counts of a coverage build (coverage.c, after this file).
static void coverage_write(void);
// And a profiled one's (profile.c).
static void profile_write(void);

// Says that standard output lost what was written to it, and ends the
// program so (io.c, after this file); returns where it did not.
static void output_finish(void);

// With SABLE_CHECK_LEAKS set (not '0'), a program that ends with objects still alive
// says how many: tests run every program this way. With SABLE_STATS set, it
// says what ARC did. Run as the program exits (platform.h).
SABLE_AT_EXIT(sable_report) {
    // Not as 'Process.exit' ends it: no deinit runs then, and the threads that
    // are running still, which a return of main waits for, use the globals.
    if (!__atomic_load_n(&process_exiting, __ATOMIC_ACQUIRE)) {
        run_global_deinits();
        while (exit_hook_count > 0) {
            exit_hooks[--exit_hook_count].hook();
        }
    }

    // After the globals' deinits, which run measured code too (#776).
    coverage_write();
    profile_write();

    trap_hook_forget();
    forget_immortal_reach();

    int64_t live_objects = live_object_count();
    bool leaked = live_objects != 0 && !process_exiting && tracking_all;
    if (leaked) {
        fflush(stdout);
        fprintf(stderr, "sable: %lld object(s) leaked\n", (long long)live_objects);
        report_leaks();
    }

    if (!runtime_tool && getenv("SABLE_STATS") != NULL) {
        fflush(stdout);
        fprintf(stderr, "sable: allocations %lld, retains %lld, releases %lld\n",
            (long long)thread_sum(offsetof(SableThread, allocations)), (long long)sable_retains, (long long)sable_releases);
        fprintf(stderr, "sable: slabs %lld held, %lld at most, %lld given back\n",
            (long long)__atomic_load_n(&slabs_held, __ATOMIC_RELAXED), (long long)__atomic_load_n(&slabs_most, __ATOMIC_RELAXED),
            (long long)__atomic_load_n(&slabs_returned, __ATOMIC_RELAXED));
        fprintf(stderr, "sable: type records passed over %lld\n", (long long)__atomic_load_n(&records_passed, __ATOMIC_RELAXED));
        report_tasks();
        report_frames();
        report_epochs();
        fprintf(stderr, "sable: peak memory %lld KiB\n", (long long)(peak_memory() / 1024));
    }

    if (!leaked && leaks_exit_status < 0 && tracking_all && !process_exiting) {
        fflush(stdout);
        fprintf(stderr, "sable: no object leaked, but the test is marked as one that leaks ('@test(leaks:)'): take the mark off\n");
        fflush(stderr);
        stop_at_once(-leaks_exit_status);
    }

    // As the program exits: with nothing more done, as it was to be.
    if (leaked && leaks_exit_status > 0) {
        fflush(stdout);
        fflush(stderr);
        stop_at_once(leaks_exit_status);
    }

    output_finish();
}

#ifdef _WIN32
// A test's process has done all that is done as a program exits: what is left
// is the system's end of it, which ends the other threads and then runs the
// destructors of the libraries the test loaded. One that waits there for a
// thread, or for a lock an ended thread held, would keep the process until the
// test's time is up, and fail a test that has passed (#6618). None is run.
//
// Only where the status is known: a library's code that calls 'exit' while the
// tests run ends the process as it does any other.
static void end_tested(void) {
    if (process_exiting ? leaks_exit_status != 0 : test_over) {
        fflush(NULL);
        stop_at_once(process_exiting ? exiting_status : test_over_status);
    }
}

// What is given to 'atexit' first is run last: by the first of the program's
// constructors.
__attribute__((constructor(101))) static void end_tested_at_exit(void) {
    atexit(end_tested);
}
#endif
