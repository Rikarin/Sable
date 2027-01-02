# 6. Runtime, Reflection, and the Framework

## 6.1 Runtime size and shape

The runtime is written in C (freestanding-capable, no libc dependency beyond
what the platform layer provides) and is statically linked. Target: **under
200 KB** for the full runtime, under 40 KB for the minimal profile.

```
Sable.Runtime/
├── alloc.c         size-class allocator (mimalloc-derived)
├── refcount.c      retain/release, weak side table, deinit dispatch
├── metadata.c      type metadata records, generic metadata cache
├── conformance.c   protocol conformance registry and lookup
├── existential.c   boxing, dynamic casts
├── region.c        bump allocators, reservation, reset
├── error.c         typed error propagation ABI
├── task.c          executors, task allocation, continuations
├── actor.c         serial executors, actor mailboxes
├── reflect.c       the reflection API's native half
├── backtrace.c     symbolication
├── platform/       darwin.c linux.c windows.c wasi.c
└── browser/        sable.mjs: the page's side of a module built for the browser
```

That tree is the shape aimed at; the runtime as built is `runtime/`, one
translation unit (`sable_runtime.c` includes its parts in a fixed order), and
its profiles are made of the parts it has. WebAssembly's platform layer is
WASI's (`platform_wasi.c`), for wasmtime and for the browser alike: a page
answers WASI's imports with `runtime/browser/sable.mjs`, the one part of the
runtime that is not C, written beside every module built for it (docs/05
§5.2.16, and "Calling JavaScript" below).

| Profile | Contents |
|---|---|
| `minimal` | the core: the platform layer, objects, memory, references and regions, exclusivity, traps, numbers, strings, hashing, random numbers, arrays, metadata, inline layout, the leak check, the standard streams, arguments and the environment (`io.c`) |
| `standard` | + the executor and threads (frames, tasks, the watchdog, locks, threads C makes, parallel loops), the system (sockets, files, watching, processes, the terminal, IPC, the trust store, the key store, `sable repl`'s process, audio), plugins, the diagnostics endpoint and the processor's kernels (its topology, DLPack, crypto, ciphers, validation) |
| `full` | + the tools: backtraces named by the source's lines (`lines.c`), coverage, call profiles |

**Choosing one.** `--runtime minimal|standard|full` (`sable build` and
`run`, for a file or a package), or `targetSettings: [.target("wasm32-wasi", runtime: .minimal)]` in
`package.sb`; the flag wins. Without either, the full runtime, compiled as it
always was: every existing program and test links what it did.
`--profile-generate` needs the full runtime. `minimal` plus
`--deny-reflection` is the embedded story.

**The split.** The profile is the C compiler's `SABLE_RUNTIME_PROFILE`
(1, 2 or 3), which decides the parts `sable_runtime.c` includes; what the
core calls of a part left out — sharing, the globals' registration, draining
the tasks as `main` ends, the platform layer's reports to watches and
signals — it gives in a few lines of its own: with one thread and no task,
nothing is shared and nothing waits. Each profile's runtime is its own
build-cache entry (the flag is in the key). What the full runtime exports
and a smaller one does not is still named by the standard library's archive
and the compiler's IR, so the build lists both runtimes' definitions,
compiled to IR for the target, and compiles a stub for each function left
out (`RuntimeProfiles.absentStubs`), archived beside the runtime: a call
traps, `'sable_process_id' is in a part of the runtime the minimal runtime
profile leaves out`. So every link of a smaller runtime succeeds where the
full one's does, and the stubs nothing reaches are left out with the rest.

**What is refused.** Under `minimal`, the program's own code is checked as
it is parsed (S3451): an `import` of a module that needs the executor,
threads or the system — `Sable.Concurrency`, `Sable.IO`, `Sable.Net`,
`Sable.Process`, `Sable.IO.Ipc`, `Sable.IO.Ports`, `Sable.Interop`,
`Sable.Crypto.X509` (`Library.beyondMinimal`), or a module importing one —
and every `async`, as async code runs on the executor. What Sable.Core
reaches of a part left out without such a use traps as it is called. No
module needs the tools, so `standard` refuses nothing.

**Sizes** (macOS arm64, `sable build <file>`, bytes of the executable and of
its `__text`; `examples/ssg` imports Sable.IO, which `minimal` refuses):

| Program | Build | `minimal` | `standard` | `full` |
|---|---|---|---|---|
| `examples/01-hello.sb` | `-O2` | 54,816 / 10,100 | 55,288 / 12,064 | 72,752 / 18,916 |
| `examples/01-hello.sb` | `-O0` | 93,504 / 29,184 | 116,416 / 56,276 | 134,120 / 65,576 |
| `examples/ssg` | `-O2` | — | 350,016 / 218,560 | 350,792 / 225,412 |
| `examples/ssg` | `-O0` | — | 664,408 / 413,168 | 681,944 / 422,468 |

The runtime's own object at `-O2`, everything it exports: `__text` 99,520
bytes minimal, 236,432 standard, 245,168 full (the minimal profile's stubs
add 48 KB of object, mostly names). A linked program takes only what it
reaches (`-dead_strip`, `--gc-sections`, `/OPT:REF`), so the profile matters
most where nothing is left out by the linker — a static library C links,
which takes the runtime's object whole — and in what start-up and a trap
reach: a backtrace's line table reader is most of what `full` adds to a
small program.

**Code alignment** (#887). A build for speed (`-O2`, `-O3`;
`NativeBuild.alignsCode`) starts every function on a multiple of 16 bytes
and every loop's header on a multiple of 32, as GCC does at `-O2` and
clang's `-falign-functions`/`-falign-loops` ask. A processor fetches, decodes
and caches a loop's instructions by 32- and 64-byte windows, so the same
loop at another offset in them runs at another speed: when a function added
before it moved `sequence-reader`'s timed closure from 0 to 16 mod 64 in
the linked program, its code byte for byte the same, it ran 1.2× slower.
Aligned, a loop's header is where its code puts it whatever lands before
its function. The function's alignment is in the IR (`align=16` in the
group of attributes every function is given, `levelAttributes`), so it
reaches the bitcode a link optimizes; AArch64's LLVM aligns functions to 4
bytes otherwise, x86-64's to 16 already. The loops' is LLVM's target option,
which bitcode does not carry: clang's `-falign-loops=32` where a unit or the
runtime is compiled, and `-mllvm -align-loops=32` given to the linker
(`/mllvm:` to lld-link) where the link optimizes the program — clang passes
neither its `-falign-loops` nor anything like it to the link. LLVM aligns
every loop's header so, not only the innermost; its one option for those
alone is x86's (`-x86-experimental-pref-innermost-loop-alignment`), and
none reaches AArch64's. No loop is aligned for Windows on ARM
(`NativeBuild.alignsLoops`): LLVM writes a function's length in its unwind
information before the padding in it is laid out, and ends the process where
there is any (#1110). `-Os`, `-Oz`, `-O1` and `-O0` align nothing more
than LLVM does. Measured on Windows x86-64 (`.text` of the linked
harness): 32 bytes add 2.0–2.4% to `sequence-reader`, `time-zone`,
`frozen-int`, `map-int`, `regex`, `json-read` and `sort`, and 1.0% to the
compiler's own (46.3 MB; 0.7% of its file); 64 bytes would add 6–7%, and
the innermost loops alone at 32 bytes 1.3–1.5%. So a loop's header may still
be at 0 or at 32 of a 64-byte line, as what lies before its function has it,
and the loop take a line more (#1153): `tools/bench/compare.py --base` says
`placement` where a benchmark's time moved and its instructions and counts
did not (benchmarks/README.md). To hold it still, functions with a loop would
start on multiples of 64, for 1.25% more code.

## 6.2 Object header and metadata

```c
typedef struct {
    const TypeMetadata *type;   // 8 bytes
    uint32_t            strong; // 8..12
    uint32_t            weak_and_flags;  // 12..16
} SableObjectHeader;            // 16 bytes

typedef struct {
    MetadataKind  kind;          // class | struct | union | existential | ...
    uint32_t      size, stride, align_mask;
    const char   *mangled_name;
    const ValueWitnessTable *vwt;     // copy, destroy, move, ...
    const FieldDescriptor   *fields;  // always present (static reflection)
    uint32_t      num_fields;
    const ConformanceRecord *conformances;
    const FullTypeInfo      *full;    // non-null only for @reflectable
    // class-only: superclass, vtable
} TypeMetadata;
```

As implemented so far (`runtime/objects.c`), the metadata of a
counted object is smaller: the destroy function, the name, an array's
element size, copier and destroyer (a class keeps its superclass there),
the instance's size and alignment, and a visitor that hands each strong
reference the object holds — a class's fields, an array's elements, through
optionals, structs, unions and closure contexts, but not weak or unowned
references — to `sable_heap_visit`. A class's vtable follows. The visitor is
what the leak check walks (docs/02 §2.2): with `SABLE_CHECK_LEAKS` set every
live object is kept in a set, and a program that ends with objects alive
lists them by type and prints the reference cycles among them, each as the
types along it, each step naming the field that holds the next object
(`Test.Pet.toy -> Test.Toy.pet -> Test.Pet`).

**An array** (`SableArray`, `runtime/arrays.c`) is one pointer to a header, and
the header points to the elements:

```c
typedef struct {
    SableObject header;     // 16 bytes
    int64_t     count;      // 16..24
    int64_t     capacity;   // 24..32
    char       *elements;   // 32..40, a block of its own; wasm32's is 32..36
} SableArray;
```

The elements are apart so that an array grows in place, with no reference to
it changed, and so that a slice or a file's mapping can stand where they
would. The header is made in the size class of just its 40 bytes, whose
blocks are aligned to 8 and not to 16, as nothing in a header needs more
(`array_alloc`, #1251). In the frame, with its elements
after it, it is given 48, so that they are 16-aligned. The elements have a
block of a size class of the allocator too, so an array of 32 bytes is 40 + 32
= 72 bytes, where .NET's, whose length and elements follow its header in one
block, is 56. The compiler (`RuntimeRecord.arrayHeader`) reads and writes the
header's fields inline, so the layout is part of what it and the runtime agree
on.

**Strings.** A string is one block: its header, how many bytes and how many
scalars it has, and its UTF-8 bytes (`SableString`, `runtime/strings.c`). It
is a value, and a slot that holds one may be added to: `text += piece` (the
builtin `string_append`) writes the piece after the text's bytes where the
slot's is the only reference to the string and its block has room, and
otherwise moves the text to a block that has. There is no capacity in the
string. A block of a size class has the class's size; a text past 1 KB that
nothing else refers to moves to a block of a power of two bytes, or of half as
much again as one, and is marked (`STRING_GROWN`), so its room is known from
its length. So a loop of `+=` copies each byte a bounded number of times, and
takes time in proportion to what it adds (#1655). A text that is shared, or a
literal, is copied to a block of just its size, as `+` makes one. What `a + b`
or an interpolation adds is added a piece at a time, with no string of it made
first. The pieces are evaluated before the text is read, as an `inout`
argument is reached once the others are evaluated: where `f()` itself changes
`text`, `text += f()` adds to what `f` left.

**Immortal objects.** An object with the immortal flag (bit 0 of the flags)
is never counted: `sable_retain`, `sable_release` and compiled code's inline
forms of them leave it alone, and it is never released. Its count is never
one: two in a literal, 2^30 in an object made immortal as the program runs.
So every check of uniqueness, which asks for a count of one, finds it shared
with no test of the flag: `isUnique` is false for it, and a copy of an
immortal array, dictionary or set that is changed is copied first. String literals are made so, in read-only memory. So is every
object an `@immortal static let` holds (SYNTAX.md §20): once the global's
initial value is stored, `sable_make_immortal` is given each strong
reference the value holds — through structs, tuples, unions and closure
contexts, as the visitor finds them — and sets the flag, and the global is
not destroyed as the program ends. Only those objects become immortal; what
they hold is counted as before, so an object an immortal one lets go of is
released as any other is. Every thread can reach them, as it reaches a
global, but the walk that shares (tasks.c) stops at an immortal object:
what each holds is shared on its own, by the walk from `immortals` as the
first thread but the main one starts, or as the object is made immortal
after that. The leak check's rule: an immortal object is not
a live object, and neither is any object reachable from an immortal one
through strong references when the program ends — the check walks from the
immortal objects with the same visitors before it counts what is left, so
what remains is reported as before. The interpreter keeps the same rule.

A class's metadata has one more field before its vtable (which is field 9):
its type's metadata, `SableTypeMetadata`, which arrays and the runtime's own
objects leave null. Every other type has one too — a struct, an enum, a
union, an optional, a tuple, a function, an array, a slice, an existential,
a scalar, a string, a metatype — written by the compiler for the types a
program asks about (`T.self`, a `Type`, the SIL instruction
`metadata $T`), the classes it makes, the types its existentials box, and
what those reach. Both formats only grow, at the end of each record.

```c
typedef struct { uintptr_t bits; } SableRef;                      // a pointer to data: see below
typedef struct { SableRef name; SableRef type_name; int64_t offset;
                 int64_t kind;                                    // 0 data, 1 strong, 2 aggregate, 3 weak/unowned
                 SableRef type; } SableField;                     // null unless SABLE_TYPE_FIELD_TYPES
typedef struct { SableRef name; } SableProtocol;                  // "Module.Protocol"
typedef struct { SableRef protocol;
                 SableRef witnesses; } SableConformance;
typedef struct {                                                  // a value's copy, move and destruction in memory
    void (*initialize_with_copy)(void *dest, void *src, const SableTypeMetadata *);
    void (*initialize_with_take)(void *dest, void *src, const SableTypeMetadata *);
    void (*assign_with_copy)(void *dest, void *src, const SableTypeMetadata *);
    void (*assign_with_take)(void *dest, void *src, const SableTypeMetadata *);
    void (*destroy)(void *value, const SableTypeMetadata *);
    void (*visit)(void *value, const SableTypeMetadata *);       // each strong reference, to sable_heap_visit
} SableValueWitnesses;
typedef struct SableTypeMetadata {
    int64_t kind;                                                 // SABLE_KIND_*: 1 class, 2 struct, 3 enum, 4 union, ...
    int64_t field_count; SableRef fields;                         // a class's always; others' with SABLE_TYPE_FIELDS
    int64_t conformance_count; SableRef conformances;
    SableRef name;                                                // 'Zoo.Animal?', 'Sable.Collections.Deque<String>'
    int64_t size, alignment, stride, flags;                       // SABLE_TYPE_TRIVIAL, _NONCOPYABLE, _HAS_DEINIT, ...
    const SableValueWitnesses *witnesses;
    int64_t argument_count;
    SableRef arguments;                                           // SableRef[]: type arguments; an optional's, array's, tuple's parts
    SableRef object;                                              // a class's object metadata: vtable, superclass
    SableRef entry;                                               // in a program of units: what registers it (docs/05 §5.2)
} SableTypeMetadata;
```

**Relative pointers** (#300). A record's pointer to data — a type's name,
fields, conformance records, type arguments and object metadata; a field's
name, type name and type; a protocol descriptor's name; a conformance
record's protocol and table; a witness table's protocol, associated types,
associated conformances and bases; a shape's (below) part names, name,
conformances, payload labels and vtable, a shape conformance's protocol and
requirements, and a requirement's protocol; the structural list's protocol
and requirements — is a `SableRef`. On macOS and Linux
(Mach-O and ELF, 64-bit) it holds the distance from the field itself to
what it points at, 0 for null: the compiler writes it as `sub (ptrtoint
@target, ptrtoint <the field>)`, which the static linker resolves, so the
loader fixes nothing up and a record holding only such pointers is
read-only data (`__TEXT,__const`, `.rodata`); the runtime makes its own
records' the same way (`sable_set_ref`), whatever the distance, and a shape
of its own (a structural union's, a box's) as it first needs it. On Windows,
whose COFF relocates such a difference only within a section, and on WASI,
which has no load-time fixups to save, it holds the address. It is read with
`sable_ref`, and a record holding one is never copied as it is. Pointers to
code — the requirements of a witness table, a vtable, value witnesses,
destroy and visit functions — and a type's value-witness table are
addresses in a program that is one file, so a call through one is a load and
a jump; so are a vtable's slots in a shape, a shape's superclass accessor,
templates' accessors and what an image registers of a type. In a program on
shared libraries (docs/05 §5.4), and in those, all of them are distances as
well, in the same words (#6587): a library has the tables of every type a
program might ask about, and the loader would write to each page of them in
every process. The runtime, compiled once for both, reads one with `SABLE_AT`,
by a constant (`linked_images`) that is false, and folded away, in a program
of one file; the compiler makes its own tables and the runtime's so
(`LlvmNative.placing`, `placeTables`). Compiled code adds the distance to where
it read it, one more addition a call, and asks nothing else: a function of
another image, which no distance reaches, is reached through one of the table's
own image that jumps to it (`sable.through.<name>`).

- **Layout**: size, alignment and stride as the value is stored —
  natively LLVM's own numbers for the type the code uses, in the
  interpreter `TypeLayout`'s (compiler/src/SIL/TypeLayout.sb), which the code
  generator lays values out by; a test holds the two to agree for every kind.
  A class's are a reference's; its instance's are its object metadata's.
- **Value witnesses**: copy, take (a move: every Sable value moves by its
  bits), assign with copy or take, destroy, and visit, each on memory and
  given the metadata — what generic code compiled once for every type will
  call (#297). A trivial type shares the runtime's `sable_bits_witnesses`
  and a single counted reference (a class, a string, an array, an optional
  reference) `sable_reference_witnesses`; any other type has a table of its
  own, `@"sable.vwt.T"`, whose copy, destroy and visit wrap the value witness
  functions compiled code already calls directly, with the runtime's take
  and assignments. A move-only type's copy witnesses are null.
- **Field descriptors**: a struct's or class's stored fields — a class's
  superclass's first, at the same offsets from the start of the object — a
  tuple's elements, an enum's or union's cases with where their payload is;
  each with its name, its type's name as Sable writes it, its offset, what it
  holds, and its type's metadata. A class's are always there, without the
  field types: the leak report names fields by them. Everything else's, and
  the field types, are emitted only in a program that reads them
  (`Type.fieldCount` and the like; `SilModule.fieldDescriptors`),
  the switch code compiled once for every type will also turn on where it
  reads a generic type's field offsets. A program that never asks pays for none.
- **Type arguments**: a generic type's instance lists its arguments'
  metadata — what metadata made at run time is cached by (#297 stage 6):
  an instance code compiled once makes for a type known only at run time
  is made then, once, and equal to the one emitted statically for the same
  arguments.
- **Linkage**: every record is `linkonce_odr hidden` (in a COMDAT on
  Windows) when the program is built in units, as a box's class is, so the
  static linker keeps one of each and its address is the type's identity —
  `Type`'s `==` is a pointer comparison — and the loader binds nothing to it
  (docs/05 §5.4, "Symbols"). A Sable shared library and the program that loads it
  each have their own records, so `sable_metadata_equal` falls back to the
  kind, the size and the name, and `sable_metadata_hash` hashes the name
  (FNV-1a), which the interpreter computes alike.
- **Conformance records**: one per protocol the type declares — where it is
  declared, in an extension that holds for every instance, and every
  protocol those refine — by a protocol descriptor, `@"sable.protocol.M.P"`,
  which each unit makes and the linker keeps one of. A superclass's
  conformances are in the superclass's records; a class has its own too of
  those to a protocol with a static requirement or an initializer, or one that
  gives a `Self`, whose witnesses are of the class they are made for.
- **The registry** is the records themselves, found from a value's
  metadata, with nothing built as the program starts (but the tables of a program built in units, below):
  `sable_type_conformance(type, protocol)` returns the record of the type's
  (or a superclass's) conformance, or null, and `sable_conformance` the same
  from an object's metadata; `sable_conforms(object, protocol)` answers
  `x is P`. A protocol is matched by its descriptor's address or, across
  images (a Sable shared library and the program), by its name. Compiled
  code asks it for `animal is Named` (and `is (A & B)`, each part) on any
  object: the builtin `class_conforms:M.Named`, a call of `sable_conforms`
  with the descriptor.
- **`--deny-reflection`** (`sable build`/`run`/`check`, for a file or a package; or
  `targetSettings: [.target("<triple>", reflection: false)]` in `package.sb`):
  the field descriptors carry no names, and `Mirror`, `TypeInfo` and the `Reflect` questions are refused
  (S3450). Printing values is not reflection and still works, and so do
  `Reflect.kind` and `Type.kind`. A type's metadata keeps its name: a trap
  message has it anyway.

`Type` (lib/Sable.Core/Type.sb) is a type as a value of the language, the
existential metatype (SYNTAX.md "Metatypes"): a pointer at the type's
metadata. `T.self` is one — `metadata $T`, a constant, as each instance of
generic code is compiled for its types — and every `T.Type` lowers to the
same pointer, so it converts to a `Type` as it is. The metadata of `T.Type`
itself, which a box of a `T.self` and an instance of generic code for it have,
is of kind `Metatype` with `T` as its one argument, and `Type`'s has none
(`SilGen.describedMetatype`): a cast of a box to a metatype compares the type
the box holds, and not the box's class, as a `Type` given holds any.
`type(of: x)` reads a
value's dynamic type: an object's own class from its header (its object
metadata's `type`, the builtin `object_metadata`), what an existential's box
holds (`sable_box_dynamic_type`, which an `any Error`'s object answers too,
its class having the error's type as its argument, and which looks in an
`any Error` the box holds), and any other value's
static type, a constant. A `Type` has its metadata's `kind`, `name`, `size`,
`alignment`, `stride`, fields and type arguments, and its value witnesses
applied to a value (`copy`, `move`, `assign`, `destroyCopy`), as code that
knows a type only by its metadata applies them; it is Equatable, Hashable
and Formattable (its name). `t.isInstance(x)` and `t.isSubtype(of: u)` test
against a type known only at run time (`sable_metadata_is_subtype`): the
same type, a superclass by the chain `superclass_of` walks, what an optional
wraps, or each protocol an existential's metadata names — read from its name,
`any M.A & M.B`, as protocols are known by name across images — by
`sable_type_conformance`, or, of an instance of a generic one, by the
existential's teller (below).
`x is T`, `as? T` and a pattern of a type compare the class of the object,
or of the box a value type is in, by address (the builtin `class_is:M.T`),
which within one image is the type. Only once another image has been loaded
(a plugin, a patch, a session's entry) does a test that no address answered
go on to ask by name (`sable_class_is`): the class of that name, the value in
the box laid out alike, is the type (#1776).
The interpreter models the same records (compiler/src/SIL/TypeMetadata.sb), so
a program interpreted answers as the native one does.

The runtime's profiles are §6.1's. The allocator's size classes reach 1 KB:
an object's are each multiple of eight from 24 to 64 bytes and then steps of
at most half again (the blocks of 24, 40 and 56 bytes are aligned to 8, the
rest to 16: an object with a field aligned to 16 is a multiple of 16 bytes,
and compiled code takes an object to be aligned as its fields need and no
more, #1669), an array's elements have those that are multiples of 16 and the
classes between them too (from 16 bytes, steps of at most a quarter above
64), an array grown by appending starting at 32 bytes; each class has 64 KiB slabs of its own, mapped from the system aligned to
their size, which count the blocks they have out. A slab whose count reaches
zero is kept as a spare for any class, up to 128 of them (`SPARE_SLABS`,
8 MiB), and unmapped past that: of the memory a program once held in small
objects, all but 8 MiB goes back to the system. Each thread allocates from and
frees to free blocks of its own without a lock, as many as it has lately needed
of a class up to 64 KiB, and takes more from a slab it owns, which no other
thread takes blocks from, so that objects of different threads share no
cache line; a block freed on another thread goes back to its slab under the
class's lock, held for a few instructions a slab, and a thread lets go of
what it holds as it ends or runs out of work (#1250). `SABLE_STATS` reports
the slabs held, the most held, and those given back. The compiler warns (S3460) of classes
that hold one another strongly: the type-level strong-reference graph's
cycles through two or more classes, broken by a `weak` or `unowned` field.

An existential, `any P`, is its box — an object of a class for the value's
type, `any$box$of$T`, each a subclass of one root class, whose metadata has
T as its one type argument — then T's metadata, then a pointer to T's
witness table for each of its protocols, one for `any P` and one per part
of `any A & B` (#299, Swift's layout):

```
any P  =  [ box* | metadata* | witnessTable_P* ]      (+ one table pointer per extra protocol)
             └─> heap object any$box$of$T { header, value: T }
```

T is the type its metadata is of, not what it is lowered to: a `@flags` enum's
value is its integer, but its box is `any$box$of$` the enum (`FlagsType`), as
is that of an array, an optional, a tuple, a union or a generic type of one, so that it is written out,
asked and cast as the enum and never as an `Int` (#1652).

Its size does not grow with the protocol: three words for `any P`, four
for `any A & B`. Copying an existential shares the box. A call through it
**opens** it: the value's address in the box (just past the header,
aligned as its metadata says: `box_project`), the entry for the
requirement loaded from the table (`witness_generic:i`), and the call
given the address, the arguments and the metadata — the same entry, in the
same convention, that unspecialized generic code calls. A requirement that
changes the value (a setter, a mutating method) is given its address after
the box is made the existential's own (`box_project_unique`,
`sable_box_unique`): when another existential shares the box, a new box of
the same class with a copy of the value, made by its value witnesses,
takes its place. A call is two dependent loads — the table, then the
entry — where the slots of the old layout were one; an existential built
where its type is known holds constant tables, so a call through it in the
same function is a direct call of the witness (Simplify's
`directWitnesses`), which LLVM can inline, and a witness inlined reads the
value from the box's field (`foldBoxProjections`).

A member of an extension of the protocol, which is no requirement, has no
entry: a call of it on an existential opens the existential as a type known
only by its metadata — its value where the box holds it, its tables those
the existential holds — and calls the member compiled once, as on a type
parameter's value (SE-0352). So does a requirement whose result (or a
get-only property whose type) is `Self` or one of the protocol's associated
types: the entry writes the result to a buffer its metadata sizes
(`opaque_alloc`) — an associated type's metadata read from the table
(`witness_associated:i`) — and the value is boxed again by its type's boxer,
as the existential of `Self` or of the protocols the associated type is
constrained to (SYNTAX.md "Opening an existential"). An async requirement's
entry is an async function in the same convention, awaited as any async
call; one is not made yet for an async requirement that takes or gives a
value of `Self` or an associated type other than `self`, since a suspension
would have to keep the caller's storage. A witness is referenced from its
table, so AsyncLowering keeps it async even where it never suspends.

So does a call of generic code given existentials for its type
parameters, each of which one parameter takes as itself and nothing else of
its signature names but its result: `twice(e)` for `fn twice<T: P>(_ x:
T)`, and `pair(a, b)` for `fn pair<A: P, B: Q>(_ a: A, _ b: B)` with both,
run the callee compiled once with each value's address, metadata and
tables, so requirements that mention `Self` or an associated type
(`x.same(x)`) are callable on it; a result of one of them is boxed again by
the type's boxer. A type parameter two parameters name, or one named in a
`T?`, a `T[]` or another type made of it, in an `inout`, in a result or an
error other than as itself, or in a `where` clause, is not opened. A
specialized build compiles such callees once from the first call that needs
them, as a call that opens a Type does.

**Witness tables.** Each conformance a program needs — a type put in an
existential, a type conforming to a protocol cast to, a type unspecialized
code is given — has one witness table, `SableWitnessTable`, which T's
metadata's conformance record for P points at: T's associated types'
metadata and what each must conform to (by index and protocol, found in
the registry from that metadata), the conformer's tables of the protocols
P refines directly, in the order it names them (`bases`), and then,
inline, one entry per requirement P itself declares.

```c
typedef struct { SableRef protocol;
                 int64_t associated_type_count; SableRef associated_types;     // SableRef[]
                 int64_t associated_conformance_count;
                 SableRef associated_conformances;
                 int64_t base_count; SableRef bases;                          // SableRef[]
                 int64_t requirement_count; void *const requirements[]; } SableWitnessTable;
```

The entries are every method, operator, property getter and setter and
subscript P itself declares, in declaration order, in one calling
convention — the one unspecialized code calls them in, and a call through
an existential too: `self` (the address of its storage, for a `mutating`
one) unless the requirement is static, its parameters (the caller's storage
for an `inout` or an `out` one, the array of its arguments for a variadic
one, and a `consuming` one handed over), the address a
result of `Self` is written to, the address an error of an associated type
is written to, and `Self`'s metadata last; a value of `Self` or of one of
its associated types (`next() -> Element?`, `index(after: Index) ->
Index`) is passed by the address of its caller's storage. A requirement
whose error is of an associated type, `throws(Failure)`, writes the error
where its caller says and throws that address: the witness of a conformer
whose `Failure` is `Never` never writes it. A requirement generic over
parameters of its own (`get(_ key: some Named)`, `find<K: Named>`) takes
each one's metadata after its parameters, as a generic function compiled
once does (a parameter `T.Type` is that metadata too), and its witness is the
conformer's member compiled once; code
compiled once calls one on an existential it holds as other code does,
opening the existential and passing the metadata it has (#813). Where the
member cannot be compiled once, the entry traps, and a value of the type
put in an existential of the protocol is an error at the type's declaration
(S7005), which shows what in the member's body is the reason. The entry of a
`rethrows` requirement throws what its closures may, and a caller that gives
it none that does takes the call to throw nothing; that of an `async get` is
awaited as an async method's is. A requirement that convention cannot pass yet
(an initializer, a `consuming` value of `Self` or of a type made of it,
async with a value of `Self` or an associated type other than `self`, or
`Self` inside another type than an optional or a tuple) has an empty entry,
and a call of it through an existential is not lowered (S7000). Each witness
(`$generic$witness$T$P$i$name`) is the requirement lowered as if its body
called itself on the conforming type, so it is met as code that knows the type
meets it: the type's member — through its vtable for a class a subclass may
override — a default, a builtin. That is the one function per requirement: the
existential-convention slots, their thunks and the thunks bridging the two
conventions of before #299 are gone, in specialized builds as in unspecialized
ones.

A type that conforms to several instances of a generic protocol has a table
for each, known by the protocol's name and the instance's arguments
(`M.Handles$of$Int`). What an extension of a generic protocol adds, used on
an existential of an instance of it, is the copy made for the existential as
`Self`: code compiled once is given no tables of generic protocols. A
requirement of the instance that gives a `Self`, a `Self?` or a `Self[]` opens
the existential, whose own table is the instance's, and boxes what it gives
with that table (#1746).

An instance of a generic protocol, `any Producer<Animal>`, holds the table
of the conformer's own instance, `Producer<Dog>`: its entries take and give
what the existential's entries are declared to, as an upcast of a class
reference (and an optional of one) is the same bits. A table is made in
full whatever needed it first, so that every unit's copy of it is the
same. Which records a type has follows from its declarations alone (a
built-in type's from Sable.Core's extensions); which tables a unit makes
depends on what its own code boxes and casts. So in a program built in
units a record's `witnesses` is null, every unit's copy of it the same as
`linkonce_odr` requires, and the runtime is handed, as the program starts,
the tables its units made for the types the linker left in it
(`sable_register_types`; docs/05 §5.2, "What a program keeps of its types"),
which the lookup consults after the records; a program compiled whole points
its records at its tables and registers nothing. A type made as the program
runs is asked about by an equal one, whose own is kept with the types it is
made of.

**Casts.** `e as? Square` asks the box's class whether it is that type's
box (or, for an object, a superclass's box, and then the object). `e as?
any Q` and `e is any Q` are registry lookups: the metadata of what the box
holds — an object's own class, which may be a subclass of the one boxed
(`sable_box_value_metadata`) — is asked for Q's witness table
(`sable_witness_table`, each part's for `any A & B`), and the existential is
the same box, shared, with that metadata and the tables. `animal as? any
Named` asks the object's own class the same, and boxes the object, as its
static class, only where it conforms: one that does not costs no allocation
(#6383). Only a cast to an instance of a generic protocol boxes it first. An instance
of a generic protocol, `any Producer<Animal>`, which a conformer to
`Producer<Dog>` may fill by variance, is cast by trying each conforming
type of the program in turn, with its own table. Where the two instances hold
their argument alike, two classes, the table is the conformer's own; where one
converts, `Cat` to `any Pet`, the table is one more of the conformer's, named
for the instance asked for, whose entries convert each argument and the result
around a call of its own member. An existential that converts so is boxed itself,
as the conformer, and what is asked of the value (a cast, a test, `type(of:)`,
an existential of another protocol) goes to the innermost box
(`sable_box_innermost`), asked only of an existential whose instance may hold
one. `any Error` put in `any
Debug` holds the tables of `any Error`'s own conformances, whose entries
call the slots of the error object's vtable.

An `any Error` is no box and tables but an object of a class made for the
error's type, so `e as? any Error`, of what a box or an `AnyObject` holds,
has the runtime make that object (`box_error`, `sable_box_error`): an error
object already is shared as it is, a type that does not conform to Error
gives none, and any other value goes to its type's eraser (below), an
object's to its own class's or the nearest above's. Only a program with
such a cast has an eraser for each of its error types; one it makes only as
it runs, `Failed<T>` in code compiled once, goes to one eraser for them all,
whose object's class is made at run time and asks the registry for the
type's table of Error (#945). `throw e` of an `any Error & P` makes the
object the same way, so the error is caught by its own type.

The object is laid out as an existential's box is, with the error's type as
its class's one argument, and is one where a box is asked (#948). `error as?
any P` is the registry lookup above, on the object, and the existential
shares it. An `any Error` in an existential, `let a: any Any = error`, is
the object in a box of its own, and a cast of `a` asks the object: each cast
function tests first for that box (SilGen.looksInErrors), in a program that
puts an `any Error` in an existential anywhere, and in every unit of one
built in units. `type(of: a)` and `a as? AnyObject` look in it in the
runtime (`sable_box_dynamic_type`, `sable_box_held`), as
`sable_existential_cast` does.

`catch let e as T` and `error as? T` compare the object's class with that of
T's errors, one comparison, where T is no class or is one that derives from
no other and no other derives from. Where others derive from T, an object of
any of them may be in the box made for its own class, so the object's class
is asked for T (`metadata_is_subtype`, #949); and a T that derives from
another may have been thrown as that one, so its object is asked where the
comparison fails (SilGen.errorIs).

**Generic code compiled once** (#297 stage 4). Every build specializes a
generic function for each set of type arguments it is used with. Where a
call opens a `Type` (stage 6, below) or a function recurses polymorphically
(#650, below), a generic function whose body uses its type parameters only
in the ways below is compiled once for every type instead, as Swift
compiles generic code, and so is what it calls with its type parameters.
(Until #651 a switch, `-generics=unspecialized`, compiled every such
function of a program once; it lost as the debug default, docs/05, and
went.) A value of a type parameter's type is
**opaque** (SIL's `@opaque(T)`): its size is known only from the metadata,
so it is held indirectly, and nothing is allocated on the heap for it.

- A parameter of a type parameter's type is the address of the caller's
  storage, borrowed for the call; a result of one is written to an address
  the caller passes, before the hidden parameters (`$*@opaque(T)`). After
  its own parameters the function takes each type parameter's metadata and
  then a witness table for each protocol one is constrained to, in that
  order.
- Inside, each value of one is a buffer of the metadata's size in the
  function's frame: one per value, made where the function starts, so that
  a loop reuses it and the frame does not grow as it runs. A local is such
  a buffer, empty (all zeros) until stored. Copying one calls the type's
  `initialize_with_copy` witness, assigning `assign_with_take`, destroying
  `destroy`; a move is a copy of its bits, as every type's take is.
- `T.self` is the metadata, `T.self == Int.self` asks `metadata_equal`,
  `type(of: x)` the metadata or an object's own class (`sable_opaque_type`).
  `x as? U` and `x as! U` from one type parameter or associated type to
  another, or to a type made of them (`U?`, `U[]`), gives what the function
  specialized for the two types gives. Where the two metadata are the same (a
  range's bound made a collection's index, `lowerBound as! C.Index`) it is
  the same value, seen as the other; where they are not, the value is boxed
  as an `any Any` is and the box asked (`existential_cast`): a subclass's
  object is its base class's, what an optional holds is asked, a value is an
  optional of itself and an existential of a protocol it conforms to, and
  any other is `none` or a trap (FunctionLowering.opaqueCast, #2203).
  A requirement is called through the table's generic entry; one of a
  protocol a given one refines, through the table's bases.
- `"\(x)"` asks the runtime for the **describer** of the type
  (`sable_opaque_describe`): a function, made for each type whose metadata
  code that knows the type hands to unspecialized code and registered as
  the image starts, that writes the value out as an interpolation in code
  that knows its type does. `"\(x:?)"` asks for its **debug describer**
  (`sable_opaque_debug_describe`), made beside it, which writes the value
  as `?` in code that knows its type does; a whole program keeps the debug
  describers only when something asks for one. A type only a pass of the
  compiler names, as `Specialize` does `(String, Int)` in a copy of code that
  boxes a `(T, Int)`, gets describers once the last pass has run, which write
  a value from its parts, `sable_describe_made` (`DescribeBoxes`, #6668); a
  box of a type without a describer is an error of the SIL verifier's.
- Where the types are known, a call passes each argument of a type
  parameter's type by address, copying nothing: a local, or a stored field
  of one, where it is, when nothing the call evaluates or passes can change
  it (no inout or out parameter, no mutating receiver, its arguments only
  literals and variables); anything else the call borrows, in a slot of its
  frame that holds it unowned (`alloc_stack [unmanaged]`, stored without a
  retain and never destroyed). It passes a slot for the result and loads it
  after, and passes the constant metadata and the table made for the type —
  by the whole program, or by the unit, whose copy is the one the linker
  keeps — referred to as the constant it is, not looked up. Where the table
  is not one the module made (a subclass inheriting a conformance), the
  registry's answer is found once where the function starts and kept for
  the next call (`sable_witness_table_cached`), as the metadata of an array
  of a type parameter's values is (`sable_array_type`).
- The SIL inliner leaves unspecialized code alone: its opaque values are
  sized by its own metadata parameters. But an optimized build (`-O2`,
  `-O3`, `-Os`) first specializes it where the types are known (#297
  stage 5, `Specialize` in compiler/src/SIL/Specialize.sb). Two kinds of
  call from code that knows the types reach it, since the lowering makes the
  instance of any other: of a requirement with type parameters of its own
  through an existential whose value is known or tested for (`GuessWitnesses`),
  and recursion with a growing type that a test of the type ends. A call passing
  constant metadata and tables calls a copy of the function made for those
  types (`M.pick$specialized$Int`), with each opaque type the type it is,
  its views of a value the value, its metadata constants, a requirement
  called through a table the conformance's witness (copied for its `Self`
  too), a value witness the type's own copy or destroy, a describer or an
  error eraser the copy of it for the type, and a result written where the
  caller said returned. Calls inside a copy are specialized as it is made;
  a closure the caller reabstracted to the generic convention is passed as
  it was made. The copies are ordinary code, which the inliner and the
  passes after it treat as any other; what cannot be copied stays generic
  and is called as before, and the generic functions nothing calls any more
  are dropped. `-Os` copies only small functions and calls in loops;
  `SABLE_SPECIALIZE_TRACE=1` says why a copy was not made.
- A build for size (`-Os`, `-Oz`) then keeps one body of a generic
  function's copies that differ only in the classes they hold references
  to (#639, `ShareLayouts` in compiler/src/SIL/ShareLayouts.sb), as .NET
  shares its reference types' code: `swapped<Dog>` and `swapped<Cat>`,
  which only copy, destroy, store, pass and return their `T`, are one
  function. Two copies share where each instruction of one is the other's
  but for those classes, and nothing in them asks which class it is: an
  object made, a field read, a method from the vtable, a cast, the
  metadata or a builtin must be the same, types and all; a call must be
  of the same function, or of copies shared already, so chains of copies
  share from their leaves. Both classes of each pair must run a deinit as
  they go or neither, and be held weakly or neither, as the passes after
  reason by a value's class. A call of a copy shared calls the one kept,
  its arguments and result seen as the other class
  (`unchecked_ref_cast [layout]`, `upcast [owned] [layout]` where it is
  taken); a copy something else names — a vtable, a table, a closure —
  stays as a call of the one kept. For now only parameters and a result
  that are classes may differ: a copy taking or returning an optional, a
  tuple or a struct of its `T` keeps its own. Copies whose code is the
  same, types and all (a generic type's static helper that does not use
  its `Value`, as `Dictionary.placeEntries`), share where that surely
  saves: a copy of twelve instructions or more, whose kind's copies that
  go save 200 instructions or more (its instructions times their
  number). Fewer, and LLVM, which inlines a function called once, would
  have inlined each copy into its caller, where the one kept, called
  twice, becomes a function of its own and its calls cost more than
  they save. At `-Os`, whose SIL inliner runs after, a copy
  it would inline is left to it: inlined, the ARC passes tidy it with its
  caller, which a call would keep from them. LLVM merges what is the same in its IR besides
  (`-fmerge-functions`), after its inliner has had it.
  `SABLE_SHARE_LAYOUTS=0` turns the pass off, and
  `SABLE_SHARE_LAYOUTS_TRACE=1` names each copy shared.

The interpreter runs the same SIL: an opaque value is held as a value of the
type it is, and copied and destroyed as the metadata the running function
was given says.

**A library's generic code compiled once** (#297 stage 7). A library's
unit records the generic functions of its files it compiled once — for its
own opened calls — each with whether it writes out a value of a type it is
given. `sable dump interface` prints the record; no build copies such code into
another unit any more (#3072), so nothing marks what may be. Until
#651 an unspecialized build compiled every generic function of the
library's files into its archive for other units to call; with the switch
gone, a unit lowers what it uses of a library's generic code, as it does
any other unit's.

A protocol extension's member is generic over `Self`: it takes `Self`'s
metadata and the protocol's table, and `self` where its caller holds it.
A `some P` parameter is an anonymous type parameter, after the named ones
(`@opaque(some1)`, `$metadata.some1`): `contains(_ pattern: some Pattern)`
takes the pattern where its caller holds it, its type's metadata and its
table for Pattern, as `contains<P: Pattern>(_ pattern: P)` would. (One
with arguments, `some Sequence<Int>`, is still specialized.) An `inout`
parameter of a type parameter's type, `using generator: inout G`, is the
address of the caller's storage, seen as `*@opaque(G)`, and a mutating
requirement changes the value there. A protocol's subscript requirement,
`self[position]` on a Collection, is read through the table as a method
of its indices is, and set as a mutating method of its indices and the new value: the table's entries hold its getter, and its setter for one `{ get set }`, in its
place among the protocol's requirements; a settable property's setter is an entry after its getter.

An array of a type parameter's values (`T[]`) is a
buffer of them, as any array is: its object metadata — the element's size,
and its copy and destroy — is made at run time from the element's type
metadata (`sable_array_metadata`), once per element type, and the
runtime's array code copies and destroys such elements through the
element's value witnesses. Such an array can be made, indexed, walked with
`for`, appended to, popped, and passed to and returned from code that knows
the type, which sees it as the array it is. Its type's own metadata, `T[]`,
is made the same way (`sable_array_type`), so that an array of one can be a
type argument: **polymorphic recursion** — `nest<T>` calling `nest([x])` —
is one function. A specialized build makes the copies the program's calls
ask for, until one would ask for a copy that is one of an endless series
(`SilGen.growsWithoutEnd`), its type built from those of three copies it is
asked for through: that call goes to the function compiled once,
its `$generic` instance, given the metadata of the type it built, made at
run time, as a call that opens a `Type` does (#650). So `type(of:)` there
says `Int[][][]`, and a parameter that holds the type parameter (`T[]`), or
a generic type's method that calls itself on `Nest<Nest<T>>`, is served
too, as is a local function (its `<T>` or its `some P` parameters), whose
code compiled once has the types around it as the instance of the function
around it that declared it has them (#831). S7003 is left for a function that cannot be compiled once at all (the
list below).

A slice of them (`T[:]`) is a view of such a buffer, laid out as any
slice is — the buffer, the start, the count — its elements where the
element's stride says. It is passed, sliced, walked, read and written
through (copying its run first when the buffer is shared, from the
array's run-time metadata), and its type's metadata, `[T:]`, is made at
run time beside the array's (`sable_slice_type`), with value witnesses
that count its buffer. So the slice extensions' members — `sort`,
`reverse`, `swapAt`, `contains`, `ArrayIterator`, the Collection
conformance — are compiled once for every element type, and a mutating
one called on an array is given the array's own slice, seen as its own.

An optional or a tuple of a type parameter's values (`T?`, `(T, Int)`,
`(T?, U)`, `T??`) is held indirectly too, as SIL's optional or tuple of an
`@opaque(T)`: its metadata is made at run time from its parts' — once per
set of parts, kept for the program's life and at each call that asks
(`sable_aggregate_type`, `sable_tuple_type`) — and lays the value out as
`TypeLayout` lays out the same type where its parts are known, so that code
that knows the type passes its own `Int?` or `(String, Bool)` where
unspecialized code takes one, and takes one back, as it is. So an optional
of an object or a string is the reference, null for none; one of a Bool or
a Char is the scalar, none one of its spare values (which the metadata of
those types says with the flags `SABLE_TYPE_NULLABLE`, `_BOOL` and
`_CHAR`); one of an enum whose tag has values to spare is the enum, none
the first of them (#851: `Outcome<Int, any Error>?` is 16 bytes, as the
union is; the enum's metadata says with `SABLE_TYPE_SPARE_TAG`, the first
spare value in the flags from bit 32, `_WIDE_TAG` for a four-byte tag, and
`T??` takes the next while any is left); any other is a tag and the
payload after it; a tuple's elements
follow one another, each aligned. Its value witnesses copy, destroy and
visit the active case's payload or each element; the runtime says what case
a value is (`sable_enum_tag`), where its payload or an element is
(`sable_enum_payload`, `sable_field_address`), and writes a case
(`sable_enum_inject`), so `none`, wrapping, `if let`, `match`, `??`, `!`,
`== none`, building a tuple, taking it apart and `let (a, b) =` all work on
one. Such a type is a type argument as an array of them is (`T?` passed as
another function's `U`), and a requirement may take or give one of Self
(`overflowingAdd(_:) -> (Self, Bool)`), written where the caller says.

A member of a generic struct or union (`Stack<T>.push`, `Outcome<T,
E>.unwrap`), of an optional's extension or of an array's is generic over the
type's type parameters, then its own: it takes their metadata and the tables
their constraints and its extension's `where T: P` ask for, as a generic
function does, and `self` as any value of a type parameter's — a struct or
union that holds one of them by value is held indirectly, laid out at run
time (`sable_aggregate_type`, from a shape the compiler writes: the kind,
the fields' or cases' names, the name, and the type arguments' count) as
`TypeLayout` lays it out. Its fields are where the metadata says
(`sable_field_address`); a struct that holds them only through a reference
(`T[]`) has the layout it has whatever `T` is, and is passed as it is. Such a
type is a type argument and a type's name as Sable writes it
(`M.Pair<String, Int>`) as one made where its arguments are known. In
an extension or a function with `where T == X` the parameter is that type.

A **generic class** is compiled once as a struct is, the
reference passed as it is; any method may change self's fields. One whose
stored fields hold its type parameters' values only behind references —
arrays and slices of them, plain generic structs that do (`[Key: Int]`),
other such classes — is laid out alike whatever its arguments
(`ConcurrentDictionary`). One with no deinit may hold them by
value too, laid out as an optional's or a tuple's fields are: its fields are
where the class's metadata says (`sable_field_address`). That metadata is
made at run time from the fields' and the type arguments' metadata
(`sable_class_type`, from the class's shape) and kept for each set of
arguments — its object metadata sized for them, with a destroy and a visitor
that go through each field's value witnesses — and its **initializers** are
compiled once with it: the allocating half makes the object from that
metadata, and is called, never made where it is called. So that an object
unspecialized code makes is of the same class as one made where its types
are known, a program with code compiled once registers each generic class's
metadata it writes as it starts (`sable_register_generic_class`), and the
runtime gives that record for those arguments: a class's metadata is its
identity to `is` and `as?`. A **deinit** is compiled once too: a program
registers, by the class's name, a function that reads the type arguments
from an object's class and calls it (`$template$deinit$…`,
`sable_register_generic_deinit`), which a class made at run time runs before
its fields go. A class
in a **hierarchy** — with a superclass, or one a program inherits a generic
method of — is not compiled once (below): its vtable holds its methods'
instances for each class's arguments. An
**operator** a generic type declares is a static member of it. A
**subscript**'s getter and setter, of a generic struct,
union or class, are compiled once as methods are (a dictionary's `d[key]` and
`d[key] = v`). A static member of a generic type that names none of its type
parameters (`Task.sleep`, `Task.isCanceled`) is generic over its own alone,
and takes none of its type's metadata.

**Associated types.** An associated type read through a type parameter —
`S.Element`, `C.Index`, `S.Iter`, `S.Iter.Element`, and inside a protocol
extension its `Self`'s, named bare (`Element`) — is opaque too
(`@opaque(S.Element)`), first read as the function's same-type requirements
and its protocols' read it (`S.Iter.Element` is `S.Element`; after `where
S.Element == Int` it is an `Int`). Its metadata is found where the function
starts, one step at a time from the type parameter it is read through: the
step's associated type in the table of the conformance that declares it —
the table the function is given (through its bases), else the registry's
for the step before's metadata. SIL keeps how on the function,
`associated("S.Element", "S", "Sable.Core.Sequence", 0, "$witnesses.S.Sequence")`,
which the code generator and the interpreter read; the body asks for the
metadata with `opaque_metadata:S.Element`. What an associated type is known
to conform to — its protocol's constraints (`Iter: Iterator`), a `where
S.Element: Equatable` — is found in the registry; code that knows the
type makes those tables when it makes the conformer's (every table of a
conformance's associated types' conformances, and a `where` clause's),
and a table's associated types' tables are kept with it. An array is a
conformer as any type is (`Int[]` as `C: Collection`): its tables are
made from its conforming extensions.

An error of a type parameter's or an associated type's type,
`throws(S.Failure)`, is written to an address the caller passes after
where a result goes, and the function throws that address. A caller that
knows the type passes a slot of it and takes the error from there; one
whose error is `Never` passes a slot never written; unspecialized code
that throws the same passes its own caller's place, and so throws on what
it is thrown untouched; its own `throw error` of that type writes the error
there. One that throws `any Error` — a `rethrows`
function, `rethrows(Failure)` among them, throws that — takes such an
error in a slot of its own and boxes it as `any Error` with the type's
**eraser** (`opaque_erase_error`, `sable_opaque_erase_error`): a function
made where the type is known, with its table of the conformance to
Error, and registered with the runtime as a describer is. So `map`,
`filter`, `reduce` over any sequence are one function each. An error of
one caught inside unspecialized code is taken from a slot of its own: a
`do` whose catches take it whole, and a `try?`; with another pattern, or
mixed with other errors, it keeps the function specialized.

**Closures.** A function type of a type parameter's values, `(T) -> U`,
`(Element, Element) -> Bool`, `(inout Value) -> Void`, takes the generic
convention: each value of a type held indirectly is the address of the
caller's storage, borrowed, and a result of one is written where the
caller says, after the parameters (`@thick (@opaque(T), *@opaque(U)) ->
()`). A `rethrows` function's closures throw `any Error`, so one copy
serves closures that throw and those that do not, as specialized. One that
throws an error of a type parameter, `() throws(E) -> T`, is given where the
error goes after where the result does, and throws that address. A
closure made where the types are known, `{ $0 * 2 }` as an `(Int) -> Int`,
is given to such code through a **reabstraction thunk** (`$reabstract$…`)
that converts: it loads each argument as the type it is, calls the
closure, kept in its context, and stores the result where it was told. A
closure made in unspecialized code, `firstIndex(where: { $0 == element })`,
is compiled with it: its code is an unspecialized function of its own
(`…$closure0$generic`), given the metadata and tables the function it is
in was given, and called by a thunk — the closure's code — that reads them
from its context, after what it captures. A value of a type held
indirectly that it captures is kept in an array of one in the context,
which sizes it at run time and destroys it through its witnesses, and is
copied into a slot of its own where the closure's code starts. Such a
closure captures by value (a `let`, a parameter, its own `self`), and may be inside
another; a `var` it shares is in a box that is an instance of a generic class,
laid out at run time as any is. One that changes a value's `self` is
given where it is, as any closure that does not escape is; a function that
gives back a closure over its type parameters gives it in the convention of
its own, which a caller that knows the types converts. An async closure's
parameter and result go as an async function's do.

A function **stored** in a field of a generic struct or class, or a
payload of a union's, is kept in the convention of the instance's types and
called directly; such a type's code is copied for each instance (the list
below). Where a struct with closures of its type parameters is laid out
at run time (`Next<T> { let run: () -> T }`, given through a witness table
or made in code compiled once), each is held in the generic convention,
the same two words: code that knows the types gives such a value as a copy
with each closure converted by a reabstraction thunk, and converts those
of one it is given back the other way (#867). Such a struct is held only
whole: not in an array, an optional, a tuple, an object or another generic
type. A value of a type parameter's type, or an existential, holds one in
its types' convention: code compiled once that gives one to a callee's type
parameter it takes bare (`hold(next)`, a requirement's own), erases it to
`any Any` (in an array of them, a field, an interpolation) or casts one
back (`as? Next<T>`) converts its closures where it is, by its metadata, with
the **reconvener** code that knows its types made and registered as boxers
are (`reconvene_known`, `reconvene_generic`, `sable_reconvene`; #883). A type
no image knows has none, and stays as it is both ways, where only code
compiled once can read it. The conversion is placed where the struct's type
is known statically to hold such closures, so no other erasure or cast asks
anything more. Erased to `any P`, the table is the template's, whose
witnesses convert Self (and a parameter or a result of Self) to the generic
convention as they begin and back as they leave; given to a callee that
changes it inout, takes a variadic list of it or gives it back, each is
converted for the call and back after; `case let n as Next<T>` converts as
`as?` does (#894). A closure inside a struct laid out at run time has
metadata of its own, made from its parts' (`sable_function_type`), so a
type no image knows is written with its real signature. A type made at
run time is named as Sable writes it, as one known is: `Box<Int[]>`,
`Int[:]`. Until #651 an unspecialized build kept one in
the generic convention of the type's own parameters, converting it at each read and
write, so that the Lazy adapters and `PriorityQueue` were compiled once.

A **requirement generic over its own parameters** (`relative<C:
Collection>(to: C)`) has an entry that takes, before `Self`'s metadata, the
metadata of each of them and the tables their constraints name; its witness
is compiled once for them. A conformer whose member cannot be has an entry
that traps, and a caller that knows the conformer calls a copy instead.

**Async functions.** An async function compiled once is split as any is
(§6.7): its start function takes the metadata and tables with its
parameters and keeps them in the frame, where its resume and drop functions
find them by name each time they run. A parameter of a type parameter's type
stays where its caller holds it — the caller's frame, which outlives the
call — and the frame keeps its address. Its slots of such a type, and such
values live across an await, are buffers after the frame's fixed part, on
the task's slab with it: the start function sizes each from the metadata
as it makes the frame, all zeros, and the field holds the buffer's address.
A value borrowed from storage is borrowed again after an await rather than
kept. A task dropped part-way destroys what its frames hold through their
metadata, as a frame of known types does. The specialization pass copies an
async function as any other where its types are known.

**Opening a Type** (#297 stage 6; SYNTAX.md "Opening a type"). A call
that gives a `Type` for a generic function's `T.Type` runs the function
compiled once, the value's metadata as `$metadata.T`. Its tables are the
registry's: `witness_table_required:M.P` asks `sable_witness_table` for
each protocol `T` must conform to, and traps with the type's and the
protocol's names (`sable_witness_table_required`, at the call) when there is
none. A result of `T` is written to a buffer its metadata sizes, all zeros
(`opaque_alloc`, `sable_opaque_alloc`), and boxed as the existential of
`T`'s protocols by the type's **boxer** (`opaque_box`,
`sable_opaque_box`): a function made where the type is known that copies
the value into the box an existential keeps one of its type in
(`any$box$of$T`, so `as? Meters` finds it), registered with the runtime as
the image starts, as describers and error erasers are; the value in the
buffer is then destroyed and the buffer freed, or, when the call throws,
only freed. An optional of `T`, or an array, is erased by a helper
compiled once for the existential (`$erase$optional$…`, `$erase$array$…`),
given `T`'s metadata, which boxes each value. The existential holds the metadata and the tables, as `as? any
Q` makes them. The registry finds only the
tables a program makes, so a call that opens a Type makes, for every type
of the program that conforms to `T`'s protocols, its table with its generic
entries, its boxer when the result is erased, and its describer when the
callee writes a value out (a value of a type made at run time, a struct, a
class, a union, an array or a tuple, the runtime writes itself, as where its
type is known, from its fields' names and their types' describers); an
instance of a generic type made at run time
has its declaration's **template** tables (compiler/src/SIL/SilGenTemplates.sb),
one per conformance for every instance, registered by the generic type's name
as the image starts (`sable_register_template`): each entry reads the type arguments from `Self`'s metadata
(`metadata_argument`), finds the tables the conformance requires of them in
the registry, and calls the witness compiled once for the generic type. They
are made for the protocols a program opens a type as or casts to, whole or
not at all: a conformance with a requirement the convention cannot pass or
whose member is not compiled once has none, and the opening traps. Where the
protocol, or one it refines, has associated types, which differ per instance,
the template has a function for each that gives its metadata from `Self`'s
(`$template$associated$…`), and the registry makes the instance a table of
its own the first time it is asked, with them asked and its bases the
instance's; one bound to an array, an optional or a tuple of type parameters
that must itself conform has no template. A value of such an instance is
boxed in a class the runtime makes for it (`sable_opaque_box`). In a program
built in units, one unit may make the instance and another open it, or
declare the type (below). An entry for a requirement generic
over parameters of its own is compiled once for those too: their metadata and
tables come among the type arguments'. A witness that asks for the conformance
itself — a requirement left to the protocol's default, whose `Self` it is —
takes it to have the template being made. One that holds a value of a type
nothing gives the metadata of has no template either.

Which conformances such an instance has, the runtime works out as it makes
its metadata, from what the generic type's shape lists: those that always
hold, and those that hold where its type arguments are what the extension
asks. A **record can ask** three things of an argument
(`SableShapeRequirement`): that it conforms to a protocol (`where T: P`), that
it is a type (`where T == Int`), and that it is the same as another (`where A
== B`); any number of them together. The template of one that names a type is
made of that instance, `Box<Int>` or `Two<B, B>`, as every instance that
conforms is one. What a record cannot ask — something of an associated type
(`where T.Item == Int`), a type made of another argument (`where A == B[]`),
a generic protocol, a class — an instance made at run time does not conform
by; one whose type arguments are known as it is compiled does, a `Box<any
R>` among them, which meets `where T: R` as an `any R` is taken for an `R`.
So it is for
what a generic protocol's extension gives (`extension P: Q where T: R`, of a
`struct G<X>: P<X>`): its members are copied for each type, so it has no
template.

**Opening and casting in a program built in units** (#953). A unit's object
is linked again where its key is the same, and its key has the types its code
names, not every one that conforms to a protocol it opens a type as or casts
to; a library's is every program's. So a unit makes the tables, templates,
boxers, describers and erasers of the types its key has alone — its own, and
those of the libraries it is compiled against (`SilUnit.sees`) — and records
what it asked about: the protocols opened and cast to, and the classes whose
boxes it writes out (`SilUnitInfo.asks`, `SilGenUnitAsks.sb`). Others make
the same for the rest (`SilUnit.asked`): each unit of the program for its own
types, of what the libraries ask; and the unit the program starts in, which
depends on every other's interface, of what the program's units ask of each
other's types, and for a library's types that the library asking does not
see. An instance of a generic type — a struct, a union, a class or an actor,
nested in another generic type or not (`SilGen.isMadeAtRunTime`) — is found by
its template, and where there is none the unit that names the instance makes
its tables, whoever asks (#1011): of a class with a superclass or that may
have a subclass, of a type not laid out at run time, and of a conformance no
record says (`where T.Item == Int`), which an instance has only where its
type arguments are known as it is compiled; and where a witness is copied
for each type, the unit that found no template for it says so to those that depend on it. An instance of a type
declared in a function's body, which no other unit can name, has the tables
of what its own unit sees that it conforms to made there. The units say which
instances they name too, and the one the program starts in makes the tables of
those whose unit was not told (#1031): it is compiled again when a unit names
another instance of such a type, and of no other. An array's or optional's
conformance that the one template of them all may not serve (`extension Int[]:
P`, or through `extension P: Q where T: R`, #1012) the unit that names the
array makes the table of. No template serves an array in place, `T[N]` or
`T[..N]`: a unit says which it boxes or gives the type of, and the one the
program starts in makes their tables of the protocols any unit asks about
(#1747), so that only a program with both reads the library's source for them.
A cast to an instance of a generic protocol, below, tries each type a
declaration names, and a library's has only the types its unit sees: for the
rest it asks the registry, where the unit the program starts in has put the
tables of the program's own (#5711). A unit of the program's own has every type
there, and is compiled again when any unit declares something else. The
instances no declaration names have tables the registry finds, which each unit
makes of those it names, for the casts in it, and the unit the program starts
in, told of both, for the rest.

**Arrays, slices and optionals** conform by their extensions, where the type
they are of does. Their metadata, made alike in every unit and as the program
runs, has no records: a module that asks the registry gives it the list
(`sable_register_structural`: the kind, the protocol, what is required of the
one argument), which a lookup of such a type consults after its records.
What an extension of arrays of others gives, `extension<E> E[][]: P` or
`extension<K, V> (K, V)[]: P`, has the pattern of the element besides (`[]`,
`(,)$0$1`; `(,)$0$0` for `(E, E)[]`), and asks what it requires of the types
that leaves open. A pattern is of arrays, slices, optionals, tuples, instances
of generic types and types known by name. The labels of a tuple are not part of
its metadata, nor of what a cast asks. Where a cast or a call that opens a type
asks for a conformance that has none, `extension<E> (() -> E)[]: P`, or whose
extension asks more of its parameters than protocols, code compiled once could
only be told no, and the build refuses it (S7005).
Their tables are templates as a generic type's are, known by the kind (`[]`,
`[:]`, `?`) or the pattern (`[][]`), and the one a program makes for a type it names is registered
for it, in a whole program as in units. A unit that casts to a protocol they
conform to makes the templates, though nothing in it opens a type: another
unit may box the array. Tuples, functions and enums conform
to nothing but what an enum declares.

A **static member of an `any P.Type`** is one of the type the value holds,
opened as `P`'s `Self` for the one use: a requirement through the registry's
table, a member of an extension of `P` compiled once.

A specialized build compiles generic code once too, from the first call
that opens a Type: such a call, and the code compiled once it reaches,
call the callee's `$generic` instance — made from the body in this unit,
since a specialized library archive has none — while code that knows its
types still calls the copies made for them. A function that only forwards to a requirement,
otherwise left specialized, is compiled once when a call opens a Type for
it; one that cannot be is S3164, with what in its body keeps it copied.

A **cast of an existential to a type only its metadata knows**, `x as? T` and
`x as! T` in code compiled once, asks the runtime (`existential_cast`,
`sable_existential_cast`) for what the box holds: one of that type, or of a
class it derives from, is copied out by its value witnesses. To an
existential it is asked of the type's **caster**: a function made, as a cast
written there is, where code that knows the existential hands its `T.Type`
to code compiled once, and registered as boxers are; or, with none, of the
registry. A cast to an instance of a generic protocol, `any Repo<Order>`,
tries each type of the program that conforms, and each generic type's
instance whose arguments that says (`Sql<Order>`, for `Sql<T>: Repo<T>`). It
then asks the registry for a table under the name of that very instance
(`M.Repo$cast$Order`), which every other instance the program names that
conforms has: a `Pair<Order, String>`, a type nested in a generic one, an
array, an optional (compiler/src/SIL/SilGenCastTables.sb, #2238). An instance
that only the running program names, made in code compiled once, has none, and
the cast gives `none`. `x is any Repo<Order>` is the same cast, asked only
whether it succeeds.

`Type.isSubtype(of:)` answers for a type what the cast answers for a value of
it. The registry finds a protocol by its name; for an instance of a generic
one, and a protocol that a file keeps to itself, the runtime asks the
existential's **teller**, a function made and registered with its caster, which
tries the same types and asks for the same tables.
A value of a type known there cast to one only its metadata knows,
`Ping(..) as! R`, is put in an `any Any` and cast the same way (#864).

**A generic type without its type arguments** is a value too: `Stack.self` is
a `GenericType` — its name, how many type arguments it takes, and a function
that makes its metadata from theirs (compiler/src/SIL/SilGenGenericTypes.sb) as
`Stack<T>.self` does in code compiled once, after asking whether each meets
its constraints: the protocols by their records, `Sendable` and `PlainData` by
a flag of the metadata, which has what a type is made of say so, and `A == B`
by the types themselves. One of an associated type, `S.Element == Int`, no
record says, so such a generic type makes none. The type arguments of a type
are its metadata's, those of
an existential of a generic protocol's instance too. An instance made so has
its conformances from the generic type's templates, tables of witnesses
compiled once. Where a witness cannot be (`SABLE_GENERICS_TRACE=1` says which
and why), there is no template, and the unit registers that instead
(`sable_register_untemplated`): the instance's record of the conformance,
which the generic type declares, is then not answered for, by `isSubtype`, by
a cast or by a constraint, rather than found to have no table once called
through (#1759). Of an array, a slice or an optional, each unit makes the
tables of those it names that a box may hold: what it boxes, or gives the
metadata of, and what such a value is made of. One that is only the type of a
local, a field or a result has none, as no cast ever meets it. The unit the
program starts in makes those of what the units not told so box; a cast of one
that has none, made as the program runs, is a trap that says so (#6537). The
standard library's unit says what its own boxes may hold too, for the unit the
program starts in (#6567).
An extension of a type with its arguments given (`Int[]`, `String?`,
`Pair<Int>`) names an instance: whoever makes, for a cast or a call that opens a
type, the tables of the types declared to conform makes that one's, whether or
not any code names the type (compiler/src/SIL/SilGenExtendedInstances.sb, #6546).

Inside such code, a type made of a type parameter as a value — `T[].self`,
`T?.self`, `(T, Int).self`, `Box<T>.self` — is its metadata made at run
time from `T`'s (`sable_array_type`, `sable_tuple_type`,
`sable_aggregate_type`), cached by its parts, so a generic type is made
for a type known only at run time. Its name is its parts' names, as the
metadata of the same type written out has it (`M.Box<M.Label>`, its
arguments qualified), and `==` holds the two to be one type.

A value of a type parameter's type becomes an existential — of the protocols
it is known to conform to, or `any Any` — in a buffer of its own that its
type's boxer boxes (`opaque_box`), or, of one that is an existential already,
as the box it holds, and of one that is a structural union (`Int | String`),
as the value it holds, its metadata and tables then asked of the box
(docs/03 §3.1); `x as? any P`, `x as? Dog` and `x is P` ask the box or the
dynamic type of what the value holds (`opaque_held_type`). So do they for an
array of any kind, a tuple, a closure, an optional or a union (`x as? U8[]`,
`x is (Int | String)`): the box is asked by the cast function an `any Any`'s
is, an optional asked for of the value whole, any other of what an optional
holds (FunctionLowering.opaqueAsked, #2207). A value of a struct, a class, a union or a
tuple made of them, laid out at run time (`Box<T>`, `(T, String)`), and an
array, a slice or an optional of them (`T[]`, `T[:]`, `T?`) is erased
the same way, its metadata made at run time and boxed as a value of the type
known is, so `as? Box<Int[]>` where the types are known finds it; for `any P`
each table is the registry's, of the conformance's template, and a type with
none, or a tuple, is erased only to `any Any` (#883). A cast to a struct, an enum, a
number or a string, `key as! String`, compares the metadata first and copies
the value out where it is (`opaque_copy_as`), boxing it only where it may
hold another's: an existential, an optional, a union. A specialized copy
keeps the side its types take, and drops the other. Raw memory's values
(`RawMemory.load`, `take`, `initialize`, so `RawPtr`, `OnceCell`, `Mutex` and
the concurrent collections) and `Runtime.share` go through the value
witnesses. `Never` given for an error's type parameter has a table with
nothing in it, as nothing is ever called through it; `Sendable` has none, and
no function takes one. A generic type made of type parameters, `Pair<T>`,
given where its conformance is required, has the conformance's template table
("Opening a Type", below), found from the metadata made for it.

A **structural union** of type parameters, `Failure | E`, is opaque as an
optional of one is: its metadata is made at run time from its members', in
the order their names have, with a member said twice once
(`sable_structural_union_type`), and a value goes in, and is asked which it
holds, by the member's metadata (`union_inject`, `union_case_metadata`,
`union_case_payload`). An **array, slice or optional** of type parameters
given where a conformance is required (`xs.map` of a `T[]`) has the
template table of the extension that conforms it ("Arrays, slices and
optionals", above); so has a structural union of errors, known by `|`, whose
entries ask which case a value holds and call the case's own.

**What is compiled for each type, and why.** These are decisions, not
gaps: a generic function that meets one is specialized for its type
arguments, and a call that opens a `Type` for it is S3164 (polymorphic
recursion through it, S7003); and
`SABLE_GENERICS_TRACE=1` says, for each, which way it went and which of
these it met (`2` also says each instance a unit makes).

- *Value parameters, and what is laid out by them*: `SIMD<T, N>`,
  `SIMDMask`, `SmallVec`, `T[=N]`. Their layout — a
  register, a frame's bytes — is what they are for; code that took it from
  metadata would be slower than the array it stands in for. A search of an
  array by vectors is among them, but every type it can be given is known
  (the SIMD scalars), so the library's archive has them all (**prepared**
  instances, `SilUnitInfo.prepared`, listed in its interface), and a program
  makes none.
- *Move-only types* (`@noncopy`): a value is never where two owners could read
  it, which the convention — the caller keeps what it passes — is made of. A
  `~Copyable` parameter does not stand in the way: `Box<T: ~Copyable>` is laid
  out and its members compiled once for the types that can be copied, which are
  all that arrive there.
- *A type with a layout or a deinit of its own rules*: a struct with a
  deinit, `@packed`, `@align`, `@inline_layout`, a union with an `indirect`
  case.
- *Generators*: the iterator is a struct of the body's own slots, laid out
  inline, and which there are differs with the type.
- *A constraint on an instance of a generic protocol* (`FromSequence<E>`,
  `Validator<V>`, `some Sequence<Int>`), and the members of a generic
  protocol: a table's entries take the protocol's arguments as they are, so
  there is one per instance.
- *A method generic over type parameters it names* (`fn get<K: Named>`):
  no subclass may override it (S3043), and its calls are made for each type.
  One generic over a `some P` of its own may be overridden: a vtable slot
  is one function, and a call through the base does not know which runs, so
  the slot holds it compiled once, as every override in it, and every call
  through the vtable — whatever types it knows — passes the argument's
  metadata and tables (#819). One that cannot be compiled once, or of a
  generic class in a hierarchy, is S7006 at the method.
- *What is written per type by the compiler*: `Mirror` and `Reflect`,
  `Error`'s description by default (`"\(self)"`: it is the type's own
  describer), and a forwarder that only calls a requirement, which is
  smaller than the call it would take.
- *A value made of type parameters written out* (`"\(xs)"` of a `T[]`), a
  `catch` that mixes a type parameter's error with others, a type test of a
  value only its metadata knows against a type made of type parameters, a
  union that mixes type parameters with known types, a local generic
  function over the type parameters around it, `@polymorphic`, and a
  requirement that takes an array or a generic type of `Self` `inout`: each
  would need a part of the runtime of its own, for what is seldom written
  and compiled once per type at no loss but that.
- *Stored functions, tasks and class hierarchies* (a generic class with a
  superclass, or one a subclass overrides a generic method of): their
  types' code is copied for each instance and specialized. Until #651 an
  unoptimized unspecialized build compiled them once too, with slot thunks
  in the vtables and one task class for every result.

Measured on the standard library as a debug build's archive: 1324 generic
functions compiled once and 119 for each type (346 and 418, with some that
have no body, before the list above was done: 99 of either are the value
generics), and a program of the core's collections — arrays, dictionaries,
searches, sorts, lazy and zipped sequences — lowers none of their code
(CompiledGenericsTests); `examples/ssg` makes no instance (six before). A specialized
build (the default) makes no describers but for a call that opens a Type
or an existential.

Field descriptors were meant to be emitted always, for every type; as built
they are a class's always and every other type's only in a program that
reads them (above), so that hello world stays its size. Reflection
(`Mirror`, `Reflect`, `TypeInfo`, below) is not read from them yet: it is
SIL the compiler writes for each type reflected on, which runs the same in
the interpreter. What it shares with the metadata is the type's name as
Sable writes it (one function, the debugger's too) and `--deny-reflection`.
`FullTypeInfo` — methods, parameter names, attribute payloads, dynamic-invoke
thunks — is emitted only for `@reflectable` types.

## 6.3 Reflection API

```sable
// Always available, on any type. Read-only. Making one writes the value out
// twice, each part and the whole: its cost is that of printing the value.
let m = Mirror(of: value)
for field in m.fields {
    print("\(field.name): \(field.typeName) = \(field.description)")
}
let x = m.field(named: "x")?.value as? Int   // each part also as itself, in an 'any Any'
let held: any Any = value
Mirror(of: held).caseName                    // of what it holds, if that is Reflectable
m.kind == .Union                             // the TypeKind that `Type.kind` gives too

// Requires @reflectable
let t = TypeInfo.of(Document.self)
for method in t.methods where method.isPublic {
    print(method.signature)                      // a superclass's first, as its fields are
}
let above = t.superclass                         // "Page", or none

// Requires @reflectable(callable): its public members, called with boxed arguments
let doc = try Document.callable("init")!.call("Untitled")
let result = try type(of: doc).callable("render")!.call(on: doc)
var boxed: any Any = doc
_ = try Document.callable("title", kind: .Setter)!.call(mutating: &boxed, "Draft")  // a public property
let slow = try Mode.callable("Slow")!.call()      // an enum's case, made in a box

// The types that ask for it and conform to a protocol — the plugin story
let plugins: Type = (any Plugin).self
for type in plugins.callableSubtypes() {
    let plugin = try type.callable("init")!.call() as! any Plugin
}

// Attribute reading
for route in t.attributes(of: Route.self) { }  // Route: a struct conforming to Attribute
let route = t.attribute(of: Route.self)?.path   // the first, its arguments as its fields
let range = t.field(named: "volume")?.attribute(of: Range.self)                 // a field's
let shown = Document.callable("title")!.attribute(of: Category.self)?.name      // a member's
```

What carries attributes is `Attributed`: a type's `TypeInfo`, a stored
field's `FieldInfo` and a member's `CallableMember` each have their
`attributeNames` as written and the program's own `attributeValues`, and
`attributes(of:)`, `attribute(of:)` and `hasAttribute(_:)` over them. A
property's getter and setter both carry the property's. The values are made
again, by each attribute's initializer, whenever they are asked for: a
`TypeInfo`'s once for the type and once for each field, a type's members'
each time they are described.

### Calling by reflection

`@reflectable(callable)` conforms a type to `Callable`, whose three
requirements the compiler writes as it writes a derived member
(compiler/src/Symbols/DerivedBodiesCallable.sb): one describes each of the
type's public initializers, methods and operators (`CallableMember`: name,
signature, parameter and result `Type`s), one calls the member of an index,
and one the members whose call waits — the async ones, an actor's and the
main actor's, its static methods, operators and initializers too, which hop as
written code does. An argument is taken out of
its box as the parameter's type, the receiver as the type's; one that is not
it is a `CallError` thrown, and what the member throws is thrown on. A
mutating method called on an `any Any` in a variable changes it.

A public instance property is two members of the same name: its getter
(`CallableKind.Getter`, `var x: Int { get }`, called on a value) and,
where its setter is public too, its setter (`.Setter`, `var x: Int { set }`,
given `newValue`), mutating for a value, not for an object. The getter of a
value's `lazy` property is mutating too: the first read makes what the value
then keeps.
`callable("x")` finds the getter and `callable("x", kind: .Setter)` the
setter. An actor's `var` is read on the actor, so its getter waits, and is
not written from outside (refused); a property isolated to the main actor
is refused both ways. Static properties are not among them.

Each case of a `@reflectable(callable)` enum is a member too
(`CallableKind.Case`, `case Slow`), with no parameters and the enum as its
result: `call()` makes the case, in a box, which a reflected setter can be
given. A case is found by name, or by index as the one
`Type.fieldName(at:)` names (a case's index is its field's). A union's
cases are not members.

What a getter gives is an `any Any`, and `Reflect` and `Mirror` of an
existential tell of what it holds, where that is a value of a `Reflectable`
type: `Reflectable.mirror()`, a requirement every such type has from its
extension, is the value's own `Mirror` (as `Mirror<any Any>`), which the
compiler asks for when a `Reflect` member is given an existential
(`Reflect.heldCaseName` and the others). Its type's name, its kind and its case
are asked of `Reflectable.mirrorOutline()`, which writes out none of its parts,
and `Mirror(of:)` takes the one mirror as it is (#3225). Any other value is the existential
as before: `.Existential`, `any Any`. Only an existential given directly is
looked into. Its description is another matter: `print`, a hole, `?` and
`Reflect.describe` of an existential, alone or a part of a value, write out
what it holds whatever its type, by the describer of the type its box holds
(`generic_describe`, as code compiled once writes a value), made for every
type boxed once a program writes an existential out (#824). A box may be
made where the type is not known: of an `AnyObject`, whose object may be of
any class the program made one of (#966), of a base class, whose subclasses
include the instances of generic ones the program names (#967), or by code
that opens a `Type` as a `T` of no protocol, of any type taken as a `Type`
(#970). In a program compiled in units no unit knows whether another does (#928): each has the
describers of all it boxes, and the build registers them, each with its
type, only where one of the units may write a value out by its describer
(docs/05 §5.2). A type of the library that keeps an array with holes
in it (`Deque`, `SlabPool`, the tree of `SortedDictionary` and `SortedSet`)
has no parts to tell of: which places hold a value only its own code knows, so
one is written by its name where it has no `debugDescription()` (#2586).

A part of any type that is `Debug` is written as its `debugDescription()`
says, `Login(user: "ann", password: <hidden>)`, wherever it is: a field, an
element, a case's payload, what an `any P` or an `any Error` holds (#2191). The
value `Reflect.describe` or `Mirror(of:)` is given is itself taken apart, which
a `debugDescription()` may ask for of its own `self`. A `String` or a `Char` is
written as its own says, quoted and escaped (#2192). Eight
objects inside one another are followed, through existentials as through
fields, and the ninth is `...`, so that a cycle through existentials ends. It
is only the description the compiler writes for a class that counts: a tree of
values is written whole, however many existentials deep, and so is whatever a
`Debug` or `Formattable` of the program's own writes, which must end by itself
(#1860).

*What it costs* (#75; Windows x64, `sable build`, a struct of two public
`var`s, an initializer and a method): 25,600 bytes as a plain type, as
`@reflectable` and as `@reflectable(callable)` that nothing calls, which
is nothing at all; 67,584 once one member is called by reflection (61,952
before properties were members: their four descriptors and thunks are the
difference). A `Mirror(of:)` of it is 46,592 bytes, 41,984 before each
part was boxed as itself.

*What an actor's description holds* (#2190): what the code that asks may
read. On the actor, all its fields, as an object's; anywhere else, only those
any thread may read, its `nonisolated` ones and each `let` of a `Sendable`
type (as it is declared), so that `"\(log)"` of an actor of one `var` and one
such `let` is `Log(id: 3)`, and of one of a `var` alone `Log()`. The others
are left out of its text, of `Mirror(of:)` and of `Reflect`'s names, types,
descriptions and values alike, which so agree with one another. An object of
a `@MainActor` class is the same, off the main actor. It is asked as the
program runs, of the task that runs (`sable_task_on_actor`): a synchronous
function that prints what it is given says more where the actor calls it. An
actor's initializer and its `deinit` run on whichever thread, not on it, and
so does its work in `Task.blocking`.

- *Opt-in, and only public members.* A type is asked for by its author, and
  what is called by name could be called by any code, so access control
  holds without knowing who asks. A type that does not ask has no
  descriptor, no thunk and nothing registered: a program in which none does
  is byte for byte what it was. `--deny-reflection` refuses it (S3450).
- *Described, and refused with a reason* (`refusal`): a member generic over
  its own parameters, one with an `inout` or variadic parameter, of an
  extension that holds only of some instances, an abstract class's
  initializer, one whose parameter or result no box holds (a move-only
  type, a view, a function), and one isolated to an actor whose parameters
  or result are not `Sendable`, which the boxes would hide. Each argument is
  given: a default value is bound at a call, where there is none.
- *Found by type.* `T.callableMembers()` where `T: Callable`, a generic
  type's instance among them; `type(of: x).callableMembers` whatever `x` is,
  from what each image registers as it starts (`sable_register_callable`:
  a type's metadata and the function that gives its members).
- *Listed by protocol.* `Type.callableSubtypes()` asks the conformance
  registry of each type registered (`sable_metadata_is_subtype`), so the
  types a program lists are those that asked to be kept: no linker flag or
  scan of every type, and a generic type, which is no one type, is not
  among them. Its witness tables for the protocols it conforms to are made
  with it, as a unit registers what it makes, so that a cast of one the
  program meets only at run time finds them (a plugin's, below).

### Plugins

A **plugin** (#243, .NET's `AssemblyLoadContext`) is a Sable library a
program loads as it runs, found and made by reflection as above
(`Sable.Interop`'s `PluginContext`):

```sable
// sable build upper.sb --emit plugin --shared api.sb -o upper.dll
// sable build host.sb --shared api.sb --plugin-host
let plugin = try PluginContext.load("upper.dll")
for type in plugin.subtypes(of: (any Filter).self) {    // its @reflectable(callable) types
    let filter = try type.callable("init")!.call() as! any Filter
    print(filter.apply("text"))
}
try plugin.unload()     // PluginError.InUse while any of its objects is alive
```

- *One runtime, the program's.* A plugin is its units — its own, the
  modules it shares with the program (`--shared`), and the standard
  library's — linked as a shared library with no runtime. Each runtime
  function it calls is a thunk that jumps through a slot it fills, the
  first time, by asking the program for the function by name
  (`sable_plugin_lookup`); each runtime variable it reads is read where the
  program's is, and the few a constant record points at (the trivial
  types' value witnesses) are copied as it starts
  (compiler/src/CodeGen/LlvmEmitterPlugins.sb). So one allocator, one
  executor and one set of registries serve both, and a value made on either
  side is freed on the other. Its types are its own: the program knows them
  by name, as it knows any image's (§6.2), and a plugin's globals — those of
  the library's code it carries too — are its own, as an
  `AssemblyLoadContext`'s statics are.
- *Opt-in, both ways.* Only a program built with `--plugin-host` loads one:
  it is linked with a table of its runtime's symbols and its manifest
  (`NativeBuild.pluginHostObject`), which any other program goes without;
  loading a plugin into it fails (`PluginError.NotAHost`). Under WASI, and in
  the interpreter, none loads (`Unsupported`).
- *Checked before it runs.* The plugin's units' constructors — what they
  register, their globals — run from its start, which the loader calls only
  after reading its **manifest**: the compiler, the target, how generic code
  is compiled, and each module it shares with the program by a hash of that
  module's interface, its declarations' shapes and not their bodies
  (`PluginManifest`). One that differs is `PluginError.Incompatible`, naming
  the module. Version ranges of shared modules (#240) are not part of it:
  the interface must be the same.
- *Loaded once at a time.* A library that is loaded is refused
  (`NotLoaded`), by whatever path: the system would give the same image
  again, and starting it again would reset the globals its code uses. At
  most 64 are loaded at once.
- *Loaded until it is unloaded.* A context let go of unloads nothing, as the
  plugin's objects may be anywhere: `PluginContext.loaded` has each plugin
  that is not gone. Unloading one that is does nothing.
- *Unloaded when nothing holds it.* What a plugin registers is tagged with
  its image, and from the first one loaded the runtime tracks the objects
  whose metadata lies in a plugin's image — which hold its code — as the leak
  check tracks every object. `unload()` stops it — its globals are
  destroyed (their deinit is its exit hook), and its context lists no types —
  and, if none of its objects is alive, lets it go: what it registered is
  forgotten, what the runtime made of its types (metadata, tables) is never
  found again, and its code is unloaded. If any is alive, it throws `InUse`,
  naming their types, and the plugin stays loaded, stopped, with what it
  registered, which its objects may need to be copied or destroyed, until an
  unload finds none. A rebuilt plugin is loaded again by its path,
  and its types are new ones.
- *A start that panics* leaves no plugin, where the panic is caught
  (`Task.catchingPanic`): the globals it had set are destroyed, what it
  registered is forgotten and its code goes. An object of its own that is
  alive then is one a frame the panic left held, and is leaked as that frame
  is. Only where the start had begun a task or a thread, whose code it may
  be, does it stay loaded, stopped.
- *The program has its own tables.* Built with `--plugin-host` it has the
  witness tables of its types for each protocol of its own modules, cast to in
  its code or not, as a plugin may cast its values to any: what the plugin's
  code would look up in its own tables would go with it. Of the standard
  library's protocols it has those tables for the ones a `--shared` module's
  interface names, in a declaration's type, among what a type conforms to or
  in an alias (`public alias Shown = any Formattable`), since tables for all
  of them would make every program larger. A cast of the plugin's to another
  of them may miss the program's value, and is a warning as the plugin is
  built (S3692). Where a cast in a plugin finds a table that is the plugin's
  own for a value of the program's, as of an `Int[]` that the program casts to
  nothing, the existential has a copy of the value's box, which counts among
  the plugin's objects: an unload throws `InUse`, naming the value's type,
  until the existential has gone.
- *While other threads run.* The registries (runtime/objects.c) are read
  with no lock: a block of records is only added to past its count, and
  replaced whole where it grows or loses an image's, the old one freed once
  no thread reads on (epochs, below). A program built with `--plugin-host`
  or `--hot` pins the thread for a look-up; any other tests a flag. A
  function found of a plugin's — a describer, a caster, a boxer — is called
  pinned, and an unload waits for the threads in one before it counts the
  objects, and again before the code goes; from within one, loading and
  unloading are refused (`Unsupported`). Once stopped, a plugin's functions
  serve its own types and no longer the program's of the same name. One
  thread at a time loads or unloads. A thread that runs a plugin's own
  methods, or keeps one of its types, is the program's to stop first.
- *Measured* (Windows x64, `-O2` program, the C# compiler's PluginTests, at v0.9.3):
  a plugin of one class (216,064 bytes) or one struct (134,144) is mostly
  its copy of the standard library's code it uses. The program that loads
  them is 92,160 bytes built plainly and 507,904 with `--plugin-host`: the
  table keeps every symbol of the runtime, which a plugin may call.

### Shared libraries (#6554)

A program built with shared libraries (docs/05 §5.4) is several images — it,
the standard library, and each package it depends on — with one runtime, which
is in the standard library's. Unlike a plugin's (above),
they are linked against one another and stay for as long as the process.

- *A type has one record.* The metadata of a type a library declares, and of
  every instance it made of a generic one, is the library's, and so are its
  witness tables, its class object and its value witnesses: a program names
  them, and `is` compares addresses as in a static program. A type only the
  program names, `Pair<App.Item, Int>`, has its record in the program.
- *A record two libraries have.* `Holder<Int>`, of a generic type of one
  package, may be made by two others that know nothing of one another. Each
  has the record, in case the other is not there, and the loader takes the one
  it finds first for every image: a record and a class object that name nothing
  of the library's own modules (`SharedEdge.isJoined`) are not bound inside the
  library, as all else it has is, and are of one ELF version in every library,
  `sable-records`, not the library's. Everything else a library made of such a
  type — its tables, its functions — is as good as the other's, and is its
  own. What only one of them knows the type conforms to, by an extension of its
  own, it registers as it starts, as below, whichever record is taken.
- *References between records.* A record refers to another by its distance
  (`SableRef`), which the loader cannot fix up. A reference to another
  image's record is the distance to a word of this image that holds the
  address, which the loader fills, with bit 62 set: no distance between two
  addresses has it. The runtime inside a shared library, and code
  compiled for one or against one, tests for it (`sable_ref`); a
  static program's does neither. Addresses instead of distances
  would have cost every record of a library a relocation, and each process
  its own copy of those pages.
- *A conformance given elsewhere.* `extension Int: Priced` in a program adds
  nothing to the record of `Int`, which is not the program's. The image that
  declares it registers it as it starts (`sable_register_conformances`), and a
  look-up that finds none in a type's own record, nor its superclass's, asks
  those. In a static program the record has it.
- *What an image registers.* Each image has its own list of what was made for
  its types — witness tables, describers, casters — and hands it to the
  runtime as it is loaded: the libraries before what depends on them, the
  program last. The runtime copies nothing of what is of an image's own
  types, thousands in the standard library, of which a program uses few: a
  type's record points at its entry of the list, which a look-up reads
  (`entry_made`). A type made as the program runs, which has no record of an
  image's but may equal one that has, is found by its name in an index made
  the first time one is asked about. For a type of another image's, the list
  has an entry of its own, which is copied into the runtime's registry as a
  static program's all are.
- *Globals.* A library's are in it, once. They are set up on first use, as in
  any separately compiled program (docs/05 §5.4), by whichever image reaches
  them, and the program's start is what sets up those whose initial value
  does something, a package's among them, in the order of a static program: a
  package's before those of what depends on it. A program reads no body of another
  image's, which may not be what the library has as it runs: which of a
  library's globals it starts with is what the library's own build said of each
  (`SilUnitInfo.starts`), and what a function of a library does to the program's
  own is told by its call, as of the standard library's
  (`SilGen.isUnseen`). So they end in its reverse as
  well, and a loaded library runs no code of its own but what registers its
  types.
- *Thread-locals* are the runtime's alone, reached at an offset fixed as
  the program is loaded.
- *Errors, tasks and `deinit`* need nothing: an error is a returned value, a
  task is the one executor's, and an object's deinit is in its class object.

### What is emitted

No reflection closure is computed at link time, and nothing is stripped after:
the code that describes a type is made where the type is asked about
(`SilGenReflection`). The first `Mirror(of:)` or `TypeInfo.of` of a type makes
a function per question, which later calls share, and a program that never
reflects carries none. A `@reflectable(callable)` type's descriptor is made
and registered whether asked about or not (above). `sable build
--explain-reflection`, which would print what a program carries and what it
costs, is not built.

**`Runtime.lookupType(String)` would force conservatism** (it is not built;
a program that loads by name looks among `callableSubtypes()`):
a call with a non-constant string would have to keep every public type of
the package reflectable. How a package says so is to be designed with it;
the manifest has no `[reflect]` table, since what is reflected on is said
in code.

---

### Shipping the runtime and the library

The runtime and the standard library are shipped as source, carried inside
the compiler, and compiled once per target and profile into archives —
`libsable_runtime.a` and `libsable_std.a` (`.lib` on Windows) — kept in the
build cache, `$SABLE_HOME/cache/<key>/` (docs/05 §5.4), which a program links
against instead of compiling the library again: the model of Rust's `.rlib`
and Swift's `libswiftCore`. Its declarations come from the entry too, so that
building a small program reads none of the library's source. The source stays the unit of distribution — for
go-to-definition, debug information (an archive's debug information carries
each library file's text), `sable test --doc`, a program bringing its own
copy of a library file, and `#if os(...)`/`#if DEBUG`, which decide what the
library holds for a target and profile. The format is tied to the exact
compiler that made it, through its identity in every key; nothing is
promised across compilers, and there are no binary-only packages. A release
carries the host's archives prebuilt (`sable cache warm --output`); another
target's are built on first use. An optimized single-file build still
compiles the library with the program, whole, so that the SIL optimizer sees
its bodies; a package's release build (ThinLTO) links the archive and lets
LLVM inline across it.

A registry or git dependency is shipped the same way: as source, pinned by
the lock file's checksum, and built once per target and profile into an
archive and interface of its own in the same cache, keyed besides by its
version and the entries of what it depends on — so that every project
using it at that version links the one archive. A workspace's own packages
are compiled into its `target/`.

## 6.4 Framework layout

The .NET BCL is the model: a large, coherent, well-documented standard library
with consistent naming, rather than Rust's thin core plus a crates.io lottery.
But it is split into packages so that a binary pays only for what it uses.

```
Sable.Core          ── always linked, no dependencies
  primitives, Optional, Outcome, String (String.Index, searching through
  Pattern, case) and Substring, a zero-copy piece of one, sharing
  StringProtocol's members (docs/03 §3.10), Char with Unicode's character properties and case
  tables (UnicodeTables.sb, generated by tools/unicode-tables.py),
  StringBuffer and StringWriter (a string written in place), the
  array family, Comparable/Equatable/Hashable, MemoryLayout, unsafe
  pointers, Iterator/Sequence and the Collection family (Bidirectional,
  RandomAccess, Mutable, RangeReplaceable), FromSequence, and the
  sequence algorithms, eager and behind '.lazy',
  Formattable/FormatSpec (what "\(x:spec)" writes through; '#' gives an
  integer its radix's prefix, and has a float's 'g' keep the zeros at the
  end and the point, as C and Python do: SYNTAX.md, "Interpolation and format specs"), FormatTemplate
  (a template given at run time, .NET's composite formatting) and
  NumberPattern (.NET's custom numeric format strings and the CLDR's decimal
  patterns, one parser, which Sable.Globalization reads its locales' with),
  Parsable/ParseError/NumberStyles (text back to values),
  Disposable/AsyncDisposable (what a container ends), and
  RandomNumberGenerator with the system's generator and seeded ones
  (xoshiro256**, PCG XSL RR 128/64, ChaCha20, SplitMix64; the same stream on
  every platform), behind 'random(in:)' (Lemire's integers, evenly spaced
  floats), 'randomElement', 'shuffle', 'sample(count:)' and 'fill(bytes:)';
  portable SIMD: SIMD<T, N> and SIMDMask<N>, LLVM's vectors
  Platform (the target's constants, and at run time the operating system
  and architecture, OS version and isAtLeast, processors, page size,
  memory, host and user names, newline), DottedVersion (.NET's
  System.Version: OS, file and protocol versions of two to four numbers)
  and MemoryStatistics

Sable.Collections   Dictionary Set Deque OrderedDictionary
                    PriorityQueue BitSet SmallVec,
                    SortedDictionary SortedSet (B-trees, range queries),
                    OrderedSet, FrozenDictionary FrozenSet,
                    WeakKeyDictionary (below)
Sable.Audio         audio (below): WavFile, FlacFile (RFC 9639, checked
                    by its CRCs and MD5), OpusEncoder, OpusDecoder (RFC 6716 and
                    8251), OggOpusFile (RFC 7845), VorbisDecoder and
                    OggVorbisFile (Vorbis I), Mp3Decoder, Mp3File and
                    Mp3FrameHeader (MPEG audio Layer III), AudioReader
                    (each file a block at a time), AudioTags, SampleBuffer
                    AudioBuffer, AudioResampler, AudioMixer, AudioOutput
                    and AudioInput (WASAPI, Audio Queue Services, ALSA)
Sable.Drawing       2D drawing: Canvas (paths filled and stroked,
                    anti-aliased; Paint's gradients and patterns, clips,
                    layers, BlendMode), Path2D, Stroke, Color, Point, Size
                    and Rect; Image<P> of a Pixel, resized, turned and
                    filtered; ImageFormat's codecs, Png, Jpeg, WebP, Gif,
                    Tiff, Bmp, Ico and Qoi, each held to ImageLimits, and
                    Animation; Quantizer; Font (TrueType, OpenType, CFF and
                    variable fonts, color glyphs, subsets) and Shaper
                    (OpenTypeShaper, as HarfBuzz shapes; SimpleShaper) of
                    GlyphRuns; SvgDocument, rendered to a Canvas or any
                    other DrawingSink
Sable.Text          UTF-8/16/32, ASCII and Latin-1 codecs, validated
                    (UTF-8 sixteen bytes a step) and transcoded a chunk at
                    a time (OperationStatus, Utf8Decoder, Utf16Decoder);
                    normalization
                    (NFC, NFD, NFKC, NFKD); grapheme clusters, from either
                    end (graphemes.reversed(), graphemeStart(before:)),
                    words and
                    sentences (UAX #29) and line breaks (UAX #14), each
                    found as it is asked for, of a String or a piece of
                    one, and
                    passing the UCD's conformance tests, from tables
                    tools/unicode-tables.py generates (Unicode 16);
                    bidirectional text (BidiParagraph, UAX #9: its runs,
                    and a line in the order it is seen), a Char's Script
                    and a text's runs of one (UAX #24), EastAsianWidth
                    (UAX #11), JoiningType, VerticalOrientation, and
                    Hyphenator (TeX's patterns; American English's here);
                    formatting, Regex (Rust's and RE2's syntax, Unicode
                    classes and case folding, compiled to an NFA: a lazy
                    DFA forwards for a match's end and backwards for its
                    start, a PikeVM for its groups — linear in the text;
                    a backtracker on request, for back references and
                    lookaround; a Pattern, so String's searches take one;
                    RegexSet; a turn of a
                    repeat that matches
                    nothing ends it, as in
                    Perl),
                    TextBuilder (a UTF-8 buffer and chunks: characters and
                    integers encoded in place, a part of a text or a
                    character repeated copied in; the end read and cut
                    where it is, edits that write a few KB around them,
                    replace in one vectorized pass; at parity with .NET's
                    StringBuilder); Base64 (standard and URL-safe, padded
                    or not, streamed by Base64Encoder/Base64Decoder),
                    Base32 (and base32hex) and Hex, RFC 4648, strict, and
                    PDF's Ascii85, a DecodeError naming the offset,
                    encoded in place; CodePage (the WHATWG Encoding
                    Standard's legacy encodings, read and written);
                    PercentEncoding with the URL standard's encode sets,
                    or a set of the caller's to leave as it is;
                    escaping: Html (and its character references read
                    back), Css, and TextEncoder for HTML, JavaScript, CSS
                    and URLs with the characters its settings let through
Sable.Globalization Locale (BCP 47; current, invariant), numbers, money,
                    dates and times written and read by one, PluralRules,
                    ListFormatter, Collator (UCA, the CLDR's root and
                    tailorings, sort keys), from CLDR tables that
                    tools/locale-tables.py generates: the same everywhere.
                    No locale unless one is given (docs/09)
Sable.Math          the elementary functions (sin, exp, pow, gamma, …),
                    generic over ElementaryFunctions; Complex<T> with
                    them all (Kahan's branch cuts, signed zeros, one point
                    at infinity); FourierTransform<T> (a plan for FFTs
                    of complex or real numbers of any count, mixed radix, a
                    large prime by convolution, forward and inverse;
                    Opus's and Vorbis's MDCTs go by it); integer math;
                    interpolation
                    (saturate, inverseLerp, remap, smoothStep,
                    smootherStep; lerp is the floats' method), wrap,
                    pingPong, wrapAngle, deltaAngle, moveTowards, and
                    alignUp, alignDown, roundToMultiple; the
                    vector kernels of every .NET TensorPrimitives
                    operation, over any integer and float (sum, dot,
                    softmax, sin, round, shifts, tests, conversions, …);
                    Decimal (.NET's layout and rounding, below);
                    Fixed32 (Q16.16) and Fixed64 (Q32.32), fixed-point
                    numbers with the same bits everywhere (below);
                    BigInt (an I64 inline, limbs past it; schoolbook,
                    Karatsuba and Toom-3 products, Burnikel–Ziegler
                    division, text in any radix by halves; pow, powMod,
                    isqrt, gcd and modInverse by Lehmer's steps, log,
                    two's-complement bits, bytes into a buffer),
                    statistics generic over every number type (mean,
                    weighted, geometric and harmonic too, median, mode,
                    quantiles, variance, covariance, correlation, linearFit,
                    histogram; compensated and two-pass; decimals' sum, mean
                    and quantiles exact; RunningStatistics by Welford,
                    mergeable),
                    and distributions over any generator (uniform, normal,
                    exponential, Bernoulli, weighted index, gamma, beta,
                    log-normal, binomial, Poisson; the same draws on every
                    platform): here rather
                    than beside the generators, as the core has no
                    functions of them
Sable.Math.Tensors  Tensor<T> (n-dimensional, row- or column-major), TensorView
                    and MutableTensorView (strided, no copy), NumPy's
                    broadcasting and basic indexing, reductions along one or
                    several axes, comparisons to masks, matmul, softmax, reshape, transpose, permute, squeeze,
                    concatenate, stack, split, gather; DLPack in and out;
                    exp, log, tanh, sigmoid, abs, squareRoot by name;
                    dense linear algebra (LU, Cholesky, QR, SVD, symmetric and
                    general eigendecomposition, determinant, inverse and
                    pseudoinverse, solve, least squares, norm); Array2D, Array3D (below)
Sable.Math.Geometry Vector2, Vector3, Vector4, Matrix3x2, Matrix3x3, Matrix4x4,
                    Quaternion, Plane and Transform of F32s, Int2 to Int4,
                    Vector3D (F64); Ray, BoundingBox, BoundingSphere,
                    BoundingFrustum and their tests; Half2, Half4, UNorm8x4,
                    SNorm10x3A2 and the like, PackedQuaternion; curves (CubicBezier,
                    and the PiecewiseCubic ones: CatmullRomSpline,
                    HermiteSpline, BSpline; ArcLengthTable, to go along one
                    at an even speed); BoundingVolumeHierarchy (which boxes
                    a ray, box, sphere or frustum meets, and the nearest)
                    and TriangleTree, a mesh in one, which also says whether
                    a point is inside; DelaunayTriangulation
                    and DelaunayTetrahedralization, by exact predicates
                    (below)
Sable.Math.Sparse   SparseMatrix<T> (CSR; F32, F64, Complex),
                    SparseMatrixBuilder (COO), SparseColumnMatrix (CSC),
                    SymmetricSparseMatrix (one triangle), Matrix Market
                    files; LinearOperator (matrix-free, shifted, products,
                    transposes); ConjugateGradient, Minres, BiCgStab, Gmres,
                    CGLS (LeastSquaresSolver), Lsqr, Lsmr; Chebyshev,
                    Lanczos, Lobpcg; Jacobi, block Jacobi, IC(0), ILU(0),
                    ICT, ILUT, relaxation (Jacobi, Gauss–Seidel, SOR, SSOR,
                    multicolor); smoothed-aggregation AlgebraicMultigrid;
                    supernodal SparseCholesky (LLᵀ, LDLᵀ) and SparseLU, with
                    AMD, COLAMD and reverse Cuthill–McKee (below)
Sable.IO            Reader Writer Seekable (and async ones, both of which with a close are an AsyncDuplex), FileHandle and
                    OpenOptions (positional reads and writes, metadata,
                    setLength, sync, shared and exclusive locks on the
                    file or a range: FileLockKind, below), AsyncFileHandle
                    (a file read and written, at the position or at
                    offsets, by a task that suspends while the blocking
                    pool does it: no worker waits), BufferedReader BufferedWriter
                    MemoryStream TextReader EncodingWriter, NullStream,
                    TakeReader and ChainReader (take, chain), BinaryReader
                    and BinaryWriter (typed values over a stream, as
                    ByteReader and ByteBuffer over memory), File (bytes, text,
                    lazy lines, copied, renamed, moved, written whole or
                    not at all (replaceContents, replaceBytes: beside it,
                    synced, renamed, with the old file's permissions),
                    replaced with a backup, linked, metadata — FileAttributes, inode,
                    device, links, owner — permissions, attributes and
                    times, made time too), the name of a user or a group by
                    its number and the number by the name, as the system's
                    NSS has them (Platform.userName(of:), groupName(of:),
                    userId(named:), groupId(named:)), DriveInfo (a path's file
                    system, or all of them: space, root, format and
                    DriveKind), Directory (create, list, lazy entries,
                    walk with attributes to skip, glob, copy, remove,
                    recursively too),
                    Glob, FileMatcher (include and exclude globs; .NET's
                    FileSystemGlobbing), Temp (files and directories removed as they are
                    let go), FileSystem (DiskFileSystem, InMemoryFileSystem
                    for tests and of what a program embeds, CompositeFileSystem of layers;
                    watch(filter), a CancellationToken canceled as what the
                    filter matches changes: .NET's IFileProvider.Watch), FileWatcher (below; renames, filters),
                    PathLike (a String, a FilePath, an
                    OsString or an OsStr), FilePath (platform bytes, POSIX and Windows rules:
                    drives, UNC, verbatim; components, lexical
                    normalization, relative paths, canonical) and Path
                    over it, MappedFile (read-only, read-write and
                    copy-on-write mappings as a U8 array, flush, advise,
                    resize), Pipe with PipeReader PipeWriter (pooled
                    segments, ByteSequence views, consumed/examined,
                    backpressure, ended by an error, copied to and from
                    streams), the standard streams as handles and
                    redirected to files (ConsoleRedirection),
                    OsString and OsStr (the system's own text, whether or
                    not it is UTF-8), Environment (variables and arguments
                    as text and as OsString, set and removed under
                    'unsafe', home, temporary and known folders by XDG,
                    Apple and Windows rules), OsPipe (OsPipeReader
                    OsPipeWriter, and PipeEnd for a child's stream:
                    Stdio.Pipe), Fifo (mkfifo; below), Console (whether a
                    stream is a terminal, size, Style TerminalColor
                    ColorSupport, cursor, clear, alternate screen,
                    withRawMode, readLine(echo:), readKey, and nextLine
                    nextKey keyEvents for a task that waits; KeyEvent Key
                    KeyModifiers KeyEventKind; below)
Sable.IO.Ipc        LocalListener LocalStream (a Unix domain socket, or a
                    Windows named pipe, by name; LocalAccess, peer
                    credentials, Windows' messages), SharedMemory
                    (shm_open, a paging file's mapping), NamedSemaphore,
                    NamedMutex NamedMutexGuard, NamedEvent (manual or
                    auto reset: below)
Sable.IO.Ports      SerialPort (termios, a COM port's DCB: rate, frames,
                    flow control, control lines, break, queues, the ports
                    there are, each a SerialPortInfo with its SerialUsbDevice),
                    SerialOptions Parity StopBits FlowControl
                    SerialLines
Sable.IO.Compression Deflate Zlib Gzip Zstd Brotli Lz4 Snappy Bzip2 Lzma
                    (lzip's too) Xz (below), all at once, as they come
                    (Compressor, Decompressor) and as readers and writers
                    that compress, async ones too, with limits on what is
                    decompressed; Lz4Block and
                    Lz4BlockEncoder, LZ4's blocks with no frame, and
                    PDF's and TIFF's Lzw and RunLength, all at once
Sable.IO.Hashing    the non-cryptographic hashes, System.IO.Hashing's: Crc32
                    (IEEE 802.3, Castagnoli, bzip2), Crc64 (ECMA-182, NVMe and xz),
                    Adler32, XxHash32, XxHash64, XxHash3 and XxHash128, at
                    once and as they come (NonCryptographicHash; below)
Sable.IO.Archives   ZipArchive (random access by the central directory,
                    Zip64) ZipWriter (to anything, with descriptors) Zip
                    (create, extract, update), TarReader TarWriter (old,
                    ustar, pax and GNU headers) Tar, SevenZipArchive, and
                    Archive for any of the three; async writers and a
                    reader; extraction that stays in its directory, with
                    limits (below)
Sable.Net           Url (WHATWG URL parsing, as browsers do: WPT's
                    urltestdata.json passes whole; resolution, setters,
                    origin, query items; a path's file URL and back, by
                    either PathStyle), Host (domain, IPv4, IPv6,
                    opaque), application/x-www-form-urlencoded (QueryItem),
                    Idna (UTS #46 toASCII/toUnicode, tables from
                    tools/idna-tables.py) and Punycode (RFC 3492);
                    IpAddress (strict parsing, RFC 5952, scopes, IANA's
                    special-purpose registries), SocketAddress, IpNetwork;
                    TcpListener TcpStream, UdpSocket (multicast, ECN:
                    EcnCodepoint),
                    UnixListener UnixStream UnixDatagramSocket (a
                    UnixDatagram, with its sender's path; PeerCredentials;
                    a stream's descriptors sent and received, a datagram's
                    received); Dns, HappyEyeballs (RFC 8305),
                    NetworkInterface (below); Ping (PingOptions PingReply
                    PingStatus), RawSocket (IpProtocol), IcmpMessage
                    Ipv4Header Ipv6Header InternetChecksum, NetworkChange
                    (NetworkChangeEvent), NetworkStatistics (TcpConnection
                    TcpState TcpStatistics UdpStatistics); below.
                    TLS is Sable.Net.Tls's; HTTP and WebSockets are
                    Sable.Net.Http's
Sable.Net.Tls       TLS 1.3 (RFC 8446) and 1.2 (RFC 5246, ECDHE and AEAD
                    suites alone), client and server: TlsStream over any
                    stream (connect, accept), and TlsClientConnection and
                    TlsServerConnection with no I/O, which QUIC drives too;
                    TlsClientOptions and TlsServerOptions (versions,
                    TlsCipherSuite, TlsGroup: X25519MLKEM768, X25519,
                    P-256, P-384, P-521, and where asked for
                    SecP256r1MLKEM768 and SecP384r1MLKEM1024; ALPN; certificates by name, SNI; a
                    client's certificate asked for
                    (TlsClientAuthentication) or sent, chosen by a
                    TlsCertificateRequest; TlsServerTrust, whom a client
                    believes); sessions
                    resumed (TlsSessionCache) and early data, taken once
                    (TlsReplayCache); TlsKeyLog (SSLKEYLOGFILE, where a
                    program asks for it); TlsError with its TlsAlert
Sable.Net.Http      HttpClient (a base address, default fields, a timeout
                    on a Clock; getBytes/getText/getJson, post/put/patchJson,
                    each with headers of its own) over
                    an HttpHandler: HttpClientHandler, which keeps each
                    origin's connections (keep-alive, a kept one found
                    closed replaced), speaks HTTP/1.1, HTTP/2 (ALPN over
                    TLS, prior knowledge over cleartext; streams side by
                    side, flow control, a server that falls silent found
                    by a PING: HttpConnectionOptions.http2PingDelay), both
                    over TCP or a connection the program makes (a Unix
                    socket, a pipe: HttpConnector), and HTTP/3 over
                    Sable.Net.Quic (to https origins, asked for or offered by Alt-Svc, which
                    is tried beside the TCP connection there is; QPACK
                    with a dynamic table of 4 KiB each way; a server's
                    pushes, where HttpConnectionOptions.maxPushes allows
                    them, answer the requests they promised), follows redirects (a request
                    with a secret in its body within its origin alone,
                    HttpRequest.onlySameOriginRedirects; to another origin
                    without the fields secretHeaders names), decompresses
                    gzip, deflate, Brotli and zstd, keeps cookies
                    (CookieJar) and goes through proxies (HttpProxy, the
                    environment's https_proxy and no_proxy, CONNECT
                    tunnels, an https proxy itself over TLS); a request for a URL someone else wrote kept
                    to global addresses (HttpRequest.onlyGlobalAddresses);
                    RetryHandler; HttpClientFactory (named
                    clients, their handler steps, handlers made again
                    after a lifetime; "HTTP client factory", below) and
                    its handlers: BearerTokenHandler (a token refreshed
                    on 401), BasicAuthHandler, HttpLoggingHandler
                    (redacted fields), TracingHandler (traceparent),
                    HeaderPropagationHandler; FakeHttpHandler for tests
                    (below). HttpMethod HttpStatus HttpHeaders HttpBody
                    HttpRequest HttpResponse HttpError; HttpRequestTimer
                    and HttpTimings (when a request's name was resolved,
                    its connection made, TLS over, it sent and its
                    answer begun; below); MultipartBody
                    (multipart/form-data and other subtypes, each part's
                    body read as it is sent, and again on a redirect or a
                    retry where no part is a stream; Sable.Web's MultipartReader
                    reads it); the codecs, for a
                    server too: Http1 and Http1Reader (heads, chunked
                    bodies with trailers), Http2Frame Http2FrameReader
                    Http2Settings, HpackEncoder HpackDecoder (RFC 7541),
                    Http3Frame Http3FrameReader Http3Settings
                    Http3ErrorCode, QpackEncoder QpackDecoder (RFC 9204).
                    WebSocket (RFC 6455), client and server, with
                    permessage-deflate (RFC 7692), fragments, a keep-alive
                    of pings on a Clock, its messages an AsyncSequence and
                    over a stream of HTTP/2 (RFC 8441) or HTTP/3 (RFC
                    9220); ServerSentEvent and ServerSentEventReader
                    (HTML's text/event-stream, as an EventSource reads
                    it); fields' typed values and DigestAuthHandler
                    ("Typed fields", below)
Sable.Net.Grpc      gRPC's client over HTTP/2: GrpcChannel (an address
                    and its connections, or any HttpHandler, as a
                    FakeHttpHandler in tests), GrpcCall (unary, its
                    response alone or the call, unaryCall; a server's
                    stream, a client's stream and both ways; its headers,
                    trailers and status; canceled, or ended at its
                    deadline, which `grpc-timeout` tells the server),
                    GrpcCallOptions (metadata, `-bin` keys as base64, gzip),
                    GrpcClientInterceptor (before a call, and told how
                    it ended), GrpcStatus and GrpcStatusCode
                    (`grpc-message` percent-encoded; a status thrown with
                    `packing:` carries messages, those of
                    google/rpc/error_details.proto in GrpcDetails or the
                    program's own, which `detail(_:)` reads by type), the
                    framing (GrpcFrame, GrpcFrameReader) and the health
                    check's messages; the clients `@protobuf` generates
                    call it. gRPC-Web, binary and text (GrpcWebMode, over
                    HTTP/1.1 too); GrpcServiceConfig (each method's
                    timeout and GrpcRetryPolicy, GrpcRetryThrottling, the
                    load balancing), retries before the server answers
                    (`grpc-previous-rpc-attempts`, pushback); targets
                    "dns:///host:port", "ipv4:a,b" and "ipv6:" (TLS or
                    not said by GrpcChannelOptions.security), a
                    GrpcResolver (GrpcDnsResolver, GrpcStaticResolver) and
                    GrpcLoadBalancing (PickFirst, RoundRobin); the
                    reflection service's messages (GrpcReflection) and the
                    descriptors of gRPC's own files. Not yet: hedging,
                    xDS, calls to a service known by reflection alone
Sable.Net.Quic      QUIC (RFC 9000, 9001, 9002): QuicListener, and
                    QuicConnection with QuicStream (an AsyncReader and an
                    AsyncWriter; streams both ways or one, side by side,
                    aborted with a code, by priority) and unreliable
                    datagrams (RFC 9221); the handshake is Sable.Net.Tls's,
                    carried in CRYPTO frames; flow control, loss recovery,
                    NewReno or CUBIC, what the window lets go spread over
                    the round trip; Retry, stateless reset, Version
                    Negotiation, key update, NEW_TOKEN (QuicTokenCache), a
                    client that moves to another address of its own and a
                    peer that moves followed once its path answers, a
                    server's preferred address used once it has answered,
                    path MTU discovery (RFC 8899's DPLPMTUD, black holes
                    found), ECN where the system marks datagrams, an idle
                    timeout a connection in use outlives by its PINGs
                    (beginUse; HTTP/3's have one of 30 s), 0-RTT
                    (early data of a resumed session, off unless asked for;
                    the server's TlsReplayCache takes none twice, and
                    Sable.Net.Http sends only requests of a safe method in it,
                    and one answered 425 Too Early again after).
                    Datagrams go and come in batches where the system
                    can (Linux's GSO and GRO), and a connection can be
                    traced in qlog. A listener holds 1,024 handshakes
                    under way (QuicListenerOptions.maxHandshakes), each
                    for 15 s at most (handshakeTimeout), asks a client
                    for a Retry past 128 (maxUnvalidatedHandshakes), and
                    refuses one it has no place for. It can stop taking
                    clients and go on for those it has (stopAccepting);
                    close tells each connection's peer. The tokens it
                    makes, those of stateless resets too, outlive it and
                    are other servers' as well where they are given the
                    same key (tokenKey). A client gives up a handshake
                    after 15 s (QuicClientOptions.handshakeTimeout).
                    QuicStream.stopped and wasReset wait for the peer to
                    give a stream up, and QuicConnection.statistics has
                    the counters. QuicEngine is the same with no
                    I/O, driven by hand with a clock of its own
Sable.Serialize     Serializable (encode(to:), static decode(from:)) for
                    the primitives (I128, U128 and F16 too), String and
                    Substring, UUID, Version, optionals, arrays (a U8[] as
                    bytes), Range and ClosedRange; Set, OrderedSet,
                    SortedSet, FrozenSet, Deque and SmallVec; Dictionary,
                    OrderedDictionary, SortedDictionary and FrozenDictionary
                    of any key that is a SerializableKey; Decimal, BigInt,
                    Fixed64, Fixed32 and Complex; Sable.Time's types; Url and the addresses
                    of Sable.Net; and Sable.Math.Geometry's, Viewport too.
                    Not, on purpose: a slice, which borrows its elements
                    (write its array); a BitSet, whose members and whose
                    bits are both a form of it (write `set.toArray()`, or its
                    words); a range open at an end; and a tuple, whose parts
                    have no names to read them by, and which conforms to
                    nothing (§6.2): a struct is written instead;
                    @derive(Serializable) with @serialize (§6.5), written
                    against Encoder and Decoder, protocols on serde's data
                    model (null, Bool, integers, floats, strings, bytes,
                    sequences, maps, structs, union cases) that any format
                    can conform to; Describer, NamingPolicy, SerializeError
                    and the text formats' Position. A number a text writes
                    with digits that is past the F64's or F32's range is
                    refused by every text format, never read as infinity,
                    which only a format's own word is (TOML's and CSV's
                    `inf`, YAML's `.inf`, XML's `INF`; JSON has none); one
                    too small is 0. Each format is a module
                    of its own, below. JSON, XML, YAML, TOML, CBOR and
                    MessagePack nest up to 512 deep unless asked otherwise
                    (SerializeLimits.maximumDepth), so what one of them
                    reads another reads too; Protobuf up to 100, protoc's
                    bound, and ASN.1 up to 128. A type asks
                    `encoder as? CborEncoder` for what one format alone has.
                    Not yet: the zero-copy @inline_layout path
Sable.Serialize.Json JSON (RFC 8259; JSONTestSuite passes whole):
                    JsonReader, a token at a time with no tree, over
                    text, bytes, a Reader, or an AsyncReader's bytes as they
                    come (JsonReader.streaming: it stops anywhere in a token
                    and goes on), comments, trailing commas, depth, a key
                    twice and values one after another by ParseOptions,
                    strings and white space scanned 16 bytes a step; and
                    JsonWriter, compact or indented, flushed to a Writer, an
                    AsyncWriter or a ByteBuffer, its structure checked in a
                    debug build. On them JsonValue (Serializable itself): made
                    by JsonValue.parse, printed by text(), compared by ==, and
                    asked as every format's tree is (TomlValue, CborValue,
                    MessagePackValue, YamlNode): value["key"], value[0],
                    count, items, bool, int, float, string, kindName, none
                    where it is something else. And JsonEncoder, and JsonDecoder over a one-pass index of
                    the document, every error at its path ($.items[3].name);
                    Json.encode/decode, JsonLines, JsonPath (RFC 9535),
                    JsonSchema, JSON Pointer, merge patches, JsonPatch
                    (RFC 6902), JsonLogFormatter
Sable.Serialize.Toml TOML 1.1 read, and written as 1.0 readers take it:
                    Toml (from text and bytes, laid out by
                    TomlPrintOptions), TomlValue, TomlEncoder and
                    TomlDecoder, and TomlDocument, which
                    edits a text and keeps its comments and layout: a
                    value set, added, inserted, renamed or taken out, the
                    comments above it and after it, and many at once (edit)
Sable.Serialize.Csv CSV (RFC 4180, and CsvDialect's delimiter, quote,
                    escape, header, trimming, comments, flexible records):
                    CsvReader a record at a time over text, bytes, or bytes
                    as they come (a Reader, an AsyncReader), its delimiters
                    and line breaks found 64 bytes a step, fields made
                    Strings only when asked; CsvWriter; CsvEncoder and
                    CsvDecoder for records of structs under a header, of
                    maps and of sequences; Csv.parse/write/encode/decode
                    from text and from bytes, and typed records one at a
                    time: a CsvReader's decode, a CsvWriter's write, and
                    Csv.records of an AsyncReader (csv-spectrum passes whole)
Sable.Serialize.MessagePack MessagePack, with extensions and timestamps:
                    depth bounded, and a declared length checked before
                    anything is made of it; MessagePackReader reads values
                    written one after another, or a token at a time, and
                    says where bytes that come in pieces were cut off
Sable.Serialize.Cbor CBOR (RFC 8949): tags, indefinite lengths,
                    CborConformance (strict, the deterministic encoding,
                    length-first), and CborReader a token at a time, or an
                    item: decoded as a type, passed over, or its own
                    bytes, one after another (RFC 8742); depth and
                    lengths held as MessagePack's
Sable.Serialize.BitPacking Bit streams, for a game's state: BitWriter and
                    BitReader (bits low first into bytes, the same on every
                    platform; LEB128 integers as ByteBuffer's; a length held
                    to a maximum and to what is left), and BitPackable, a
                    value in the bits its precision needs — integers Full,
                    VarInt or Ranged, floats Full, Half or Quantized (in
                    F64, half a step at most off), vectors' directions
                    (Unit: the diamond, the octahedron, the smallest three)
                    and rotations' (SmallestThree), each also against a
                    baseline, a bit for what did not change, as are arrays,
                    sets, dictionaries, a UtcDateTime, a UUID; with
                    @derive(BitPackable) and a field's @bits (§6.5)
Sable.Serialize.Yaml YAML 1.2: YamlParser (events, linear in the text,
                    errors by line and column) and YamlEmitter, YamlNode
                    (the core schema; aliases within an expansion budget;
                    no types from tags; a key twice is an error),
                    YamlStream (edited with its comments and formatting
                    kept, unedited byte for byte), YamlEncoder and
                    YamlDecoder, Yaml.encode/decode, as text or bytes:
                    each of these reads UTF-8, UTF-16 and UTF-32
Sable.Serialize.Xml XML 1.0 and Namespaces 1.0: XmlReader (a node at a
                    time; errors by line and column; UTF-8, UTF-16,
                    US-ASCII, ISO-8859-1; the internal subset's entities
                    within depth and size bounds, external ones never
                    fetched), XmlWriter (escaping, namespaces, indents);
                    from the reader an element's text (`elementText()`), an
                    element as a tree (`element()`), what a prefix stands
                    for, comments and processing instructions left out if
                    asked; from the writer what a reader takes only, its
                    text, its bytes (`takeBytes()`) or a sink's as it goes
                    (`flush(to:)`), and XML as it is (`raw(_:)`);
                    XmlDocument and XmlElement (built in one expression,
                    changed, walked up and across, namespaces in scope),
                    XPath 1.0 (XPath, XPathNode, XPathValue: every axis
                    and core function), XmlEncoder and XmlDecoder
                    (fields as elements, `@name` attributes, `#text`),
                    Xml.encode/decode, as text or bytes, to a Writer and
                    from a Reader (`write(_:to:)`, `read(_:from:)`), sync
                    and async; XmlReader.streaming, which reads a
                    document from a Reader or an AsyncReader as its bytes
                    come; XML Schema 1.0 (XmlSchemaSet: documents checked
                    against schemas added to it, none fetched; no
                    `xs:redefine`) and XSLT 1.0 (XslTransform, a stylesheet
                    compiled once, what it imports read by a resolver).
                    Not yet: XML signatures (#283)
Sable.Serialize.Protobuf Protocol Buffers: ProtoWriter and ProtoReader,
                    the binary wire format a field at a time (varints,
                    ZigZag, fixed widths, lengths, packed fields, groups,
                    depth bounded); ProtoMessage, a message of any type by
                    its ProtoMessageDescriptor and a ProtoRegistry, read as
                    protobuf's runtimes read (last value wins, messages
                    merged, packed or not, unknown fields kept) and written
                    canonically; ProtoRegistry.add(descriptorSet:) and
                    add(_:) of ProtoFileDescriptors, the types of a
                    compiled schema (`protoc --descriptor_set_out`, a gRPC
                    server's reflection) made as the program runs, with
                    their defaults, presence and packing, ProtoError.Schema
                    where a file is not one protoc would write; ProtoJson,
                    the JSON mapping with the
                    well-known types (Any, Timestamp, Duration, FieldMask,
                    Struct, Value, ListValue, the wrappers, Empty; an Any's
                    type from the registry given, or the outermost
                    message's own), from and to bytes, laid out and with
                    enums as numbers if asked; a ProtoMessage is compared,
                    copied and shown by its fields;
                    ProtoCodable, a message type's own code, which
                    `@protobuf(file:)` (or `source:`) generates from a
                    `.proto` file, proto2, proto3 or editions 2023 and
                    2024: messages as Hashable structs with the file's
                    comments as their documentation and `deprecated` as
                    `@deprecated` (oneofs as unions,
                    maps as dictionaries, presence and packing as the
                    syntax, the label and the features say, groups and
                    delimited fields, a field through which a message holds
                    itself kept in an array, unknown fields kept), each
                    writing and reading its own fields, its size counted
                    first, and its JSON through ProtoJsonOut and ProtoJsonIn
                    (one with extensions through its descriptor), enums,
                    nested types, extensions as properties kept in the
                    unknown fields, a constant for each default that proto2
                    and editions give (`count ?? M.countDefault`: a field not
                    set is none), and a gRPC client of each service (a
                    service protocol too with `server: true`). The
                    well-known types are the library's (ProtoTimestamp,
                    ProtoDuration, ProtoAny, ProtoStruct and
                    ProtoStructValue, the wrappers…), which an import of
                    their file names, a ProtoTimestamp and a ProtoDuration
                    made from and read as Sable.Time's UtcDateTime and
                    Duration, a ProtoStructValue from and as a JsonValue, a
                    ProtoFieldMask joined with others and used to copy the
                    fields it names), generated by
                    `tools/well-known-protos.py`; custom options are passed
                    over, and what protoc refuses is refused with the
                    file's line.
                    `using: ["Common"]` takes the types of the files
                    that another `@protobuf` enum reads, `Common`, from
                    there, of the module, another or a package this one
                    depends on.
                    `protoFiles()` is the files' descriptors, for server
                    reflection, with protoc's bytes but for the options
                    passed over (all but `default`, `packed`, `json_name`, features,
                    `deprecated` and `allow_alias`). A
                    name that is taken in its scope, or is the generated
                    code's own, has a `_` after it (`name_` of an enum's
                    SORT_BY_NAME, `tag_` of an extension beside a field
                    `tag`; of two packages' `User`, that of the file read
                    first, each file before those it imports, is `User`,
                    the next one's `User_`, and so are enums and services'
                    clients), types before fields and oneofs before what is
                    made up; the union of a oneof `kind` is KindOneof where
                    a type is Kind; one that begins with a digit has a `_`
                    before it; a message may be String or have the enum's
                    own name
Sable.Serialize.Asn1 ASN.1 (X.690): AsnReader and AsnWriter by BER, CER
                    and DER, as .NET's, for every universal type (REAL, the
                    ISO 8601 times, RELATIVE-OID and the IRIs too), tagged
                    implicitly or explicitly, and values in OCTET and BIT
                    STRINGs; sets put in order, and checked to be; a nested
                    reader shares the bytes; AsnTag, AsnBitString,
                    ObjectIdentifier (128 numbers of 128 bits), AsnError at
                    its byte
Sable.Syntax        Lossless syntax trees for languages parsed by hand
                    (Roslyn's model): GreenNode (immutable, shareable,
                    widths not positions, trivia on tokens, missing
                    tokens, diagnostics), SyntaxNode/SyntaxToken/
                    SyntaxTrivia made on demand with positions and parents,
                    SyntaxTree, SourceText (lines, UTF-16 columns,
                    LinePosition, and the edits that made it), TextSpan,
                    TextChange, TokenStream over a lexer's LexedTokens
                    (lookahead, marks, reach, splits), SyntaxReuse for
                    incremental reparses (reach and a lexing check);
                    diagnostics: DiagnosticDescriptor, Diagnostic,
                    SourceLocation, DiagnosticBag, DiagnosticFormatter;
                    lazy descendant queries and finding by position;
                    SyntaxRewriter, batch edits (replace, insert,
                    remove), SyntaxAnnotation and tracking; structured
                    and elastic trivia, normalizingWhitespace over a
                    SyntaxLayout; withChangedText and the changes between
                    trees; SyntaxReference; '@syntax' on a
                    union writes a language's kinds, typed views, green
                    factories with fixed tokens, 'with's, a visitor and a
                    rewriter
Sable.Concurrency   Channel and ThrowingChannel (unbounded, or bounded with
                    a full mode: wait — the sender's backpressure — or
                    drop oldest, newest or the write; close(error:);
                    cancellable sends and receives), Broadcast, Watch,
                    Oneshot, AsyncStream and AsyncThrowingStream (make,
                    buffering policy, onTermination), merge (of two or
                    three), combineLatest, switchToLatest, mapConcurrent
                    and flatMapConcurrent (a limit, in order or not),
                    debounce, throttle, timeout, chunked(maxCount:orEvery:),
                    sample; BroadcastSubject (replay) and
                    CurrentValueSubject; dataflow blocks — BufferBlock,
                    TransformBlock, TransformManyBlock, ActionBlock,
                    BatchBlock, BroadcastBlock, JoinBlock — linked with
                    predicates and limits, unlinked, bounded (a send waits: the
                    producer's backpressure), parallel in order or not,
                    completion and faults passed along the links, and a
                    faulted target faulting what feeds it; ObjectPool
                    (a cell a thread in front of a shared stack; Lease,
                    move-only; PoolPolicy, Resettable; leases tracked
                    with where they were rented) and AsyncPool (made
                    asynchronously, at most so many, rents waiting in
                    turn and for a time, idle timeout and maximum
                    lifetime on a Clock, validation, drained as it closes: what an
                    HTTP client's connections need),
                    Mutex RwLock (each tried, and timed: glibc's
                    pthread_mutex_clocklock, elsewhere a condition the
                    release wakes, runtime/locks.c; an RwLock's writer goes
                    before readers that come after it, and the readers that
                    wait as a write ends before the next writer)
                    Condition Semaphore Barrier (phase
                    action, participants joining and leaving)
                    CountdownLatch (add, reset) ManualResetEvent
                    AutoResetEvent Once Lazy, AsyncMutex AsyncSemaphore,
                    BlockingQueue (bounded or not, completed, consumed
                    by a for loop),
                    Thread (spawn, scope, park, blockOn), JoinHandle,
                    ThreadLocal, TaskLocal, TaskLocals (captured, run
                    elsewhere; a dataflow block's work has its maker's),
                    parallelFor parallelInvoke
                    parallelForEach, an array's and a range's parallel,
                    parallelModify parallelSplit parallelSort (§6.7),
                    ConcurrentDictionary (sharded)
                    ConcurrentQueue (lock-free) ConcurrentStack
                    ConcurrentBag (striped by thread),
                    CancellationTokenSource/CancellationToken (handlers,
                    linked, cancel(after:), cancel(when:),
                    withCancellation), Promise,
                    Continuation (checked; a leak traps in debug),
                    withTimeout, race, whenAll/whenAny/whenEach,
                    withDiscardingTaskGroup (children let go of as they
                    finish) and its throwing form,
                    Task.sleep(for:) and (until:), Interval, TestClock; each, and
                    the timed operators and cancel(after:), on any Clock
                    (Task (isFinished, isCancellationRequested),
                    TaskGroup, WaitList, LocalExecutor, LocalTaskGroup, AsyncSequence with map,
                    filter, compactMap, flatMap, prefix, dropFirst,
                    drop(while:), enumerated, scan, chained, distinct,
                    chunks(of:), windows(of:), reduce, forEach,
                    first(where:), last(where:), single, contains,
                    allSatisfy, count, min and max (by:, byKey: and using:
                    too), grouped(by:), suffix, collect and zip,
                    Atomic<T>, AtomicReference<T> (epoch-reclaimed) and
                    OnceCell are Sable.Core's: an Atomic's cell is Core's
                    raw memory)
Sable.Time          Instant Duration (checked, saturating, ISO 8601),
                    Clock: MonotonicClock SuspendingClock SystemClock;
                    ElapsedClock, Stopwatch, measure; UtcDateTime (the moment),
                    Date TimeOfDay LocalDateTime (civil), UtcOffset
                    OffsetDateTime, TimeZone (IANA, TZif, POSIX rules)
                    ZonedDateTime, Period, Weekday Month, Disambiguation;
                    .NET custom/standard patterns, RFC 3339, RFC 2822,
                    ISO 8601, RFC 9557
Sable.Transactions  Transaction (the ambient one a task-local, scope with
                    TransactionScopeOption Required, RequiresNew, Suppress,
                    IsolationLevel, a timeout on any Clock; made by hand,
                    run, commit, rollback), TransactionResource (two-phase
                    commit: prepare, commit, rollback, inDoubt,
                    commitSinglePhase; Volatile and Durable), UnitOfWork
                    (below)
Sable.Data          the database provider interface (ADO.NET's
                    System.Data.Common, Go's database/sql): DataDriver and
                    DriverConnection, DriverResult, DriverStatement (what a
                    driver implements); DataDrivers (by name); Connection
                    (execute, query as a RowStream or as Serializable
                    types, queryFirst, executeBatch, prepare,
                    begin/transaction, cancellation), StatementRunner (the
                    same of a DataSource and a PreparedStatement),
                    DataTransaction
                    (savepoints, withSavepoint; enlisted in an ambient
                    Transaction, one phase or two), PreparedStatement,
                    Statement and Parameter (by place or by name),
                    DataValue, Row and RowDecoder, Column, DataError with
                    SqlState and DataErrorKind, ConnectionString,
                    TransactionOptions; DataSource (pooled on AsyncPool,
                    PoolOptions); TestDriver, scripted, in memory (below)
Sable.Process       Command (program and directory by text or
                    path, arguments, rawArgument, environment, all of
                    which can be read back, streams;
                    detached, processGroup, noWindow, userId, groupId,
                    user(_:password:), priority, affinity, terminal; spawn,
                    output, status), Child (piped
                    streams, wait, tryWait, kill, kill(tree:), signal,
                    signalGroup), ExitStatus, Signal, Signals (on, handle,
                    raise), Process (run, open, openCommand, exit, abort,
                    list, find), RunningProcess (id, parent, name, path,
                    arguments, start, user, CPU, memory, threads,
                    priority; refreshed, kill, signal, wait)
Sable.Hosting       ApplicationBuilder and Host (services started in order,
                    run side by side and stopped in reverse within a
                    timeout; signals; failure policies), HostedService,
                    ApplicationLifetime, recurring jobs (CronExpression,
                    intervals, overlap policies), HostClock (any Clock),
                    Systemd (sd_notify), WindowsService; HealthChecks
                    (HealthCheck, reports), publishers of a worker's health
                    (addHealthChecks, HealthCheckPublisher,
                    LogHealthCheckPublisher)
Sable.CommandLine   ArgumentParser (options, flags, arguments by position,
                    subcommands; environment fallbacks, defaults, choices,
                    response files; help, usage, --version; errors that
                    suggest what was meant; aliases, hidden ones, actions
                    and run, styled help; completion scripts for bash, zsh,
                    fish and PowerShell), ParsedArguments, ArgumentToken;
                    ParsableCommand, which @commandLine derives from a
                    struct's fields;
                    ProgressBar, ProgressGroup, ProgressUnit, ProgressTarget (bars redrawn
                    in place on a terminal, nothing elsewhere)
Sable.Configuration ConfigurationBuilder and Configuration (providers layered,
                    case-insensitive keys, reload, changes, watch, debugView),
                    ConfigurationSection.bind (Serializable), providers of
                    files (TOML, JSON, YAML, .env), the environment, the
                    command line, memory and UserSecrets; Options,
                    OptionsMonitor, ServiceCollection.configure
Sable.DependencyInjection
                    @injectable and @container (a graph checked and made as
                    it is compiled); ServiceCollection (singleton, scoped,
                    transient; keyed, open generics; checked as it is built),
                    ServiceProvider, ServiceScope; Autofac's decorators,
                    @interceptable proxies, Owned, Factory, KeyedServices,
                    Meta, tagged scopes and scopes of their own registrations,
                    addAll(conformingTo:) over a module's InjectableTypes
Sable.Mediator      Mediator (send, publish, stream): Request and
                    RequestHandler, Notification and NotificationHandler
                    (PublishStrategy: one by one or all at once),
                    StreamRequest and StreamRequestHandler,
                    PipelineBehavior and StreamPipelineBehavior, all
                    registered in a ServiceCollection by type
                    (addMediator, addRequestHandler,
                    addNotificationHandler, addStreamHandler,
                    addPipelineBehavior, addStreamPipelineBehavior)
Sable.Caching       MemoryCache (capacity, LRU or W-TinyLFU, expirations,
                    getOrCreate made once, statistics, metrics),
                    DistributedCache, MemoryDistributedCache, HybridCache
                    (two levels, CBOR, tags)
Sable.Validation    Validator and Rules over key paths, compiled to
                    CompiledRules that tasks share, FieldRules' built-in
                    and custom rules, rule sets, MessageCatalog,
                    @derive(Validatable), ValidationResult, ProblemDetails
                    (RFC 9457), validatedOptions
Sable.Localization  Fluent resources (FluentResource), ResourceBundle (one
                    locale's, plural and select by Sable.Globalization),
                    Localizer (fallback chains; embedded or loaded from a
                    directory), LocalizedString, RequestLocalization
                    (query, cookie, Accept-Language; its middleware is
                    Sable.Web.Localization's); @localizable, typed
                    accessors checked as the program is compiled
Sable.RateLimiting  RateLimiter: ConcurrencyLimiter, TokenBucketRateLimiter,
                    FixedWindowRateLimiter, SlidingWindowRateLimiter
                    (queues oldest or newest first, cancellation, a
                    lease's retryAfter), ChainedRateLimiter,
                    PartitionedRateLimiter (idle partitions let go)
Sable.Resilience    ResiliencePipeline and its builder: retry (backoff,
                    decorrelated jitter), circuit breaker, timeout, rate
                    limiter, hedging, fallback, chaos; ResilienceEvent
                    (a listener, span events, metrics); ResilienceHandler
                    and the standard HTTP pipeline
Sable.Web.Server    HttpServer (Kestrel): endpoints of TCP or Unix sockets,
                    or of sockets systemd gave (ServerEndpoint), HTTP/1.1
                    (pipelining, chunked bodies and trailers, Expect:
                    100-continue, upgrades), HTTP/2 (prior knowledge or
                    ALPN; flow control, stream limits, rapid-reset and
                    flood limits), HTTP/3 over Sable.Net.Quic (offered by
                    Alt-Svc) and TLS (ALPN, SNI's certificates,
                    ServerCertificates reloaded); bodies streamed both
                    ways, a file's sent by the system (sendfile);
                    HttpServerLimits; a HostedService that drains its
                    connections as the host stops; the client's codecs
                    (Sable.Net.Http)
Sable.Web           WebApplication and its builder (a host and a server),
                    Router (a trie of RouteTemplates: constraints, optional
                    and catch-all parameters, names and URLs, ambiguity
                    found at start), Middleware, EndpointFilter, RouteGroup,
                    WebSocket endpoints (`webSocket`, `acceptWebSocket`:
                    HTTP/1.1's upgrade and HTTP/2's extended CONNECT,
                    origins, keep-alive), server-sent events
                    (`TypedResults.serverSentEvents`, `lastEventId`),
                    RequestContext (route values, query, cookies, services
                    of a scope per request, items), handlers bound by their
                    parameters' types (FromRequest: RouteValue, one for each
                    of the route's values in order, or the router refuses it,
                    Query, JsonBody, FormData, Body, Service, …), WebResult and
                    TypedResults, Results, ProblemDetails (Sable.Validation's)
                    and content negotiation, MultipartReader (streamed parts,
                    limits); the standard middleware (below, "Middleware");
                    controllers (@controller, found at compile
                    time): ControllerAction, ActionContext, ActionFilter,
                    ActionResult, ResponseFormat (JSON, XML), ApiVersion
                    and ApiVersioning, conventions;
                    TestServer and TestApplication (an application tested
                    in memory through HttpClient, its services and
                    configuration changed, cookies, WebSockets, or on a
                    port)
Sable.Web.Grpc      gRPC services on Sable.Web (below): GrpcService (the
                    protocol `@protobuf(server: true)` generates a service's
                    protocol from), `mapGrpcService`, GrpcMethod of each
                    kind, GrpcContext (metadata, the response's headers
                    and trailers, deadline, cancellation),
                    GrpcRequests and GrpcResponseWriter,
                    GrpcServerInterceptor, GrpcServiceOptions,
                    GrpcHealthService (grpc.health.v1's Check and Watch),
                    GrpcReflectionService (grpc.reflection.v1 and v1alpha:
                    services, files by name, symbol or extension, with
                    what they import, from `grpcFiles()`), and gRPC-Web
                    calls answered in their mode. Not yet: descriptor.proto
                    served by reflection
Sable.Web.Localization  RequestLocalizationMiddleware: the locale of each
                    request (Sable.Localization's RequestLocalization), and
                    the context's localizer and localize
Sable.Web.Logging   RequestLoggingMiddleware, one event of each request in a
                    Sable.Logging pipeline, and RequestLogContext, what its
                    handlers add to it
Sable.Crypto        HashFunction and Digest: SHA-2, SHA-3, BLAKE2b, BLAKE3,
                    Insecure.Md5 and Sha1, and the cipher Insecure.Rc4;
                    SHAKE; Hmac, KMAC; Hkdf, CounterKdf (SP 800-108), Pbkdf2,
                    Scrypt, Argon2id; PasswordHash (PHC strings); AesGcm,
                    AesCcm, ChaCha20Poly1305, XChaCha20Poly1305
                    (AuthenticatedCipher, SealedBox); EncryptingWriter and
                    DecryptingReader; AesKeyWrap;
                    Hazmat.AesCbc, AesCtr, AesCfb, AesEcb and
                    ChaCha20;
                    SymmetricKey, SecureRandom, constantTimeEquals,
                    secureZero; Ed25519, ECDSA (P-256, P-384, P-521,
                    secp256k1, brainpool's r1 curves) and RSA
                    (PSS, PKCS #1 v1.5) signatures, RSA encryption (OAEP,
                    PKCS #1 v1.5), X25519 and ECDH, keys in PEM, DER (SPKI,
                    PKCS #8, encrypted PKCS #8, PKCS #1, SEC 1) and JWK;
                    against a quantum computer, MlKemPrivateKey (FIPS 203:
                    ML-KEM-512, 768, 1024) to agree on a secret,
                    MlDsaPrivateKey (FIPS 204: ML-DSA-44, 65, 87) and
                    SlhDsaPrivateKey (FIPS 205, its twelve sets) to sign,
                    and the hybrids of ML-KEM-768 and X25519,
                    X25519MlKem768PrivateKey (TLS's) and XWingPrivateKey
                    (X-Wing): in PKCS #8, ML-KEM's (RFC 9935) and ML-DSA's
                    (RFC 9881) keys as a seed, expanded, or both read,
                    and written as the seed where there is one, SLH-DSA's
                    (RFC 9909) as its bytes; the hybrids' as raw bytes;
                    HpkeSender and HpkeRecipient (HPKE, RFC 9180, its base
                    and pre-shared key modes: X25519, P-256, P-384, P-521
                    and X-Wing, with AES-GCM or ChaCha20-Poly1305);
                    PasswordEncryption (PBES2); SecretStore (the system's
                    store of secrets)
Sable.Crypto.Jose   JsonWebKey and JsonWebKeySet (RFC 7517, RFC 7638
                    thumbprints; members that are not known kept and
                    read by name, x5c by `certificates`), JsonWebSignature (RFC 7515, every form),
                    JsonWebEncryption (RFC 7516: RSA1_5, RSA-OAEP, dir,
                    AES and AES-GCM key wrap, ECDH-ES, PBES2; AES-GCM and
                    AES-CBC-HMAC; for one key, or one content for several,
                    `encrypt(_:for:encryption:)`), JsonWebToken, JwtClaims and
                    JwtValidator (RFC 7519, RFC 8725's checks);
                    OpenIdConfiguration (OpenID Connect Discovery 1.0,
                    the issuer checked) and JsonWebKeySetCache (an
                    issuer's JWKS kept for its max-age, fetched again for
                    a 'kid' it has not, at most once an interval, a stale
                    set served while a new one is fetched, for an hour at
                    most (maximumStaleAge); over
                    Sable.Net.Http, core as this is); CoseKey, CoseKeySet,
                    CoseSign1, CoseSign, CoseMac0, CoseMac, CoseEncrypt0
                    and CoseEncrypt (RFC 9052, RFC 9053, RFC 8230: ECDSA,
                    EdDSA, both by RFC 9864's names too, as in JWS, a key
                    for the old name serving the new; RSA, HMAC, AES-MAC, AES-GCM, AES-CCM,
                    ChaCha20-Poly1305; recipients direct, by AES key wrap
                    or RSA-OAEP; Partial IVs)
Sable.Crypto.X509   Certificate, CertificateVerifier (RFC 5280 paths, name
                    constraints, host names, revocation lists, OCSP's
                    responses), TrustStore
                    (the system's stores), CertificateBuilder,
                    CertificateRequest, CertificateRevocationListBuilder,
                    Pkcs12 (and PEM bundles),
                    CmsSignedData, CmsEnvelopedData, TimestampRequest,
                    TimestampResponse and TimestampToken (RFC 3161), both
                    sides of it, OcspRequest and
                    OcspResponse (RFC 6960), a responder's side with them
Sable.Crypto.Revocation
                    RevocationChecker (responders, revocation lists and
                    missing issuers asked over HTTP by a client that is
                    given, what is done where nobody answers told by the
                    caller, RevocationOptions its limits), over
                    Sable.Net.Http, which imports Sable.Crypto.X509
Sable.Crypto.DataProtection
                    DataProtector (purpose-scoped AES-GCM payloads naming
                    their key, purposes in a hierarchy),
                    TimeLimitedDataProtector; KeyRing (rotation, revocation,
                    refresh), KeyRepository (DirectoryKeyRepository, on
                    disk or an InMemoryFileSystem), KeyEncryptor
                    (SecretKeyEncryptor, PasswordKeyEncryptor)
Sable.Security      Claim, ClaimType (OIDC names, .NET's URIs), Identity
                    (scheme, name and role types, acting party), Principal
                    (identities; current per task: Principal.with),
                    ClaimMapping (a token's JSON claims: Entra ID, Auth0,
                    Keycloak), ClaimsTransformation, ClaimRenaming; Policy
                    (and, or, not; roles, claims, schemes, checks, named
                    requirements), Authorizer, ResourceHandler,
                    AuthorizationResult (why denied); UserManager (accounts
                    in a UserStore, passwords, second factors, roles in a
                    RoleStore, Lockout, a SignInThrottle, passkeys by a
                    RelyingParty; "User accounts", below), each challenge and code good once by a
                    SingleUseStore (MemorySingleUseStore, one process's;
                    servers that share a key share a store);
                    AuthenticatorMetadata (the FIDO Metadata Service's
                    MetadataBlob, its signature checked, and
                    MetadataStatements, with the SkippedMetadata that could
                    not be read: RelyingParty.metadata holds a passkey's
                    attestation to what it says of the authenticator's
                    model, revocations too); Totp (RFC 6238)
Sable.Diagnostics   Logger (structured, with the current span's ids;
                    Logger.Of<T>, of T's name, which a container injects
                    through Sable.DependencyInjection; scopes in a
                    task-local; sensitive fields and a Redactor; a
                    LogSampler), LogSink (ConsoleSink with Simple- or
                    SystemdLogFormatter, InMemoryLogSink, BufferingSink;
                    a record is one line, its control characters escaped
                    by LogText;
                    Sable.IO's FileLogSink, rolled by size;
                    Sable.Serialize.Json's JsonLogFormatter; Sable.Hosting's
                    JournalLogSink, systemd's journal by its native
                    protocol; OtlpExporter, below),
                    LoggerFactory and LogFilters (by
                    category; Sable.Configuration's from `Logging:LogLevel`),
                    LogMessage (a template read once, nothing made below
                    its level; a literal one checked as the program is
                    compiled, and `@logMessage` functions, whose level
                    is a constant and whose placeholders are their
                    parameters, `@sensitive` ones redacted, by the
                    kind of data that `as:` says),
                    Backtrace and its BacktraceFrame, Panic,
                    Task.catchingPanic, Debugger; tracing: Tracer (withSpan,
                    startSpan, a parent a SpanParent), Span (made current
                    by withCurrent),
                    SpanContext (W3C traceparent),
                    TextMapPropagator (TraceContextPropagator, B3Propagator,
                    JaegerPropagator, CompositePropagator), Baggage (W3C,
                    a task-local), Tracing (listeners, the current span as
                    a task-local), SpanListener, SimpleSpanProcessor and
                    BatchSpanProcessor (a bounded queue that drops and
                    counts), Sampler (AlwaysOn, AlwaysOff, TraceIdRatio,
                    ParentBased), SpanLimits, SpanExporter
                    InMemorySpanExporter; metrics: Meter (until its close),
                    Counter UpDownCounter Histogram (explicit or exponential
                    buckets, by name by `Metrics.setBuckets`, `*` and `?` in it) Gauge and
                    observable ones, MetricReader MetricExporter MetricData,
                    Exemplar and ExemplarFilter; Instrumentation (what the
                    library records of itself, its propagator,
                    suppression); ConsoleExporter (below); SelfLog (what
                    logging and telemetry say of their own failures);
                    Severity (a validation's failure, a compiler's
                    diagnostic)
Sable.Diagnostics.OpenTelemetry
                    OpenTelemetry's SDK over Sable.Diagnostics (below):
                    OpenTelemetry.configure and OpenTelemetryOptions (the
                    OTEL_* variables), Resource (detected: service,
                    process, host, OS, container, Kubernetes, the clouds
                    from their environments), OtlpExporter (OTLP/HTTP
                    protobuf or JSON of spans, metrics and logs, gzip,
                    headers, retries, a queue for each signal; a span and
                    metric exporter and a log sink), Otlp and OtlpJson (the messages), OtlpProtocol,
                    MetricView, MetricTemporality (cumulative, delta, low memory),
                    OtlpCompression, OpenTelemetryProblem (a setting passed
                    over, or what a collector did not take and why, told to
                    `onProblem`: SelfLog or standard error, once a minute
                    of a kind, unless set), PrometheusText (the text format and
                    OpenMetrics'; Sable.Web's scraping endpoint)
Sable.Logging       A structured pipeline, Serilog's shape (below):
                    LoggerConfiguration (levels and overrides, a
                    LevelSwitch, enrichers, filter expressions,
                    destructuring, sub-loggers, sinks each batched on a
                    task of its own, a DurableLogBuffer) and its
                    LogPipeline; MessageTemplate, LogEvent, LogValue,
                    LogContext; formatters (output templates, CLEF, JSON,
                    ECS, OpenTelemetry's); sinks: console, rolling file,
                    syslog (RFC 5424, UDP and TCP), a Sable.Diagnostics
                    LogSink
Sable.Logging.Http  The pipeline's sinks that send by HTTP: SeqSink,
                    ElasticsearchSink, LokiSink, SplunkSink, OtlpEventSink
Sable.Logging.Configuration
                    The pipeline from a configuration's section, JSON or
                    TOML: LoggerConfiguration.from, LogSettings and
                    LogSinkArguments; a host's useLogPipeline
Sable.Testing       @test @bench; assert, assertEqual and the like; expect and
                    require, which show their expression's parts; requireAll;
                    expectEquivalent (deep, by path), expectAll,
                    expect(_:containsInOrder:), expectClose,
                    expect(within:); expectThrows; @mockable and its matchers;
                    expectPanic and expectExit (death tests); assertSnapshot;
                    forAll, Arbitrary and Gen (property tests); Fixture and
                    FixtureLifetime, TestContext, skip; Bencher,
                    BenchStatistics, MannWhitney, BenchComparison
Sable.Interop       C's types by name (CInt, CLong, CChar, CSize, CWChar),
                    CStr, CWStr, CString, withCString, withWideCString,
                    withCStrings, CFunction and cFunction, CCallback,
                    withCallback, DynamicLibrary (open, symbol, function,
                    variable, address), LibraryVariable, OwnedFd,
                    OwnedHandle (Windows); CppError (what a C++ function
                    of `sable bindgen --cpp` threw); PluginContext (a Sable
                    library loaded and unloaded as the program runs, §6.3)
                    and HotReload (functions given new bodies); on Apple's
                    systems ObjCRuntime (classes, selectors, messages:
                    ObjCObject, ObjCClass, ObjCSelector, ObjCProtocol),
                    ObjCClassDefinition and ObjCType
Sable.Generators    what a source generator is written with: a
                    GeneratorRequest's Declarations, and the Output it
                    writes (docs/08)
Sable.Build         the manifest's types, which a `package.sb` is written
                    with: Package, Target, Profile, Dependency, Workspace
                    and the rest, and BuildScript, Condition and Tool
                    (docs/05 §5.2)
```

What reflection reads (§6.3) is Sable.Core's.

Each module is **core** or an **extension**, as `lib/package.sb` lists them
(`modules: [.core("Sable.IO"), .extension("Sable.Hosting"), ...]`), the one
list the compiler reads and the one that says which are extensions. A core
module never imports an extension, directly or through another (S3239), so a
conformance joining the two lives in the extension:
Sable.DependencyInjection makes `Logger.Of` `Injectable`.

A program has the modules it reaches by its imports, of the standard library
and of every other package it depends on: what no file of its own imports,
directly or through another module, is not in it, and none of its globals is
set up as it starts (#6518; docs/05 §5.4, "What a program is made of"). So a
library may be as wide as this one, in modules, at no cost to a program that
uses a part of it.

### Naming a type at a call

A library function whose type parameter no other argument fixes takes it
as a metatype, `_ type: T.Type`, not as an explicit type argument
(`f<T>()`, which the language allows, SYNTAX.md §12) nor from the result
alone. A metatype costs nothing (a constant in a specialized instance, the
metadata the callee needs anyway in an unspecialized one) and does what a
type argument cannot: it opens a `Type` known only at run time
(`Json.decode(t, from: text)` with `t: Type`), it names one parameter and
leaves the others to be inferred (`withThrowingTaskGroup(of: Int.self) {...}`
infers the group's result), and it is an argument like any other, labeled
and placed where it reads.

Its label says what the type is to the call:

- `_` where the type is what the call is about: `Json.decode(_:from:)`,
  `container.resolve(_:)`, `TypeInfo.of(_:)`, `body.json(_:)`,
  `table.column(_:)`.
- `as:` for a value read, reinterpreted or looked up as the type:
  `RawPtr.load(as:)`, `Array.reinterpreted(as:)`, `reader.integer(as:)`,
  `arguments.value(_:as:)`, `library.variable(_:as:)`,
  `client.getJson(_:as:)`, `any.unpack(as:)`.
- `of:` for the type of the elements or children: `withTaskGroup(of:_:)`,
  `TypeInfo.attributes(of:)`, `meter.counter(_:of:)`,
  `Json.elements(of:reading:)`, `quantizer.image(of:)`.
- `to:` for a conversion: `RawPtr.cast(to:)`, `Image.converted(to:)`.
- The role, where a function takes the types of a closure's parts:
  `withContinuation(returning:throwing:_:)`, `factory(_:taking:)`.

Inference from the result alone is kept for `StringProtocol.parse()`, whose
result is nearly always annotated (`let port: Int = try text.parse()`), and
for code inside a module; anywhere else the result's type is a metatype
argument. Where `parse()`'s result is not annotated, `text.parse<Int>()`
names it.

### Looking a value up by its name or number

Where a type is a list of values that a standard names or numbers, a value is
found by its name with `named(_:)` and by its number with `numbered(_:)`,
each none for one that is not in the list: `CodePage.named("latin1")`,
`CodePage.numbered(1251)`, `Calendar.named("gregory")`,
`Script.named("Cyrl")`, `Month.numbered(12)`, `TlsGroup.numbered(0x0018)`,
`JwsAlgorithm.named("ES256")`, `CoseAlgorithm.numbered(-7)`. A type with a
case for every other value has that one in place of none
(`Signal.numbered(61)`, `KeyOperation.named(_:)`). `of` makes a value from
its parts (`Date.of(year:month:day:)`) or reads one of any content
(`Locale.of(_:)`).

### Flushing, closing, stopping and shutting down

What ends a thing, or sends on what it holds, has the same name everywhere,
and a name says whether the call waits:

| Name | Means |
|---|---|
| `flush()`, not `async` | what is held back is handed on now, to the system, a sink or a queue; nobody waits for a network or a task: a `Writer`'s, a `LogSink`'s, a `SpanExporter`'s, a processor's |
| `flush(timeout:) async -> Bool` | everything given before is sent, or given up on, as the call returns; false where the timeout passed first or the object had been shut down, and what is left is still being sent: `LogPipeline`, `OtlpExporter`, `OpenTelemetry` |
| `flushNow(timeout:) -> Bool` | the same, blocking the thread, for code that is not `async` |
| `shutdown(timeout:) async` | the end, after a flush: nothing more is taken, and the tasks are over as it returns; what the timeout leaves unsent is given up on and counted. Again, it does nothing. Without `async` where nothing is waited for: `MetricReader`, `BatchSpanProcessor` |
| `stop(cancellation:) async` | what runs is ended and waited for, until the token is canceled, which cuts it off: a `HostedService`'s |
| `requestStop()` | asks for the end and returns; who waits for it waits for something else (`lifetime.stopped`) |
| `close()` | a handle is given back at once: a file, a socket, a channel, a `Meter` |
| `cancel()` | a registration, or work under way, is taken back |

A timeout is 30 seconds unless given, and `none` is as long as it takes.
`OtlpExporter` is a `LogSink` and a `SpanExporter` as well, whose `flush()`
does not wait, so its `flush(timeout:)` is always given the timeout.

### Errors, progress, events and randomness

What Sable.Core has, and has decided not to have, of .NET's `System`
beside the collections (#598):

- **Several errors as one:** `AggregateError`, whose `errors` are every
  one and whose `source` is the first; `flattened()` takes the groups in
  it apart. The parallel loops and task groups still throw their first
  error: they are typed (`throws(E)`), and an AggregateError of them would
  make every caller's error `any Error`. Work that goes on past failures
  gathers them and throws one AggregateError itself.
- **Progress:** `Progress<T>`, a closure behind `report(_:)`, run on the
  thread that reports. There is no synchronization context for it to post
  to, as .NET's has: the closure hands the value on where it must.
- **Ignore-case comparers:** `Comparator<String>.ignoringCase()` orders,
  and a key type of the program's own hashing by
  `String.hashIgnoringCase(into:)` tells apart (Dictionary's doc comment has
  one), both by `compare(_:options: .IgnoringCase)`'s simple case folding.
  The hash folds as it goes and allocates nothing for a key.
- **The default random source:** `ThreadRandomNumberGenerator`, each
  thread's xoshiro256** (.NET's `Random.Shared`'s algorithm), seeded from
  the system the first time the thread draws: every `random` function
  given no generator draws from it, with no system call and no lock.
  `SystemRandomNumberGenerator` stays what secrets come from, and the
  library's own secrets ask it by name (UUID, temporary file names).
  `randomElements(count:)` is .NET's `GetItems`.
- **Decided: no synchronous event type.** .NET's `event` is multicast
  delegates in the language; Sable's equal is a closure, and a list of
  them is an array. The library's few lists of listeners
  (`CancellationToken.register`, `Events.addListener`, the host's
  `onStopped`) each need what a general type would not give them — a
  lock, a registration that removes itself, an order across tasks — and
  UI (#359) has reactive state of its own, not events. A type is added
  when a second user needs the same list as another.
- **Decided: errors capture no backtrace.** A throw is a return (§6.6):
  nothing walks the stack, and capturing one at every throw would cost
  every error, caught or not, what .NET pays only because its throw
  unwinds anyway. An error that wants its place stores a `Backtrace`
  (Sable.Diagnostics) it captures where it is made; a panic and an error
  that leaves `main` print one with `SABLE_BACKTRACE` set.

### Benchmarks

A benchmark (`@bench`, docs/05 §5.1) takes a `Bencher` and gives its `iterate`
what to measure; without one, its whole body is timed:

```sable ignore
@bench(arguments: [64, 65536], tags: ["hash"])
fn digest(_ b: Bencher, _ size: Int) {
    let bytes = U8[](repeating: 7, count: size)
    b.bytesPerIteration = size
    let last = b.iterate { Sha256.hash(bytes) }
    b.check("\(last.bytes[0])")
}
```

- `iterate(body)` and `iterateAsync(body)` give what the body returned last.
  An error the body throws ends the measuring and is passed on; a `@bench`
  function may throw it, which is the benchmark's failure.
  What it returns is kept from the optimizer by `blackBox`, as the body is;
  a body that does the same thing to the same input many times over should
  put a `blackBox` in its own loop too, or link-time optimization may work a
  pure function out once.
- `iterate(setup:_:batch:cleanup:)` makes each iteration a value of its own,
  given `inout`, `batch` of them at a time, untimed.
- `bytesPerIteration` and `itemsPerIteration` add a throughput;
  `operationsPerIteration` divides what is reported by what the body does.
- `check(text)` says what was computed: the same wherever it is run.
- `BenchStatistics` (Tukey's fences, Student's t), `MannWhitney` and
  `BenchComparison` are the arithmetic, of any samples; `BenchSchedule` which
  runs there are to be, without a clock.

### Tests

A test (`@test`, docs/05 §5.1) is written with `Sable.Testing`:

- `assert`, `assertEqual`, `assertEqualText` and `fail` end it, saying why.
  Two texts of several lines, a snapshot's too, are shown as the lines that
  differ and three either side: a mark says how many equal ones are left out,
  and which, and a last line with no line break is said to have none.
  `expect(condition)` fails it and goes on, so that one run says all that does
  not hold; `require(condition)` fails it and ends it, and `require(optional)`
  gives the value there is. Both say what the condition was written as and
  what each part of it was, and where the sides of an equality differ:

  ```
  expectation failed: names.count == 3 (NamesTests.sb:12)
      the values differ
         left: 2
        right: 3
               ^ first difference at character 0
      names: ["Ada", "Grace"]
  ```

  A value is shown as `:?` writes it, but an object met again in it is not
  written out again, `Node(...)`: objects that link back to one another (a
  node, its parent, the graph both are in) would otherwise grow by all the
  ways between them, to megabytes for a few dozen. `print` and `:?` write an
  object wherever they meet it, eight levels deep. One longer than 2,000
  characters is cut, and says of how many; of two long ones that differ, what
  is around the first difference is shown (#1721).

  That is a parameter's doing whose default is `#expression` (SYNTAX.md §18):
  the argument is worked out once, as it would be, and may throw and await.
  Where the sides are made of parts, the parts that differ are said by their
  paths too (`[0].price: left 10, right 12`). A message is an `@autoclosure`,
  worked out only where the expectation is not met. There is one way to say
  each thing: the condition is ordinary code (`==`, `<`, `contains`,
  `isEmpty`, a regex's `isMatch`), so there are no matchers beside it — no
  `toEqual`, `toBeGreaterThan` — and what follows says more than a
  condition's parts could:
  - `expectEquivalent(got, expected) { $0.exclude(\.id); $0.ignoresOrder = true }`
    compares two `Debug` values part by part, by their debug descriptions read
    back (a case and its payload, a struct's fields, arrays, dictionaries by
    key, a set's elements in no order), and says each part that differs by its
    path: `orders[2].lines[0].price: got 12, expected 10`. A path to leave out
    is a key path or text, `lines[*].id` or `**.id`; one that names no part is
    itself a failure. Text that no source would write is compared whole.
  - `expectAll(values) { predicate }` says which elements it does not hold of;
    `expect(values, containsInOrder: [...])` which is missing after which;
    `expectClose(a, b, within:)` how far apart they are.
  - `expect(within: duration, clock:) { … }` fails when the body takes longer,
    by the clock given (a `TestClock` makes it no matter of the machine).
  - `expect("message", noLeaks: { … })` fails when an object the body made
    outlives it, and names the cycle that keeps it; a body that waits may leak
    a task or a stream.
  - `requireAll("name") { … }` is soft assertions: every expectation in the body
    is looked at, and then the test ends if any was not met.
- `expectThrows(E.self) { … }` gives the error thrown, `expectThrows(error)`
  wants that very one, `expectThrows(saying: "text")` one that says that,
  `expectThrows { … }` any, `expectNoThrow` none; each has an async form.
- `@mockable` on a protocol writes `Mock<Name>`, a final class that conforms
  to it (and to those it refines): Moq's and mockall's, made by a source
  generator (docs/08) as Sable has no run-time proxies. Its `on` names the
  calls of a member that `Matcher`s match — `.any` (the default), `.equal(x)`,
  `.matching { … }`, `.equivalent(to:)`, `.not(m)`; or values alone, where
  every parameter is Equatable, an optional or an array of such included (a
  tuple is not Equatable, and takes a matcher) — to stub them,
  `.returns(v)`, `.throwing(e)`, `.does { arguments in … }` (which may wait),
  answered in turn, the last
  again. Of a method overloaded by its parameter's type, a value says which,
  or a matcher with its type, `on.get(Matcher<Int>.any)`: `on.get()` and
  `on.get(.any)` are ambiguous. And to verify them, `.verify(.once)` with `Times`, `.arguments`,
  `verifyInOrder(...)` across mocks and `verifyNoOtherCalls(mock)`;
  `mock.recorder.clear()` forgets the calls of a test's set-up, and keeps the
  stubs. A property is `on.name` and `on.setName(_:)`. Where the protocol has a
  property `on`, the mock's is `on_`, and where it has that very method
  `setName(_:)`, or a property of that name, the writes are
  `on.setName_(_:)`; one with a property `recorder` or a method `recorder()` cannot be mocked. A loose mock (the default)
  answers what no stub does with the empty value of its type, where it has
  one (none, 0, false, `""`, an empty array, slice, dictionary or set, a tuple
  of such values, and nothing of `Void`); `.Strict` fails the test. A mock is `@immutable`, so Sendable, and may
  be called from any task, by several at once: each call is kept and
  answered once, a stub's answers going to the calls in the order they are
  made, and its body and the matchers are run by the caller, outside any
  lock, so that they may ask and call the mock. They are `@Sendable`: a stub
  that counts has an `Atomic` or a `Mutex`, not a `var`. A protocol that needs a mock but not in the code
  it is declared in can be refined in the tests: `@mockable protocol
  TestGateway: Gateway { }` makes a `MockTestGateway` that is a `Gateway`.
  The mock of a protocol in a type is in that type too, `Checkout.MockStore`
  of `Checkout.Store`. `Self` in a requirement is the mock.
  What cannot be mocked — a static or generic member, an `inout` or
  variadic parameter, a closure that does not escape, an associated type,
  a protocol `private` to its file, which the mock's file cannot name —
  is an error at the declaration.
- A `Fixture` is what tests are run with: `setUp` and `tearDown`, which may wait
  and throw, and how long one lives — `.PerTest`, unless it says `.PerSuite`,
  `.PerCollection` or `.PerPackage`. A `@suite`'s initializer asks for the
  fixtures it needs as parameters, a `@test` function as its own, and a fixture
  those it is made from, which must live as long. (No container is asked: a
  fixture is made by its one initializer, and one that wants Sable.DependencyInjection
  builds a provider in `setUp`.) A suite that is a Fixture has its own around each test.

  A shared fixture is an object in memory, so the tests that share it run in one
  process, one after another, for as long as it lives: nothing is kept alive
  between processes, and nothing needs to be. Each is torn down after the last
  test that shares it, the last made first; a test that failed, threw, was
  skipped or was canceled for its time makes no difference, and what a teardown
  throws fails the last of them. A trap cannot be unwound: it — a failed
  `assert` among them — has the fixtures torn down on another thread while the
  trapped one waits, five seconds at most, and the rest of the tests run in
  another process with fixtures of their own. A process that is killed, or past
  its time and deaf to being canceled, tears nothing down.
- `TestContext.current` is the running test's: its name, tags and which try it
  is, the time it has left, a `cancellation` token for what takes one, `log` and
  `attach`; and, of its failures, how many there are so far (`failureCount`), and
  `onFailure { … }`, which has a closure run once, as the first comes and before
  the fixtures are torn down: for an expectation not met, an error thrown, a trap
  and the time limit alike, but not for a trap the test wants, nor the cases a
  property tries to find the simplest that fails. What a test prints is kept apart from any other's, and shown when it
  fails. (Nothing overrides the locale or the clock for a test: what depends on
  one takes a `Locale` or a `Clock`, and is given `Locale("tr")` or a `TestClock`.)
- Fakes, for what the code under test is given: `TestClock` (Sable.Concurrency);
  `InMemoryFileSystem` (Sable.IO), a `FileSystem` in memory where code takes
  one in place of `DiskFileSystem`, with the disk's errors; `FakeLogger`, a
  `Logger` that keeps what it is asked to log, in an `InMemoryLogSink`, as
  `LogRecord`s (level, name, message, fields) and writes nothing, and
  keeps what the loggers made `with` it log, and a `Logger.Of<T>` made with
  it, under T's name; `FakeRandom`, a
  `RandomNumberGenerator` of the run's seed (`--seed` makes it again), another,
  or a script, that keeps what it drew; `FakeHttpHandler` (Sable.Net.Http), an
  `HttpHandler` an `HttpClient` is given that sends nothing anywhere: it
  answers as it was set up — a status, fields and a body, an error thrown, or
  a closure's response, once or always, for the requests a method and URL
  fit — and keeps the requests it was sent, their bodies read.
- `expectPanic("text") { … }` and `expectExit(status) { … }` run their body in
  a process of its own, the test run again as far as there, and give how it
  ended. Where none can be started — `--in-process`, the interpreter, WASI —
  they are passed by, and say so. An error the body throws, or an `expect` that
  fails in it, fails the test, with its report, and so does an assertion or a
  `require`, but where the text wanted of `expectPanic` is of its report.
- `assertSnapshot(value, named:)` compares with
  `__snapshots__/<file>.<test>.<name>.snap` beside the test's file, the
  test's suite and function in it whichever function asks; a name is given
  once in a test.
  SABLE_UPDATE_SNAPSHOTS=1 (`sable test --bless`) writes it; one that is not
  there is a failure. `sable test` says which no test uses any more, and
  `--bless` removes them (docs/05 §5.1).
- `forAll { (xs: Int[]) in … }` tries a body with a hundred arbitrary values,
  small to large, the same each run unless a seed is given (docs/05 §5.1), and
  shows the simplest it does not hold of, with the seed that makes it again. A value is made from `Choices`, numbers drawn at random
  and kept; a failing one is shrunk by its choices rather than its value (as
  Hypothesis does), so `Arbitrary` is one function, no `shrink` beside it, and
  what `map`, `flatMap` and `filter` make shrinks too. `@derive(Arbitrary)`
  makes a struct of its fields, an enum's case and a union's of its payload,
  coming to an end when it holds its own kind. The built-in types, `Substring`
  (a piece of a longer string), optionals, arrays, dictionaries, sets, ranges,
  closed ones too, `Outcome`, `Deque`, `SmallVec`, `SortedSet`,
  `SortedDictionary`, `FrozenSet`, `FrozenDictionary`, `Duration` and `Instant`
  are Arbitrary; `Gen` is for anything else
  (`Gen.number(in: 0...9).array(count: 1...5)`, or `.set(count:)` and
  `.dictionary(to:count:)`, of that many different ones). `Gen.number(in:)`
  and `Gen.float(in:)` draw much as the types themselves do: both ends of the
  range now and then, 0 where it is in it, and a small distance from the
  simplest, the number nearest 0, as often as a large one, most of them small in
  the first cases (#4157). A body that
  traps is shrunk by running the test again, a process for each case, which
  tears its fixtures down before it ends, whether the case held or not (#4156).
  `--cases-scale <f>` or SABLE_TEST_CASES_SCALE multiplies every `forAll`'s
  `cases`, rounded up (a nightly run's 15×, with the same tests), and is said
  beside the seed in the run's header and in a failure; `maxHeapGrowth:` fails,
  and shrinks, a case whose body leaves more bytes alive than that
  (`Heap.watch`'s `bytes`); SABLE_TEST_TRACE_CASES=1 says each case on
  standard error before it runs. None of them uses the clock.
  `forAll(…, examples: [(0, "")])` tries values of one's own before any is
  drawn, whatever the seed and the scale: what a property failed of once, kept.
  One that fails is said by its number, as it is.
  `Choices(bytes:)` makes a fuzz target's values of its input, each choice
  of as many bytes as it needs: a `@fuzz` function may take any `Arbitrary`
  values (docs/05 §5.1).

### Dictionaries and hashing

`[Key: Value]` is `Sable.Core`'s `Dictionary<Key: Hashable, Value>`
(`lib/Sable.Core/Dictionary.sb`), a struct written in Sable that the
compiler knows only by name: `[K: V]` binds to it (its key checked for
`Hashable` as `Dictionary<K, V>` written out would be), `["a": 1]` calls its
`init(dictionaryLiteral:)`, `d[k]` its subscript, and `for (k, v) in d` goes
through its `Sequence` conformance like any other type's. There is one hashed
map; `Sable.Collections.HashMap` is gone, and `Set` (a value, with union,
intersection and the subset tests, which use the hashes it keeps) is a
dictionary to nothing underneath.
The built-in `T[N]` holds exactly `N` elements inline and `T[..N]` up to `N`
and no more; `SmallVec<T, N>` keeps `N` elements inline in a `T[..N]` before
it moves to the heap. Inline arrays' elements are where the value is (docs/02
§2.5), so none of the three allocates within its room
(`benchmarks/library/small-vec`). There is no `List`, `Stack`, `ArrayVec` or
`InlineArray` type: the arrays are them (#1168).

- **Layout.** An array of entries (key, value), a removed one leaving a hole
  that the next key added fills, and beside it one array of 32-bit words: a
  power of two of slots, at most half of them used, each empty (-1) or an
  entry's position with bits of its hash above it, as many as the position
  leaves of 31, then each entry's hash, or for a hole which one is filled
  after it. Four bytes a slot, so that the index of a large dictionary is in
  cache twice as often. A probe starts where the hash's bottom bits say and
  moves one slot at a time, comparing the stored hash bits before any key —
  SwissTable's metadata filter, without its SIMD groups: at most half full,
  a probe looks at a slot and a half on average. A removal leaves no mark in
  the slots, and removing and adding keys allocates nothing. Growing rebuilds
  the slots from the stored hashes; no key is hashed twice.
  `lib/Sable.Core/Dictionary.sb` says it whole.
- **Order.** Iteration is in the order the keys were added, and the language
  guarantees it, as long as none is removed; setting an existing key keeps
  its place. Removing a key keeps the others' order, but a key added after
  that takes the place of the one removed last, as .NET's `Dictionary` does:
  an order kept whatever is removed (`OrderedDictionary`, `OrderedSet`) costs
  either a removal in linear time or holes that adding keys would have to
  clear out again and again. The order does not depend on hashes, so a native
  program and the interpreter agree whatever the seed.
- **Value semantics.** A dictionary is a value; its arrays are shared until
  one copy changes (copy on write), as an array's elements are.
- **Hashing.** `Hashable` is `fn hash(into hasher: inout Hasher)`, which
  feeds a value's parts to a `Hasher` (`lib/Sable.Core/Hasher.sb`);
  `@derive(Hashable)` writes it field by field (a union's case first, then
  its payload), and `hashValue` is a protocol extension. A `Hasher` starts
  from a seed that is random per process (`sable_hash_seed`, from the
  system's secure random source as the runtime starts), so that keys chosen
  to collide in one run collide in no other; `SABLE_DETERMINISTIC_HASHING=1`
  fixes it, natively and in the interpreter alike, and `Hasher(seed:)` takes
  one of the caller's. A `const` that holds a dictionary with entries is
  therefore built as the program starts, not written into it (#1609), and code
  run while compiling may take no hash (S3220). A word is mixed in with one 64×64→128-bit multiply
  whose halves are folded together, under the seed (foldhash's
  construction, which Rust's hashbrown uses by default); a string's bytes
  are hashed the same way, sixteen to a multiply, in Sable
  (`String.hash(utf8From:to:key:)`), which the interpreter runs as it is. That
  resists flooding as long as the seed stays secret — the level of .NET's
  randomized hashing rather than SipHash's keyed-PRF guarantee, which costs
  about 40% on string-keyed maps (`map-string`, measured) and was not
  taken.
- **Identity.** An object is a key by identity through `ObjectIdentity`
  (`lib/Sable.Core/ObjectIdentity.sb`, #578): its address, the builtin
  `object_address` (a `ptrtoint` natively; in the interpreter a number given
  each object when first asked, 16 apart), equal exactly when `===` is and
  hashed as an Int. It does not keep the object, so an address may be given
  again once its object is gone. `WeakKeyDictionary` (Sable.Collections),
  ConditionalWeakTable's role, keys an `[ObjectIdentity: …]` by it and holds
  each key `weak`, checking the key is still the object on each lookup;
  gone keys' values are swept out as adding doubles the table.

`Sable.Core` reaches the runtime through `@builtin("name")`: a bodiless
declaration, allowed only in the standard library (`Sable.Core` and the
other `Sable.*` modules), whose calls are the named SIL builtin applied in
place — `String.count`, `print`, `Runtime.readLine`'s floor — so the
library is Sable down to the operations only the runtime can perform, at no
cost over the compiler doing it by special case (docs/04, "Sable.Core in
Sable"). Outside the core, `Sable.Math` declares the elementary functions
this way: its `ElementaryFunctions` protocol's static requirements
(`static fn sin(_ x: Self) -> Self`, …) are libm's for F64 and F32
(`math_sin_F64`, a call of libm's `sin` that LLVM may neither fold nor
rewrite, so a constant operand gives the bits the interpreter's call of the
same libm does, at every optimization level), and its free
functions are generic over it, written once — `sin(x)` is `T.sin(x)`,
monomorphized to the call to libm. Floats have no `x.sin()` method.

A builtin whose name has a `Self` segment is a **family**, declared once in
a protocol's extension as the default of one of its requirements: each use
is the builtin of the type Self stands for there, so `x.leadingZeroCount`
is `count_leading_zeros_I8` on an I8 and `count_leading_zeros_U64` on a
U64. The numeric protocols are built this way (`AdditiveArithmetic`,
`Numeric`, `SignedNumeric`, `BinaryInteger`, `FixedWidthInteger`,
`SignedInteger`, `UnsignedInteger`, `FloatingPoint`, `BinaryFloatingPoint`):
what every integer or float can do — its operators, bit counts, rotations,
arithmetic that reports or saturates on overflow, IEEE operations — is
declared once for every type rather than once per type, each an LLVM
intrinsic at the type's width, and the rest of their API is Sable over
those, monomorphized for each type it is used with. A family is only the
built-in types' default: a type of the program's own conforming to the
protocol meets the requirement itself. Each type's own file
(`Int.sb`, `U8.sb`, `F64.sb`, …) says only what differs: its limits and
constants.

### The collections

`Sable.Collections` gives one type for each capability the built-in arrays
and `[Key: Value]` (Sable.Core) do not (#1168). Parity with .NET, Rust and
Swift is of the capability, not of the types: where one type, or an array,
already gives a capability, no other type gives it again under another
name.

| Type | What it gives |
|---|---|
| `Set` | distinct values by hash, in the order they were added as long as none is removed |
| `Deque` | adding and taking at both ends in constant time: a queue, at either end |
| `PriorityQueue` | the least element out first, or, of elements of any type, the first by a closure or a `Comparator`; `Prioritized` for a priority that is not in the element |
| `SortedSet`, `SortedDictionary` | keys in their order: ranks, the next above or below, ranges that are collections and can be counted and removed (B-trees), and the operations of `Set` and `Dictionary` |
| `OrderedSet`, `OrderedDictionary` | the order of insertion kept whatever is removed, and positions |
| `FrozenDictionary`, `FrozenSet` | made once, then quicker lookups (below; `FrozenTable` is theirs) |
| `SmallVec` | elements inline up to a count, spilling to the heap past it |
| `BitSet` | a set of small integers, a bit each, ranges of them added and removed a word at a time |
| `WeakKeyDictionary` | values for objects that the table does not keep alive |

Each is a value, as an array and a dictionary are: a copy is its own, made
as the first of the two changes (copy-on-write), so a collection held in one
place is changed where it is. Only a `var` changes, what a function is to
change it is given `inout`, and what several places are to share is a field
of a class of the program's. A collection is `Sendable` where what it holds
is; a `PriorityQueue` keeps its ordering, so a closure that gives one is
`@Sendable`. A change from inside another of the same collection, by a
closure it calls, is an overlapping access, as it is of an array (docs/02
"Exclusivity"): refused where it is seen, else a panic in a debug build. An
optimized build does not look, and what the closure changed is lost.

Keys told apart other than by their own equality — .NET's
`IEqualityComparer`, Rust's `BuildHasher` — are Swift's way here: the key's
own `Hashable` conformance says how, on a small key type of the program's
own wrapping the value, so no table carries a hashing of its own or pays a
test for one:

```sable
struct Header: Hashable {
    let name: String
    fn hash(into hasher: inout Hasher) {
        name.hashIgnoringCase(into: &hasher)
    }
    operator == (lhs: Header, rhs: Header) -> Bool => lhs.name.equals(rhs.name, ignoringCase: true)
}

var headers: [Header: String] = [:]
headers[Header(name: "Content-Type")] = "text/plain"
assert(headers[Header(name: "content-type")] == "text/plain")
```

What was here and went, each for what gives its capability:

- `Queue`: `Deque` does all it did, at both ends (`append`, `removeFirst`,
  `first`).
- `Heap`, a min-max heap: nothing used it, and `PriorityQueue` gives the
  first out; an array's `makeHeap`/`pushHeap`/`popHeap` give a heap in place.
- `Hashing`, `HashingDictionary`, `HashingSet`, `FrozenHashingDictionary`
  and `FrozenHashingSet`, tables whose keys were told apart by a hash and
  an equality given them: the key's own `Hashable` conformance does that
  (above). A Hashing as an option of `Dictionary`, `Set` and the frozen
  tables was tried, and cost the tables without one 9–28% more
  instructions, and retains, for the test of it.
- `ImmutableList`, `ImmutableDictionary`, `ImmutableSet`,
  `ImmutableSortedDictionary` and `ImmutableSortedSet`, persistent trees:
  the collections are copy-on-write values, so a copy already cannot change
  under the one holding it. What went is cheap structural sharing when many
  copies of one large collection each change, which nothing relied on; a
  persistent map can come back if a real need appears.
- `LinkedList`: its one capability of its own was inserting in constant
  time at a node held, and nothing used it.

#### Where a NaN goes

A NaN is neither less than, equal to nor greater than any float, itself
included, so `<` is no order of the floats once there is one: a sort by it
leaves the numbers unsorted too, and a tree takes the NaN for whichever key
its search ends at. The library therefore has one order that values are
*put* in, `Comparable`'s `sortsBefore(_:)`. It is `<`, except for a float,
where

- a NaN goes after every number, +infinity too, whatever its sign bit (an
  x86 processor's own NaN, of `0.0 / 0.0`, has it set);
- every NaN is level with every other, so a set holds one;
- `-0.0` and `0.0` stay level, as they are equal.

An optional, an `Outcome`, an array, a `Reverse` (which puts NaNs first)
and a `Prioritized` go by the `sortsBefore` of what they hold, and so does a
struct or a union that derives `Comparable`, field by field: the next field
decides where neither value's goes before the other's. A type that writes its
own `<` goes by that, unless it declares `sortsBefore` itself.

`<=` and `>=` of all of those are true only where `<` (or `>`) or `==` is, as
of two floats: `P(x: .nan) <= P(x: 1.0)` is false. The derive writes the
three members (`sortsBefore`, `<=`, `>=`) only for a type that may hold a
float, itself or in what its fields hold, or that has a field of a type
parameter; for another, `Comparable`'s own are right.

| What | By |
|---|---|
| `sort`, `sortUnstable`, `sorted`, `selectNth`, `partialSort`, each `byKey:`, `parallelSort`, `isSorted`, `binarySearch`, `merge(sorted:)`, the heaps, `PriorityQueue`, `SortedSet`, `SortedDictionary`, `compare`, `Comparator.by` and `.natural` | `sortsBefore`: NaNs last, found as any value is |
| `min` and `max` of a sequence, by a key too | a NaN is passed over while there is a number, as the scalar `min` and `max` and a vector's do |
| `<`, `==`, `clamped`, a range's `contains`, `lexicographicallyPrecedes` | IEEE 754: a NaN is less than nothing, equal to nothing and in no range. In an array, as in a struct whose `<` is derived, what follows is looked at only where all before it is equal, so of two that first differ in a NaN neither is less |
| `Dictionary`, `Set`, `FrozenDictionary`, `FrozenSet` | `==`: no NaN is found, and each one added is another |
| `totalCompare`, `isTotallyOrdered` | IEEE 754's total order, for one who asks for it: signs of zeros and of NaNs told apart |

.NET's `CompareTo` puts a NaN before every number, which its sorts and
sorted collections share; Rust sorts floats only by an order that is named,
and its `total_cmp` puts a positive NaN last and a negative one first; Swift
leaves the result of its `sort()` open. Here they go last, behind the
least and all that is asked for by rank. The sign is not looked at, as no
program means anything by it, and which it is depends on the processor.

`-x`, `abs()` and `copySign` change a NaN's sign bit alone, in every float
type. The sign of a NaN that arithmetic makes (`inf - inf`, `nan * 2.0`) is
left open, as IEEE 754 leaves it: a compiled program, whose constants LLVM
folds, and the interpreter may give different ones.

#### Frozen collections

`FrozenDictionary` and `FrozenSet` are made once, from a sequence,
taking longer over it than `[Key: Value]` does, and are then only looked up.
Their order is the order their keys were given. A key finds its place by a
strategy chosen as the table is made (`FrozenTable.sb`):

| Keys | Found |
|---|---|
| at most four | one after another |
| integers, and `Char`s, in one run | by subtracting the first |
| integers close together (ten slots for each key, at most) | in an array from the least to the greatest |
| integers spread out | in an open-addressed table, hashed by one multiplication |
| strings whose lengths all differ | in an array by length |
| strings some eight bytes of tell apart, counted from the start or the end | in such a table, hashed by those bytes and the length; a length no key has is not looked for |
| strings the first eight and the last eight tell apart | the same, by both |
| any other strings | the same, by all of their bytes |
| anything else | in such a table, by their own `hash(into:)` under a seed |

The multiplier, or the seed, is the one that moves the fewest keys from their
own slots, of as many as 64 tried, so that a lookup compares one key. The
hashes are the same in every run, which lets a table be made while compiling
and means that its keys, though not what is looked up, must be trusted.
One that is decoded (`Sable.Serialize`) is the exception: its keys are whoever
sent them's, so its multipliers and seeds are made of the run's own seed.
`FrozenDictionary(ignoringAsciiCase:)` folds ASCII's letters eight bytes at a
time.
A `Substring` is looked up by its own bytes. Which strategies there can be is
known by the key's type where that is known: the tests of `Key.self` are
constants, and code compiled once for every type asks them of the metadata.

A **`const`** of one is a table in the program's read-only memory, with
nothing to do as it starts: the initializers are `const init`, the table is
made in the compiler's interpreter, and its arrays are written as constant
arrays are (`array_literal`). A constant with more than 256 elements in it is
kept in a global, stored once as the program starts, and any other is written
wherever it is read. A `static let` is made as the program starts, as ever.

### Audio

`Sable.Audio` (issue #323) decodes lossless audio, Opus, Vorbis and MP3, mixes and
resamples it, plays it to the system's default device and records from its
default input. It is an extension module, not a package: everything in it is
the standard library's own, Sable and the runtime's C, with no codec library
bound.

- **Decided: the codecs are written in Sable.** The issue's owner meant
  audio for a package binding libvorbis and libopus from C; the library
  binds no third-party code, but nothing keeps it from having codecs of its
  own: Opus is ported from RFC 6716's reference decoder, Vorbis written
  from the Vorbis I specification and MP3 from ISO/IEC 11172-3 and 13818-3.
- **WAV.** `WavFile(parsing:)` reads RIFF WAVE: integer PCM of 8, 16, 24 and
  32 bits and IEEE floats of 32 and 64, plain or WAVE_FORMAT_EXTENSIBLE,
  other chunks passed over, a `data` chunk longer than the file (as a
  recorder leaves it) cut to what is there, and what follows a `data` chunk of
  no size read where the whole file has none either, as a recorder that was
  stopped leaves them. `samples()` gives the integers
  exactly, `floats()` any of them as floats; `WavFile.encode` writes either,
  samples of other bits (12, 20) in the high bits of whole bytes, the count
  that is valid written and read back. Past two channels, or with fewer bits
  than bytes, the file is WAVE_FORMAT_EXTENSIBLE and names the usual speakers
  of up to eight channels; `channelMask` is what a file names.
- **FLAC.** `FlacFile(parsing:)` reads STREAMINFO and `decode()` every frame:
  constant, verbatim, fixed and LPC subframes, Rice and Rice2 partitions with
  escapes, the three stereo decorrelations, wasted bits, fixed and variable
  block sizes, up to 8 channels and 32 bits a sample. Every frame's CRC-8
  and CRC-16 are checked, and the samples' MD5 against STREAMINFO's, so a
  stream that decodes is bit-exact. The IETF CELLAR testbench's subset (54
  files, tools/conformance/audio) all decode with their MD5s matching. ID3
  tags, which are not FLAC's but some taggers write, are passed over.
  Ogg FLAC is not read; nothing is encoded but WAV.
- **Tags.** `tags` of each compressed file is an `AudioTags`: the comments
  of Vorbis, Opus and FLAC, `NAME=text` as written, and `values(of:)`, a
  name's texts whatever its case. An MP3's ID3v2 text frames (2.2 to 2.4) come
  under the same names. A FLAC or Opus file whose comments are longer than
  what holds them is refused; a Vorbis stream keeps those before the cut, as
  its specification has it, and so does an ID3v2 tag.
- **How long a file is.** Silence is next to nothing in a file, so a few KB
  of FLAC, Opus, Vorbis or MP3 may be gigabytes decoded. `decode(limit:)` of
  each file takes the most frames there may be, and throws
  `AudioError.LimitExceeded` before it has made more.
- **A block at a time.** `reader()` of each compressed file gives an
  `AudioReader` (`FlacReader`, `OggOpusReader`, `OggVorbisReader`,
  `Mp3Reader`): `read(into:)` fills a slice of floats with the next frames,
  `position` is where it is and `seek(toFrame:)` goes anywhere, in memory of
  a packet or two whatever the file's length; `FlacReader` reads the integers
  too. Blocks of any size are what `decode()` gives at once, which is a loop
  over the reader. A seek decodes what the frame it goes to takes from those
  before: of MP3 the bit reservoir's and two frames, of Vorbis a packet, and
  both, as FLAC, are then exact; of Opus half a second, and what is read is
  within what can be heard. FLAC's is found by halving the file by its
  blocks' numbers, and its MD5 is checked by `decode()` alone.
- **Opus.** `OpusDecoder` decodes packets (RFC 6716 with RFC 8251's
  corrections) into floats at 8, 12, 16, 24 or 48 kHz, in one channel or
  two whatever the packets were coded in: every framing code, SILK (in the
  reference's fixed point: indices, pulses, LSFs to LPC, long-term and
  short-term prediction, stereo, its resampler), CELT (in float: energies,
  allocation, PVQ, the inverse MDCT by a mixed-radix FFT, the post-filter),
  hybrid, the moves between them with redundant frames, and packets lost,
  concealed by pitch or noise. `recover(frames:from:into:)` gives back a
  packet lost from the copy that the packet after it may carry (forward error
  correction, SILK's LBRR frames), `carriesRecovery` says whether it has one,
  and what no copy covers is concealed: packets older than the last, and any
  before a CELT packet. `OggOpusFile(parsing:)` reads Ogg pages
  (RFC 3533, each CRC checked, and none missing by their numbers) and OpusHead (RFC 7845), and decodes at
  48 kHz less the pre-skip, cut at the last granule position, counted from
  where the positions begin, at the output gain, in one or two channels; the
  streams of a chain are decoded one after another. RFC 6716's twelve
  test vectors (tools/conformance/audio) decode with every packet's final
  range the encoder's, in stereo and in mono, and pass `opus_compare`
  against RFC 8251's outputs; SILK alone matches them exactly.
  `OpusEncoder` writes CELT packets, of 2.5 to 20 ms at a constant bitrate:
  low delay, for music, and for voice from about 32 kbit/s. It has short
  blocks where a sound starts, intensity and dual stereo, and more bits for a
  band that stands out, and allocates nothing a frame. It does not write SILK
  or hybrid packets, nor in-band error correction (#3221).
- **Vorbis.** `VorbisDecoder` reads the three headers (codebooks ordered,
  sparse or not, of lookup types 1 and 2; floors 0 and 1; residues 0, 1 and
  2; mappings with coupling and submaps) and decodes packets into floats,
  the inverse MDCT by a complex FFT of a quarter of the block, short and
  long blocks overlapped by their windows. `OggVorbisFile(parsing:)` reads
  the pages, cuts the ends by the granule positions as libvorbis does (a
  first page short of what was decoded loses the front of its last packet,
  unless it is also the last; the last page cuts the end, by a packet's
  frames at most), and decodes a chain of streams one after another, if
  they are of one rate and channel count. Its tests hold it to the
  specification's own formulas for streams written by a small encoder in
  the tests; Xiph's test files are held to oggdec's decodings by
  tools/conformance/audio when given them, and have not yet been, at the
  user's choice (#528).
- **MP3.** `Mp3Decoder` decodes MPEG audio Layer III frames: MPEG-1, MPEG-2
  at half its rates and MPEG-2.5 at a quarter; one channel, stereo, dual
  channel and joint stereo (middle and side, intensity, MPEG-2's intensity
  scales); long, short, mixed, start and stop blocks; the bit reservoir;
  each frame's CRC where it has one. Its filter bank is in fast forms, four
  subbands or sets of samples at a time (a DCT-IV of 18 points by a complex
  DFT of nine, a DCT-II of 32 by halves), in single precision, and a steady
  stream of frames allocates nothing: `benchmarks/library/mp3-decode`. It
  follows ISO's reference decoder (dist10), but takes the standard, not
  dist10, where dist10 is known to be wrong for MPEG-2 (mixed blocks' long bands,
  intensity stereo's illegal positions). Its tables are generated by
  tools/conformance/audio/mp3_tables.py from dist10 and checked there
  against minimp3's, every Huffman codeword decoded both ways; dist10 has
  one band edge for MPEG-2 at 24 kHz that minimp3 has not (330 for 332),
  taken as dist10's error. `Mp3File(parsing:)` finds free format's frames
  by the next header, and refuses Layer I and II and a stream that changes
  its rate or channels. A first frame that only tells of the file ("Xing" or
  "Info") is left out, and where LAME's extension in it says how much silence
  the encoder put at the track's ends (`encoderDelay`, `encoderPadding`),
  that and the 529 frames of a decoder's delay are cut, so that as many
  frames come out as went in. It passes over what is not a frame: ID3v2, ID3v1 and
  APEv2 tags, a last frame cut short, whatever follows the last frame
  (Lyrics3, zeros), bytes between two frames, up to the next header of the
  stream that another follows, and up to 64 KiB before the first, such as
  the rest of a frame whose front was cut off. Only a file without one whole
  frame is refused. Its tests hold it to the filter bank's behavior for frames
  written by a small encoder in the tests (a line is a tone at its
  frequency, gains and scale factors exact powers of two, joint stereo
  its sums, the reservoir the same as data in place). It has not been
  checked against ISO/IEC 11172-4's compliance streams, at the user's
  choice (#517); tools/conformance/audio's `--mp3` holds any streams with
  reference outputs beside them to those outputs.
- **Buffers.** `SampleBuffer` is integer PCM as a lossless file holds it,
  `AudioBuffer` floats from -1 to 1, both interleaved; `toFloats()` and
  `toSamples(bitsPerSample:)` convert, rounding to even and holding to the
  range. The channels are in a WAV's order, which is FLAC's too
  (left, right, center, LFE, back left, back right for six; `AudioBuffer`'s
  doc comment has all): `OggVorbisFile` brings Vorbis's into it, and
  `VorbisDecoder` leaves them as the packet has them. Both have `seconds`, a
  silent one, `sample(_:channel:)`, and `channel(_:)`, a channel on its own,
  which `init(channels:)` joins again. `AudioBuffer.tone` makes a sine, `frames(_:)` cuts, `append`
  joins, and `converted(toChannels:)` goes from a file's channels to
  another number of them by the speaker each is for.
- **Resampling.** `resampled(to:quality:)` filters by a Blackman-windowed
  sinc cut off at the lower rate's Nyquist frequency, `quality` zero
  crossings each side (16 by default), from a table interpolated linearly,
  the weights of each output sample brought to a sum of one.
  `AudioResampler` does it piece by piece, to the same samples.
- **Mixing.** `AudioMixer` adds voices — a sound at a gain, panned by equal
  power from mono into stereo, looped or not, paused, resumed and asked
  where it is — into a block of frames. Its
  voices are made up front and `render` allocates nothing, so an audio
  callback may call it, nor does it free: `play` and `stopAll` let go of
  the sounds that ended. A voice's id is its slot and a number counted over
  all mixers, so a stopped voice's id never names the next, nor one of
  another mixer. Same-channel voices are added
  eight samples a step, `benchmarks/library/audio-mix` in under half .NET's
  time for the same loop.
- **Output.** `AudioOutput` opens the default device for float frames and
  `write` queues them in a ring that the device's side reads without
  allocating or locking, playing silence when it runs dry: runtime/audio.c,
  on WASAPI (Windows, ole32 loaded as the program runs, rate and channels
  converted by the system), Audio Queue Services (macOS and iOS,
  AudioToolbox loaded) and ALSA (Linux, libasound.so.2 loaded). `drain`
  waits until the last frame has been played, not only handed to the
  device, so that `close` after it cuts nothing off. WASI,
  Android and the interpreter have none: `AudioError.Unsupported`. A device
  test skips where the runner has no device.
- **Input.** `AudioInput` opens the default input the same three ways, the
  device's thread filling a ring without allocating or locking and counting
  what found it full; `read` takes what there is, `record(frames:)` waits for
  a stretch. A system that asks the user first (macOS) may give silence
  until allowed.

### SIMD

`SIMD<Scalar, N>` (`lib/Sable.Core/SIMD.sb`) is N lanes of an integer of
up to 64 bits or a float (F16 and BF16 included; `SIMDScalar` says which),
N being 2, 3, 4, 8, 16, 32 or 64 (a `where` the type checks, S3421). The
compiler knows it by name, as it knows `Dictionary`: it lowers to SIL's
`@simd(T, N)` and to LLVM's `<N x T>`, a value held in vector registers —
16 bytes of them on every target Sable has (SSE2, NEON;
`Platform.vectorBytes`, and `T.preferredVectorWidth` lanes of each type —
WebAssembly is compiled without simd128, so there LLVM splits a vector into
its lanes);
a wider vector is split across several. `SIMDMask<N>` is N Bools,
`<N x i1>`, what comparisons give and `select` chooses by.

Its members are the SIMD builtins (`simd_…`, `compiler/src/SIL/Simd.sb`),
whose signatures follow the vectors they are given and are checked where
each is used. A lane-wise one is the scalar builtin of its name in every
lane — `simd_add` on `@simd(I32, 4)` is `add_I32` four times — and means
what it does: an integer's `+`, `-` and `*` trap if any lane overflows
(`&+`, `&-`, `&*` and `saturatingAdd` do not), a division traps on a zero
divisor in any lane, a shift on a count outside the width, as the scalar
operators do; a float's follow IEEE 754, and `rounded()` goes from a half
away from zero in a lane as it does alone (Rust's rule; .NET's `Round` goes
to even, which is `roundedToNearestOrEven()` of both). What a number has a
vector has too, by the same name and in each lane: `rotatedLeft(by:)`,
`popCount`, `leadingZeroCount`, `byteSwapped`, `multipliedHigh(by:)`,
`copySign` (`SIMD+Bits.sb`), written over the builtins there are, from which
LLVM makes the machine's rotation or count; and an operator, a comparison or
`min` takes a number for one side, which stands for every lane
(`SIMD+Scalars.sb`). Natively each is the vector
instruction or intrinsic, the overflow of a checked one reduced to one
trap; the interpreter computes each lane with the scalar builtin, so the
two agree by construction. The rest move lanes (`swizzled`, `concat`,
`lowHalf`, .NET 11's `zip` and `unzip`), load and store them from arrays
(one unaligned vector load or store, the index checked as an element's),
give a mask as bits (`mask.bits`, x86's movemask, with `firstTrue`,
`lastTrue` and `trueCount` over them),
look bytes up in a table of them (`table.lookup(indices)`, NEON's tbl;
on x86-64 SSSE3's pshufb, sixteen entries a shuffle and a register of
indices at a time, in a function compiled for it — the AVX2 and AVX-512
builds, and one using the processor's instructions; elsewhere, where
`Platform.hasByteLookup` is false, a lane at a time),
add neighboring lanes' products into lanes twice as wide
(`multiplyAddAdjacent`: I16 by I16 to I32, wrapping, x86's pmaddwd; U8 by
I8 to I16, saturating, pmaddubsw, which the baseline has not and the builds
for AVX2 and AVX-512 have) and sum each eight bytes' absolute differences
(`sumsOfAbsoluteDifferences`, psadbw) — on x86-64 the instruction a
register at a time, elsewhere the lanes multiplied, widened and added,
see their bits as other lanes (`reinterpreting`),
convert them as `unchecked as` does (never trapping: wrapped, saturated,
rounded), and reduce them: an integer's sum wraps, and a float's is added
pairwise — lane i with lane i + N/2, down to one — in that order natively
and in the interpreter alike, so that a sum is the same number either way.

`Sable.Math`'s kernels (`VectorKernels.sb`) are `TensorPrimitives`' static functions, as .NET's are,
written once over `SIMD<T, N>` and a scalar tail — `sum`, `dot`, `norm`,
`cosineSimilarity`, `min`, `max`, `softmax` and the elementwise `add`,
`subtract`, `multiply` and `divide` into a destination — and given 64
bytes a step for F32 and F64 (16 and 8 lanes: four registers, four sums
in flight). A store into an array reaches it inline when the array is its
buffer's only reference, as an element's write does, and a loop of stores
makes it so once, before the loop (`HoistUniqueness`). Measured on an Apple
M-series machine (arm64, NEON): a dot product, a sum and a multiply over
4096 F32s, 50,000 times, take 0.05 s against 0.41 s as plain loops
(`benchmarks/programs/kernels`); the six kernels of
`benchmarks/library/tensor-primitives` take 0.06 s of processor
time, start-up included, against 84 ms for .NET 11 with
System.Numerics.Tensors 11.0's TensorPrimitives, steady state (87 ms with 9.0). `softmax` works
its exponentials out a vector at a time too (`VectorExponential.sb`), within
two units in the last place rather than as libm's.

A kernel writes into an array or a part of one (`into: &rows[4..<8]`), and
nothing beside it. A destination that is also an operand is copied first, as
the operand keeps the elements it has; the arithmetic with an array or a
number, `min`, `max`, `minimum`, `maximum` and `clamp` with numbers, `negate`,
`abs`, `squareRoot`, `exp`, `log`, `tanh`, `sigmoid` and `softmax` have a form
that writes over its first operand, which is then the `inout` one
(`TensorPrimitives.add(&x, y)`, `VectorKernels+InPlace.sb`), gives the same
numbers and allocates nothing.

Beyond those, `TensorPrimitives` does all that .NET's does (System.Numerics.Tensors
10's 171 names, and the two more of its build for .NET 9, `ConvertToInteger`
and `ConvertToIntegerNative`: 173, counting as one the overloads that differ
only in which operand is a number), under the 159 names of the table below,
each into a destination or to a number as .NET's. Left out are the nine whose
answer no element of an integer or a real float changes: `IsCanonical`, which
is true of each, and `IsComplexNumber` and `IsImaginaryNumber`, false of each,
with their `...All` and `...Any`. Each is generic over the
protocol its operation needs, as .NET's are over theirs, and excludes what
theirs does: arithmetic and the folds over `SIMDScalar` (every integer of
every width, F16, BF16, F32 and F64; `negate`, `abs` and `signum` the signed
ones), rounding, reciprocals and IEEE 754's `minimum` and `maximum` over
`BinaryFloatingPoint`, the bits over `FixedWidthInteger`, and the functions
over `ElementaryFunctions`, which F16 and BF16 conform to through F64's, each
rounded once. A generic kernel is a vector of 16 lanes a step where its
operation is a lane's (`VectorKernels+Numbers.sb`, `+Floats.sb`,
`+Integers.sb`, `+Predicates.sb`), and the scalar operation an element at a
time where .NET's is too (the inverse trigonometric and hyperbolic
functions, `cbrt`, `pow`, `rootN`, `exponent`, `remainder`); either way it
is exactly the scalar operation's value. F32 and F64 keep their own
`@vectorized` kernels, which a concrete call reaches before the generic one:
`abs`, `negate`, `squareRoot`, `exp`, `log`, `tanh`, `sigmoid` and the
arithmetic above, and `sin`, `cos`, `tan`, `sinCos`, `sinPi`, `cosPi`,
`sinCosPi`, `sinh`, `cosh`, `exp2`, `exp10`, `expm1`, `log2`, `log10`,
`log1p`, `hypot`, `degreesToRadians` and `radiansToDegrees`, worked out in
F64 lanes from Cephes' polynomials (`VectorElementary.sb`; F32's in F64 and
rounded once, but for `exp2` and `log2`, which are in F32's own lanes, and an
argument past 10^8 reduced by libm's): F64's within 2 units
in the last place (3 for `sinh`, `cosh`, `tanh` and `sigmoid`, 4 for `tan`
and `expm1`), and F32's within 1 of libm's (2 for `exp`, `log`, `tanh`
and `sigmoid`). The logarithm, tangent and logistic function of `exp`, `log`,
`tanh` and `sigmoid` are Cephes' too (`VectorFunctions.sb`), the last
elements in a vector padded, so each is the same number on every processor
and wherever it lies. `tests/lib/Sable.Math` (`KernelFloatTests.sb`,
`KernelIntegerTests.sb`) holds every kernel to the scalar operation, or to
libm's within those units, at every length to 70 and about 128 from two
starts, over NaN, the infinities, both zeros, subnormals and the extremes;
a sum of narrow floats, which lanes add in another order than one at a
time, within 8 units of the type's precision of the scalar fold's. Those
tests run on CI at each vector width (16, 32, and 64 bytes where the
runner has AVX-512, the step
"Vectorized library code at each width" of `ci.yml`), and the width is
asked of the processor once, on first use (`runtime/processor.c`).
`benchmarks/library/tensor-operations` measures some of each group (`sin`,
`exp2`, `log2`, `round`, `floor`, `isNaN`, `anyInfinite`, `shiftLeft`,
`bitwiseAnd`, `popCount`, `max`) against .NET's, with the same output and
allocations.

Where Sable's differ from .NET's, it is for Sable's own rules: integer
arithmetic traps on overflow, as Sable's scalars do, where .NET's wraps; a
conversion asked to be checked, a shift by a count outside the width, a
divisor of zero and an empty array's extreme trap where .NET throws; `all`
of no elements is true (.NET's `...All` gives false) and `any` false;
`signum` writes the element type, NaN for NaN, as the scalar does (.NET's
`Sign` writes `Int32`s and throws on NaN); the estimates are the exact
operation on every processor, so that every processor gives the same bits;
and one name stands for one operation, as the scalar's name for it is:

| .NET | Sable | |
|---|---|---|
| `Abs` | `abs` |  |
| `Acos` | `acos` |  |
| `Acosh` | `acosh` |  |
| `AcosPi` | `acosPi` |  |
| `Add` | `add` |  |
| `AddMultiply` | `addMultiply` |  |
| `Asin` | `asin` |  |
| `Asinh` | `asinh` |  |
| `AsinPi` | `asinPi` |  |
| `Atan` | `atan` |  |
| `Atan2` | `atan2` |  |
| `Atan2Pi` | `atan2Pi` |  |
| `Atanh` | `atanh` |  |
| `AtanPi` | `atanPi` |  |
| `Average` | `mean` | as `Statistics`' `mean` |
| `BitDecrement` | `nextDown` | as the scalar `nextDown` |
| `BitIncrement` | `nextUp` | as the scalar `nextUp` |
| `BitwiseAnd` | `bitwiseAnd` |  |
| `BitwiseOr` | `bitwiseOr` |  |
| `Cbrt` | `cbrt` |  |
| `Ceiling` | `ceiling` |  |
| `Clamp` | `clamp` |  |
| `ConvertChecked` | `convertChecked` | traps where .NET throws; to a float, `convert` |
| `ConvertSaturating` | `convertClamping` | as the scalar `clamping`; of a float, or to one, `convert` |
| `ConvertToHalf` | `convert` | one name for a conversion that rounds |
| `ConvertToInteger` | `convert` | a float to an integer, held to its bounds |
| `ConvertToIntegerNative` | `convert` | the same bits on every processor |
| `ConvertToSingle` | `convert` |  |
| `ConvertTruncating` | `convert` | as `SIMD.converting` |
| `CopySign` | `copySign` |  |
| `Cos` | `cos` |  |
| `Cosh` | `cosh` |  |
| `CosineSimilarity` | `cosineSimilarity` |  |
| `CosPi` | `cosPi` |  |
| `Decrement` | `decrement` |  |
| `DegreesToRadians` | `degreesToRadians` |  |
| `Distance` | `distance` |  |
| `Divide` | `divide` |  |
| `DivRem` | `divRem` | two destinations, `quotients:` and `remainders:` |
| `Dot` | `dot` |  |
| `Exp` | `exp` |  |
| `Exp10` | `exp10` |  |
| `Exp10M1` | `exp10m1` |  |
| `Exp2` | `exp2` |  |
| `Exp2M1` | `exp2m1` |  |
| `ExpM1` | `expm1` |  |
| `Floor` | `floor` |  |
| `FusedMultiplyAdd` | `fusedMultiplyAdd` |  |
| `HammingBitDistance` | `hammingBitDistance` |  |
| `HammingDistance` | `hammingDistance` |  |
| `Hypot` | `hypot` |  |
| `Ieee754Remainder` | `remainder` | as `remainder(dividingBy:)` |
| `ILogB` | `exponent` | as the scalar `exponent`, into `Int`s |
| `Increment` | `increment` |  |
| `IndexOfMax` | `argmax` |  |
| `IndexOfMaxMagnitude` | `argmaxMagnitude` |  |
| `IndexOfMin` | `argmin` |  |
| `IndexOfMinMagnitude` | `argminMagnitude` |  |
| `IsEvenInteger` | `isEvenInteger` |  |
| `IsEvenIntegerAll` | `allEvenIntegers` | true of no elements |
| `IsEvenIntegerAny` | `anyEvenInteger` |  |
| `IsFinite` | `isFinite` |  |
| `IsFiniteAll` | `allFinite` | true of no elements |
| `IsFiniteAny` | `anyFinite` |  |
| `IsInfinity` | `isInfinite` |  |
| `IsInfinityAll` | `allInfinite` | true of no elements |
| `IsInfinityAny` | `anyInfinite` |  |
| `IsInteger` | `isInteger` |  |
| `IsIntegerAll` | `allIntegers` | true of no elements |
| `IsIntegerAny` | `anyInteger` |  |
| `IsNaN` | `isNaN` |  |
| `IsNaNAll` | `allNaN` | true of no elements |
| `IsNaNAny` | `anyNaN` |  |
| `IsNegative` | `isSignMinus` |  |
| `IsNegativeAll` | `allSignMinus` | true of no elements |
| `IsNegativeAny` | `anySignMinus` |  |
| `IsNegativeInfinity` | `isNegativeInfinity` |  |
| `IsNegativeInfinityAll` | `allNegativeInfinity` | true of no elements |
| `IsNegativeInfinityAny` | `anyNegativeInfinity` |  |
| `IsNormal` | `isNormal` |  |
| `IsNormalAll` | `allNormal` | true of no elements |
| `IsNormalAny` | `anyNormal` |  |
| `IsOddInteger` | `isOddInteger` |  |
| `IsOddIntegerAll` | `allOddIntegers` | true of no elements |
| `IsOddIntegerAny` | `anyOddInteger` |  |
| `IsPositive` | `isSignPlus` |  |
| `IsPositiveAll` | `allSignPlus` | true of no elements |
| `IsPositiveAny` | `anySignPlus` |  |
| `IsPositiveInfinity` | `isPositiveInfinity` |  |
| `IsPositiveInfinityAll` | `allPositiveInfinity` | true of no elements |
| `IsPositiveInfinityAny` | `anyPositiveInfinity` |  |
| `IsPow2` | `isPowerOfTwo` |  |
| `IsPow2All` | `allPowersOfTwo` | true of no elements |
| `IsPow2Any` | `anyPowerOfTwo` |  |
| `IsRealNumber` | `isRealNumber` |  |
| `IsRealNumberAll` | `allRealNumbers` | true of no elements |
| `IsRealNumberAny` | `anyRealNumber` |  |
| `IsSubnormal` | `isSubnormal` |  |
| `IsSubnormalAll` | `allSubnormal` | true of no elements |
| `IsSubnormalAny` | `anySubnormal` |  |
| `IsZero` | `isZero` |  |
| `IsZeroAll` | `allZero` | true of no elements |
| `IsZeroAny` | `anyZero` |  |
| `LeadingZeroCount` | `leadingZeroCount` |  |
| `Lerp` | `lerp` |  |
| `Log` | `log` | `log(_:base:into:)` with a base |
| `Log10` | `log10` |  |
| `Log10P1` | `log10p1` |  |
| `Log2` | `log2` |  |
| `Log2P1` | `log2p1` |  |
| `LogP1` | `log1p` |  |
| `Max` | `maximum` | IEEE 754's maximum: NaN if any is |
| `MaxMagnitude` | `maximumMagnitude` |  |
| `MaxMagnitudeNumber` | `maxMagnitude` | a NaN passed over |
| `MaxNumber` | `max` | a NaN passed over, as the scalar `max` |
| `Min` | `minimum` | IEEE 754's minimum: NaN if any is |
| `MinMagnitude` | `minimumMagnitude` |  |
| `MinMagnitudeNumber` | `minMagnitude` | a NaN passed over |
| `MinNumber` | `min` | a NaN passed over, as the scalar `min` |
| `Multiply` | `multiply` |  |
| `MultiplyAdd` | `multiplyAdd` | rounded twice |
| `MultiplyAddEstimate` | `multiplyAdd` | rounded twice on every processor |
| `Negate` | `negate` |  |
| `Norm` | `norm` |  |
| `OnesComplement` | `onesComplement` |  |
| `PopCount` | `popCount` |  |
| `Pow` | `pow` |  |
| `Product` | `product` |  |
| `ProductOfDifferences` | `productOfDifferences` |  |
| `ProductOfSums` | `productOfSums` |  |
| `RadiansToDegrees` | `radiansToDegrees` |  |
| `Reciprocal` | `reciprocal` |  |
| `ReciprocalEstimate` | `reciprocalEstimate` | 1 / x on every processor |
| `ReciprocalSqrt` | `reciprocalSquareRoot` |  |
| `ReciprocalSqrtEstimate` | `reciprocalSquareRootEstimate` | 1 / √x on every processor |
| `Remainder` | `truncatingRemainder` | as `truncatingRemainder(dividingBy:)` and `%` |
| `RootN` | `rootN` |  |
| `RotateLeft` | `rotateLeft` |  |
| `RotateRight` | `rotateRight` |  |
| `Round` | `round` | a `RoundingRule` and `scale:` places |
| `ScaleB` | `scale` | `scale(_:byPowerOfTwo:into:)` |
| `ShiftLeft` | `shiftLeft` | a count out of range traps |
| `ShiftRightArithmetic` | `shiftRightArithmetic` |  |
| `ShiftRightLogical` | `shiftRightLogical` |  |
| `Sigmoid` | `sigmoid` |  |
| `Sign` | `signum` | of the element type, as the scalar `signum` |
| `Sin` | `sin` |  |
| `SinCos` | `sinCos` |  |
| `SinCosPi` | `sinCosPi` |  |
| `Sinh` | `sinh` |  |
| `SinPi` | `sinPi` |  |
| `SoftMax` | `softmax` |  |
| `Sqrt` | `squareRoot` |  |
| `StdDev` | `standardDeviation` | of the population, as .NET's |
| `Subtract` | `subtract` |  |
| `Sum` | `sum` |  |
| `SumOfMagnitudes` | `sumOfMagnitudes` |  |
| `SumOfSquares` | `sumOfSquares` |  |
| `Tan` | `tan` |  |
| `Tanh` | `tanh` |  |
| `TanPi` | `tanPi` |  |
| `TrailingZeroCount` | `trailingZeroCount` |  |
| `Truncate` | `truncate` |  |
| `Xor` | `xor` |  |

A tensor, or a view of one, takes any function of each element by
`t.applying { TensorPrimitives.sinPi($0, into: &$1) }`, over its elements as
they lie (gathered first where a view's do not lie one after another). The
common ones have a name: `abs`, `squareRoot`, `exp`, `expm1`, `log`, `log1p`,
`log2`, `log10`, `sin`, `cos`, `tan`, `tanh`, `sigmoid`, `pow`, `floor`, `ceiling`,
`round`, `reciprocal` and `signum` (`benchmarks/library/tensor-functions`
against .NET's).

**The library's own hot paths** (#229) are loops over `SIMD` too, each with
its scalar loop for what is left — the last step taken over the last
elements again where that is as good — and for saying where bad input is,
and each held to that loop by tests of every length from 0 to 130, from
several starts, at every position:

- arrays of integers and floats: `contains`, `firstIndex(of:)`,
  `firstIndex(ofAny:)`, `lastIndex(of:)`, `count(of:)`
  (`Array+VectorSearch.sb`), `reverse`, and the integers' `sum`, `min` and
  `max` (`Array+Aggregates.sb`); `==`, `<`, `commonPrefixLength`,
  `starts(with:)` and `ends(with:)` of any elements that are equal when
  their bits are, compared as bytes (`Array.sb`'s `mismatch`, over
  `RawMemory+Runs.sb`'s `firstDifference`: an element's type is known as
  the call is compiled, `RawMemory.bitwiseEqualStride`; one known only by its
  metadata is compared by its `==`), and `rotate`, which moves the
  elements' bytes (`rotateBytes`);
- `Hex`, `Base64` and Base64Url both ways, ASCII case mapping and
  comparison, UTF-8 to and from UTF-16;
- in the runtime's C: substring search, UTF-8 validation, counting a
  string's scalars, and a byte's search and count.

Sable code is compiled for the processor's baseline (SSE2, NEON), and a
function marked `@vectorized` for AVX2 and for AVX-512 (F, VL, BW and DQ) as
well (`compiler/src/CodeGen/LlvmEmitterVectorized.sb`): its name is then a
function that calls the widest one this processor can run, which the runtime
has asked it once (`sable_processor_known`). The build for AVX2 has BMI1,
BMI2, POPCNT, FMA and F16C with it, which the runtime asks for too: a fused
multiply-add asked for (`SIMD.fusedMultiplyAdd`, matmul's) is one instruction
there, where x86's baseline calls libm's `fmaf` a lane at a time, and a
conversion to or from F16 is `vcvtps2ph`; nothing is fused that was not asked
to be, so every build gives the same bits. What a closure made in a
`@vectorized` function does (a loop in `withPointer`'s body) is compiled for
each build too. Array searches, sums and
extremes are, a bit set's count, `TensorPrimitives`' sums, products and
elementwise arithmetic and `softmax`, Adler-32, and XXH3's and XXH128's
inputs of over 240 bytes. The builds differ in one thing, the builtin
`vector_bytes` (16, 32 or 64), by which the array searches take 64 bytes a
step in the builds for AVX2 (two registers) and AVX-512 (one), and 32 in the
baseline's, and the sums a 64-byte register a step in the build for AVX-512;
what LLVM makes of a vector of 64 bytes there is one register too, Adler-32's
and XXH3's. Choosing costs a call: an array search of fewer than 256 bytes
(of elements narrower than 64 bits, which SSE2 cannot compare at once) and
Adler-32 of fewer than 256 are done where they are called, at the baseline. SSE2 has no byte shuffle;
the builds for AVX2 and AVX-512 have pshufb, which `SIMD.lookup` is there, and
Base64 and Hex in blocks are `@vectorized` over it (`BinaryTextKernels.sb`:
thirty-two bytes a step there and on arm64, by tbl, and none at x86's
baseline, where the portable loops do it all). The runtime's C is
dispatched too where that is what the work is: the check that UTF-8 is well-formed
(SSSE3), asked for as the program runs. So is a byte's count, which
has a form for AVX2 that gives the same bits; SHA-512's and Keccak's on
x86-64 are `@vectorized` Sable (Cryptography, below); `SABLE_PORTABLE=1` says the
processor has no more than the baseline, and `SABLE_PORTABLE=avx2` no more
than AVX2, so that each build can be tested on a processor with more (CI runs
the tests of the libraries with vectorized code at the baseline, at AVX2 and
at the widest the runner has on Linux x64, and on Linux arm64; #229). UTF-8 and UTF-16 are put in each
other there too. What those leave, and the interpreter, WebAssembly and an
older processor, is the Sable code's, which comes to the same.

**The processor's instructions** for checksums and cryptography (#873) are
builtins on `SIMD` too, as LLVM's intrinsics are Swift's and
`System.Runtime.Intrinsics` .NET's (`lib/Sable.Core/SIMD+Instructions.sb`):
a carry-less product (`carrylessMultiplyLow` and `High` of `SIMD<U64, 2>`:
x86-64's PCLMULQDQ, AArch64's PMULL); AES rounds of `SIMD<U8, 16>`
(`aesEncryptRound(key:)`, `aesEncryptLastRound`, `aesDecryptRound`,
`aesDecryptLastRound`, `aesInverseMixColumns`, `aesKeyGenerationAssist`:
x86's AES-NI, and on AArch64 `aese`/`aesmc` and the like with the key added
after, so that a round means the same on both); the rounds and the product
also on two or four blocks at once (`SIMD<U8, 32>` and `<U8, 64>`,
`SIMD<U64, 4>` and `<U64, 8>`: x86-64's VAES and VPCLMULQDQ, with AVX2 or
AVX-512, the families `Aes256` and `Aes512`, which their builtins take by
their operands' width); SHA-1's and SHA-256's
instructions of `SIMD<U32, 4>`, each architecture's own as it has them
(x86's `sha1Rounds4`, `sha1NextE`, `sha1Message1`/`2`, `sha256Rounds2`,
`sha256Message1`/`2`; AArch64's `sha1HashUpdateChoose`, `Parity`,
`Majority`, `sha1ScheduleUpdate0`/`1`, `sha256HashUpdate1`/`2`,
`sha256ScheduleUpdate0`/`1`) and AArch64's SHA-512 (`sha512HashUpdate1`/`2`,
`sha512ScheduleUpdate0`/`1` of `SIMD<U64, 2>`) and SHA3, Keccak's steps
(`sha3Xor3`, `sha3RotateXor`, `sha3XorRotate(_:by:)`, `sha3BitClearXor`, the
family `Sha3`); AVX-512 IFMA's products of 52-bit numbers, half of each added
to a lane (`multiplyAdd52Low`, `multiplyAdd52High` of `SIMD<U64, 8>`, the
family `MultiplyAdd52`), which RSA is worked in; and the CRC instructions of
a `U32` register (`crc32Updated(with:)`, `crc32cUpdated(with:)`, a byte or
eight). Their builtins are `simd_` ones (`SimdBuiltins.instructionFamily`),
checked where they are used. `Platform.processorHas(_:)` says whether the
processor has a family (`ProcessorInstructions`): asked once, by
`sable_processor_has` (`runtime/processor.c`: CPUID, which on x86-64 asks
SSSE3 and SSE4.1 with each and SSE4.2 with CRC-32C; `getauxval`, `sysctl`
or `IsProcessorFeaturePresent` on AArch64), false under `SABLE_PORTABLE=1`
and on any other processor. The code that uses them asks first, in the same
function or in one that calls it, and may write either:

- **A function that uses one without asking** (a kernel) is compiled for its
  family (LLVM's `target-features`, `LlvmEmitterInstructions.sb`, an attribute
  group for each set of them, `NativeBuild.withHostAttributes`): all of it, so
  it is only to be called where the processor has the family. It is inlined
  only into a caller that uses the same, or where it says `@inline(always)`
  (`Inliner.instructionsAllow`).
- **A function that asks itself** (`if Platform.processorHas(.Aes) { … }`)
  runs on any processor, whatever it does before, beside and after the
  question (#1654). It is compiled for each answer
  (`LlvmEmitterGuarded.sb`), as a `@vectorized` one is for each width of
  vectors: once for the family's features and once without, `$without`,
  called by a function of its own name that is compiled for the baseline and
  asks the runtime. So the loop with the question in it is compiled for the
  family whole, and pays for no call at each instruction. A function that asks
  for several families has a build for each set of them, each with those of
  fewer features before it, and one for all where there are more than three.
  In a build whose features an instruction is beyond, as the last one's, it is
  a call of a function of that instruction alone.

What is behind a question is found in the optimized function
(`GuardedInstructions`): an instruction reached on only one side of a branch on
the answer, on a `Bool` or an `enum` with no payloads that was kept, given or
handed back (`let has = …`, a field, a parameter), or on whether a call threw;
so also one in a helper that was inlined there. A comparison of numbers is not
taken for a question, as a loop's is one: where a choice is kept as an `Int`,
the function that uses the instruction is a kernel, and compiled as one. A
closure's code, or that of a function not inlined, is a function of its own: a
kernel, where the question is in the one that calls it. On a target
without an instruction (WebAssembly; SHA-1's x86 form on AArch64) it traps,
saying which. The interpreter computes every one, both architectures' SHA
alike (`SilInterpreterInstructions.sb`), and answers `processorHas` as the
processor it runs on does, so `tests/compiler/codegen/processor-instruction-tests.sb`
holds each, natively and interpreted, to FIPS 197's and FIPS 180-4's vectors.
A key's bytes are wiped by the stores the optimizer keeps that were there
before them (`raw_secure_zero`, `bytes_secure_zero`: `zeroSecurely()` of
`Sable.Crypto`'s `SecretMemory.sb`), and kept from becoming branches by
`value_barrier`.

A string made a byte at a time is made where it will be, by `StringBuffer`
(.NET's `string.Create`) and `StringWriter`, which appends to one: case
mapping, normalization, replacing, percent-encoding and URLs, `TextBuilder`.
Both are written through checked stores, and unsafe only to make and to
finish. What a text needs of Unicode is two-stage tables in string literals
(`tools/unicode-tables.py`), read eight digits at a time
(`string_utf8_load_U64`). Against .NET 11 on an Apple
M1 Max (`tools/bench/compare.py`, processor time, the median of 7 runs on a
busy machine, Sable's over .NET's; "before" is the same without these):

| benchmark | before | now |
|:--|--:|--:|
| array-search | 6.02 | 0.99 |
| array-aggregates | 5.27 | 0.54 |
| byte-search | 1.05 | 1.06 |
| hex | 2.78 | 0.72 |
| base64 | 4.25 | 1.22 |
| utf16 | 2.76 | 1.32 |
| utf8-validate (as it was) | — | 0.30 |

### Hashing

`Sable.IO.Hashing` is .NET's System.IO.Hashing: hashes that find accidental
changes and spread keys, none of them for what an adversary chooses (that is
Sable.Crypto). Each is a struct that is a `NonCryptographicHash` — `init()`,
`update(_:)`, `reset()`, `hashBytes()` in its format's byte order, as .NET's
`GetCurrentHash` writes it, or `hashBytes(into:)` memory of the caller's — with
its result as a number, `value`, and a static
`hash(_:)` of bytes at once; a copy goes on from where it was made, in another
task too. The protocol's static `hashBytes` takes bytes, a text or a reader, a
task's too. A CRC or an Adler-32 goes on from a value that was kept
(`init(continuing:)`), and those of two parts are joined into the whole's by
`combined(with:count:)`, as zlib's `crc32_combine` does.

| | | bytes |
|:--|:--|:--|
| `Crc32` | `.Ieee` (gzip, zip, PNG; the default), `.Castagnoli` (CRC-32C) or `.Bzip2` | little-endian, `.Bzip2` big-endian |
| `Crc64` | `.Ecma182` (.NET's `Crc64`; the default), `.Nvme` or `.Xz` (CRC-64/XZ, the check of xz's files) | big-endian |
| `Adler32` | zlib's | big-endian |
| `XxHash32`, `XxHash64` | a seed | big-endian |
| `XxHash3`, `XxHash128` | XXH3, a seed (no secret of one's own, as in .NET) | big-endian |

- **CRCs.** Where the processor multiplies without carries (x86-64's
  PCLMULQDQ with SSE4.2, AArch64's PMULL with CRC32) `CrcFolding.sb` does
  them, over the processor's instructions (above, SIMD): sixty-four bytes a step folded into four lanes, by constants
  for each polynomial, reflected or not (one kernel), and sixteen a step in
  one lane under sixty-four; the bytes after the last sixteen shifted in,
  and the sixteen that stand for the whole reduced to the register by a
  Barrett reduction (two products more). Where the polynomial has CRC
  instructions (AArch64's CRC-32 and CRC-32C, SSE4.2's CRC-32C), they do the
  sixteen and what is short of sixty-four instead; tables eight bytes a step
  do what is short of sixteen of the others, and all of bzip2's.
  Elsewhere, and under `SABLE_PORTABLE=1`, the same tables alone; the
  interpreter folds as the processor it runs on can, and code run while
  compiling as one that has none of these instructions (#2272).
  `tools/conformance/hashing/` holds every CRC, and Adler-32, to one
  computed a bit at a time from the catalog's parameters at each length to
  4160, and the xxHashes to xxHash's sanity vectors (`README`).
- **Adler-32** takes 32 bytes a step: their sum by `sumsOfAbsoluteDifferences`
  against zero, and their weights by `multiplyAddAdjacent` (bytes by bytes
  then pairs, or the bytes widened at the baseline), reduced modulo 65521
  every 5536 bytes; fewer than 32 bytes are summed a byte at a time, a
  shorter chain than a vector's widening and horizontal sums.
- **XXH3** accumulates eight 64-bit lanes as one `SIMD<U64, 8>`, 64 bytes a
  stripe: on NEON, four `umlal`s and an `ext` a stripe. A seed other than zero
  makes a secret of 192 bytes for an input past 240, in the frame for a hash
  at once and kept by one given its bytes in parts.

Against .NET 11's System.IO.Hashing 11.0 (`benchmarks/library/hashing`, Apple
M1 Max): a megabyte is hashed in 0.50 (Adler-32) to 1.0 (XXH32, XXH64) of
.NET's time, and the CRCs and XXH3 in 0.75 to 0.85; 256 bytes in 0.95 to 1.16.
Sixteen bytes take 1.2 to 3 times as long: what a call costs around the work,
the slice's pointer taken in a closure among it, is most of it there.

### Compression

`Sable.IO.Compression` is written in Sable, not bound to zlib. A codec works
in memory of its own, at addresses, which nothing checks; its callers' bytes
are copied in and out of it a run at a time, while they are in the cache
(`NativeMemory.copy`, to and from a `U8[:]`). What keeps every access in that
memory is the code around it: margins at both ends of a buffer, every length
and distance checked against them. The interpreter, which checks each access,
runs the codecs in `tests/compiler/codegen/compression-tests.sb`.

- **Inflate** decodes by tables of eleven bits of a literal's or length's
  code and eight of a distance's, with subtables for longer codes, from a
  64-bit buffer refilled without a branch, up to three literals at a time,
  matches copied sixteen bytes at a time. Near the end of its input or of its
  room it decodes a symbol at a time, and puts back what it had not all of.
- **Deflate** has levels 0 to 9: nothing; one look at the last place with the
  same four bytes; chains of such places, the first long match taken (2 to
  4), or a better one awaited for a byte (5 to 7) or two (8); and at 9 the
  parse of least bits, by what the symbols took in the pass before, three
  times from each of two starts, the block before's codes and the block's own
  bytes', of which the least is kept. Blocks end where their symbols change. Its output is not zlib's,
  byte for byte.
- **Zstd** decodes a block at a time: its literals' four Huffman streams at
  once, five bytes of each a step, through one table of eleven bits; then its
  sequences, each read and done. It takes dictionaries (raw bytes, and those
  `zstd --train` makes), skippable frames, and windows up to a limit of 128
  MiB unless told otherwise; memory grows as a frame's bytes come, not by what
  its header says. The encoder has zstd's levels, 1 to 22 and the fast ones
  from -1 to -100, and their parameters: hash tables (1 to 4), rows of the last places
  with a hash and eight more bits of it beside each (5 to 13), a tree of
  places and the parse of least bits over a whole block (14 to 22). It does
  not split blocks by their content, nor write several at once. An encoder that
  is `reset` keeps its tables and does not clear them: the next frame's places
  are counted on from the last's, so that every one in them is out of reach.
  One told its content's length chooses smaller tables, and writes it in the
  frame, where `Zstd.frameHeader(of:)` reads it, with the window's size and
  the dictionary's number.
- **Brotli** decodes by tables of eight bits, the bits in variables across a
  whole run of commands. The static dictionary, its transforms and its context
  tables are RFC 7932's, made into a source file by
  `tools/brotli-dictionary.py`, packed, and unpacked when first needed. The
  encoder has qualities 0 to 11 over the zstd encoder's match finders. From 5
  on it also tries the last four distances at each place, and from 7 those near
  the last two, which have codes with no more bits, for copies of three bytes
  too: in records of numbers most are there. At 10 and 11 it finds the least
  bits to each place by what brotli's own codes take, the dictionary's words
  through any transform but those that leave out a word's start among the
  choices; the costs of the first bytes are the better of two guesses. Its
  codes are a literal's chosen by the bytes before it, contexts alike sharing
  one (from 5), by the best of up to four modes; and a distance's by the copy's
  length. A meta-block all of the byte before it is one copy, with nothing
  looked for. It does not split meta-blocks into block types, and below 10 it
  uses two of the dictionary's transforms.
- **LZ4** has its frames (`Lz4`), what the `lz4` command writes, their blocks'
  and their content's checksums checked, and its blocks alone (`Lz4Block`),
  which say nothing of their length; levels 1 to 12, and dictionaries. Each
  level searches as `lz4`'s does (one look; chains, and up to three matches
  that overlap weighed, from 3; the cheapest way through the bytes, from 10)
  and its output is as small, within a few thousandths. Its
  tables are as large as the bytes need, and a `Lz4BlockEncoder` keeps them
  from one block to the next, uncleared, for many small ones.
- **Snappy** has its raw format, a length and then the elements, which
  databases hold, and its framed one (`framed: true`, `.sz`), of checksummed
  chunks of 64 KiB. It has no levels.
- **Bzip2** has levels 1 to 9, blocks of so many hundred kilobytes, and reads
  every stream of a file, as pbzip2 writes them.
- **LZMA** is `.lzma` or lzip's `.lz` (`LzmaFormat`), at levels 0 to 9; an
  archive's, with its properties kept beside it, is read by an `LzmaDecoder`.
- **Xz** has the `xz` command's levels, 0 to 9, over LZMA2, with its checks
  (`XzCheck`: CRC-32, CRC-64, SHA-256 or none; `XzDecoder.check` tells which a
  stream has) and filters (`XzFilter`: delta, and the branch filters, IA-64's
  and RISC-V's too), and reads every stream of a file. A filter of another ID
  is `CompressionError.Unsupported`, as the file is not damaged. Its encoder
  compresses blocks at once where it is given `threads`, and writes those
  before it takes more.
- **Lzw** and **RunLength** are what PDF and TIFF have, all at once: each says
  where the data ended (`CompressionProgress.consumed`) and whether its end marker
  was there (`status`), keeps in the caller's buffer what it decoded before an
  error, and `packBits: true` is TIFF's kind of run-length, with no end of its
  own. `Ascii85.decode(bytes:into:maximumLength:)` does as much.
- A program that chooses the format as it runs goes through `Compression`:
  `compress`, `decompress`, `detect`, and `reader`, `writer`, `asyncReader`
  and `asyncWriter`, which give existentials (a writer is a
  `FinishableWriter`); `reader(detecting:)` takes the format the bytes begin
  as, after zstd's and LZ4's skippable frames if it begins with those. Its
  `CompressionLevel` is `Fastest`, `Default` or `Smallest`, as the
  formats' numbers differ.
- A decoder says how much it consumed, exactly, so what follows a stream can
  be read; a gzip decoder reads every member. `DecompressionLimits` bound
  the length, the ratio, and the window that a stream of brotli, LZMA, xz or
  zstd may ask for, 128 MiB unless told otherwise.
- Every format is compressed and decompressed at once into an array or at a
  `ByteBuffer`'s end, and says how long the result may be
  (`maxCompressedLength`).
- Their checksums, CRC-32, Adler-32 and XXH64, are Sable.IO.Hashing's (below),
  given the codecs' memory by address (`update(at:count:)`, `package`).

Against .NET 11's, which are zlib-ng, zstd 1.5.7 and brotli, all C, on an
Apple M1 Max that was busy (the best of three runs; MB/s, and the ratio):

| | Sable packs | .NET packs | Sable unpacks | .NET unpacks |
|:--|--:|--:|--:|--:|
| dickens, gzip 6 | 58, 2.631 | 69, 2.616 | 619 | 370 |
| mozilla, gzip 6 | 90, 2.720 | 85, 2.638 | 541 | 452 |
| dickens, zstd 1 | 277, 2.381 | 349, 2.392 | 827 | 1136 |
| dickens, zstd 3 | 180, 2.771 | 186, 2.773 | 722 | 864 |
| mozilla, zstd 3 | 311, 2.772 | 295, 2.786 | 840 | 1132 |
| dickens, brotli 5 | 45, 3.086 | 44, 3.014 | 391 | 438 |
| mozilla, brotli 5 | 56, 3.029 | 53, 3.109 | 294 | 415 |

Of the rest: zstd's levels 5 to 12 are at two thirds of its speed for the same
ratios, 14 to 19 at about its own, within 1.5 % of its ratio; gzip 9 is 4.6 %
smaller than .NET's and a third as fast. Dictionaries trained are as good as
`zstd --train`'s.

Brotli's bytes beside those of the reference encoder, 1.2.0 (window 22):

| | bytes | Sable 5 | reference 5 | Sable 9 | reference 9 | Sable 11 | reference 11 |
|:--|--:|--:|--:|--:|--:|--:|--:|
| a page of HTML | 431 | 243 | 221 | 243 | 224 | 183 | 171 |
| Markdown | 8,000 | 3,522 | 3,547 | 3,507 | 3,538 | 3,114 | 3,095 |
| Markdown | 486,081 | 165,340 | 170,285 | 162,271 | 164,505 | 151,923 | 150,818 |
| Sable source | 1,736,381 | 363,918 | 368,967 | 350,087 | 349,172 | 320,229 | 311,882 |
| a library's machine code | 2,000,000 | 369,242 | 365,129 | 355,665 | 360,564 | 334,198 | 326,774 |
| rising numbers of 32 bits | 400,000 | 122,558 | 117,856 | 120,525 | 117,848 | 120,503 | 149,300 |
| vertices (F32, F32, I32) | 240,000 | 88,023 | 90,998 | 79,635 | 88,563 | 78,846 | 74,598 |
| a smooth RGB image | 300,000 | 258,712 | 240,154 | 250,626 | 232,999 | 208,408 | 176,292 |
| indices of a mesh, 32 bits | 240,000 | 35,151 | 36,494 | 34,785 | 36,479 | 38,222 | 30,442 |

Quality 11 takes as long as the reference's, 10 two thirds.

### Archives

`Sable.IO.Archives` reads and writes zip and tar, and reads 7z.

- **`Archive`** is an archive of any of the three, known by how it begins and
  not by its name (but tar compressed by brotli or as zlib does, which only a
  file's name says). It is opened from a file, from memory or from any
  `Reader & Seekable`, and read from there as long as it is; `entry(named:)`,
  `reader(for:)`, `read` and `extract` are as those of `ZipArchive` and
  `SevenZipArchive`, a zip's password among them. Opening one stops at
  `ArchiveLimits`: the entries, and the bytes that list them. Entries of a
  compressed tar or a solid 7z folder are decompressed once where they are
  read in their order, in part or whole.
- **Extraction stays in its directory.** A name with "..", a root, a drive or
  a zero in it fails, with "/" between its parts or a backslash; on Windows,
  and where `portableNames` asks, so do devices' names and those Windows
  changes. Each directory on the way to a file is looked at, not through
  links, before it is entered, and a file is made anew (`createNew`) or
  replaces what was there, never written through. A symbolic link is made
  only if its target is inside however the system goes there: one that goes up
  ("..") from what is not a directory extracted before it, another link or a
  name that has nothing yet, is refused, as it may lead out; a hard link only of
  a file that is. Set-id bits are dropped. Limits bound the entries, each
  one's bytes and all of them; a program that swaps directories meanwhile is
  not defended against.
- **Some of the entries, by other names.** `extract(to:options:_:)`, of
  `Archive`, `ZipArchive`, `SevenZipArchive`, `Zip` and `Tar` alike, asks a
  closure where each `ArchiveEntry` goes: a name in the directory, or none to
  pass it over. `ExtractOptions.strippedComponents` leaves out so many of the
  first parts of that name, or of the entry's own where there is no closure
  (`tar --strip-components`), and passes over what has no more. Everything
  above is asked of the name that comes of it, and nothing of the archive's
  own: a symbolic link's target is looked at from where the link is made. The
  whole of a name is refused where it leads out, the parts left out too. A
  tar's hard link is made to where the file it names went, and fails where
  that was passed over, as its bytes are gone by then.
- **Zip** takes what the central directory says, and refuses an entry whose
  own header says another name or method, entries that overlap (the bombs
  that are a thousand times their size are made so), and bytes that are more,
  fewer or others than said. Names are UTF-8 where they say so, or are so on
  Unix, else code page 437. A time is the extended field's or NTFS's, in
  UTC, or MS-DOS's, as if it were. An entry is stored, or by deflate, bzip2, LZMA, xz
  or Zstandard (`ZipMethod`), read and written, or by Deflate64, read only.
  `Zip.update` keeps the fields of the entries it leaves alone, whichever
  program's they are, their internal attributes and the version they need,
  but for Zip64's field, which it makes anew. Its closure sees the entries
  there are (`ZipChanges`) and puts in bytes, files, directories and links,
  takes entries out, gives them other names with no bytes compressed again,
  and has the archive's comment; where it throws, nothing is changed.
- **Tar** refuses sparse files, and a header's records of more than a
  megabyte, as it does all that its global headers say. Those give each entry
  after them the fields it has none of its own for (a time, a user); the rest
  is the reader's, once (`globalAttributes`). What no field is for is kept as
  the bytes it is (`attributes`), a file's extended attributes too
  (`extendedAttributes`), and is written again so. What ustar has no room for is
  written as pax's records, or as GNU tar's, as the format asks. `Tar.create`
  gives each entry the numbers of its file's owner and group, unless
  `owners: false` leaves them out; nothing is done about owners as files are
  extracted.
- **Zip encryption** is WinZip's AES (128, 192 or 256 bits), read and
  written, and PKWARE's ZipCrypto, read only (`ZipEncryption`). AES's
  authentication code is checked over all of an entry's encrypted bytes, those
  its decompressor ends before too; AE-1's CRC is checked, AE-2's is none.
- **7z** is read: LZMA, LZMA2, PPMd, deflate, Deflate64, bzip2 and stored, after the
  branch filters (x86's BCJ and BCJ2, ARM's, ARM Thumb's, ARM64's, IA-64's,
  PowerPC's, RISC-V's, SPARC's) and delta, headers so too. One encrypted with a
  password (AES-256, the key made by 2^24 rounds of SHA-256 at most) is opened
  with it, as its names may be encrypted too. Nothing but a checksum says that
  it is right: what cannot be read is `.PermissionDenied` until something has
  been, and then damaged. 7z is not written.
- Not there: archives in parts, zip's PPMd and older methods, and zlib-wrapped or
  brotli tars known by their bytes.

### Syntax trees

`Sable.Syntax` is for languages whose parsers are written by hand, as
Roslyn's are and as the compiler's own is: Vixen's Raven, VXML and VCSS
(#325), and the self-hosted compiler. It holds no parser and no grammar.

- **Green and red.** A `GreenNode` is a node, a token or a piece of trivia:
  its kind (the language's `U16`), its width in UTF-8 bytes and what it is
  made of, with no position and no parent, so that trees can share it. Every
  byte of the text is in one token or piece of trivia, and the root's
  `fullText` is the text. A `SyntaxNode` is a green node in its place, made
  the first time the tree is walked there and kept; two for one place are
  `==`.
- **Errors are in the tree.** A parser puts a missing token (no text, no
  width) where it expected one, and a `SyntaxDiagnostic` on the token or node
  it is about, relative to it. A node knows whether anything in it has
  either. A node's own stays on the text it is on when what is in the node is
  edited, rewritten or laid out: it moves with that text, is empty at the
  place where the text was once that is gone, and is on what is in its place
  where that was replaced; one of no text stays after what is before it. The
  edits of `SyntaxNode` know what became of each token; a program's own
  rewriter, `withSlots` and `with<Slot>` go by which tokens the old children
  and the new have in common.
- **Diagnostics.** A language declares each kind of diagnostic once, a
  `DiagnosticDescriptor`: a code, a title, a message with holes (`{0}`), a
  category and a default `Severity` (Sable.Diagnostics', which validation
  shares). A parser's `SyntaxDiagnostic` and a later phase's `Diagnostic`
  (with a `SourceLocation`: file, span and text, outside any tree) are each
  made from one; a `DiagnosticBag` collects them, `SyntaxTree.diagnostics`
  gives the tree's own as `Diagnostic`s, and `DiagnosticFormatter` writes
  them as `path(line,col): error CODE: message` with the source line
  underlined, by the columns of a terminal, and after it the other places the
  diagnostic is about (`additionalLocations`), each with its line. A
  `DiagnosticConfiguration` says how they are reported, as an `.editorconfig`
  and pragmas do: a severity, or none, for a code, a category or all of them
  in the files a pattern matches, the suppressions of each file, and
  `warningsAsErrors`.
- **Text.** `SourceText` is a text with its line index (`LinePosition`:
  line and UTF-16 column from 0, as an editor counts; its lines end at each of
  Unicode's line breaks, or, with `lineBreaks: .Editor`, where the Language
  Server Protocol ends them) and, when made by
  `withChanges`, the edits that made it: `changes(since:)` is what a reparse
  passes `SyntaxReuse`.
- **A parser's tokens.** `TokenStream` reads a lexer's `LexedToken`s, trivia
  among them: lookahead past trivia, splitting a token (`>>` into `>` `>`),
  tokens skipped in recovery, marks to go back to (`mark()`, `reset(to:)`),
  which takes back the splits and skips made since, a high-water mark of how
  far the parse looked (`reach`), which stays, and the tree's tokens made
  with the trivia before them.
- **Incremental reparse.** `SyntaxReuse` maps the new text's positions to the
  old one's across the edits, and gives the parser, where it asks, the largest
  old node that starts there, that no edit came within a margin of, and that
  has no missing token or diagnostic. The parser takes it whole and moves its
  lexer past it. So a reparse makes the nodes of what the edit touched and of
  the nodes holding it; it still walks the list the kept nodes are in, which
  is not balanced. A parser whose parse of a node looks past its end passes
  each node's reach, and one that keeps its lexer's tokens asks with the old
  and the new ones, so that a node is kept only if its text and the tokens up
  to the next one the parser sees lex as they did.
  `GreenNode.isEquivalent(to:ignoringTrivia:)` compares two trees, with or
  without their trivia, and `isEquivalent(to:topLevel:)` without looking into
  what the language marks as bodies. `SyntaxTree.withChangedText` reparses a
  new text with what it may keep, and `changes(since:)`/`changedSpans(since:)`
  are what changed between two trees, found by passing over what they share.
- **Queries.** `descendantNodes`, `descendantTokens`, `descendantTrivia` and
  `descendants` are lazy (only the path down is kept), with a span to stay in,
  a predicate for which nodes to go into, and `intoTrivia` for the trees of
  structured trivia; `token(at:insideTrivia:)`, `trivia(at:)`,
  `node(covering:innermost:)` (by width) and `firstAncestor` find by place. A
  node of `GreenNode.indexedSlots` slots or more keeps its slots' offsets, so
  a long list is indexed in constant time. Red nodes are made once and kept,
  as Roslyn's are: a parent keeps its children in `OnceSlots`, each holds its
  parent `unowned(unsafe)`, and a `SyntaxNode` is a handle that keeps the
  root, so there is no cycle.
- **Changing trees.** A `SyntaxRewriter` makes a tree again, the nodes on a
  path to a change only; `@syntax` writes `<Language>Rewriter`, a `visit` per
  kind giving the green node to put in its place (none takes it out of a
  list, a separated list's separator with it). Each view has a `with<Slot>`,
  which, as `make`, ends the program where what it is given is not of the
  slot's kinds: those of `@tokens`, or of the slot's view (a `GreenNode` does
  not say its kind in its type; the items of a list are not looked at).
  `replacing(nodes:)`, `replacing(tokens:)`, `replacing(trivia:)`,
  `inserting(_:before:)`/`after:` and `removing(_:keeping:)` make many changes
  in one rebuild, in the trees of structured trivia too. What they are given
  is in the node they are asked of: a node, token or piece of trivia of
  another tree, or of the same tree before an earlier edit, ends the program,
  for the edit would be lost with nothing said. To edit a node again, mark it
  with `tracking` and take it from the edited tree with `currentNode(of:)`. A `SyntaxAnnotation`
  on a green node survives rewrites, edits and reuse; `tracking` marks nodes
  and `currentNode(of:)` finds one again in a later tree, by the tree it was
  tracked in and its place there. `SyntaxReference` is a node's place, a
  tree and a path of slots: a small Sendable value that keeps its tree, and
  finds the node by a walk down the path when asked.
- **Trivia.** `GreenNode.trivia(_:structure:)` is trivia with a tree of its
  own (a doc comment, a directive), and `trivia(_:_:elastic:)` white space a
  formatter may replace: `normalizingWhitespace` lays a tree out as a
  `SyntaxLayout` says (a space, a line, an empty line between two tokens), or
  only its elastic gaps; a node inside a tree is kept
  apart from the tokens around it, whose trivia stays.
- **`@syntax`** on a union describes a language: a case with no payload is a
  kind of token (`@trivia`: of trivia), one with a payload a kind of node,
  each labeled value a slot, `@category("...")` the categories it is in. For
  a union `L` it writes `LKind`, a `<Case>Syntax` view for each kind of node
  and a `<Category>Syntax` for each category, with an accessor per slot and a
  `make` that builds the green node, and `LVisitor`, whose `walk` calls each
  kind's `visit`, `visit(token:)` for each token where it is in the text and
  `leave` after what is in a node, and `LRewriter`. `@text("(")` on a kind of token is its one
  text (`LKind.text`); `@tokens(open: "OpenParen", op: "Plus|Star")` on a
  node names the kinds a token slot holds, which `make` checks and, for one
  kind with a text, fills in by default; `@body("block")` names the slots
  top-level equivalence passes over (`LKind.isBody`). On a `@base` case both
  say it of every node of the category; a node's own `@tokens` for a slot wins
  over the category's. `tests/lib/Sable.Syntax/Calc.sb` is a language described
  this way, with a parser that reparses incrementally.
- **Shared views and shared slots.** `@kinds("UnaryPlus", "UnaryMinus")` on a
  node case gives several kinds one view, whose `make` takes the kind. `@base`
  makes a case a category rather than a kind: its slots are ones each of its
  nodes has, by name and type, and its view reads them from whichever node it
  is. A `@base` case may be in a category itself, so categories nest: a name
  is a type and an expression. `SyntaxTokenList` is a slot of tokens, as a
  declaration's modifiers. `tests/lib/Sable.Syntax/Raven.sb` and `Vxml.sb`
  are Vixen's Raven and VXML, translated from their `Syntax.xml`.

### Geometry

`Sable.Math.Geometry` is what System.Numerics has of vectors, matrices,
quaternions and planes, and the bounds and rays a game engine asks with them.
Its conventions are stated once, here, and each is asserted by
`tests/lib/Sable.Math.Geometry/ConventionTests.sb`:

| | |
|---|---|
| Handedness | right-handed: X × Y is Z |
| Up, forward | +Y, -Z (+X is right) |
| Vectors | rows: a point is moved as `v * m` |
| Storage | by rows: `m11 m12 m13 m14 m21 …` |
| Translation | the last row, `m41 m42 m43`: bytes 48 to 60 |
| Composition | `local * parent`, left to right, of quaternions too |
| Angles | radians, counter-clockwise with the axis pointing at one |
| Euler angles | yaw (y), pitch (x), roll (z) of the body, in that order |
| Quaternions | x, y, z, then the scalar w; `q` and `-q` turn alike |
| Depth | 0...1, reversed: the near plane is 1, the far plane 0 |
| Winding | counter-clockwise seen from a plane's front |
| Planes | `normal · p + d` is 0; the front is where it is above 0 |
| Textures, pixels | from the top left, y down |

A matrix of row vectors by rows is, byte for byte, the matrix of column vectors
by columns that does the same, which is what GLSL, HLSL and SPIR-V read by
default: it is uploaded as it is. .NET's Matrix4x4 is the same bytes.

- **Where .NET differs.** .NET's projections run depth forward; here they take
  `depth: .Forward` for that. .NET's `Quaternion *` is Hamilton's product,
  which turns by the right first; `a * b` here is its `Concatenate(a, b)`. The
  zero vector normalizes to zero, and the zero quaternion to the identity,
  where .NET's are NaN; any other vector has a direction, however short or
  long, and one with a component that is not finite gives NaNs. `inverted()`
  is an optional, where .NET gives a matrix of NaNs and false; so is
  `decomposed()`, whose mirror is in the scale's x where .NET's is in the
  greatest, and which has a rotation for a sheared matrix, where .NET's is
  false. A camera or a billboard whose `up` is along its way takes another,
  where .NET's matrix is flat. `slerp` and `nlerp` hold the amount to 0...1.
  `Plane.transformed(by:)` normalizes. `viewport` is .NET's left-handed one,
  the one that keeps depths as they are. There is no left-handed camera.
  For all else the two are near each other, not the same bits: .NET fuses and
  estimates as its processor can. `DotNetTests.sb` holds them to a relative
  2e-5 on results that .NET gave (`tools/conformance/geometry/reference.cs`).
- **The same bits everywhere.** What is made of `+`, `-`, `*`, `/` and the
  square root is the same on every processor, at every level of optimization
  and in the interpreter: nothing is fused, estimated or reassociated
  (`DeterminismTests.sb` has the bits). So is `slerp`, which has a sine and
  an arc cosine of its own for that. The exceptions are what takes the
  platform's sine, cosine or tangent: rotations and quaternions of an angle,
  the angle of a quaternion or between two vectors, skews, and the perspective
  of a field of view.
  A simulation that must agree across machines makes those once, or not.
- **Equality** is exact and IEEE's (`-0 == 0`, a NaN equals nothing), hashes
  agree with it, and what is near is `nearEqual(_:tolerance:)`: relative above
  1 and absolute below.
- **Layout.** Plain structs of their components, aligned to 4 as C's: 8, 12,
  16, 24, 36 and 64 bytes. `@inline_layout` is not for them (it makes a counted
  block of a value); a struct is already its bytes. They are not aligned to 16, so that
  an array of Vector3 is a tight vertex buffer and a field costs no padding;
  loads of four lanes need no alignment on either processor. std140 and std430
  align a `vec3` and a `mat3`'s columns to 16, which is the buffer's padding
  to lay out: a `Vector4` or a `Matrix4x4`, or an `@align(16)` struct around
  the field. They are PlainData, so `components` views an array of them as
  `F32`s and Sable.Core's `bytes` as bytes, the same buffer with no copy, and
  `withMutableComponents` lends the `F32`s to change in place, all safe code
  (`reinterpreted(as:)`, docs/02 §2.5); `simd` and `init(_: SIMD)` go to and
  from a register. An array of `Vector3D`, which is no `FloatComponents`, has
  both of the same names, of `F64`s.
- **Scalars, and F64.** The types are of `F32`, not generic: generics cost
  nothing specialized, but code compiled once for every type (an opened
  call's) would call an addition through a witness,
  and every signature and message would say `Vector3<F32>`. What an engine
  wants in `F64` is positions in a large world, which is `Vector3D`, and
  `relative(to:)` makes them `F32`s from a camera; rotations, scales and the
  matrices then made are `F32`.
- **Speed.** The arithmetic is written out by component, which LLVM makes the
  vector instructions of (as fast as `SIMD<F32, 4>` written by hand, and
  quicker in the interpreter); only `slerp` takes lanes itself. Slices are
  moved by `transformPositions(_:into:)` and its kin. Nothing allocates but
  `corners` and `toArray()`, which are arrays: `corner(_:)` is not. See
  `benchmarks/library/{matrix-multiply,matrix-invert,transform-points,quaternion-blend,frustum-cull,vector-particles}`.
- **Delaunay meshes.** `DelaunayTriangulation` and `DelaunayTetrahedralization`
  take the points in any order and insert them in one of their own: in random
  rounds, each some eight times what came before it, along a Hilbert curve
  within a round. So 320,000 points in no order take as long as the same points
  sorted, and a mesh is the same each time it is made. A mesh has each
  element's neighbors, its hull and the element that holds a point
  (`benchmarks/library/delaunay`).
- **Others' conformances.** Serializable is in Sable.Serialize and Arbitrary in
  Sable.Testing, so that a program of vectors has neither module.

### Sparse linear algebra

`Sable.Math.Sparse` solves the systems of meshes and grids: a Laplacian's
(conjugate gradients, multigrid, Cholesky), a least-squares fit's (CGLS, LSQR,
LSMR), and those that are neither symmetric nor definite (MINRES, BiCGSTAB,
GMRES, LU); and finds a few eigenpairs of a symmetric operator (Lanczos,
LOBPCG). The matrices are kept by rows (`SparseMatrix<T>`, of F32, F64 or
Complex), by columns (`SparseColumnMatrix`) or as one triangle
(`SymmetricSparseMatrix`), built from triplets (`SparseMatrixBuilder`) or read
from a Matrix Market file; the solvers are of F64. The iterative ones take a
`LinearOperator`, so they also run matrix-free, but for three that read the
matrix's entries and take a `SparseMatrix<F64>`: `LeastSquaresSolver` (CGLS,
for its columns' scaling), `AlgebraicMultigrid` and `Relaxation`.
It began as the port of Vixen's solvers (`Vixen.Geometry.Uv/Solving`), whose
contract it keeps: `tests/lib/Sable.Math.Sparse` has Vixen's tests, and the
iterations and bits of its solves of the Poisson and Kershaw systems are the
C#'s (`benchmarks/support/dotnet/VixenSolving.cs` is that C#).

**Every result is the same bits at any degree of parallelism.** A reduction —
a dot product, a norm, a row of a product — is summed by one thread in index
order; threads split only work whose writes are apart: the rows of a product,
and the rows of one color of a multicolor Gauss–Seidel sweep. Sable does not
contract `a * b + c` to a fused multiply-add on its own, which this relies on.
`degree` and `grain` therefore change how long a solve takes and never its
answer, on every target;
`SolverDeterminismTests` and each solver's tests hold every solver to it.

A solve starts from what the solution vector holds (a warm start), runs at most
its budget of iterations, stops early where its next step would divide by
nothing (reported as `stoppedEarly`, not thrown), and reports the true
residual; asked to, it records the residual of each iteration. Wrong shapes
and negative budgets are a caller's bug and trap.

On one thread — at `degree` 1, or where the matrix's entries and rows together
are fewer than `SparseMatrix.parallelThreshold` — a solve that records nothing allocates
nothing an iteration, and a V-cycle allocates nothing. On several, what each
loop that is shared out needs is allocated: an object for each run of rows
handed out (at a `grain` of 0 at most four a thread and four more) and about
eight besides, all small and given back as the loop ends. A
conjugate-gradient iteration has one such loop, its product, and a multicolor
sweep one for each color, whose threads store the new values where the
solution is.

The direct factorizations keep the analysis of a pattern apart from the
arithmetic, so that one pattern is factored many times. `SparseCholesky` is
supernodal and left-looking: columns that share a pattern (or nearly, by
CHOLMOD's rules of relaxation) are factored as a dense block, four columns of
each update at a time, in an AMD order postordered. `SparseLU` is Gilbert and
Peierls's, with partial pivoting, its columns in COLAMD's order. Both are
sequential, so both are the same bits on every run. Both are `Sendable`, so
tasks may solve with one at a time, and both solve for the columns of a dense
matrix (`solve(dense:columns:)`), a row of them at a time, to the bits each
column has alone; the LU also solves the transposed system.
They have a `determinant` and a `logDeterminant`, as the dense LU and Cholesky
factorizations of Sable.Math.Tensors do.

`tools/conformance/sparse` solves matrices of the SuiteSparse Matrix
Collection with each solver and with dense Gaussian elimination, every night
(`sparse.yml`). The benchmarks `sparse-conjugate-gradient` and
`sparse-least-squares` are Vixen's solves against its C#;
`sparse-cholesky` (a 30 by 30 by 30 seven-point Poisson matrix) and
`sparse-multigrid` (a million-unknown Poisson solve by multigrid-preconditioned
CG) stand alone: no other language's standard library has an equal, and a
third-party one (CHOLMOD) is neither built nor run here.

### Tensors

`Sable.Math.Tensors` is .NET's `Tensor<T>` and NumPy's `ndarray`: a shape, and
elements in one array laid out by strides, row-major unless made column-major.
A `Tensor` owns its elements and is a value, copied on write.

- **Views.** `t[.All, .range(1..<3), .step(2)]` (any number of indices, a
  variadic subscript; a negative step goes backwards, as NumPy's `::-1`) is a
  `TensorView`: an offset and strides over the same
  elements, nothing copied. As a slice does (docs/02 §2.5), a view shares its
  storage the way a second copy of the array would: it may be kept, and the
  tensor's later writes are not in it. Writing in place is lending: a
  `MutableTensorView` is had only as an `inout` parameter, of
  `t.withMutableView([...]) { ... }` or an array's
  `withTensorView(shape:) { ... }`, which give the view the elements and
  take them back, so nothing else reaches them while it writes (§2.3's
  exclusivity) and nothing is copied. The view is `@noncopy`: `a = b` of two
  does not compile, and `a.assign(b.view)` copies the elements.
- **NumPy's rules.** Broadcasting (shapes aligned at their last dimensions,
  each pair equal or one of them 1), basic indexing (`.At` drops the
  dimension, a negative place counts from the end, a slice's bounds are
  held to the dimension, `.NewAxis`), reductions along an axis with or
  without `keepingDimension` (`sum`, `product`, `mean`, `min`, `max`, `variance`
  and `standardDeviation`, a sample's unless told), or along several at once
  (`sum(axes: [1, 2])`, and `mean`, `min` and `max`), running sums
  (`cumulativeSum(axis:)`), `argmax` the first greatest, and `matmul`'s
  vectors and stacks. A NaN is passed over by `min`, `max`, `argmin` and
  `argmax`, of the whole and along an axis, unless there is nothing else:
  NumPy's `nanmin` and `nanmax`, as an array's `min()` does. `tools/conformance/tensors/numpy_cases.py` writes
  `tests/lib/Sable.Math.Tensors/NumpyTests.sb` from what NumPy makes of each
  case; its output must be the file in the repository.
- **matmul.** F32 and F64 matrices go by a kernel of vectors: a tile of four
  rows by sixteen F32s (eight F64s) kept in registers, each element of A
  times a row of B added in by a fused multiply-add. Two column-major
  matrices give a column-major product of their elements as they lie (the
  product of the transposes the other way round). 512 x 512 of F32 takes
  3.4 ms against 12.9 ms for .NET 11 with System.Numerics.Tensors 11.0, whose
  Tensor has no matrix product (its Multiply is elementwise), so the port is
  TensorPrimitives' MultiplyAdd, a row at a time
  (`benchmarks/library/tensor-matmul`, Apple M1 Max); on an Intel Raptor
  Lake (AVX2, Windows) 2.7 ms, the kernel being `@vectorized`: x86-64's
  baseline has no fused multiply-add, and calls libm's `fmaf` a lane at a
  time (170 to 300 ms, `SABLE_PORTABLE=1`). Where either matrix is more than
  1 MiB the two are packed in blocks the caches hold, for the same bits:
  2048 x 2048 takes 216 ms there, 74 times 512 x 512, and 730 ms unpacked. OpenBLAS is on neither
  this machine nor CI's image; CI's NumPy job logs NumPy's matmul of the same
  matrices, which is the OpenBLAS its wheel brings. Other number types
  multiply element by element.
- **Linear algebra** of a matrix of F32s or F64s (generic over
  `BinaryFloatingPoint`), NumPy's linalg on rank 2: `LUFactorization` (partial
  pivoting, getrf's), `CholeskyFactorization` (none unless positive definite),
  both with a `logDeterminant`,
  `QRFactorization` (Householder, geqrf's reflections, so R's signs are
  LAPACK's; Q reduced; a least-squares `solve`), `SingularValueDecomposition`
  (one-sided Jacobi, reduced, with `rank`, `conditionNumber`, `pseudoinverse()`
  and the least-squares `solve` of least norm, whatever the shape and rank),
  `SymmetricEigendecomposition` (cyclic Jacobi, values from the least up) and
  `Eigendecomposition` (any square matrix's values and vectors, as `Complex`es,
  EISPACK's hqr2), each made by a static `factor`
  as Sable.Math.Sparse's are; on the tensor, `determinant()`,
  `logDeterminant()` (NumPy's `slogdet`, a sign and a logarithm), `inverse()` and
  `Tensor.solve` by LU, `norm()`, `trace()`, `diagonal()` (a view), and `eigenvalues()` of any square matrix (balanced,
  reduced to Hessenberg form, then Francis' double-shift QR, EISPACK's as
  Numerical Recipes gives them) as `Complex`es ordered by their parts.
  `tools/conformance/tensors/numpy_linalg_cases.py` writes
  `tests/lib/Sable.Math.Tensors/NumpyLinearAlgebraTests.sb` from NumPy's
  results to ten digits, which F64 results must be within 1e-9 of and F32
  within 1e-4, scaled by the greatest. They go a row at a time
  (`RowOperations.sb`), not blocked: for the sizes a program solves on the
  side, not LAPACK's.
- **Elementwise work** goes a run at a time (`Runs`): the dimensions every
  operand lets it merged, so that two contiguous tensors, or one and a
  number, are one run, and a broadcast operand repeats within a run by a step
  of zero. F32 and F64 arithmetic, negation and sums are Sable.Math's strided
  kernels (`StridedKernels.sb`, TensorPrimitives' over runs), a vector at a
  time; other number types a loop of their own operator; a closure is called
  an element only for `map` and `zip`. A tensor's arithmetic with a number,
  or with another broadcast to its shape, writes over its elements where
  nothing else holds them (Sable.Core's package `isUniquelyReferenced`): the
  temporary of `t + bias` in `(t + bias) * 0.5`. That, summed along an axis of
  a 256 x 256 x 16 F32 tensor, takes 0.95 ms and 4.25 MB against .NET's 1.21
  ms and 4.25 MB over TensorPrimitives, and 2.09 ms with its Tensor<T>.
- **Comparisons and masks.** `isLess(than:)`, `isLessOrEqual(to:)`,
  `isGreater(than:)`, `isGreaterOrEqual(to:)` and `isEqual(to:)` take a tensor,
  broadcast, or a number, and give a `Tensor<Bool>`. That has a `SIMDMask`'s
  names: `anyTrue`, `allTrue`, `trueCount`, `~`, `&`, `|` and `^`, and
  `Tensor.select(mask, a, b)` is NumPy's `where`. `min(_:)` and `max(_:)` of two
  tensors pass a NaN over, as the reductions do, and `clamped(to:)` is a
  number's.
- **As text,** NumPy's form: `"\(t)"` is the elements by rows, row-major
  whatever the layout, `[[1, 2],\n [3, 4]]`, with `...` in the middle of a
  dimension of more than 6 once there are more than 1,000 elements; a spec
  (`"\(t:.2)"`) is for each element, and `?` says the type, the shape and the
  layout too. A view writes the part it shows.
- **Layouts.** A result is column-major where its operands of its shape are
  (a broadcast one does not count), and arithmetic with a number keeps the
  tensor's layout; `transposed()` is the same elements in the other layout,
  nothing copied. Asked for: `laidOut`, `toTensor(layout:)`,
  `reshaped(_:layout:)` (NumPy's `order='F'`), `map(layout:)`, `zip(layout:)`.
- **DLPack.** `toDLPack()` hands a tensor or view to another library as a
  DLManagedTensorVersioned (read-only) or the legacy DLManagedTensor, nothing
  copied: the struct, its shape and strides are C's memory
  (`runtime/dlpack.c`) holding a reference to the elements' buffer, shared so
  that the consumer's deleter may let go of it from any thread; a write to the
  tensor afterwards is to a copy. `fromDLPack` takes one in: its elements a
  foreign array (below), the struct's deleter called when the last reference
  goes; copied, and the deleter called at once, where no layout fits the
  strides or a tensor is asked for of read-only elements. Read-only are those
  a versioned struct's flag says are, and those of any struct the program's
  own runtime made, which the tensor, its copies and its array may hold: a
  legacy one is known by its deleter (#1078). A `TensorView`, which is only
  read, shares them. Another library's legacy struct is written through, and
  so is one from a shared library with a Sable runtime of its own, whose
  deleter is at another address: between two of those, the versioned struct.
  A struct is taken once. Of the CPU and
  DLPackElement's types (integers, floats, BF16, `Complex`), or of Bools, which
  are copied when taken in, as any byte but 0 is true there; unsupported, a trap, where
  pointers are 32 bits (WASI).
- `Array2D<T>` and `Array3D<T>` are rectangular arrays of any element, for
  grids rather than arithmetic, .NET's `T[,]` and `T[,,]`: made of a value, the
  elements, a closure of the place or a tensor, `Hashable` where their elements
  are, with `contains(row:column:)`, `places` to loop over, `map`, `toTensor()`,
  and `withMutableElements` and `withMutableRow`, which lend the elements to be
  written where they lie (`row`, `column` and `transposed` of a grid, `layer` of
  three dimensions).

### Decimal

`Sable.Math.Decimal` is exact base-10 arithmetic for money and quantities,
and it takes .NET's `decimal` layout rather than IEEE 754-2008's
`decimal128`: a 96-bit coefficient, a scale of 0 to 28 and a sign, in one
`U128` laid out as `decimal.GetBits` gives it (`bits`, `fromBits`). Why:

- **The data it meets.** Base-10 numbers come from accounts, prices and
  databases, and there the layout is .NET's — `System.Decimal`, and
  `rust_decimal`'s, which copied it. Reading one is a copy, and every
  value of one is a value of the other; `decimal128`'s 34 digits and its
  exponents to ±6144 are a scientific type's, and F64 and BigInt are there
  for science.
- **Every value a number.** `decimal128` has NaNs (quiet and signaling),
  infinities, a signed zero and many encodings of one value (cohorts);
  each is a case for comparison, hashing and every caller. A Decimal has
  none of them, so it is `Comparable` and `Hashable` without asterisks and
  overflow traps as an integer's does. Its zero has no sign.
- **Cost.** A coefficient is a U128, so a sum or product at one scale is
  an integer instruction or two; 192 bits are used only for a product, or
  a scale raised more than nine places, that needs them, and a division
  is U64 steps wherever the coefficient fits 64 bits. BID's decimal128
  needs 113-bit coefficients unpacked and a 34-digit product's 226 bits
  at every multiplication. Against .NET's `decimal` on the same work
  (`benchmarks/library/decimal`: a million invoice lines
  multiplied, rounded to the cent, summed and divided three ways) it is
  1.26 times .NET's time — most of the difference the 128-bit divisions of
  long quotients, which compiler-rt does in software.

Rounding is .NET's too: what does not fit 28 places or 96 bits is rounded
to nearest with ties to even, quotients with no end take every place that
fits, and `rounded(scale:_:)` takes any `RoundingRule` (to nearest with ties
to even by default, as `Math.Round`). A value keeps its scale — 1.20 and
1.2 are equal and hash equal, but write themselves differently — and
`quantized(scale:_:)` and `normalized()` are the General Decimal Arithmetic
specification's `quantize` and `reduce`. Parsing reads digits, a point and
an exponent and rounds what does not fit; formatting writes every place of
the scale, plainly, and takes a format spec as a float does (Sable.Core's
`FormatSpec.formatDecimal`). Its tests run cases of the specification's
examples and decTest files, at a decimal's precision.

### Fixed point

`Fixed32` is Q16.16, an `I32` that counts 2^-16, and `Fixed64` Q32.32, an
`I64` that counts 2^-32. They are for a program that must have the same bits
on every machine: a simulation in lockstep, a replay, a recorded test.

- **Integers throughout.** Every operation is integer arithmetic, the square
  root and the trigonometric functions too. A float's `sin` is not promised
  to be the same everywhere, and its sums depend on what is fused.
- **Rounding.** A product, a quotient and a conversion (`converting`) are
  rounded to nearest, ties to even; a sum or difference is exact. `exactly`
  gives none where the value would have to be rounded.
- **Traps.** `+`, `-`, `*`, `/` and a conversion whose result does not fit
  trap, as an integer's do, and so does a division by zero. `checkedAdd` and
  its kin give none instead; `wrappingAdd` and its kin, and `&+`, `&-` and
  `&*`, keep the low bits.
- **Text.** A value writes itself with the fewest digits that read back as it.
  `Sable.Serialize` writes that number, every digit of it, as a Decimal's.

### Clocks and durations

`Clock` (`Sable.Time`) is Swift's: an associated `Instant: ClockInstant`,
`now()`, `sleep(until:)`, which a cancellation ends, and `sleep(for:)`, with
a default. Code that waits or measures takes one, generic over it
(`fn retry<C: Clock>(clock: C)`), and everything in the library that does
has an overload that takes a clock beside the one that takes none, which is
the same code with `MonotonicClock()`: a struct with no fields, specialized
away. The clock is `clock: C`, the last of the values and before a closure;
the overload without it takes everything else. What is made first and set up
after, as a `Logger` and TLS's options, has `setClock(_:)`. Nothing takes the
time as a closure or as a moment that stands still. Where the time is a date,
`C.Instant == UtcDateTime`, and the default is `SystemClock()`. An
`HttpServer` and an `HttpClientHandler` hand their clock on to the TLS
options that were given none. The clocks are the systems', which differ in whether they count while
the machine sleeps:

| Clock | macOS | Linux | Windows | WASI |
|---|---|---|---|---|
| `MonotonicClock` | `CLOCK_MONOTONIC_RAW`: counts | `CLOCK_MONOTONIC`: does not | `QueryPerformanceCounter`: counts | `CLOCK_MONOTONIC`: not said |
| `SuspendingClock` | `CLOCK_UPTIME_RAW` | `CLOCK_MONOTONIC` | `QueryUnbiasedInterruptTime`, to the tick | `CLOCK_MONOTONIC` |
| `SystemClock` | `CLOCK_REALTIME` | `CLOCK_REALTIME` | `GetSystemTimePreciseAsFileTime` | `CLOCK_REALTIME` |

Interpreted programs have one clock for the first two, the monotonic one.
The runtime's timers are on the monotonic clock; the other two clocks sleep
on it and look again.

A class that keeps the clock it is given, without being generic itself,
keeps an `ElapsedClock` of it: one type for every clock, which tells the time
since it was made. Of the monotonic clock it is one object and calls no
closure. What goes by the date keeps a `HostClock` (`Sable.Hosting`).

`TestClock` (`Sable.Concurrency`) is advanced by hand. Its determinism on a
pool of threads rests on `Task.settle()` (`Sable.Core`): the runtime counts
the tasks queued or running (`active`, tasks.c), and a task that settles
parks in a list of its own until that count comes to nothing with the main
thread not running either, which is when nothing can go on. `advance` wakes
one sleeper, settles, and wakes the next. Tasks waiting for a real sleep, a
socket or the blocking pool are not waited for (`waitForSleepers` is for
those).

A `Duration` is an Int of nanoseconds. Its operators trap on overflow, the
`checked` and `saturating` forms do not; by an `F64` the product is made
exactly in 128 bits and rounded once, half to even. Its text
(`1h 2m 3.5s`) is exact and reads back as the same duration; ISO 8601's is
read with weeks and days of exactly 24 hours, and years and months, which
have no fixed length, are refused.

A timeout, lifetime or expiration that does not fit where it is counted
from means *never*: a deadline is made with `saturatingAdding`
(`saturatingAdd` of two durations), so `Duration.max` is the way to say it
and any other that is past the clock's end is the same, and a number of
seconds read from a setting that is more than a `Duration` holds is
`Duration.max` (`PoolOptions`, `CacheEntryOptions`). It neither traps nor
comes at once. On the wall clock, whose moments reach much further than a
Duration, `Duration.max` from now is 292 years on.

### Dates, times and time zones

`Sable.Time` follows jiff's design. A moment is a `UtcDateTime` (seconds
and nanoseconds since 1970 in UTC; jiff's Timestamp), and a `Date` is of one
of the years those reach, -292277022657 to 292277026596: fields or a text
of another year make none, and arithmetic past either end stops the
program. The civil types,
`Date`, `TimeOfDay` and `LocalDateTime`, are what a calendar and a wall
clock show, with no zone; `OffsetDateTime` is a moment at a fixed offset,
what RFC 3339 and RFC 2822 write; `ZonedDateTime` is a moment in a
`TimeZone`, and follows the zone's rules when it moves. A `Duration` is
exact; a `Period` (years, months, days) is by the calendar, and a month
added to the 31st of January is clamped to the end of February. A local
time that a zone's clocks skip or show twice is made a moment by an
explicit `Disambiguation` (compatible, earlier, later; or
`zonedStrictly`, which throws), and `TimeZone.offsets(for:)` says which
it is (`AmbiguousOffset`). A time is rounded and truncated to a unit as a
`Duration` is, the unit one that a day is a whole number of, counted from the
local midnight.

What the types share has one name on all of them: `durationSince(_:)` is how
long after another this is (`-` of two instants of a clock), `adding` and
`subtracting` move, `with(date:)` and `with(time:)` put one part in place of
its own, `time` is the time of day, and `to(_:)` is the same moment in a zone or
at an offset. `LocalDateTime`, which is no moment, has `zoned(in:)` and
`withOffset(_:)` instead: the moment at which clocks there show it. Each has one
ISO 8601 text, its `toString()`; `rfc3339()` is another only where that
text may have what RFC 3339 has not, a zone or the seconds of an offset.

**`DateTime` is renamed `UtcDateTime`.** Beside four other date-and-time
types, a bare `DateTime` reads as the general one, which in .NET it is
(and its Kind decides what it means); the name now says it is the UTC
moment, which is all it ever was. No alias is kept.

**The time zone database.** `TimeZone.find` reads the system's TZif files
(RFC 8536, versions 1 to 4, the footer's POSIX rule for the time after
the last change): `TZDIR`, then `/usr/share/zoneinfo` and the other places
Unix systems keep them; `TimeZone.system()` is `TZ`'s zone, then
`/etc/localtime`'s, then `/etc/timezone`'s. The id of the former is that of
the first path in its chain of links that is in a zoneinfo directory: where
the database has Europe/Bratislava as a link to Europe/Prague, a system set to
Bratislava is in Bratislava.
Windows has no TZif database. Its own zones, in the registry, have
Windows' names and at most one rule a year, not the IANA history; the IANA
data it does carry is ICU's, which Windows (10 1703 on) keeps as a file of
its own, `%SystemRoot%\Globalization\ICU\zoneinfo64.res`, an ICU resource
bundle that Windows Update replaces when the database changes. The library
reads that file itself, as it reads TZif files (`TimeZone+Icu.sb`: the
bundle's tables, arrays, strings and integer vectors, each zone's changes,
offsets and the SimpleTimeZone rule it keeps after them, made a POSIX rule
with two more kinds of day, a weekday on or after a date and on or before
it), rather than calling `icu.dll`, which would need a runtime call of its
own for each of ICU's functions and could be tested only on Windows; a
bundle written by the tests is read on every system through
`ICU_TIMEZONE_FILES_DIR`, which ICU reads too. So on Windows `find` reads
`TZDIR`, then a `zoneinfo` directory beside the executable, then ICU's
data; it costs a program nothing, where embedding the database would put a
few hundred kilobytes in every program that uses a zone and go stale with
the compiler. ICU's data has the database's changes and rules but not its
abbreviations, so a zone read from it names each offset by its number,
`+01`, as the database does where it has no name; and it is the
database's rearguard form, whose daylight saving time is never negative
(Europe/Dublin's winter is standard time), as .NET has it. Against
tzdata 2026f's TZif files, ICU's 2022g on Windows 11 agrees on every
change of offset since 1970 of every zone but the eight that tzdata
changed after 2022g (Bogota, Cancun, Merida, Casey, Tehran, Chisinau and
two of their aliases) and on the whole history of 399 of the 593 zones;
the rest differ before 1970, where Linux builds the database with its
`backzone` file and ICU does not, or after 2022. `system()` is `TZ`'s
zone (an id, a POSIX rule, or a TZif file by its absolute path, a drive's
or a share's here), else the IANA zone of the Windows id it is set to
(`GetDynamicTimeZoneInformation`'s key name, by CLDR's table below, in
the user's "Country or region"), else, where there is no data or its
clocks keep standard time all year, the rule they keep this year, as a
POSIX rule that is also its id, `<+01>-1<+02>-2,M3.5.0/2,M10.5.0/3`.

A zone found, by the id asked for, and the system's are read once and kept
for the process (`TimeZone+Cache.sb`), as .NET keeps them. A program that
runs on sees a system set to another zone, or a database updated, after
`TimeZone.clearCache()`; one that sets or removes an environment variable
itself (`TZ`, `TZDIR`) sees it at once. An id that is not found is not
kept, and of those found, which may be a text's from anywhere, 1,024 at most.

**Windows' zone ids.** Windows names a zone by an id of its own ("Central
Europe Standard Time"), one for each rule its registry keeps, which several
IANA zones share. `TimeZone.ianaId(ofWindows:territory:)` and
`windowsId(ofIana:)` convert between them on every system, as .NET's
`TryConvertWindowsIdToIanaId` and `TryConvertIanaIdToWindowsId` do, by
CLDR's windowsZones table, which the library compiles in
(`WindowsZoneTable.sb`, about 20 kB of text, two string constants searched
where they are, nothing built from them): a territory picks among a Windows
id's zones, the world's (`001`) where it has none of its own, and an IANA
id is looked up by any of its aliases (CLDR's `timezone.xml`, and the links
of the IANA database that it does not list: `EST5EDT`, a link to
America/New_York since 2024b). What
converts to an IANA id is the name the database has the zone under now,
`Asia/Kolkata`, where .NET gives CLDR's older one, `Asia/Calcutta`.
`tools/conformance/time/fetch.py` downloads the two files of CLDR 49,
`run.py --table` writes the table from them and the database's own
`tzdata.zi`, and `run.py` asks every line
of them of the library: all 1,472 answers agree.

**Patterns.** `format(pattern:)` is .NET's custom and standard date and
time format strings, in the invariant culture, and
`tests/lib/Sable.Time/PatternTableTests.sb` holds it to what .NET 11's
DateTimeOffset.ToString writes for each specifier (generated by
`tools/time/dotnet-patterns.cs`); fractions go to nine digits, .NET's
seven. `parse(_:pattern:)` reads what the pattern writes, as ParseExact:
the point before an `F` may be missing, as `format` leaves it out where the
fraction is zero.
Every type is `Parsable` as ISO 8601 (calendar, ordinal and week dates,
basic and extended, reduced times with a fraction on the last part,
24:00), and `ZonedDateTime` as RFC 9557 (`...+01:00[Europe/Prague]`): an
offset the zone has not is refused, while `Z` and `-00:00` say that the
local offset is not known, and the zone gives it. The brackets may hold an
offset (`[+05:30]`, a fixed zone) and, beyond RFC 9557, a POSIX rule, so that
`parse` reads what `toString()` writes for any zone. The tags after them
(`[u-ca=iso8601]`) change nothing: one that is not known is passed over, and
refused where a `!` marks it critical, as is any calendar but ISO 8601's.

### The file system

`Sable.IO`'s `File`, `Directory` and `Temp` go through the runtime's `fs_`
calls (`runtime/fs.c`, over `platform_fs_posix.c` and `platform_fs_win32.c`).
Times are `Sable.Time`'s `UtcDateTime`: `Sable.IO` imports `Sable.Time`, which
imports nothing and reads its zones through `Sable.Core`'s `Runtime`.

- **`Temp`'s names** are the start, twelve letters and the end: a start or an
  end with a separator of the system's paths (`/`, and `\` and `:` on Windows)
  is `.InvalidInput`, so that a name someone else gave, as an upload's, leads
  to no other directory.
- **Removing a tree** goes by what it has opened, never by a path looked up
  again. On POSIX each directory is opened in its parent's descriptor, with
  `O_NOFOLLOW`, and its entries unlinked in its own; the way up is `..`,
  checked to be the directory come from, so few descriptors are held at any
  depth. On Windows each is opened as a reparse point and deleted by its
  handle, and a directory is held, not shared to be deleted, while what is in
  it goes. A link or junction is removed and not followed, whatever another
  program swaps in meanwhile; what goes or comes meanwhile is looked at
  again, so many times. A path that is empty or a root, that ends in `.` or
  `..` (or what Windows reads as one, `...`), has a NUL or is itself a link
  is refused, by the library and the runtime both. WASI's descriptors have
  no `..`: there it is `.Unsupported`.
- **Copying** clones (`fclonefileat`; `copy_file_range` where the file system
  can), else has the system copy (`fcopyfile`, `copy_file_range`,
  `CopyFileExW`), permissions too. A file there is written over in place; one
  copied to itself is refused before it is emptied.
- **Walking** reads a directory at a time and takes each entry's kind from
  the directory, so nothing is asked of the system but the names. Following
  links, each directory's canonical path is known, and one that is being
  gone through already is not gone into again.
- **Watching** (`FileWatcher`, `runtime/watch.c`) is FSEvents on macOS, which
  is loaded when first used, inotify on Linux, its descriptor an I/O source
  of the reactor's (§6.7), and `ReadDirectoryChangesW` on Windows, heard by
  the thread pool. FSEvents says only where something happened, so the paths
  there are remembered to say what. A file is watched by the directory it is
  in, so that one that takes its place is watched too. A directory removed
  and made again is watched again on macOS and Linux, where the nearest one
  above it that is there is watched meanwhile. A rename within it is
  one `.Renamed` where the system pairs its two names: inotify's moves by
  their cookie, Windows' old and new names in one notification; FSEvents
  does not, so on macOS it is a removal and a making. What the system drops,
  or 16384 events not taken, is one `.Rescan`. A task waiting does not keep a program
  going once main has returned.
- **The interpreter** makes the same calls of the runtime as a built program.
- **File providers.** .NET's `IFileProvider` is `FileSystem`: its physical
  provider `DiskFileSystem`, its embedded one an `InMemoryFileSystem` made
  of what the program carries (`InMemoryFileSystem(embedded:
  #embed(directory: "wwwroot", bytes: true))`, spec/SYNTAX.md §21.1), its
  composite `CompositeFileSystem`, and FileSystemGlobbing's `Matcher`
  `FileMatcher`. A provider's root is its user's: `StaticFileMiddleware`
  and `StaticAssets` take one (a String or a `FilePath`), so
  `DiskFileSystem` has none of its own. An empty root is the current
  directory, as an empty path that another is joined to is everywhere in
  the library, never the disk's root; one that ends in a separator, as "/",
  gets no second one, as "//name" is another machine on Windows.
  `FileSystem.watch(filter)` returns a `CancellationToken` canceled on the
  first matching change. `DiskFileSystem` uses a `FileWatcher` on the
  directory before the first pattern or the final file name. A `.Rescan`
  also counts as a change. `InMemoryFileSystem` watches its own changes,
  including writes to files loaded from embedded resources.
  `CompositeFileSystem` links the tokens from all its layers, so a match
  in any layer cancels the token; of a layer without the directory the
  nearest above it is watched, for it to be made. Call `watch` again for the
  next change.
  A cache entry can expire on that token (`CacheEntryOptions.expiresWhen`).

### Processes and signals

`Sable.Process` starts programs through the runtime's `process_spawn`
(`runtime/process.c`, over `platform_process_posix.c` and
`platform_process_win32.c`; under WASI it throws `Unsupported`), and
`Process.run`, the blocking call, is the same start with its pipes pumped in
place.

- **Starting.** The program is found by the parent, on its own PATH, and run
  by its path: no shell, and nothing looked up again in the child's
  environment or directory. Linux forks and execs, the child making only
  async-signal-safe calls, its failure (no such directory, not a program)
  sent back through a pipe the exec closes; macOS uses `posix_spawn`, whose
  errors come back as they are; Windows `CreateProcessW`, its arguments
  quoted as `CommandLineToArgvW` reads them, and those of
  `Command.rawArgument` as they are, which is for a program that reads its
  line otherwise (`cmd.exe`, whose own rules the caller then quotes by);
  elsewhere, where a program is given arguments and no line, a command with
  one throws `Unsupported`. A batch file is refused: cmd would read its
  arguments as commands, whatever the quoting.
- **What a child has.** Its three streams and no other descriptor
  (`POSIX_SPAWN_CLOEXEC_DEFAULT`, `close_range`, a handle list), everything
  the runtime opens being closed on exec besides; no signal blocked, none
  handled, SIGPIPE as a program expects it.
- **Streams.** This program's end of a pipe is nonblocking and an I/O source
  as a socket is, so a task reading or writing one suspends (§6.7); Windows'
  are overlapped named pipes whose events the thread pool hears. Both of a
  child's outputs are read at once by `output`, so neither fills. A write to
  a child that has stopped reading throws, and raises no SIGPIPE here. A
  stream's file is opened as Sable.IO opens one, and refused with the error
  it gives; `Stdio.AppendedFile` is opened to append (O_APPEND,
  FILE_APPEND_DATA), so that what several write to it is all kept.
- **Ending.** One thread hears every child end: of a pidfd of each on Linux
  (5.3), of a kqueue's EVFILT_PROC on macOS, the thread pool's on Windows
  (`RegisterWaitForSingleObject`). On an older Linux, on Android and with no
  descriptor left, a thread of the child's own waits for it. It is heard
  before the child is reaped, and then reaped under the child's lock, the lock
  a signal is sent under: a signal never goes to an identifier that may be
  another process's. A child is reaped whether or not it is waited for.
  `kill(tree: true)` ends the job a child was put in before it ran on Windows;
  elsewhere it stops each process, waits until nothing of it runs (one in a
  `fork` goes on to the end of it), and lists what they started until nothing
  new comes, then ends them all. It does not reach one whose parent had ended
  before. A process is signaled only while it is the one that was listed: by
  its start, and on Linux through a descriptor of it.
- **Signals.** The handler notes the signal and writes to a pipe; a thread
  reads it and wakes the tasks listening. What the signal did before is put
  back when the last of them goes. A task waiting for a signal does not keep
  a program going once main has returned, as one waiting for a socket does.
- **Cancellation.** `wait` throws `Canceled`, and the child runs on:
  `withTimeout` limits a wait. `output` and `status` kill theirs.
- **Other processes.** `Process.list` and `find` read what the system says
  of every process this user may see (`runtime/process.c`'s
  `sable_process_list`, over `processes_list`): Linux's `/proc`, macOS's
  libproc and `sysctl` (`KERN_PROCARGS2`), Windows' Toolhelp snapshot and
  each process opened for its times, memory, image, token and command line
  (`NtQueryInformationProcess`); WASI and iOS throw `Unsupported`. What the
  system withholds is none. A `RunningProcess` is the process of its
  identifier and start, so one whose identifier is another's since is not
  signaled (`sable_process_signal_id`) and has ended. That is asked of the
  one process (`sable_process_mark`), and `wait` waits for the system to say
  so (`sable_process_end`): Windows by the process's handle, Linux by
  `pidfd_open`, macOS by a kqueue's `EVFILT_PROC`. Where it cannot, it asks
  again, at most every 50 ms.
- **How a program is started.** `detached` starts it in a session of its
  own (`setsid`), or on Windows with no console (`DETACHED_PROCESS`) and out
  of a job this program is in where the job lets it, its unsaid streams
  `Null`; `processGroup` in a group (`setpgid`, `CREATE_NEW_PROCESS_GROUP`),
  which `Child.signalGroup` signals (`kill(-group)`; on Windows its job
  ended, or for `.Interrupt` and `.Quit` the group sent Ctrl+Break, from the
  child's console where this program has none, `sable_process_signal_group`);
  the two together, where the group is another to join, are refused
  (`ProcessError.Conflict`), as a session's leader joins none; `noWindow` with
  `CREATE_NO_WINDOW`; `userId`, `groupId` (POSIX; a user root gives a
  program without a group brings the one the user database has for it, and
  one that is not there is refused, `ProcessError.NoUser`), `user(_:password:)`
  (Windows' `CreateProcessWithLogonW`, its UTF-8 and UTF-16 copies of the
  password zeroed once the system has it; POSIX throws `Unsupported`,
  starting a program as another user by privilege, not a password, and
  `ProcessError.Logon` the refusal), `priority` (nice, or a
  priority class) and `affinity` (`sched_setaffinity`, an affinity mask)
  as it is asked. Linux sets them in its vfork child, the ids by the
  system call itself; macOS forks for them, as `posix_spawn` cannot, and
  binds no process to processors. They go to `sable_process_spawn` as
  flags and as texts after the streams' files.
- **In a pseudoterminal.** `Command.terminal` starts it in one this program
  made (the descriptor of its slave, or on Windows an `HPCON`), its unsaid
  streams the terminal's: `setsid` and `TIOCSCTTY` between the fork and the
  exec, so on macOS too it forks, and
  `PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE` beside the list of handles inherited
  on Windows, where a stream left NULL is the console's. What says otherwise
  (`detached`, `processGroup`, `noWindow`, a password) and a terminal that is
  none or another session's are `ProcessError.Terminal`. On macOS a session's
  leader that ends waits until its terminal's output is read, and the system
  then takes the terminal from everyone: a program is read to its end, and
  the next has a terminal of its own. The library makes no pseudoterminals;
  the runtime does for its own tests (`Runtime.ptyOpen`).
- **Opening a file.** `Process.open` opens a file or URL with the
  application the system has for it: `ShellExecuteEx` on Windows
  (`sable_process_open`), which is asked first whether any application
  does (`AssocQueryString`, a URL scheme's key), as the shell otherwise
  offers to find one; `open` on macOS and `xdg-open` elsewhere
  (`openCommand`), detached. `sable_process_signal_group` and
  `sable_process_open` are builtins the compiler knows by name alone.

### The terminal

`Sable.IO`'s `Console` asks the runtime (`runtime/terminal.c`, over
`platform_terminal_posix.c` and `platform_terminal_win32.c`; on WASI a
stream may be a terminal, whose size is not told and whose mode cannot be
set) whether a stream is one, its size, and to put standard input in raw
mode; the rest — styles, the cursor, the alternate screen, `cursorPosition` —
is escape sequences, written only where standard output shows them: styles
as `ColorSupport` says (NO_COLOR, CLICOLOR_FORCE, TERM, COLORTERM), the rest
where it is a terminal, whatever CLICOLOR_FORCE says. Windows' console
is asked to read them (virtual terminal processing) and to send keys as a
terminal does (virtual terminal input); its keys are read as events, UTF-16
made UTF-8. `KeyEvent.decode` reads what terminals send: xterm's sequences, its
`modifyOtherKeys` (`ESC[27;5;13~`), the Linux console's, and the kitty
protocol's `CSI u`. Of that protocol, the keypad's keys are the digits, signs
and keys they type, F13 to F35 are `.Function`, a key that has no `Key` (Caps
Lock, a media key, a modifier alone) is `.Unrecognized`, the second number of
`97:65` is the character with Shift held, and the `:2` and `:3` of a key that
comes again or is let go are the event's `kind`. `KeyEvent.parse` reads what
`description()` writes, for the bindings of a settings file.

- **A line that is not shown** as it is typed, a password's or a token's, is
  `Console.readLine(echo: false)`: raw mode for as long as it is read, with
  Backspace, Ctrl+U and Ctrl+D as a terminal has them, and Ctrl+C still the
  program's interrupt. From a file or a pipe it is `readLine()`.
- **A task that waits for a key or a line** (`Console.nextKey`, `keyEvents`,
  `nextLine`) is suspended, its worker free, until the runtime's event for the
  wait is told (`sable_input_watch`): by a thread of the wait's own, in `poll`
  beside a pipe that ends it on macOS and Linux, and on Windows in
  `WaitForMultipleObjects` for a key and in the read itself for a line, which
  `CancelSynchronousIo` ends for a pipe and a control character for a console:
  the console goes on with a read that was canceled, and gives its line to
  nobody. No thread is started for what is there already.
  A task canceled ends its wait; what was read of a line stays in the runtime's
  buffer for the next one, `readLine` or `nextLine`. `readKey` and `readLine`
  hold the thread that calls them, for a program with no tasks.
- **Raw mode** leaves output as it was (a line feed still starts a line) and
  the interrupt's keys signals unless asked for as keys.
- **Undone however the program ends.** The runtime notes the mode it found,
  the alternate screen and a hidden cursor; it puts them back as the
  closure that asked returns or throws, at exit, before a trap's report
  (which is then on the main screen), on a fault, and in a handler it sets
  for each signal that ends a program and has no handler of the program's
  (`Signals` keep theirs; one let go gets the runtime's again): the handler
  undoes, and sends the signal again to do what it did. SIGTSTP undoes, stops,
  and on going on does it all again; in the background (`bg`, or started with
  `&`) only once the shell gives the program the terminal, which stops it
  till then (SIGTTOU). On Windows the console handler does it
  for Ctrl+C, Ctrl+Break and the window closed that the program does not
  catch, and an unhandled exception's filter for a crash.
- **What a package does to the terminal** in ways `Console` does not know
  (mouse reporting, bracketed paste, a keyboard protocol, a mode it sets
  itself) it has undone the same way by `Console.restoreAtEnd`: bytes to
  write as the program ends and as it goes on after a stop, and the terminal's
  mode as it is then. It is data, as what undoes it may run in a signal's
  handler on the thread that crashed: kept in a place of its own in the
  runtime (`runtime/terminal_notes.c`: 8 notes, 512 bytes a text, each text
  held twice so that a new one is written where no handler reads), with a
  descriptor of its own of the terminal. Each part of a program has its own;
  all of them, and `Console`'s, are undone in the reverse of the order they
  were done in, once, by whoever comes first, and the program ends after that,
  whichever thread ends it (it is waited for a second at most). A process
  forked undoes nothing of its parent's.
- **Ctrl+C** is `Signal.Interrupt` (`Console.interrupts`, in Sable.Process).
- **Tests** run a test again under a pseudoterminal the runtime makes
  (`Runtime.ptyOpen`, `ptyAttach`; `Command.terminal` where it is to be the
  test's own), type at it and read it. Windows' ConPTY has no file whose mode
  they can ask, so there most are skipped, and what is undone at the end is
  asked by a program in the pseudoconsole.

### Tracing and metrics

`Sable.Diagnostics` has OpenTelemetry's API, in the library: what libraries and
programs say of their work, and an exporter protocol for where it goes (the
console exporter here; the SDK, OTLP and Prometheus' format are
`Sable.Diagnostics.OpenTelemetry`'s, below; the runtime's own counters are
`RuntimeMetrics`, further below).

- **Nothing listening costs one load.** `Tracing.isListening` and
  `Metrics.isCollecting` read a cell of their own, by its address, with a
  relaxed atomic load. `withSpan` is inlined, its body called on both ways of
  that branch so that the closure is inlined too (`InlineClosures`), and its
  attributes are an autoclosure never worked out: a span, a counter's add and
  a histogram's record with nothing listening are below .NET's
  (`benchmarks/library/diagnostics-disabled`).
- **The current span** is a task-local of its own key, pushed and popped by
  `withSpan` and `Tracing.withContext`: it crosses every `await` and goes to
  child tasks, not to detached ones. A sampled-out span has no state, and
  still carries its context, unsampled, to its children and other processes.
- **Recording takes no lock.** An instrument's series without attributes is
  raw cells changed by atomic instructions; one with attributes is found in
  an insert-only table by reads alone, its place published by a release
  store, and only a new set of attributes takes the lock — past 2000 sets
  they are counted under `otel.metric.overflow=true`. An F64's sum, min and
  max are compare-and-exchange loops.
- **Exponential histograms** record at scale 6 (1.1 % buckets) in chunks of
  eight octaves made as values first fall in them, and are made coarser as
  they are collected, to `maxSize` buckets and `maxScale`.
- **Collection** is cumulative, from the first reader on; a reader exports
  when asked or every so often.

### The OpenTelemetry SDK

`Sable.Diagnostics.OpenTelemetry` (#249) sends what `Sable.Diagnostics`
records to an OpenTelemetry collector, with no code of anyone else's:

- **One call.** `OpenTelemetry.configure { o in ... }` reads the standard
  `OTEL_*` variables (`OTEL_SERVICE_NAME`, `OTEL_EXPORTER_OTLP_ENDPOINT`,
  `_HEADERS`, `_COMPRESSION`, `_TIMEOUT`, `OTEL_TRACES_SAMPLER` and its
  argument, `OTEL_PROPAGATORS`, the `OTEL_BSP_*` and span limits,
  `OTEL_BLRP_SCHEDULE_DELAY` and `OTEL_BLRP_MAX_EXPORT_BATCH_SIZE`,
  `OTEL_SDK_DISABLED`, ...), then the closure, and sets up a
  `BatchSpanProcessor` listening for spans, a `MetricReader` exporting every
  so often, and an `OtlpExporter` that is also the loggers' sink
  (`otel.logSink`), and sends the log records it holds every second, or as
  often as `logInterval` says. `shutdown()` sends what is left. A program
  that returns from its main without it ends all the same: what is held then
  is sent, each request within its timeout, and once one fails the rest is
  given up on.
- **Nothing waits on the collector.** A processor and the exporter hold
  bounded queues; what finds one full is dropped and counted (`dropped`). The
  exporter encodes on the caller and sends on a task of its own, retrying
  429, 502, 503, 504 and failed connections with backoff, all the attempts
  of a request within the one `timeout`: a delay the collector asks for that
  goes past it fails the request at once. `flush(timeout:)` and `shutdown`
  take a timeout, 30 seconds unless given; the first says whether all was
  sent by then, and what `shutdown` leaves
  unsent by then is counted as `failed`.
- **OTLP over HTTP, as protobuf or JSON, or over gRPC.** The export
  requests are written field by field from what the SDK holds (`Otlp`); the
  JSON (`OtlpJson`, `OTEL_EXPORTER_OTLP_PROTOCOL=http/json`) is the protobuf
  read by a table of the messages' fields, so there is one encoder. Over
  gRPC (`grpc`, port 4317) each signal's export service is called with
  Sable.Net.Grpc, by the clients `@protobuf` generated from
  opentelemetry-proto's own `.proto` files (`OtlpProto`, written by
  `tools/otlp-protos.py`, which makes it again once the generator has
  changed: the library cannot run a generator itself); the
  request's bytes ride as the message's unknown fields, not decoded and
  written again. Its retries are OTLP/gRPC's (unavailable, aborted, ...,
  and resourceExhausted where a `google.rpc.RetryInfo` says when), its
  waits, as over HTTP, drawn from half of 1, 2, 4 s to all of it, the
  headers its metadata, gzip its messages'. Over each the `User-Agent` is
  `OTel-OTLP-Exporter-Sable/<version>`, unless the headers have one. Each signal may have its own
  endpoint (`OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`, ...), and the connections
  their own authority and client certificate
  (`OTEL_EXPORTER_OTLP_CERTIFICATE`, `_CLIENT_CERTIFICATE`, `_CLIENT_KEY`);
  where one of those files cannot be used, nothing is sent over TLS and
  each export that fails says which.
  Log records carry their span's `trace_id` and `span_id` as the record's
  trace context, an `event.name` field as the event's name, and as many
  attributes as `LogRecordLimits` keep.
- **Metrics** go cumulative, or as deltas of counters and histograms
  (`MetricTemporality.Delta`; up-down counters stay cumulative), or as
  deltas of those that are recorded and cumulative where a callback gives
  the sum (`.LowMemory`): `cumulative`, `delta` and `lowmemory` in
  `OTEL_EXPORTER_OTLP_METRICS_TEMPORALITY_PREFERENCE`. A histogram made with
  no buckets, and given none by a view, counts in
  `OpenTelemetryOptions.histogramBuckets`
  (`OTEL_EXPORTER_OTLP_METRICS_DEFAULT_HISTOGRAM_AGGREGATION`), and else in
  OpenTelemetry's default bounds. A
  `MetricView` chooses instruments by name (`*` any text, `?` one
  character), meter, kind and unit, and renames, describes or drops them, or
  keeps only some attributes (merging the points that become one); its buckets apply to histograms made after it.
  **Exemplars** (`Metrics.setExemplarFilter`, `OTEL_METRICS_EXEMPLAR_FILTER`,
  trace-based by default under the SDK) keep the last measurement of each
  bucket of an explicit histogram, and the last of any other point, with the
  span it was made in; a view's dropped attributes stay on them.
  `PrometheusText` writes metrics in Prometheus' text format or
  OpenMetrics', and `mapPrometheusScrapingEndpoint()` (Sable.Web) answers a
  scrape with it. Names and labels are by OpenTelemetry's Prometheus
  mapping: a family is written once for all meters, which the labels
  `otel_scope_name` and `otel_scope_version` tell apart, and what meters of
  one name and version have under the same labels is added up; keys that become
  one label have their values joined by `;`; `By/s` is
  `_bytes_per_second`; `_total` is written once.
- **The library instruments itself** (`Instrumentation`), recording only
  where a listener or a reader is, and never inside
  `Instrumentation.suppressed`, which the exporter's own requests are: an
  `HttpClient` request is a client span whose context goes in the request's
  headers by the configured propagator, and the current baggage beside it
  (`Instrumentation.carriesBaggage`; with `OTEL_PROPAGATORS` set, only where
  it names `baggage`, and with `none` neither goes, nor is taken), and
  `http.client.request.duration` and `.active_requests`; an `HttpServer`
  request is a server span, the child of the context it carries, named for
  its route once a router has set `request.route` ("GET /orders/{id}"), and
  `http.server.request.duration` and `.active_requests`, by OpenTelemetry's
  HTTP conventions, the URL's query in neither span (`*` stands for it)
  unless `OpenTelemetryOptions.recordsUrlQuery` says so, as it may have
  tokens in it; a TCP connection is a "socket connect" span, a name
  looked up a "DNS lookup" span and `dns.lookup.duration`, and connections
  made and accepted are counted; the runtime's memory and tasks are the
  meter "Sable.Runtime" (`RuntimeMetrics`). Each meter is made the first
  time it is needed.
- **A gRPC call** is a client span named for its method
  ("demo.Calculator/Sum"), one however often it is tried again, whose
  context and baggage go in the call's metadata, and a server span within
  the HTTP server's, current in the method it calls;
  `rpc.client.call.duration` and `rpc.server.call.duration` measure it until
  its status. The names are those of OpenTelemetry's gRPC conventions since
  they are stable (1.45: `rpc.status_code`, gRFC A66's buckets); of the
  codes a server ends a call with, only those it is to blame for are errors
  of its span.
- **A database statement** run through `Sable.Data`, whatever the driver, is
  a client span named by its summary ("SELECT songs artists"), the
  operations and tables read from its words, never a value of it, and
  `db.client.operation.duration`, until its rows are read or closed, with
  the SQLSTATE it failed with; a batch is one. Its text (`db.query.text`) is
  recorded only where `OpenTelemetryOptions.recordsQueryText` says so, and
  the values bound to it never. Begin, commit and rollback are not recorded.
  A `DataSource`'s pool is `db.client.connection.count`, `.limit` and
  `.pending_requests`.
- **Resource detectors** read the process (whose `service.instance.id` is a
  random UUID, made once a process, unless it is given one), the host, the container's id
  (its cgroup, or under cgroup v2 its mounts), Kubernetes' downward API and its service account's namespace,
  and, from their environment variables and files, AWS Lambda, ECS and
  Elastic Beanstalk, Azure App Service, Functions and Container Apps, Google
  Cloud Run (services and jobs), Cloud Functions and App Engine, and Heroku
  (`Resource.cloud`). What only a metadata service knows — EC2 (IMDSv2),
  Azure VMs, Compute Engine and GKE's cluster — is asked for only where the
  program completes its resource with it, `o.resource.completed(with: await
  Resource.cloudMetadata())`: what the resource has already stays.
- **Tested against a collector**: the tests' own, on loopback, is sent
  spans, metrics and records of fixed ids and times, as protobuf, as JSON,
  and over gRPC to a Sable.Web.Grpc server that reads them into the
  generated messages, and all three must be the snapshots in
  `tests/lib/Sable.Diagnostics.OpenTelemetry/__snapshots__/`.
  `tools/conformance/otel/run.py` sends the same to an OpenTelemetry
  Collector (`otelcol-contrib`) over each protocol and compares its file
  exporter's OTLP/JSON with those snapshots and its debug exporter's text
  with `tools/conformance/otel/debug/`; `.github/workflows/telemetry.yml`
  runs it nightly.
- **What it costs** (`benchmarks/library/web-server-telemetry`, 4096
  pipelined plaintext requests on loopback, the cheapest request there is;
  "traced" samples every server span, batched as the SDK does, with both
  its metrics; "unsampled" is the same SDK sampling none, as
  OTEL_TRACES_SAMPLER_ARG=0): on Windows, wall-clock medians of three
  launches, 36.6 ms off, 40.3 ms unsampled and 45.3 ms traced; 4 and 15
  more allocations a request. Of unsampled's 10 %, the metrics are about
  4 % (two series of the thread's, found without hashing, and two
  atomics; a series handle, `Counter.series`, `UpDownCounter.series`,
  `Histogram.series`, records with no attributes looked up), the span about
  4 % and the rest the handler called through the telemetry. An unsampled
  span is deciding and being current: its sampling reads the listeners
  published for readers with one acquiring load, no lock and no count
  (about 110 cycles, nothing allocated, through a parent-based sampler's
  `any Sampler` with no retain), and the task-local that makes it current
  is one object, the span in its one field, which the binding holds and
  reads where the field is (`Runtime.pushTaskLocal(_:keeping:)`: no
  closure, nothing native and nothing run as it ends). A request of no
  `traceparent`, `tracestate` or `baggage` header, under W3C's propagator,
  has nothing extracted. .NET's port (Kestrel, an `ActivityListener` and a
  `MeterListener`) takes 344 ms of processor time off and 406 ms unsampled
  (18 %). A span no listener samples is given no attributes (none is
  worked out, unless one of the samplers says it decides by them:
  `Sampler.needsAttributesAndLinks`), its ids are drawn from a
  generator of the thread seeded from the system, and the server adds
  nothing to it once it is known not to record; the request's clock is
  read only where metrics are collected. Off, a request pays one load of
  each of two flags.
- **Not yet:** #249's target of an unsampled server within 3 % of an
  uninstrumented one: it was about 10 % on this benchmark before the
  sampling and the binding were made cheap, and has not been measured
  since on a quiet machine. An unsampled span is a value with no state
  (its context alone, its trace id its parent's): what it still costs a
  request is the binding's one object, its ids and its sampling.

#### Compliance

Against OpenTelemetry's specification compliance matrix, for the SDK's
parts; "No" is not done, and "—" does not apply.

| Area | Feature | Sable |
|---|---|---|
| Traces | Tracers by name and version; spans' attributes, events, status, kind | Yes |
| Traces | Span links (`SpanLink`, at the start and `addLink`), link limits | Yes |
| Traces | Samplers: AlwaysOn, AlwaysOff, TraceIdRatioBased, ParentBased (each parent kind its own) | Yes |
| Traces | Samplers see the name, kind, parent, attributes and links a span starts with (`SpanStarting`) | Yes |
| Traces | Start, end and event times given (`startSpan(startTime:)`, `end(at:)`, `addEvent(time:)`) | Yes |
| Traces | Jaeger's remote sampler (its HTTP sampling API, and gRPC SamplingManager; per-operation, rate-limiting) | Yes |
| Traces | Span limits: attribute count, value length, event count, event attributes | Yes |
| Traces | Simple and batching processors; force flush, shutdown | Yes |
| Traces | Custom id generator (`IdGenerator`) | Yes |
| Propagation | W3C Trace Context and Baggage | Yes |
| Propagation | B3 (one header, several), Jaeger, composite; `OTEL_PROPAGATORS` | Yes |
| Propagation | OT Trace (its `ot-baggage-` headers not read) | Yes |
| Metrics | Counter, UpDownCounter, Histogram, Gauge, and the observable three | Yes |
| Metrics | Explicit-bucket and exponential histograms | Yes |
| Metrics | Views: by name with wildcards, meter, kind and unit; rename, description, attribute keys, buckets, drop | Yes |
| Metrics | Cumulative, delta and low-memory temporality; a default histogram aggregation | Yes |
| Metrics | Cardinality limit (2000, then `otel.metric.overflow`) | Yes |
| Metrics | Exemplars: AlwaysOn, AlwaysOff, TraceBased filters; bucket-aligned reservoir | Yes |
| Metrics | Exemplars: a simple fixed-size reservoir of more than one (`setExemplarReservoirSize`) | Yes |
| Metrics | Manual, periodic and pull (Prometheus) readers | Yes |
| Metrics | Prometheus: text format, OpenMetrics, scraping endpoint | Yes |
| Metrics | Prometheus: exemplars in OpenMetrics, `target_info` | Yes |
| Logs | Records with trace context, severity, batching | Yes |
| Logs | Log record limits, event names | Yes |
| Resource | SDK, service, process, host, OS, container, Kubernetes, `OTEL_RESOURCE_ATTRIBUTES`, `OTEL_SERVICE_NAME` | Yes |
| Resource | Cloud detectors from environment and files | Yes |
| Resource | Cloud detectors that ask a metadata service (EC2, Azure VMs, Compute Engine, GKE) | Yes |
| OTLP | HTTP/protobuf, HTTP/JSON | Yes |
| OTLP | gRPC | Yes |
| OTLP | Headers, `User-Agent`, gzip, timeout, retry with backoff, partial success | Yes |
| OTLP | Per-signal endpoints (`OTEL_EXPORTER_OTLP_TRACES_ENDPOINT`, ...) | Yes |
| OTLP | Per-signal headers, protocol, compression and timeout (`OTEL_EXPORTER_OTLP_TRACES_HEADERS`, ...) | Yes |
| OTLP | TLS: the collector's authority and a client certificate (`OTEL_EXPORTER_OTLP_CERTIFICATE`, ...) | Yes |
| SDK | `OTEL_SDK_DISABLED`; `OTEL_*_EXPORTER` otlp or none | Yes |
| SDK | Console exporter | Yes (`ConsoleExporter`) |
| Instrumentation | HTTP client and server, by the semantic conventions | Yes |
| Instrumentation | Sockets and DNS; the runtime's memory and tasks | Yes |
| Instrumentation | gRPC client and server, by the semantic conventions | Yes |
| Instrumentation | Databases, whatever the driver, and their connection pools | Yes (`Sable.Data`) |
| Instrumentation | Suppression of the SDK's own requests | Yes |

### The structured logging pipeline

`Sable.Logging` (#285, an extension) is Serilog's pipeline, over
`Sable.Diagnostics`' levels and trace context:

- **Message templates.** `log.info("Order {OrderId} shipped in {Elapsed}ms",
  id, ms)` keeps the template and its values as properties; `{@Order}`
  destructures a `Serializable` value into a structure, `{$X}` stringifies,
  `{X:03}` (Sable's format specs, not .NET's) and `{X,8}` format and align; `{1} {0}`, holes all numbers, take values by position. A template is parsed once and
  cached by its text while it is among the 500 to 1,000 asked for last; a
  message that a `Logger` gives, which has none, is not parsed or cached. Below the pipeline's level a call costs a load and a
  compare (`benchmarks/library/log-pipeline-disabled`: 2M calls in 1.3 ms
  on Windows, nothing allocated).
- **Destructuring** is bounded (`maxDepth`, `maxStringLength`,
  `maxCollectionCount`) and masks properties by name, at any depth and
  whichever way they came to the event: a hole, `forContext`, `LogContext`,
  a `Logger`'s field, an enricher, `RequestLogContext`. The masks are applied
  after the enrichers and before the filters, and a `WriteTo.Logger` below
  has them too. What a program puts in a message's own text is not masked.
  A sensitive field of a `Logger.withScope` that `FromContext` brings is
  redacted as a `Logger` does it: erased, or by `LoggerConfiguration.redactor`.
- **One of a name.** An event, as a record of `Sable.Diagnostics`' loggers,
  has each name once: the value given last, a call's over its scopes', the
  inner one's over the outer one's, and those over the logger's. So has a
  destructured structure, where a map flattened into it names a field of its.
- **Whole numbers are exact.** One past `Int.max` is a `LogValue.UInt`, which
  text and JSON write with all of its digits; an attribute
  (OpenTelemetry's whole numbers are 64 bits with a sign) is their text.
- **Enrichers and filters.** `FromContext` (`LogContext.push`, a
  task-local), machine, process, thread and the current span's trace
  context; `FilterExpression` is the part of Serilog.Expressions' language a
  filter needs (`@l = 'Error' and StatusCode >= 500`; `like`, `in [..]`,
  `is null`, `ci`; `Contains`, `StartsWith`, `EndsWith`, `Length`, `Has`;
  `@t`, `@tr`, `@sp`, `@p['any name']`). Its other functions, arithmetic,
  `if`, wildcards (`Items[?]`) and object literals are not there.
- **Sinks never block the caller.** Each has a bounded queue and a task that
  sends it batches (a size and an interval; an interval of zero is none), retries with backoff and jitter, and counts
  what it emitted, dropped and failed (`deliveries`); what is logged as a
  pipeline closes is sent or counted as dropped. A `DurableLogBuffer`
  keeps batches in files until the sink takes them, so a restart while the
  sink is down loses nothing (a test ends a process with its sink down
  and sends what it left from another). It holds 1 GiB unless told
  (`sizeLimit`), its oldest batches dropped and counted past that, and lets
  go of a batch the sink refuses for good, as the HTTP sinks say of one
  answered 400, 413, 415 or 422. A reply of Elasticsearch's that cannot be
  read says nothing of its documents, and they are sent again: one may be
  indexed twice, and none is lost. `flush()` and `shutdown()` wait for the sinks,
  all at once, for 30 seconds unless told (`timeout`): what a sink has not
  taken as a shutdown's time is over is given up, counted as failed and said to
  `SelfLog`, so that no server that stopped reading keeps a program. Those
  that send have a limit of their own for a batch as well: `SyslogSink` 10
  seconds, an `HttpClient` 100.
- **An event cannot look like two.** A text formatter or sink (an output
  template's, syslog's, and `Sable.Diagnostics`' `SimpleLogFormatter` and
  `SystemdLogFormatter`) escapes each control character of a message as it
  does a field value's (`LogText`): a line break as `\n`, a carriage return
  as `\r`, a tab as `\t`, another as `\u{1b}`. So text from outside neither
  begins a line of its own nor moves a terminal's cursor. The lines of an
  event are its output template's; an error's text (`{Exception}`) keeps its
  line breaks, each line after the first indented by three spaces, as a
  backtrace's frames are. JSON (CLEF, `JsonEventFormatter`,
  `JsonLogFormatter`) has its own escapes and is as it was, and
  `LogEvent.message` is the text itself.
- **Rolling files** by interval and size, keeping the newest `maxFiles`;
  processes sharing one file append whole batches.
- **Configured from a file**: `LoggerConfiguration.from(section)` reads
  Serilog's settings shape (`MinimumLevel`, `Enrich`, `Properties`,
  `Filter`, `Destructure`, `WriteTo` with a sink's `Name` and `Args`) from any
  configuration source, JSON or TOML; `LogSettings` names the sinks and
  enrichers it knows. A key or an argument that nothing reads is an error, as
  a misspelled one is. A host's `useLogPipeline()` makes the pipeline from
  its configuration, follows `MinimumLevel` on reload, and shuts it down once
  stopped, or where the host is not run after all
  (`ApplicationBuilder.onAbandoned`: its build failed, or it was disposed),
  what was logged before there was a pipeline then written to the sinks
  there were. Sable.Web.Logging's `RequestLoggingMiddleware` logs one event a
  request: a module of its own, so that a program that logs carries no web
  server.
- **What is not every program's is in modules beside it**, so that a program
  that logs to its console or a file links no HTTP client, TLS, certificates,
  configuration or host: 1.2 MB in all on Windows, where it was 12.4.
  Sable.Logging.Http has the sinks that send by HTTP (`SeqSink`,
  `ElasticsearchSink`, `LokiSink`, `SplunkSink`, `OtlpEventSink`), and
  Sable.Logging.Configuration `LoggerConfiguration.from`, `LogSettings` and
  `useLogPipeline`, whose built-in names are all of the sinks. LibraryTierTests
  holds `Sable.Logging` to reach none of them.
- **What it costs** (`benchmarks/library/log-pipeline-file`, a million
  events of two values through a file sink batching 1,000 at a time):
  638 ms on a loaded 24-core Windows machine, about 1.6 million events a
  second against #285's target of one million, one allocation an event (the
  event itself; the batch's text and arrays besides), and the objects alive
  never more than the queue holds however many events go through (the
  benchmark's result says so). A call below the pipeline's level
  (`benchmarks/library/log-pipeline-disabled`) costs 0.64 ns and allocates
  nothing, within #83's target of about a nanosecond. A sink's task is
  woken by a batch's worth of events, not by each, and takes them from a
  stage under a lock; a template's parts are one shared object, and a
  message is written into the batch's text by index, so that the logging
  thread and the sink's task touch few counts in common. Memory is bounded
  by the queue limit: with a sink's task held, ten times as many events
  as its queue holds leave no more objects alive (`PipelineTests`, by
  `Heap.watch`).
- **Golden tests** (`GoldenTests`, snapshots) write templates (holes,
  formats, alignment, escapes, too few and too many values), destructuring
  (structures, unions, maps, sequences, the policy's limits and masks) and
  enrichers (context, properties, sources, one of a program's own) as CLEF
  and through output templates.
- **CLEF** is held to the format's rules by a test (`ClefSpecTests`: one
  object a line, `@t`, the levels, `@r`'s renderings, escaped names), and
  read by Seq (2026.2) and `clef-tool` (2.0.64) as Sable renders it
  (`tools/conformance/clef/run.py`, nightly in `telemetry.yml`). A hole's
  number format goes in `@mt` as .NET's where .NET's says the same of the
  value (`{N:03}` of 7 as `{N:D3}`, `{F:.2}` as `{F:F2}`): Serilog's
  readers, clef-tool's, format by `@mt` and do not read `@r`; `parse` reads
  them back as Sable's. clef-tool writes a destructured value in a message
  as JSON, Seq as Serilog's text.
- **Not yet:** `@sensitive` fields masked in destructuring (masking is by
  name), syslog over TLS, templates checked as the program is compiled
  (#77), and level overrides followed on reload.

### Runtime diagnostics

What .NET's `EventSource`, `dotnet-counters`, `dotnet-trace` and
`dotnet-gcdump` do, and what Xcode's memory graph does for Swift's cycles, for
a reference-counted runtime (#244):

- **Counters.** `MemoryStatistics` (Sable.Core) has the memory manager's
  counts — allocations and frees, objects alive, bytes, retains and releases
  (counted only while counting is on: `SABLE_STATS`, a benchmark's memory
  pass, or a tool reading them, for a while: `isCounting`), and the memory the process holds now and at
  most, as the system says (`/proc/self/statm` and `VmHWM`, `task_info`, the
  working set). `TaskStatistics` (Sable.Concurrency) has the executor's: tasks
  spawned, alive, queued and asleep, workers, tasks stolen, and the
  reactor's: its wakes, the sockets, pipes and events it watches, and the
  tasks waiting for one. `RuntimeMetrics.observe(on:)` makes both a meter's
  observable instruments; one whose count is not kept, or not told by the
  system, has no point.
- **Events.** An `EventSource` writes named events with attributes to the
  listeners in the program (`Events.addListener`; `InMemoryEventListener`
  for a test) and, while a tool traces it, into a buffer the runtime keeps
  (`runtime/diagnostics.c`) as lines of the Chrome trace format. With neither,
  a write costs two loads. Unlike a log or a span, an event is for tools.
  `@events("Shop.Checkout")` on a protocol of methods has Sable.Diagnostics'
  generator write `<Name>Source`, in the type the protocol is in where it is
  in one, which writes each call as an event — the
  method's name, or its `@event("Name")`, and each parameter (Int, F64,
  String, Bool) an attribute by its label — making the attributes only when
  something listens: .NET's `[Event]` methods and `LoggerMessage`.
- **The endpoint.** A program run with `SABLE_DIAGNOSTICS=1` listens, from its
  start, on a Unix domain socket in the temporary directory
  (`sable-diagnostics-<pid>.sock`, mode 0700, removed at exit) or a named pipe
  (`\\.\pipe\sable-diagnostics-<pid>`, this user's local clients only), answered by a
  thread of its own, one command a connection: `counters` (`counters 60`,
  `counters uncounted`), `trace-start` (with a number, the threads' stacks as
  often as so many microseconds), `trace-take`, `trace-stop`, `heap`,
  `heap-retained` (and the objects that keep the most alive), `tasks` and
  `threads` (every thread's stack). The last line of each answer is `end`: one
  without it was cut off as the program ended, and `sable diag` says so and
  fails, where it would read as a program with nothing in it. A client that
  has not sent its command, or takes nothing of its answer, for three seconds
  is hung up on, as the next waits for it. The endpoint is the standard runtime's (not the
  minimal one's), and WASI has none: the program says so. `sable diag list`
  finds them by these names, with what the system says of each process
  (#4364). `sable diag counters <pid>` prints the counters (and `--refresh`): what is only counted while
  counting is on is counted from the first time a tool asks until ten seconds
  after the last, or as many as it gives (`counters 60`), and not at all for
  `--uncounted`, which leaves those counters out (#6476). `sable diag trace
  <pid>` records the events with samples of the counters into a file Perfetto
  and speedscope open, and every thread's stack every few milliseconds into a
  speedscope file: a thread of the program's own takes them while the trace
  runs (`each_thread_frames`, the watchdog's: a signal to each thread on macOS
  and Linux, a suspension on Windows), keeps their addresses with the one time
  the round was taken at, and names each once as the trace takes them. A
  thread that was blocked in the system, by its state there (`thread_info` on
  macOS, `/proc` on Linux), and one that serves the tool (the endpoint's, the
  one that takes the samples) are kept as waiting; on Windows, where no cheap
  call says the first, `sable diag` tells it by the name of the call the stack
  is in. A walk that begins with the link register, as macOS's does on ARM,
  has it taken out where it is no caller or the caller's frame follows
  (`without_link`, #6473). A frame is given in its parts too: the function,
  the offset in it, and where the runtime reads the program's debug
  information (`runtime/lines.c`; the PDB), the file with its directory, the
  line and the column (`frame_write`,
  #6475). A sample weighs the time to the next round,
  whatever was asked for: a round is late by what taking it costs. The trace takes the events and the stacks
  as it samples the counters (`trace-take`), so a program that exits during
  it leaves what it gave until then written, and the trace says it exited.
  Ctrl+C ends it as the end of `--duration` does, with both files written; one
  that is killed leaves a trace that ends as the next
  begins, or once nothing has been taken for a minute;
  an endpoint busy answering another tool costs a sample, and is said to be
  busy, not missing. The samples of threads blocked in a wait are
  left out of the flame graph unless `--all-threads`, `sable diag heap <pid>` the objects alive by type and their bytes —
  kept only under `SABLE_CHECK_LEAKS`, the leak check's set — and with
  `--retained` the objects that keep the most alive (`Heap.snapshot`), and
  `sable diag tasks <pid>` every task alive as a tree, what each is doing or
  suspended for (`SableTask.suspended`, kept as it suspends), the task it
  waits for, and for one that waits, its async calls with the await each is
  at — read only while it waits, as a running task's frames change under the
  reader. `sable diag dump <pid>` keeps all of that at once in a file — the
  counters, every thread's stack (`threads`), the task tree and the heap with
  its retainers, each the endpoint's answer under a `== name` line after a
  `sable-dump 1` header — and `sable diag analyze <file>` reads it back, as text or, with
  `--message-format json`, as the objects a running program gives (docs/05 §5.1). It is
  the program as Sable sees it, not the system's core dump: a debugger is for
  that.
- **Retained sizes.** A snapshot takes each object's bytes (its class's
  size; a string's and an array's by what they hold), its strong
  references, and a root for the objects nothing holds and for the first
  made of each cycle nothing outside holds; dominators by Cooper, Harvey and
  Kennedy's iteration give each object the bytes only it keeps alive, and
  the depth-first walk from the root the way to it, field by field. It is
  read with every allocation and free held at the set's lock, but other
  threads' stores go on: right for a program at rest, rough for a busy one.
  A busy one is safe to look at: where objects are tracked, one is empty as
  it enters the set, and an array's old elements are freed only once a walk
  that may be reading them has ended, so the walk reads no memory that is
  not the objects' (#1897).
- **Cycles.** `Heap.watch { … }` reports what its body made that outlives it:
  by type, and each reference cycle among those objects, by Tarjan's
  algorithm over the strong references the compiler's visitors give, written
  from the object made first with the field of each step, and the reference
  back to that first object — most often a child's to its parent — suggested
  to be `weak` or `unowned`. The runtime numbers every object as it is made
  while a watch is open (they may overlap, and end in any order), as it already keeps the set of live
  objects for `SABLE_CHECK_LEAKS`, whose report at exit is the same analysis
  and suggests the same reference. `Heap.watch(backtraces: true)` and
  `SABLE_CHECK_LEAKS=backtraces` also say where each object of a cycle was
  made: a backtrace taken as each object is (`capture_frames`), the
  runtime's own frames left out, named as a trap's are — by line in a build
  with `-g`. `Sable.Testing`'s `expect(noLeaks:)` fails a test with the
  report. The interpreter keeps the same numbers and finds
  the same cycles, so both agree.
- **Debuggers.** `Debugger.isAttached` and `Debugger.break()`; lldb's
  formatters are `tools/lldb/sable_lldb.py` (docs/04), which the VS Code
  extension's debug configuration loads. Objects in a cycle are shown to a
  depth (`p` prints an expression's result to any), and the formatters read
  a Windows program's metadata too, whose records hold addresses where
  macOS's and Linux's hold distances.

### Pipes, local streams, shared memory and serial ports

The operating system's own channels between processes (#239), over
`runtime/ipc.c` and `platform_ipc_posix.c` / `platform_ipc_win32.c`, which
the library calls as builtins; under WASI each throws `Unsupported`.

- **OsPipe.** Each end this program has is an I/O source as a child's stream
  is (§6.7): nonblocking on POSIX, an overlapped named pipe of its own name on
  Windows. An end for a child (`PipeEnd`) blocks and is inherited by no one:
  `Stdio.Pipe` gives the child a copy (`STDIO_HANDLE`), and this program
  closes its own, or the other end never reads to its end. `betweenChildren`
  is an anonymous pipe, as a shell's `|`.
- **File locks.** `FileHandle.lock`/`tryLock`/`unlock`, on the whole file or
  a range (`runtime/io.c`'s `sable_file_lock`, `@builtin("file_lock")`).
  Linux, macOS and iOS have open file description locks (`F_OFD_SETLK`;
  Apple's kernels since macOS 12, its SDKs declaring them since macOS 14, so
  the runtime gives an older SDK the numbers), the handle's as Windows'
  `LockFileEx` locks are, so two handles of one process conflict as two
  processes do; where there are none the whole file is `flock`'s, the
  handle's, and a range `fcntl`'s, the process's. POSIX's locks are
  advisory, Windows' mandatory (another handle's read or write of an
  exclusively locked range fails, and its write of a shared one). POSIX's
  `fcntl` wants a handle opened to write for an exclusive lock (`EBADF`,
  `.InvalidInput`), Windows either kind of handle. Windows lets an ended
  process's locks go when it gets to it, so a test waits in `lock` for
  them rather than trying once. A waiting `lock` blocks its thread, as a
  file handle's reads do. WASI throws `Unsupported`.
- **Fifo.** A writer waits for a reader by looking again (an open for writing
  fails with ENXIO until there is one). A reader is opened at once; reading
  nothing before any writer has come is no end, which macOS's poll cannot
  tell apart from the end, so the reader looks again until it has seen a
  writer (a byte, or a would-block). Windows has none.
- **LocalListener, LocalStream.** One name everywhere: on POSIX a Unix domain
  socket `<name>.socket` in a directory of the user's own
  (`/tmp/sable-<uid>`, made 0700 and refused if it is anyone else's; not
  `$XDG_RUNTIME_DIR`, which a session has and the same user's cron job or
  service has not), or `/tmp`, writable by all, for `.AnyUser`, or
  `/tmp` with the file the group's and 0660 for `.Group(name:)`; a socket
  left by a server that ended is taken over, and the listener removes its
  file. The name is this user's one listener's by a lock (`flock`) on
  `<name>.own-socket`, or `<name>.shared-socket` of one others may connect
  to, in the user's own directory, held from before the socket is bound until
  it is removed; so of several that bind at once one has it, and the others
  AddressInUse. A server for this user alone lets go of
  a peer of another uid; a client asking so connects only to a server of its
  own uid (SO_PEERCRED, getpeereid). On Windows a named pipe
  `\\.\pipe\<name>`: duplex and overlapped, its first instance made with
  FILE_FLAG_FIRST_PIPE_INSTANCE (AddressInUse otherwise), a DACL of the user's
  SID alone for `.CurrentUserOnly` (and the group's, by LookupAccountNameW, for
  `.Group`, or Authenticated Users' for `.AnyUser`: to read and write, without
  FILE_CREATE_PIPE_INSTANCE, by which a client could serve the pipe too, and
  which a client does not ask for), the next instance made as one is
  accepted, by the one of the tasks accepting whose turn it is. A connection
  keeps the pipe's name after its listener has closed, and every instance of
  it is then busy: an event (`Global\sable.local.<name>`, held by the listener
  and its connections) says whether the listener is there, so that a client
  finds none (NotFound) instead of waiting for it; the client checks the pipe's owner, and a connected pipe is two
  sources over duplicated handles, one to read and one to write. Messages
  are Windows' alone: a write is one, up to 16 MiB and an empty one too
  (one `WriteFile`, from a buffer of its own above 64 KiB), and `readMessage`
  gives one whole, where `read` gives bytes of one. A named pipe has no
  half-close.
- **SharedMemory, NamedSemaphore.** `shm_open` and `sem_open` with "/name"
  (macOS takes 31 bytes), mode 0600; on Windows `Local\sable.shm.name`, a
  paging file's mapping, and `Local\sable.sem.name`, a semaphore. Memory made
  on Linux is reserved (`posix_fallocate`), so that a full /dev/shm is an error
  of `create` and no SIGBUS of a write. The mapping is a U8 array as MappedFile's is
  (FILE_MAP_SHARED), written through `write(_:at:)`. The maker removes the
  name as it closes (POSIX), and one that ends without closing leaves it:
  `openOrCreate` takes what is there and `remove` frees the name, of a
  NamedEvent too. On Windows a name lives while any handle does.
  A wait polls `sem_trywait` / `WaitForSingleObject(0)`, from 50 µs to 10 ms
  apart, so that a task never blocks its thread and a cancel or a timeout is
  heard; no system tells a waiter of another process's release.
- **NamedMutex.** A file of the user's held by `flock` (POSIX, in the
  directory of the user's sockets) or opened to be shared with no one
  (Windows, in `AppData\Local\Sable` of the profile the system has for the
  user, not `%TMP%`): a holder that ends lets it go, as .NET's
  abandoned mutex, and a thread-affine Windows mutex is no use to tasks that
  move between threads. Waiting polls as a semaphore's does.
- **NamedEvent.** Shared memory of the name (64 bytes: a magic word, the
  mode, a state word), every operation one compare-and-swap of the state:
  for manual reset the set bit and a count of sets (a waiter goes once set,
  or set since it began), for auto reset the set bit, the waiters and the
  sets given to waiters (a set with a waiter there gives it one, which a
  reset does not take back). So it is exact, and the same, on every system
  with shared memory; Windows' `CreateEvent` would be exact only to a thread
  blocked in a kernel wait, and a task does not block its thread. Waiting
  polls as a semaphore's does. An auto event's waiter in a process that ends
  leaves its count, so a set may go to it; WASI and Android (no shared
  memory by name) are Unsupported.
- **SerialPort.** POSIX opens the device O_NOCTTY and nonblocking, takes it
  with TIOCEXCL, and sets it raw (cfmakeraw, VMIN 1) with the frame, CRTSCTS
  or IXON/IXOFF; Linux takes termios's named rates and any other by
  termios2's BOTHER (TCSETS2, its layout asm-generic's: x86, Arm, RISC-V,
  LoongArch), macOS any by IOSSIOSPEED. Windows reads DTR and RTS by
  IOCTL_SERIAL_GET_DTRRTS, or as last set where a driver will not say, and
  says both again as it configures a port, as they are (the DCB moves them);
  they begin as `SerialOptions` says, on POSIX lowered once the opening has
  raised them. `drain` asks `tcdrain` (FlushFileBuffers), on a thread that may
  block, once the buffer is empty.
  Windows opens `\\.\COMn` overlapped, sets its DCB, and has a read return as
  soon as a byte has come (ReadIntervalTimeout and the multiplier MAXDWORD);
  like a pipe, a source reads and another writes. A read's limit is
  `withTimeout`. The ports (`available()`) are /dev's tty and cu devices on
  macOS, the ttys of Linux that have a device, and the registry's SERIALCOMM on
  Windows, each with the USB device it is: on Linux from the files of the first
  directory above the port's that has an `idVendor`, on macOS from IOKit's
  properties and on Windows from SetupAPI and the device's identifier
  (`USB\VID_2341&PID_0043\…`), both libraries found as they are first asked.
  `SABLE_SYSFS` names a tree that is read in place of /sys, for tests.
  Tests use a pseudo-terminal, which has no control lines.

### Transactions

`Sable.Transactions` is .NET's `System.Transactions` (issue #248): work
that commits across every resource enlisted in it, or across none.

- **Scopes, not objects.** `Transaction.scope(_:isolation:timeout:)` runs
  a closure in a transaction and gives what it gives: a new one commits as
  the closure returns and rolls back as it throws, and there is no scope
  object to forget to complete or dispose. `Required` joins the current
  transaction, `RequiresNew` begins one of its own, `Suppress` runs with
  none. A joining scope that throws rolls the whole transaction back at
  once. Where nothing catches the error, the scope that made the transaction
  throws it as it is; where it was caught in between, that scope throws
  `TransactionError.Aborted` with the error as its cause, as the work it was
  to commit is undone. A
  joining scope names its transaction's isolation level or none: .NET's
  `ArgumentException` for another becomes `InvalidOperation`.
- **The current transaction is a task-local** (`TaskLocal`, #57), so it
  flows across `await` and into the tasks the work spawns, a group's and
  an `async let`'s, as .NET's does only with
  `TransactionScopeAsyncFlowOption.Enabled`; a detached task begins with
  none, unless handed `TaskLocals.capture()`. Resources enlisted from
  several tasks at once are kept under a lock. Work that outlives its
  scope finds the transaction ended; .NET's dependent clones are not here.
- **Enlistment** is `TransactionResource`, `IEnlistmentNotification` and
  `ISinglePhaseNotification` in one protocol: `prepare` votes `Prepared`
  or `ReadOnly`, or throws to roll back; then `commit`, `rollback` or
  `inDoubt`, which cannot fail, and are told shielded from the task's
  cancellation, as a unit's undos run. They are rolled back the last
  enlisted first, so two units of work in one transaction are undone in
  that order too. `commitSinglePhase` (by default prepare, then commit) is
  asked of the one durable resource, after the volatile ones have prepared,
  so a transaction of one database is that database's own transaction
  (#117's connections enlist so). Several durable resources go through both phases. Volatile ones are
  prepared first, with the transaction current, and may enlist more as they
  do, so what they write then is inside the durable ones' work, whether the
  connection was enlisted before or not (#4182); the last of them having
  voted, the transaction takes no more. They are told the outcome after the
  durable ones. A resource that throws from `prepare` is rolled back with the
  rest; one that voted `ReadOnly` hears no more.
- **`onEnd(_:)`** gives a transaction work to run once it has ended and every
  resource has been told, with the `TransactionStatus` it ended in: .NET's
  `TransactionCompleted`, for a message that is sent or a cache that is
  cleared only once the work is committed. It runs in the order given, with no
  transaction current, and the scope, or `commit()`, returns or throws after
  it.
- **Timeouts are a scope's** or a transaction's made by hand,
  on the clock given (a `TestClock` in tests),
  monotonic otherwise: a timer task rolls the transaction back at the
  deadline, its resources told at once, though the work goes on, and the
  scope's end checks again. The time runs until the last resource has voted:
  each prepares in a child task, and at the deadline the one asked is
  canceled, no other is asked, those there are are told to roll back, and
  the scope throws without waiting for that one, which is told so once it
  answers (#4180). `rollback()` from another task does the same, and whoever
  ends the transaction meanwhile waits until they have been told. A scope
  given no time at all throws without running its work. The decision
  to commit, or asking the only resource for a single phase of its own, a
  database's COMMIT, is where the timeout stops: nothing can say after it
  that the work was undone. The cause is the library's `TimeoutError`.
  There is no default timeout (.NET's is a minute), so a scope that asks
  for none starts no task; the default isolation is `ReadCommitted`, not
  .NET's `Serializable`, which deadlocks where most databases would not.
- **A transaction made by hand,** `Transaction(isolation:)`, is .NET's
  `CommittableTransaction`: made current for some work with `run`, and
  committed with `commit()` by its maker; a scope's own is committed by
  its scope alone. `Transaction(timeout:)` is rolled back where it has not
  ended by then. One that its maker lets go of before it ends is not rolled
  back by that, as a `deinit` can wait for nothing: its resources are told
  nothing and keep what they hold, their locks too. Only its timeout, whose
  task holds the transaction until it ends, rolls one back that is
  forgotten.
- **`UnitOfWork`** gathers changes, each the work that makes it and the
  work that undoes it, and makes them in order in a `Required` scope on
  `commit()`; where one throws, or the transaction rolls back after, those
  made are undone, the last first; one being made as the transaction rolls
  back (its timeout, say) is undone as it comes back, and no more are made.
  A transaction does not commit while a unit in it still makes its changes.
  A change made through an enlisted
  resource needs no undo; one made where there is no transaction (a file,
  a service) does.
- **The tier is core.** System.Transactions is the BCL's, and the data
  providers that enlist in it (#117) must be able to import it from
  whichever tier they are: an extension could not be. It imports
  Sable.Concurrency and Sable.Time alone, and nothing imports it but what
  enlists.
- **What is not here**: transactions across processes (MSDTC, XA,
  promotion), and with them a log of the coordinator's decisions and
  recovery (`Reenlist`): a durable resource that prepared and was not told
  the outcome recovers on its own. Where several services must agree, the
  outbox pattern stands in: the message is written in the database's
  transaction, to a table that a relay sends from after it commits.

### Data

`Sable.Data` (#117) is the interface every database driver is written
against, as `System.Data.Common` is .NET's and `database/sql` Go's. The
drivers themselves are outside the standard library, each a package of its
own in [SableLang/Clients](https://github.com/SableLang/Clients):
`sable-sqlite`, `sable-postgres`, `sable-mysql` and `sable-sqlserver`. So is
the query layer, `sable-db`, which no driver is part of.

- **Two sides, as Go splits them.** A driver implements four small
  protocols: `DataDriver` (opens connections from a `ConnectionString`),
  `DriverConnection` (runs a `Statement`, prepares, begins, commits and
  rolls back, savepoints, two-phase commit, `cancel()`, `ping()`,
  `reset()`, `close()`), `DriverResult` (columns, then rows of `DataValue`s one at a
  time, waited for by `next()` or, where the driver has read them already,
  given at once by `nextRead()`, then the count changed) and `DriverStatement` (a prepared one).
  A program uses the library's classes over them, `Connection`,
  `DataTransaction`, `PreparedStatement`, `RowStream` and `DataSource`,
  which keep the state each driver would otherwise keep again: whether
  rows or a transaction are open, savepoints, what was let go of,
  cancellation, enlistment and pooling. ADO.NET's abstract classes put
  that state in every provider, and its rules (one open reader, a
  transaction passed to each command) are each provider's to enforce; here
  they are enforced once. Savepoints and batches have defaults in
  standard SQL that a driver may replace; two-phase commit has none. A
  batch's `DataError` has the place of the statement that failed
  (`statementIndex`), which a driver's own batch sets as the default does.
- **Values are a union,** `DataValue`: NULL, Bool, Int, Float, Decimal,
  Text, Bytes, Uuid, Date, Time, DateTime (no zone), Timestamp (a
  `UtcDateTime`) and Interval, the library's own types for SQL's. A
  parameter is bound by place or by name (`Parameter`); the SQL and its
  placeholders are the driver's dialect, never rewritten here.
- **Rows are read as `Serializable` types** through `RowDecoder`, a
  `Decoder` over a `Row`: `row.get(T.self, "name")` is ADO.NET's
  `GetFieldValue<T>`, `row.decode(T.self)` and `connection.query(T.self,
  sql, values)` Dapper's mapping — a struct's fields from the columns of
  their names, matched as written, then whatever their case, then without
  underscores (`createdAt` from `created_at`) — and a row of one column is
  that column, so `queryFirst(Int.self, "SELECT count(*) …")` is
  `ExecuteScalar`. No reflection, no attributes of the module's own: what
  `@derive(Serializable)` writes is what reads a row. Date, TimeOfDay,
  LocalDateTime and Decimal became `Serializable` for it (Sable.Serialize).
- **What runs a statement is a `StatementRunner`:** a `Connection`, a
  `DataSource` (on a connection lent for each) and a `PreparedStatement`.
  The protocol asks for `execute`, `executeBatch`, `query(T.self, …)` and
  `queryFirst(T.self, …)` of a command, a `Statement` or a prepared one's
  parameters; the ways to write one, as SQL and values, are said once, in
  its extensions, and a function generic over it runs on any of them.
- **Rows stream.** `query` gives a `RowStream`, an `AsyncSequence` of
  rows read off the wire as they come (`rows(as: T.self)`, of values of the
  type); while one is open the connection
  runs nothing else (`DataErrorKind.Usage`), as a reader without MARS. Rows
  let go of before their end are closed, a transaction let go of while
  open rolled back, and a prepared statement closed meanwhile or let go of
  freed, before the connection's next statement; a pool drops a
  connection that comes back with either still open. A connection whose
  state is not known is closed, never pooled: after a begin or a commit
  that throws the transaction is rolled back, as a database may leave it
  open (SQLite's `SQLITE_BUSY`), and where a rollback, a second closing of
  a statement's rows or a second phase throws, or the driver throws what is
  no `DataError`, the connection is broken.
- **Errors are typed.** `DataError` carries the database's `SqlState` and
  a `DataErrorKind` read from its class (08 and 28 `Connection`, 22
  `Data`, 23 `Constraint`, 40 `Conflict`, 42 `Syntax`), but for the states
  that say otherwise than their class: 57014 `Canceled`, 40002
  `Constraint`, and what a server says as it closes a connection or refuses
  one, `Connection` (57P01 to 57P05, 25P03, 53300). `isTransient` is what
  Sable.Resilience retries, a `Connection` or a `Conflict`, but no refused
  credentials (28) and no dropped database (57P04); an error of
  kind `Connection` leaves the connection broken. Canceling a task throws
  `CancellationError` and a closed `DataSource` `PoolClosedError`, as the
  rest of Sable.Concurrency's do.
- **Cancellation is the task's.** A statement checks for it before it
  starts; canceling the task while it runs calls the driver's `cancel()`
  from the canceling task (Npgsql's cancel request, SQLite's
  `sqlite3_interrupt`), and the statement throws `CancellationError`. Its
  rows are part of it: a cancellation that falls between two of them, or as
  the rest are skipped, calls `cancel()` too, before the driver closes them,
  so that a statement is not read to its end for nobody. It is called once
  for a statement, and the `Canceled` a close then throws says that the
  statement has ended, so the connection is lent again. A
  rollback runs in a canceled task too. A command timeout is
  `withTimeout` around the work, not a property of each command.
- **Transactions** are begun on a connection (`begin`, or `transaction {
  }`, which commits as its closure returns and rolls back as it throws),
  one at a time; savepoints nest within one (`withSavepoint { }` is a
  nested transaction). The isolation level is Sable.Transactions'
  `IsolationLevel`, one type for both layers.
- **Ambient transactions** (Sable.Transactions, #248): a connection that
  runs a statement inside `Transaction.scope` begins its own transaction at
  the scope's isolation level and enlists it, durable, once. Alone, it
  commits in a single phase (its COMMIT; a connection lost in the commit is
  `TransactionError.InDoubt`); with others, each prepares
  (`prepareTransaction`, PostgreSQL's `PREPARE TRANSACTION`, MySQL's `XA
  PREPARE`) and is then told to commit or roll back what it prepared. A
  connection enlisted in a transaction refuses statements outside it
  (`RequiresNew`, `Suppress`) until it ends. Rolled back from another task
  (a scope's timeout, `Transaction.rollback()`) while a statement runs on it,
  it asks the driver to stop that statement (`cancel()`) and sends its
  ROLLBACK once the statement has ended; rows being read are closed first.
  The scope throws once every resource has been told. A `DataSource` lends the
  connection that came back enlisted again within the same transaction, to
  one borrower at a time (another meanwhile has a second connection), so
  pooled work in one scope stays one connection and one phase, as .NET's
  pools keep a transaction's connection aside. Set aside, it is one of the
  pool's still: it counts to the most there may be, `drain()` waits for it,
  and as the transaction ends it goes back to be lent again. A scope inside
  another that has a transaction of its own (`RequiresNew`) or none
  (`Suppress`) so needs a second connection, and waits where the pool has
  no room for it.
- **Pooling** is `DataSource` over `AsyncPool`: at most so many
  connections, the rest waiting in turn, 15 seconds at most unless told
  otherwise (`waitTimeout`), and then a `DataError` that says all are lent;
  an idle timeout and a lifetime on any clock; a ping before lending where asked (`PoolOptions`). A source given
  no options reads them from its connection string, by ADO.NET's keys
  (`Pooling`, `Max Pool Size`, `Min Pool Size`, `Connection Idle Lifetime`,
  `Connection Lifetime`, `Timeout`); `clear()` (`ClearPool`) and `drain()`.
- **A session is reset by its driver.** What was let go of open (rows, a
  transaction begun by `begin`, prepared statements) the pool itself
  settles before it lends a connection again. What a program did by SQL
  (`SET`, `SET ROLE`, a temporary table, a session's lock, a `BEGIN`) it
  cannot know of: it calls the driver's `reset()`, on the borrower's task,
  before the ping where one is asked for, and never for a connection that
  has run nothing since it was opened or last reset. A `reset()` that
  throws, or whose borrower is canceled, drops the connection; the
  borrower, unless canceled, opens another in its place, keeping its turn,
  and nobody else waits for either. The default does nothing, so with a
  driver that has no `reset()` the next borrower gets the last one's
  session, an open transaction included. It runs as the connection is lent,
  not as it comes back, so an idle connection keeps what it held until
  then. One lent again within the same ambient transaction is not reset.
- **A connection string is redacted by what is harmless.**
  `ConnectionString.redacted()` shows the values of the keys it knows to say
  where, who and how, and hides every other, as a driver may name a secret
  anything. Printing one gives that text, and only `description()` the
  whole; an error of parsing one has no value in it. A configuration's view, whose keys are the program's own, can
  only go by a list of what looks secret (`ConfigurationPath.isSecret`, of
  the key and of the sections it is in) for them; of their values it hides
  each that may be a connection string or URL with a secret in it, by the
  rule here (`ConnectionString.mayHoldSecret`).
- **A test driver is in the module.** `TestDriver` is scripted, in memory:
  rows and counts for SQL, the same each time or made of the parameters,
  failures (at once or after so many rows, each time or so many times),
  statements held until released or canceled, connections lost. Each other
  thing asked of a driver (`"CONNECT"`, `"COMMIT"`, `"SAVEPOINT a"`,
  `"RESET"`…) fails and is held by its name as a statement is by its SQL. It
  logs what its connections did, and what they were opened with. Code written against
  `Sable.Data` is tested with it, with no database.
- **The tier is core.** Every driver, first-party or not, implements one
  interface, from whichever tier it is. Of the library, only
  Sable.Configuration imports it, for the rule of which text holds a secret
  (`ConnectionString.mayHoldSecret`).
  It imports Sable.Collections, Sable.Concurrency, Sable.Diagnostics,
  Sable.Serialize, Sable.Math, Sable.Text, Sable.Time and
  Sable.Transactions, all core.

What a driver maps to each member, for the four .NET providers the
drivers of [SableLang/Clients](https://github.com/SableLang/Clients) follow:

| Capability | Npgsql | Microsoft.Data.Sqlite | MySqlConnector | Microsoft.Data.SqlClient | `Sable.Data` |
|---|---|---|---|---|---|
| Open from a connection string | `NpgsqlConnection.Open` | `SqliteConnection.Open` | `MySqlConnection.Open` | `SqlConnection.Open` | `DataDriver.connect(_:)` |
| Provider factory, by name | `NpgsqlFactory` | `SqliteFactory` | `MySqlConnectorFactory` | `SqlClientFactory` | `DataDrivers.register`, `named` |
| Server version | `PostgresVersion` | `ServerVersion` | `ServerVersion` | `ServerVersion` | `serverVersion` |
| Non-query, rows affected | `ExecuteNonQuery` | `ExecuteNonQuery` | `ExecuteNonQuery` | `ExecuteNonQuery` | `execute(_:)` → `DriverResult.rowsAffected` |
| Reader, streamed | `NpgsqlDataReader` | `SqliteDataReader` (`sqlite3_step`) | `MySqlDataReader` | `SqlDataReader` | `DriverResult.next()`, `nextRead()` |
| Column names and types | `GetName`, `GetDataTypeName` | the same | the same | the same | `DriverResult.columns` (`Column`) |
| Positional parameters | `$1` | `?`, `?1` | `?` | (none) | `Parameter(_:)` |
| Named parameters | `@p` (rewritten) | `@p`, `:p`, `$p` | `@p` | `@p` | `Parameter(_:_:)` |
| Prepared statement | `Prepare` | `Prepare` (`sqlite3_prepare_v2`) | `Prepare` | `Prepare` (`sp_prepare`) | `prepare(_:)` → `DriverStatement` |
| Batch | `NpgsqlBatch` (pipelined) | statements in turn | `MySqlBatch` | `SqlBatch` | `executeBatch(_:)` |
| Begin, isolation, read only | `BeginTransaction(level)` | `BeginTransaction(deferred)` | `BeginTransaction(level)`, `START TRANSACTION READ ONLY` | `BeginTransaction(level)` | `begin(_:)` (`TransactionOptions`) |
| Commit, rollback | `Commit`, `Rollback` | the same | the same | the same | `commit()`, `rollback()` |
| Savepoints | `Save`, `Rollback(name)`, `Release` | `SAVEPOINT` | `SAVEPOINT` | `Save`, `Rollback(name)` (`SAVE TRANSACTION`) | `savepoint`, `rollback(toSavepoint:)`, `release(savepoint:)` |
| Two-phase commit | `PREPARE TRANSACTION` | (none) | `XA PREPARE` | MSDTC (none here) | `prepareTransaction`, `commitPrepared`, `rollbackPrepared` |
| Ambient enlistment | `Enlist=true` | (none) | `AutoEnlist` | `Enlist=true` | `Connection` enlists in `Transaction.current` |
| Cancel a running command | `Cancel` (a cancel request) | `sqlite3_interrupt` | `KILL QUERY` | `Cancel` (attention) | `cancel()`, from the task canceled |
| Connection alive | `NpgsqlConnection.State` | (always) | `Ping` | (a query) | `ping()` |
| Session reset before reuse | `DISCARD ALL` | (none) | `COM_RESET_CONNECTION` | a flag on the next request | `reset()` |
| Pooling | its pool | its pool | its pool | its pool | `DataSource` (one for all) |
| Errors | `PostgresException.SqlState` | `SqliteException.SqliteErrorCode` (mapped) | `MySqlException.SqlState` | `SqlException.Number` (mapped) | `DataError.sqlState`, `kind` |
| The statement of a batch that failed | `BatchCommand` | (none) | (the counts) | `BatchCommand` | `DataError.statementIndex` |

Not here, by design: a SQL dialect, a query builder or migrations (the
query layer's, `sable-db` in
[SableLang/Clients](https://github.com/SableLang/Clients)), schema metadata
(`GetSchema`), bulk copy (`COPY`, `SqlBulkCopy`: a driver's own API),
notifications (`LISTEN`), and multiple result sets from one statement (a
driver gives the first; batches are statements of their own).

### Dependency injection

`Sable.DependencyInjection` (#81) is Microsoft.Extensions.DependencyInjection
in two layers over the same declarations: `@container`, whose graph is checked
and whose code is written as the program is compiled (the way of Dagger, Jab
and Pure.DI), and `ServiceCollection`, registrations made as it runs.

```sable
@injectable(.Scoped, as: OrderRepository.self)
final class SqlOrderRepository: OrderRepository {
    init(database: Database) { … }
}

@container
struct AppServices {
    @include(Payments.Services.self)
    @singleton fn clock() -> any Clock { return SystemClock() }
    @singleton async fn database(config: Config) throws -> Database { … }
    @keyed("hot") @singleton fn hotCache() -> any Cache { … }
}

let provider = try await AppServices.build()
provider.withScope { scope in
    scope.resolve(OrderService.self).run()
}
```

- **`@injectable`** (a generator, `lib/Sable.DependencyInjection/generators/`)
  writes a class's, a struct's or an actor's factory from its initializer —
  the one marked `@inject`, of several: `Injectable.make`, called with what a
  `ServiceScope` gives for each parameter, and `dependencies`, what that is.
  An async initializer's is `AsyncInjectable`'s. With a lifetime, the type is
  also registered: as itself or `as:` what it conforms to, under `key:`. A
  generic type is registered for every type it is asked for as. Nothing is
  called through reflection. A class is `final`, or an error at it (S3232).
- **Parameters.** `T`, `LazyService<T>`, `() -> T`, `Lazy<T>`,
  `@Sendable () -> T`, `T[]` (every registration), `T?`, `@keyed(key)`, and a
  default value for what is not registered: where that names anything, the
  argument is left out, so the default may be what its file keeps private.
  Anything else is an error where the parameter is (S3232). The first two that ask later ask the scope, and
  as it are not Sendable: one task at a time uses them. A `Lazy` and a
  `@Sendable` closure may be handed to any thread, so they hold no scope and
  give what the provider does: that one would give something scoped is an
  error of `@container` and of `build` (#2989).
- **`@container`** (the same) is a Sendable struct or class. It has the
  package's `@injectable` types, the fragments it includes, and its own
  functions marked `@singleton`, `@scoped` or `@transient`, which take no
  argument: a key is `@keyed(key)`'s beside them (S3232). Files compiled
  with no manifest are no package: there it has the types of the files in
  its own file's directory and under it, so that directories checked or
  tested together (`sable check tests/lib`) find what each alone does
  (#1150). Written beside it
  are a provider and a scope, `AppServicesProvider` and `AppServicesScope`, in
  which each service is a function that calls initializers and functions by
  name. Each is a `Provides<Service>` for what it gives — the provider, what
  needs no scope — and `resolve` is a `ServiceContainer`'s `where Self:
  Provides<Service>`, so asking for anything else does not compile. A public
  container is no `Provides` of a service its module keeps to itself: such a
  one is resolved in the module alone. Keyed
  services are got by `find(_:key:)`, the last of two with one key, and those
  with several registrations by `resolveAll`: the provider's does not compile
  where a scope alone gives one of them, and its `find` of what a scope alone
  gives is a trap that says so.
- **Checked at compile time**, each error with the way to it and where it
  starts (`OrderService → OrderRepository → Database: nothing provides
  Database`): what is missing, a scoped service in a singleton, a service that
  needs itself with no `Lazy`, `LazyService` or factory on the way, several
  registrations where one is asked for, a singleton that is not Sendable, and a
  throwing or async maker of anything but a singleton.
- **Effects.** A singleton whose making throws or waits is made by `build`,
  after what it is made from; `build` is `async` and `throws` just as they
  are. A collection the container is added to makes them in its `build` too. So
  `resolve` does neither. Any other singleton is made the first time it is
  wanted.
- **Fragments.** A package with registered `@injectable` types gets a public
  `Services`, in the module of theirs fewest names deep, so nothing else there
  has that name, a container neither (S3232). `@include(M.Services.self)`
  has a container build them, their graph checked with its own; an error there
  is at the container. A type the package keeps to itself is made by a
  function of the fragment, when it is registered as what is public, of what
  is. What a module of a package keeps to itself, neither `package` nor
  `public`, only a container of that module has, and `Services` of that
  module; an error at what needs it elsewhere names the module.
- **`ServiceCollection`** is a value. `add` takes a container, a fragment or
  any `ServiceModule`; `addSingleton`, `addScoped` and `addTransient` a type,
  a closure or a value, `open:` a generic; `tryAdd`, `replace` and `remove`
  change what was added, as a test does: `remove`, then an `add…`, puts
  anything in place of what was there. `build` runs the same checks on what
  the registrations say they are made from, checks that the type registered
  for a service is one, and `ServiceError.Invalid` has all that is wrong, each
  thing once; `buildAsync` also makes what is waited for. A singleton that is
  `eager` is made as the provider is built, and an error if it cannot be. A
  closure's own dependencies are known only `from:` what it says, else as it
  runs, so `resolve` throws a `ServiceError` here.
- **Keys.** A service is known by its `Type` and, for a keyed one, a key:
  any Hashable, Sendable value, kept as an `(any Hashable & Sendable)?`, so
  `key: "hot"`, `key: 8080` and `key: Region.West` are three keys, a literal
  converting to the existential as any value does. Two keys are the same
  where they are of one type and equal: the existential is opened (§6.2) and
  the other cast to its type. A `String?` given for the key is the string it
  holds, or no key where it is none. `AnyKey()` is .NET's `KeyedService.AnyKey`: a
  registration with it answers every key nothing is registered with, the
  provider making an entry of it for each key the first time it is asked
  for (so a singleton is one for each key, none of them eager or waited for),
  and its closure reads the key it is made for in `scope.serviceKey`; an open
  generic registered with it does the same for each of its types. `@injectable`
  and `@container` write a key as the attribute writes it
  (`@keyed(Region.West)`), and a container
  compares keys by that text: a key is written as it is named where the
  container is. Its `@keyed(AnyKey())` answers as the collection's does, one
  singleton for each key, and as its `resolve` never throws or waits, what
  makes it may do neither (S3232). A service is kept as an `any Any` and given as the type
  asked for, so one that only the running program knows is a service like
  any other: `resolve(type)`.
- **Open generics.** `addScoped(open: Repository.self, SqlRepository.self)`
  takes two `GenericType`s (§6.2). Asked for `any Repository<Order>`, the
  provider reads the type arguments from its metadata, makes
  `SqlRepository<Order>`'s of the same, and opens it as `Injectable`. Of
  several registrations, those whose constraints the arguments do not meet are
  left out, as `@container` leaves them out, and as .NET does where all are
  asked for; where .NET then looks only at the last for one, the last that can
  be made is given, and `ServiceError.Unconstructible` thrown if none can. The
  cast back to `any Repository<Order>` has the tables of every generic type
  of the program that conforms where its arguments are known, so an instance
  no code names is one all the same. `@container` closes them as it is
  compiled, for the uses there are.
- **Sharing.** A singleton's service is Sendable, so a provider is; a scope is
  not, and what is scoped or transient need not be. Two threads that want one
  singleton wait for one of them to make it. A round that only shows as it is
  made (a `Lazy` read while its owner is being made, two threads that go into
  one from its two ends) is `ServiceError.Circular` too, where .NET waits for
  ever: the collection knows which thread makes which singleton and what each
  waits for. A container's `resolve` throws nothing, so there it is a trap,
  which says the round as that error does. A generic `@injectable(.Singleton)`
  is registered for every type it is asked for as, so it is Sendable whatever
  its type arguments are (S3232), those its constraints allow. A container
  keeps each singleton in a `SingletonCell`, which is of a Sendable type only,
  so that what its generator cannot tell the compiler still refuses. In a collection,
  `addSingleton` takes only a Sendable service, a `ServiceDescriptor` whose
  lifetime is `.Singleton` traps for one that is not, and
  `addSingleton(open:)` is `unsafe`, as nothing says of a type made as the
  program runs whether it is Sendable (#2990).
- **Disposal.** There is one rule: what is made is owned by the one it was
  made in, and by nothing else. That is the scope that was asked for a scoped
  or transient service, the provider for a singleton and for what is asked of
  the provider itself, as in .NET, and an `Owned`'s own scope for all that is
  made for it. The owner disposes it (`Disposable`, `AsyncDisposable`, which
  are Sable.Core's, so that a type of any module may be one without the
  container) as it
  ends, the last made first, and then lets go of what it held. The library's
  own services that must be ended are: a `DataSource` and a `GrpcChannel` are
  `Disposable`, by their `close()`; a `LogPipeline`, by its `close()`, and an
  `OtlpExporter` and an `OpenTelemetry`, by their `shutdown()`, are
  `AsyncDisposable`, so the provider that makes one is ended with
  `disposeAsync`, as a `Host`'s is. A scope ends as
  its closure does; a provider, and an `Owned`, whatever its service holds, as
  it is disposed or let go. A singleton's `Lazy` and factories, a `Factory`
  and a `KeyedServices` among them, do not keep their provider. What follows
  from it:
  - An object is disposed once, in its first place, however many
    registrations or decorators gave it, where .NET disposes it for each. A
    struct has no identity, so two copies are two.
  - What a closure gives counts as made by it, as in .NET, so one that only
    passes a singleton on has the scope dispose it. `addAlias(_:to:)` is for
    that, a second name of a service that stays whose it was, and a
    descriptor's `externallyOwned()` for what else is not the container's. A
    `@container` has neither: a function of it that passes a service on is
    given the lifetime of that service, and the object is disposed once.
  - A value given to `addSingleton` was not made here and stays its owner's,
    but not the decorators around it, which were.
  - Nothing is made for an owner that has ended. A scope still open past its
    provider's end gets the singletons there are, and `ServiceError.Disposed`
    for any other; one that was being made is disposed at once. A container's
    `resolve` never throws, so there it is given, already disposed.
  - What must be waited for is, by a container's `withScope`, which must then
    be awaited (where a scope makes any: a singleton is the provider's), and by
    `withAsyncScope`, of a provider or of a scope, with registrations of its
    own or without, and the `disposeAsync` of a `ServiceProvider` and an
    `Owned`; an `Owned` only let go ends in a task of its own then. It is
    shielded from the task's cancellation, so a request
    given up still flushes and rolls back what it must.

What Autofac has beyond Microsoft.Extensions.DependencyInjection (#82) is
the collection's, as it runs. From Autofac's idioms:

| Autofac | Sable.DependencyInjection |
|---|---|
| `Module.Load(builder)` | a `ServiceModule`'s `register(in:)`, added by `services.add(module)` |
| `RegisterDecorator<CachingRepo, IRepo>()` | `services.decorate((any Repo).self) { inner, scope in CachingRepo(inner) }`: every registration of the service, added before or after; the one said last is outermost, and what it wraps is disposed apart, after it. This, `onActivated`, `onRelease` and `intercept` said in `withScope(adding:)` are around what the provider registered as scoped or transient too, made in that scope; of a singleton of the provider's they are `ServiceError.NotDecorated` |
| `OnActivated(e => …)`, property injection | `services.onActivated(T.self) { value, scope in value.log = try scope.resolve(Log.self) }` |
| `OnRelease(x => …)` | `services.onRelease(T.self) { value in … }`, called after it is disposed |
| `EnableInterfaceInterceptors()`, `InterceptedBy(…)` | `@interceptable` on the protocol writes `Intercepted<Name>`; `services.intercept((any Repo).self, by: InterceptedRepo.self, with: [Timing()])`, and of a generic `Repository<Item>`, `InterceptedRepository<Order>.self` for `(any Repository<Order>).self`, an open generic's too. An `Interceptor` is given an `Invocation` (`method`, `arguments`, `proceed()`), the first outermost; a call that waits goes through `interceptAsync`. What an interceptor throws, the caller gets, of a method that `throws`; of one that throws one type of error, only that type, and of one that does not throw, nothing: another error ends the program, saying the method and the error. Nothing is made as the program runs |
| `Owned<T>` | `scope.owned(T.self)`: an `Owned<T>`, made in a scope of its own that `dispose()`, `disposeAsync()` or letting go of it ends |
| `Func<X, T>` | `services.addFactory(T.self, taking: X.self) { scope, x in … }`; `scope.factory(T.self, taking: X.self)`, or a parameter of type `Factory<X, T>`, gives it, and `make(x)` calls it |
| `IIndex<K, T>` | `scope.keyed(T.self, by: K.self)`: `keys`, `resolve(key)`, `find(key)` |
| `Meta<Lazy<T>, M>`, `WithMetadata` | `ServiceDescriptor.of(…).with(metadata: m)`; `scope.withMetadata(T.self, M.self)` has each registration's `metadata`, and its `value`, made when it is read |
| `Lazy<T>`, `Func<T>`, `IEnumerable<T>` | `LazyService<T>`, `() -> T`, `T[]`, as above |
| `Named`, `Keyed` | `key:` |
| `Register(c => c.Resolve<T>()).As<S>()`, `ExternallyOwned()` | `services.addAlias(S.self, to: T.self)`; `ServiceDescriptor.of(…).externallyOwned()` |
| `BeginLifetimeScope()` in a scope | `scope.withScope { inner in … }`; `inner.parent` is the scope |
| `BeginLifetimeScope(b => b.Register…)` | `withScope(adding: { $0.addScoped(…) }) { scope in … }`: its own are checked with the provider's and given after them where all are asked for, the last otherwise; its singletons are its own, disposed as it ends. All that is made in the scope sees them first, however it asks (a parameter, a closure's `resolve`, a `LazyService`, a `T[]`), what the provider registered as scoped or transient too; only the provider's singletons are made of the provider's registrations |
| `BeginLifetimeScope("request")`, `InstancePerMatchingLifetimeScope("request")` | `withScope(tag: "request")` and `addScoped(T.self, tag: "request")` (a descriptor's `tagged`): one for the scope of the tag, shared by those begun in it; made where there is none, `ServiceError.NoTaggedScope`. What `withScope(adding:)` tags is shared in its own scope or one begun in it, never in one further out, which does not know it |
| `RegisterAssemblyTypes(…).AssignableTo<P>().As<P>()` | `services.addAll(conformingTo: (any P).self, in: InjectableTypes.self, lifetime: .Scoped)`: each `@injectable` type of the module that is a `P`, its own lifetime aside. `InjectableTypes` is written in each module that has them, as it is compiled, with what each is (itself, its classes, `any P` of its protocols but Sable.Core's); `Payments.InjectableTypes.self` is another package's. Generic and waiting ones are not in it |

Over the fifty-service graph of `benchmarks/library/dependency-container`, the
container takes 0.5 to 0.7 of .NET's time, and `dependency-injection`'s
collection 2.3 times it: .NET compiles a graph's code as it runs.

### Mediator

`Sable.Mediator` (#133) is MediatR's in-process messaging over
`Sable.DependencyInjection`, which it extends, and so an extension itself.

```sable
struct PlaceOrder: Request {
    alias Response = Int
    let item: String
}

@injectable
struct PlaceOrderHandler: RequestHandler {
    alias Handled = PlaceOrder
    init(book: OrderBook, mediator: Mediator) { … }
    async fn handle(_ request: PlaceOrder) throws -> Int { … }
}

services.addMediator()
services.addRequestHandler(PlaceOrderHandler.self)
services.addNotificationHandler(EmailCustomer.self)
services.addPipelineBehavior(Logging.self)
let id = try await scope.resolve(Mediator.self).send(PlaceOrder { item: "tea" })
```

- **Requests** say their answer's type, `associatedtype Response` (`Void`
  for a command, MediatR's `Unit`); a `RequestHandler` says the request it
  answers, `associatedtype Handled`. `send` is `async throws` and typed by
  the request: `send(PlaceOrder)` is an `Int`. A request has one handler;
  of two registered, the later is called, and none is
  `MediatorError.NoHandler`.
- **Notifications** (`Notification`, Sendable) are told to every
  `NotificationHandler` of them, in the order registered, as the
  mediator's `PublishStrategy` says: `.Sequential`, the first error
  stopping the rest (MediatR's `ForeachAwaitPublisher`), or `.Concurrent`,
  each in a child task (`TaskWhenAllPublisher`): once all have finished, the
  error of the one that failed is thrown, or, where more did, an
  `AggregateError` of theirs in that order. A handler is Sendable for that.
  One that the scope cannot make counts as one that threw.
  `publish` of an `any Notification` tells the handlers of the type of what
  it holds, so a list of events is published one by one, and then those of
  `any Notification` itself.
- **Streams.** A `StreamRequest`'s handler gives an
  `AsyncThrowingStream<Element, any Error>`; `stream` gives it, through
  the `StreamPipelineBehavior`s registered, as a request goes through its
  behaviors: each gives `next()`'s stream, one of its own made of it, or
  one of its own alone.
- **Behaviors.** A `PipelineBehavior` is called around every request's
  handler, the first registered outermost, and hands the request on by
  calling `next: async () throws -> R.Response` (MediatR's
  `RequestHandlerDelegate`), again for a retry, or answers it itself. One
  for some requests asks what the request is (`request as? PlaceOrder`).
  MediatR's pre- and post-processors and exception handlers are
  behaviors: what is done before `next()`, after it, and around it.
- **Found by type, not reflection.** Each `add…Handler` registers the
  handler under a key of its own registration, with its lifetime
  (transient unless said), and, under its request's type, a singleton that
  asks the scope for that handler and calls it. `send` asks the scope for
  that singleton by the request's type, as any service is found: what a
  handler is made from is checked as the provider is built, a handler of
  a class or a struct is made by its `Injectable.make` (or `@injectable`'s,
  or a closure). With no behaviors, sending makes nothing but what the
  handler's lifetime makes; with them, the list of them, and a closure
  for each but the outermost over the rest of the pipeline, made inside
  out, and each given to its behavior in the generic convention, through
  a thunk (#863).
- **Scoped.** The mediator is a scope's (`addMediator` registers it as
  scoped, or `Mediator(scope)`), and makes the handlers of the scope a
  request is sent in; a singleton that would hold it is
  `ServiceError.Captive` as the provider is built.

Over `benchmarks/library/mediator` (in a scope, 10 000 requests through a
behavior to a transient handler, and as many notifications to two), it
allocates three quarters of the bytes of MediatR's dispatch written out over
.NET's container, and takes five to seven times its time on a loaded
machine: each handler is asked of the scope as `ServiceScope.resolve` asks,
and each call through it waits as an `async` function does.

What is not here: handlers of a
notification's protocols or base classes (MediatR's contravariant
handlers), registration by scanning an assembly (`addAll(conformingTo:)`
does not reach a protocol with associated types), and sending a request
known only as `any Request`.

### Caching

`Sable.Caching` (#84) is Microsoft.Extensions.Caching's three caches.

- **`MemoryCache<Key, Value>`** keeps values by key, for a time
  (`CacheEntryOptions`: `expiresAfter`, `sliding`, `size`), and as many as
  its `capacity` holds, their sizes together. By `.WTinyLfu`, the default
  as in Caffeine, a full cache lets a new key in only if a count-min sketch
  says it is asked for more often than the one it would crowd out
  (Ristretto's door; .NET's keeps out whatever does not fit), and then past
  a small window by the same test, so that a scan does not empty it; the
  sketch counts one read or write in sixteen, and widens as the entries
  come to be more. By `.Lru`, it lets go of the
  entry used least lately. What has expired goes before either asks which:
  at the hand, whatever its mark. And a cache lets go of what has expired as
  it is written, though nobody asks for it: from when the first of a part's
  entries may have expired, each write there looks at four places of the ring,
  until it was all looked over, and notes when the next one does. So a cache
  of no capacity holds little more than what is good, with no timer that a
  finished program would wait for; one that is not written lets go of them
  only by `removeExpired`.
  `onEvicted` is told of each entry that leaves and why (`EvictionReason`),
  outside the lock. `getOrCreate(key) { … }` makes what is missing once,
  however many tasks ask at a time: each waits for it on a `Oneshot` of its
  own, which a canceled one leaves, and what it throws they all throw. A key
  set or removed, or a cache cleared, while its value is made wins over that
  value, which was made of what was there before: only those who had asked get
  it, and it is not kept. It is made in a task of its own, with the first
  one's task-locals, as a `HybridCache`'s is: a caller canceled stops waiting
  and leaves the others be, and once all of them are, the making is canceled.
  Time is a `Clock`'s, so a `TestClock` expires entries in a test.
  `keys()` are those it holds, and `removeAll(where:)` lets go of a group,
  its closure run without the lock.
  `statistics` are .NET's `MemoryCacheStatistics`; with a `Meter`,
  `cache.requests` (hit, miss) and `cache.evictions` are counted. A read takes
  no lock, as .NET's does: an entry is a node of raw memory whose key and
  value do not change once it is in its part's table, an open-addressed one of
  the nodes' addresses. A reader counts itself begun on its thread's line of
  the part (`Runtime.threadIndex`), finds the node, copies the value out,
  marks the node as read, and counts itself ended, as a hit or a miss, which
  are the statistics; LRU is CLOCK's, the entry set least lately going unless
  it was read since. Writers set, remove and evict under the part's lock (a
  large cache is in parts, each of a share of the keys and the capacity), put
  a new node in the old one's place, and let go of what they took out once
  they have let go of the lock, so that a value's `deinit` may use the cache:
  at once, if on each line of the part as many reads ended as began, when no
  reader can still be copying from it. Where one stays, the next writer of the
  part does it. So a write looks at the lines of its part's readers alone, and
  not at each thread there is, as an epoch's end would. The node is reused for
  a new entry. A key's `==` runs under the lock where a key is set or removed,
  so it may not use the cache. An entry larger than a quarter of its part's
  share, which the part has not free, has room of the other parts, one lock
  held at a time: what they do not use, then what they let entries go for; so
  an entry no larger than the capacity fits, however many cores and so parts
  there are. A write touches the entries it sets and evicts, a slot of the
  table and of the ring, and its part's words on one cache line.
- **`DistributedCache`** is bytes by string keys, with the same options:
  `MemoryDistributedCache` in the process, a network backend a package of
  its own.
- **`HybridCache`** reads memory, then the distributed cache, then makes,
  once for all who ask; values are `Serializable` and go to the distributed
  cache as CBOR (Sable.Serialize.Cbor), after the moment they expire, their
  tags and the tags' stamps. `removeByTag` makes a tag's entries gone at once
  in memory and for whoever reads the distributed cache next.
  - A tag's stamp is a moment and a random number, kept in the distributed
    cache under a key of its own and made anew by each removal: an entry is
    good while its tags have the stamps it was set with. A stamp the
    distributed cache lost is not known to be that of the entries, so these
    are gone, and a tag is given a new stamp as an entry of it is next made
    or set. An entry with tags asks for their stamps before it is made or
    set, and as it is read from there, one read a tag, all under way at a
    time. In memory each entry
    holds its tags, and compares stamps without a lock; a tag that no entry
    holds is forgotten.
  - What is read from the distributed cache stays in memory no longer than
    the call's options say, nor than it had left there by its
    `expiresAfter`, which the machines' clocks have to agree about. By
    `sliding` the distributed entry may go before memory's does.
  - `getOrCreate` goes on without a distributed cache that fails, and keeps
    the value in memory; `onFailure` is told. `set`, `remove` and
    `removeByTag` throw, memory changed. Its `logger`, which
    `addHybridCache` takes from the services' LoggerFactory, is told once as
    the distributed cache begins to fail, with the operation and the error
    and never the key, and once as that has worked again for ten seconds.
  - `get(_:as:)` only reads; `remove` and `removeByTags` take several;
    `levels:` (`CacheLevels`) has `getOrCreate` and `set` leave memory or the
    distributed cache out. `capacity`, `eviction`, `name` and `meter` are its
    memory's.
- **`getOrCreateWithOptions`**, of both, takes the options from the closure,
  with the value: a token that says when it expires. It has a name of its
  own, as a closure's result does not choose between two overloads.
- **`ServiceCollection`**: `addDistributedMemoryCache`, `addHybridCache`.

Over `benchmarks/library/memory-cache` (four tasks, a million reads of
8192 keys from a cache of 4096), W-TinyLFU finds half its reads, as .NET's
cache does, and keeps out the rest at the door without a lock's worth of
writes. That benchmark's keys come round in a cycle twice the cache's
size, which an LRU cache keeps none of: under `.Lru` each read misses and
each set evicts, and it takes 1.3 times .NET's processor time. Reads alone
scale: four tasks read a million entries in 11 ms.

### Validation

`Sable.Validation` is FluentValidation over key paths (SYNTAX.md §16), with
DataAnnotations' attributes as `@derive(Validatable)` (§6.5), which makes the
same rules.

- **A validator says its rules**, `fn rules(_ r: inout Rules<T>)`, and
  `Rules(validator).compiled()` makes them ready to be run: a
  `CompiledRules<T>`, which nothing changes and any task may use, so that a
  server makes them once, in a global. That asks something of what is written:
  a rule's closures are `@Sendable`, and a value a field is compared with and a
  validator given to `use` are Sendable. `validate` on a validator, a `Rules` or
  a `Validatable` makes them anew. A nested validator's are made as the first
  value is checked by them, so a tree's may use itself.
- **Rules of a part.** `each(\.lines)` is of each element of a field,
  `computedEach("name") { … }` of what a closure reads, and `each()` of a value
  that is a sequence itself, at `[0]`, `[1]`: a request's body that is an array.
- **Optional fields.** `r.field(\.nick)` of a `String?` gives rules of a
  `String`: where the field is none, only the rules that ask whether it is
  (`notNull`, `null`, `notEmpty`, `empty`, `equal`, `notEqual`) are run.
- **Waiting.** A rule, a condition or a group's condition may be an async
  closure. `validate` waits; `check` does not, and throws `AsyncRuleError`
  where a rule that applies would have to. Rules that cannot wait are run
  without suspending either way.
- **Throwing.** The closures that wait may throw, and `validate` throws what
  they do, as it is, with no result: a database that did not answer has said
  neither that a value is right nor that it is wrong. `validated` and
  `validatedOptions` throw that or a `ValidationError`, so neither says a type.
  A web request that was being bound is then answered 500, and not 400.
- **What is asked for.** `ValidationOptions.only` names paths, an element's
  (`lines[1]`) among them, and `ruleSets` sets of rules. A path is asked for
  with what is under it, and not with what is around it: of the value and the
  fields it is in, only the rules nested there are run, and none of their own
  (`Rules.must`). A rule another field's `dependentRules` has is run where that
  field is right, which is checked and not reported. The condition of a
  group none of whose rules is asked for is not asked either, so that `check`
  does not refuse to run for one that waits.
- **Cascades are of the rules they are said among.** What an included validator
  or the body of `ruleSet`, `when` or `dependentRules` sets holds for its own
  rules, and `cascade` and `ruleCascade` are then what they were; one that sets
  none has the `cascade` of the rules around it, wherever that is set.
- **A mistake in the rules ends the program** where it is written, with a
  message that names the field, as a pattern that is none does: a condition
  with no rule before it, `filter` on a rule that is not of each element,
  `message` after `custom` (its closure says it), `message`, `code` or
  `severity` after `use` or `validated` (the rules used say them), and
  `precisionScale`, `exclusiveBetween`, lengths, an empty range (`5..<5`) and
  a `oneOf` of nothing, which no value can meet.
- **As FluentValidation has it**: `when` after several checks is of all of
  them (`for: .LastOnly` of one), and of the `dependentRules` before it, which
  are run where no check of the field fails: one skipped has not failed. A
  second `dependentRules` adds to the first. Rule sets are run only where
  asked for, and a nested validator is asked for the same ones; a warning is a
  failure (`isValid`), and `hasErrors` says whether there is worse; placeholders
  have its names. A string's length is its scalars, not UTF-16 units.
- **The parsers are the library's**: `url` is `Url`, `uuid` `UUID`, `decimal`
  and `precisionScale` `Decimal`, `matches` `Regex`, an address literal in an
  email address `IpAddress` and its domain `Idna`. There is no mail module to
  ask about email addresses (#227), so `EmailSyntax` has the HTML standard's
  grammar (the default), RFC 5321's with RFC 6531, and FluentValidation's.
- **Messages.** A `MessageCatalog` is asked first, by code and locale; the
  English ones are last. No translations come with the library. What a `custom`
  rule reports (`RuleContext.fail`) is looked up by its code too, and is what
  the closure said where the catalog has none; a code or a severity given to
  `fail` wins over what `code` and `severity` said of the rule.
- **Names.** A field is called what `named` says, else what the catalog does,
  else its path's words, and so is one it is compared with. A rule of the value
  itself has the name of the field it is nested at, and at the top the words of
  its type's; a type of the library's is "The value".
- **Two paths.** A failure's `path` is of the program's names, and its
  `serializedPath` of the keys `@serialize` gives them, as the key paths say
  (`KeyPath.serializedPath`): `lines[2].postal_code`. `problemDetails()` uses
  the second, which is what whoever sent the value wrote.
- **Problems (RFC 9457).** `ProblemDetails.extensions` has the members of a
  problem's own type. As one is read, a member of the wrong type is passed over
  (§3.1), and an `errors` that is not messages by path, as in the RFC's own
  example, is an extension. `problemDetails(status:)` of a status other than 400
  is an `about:blank` with that status's phrase (§4.2.1), unless a type or a
  title is given.
- **What a failure says of values.** A comparison with another field names it
  (`'Repeated' must be equal to 'Password'.`), and never says what it holds,
  where FluentValidation's `{ComparisonValue}` is its value. The field's own
  value is in `attemptedValue` and `{PropertyValue}`, unless the field is
  `sensitive()` (`@sensitive` of a `Validatable`), or has a field that is.
  `ValidationError.description()`, which goes to a log, names twenty failures
  and says how many more there are.
- **Elsewhere**: a request's body is validated as Sable.Web binds it, and what
  is wrong is answered with `problemDetails()`, in the messages of the
  `any MessageCatalog` that is a service of the application, if one is, and in
  the request's locale (`context.validationOptions()`); a container holds an
  `any Validator<T>`, whose rules are `Rules(erased:)`.

### Localization

`Sable.Localization` is .NET's resources and `IStringLocalizer`, Swift's
string catalogs, with Project Fluent's syntax for the files (issue #135).

- **Fluent, not MessageFormat 2.** Both choose by plural category and by
  text, and both are Unicode's or Mozilla's open work. MessageFormat 2 is a
  syntax for one message; its file format, which a program's resources need,
  is not settled. Fluent has one (`.ftl`: messages, terms, attributes,
  comments), parsers in several languages and translation tools that read
  it, and its messages refer to one another and to terms, which a
  translator needs for grammatical case. A placeable goes on with a
  pattern at any indentation, the first column too. The reader is strict where
  Fluent's keep junk: a mistake is found as the file is loaded, or built.
- **The library's plurals.** A number chooses `[one]`, `[few]`, `[many]` by
  `PluralRules` (docs/09) of the bundle's locale, and `NUMBER($n, type:
  "ordinal")` by the ordinal rules; numbers are written by its
  `NumberFormatter`. A message found by falling back is formatted by the
  locale it was found in, as Fluent's bundles do. `NUMBER` takes ECMA-402's
  `minimumIntegerDigits`, `minimumFractionDigits`, `maximumFractionDigits`,
  `useGrouping`, `style` (with `currency` and `currencyDisplay`) and `type`;
  any other option, or a value one cannot take, is an error of the file, in
  the reader and in the generator (#4141). `currencyDisplay: "name"` ("5.00
  Canadian dollars") is taken where the names of the world's currencies are
  given, as `currencyName: .name` to `FluentResource.parse`, `Localizer.load`
  or `embedded`: they are 300 KB, which a program has for nothing else. The
  generator gives them where a file uses the option (#6528).
- **Arguments.** A `MessageArgument` is a text, a number (`Integer`, `Float`
  or `Decimal`; `MessageArgument.number(_:)` makes one of any number), or a
  `Date`, a `TimeOfDay` or a `LocalDateTime`, which `{ $day }` writes in the
  locale's medium style and `DATETIME($day, dateStyle: "long", timeStyle:
  "short")` in those of `DateTimeStyle`. The field options of ECMA-402's
  `DateTimeFormat` (`month`, `year`) are not there.
- **Fallback.** `sk-SK` is looked for, then `sk`, then the default locale
  and those it falls back to, by the CLDR's parent locales
  (`Locale.parent`, ICU's fallback): `es-MX`, `es-419`, `es`; `en-AU`,
  `en-001`, `en`; a script not the language's own falls back to the
  default, not to the language (`zh-Hant-TW`, `zh-Hant`), and so does a
  region that is written in such a script (`zh-TW`, `zh-Hant`). Tags that
  mean one locale are one: resources named `zh-Hans` are found for `zh` and
  `zh-CN` (`Locale.likelyScript`), after those of the tag as it is
  written. A message no
  locale has is its name, and `LocalizedString.resourceNotFound` says so,
  as in .NET. `Localizer.missingKeys(in:)` gives what a locale's own way
  lacks, which is shown in the default locale's language.
- **Typed accessors.** `@localizable(defaultLocale: "en")` on an empty
  struct or enum, with the resource directory in the package's
  `generatorInputs:`, has the module's generator write a static function
  for each message and attribute of the default locale, taking its
  variables by name and the locale, and embeds the files. What a message
  does with a variable, wherever it does, is its type: chosen by as a number
  or given to `NUMBER`, it is `some LocalizableNumber`, of any number type;
  given to `DATETIME`, a `Date`, a `TimeOfDay` or, with both styles, a
  `LocalDateTime`; else a `String`. One used as two of these is an error. A
  file or directory whose name is no locale's tag is an error too, and two
  names of one locale (`iw`, `he`) are one. A message that is not
  there or a missing argument does not compile; a translation's message,
  attribute or variable the default locale does not have, a reference to
  what its locale lacks, a function other than `NUMBER` and `DATETIME` and a file that is
  not Fluent are the generator's errors. What a translation lacks is said
  only where `missing: "warning"` or `missing: "error"` asks for it, once for
  each locale with the names (#5919): most are translated after the message
  is written. The generator is compiled with the
  library's reader of Fluent (docs/08 §8.2), so a file that builds loads.
- **Requests.** `RequestLocalizationMiddleware` is ASP.NET Core's
  middleware for a Sable.Web application, in a module of its own,
  Sable.Web.Localization, so that a program that translates its messages
  carries no web server. It reads the query's `culture`,
  the `.AspNetCore.Culture` cookie and `Accept-Language` (each may be
  renamed or turned off in its options), asks `RequestLocalization`, and
  leaves the locale and the localizer in the request's context
  (`context.locale`, which is Sable.Web's and any middleware's to set, and
  `context.localize(key)`), and what is wrong with a body is said in it, by the
  application's `MessageCatalog`; the response says the locale
  in `Content-Language` unless it says one of its own, and in `Vary` the
  fields it may be read from (`Accept-Language`, `Cookie`). An
  `OutputCacheMiddleware` after it keeps each locale's answers apart; one
  before it keeps only those its policy varies by.
- **What is not here**: Fluent's isolation marks around placeables.

### Claims, principals and authorization

`Sable.Security` has two halves, neither with anything of HTTP: who is
calling and what they may do, here, and the accounts they sign in to ("User
accounts", below). The first is .NET's `System.Security.Claims` with the
evaluation of ASP.NET Core's authorization policies (issue #279), so
that a web handler, a gRPC service, a message's consumer, a job and a test
share one model of who is calling.

- **Values.** `Claim` (type, value, value type, issuer, original issuer,
  properties), `Identity` (the scheme that authenticated it, its claims,
  which type is its name and which its roles, the identity acting for it,
  RFC 8693's `act`) and `Principal` (one or more identities) are
  `Sendable`, `Serializable` and `Equatable`. A `ClaimType` is the OpenID
  Connect name (`sub`, `email`, `role`); .NET's URIs are read as the name
  they stand for, and `uri` gives them back.
- **The current principal is task-local.** `principal.with { }` binds it
  for the body, across every `await` and into the tasks spawned there; a
  detached task begins anonymous. A dataflow block's work runs with the
  task-locals of the code that made it (`TaskLocals`, Sable.Concurrency),
  so a pipeline made under a principal works as it. Nothing is global or a
  thread's.
- **Tokens' claims.** `ClaimMapping` turns the JSON object a token
  vouches for into an identity: `roles` a role each, `scope` and `scp` a
  scope each, `act` the acting party, `iss` the issuer; `.auth0(namespace:)`
  and `.keycloak(client:)` add those providers' ways (namespaced claims,
  `realm_access` and `resource_access` roles). Reading and verifying a JWT
  is the JOSE module's (#96), which gives it the payload.
  `ClaimsTransformation` enriches a principal after authentication.
- **Policies are values.** `Policy` is a union of requirements (authenticated,
  roles, claims, schemes, a closure, a named requirement) composed with
  `and`, `or` and `not`; `Authorizer` evaluates one, asking a named
  requirement of its `ResourceHandler`s of the resource's type (generic
  over it; any denial denies, else one allowing allows), and its
  `AuthorizationResult` says why access was denied. A requirement nothing
  decided (no handler is there for it, or each abstains) is undecided,
  neither met nor not met, and what is undecided is denied: `not` of it is
  undecided too, an "all" is where no part is not met, and an "any" where
  no part is met. So a policy allows only what it would whatever the
  missing handler had said, and the reason names the requirement. A claim of
  one of a list of values (`Policy.claim(type, in: values)`) is no one's where
  the list is empty; of any value is `Policy.claim(type)`.
- **How a user signed in is in the principal**: an `amr` claim
  (`ClaimType.authenticationMethod`) for each method a `UserManager` was
  shown, by RFC 8176's names: "pwd"; "hwk" or, of a passkey that is synced,
  "swk", with "user"; "otp" or "sms"; and "mfa" where they were two factors.
  A second factor's challenge keeps the first's, signed. So a policy may ask
  for one:

  ```sable
  let admins = Policy.role("admin").requireClaim(.authenticationMethod, "mfa")
  ```

  A `principal(for:)` made again is given those of the one before
  (`authenticationMethods:`), or it says none.
- **A role that changes as a user is added to it.** `UserManager.addToRole`
  looks the role up again once the user is saved: renamed meanwhile, the user
  has its new name, and deleted, they are out of it again and the call throws
  `RoleNotFound`. `deleteRole` first saves the role as one being deleted
  (`Role.isBeingDeleted`, which a store keeps), so that nobody is put in it
  while its users are taken out; one that failed half way is finished by the
  same call. `RoleStore.delete` takes the stamp of the role it deletes.
- **What is not here**: attribute-based (Cedar-style) policies and a
  `BootstrapContext`. The web layer's schemes and middleware, which bind
  the principal and call an authorizer, are `Sable.Web`'s (#102, below).

### User accounts

The other half of `Sable.Security` is ASP.NET Core Identity with no HTTP in
it: `UserManager` makes, finds and signs in the `User`s of a `UserStore`, and
an application's pages or endpoints are a thin layer over it. A `User` is a
value: each method that changes one takes it and gives it as it is saved.

**Signing in** goes in up to two steps, each with a `SignInResult`:

1. `signIn(name, password:, from:)` takes a user's name or address. The
   client (`from:`) is asked of the `SignInThrottle` first, and turned away
   with `Throttled` before anything is checked where it failed too often. The
   password is checked by the `PasswordHasher` (Argon2id, or PBKDF2 where FIPS
   asks for it; a hash of older parameters, .NET Identity's too, is checked and
   made anew), in Unicode's NFC, so that an accent may be typed either way. A
   wrong one is `Failed`, the same for a user who is not
   there, and counts towards the `Lockout`, which answers `LockedOut` until its
   time is over. A user who may not sign in yet, whose address is to be
   confirmed first (`requireConfirmedEmail`), is `NotAllowed`.
2. A user with a second factor is `RequiresTwoFactor`, with a signed
   challenge. `signIn(challenge:code:method:from:)` takes it with a code of
   the `TwoFactorMethod`: of an authenticator app (`Totp`, RFC 6238), one of
   the `RecoveryCodes`, or one sent by email or SMS
   (`sendTwoFactorCode(challenge:method:)`).

`Success` has the user and the `Principal` made of them: their claims, those
of their roles, and how they signed in. `validate(_:)` says later whether a
principal kept in a cookie is still good, by the user's security stamp, which
changes with the password, the second factor and the like.

**A passkey** signs in alone where the device knew the user, by a PIN or a
fingerprint; else it stands for the password, and a user with a second factor
is asked for it. `passkeyCreationOptions(for:)` and
`passkeyRequestOptions(for:)` give a page the `PasskeyCreationOptions` or
`PasskeyRequestOptions` to call the browser with, and `addPasskey` and
`signIn(passkey:)` take the `PasskeyRegistration` or `PasskeyAssertion` that
comes back. The `RelyingParty` of the options checks both, asks for user
verification as its `UserVerification` says, for a passkey found with no user
named as its `ResidentKey` does, and holds an authenticator to the
FIDO Alliance's list where it has an `AuthenticatorMetadata`, whose
`untrustedStatuses` say which `StatusReport`s refuse one. A user has their
`Passkey`s in `User.passkeys`.

**What an account needs besides**: `setUpAuthenticator` gives the
`AuthenticatorSetup` (the key, and the URI of its QR code) that
`enableTwoFactor` then confirms; `passwordResetToken`,
`emailConfirmationToken` and `changeEmailToken` make tokens good for a while, and
no longer once the security stamp has changed; `personalData(of:)` and
`deletePersonalData(_:password:)` are what a user may ask for; `createRole`,
`addToRole` and `usersInRole` keep `Role`s in a `RoleStore`. An administrator's
page lists the users a page at a time by `UserStore.users(after:limit:)` and
the roles by `RoleStore.roles()`, and makes a user with their roles and claims
by `create(_:password:)`. What goes wrong is an `IdentityError`. `IdentityOptions` holds the rest: the `PasswordPolicy`,
the lockout, how long tokens and challenges are good, how many tries a code has.

**What the stores hold to.** A `User`, with its `Passkey`s, and a `Role` are
`Serializable`, secrets and all, for a store to keep as text or bytes: never
for a page. `MemoryUserStore`, `MemoryRoleStore`,
`MemorySignInThrottle` and `MemorySingleUseStore` keep all in the process,
for tests and a program that runs alone. One of a database's:

- `UserStore.update` compares the `concurrencyStamp` and saves in one step, and
  throws `ConcurrencyFailure` where it is another's by then; `findById` gives
  the user as last saved, not as a cache or a replica that lags has them.
  Wrong passwords sent at once are each counted only so.
- `RoleStore` does the same, and saves a role's former names
  (`Role.formerNames`), by which its users are still in it after a renaming.
- `SingleUseStore.take` takes a key once, whoever asks at the same time: a
  challenge, a code and a passkey's ceremony are each good once by it.
- `SignInThrottle` counts a client's failures, and not its successes, or a
  client could sign in to its own account between guesses at others.

**What the application decides:**

- *The key.* Tokens and challenges are made with `tokenKey`, a random one
  unless given: one of several servers, or one that starts again, is given
  a key that all of them keep.
- *The store of uses.* Servers that share the key share a `SingleUseStore`,
  or a challenge used at one is good at another.
- *What to show.* `LockedOut` says that there is such a user; a page that
  must not say so shows what it shows for `Failed`. A page that sends a reset
  says the same whether or not there is such a user.
- *Where a token goes.* A reset token is sent to `user.email`, never to the
  address typed into the page. A `CodeSender` of the application's mail server
  or SMS gateway sends the codes (`emailSender`, `smsSender`; the
  `CodePurpose` says what for). `MemoryCodeSender` keeps them as `SentCode`s,
  for a test.
- *Who the client is.* The throttle counts by what `from:` says, the client's
  address behind whatever proxies there are, which only the application knows.

### Rate limiting

`Sable.RateLimiting` is .NET's `System.Threading.RateLimiting` (issue #85),
for servers that answer 429 and clients that keep to an API's quota.

- **One protocol.** `RateLimiter` has `tryAcquire(permits:)`, which says at
  once, and `acquire(permits:cancellation:)`, which waits in the limiter's
  queue (`queueLimit` permits, `QueueProcessingOrder`); both give a
  `RateLimitLease`, whose `retryAfter` says when to come again. A
  `ConcurrencyLimiter`'s permits come back as the lease is released or let
  go; a bucket's or a window's are spent. So a `ChainedRateLimiter` that is
  refused by one limiter has spent what a bucket or a window before it gave:
  its concurrency limiters go first, and then the one that refuses most often.
- **Time is a `Clock`'s,** read lazily: a limiter brings its bucket or window
  up to now as it is asked, and only while acquires wait in its queue does a
  task sleep on the clock to grant them. On a `TestClock` everything is
  deterministic, and the tests wait for nothing real.
- **As .NET has it**: a fixed window's windows and a sliding window's
  segments follow one another from the limiter's making, a bucket starts
  full, a grant that a cancellation races with is spent, and a full queue
  that is newest-first puts its oldest out. `PartitionedRateLimiter` makes a
  limiter for each key (of any kind, and differing between keys) and lets
  one go once it has been idle `idleTimeout` (`RateLimiter.idleDuration`).
- **What is not here**: .NET's open-ended lease metadata (a lease has
  `retryAfter` and `reason`), replenishment by hand (`TryReplenish`), and
  chains of partitioned limiters. The HTTP client's limiting is
  `Sable.Resilience`'s rate limiter strategy.

### Resilience

`Sable.Resilience` is Polly 8's `ResiliencePipeline<T>` with
Microsoft.Extensions.Http.Resilience's handler (issue #86).

- **A pipeline of strategies**, added to a `ResiliencePipelineBuilder<T>`
  outermost first and run around an `async throws` closure: retry,
  circuit breaker, timeout, rate limiter (any `RateLimiter` of
  `Sable.RateLimiting`), hedging, fallback, and Simmy's chaos (fault,
  latency, outcome). Each decides by the outcome, a value or the error
  thrown, through a `shouldHandle` predicate; by default any error but
  CancellationError. A cancellation is never retried or hedged, and
  canceling the task cancels every wait.
- **Polly's defaults and names**: 3 retries 2 seconds apart; a breaker that
  opens once a tenth of at least 100 calls in 30 seconds failed, for 5
  seconds, then lets one call try; exponential backoff with jitter is
  Polly's decorrelated jitter. Events have Polly's names (`OnRetry`,
  `OnCircuitOpened`…) and go to the builder's listener, to the current
  span as span events, and to its meter as `resilience.strategy.events`
  and `resilience.pipeline.duration`. One that an error caused has it
  (`event.error`; the span's event its type, as `error.type`), and
  `RetryOptions`'s `onRetry` is given the whole outcome, a value too. A
  circuit that a `CircuitBreakerControl` isolates or closes is reported as
  well, an `OnCircuitOpened` of one having no `duration`.
- **The strategies' errors** are the library's where it has one:
  `TimeoutError` (Sable.Concurrency) for a timeout; `CircuitBreakerError`
  and `RateLimiterRejectedError` are this module's.
- **A call given up says nothing of the service.** A circuit breaker counts
  one that was canceled neither as a success nor as a failure, whether it
  threw a `CancellationError`, `HttpError.Canceled` or, its task canceled, any
  other error; a half-open circuit's try that is canceled leaves it half
  open, and the next call tries. `handlesErrors` takes neither of the two for
  a failure.
- **Time and chance are given**: waits are on the builder's `Clock` and
  jitter and chaos draw from `withRandom`, so tests run on a `TestClock`
  with fixed numbers.
- **HTTP.** `ResilienceHandler` is an `HttpHandler` in front of another,
  each attempt sending the request's body from its start (a request with a
  stream's goes through the pipeline once, its limits, timeouts and circuit
  breaker holding as for any other), responses let go closed; what the pipeline throws becomes an
  `HttpError` (`Timeout`, `Canceled`, or `Rejected` with the strategy's
  error). `ResiliencePipeline<HttpResponse>.standardHttp` is
  `AddStandardResilienceHandler`'s pipeline, retrying 408, 429, 5xx and
  the errors another attempt may not meet (`HttpError.isTransient`: a
  connection that failed, a broken answer, a timeout; not a URL that is
  none, nor a refusal by a circuit breaker) and waiting as `Retry-After` says (`RetryAfter`: seconds, or an
  HTTP date after the response's `Date`). Only a request that may be sent
  twice is sent again (`HttpRequest.isRepeatable`: a method RFC 9110 §9.2.2
  has idempotent, or an `Idempotency-Key`), here, by `RetryHandler`'s
  standard policy and by `HttpClient` itself on a connection that died: a
  POST goes through the pipeline once, a 429 or a 503 with `Retry-After`
  its answer as any other, unless `repeats` says otherwise. `RetryHandler`
  (Sable.Net.Http) stays for the core library's own use, which cannot
  import an extension: its policy is given the response, its standard one
  waits as `Retry-After` says too (`HttpHeaders.retryDelay`), or a time
  drawn from half of 1, 2, 4 s to all of it (`RetryDecision.BackOff`), after
  an error another attempt may not meet (`HttpError.isTransient`), and `within`
  is the time all its attempts have, a delay past which is not waited.
- **What is not here**: strategies of the program's own, an action of its
  own for each hedged attempt, and registering pipelines by key in a
  container (a named HTTP client has its own: `addResilience`,
  `addStandardResilience`).

### Sockets

`Sable.Net`'s sockets are nonblocking and handles of the
runtime's (`runtime/net.c`), read, written, accepted from and connected over
the reactor; a task that must wait suspends. What each does where systems, or
other libraries, differ:

- *Nothing listens but where it is told.* `bind` takes a `SocketAddress`, and
  there is none by default; `.v4Any` and `.v6Any` are every interface, and
  are written. An IPv6 socket takes IPv6 alone on every system unless it is
  bound `dualStack`.
- *A port in use is in use.* POSIX's listeners have SO_REUSEADDR, which there
  is about TIME_WAIT alone; Windows' have SO_EXCLUSIVEADDRUSE, SO_REUSEADDR
  there letting any program take the port too. `sharePort` (SO_REUSEPORT) is
  asked for, and Unsupported on Windows.
- *Closing* a socket another task reads, writes or accepts from wakes that
  task, which throws Disconnected. A call on a socket and its close never
  overlap: a close waits for the calls that are on it (none waits for
  anything), since the descriptor's number is the next socket's at once. The
  port is free when `close` returns.
- *Canceling* a read, a receive or an accept loses nothing and leaves the
  socket as it was. A write that throws, canceled or not, may have sent some
  of its bytes; a connect that does leaves no socket.
- *Out of descriptors*, accept waits and asks again, up to a tenth of a
  second apart, rather than throw or spin: no readiness says there are some.
  It asks whether there are before it accepts again, since macOS drops the
  connection an accept has no descriptor for.
  A connection given up before it was accepted is passed over.
- *Reading.* Several tasks may wait on one socket the same way (accepting
  from one listener, say); a readiness wakes them all.
- *Addresses.* `IpAddress.parse` refuses what programs read differently
  (`0177.0.0.1`, `127.1`, `0x7f.1`), and `Dns.resolve` does not hand such
  text to a resolver that would read it so. A v4-mapped IPv6 address is
  classified as the IPv4 one it goes to, and is in the networks that one is
  in; NAT64's is global only if its IPv4 one is.
- *Names* are looked up by getaddrinfo, on threads no task runs on, at most
  32 at once; one whose task was canceled or ran out of time is left to end
  by itself, and the program's end does not wait for it.
- *SIGPIPE* is never raised and every descriptor is closed on exec.
- *WASI.* `wasm32-wasip2`, a component, has wasi:sockets' TCP and UDP, through
  wasi-libc's POSIX calls, if the engine gives it the network
  (`wasmtime run -S inherit-network=y,allow-ip-name-lookup=y`, as `sable run`
  and `sable test` do); its reactor is poll() over wasi:io's pollables, made
  edge-triggered by reporting a direction once until a call finds it would
  block. A look reports 64 sockets at most, and the next begins after the last
  of them, so that each has its turn however busy the others are. An IPv6 socket there takes IPv6 alone, and every listener takes its
  port again past TIME_WAIT. wasi-libc has no `recvmsg`, so a datagram is
  received whole into the runtime's own 64 KiB and cut to what was asked,
  which says whether it was. Unix sockets, multicast, broadcast, linger,
  `sharePort` and `shareAddress` are Unsupported there; preview 1 (`wasm32-wasi`,
  `wasm32-wasip1-threads`) opens no socket at all.

`IoError` says why, in cases the systems' codes are sorted into.

*A connection handed to another process.* `takeDescriptor()` takes a socket's
descriptor out of it, `UnixStream.write(_:descriptors:)` sends it, and
`adopting(descriptor:)` makes a socket of the one that came (SCM_RIGHTS:
Linux and macOS). Here a server accepts, and a worker process, connected to it
over a Unix socket, answers:

```sable
// Has the worker answer every client that comes.
fn serve(_ listener: TcpListener, by worker: UnixStream) async throws {
    while true {
        let connection = try await listener.accept()
        // Closed here once it is sent; the worker has its own.
        try await worker.write([1], descriptors: [try connection.takeDescriptor()])
    }
}

// The worker, a process of its own: until the server is gone.
fn work(for server: UnixStream) async throws {
    var descriptors: OwnedFd[] = []
    while !(try await server.read(upTo: 1, descriptors: &descriptors)).isEmpty {
        var descriptor = descriptors.removeLast()
        let connection = try TcpStream.adopting(descriptor: Int(descriptor.descriptor))
        _ = descriptor.release()
        let request = try await connection.read(upTo: 100)
        try await connection.write("\(Process.id()) read \(request.count) bytes".utf8Bytes())
    }
}
```

Bytes the client has sent already are not lost by it: the sockets keep none
of their own, so what no read has given is in the system's buffer, and goes
with the connection.
`AdoptedSocketTests.aWorkerProcessAnswersTheClientsTheServerAccepts` runs it
as it stands here.

### Ping, raw sockets, changes and statistics

What `Sable.Net` has besides (#226):

- *Ping* sends an ICMP echo by the socket of ICMP datagrams that macOS gives
  anyone and Linux gives the groups `net.ipv4.ping_group_range` names, and
  by a raw socket (root) where there is none; on Windows by IcmpSendEcho2 on
  the blocking pool. What comes is read by `PingStatus.of`: a reply of its
  identifier and sequence (Linux's ping sockets put their own identifier in
  an echo, so there the sequence alone is matched), or an error (time
  exceeded, unreachable, too big) about it, by the echo the error carries.
  Linux keeps a ping socket's errors in its error queue (IP_RECVERR), which
  is read. The wait is `Task.limited`: `.TimedOut` is a reply, not a throw.
- *RawSocket* is SOCK_RAW (or the ICMP datagram socket): what an IPv4 one
  receives begins with the IP header, an IPv6 one's never; IP_HDRINCL sends
  one's own, its length and offset turned to the host's order on macOS, and
  a received one's turned back from it.
  IcmpMessage, Ipv4Header, Ipv6Header and InternetChecksum (RFC 1071, and
  ICMPv6's pseudo-header) build and read what goes over it.
- *NetworkChange* is told that something changed by a routing socket (macOS),
  netlink's link and address groups (Linux), or NotifyIpInterfaceChange and
  NotifyUnicastIpAddressChange (Windows), and lists the interfaces again to
  say what (`differences`): what the systems' messages carry is not read.
  Both are a `NetworkChangeSource`'s, the system's by default: a program's
  own source stands in for it, which is how a test sees changes come with
  no interface changed.
- *NetworkStatistics* reads /proc/net (Linux), the pcblist_n sysctl (macOS,
  whose records' layout is the kernel's, not the SDK's; without an
  entitlement it lists only this process's sockets, and TCP's counters read
  as zeros) and GetExtendedTcpTable, GetExtendedUdpTable, GetTcpStatisticsEx2
  and GetUdpStatisticsEx2 (Windows), IPv4's and IPv6's counters added (UDP's
  over IPv6 are Linux's /proc/net/snmp6). A TCP connection's process is
  Windows' own; on Linux the process with a /proc/<pid>/fd link to the
  row's socket inode, on macOS the one libproc (PROC_PIDFDSOCKETINFO) gives
  a socket of the row's addresses — of the processes this one may look
  into, which are its user's (every one to root).

### Where a request's time went

A request given an `HttpRequestTimer` (`HttpRequest.timer`) has its moments
noted there by the `HttpClientHandler` that sends it, over HTTP/1.1, HTTP/2
and HTTP/3: `HttpTimings`' name resolved, connected, TLS over, sent, and the
answer's first byte, each counted from when the handler was given the
request, on the handler's clock. It is told to a thing the request carries,
not put on the response, so that a request that failed or was canceled
says how far it got.

- **None is where there was no such step**: no name for a numeric address,
  no TLS over cleartext, neither nor a connection on one kept from before
  or opened by another request, which `isConnectionReused` says. QUIC's
  handshake is TLS's, so over HTTP/3 `connected` and `secured` are one
  moment. Through a proxy the name and the connection are the proxy's.
- **The last exchange is the one shown.** After a redirect, or a request
  sent again on another connection, `began` is the time all before took,
  and the others are of the exchange the response answers. A handler in
  front that sends again (`RetryHandler`) begins anew, its waits not
  counted; of several sent at once with one timer (a hedge), the last
  answered is shown.
- **It costs who does not ask nothing**: no clock is read and nothing is
  allocated. It is not made of what the library's telemetry records: the
  "DNS lookup" and "socket connect" spans and
  `http.client.request.duration` are of a lookup, a connection attempt and
  a whole request each, only where something listens, and on the system's
  monotonic clock, not the handler's.

**Credentials are not in a debug text** (#6467): a value is `***` in that of
a field that holds them (`Authorization`, `Proxy-Authorization`, `Cookie`,
`Set-Cookie`: the list that HPACK and QPACK keep out of their tables, and the
logging of either end out of its records), and so in that of the
`HttpHeaders`, the request or the response it is in; in a `Cookie`'s; and in
an `AuthenticationHeader`'s, for its token68 and each parameter but those a
challenge says of itself (`realm`, `algorithm`, `error`). The values, and an
`AuthenticationHeader`'s own text, are what is sent.

So are the fields that `secretHeaders` names, whatever their case, in the
debug text of what names them: an `HttpRequest`, a `WebSocketOptions`, an
`HttpClientOptions` or an `HttpClient` (#6479).

A URL has one rule (#6478, #6516): `***` stands for all before the host's
`@`, a user with no password too, as that is where some services take a
token, and for the value of every parameter of its query and of its fragment.
It is every parameter's, and not those of names that say a secret, as no list
has them all (`sig`, `code`, `X-Amz-Signature`). The scheme, the host, the
port, the path and the parameters' names stay, which is what an error is read
for. So `https://t0ken@example.com:8443/a?page=2&key=x` is
`https://***@example.com:8443/a?page=***&key=***`. `url.redacted` is that
text, and `Url.redact(text)` that of a text which may be no URL, or of a
request's target.

It is a `Url`'s debug text (`"\(url:?)"`, and that of what it is in, as a
request, a proxy or a list of URLs), a `UrlError`'s text, and what the
messages of the library that name a URL have; and that of the target of an
`HttpServerRequest`, an `Http1RequestHead` or an `OpenApiRequest`, of the
query of a `RequestResource`, of the `Location`, `Content-Location` and
`Referer` of an `HttpHeaders`, and of where a `CreatedResult`, an
`ActionResult` or `AuthenticationProperties` leads. `url.href`, and
`"\(url)"`, are the whole address, and what is sent has not changed.

Shown on purpose: a path, whatever is in it (a webhook's address is a secret,
and has no more to tell it by), a parameter that is only a name, a fragment
with no parameters, the address of a `mailto`, and a `QueryItem`, which a
program has taken out of its URL. The logs of requests
(`HttpLoggingHandler`, `HttpLoggingMiddleware`, `RequestLoggingMiddleware`)
have no query, not its names either, and the spans of requests `*` for it;
`logQuery` and `recordsUrlQuery`, which are off, put it there whole.
`DeveloperExceptionPageMiddleware` answers with the query to who sent it. A
program that is started, and what `Process.open` opens, are named whole in a
`ProcessError`.

What holds credentials of its own hides them by the same rule (#6487):
`BearerTokenHandler`, `BasicAuthHandler`, `DigestAuthHandler` and an
`AccessToken`; the sinks of Sable.Logging.Http, in whose text the password of
their address, a key or a token, and the value of every field given for that
server are `***`; and `OtlpExporter`, `OpenTelemetryOptions`,
`OtlpSignalOptions` and `JaegerRemoteSampler` likewise.

The rest of the library follows (#6497): `***` stands for the password of
`ZipOptions`, the metadata of `GrpcCallOptions`, the client's secret of
`OpenIdConnectOptions`, an `AntiforgeryTokenSet`'s token, a `Session`'s
identifier (and it names its values without them), the signature of a
`JsonWebToken`, QUIC's stateless reset tokens, and the password and the
variables of a `Command`; a `SentCode` says `<hidden>`, as Sable.Security
does; and `ConfigurationValues` and `CommandLineConfigurationProvider` say
`[redacted]`, as `Configuration.debugView` does. A key is a `SymmetricKey` or
a private key, which say their size alone; a field that holds a secret as a
text or as bytes has a debug text of its type's own.

### Typed fields, and what networking leaves out

`Sable.Net.Http` reads and writes the fields whose values have a grammar
of their own as values of a type, each `Parsable` and `Formattable`, and
`HttpHeaders` has them as properties (none for a field missing or not of
its type, a field set to none removed): `MediaType` (`mediaType`, and
`accept`'s ranges, weighed and matched as RFC 9110 §12.5.1 has it),
`CacheControl` (RFC 9111 §5.2, RFC 8246, RFC 5861), `EntityTag` and
`EntityTagCondition` (`eTag`, `ifMatch`, `ifNoneMatch`), `HttpRange`,
`ByteRange` and `ContentRange` (`range`, `contentRange`),
`ContentDisposition` (RFC 6266 and RFC 7578, `filename*` of RFC 8187),
`AuthenticationHeader` (`authorization`, and `wwwAuthenticate`'s
challenges, a comma between two parameters told from one before another
scheme), `RetryAfter`, and `HttpDate` (IMF-fixdate, and RFC 850's and
asctime's read). They share one lexer of tokens, quoted strings and
parameters (`HeaderParameter`). Sable.Web's negotiation, static files,
downloads and multipart forms, the server's `Date`, Basic and Bearer
credentials and Sable.Resilience's `Retry-After` are read and written
through them; no module parses these fields by itself.

`DigestAuthHandler` answers a Digest challenge (RFC 7616): SHA-256 before
MD5, each with or without `-sess`, `userhash`, `username*` for a user that
is not ASCII, the nonce kept and counted for later requests and answered
again when it is stale. A request of HTTP/1.1 that has
`Expect: 100-continue` and a body sends its head alone and the body once
`100 Continue` comes or `expect100ContinueTimeout` (a second) has passed;
a final status first is the answer, the body not sent and the connection
not kept. Both ends of a TLS connection export keying material
(`exportKeyingMaterial`: RFC 8446 §7.5, RFC 5705 for TLS 1.2), the same
bytes as OpenSSL's; `Dns.hostName(of:)` is reverse DNS. An end of TLS 1.3
renews its key by itself once it has sealed `maxRecordsPerKey` records
(2^24, within the 2^24.5 RFC 8446 §5.5 lets AES-GCM), and when the program
calls `updateKeys`, which may ask the other end to renew its own.

What a client keeps to itself, whatever a server or the environment says:
a redirect does not leave TLS (from https or wss to http it is not
followed); `HTTP_PROXY` is not read in a CGI program, which has
`GATEWAY_INTERFACE` or `REQUEST_METHOD` set, as a request's `Proxy` field
would name it there ("httpoxy"; on Windows, where names have no case,
`http_proxy` neither); a `CookieJar` keeps a cookie named `__Secure-…` or
`__Host-…` only where it is set as the name promises (RFC 6265bis), and none
for a public suffix, its final dot written or not; the debug text of an
`HttpProxy` has `***` for its password, and a logged `Location` no user or
password, however its authority is written (`https:\\user:password@host` too).

What #604 asked for that is not here, and why:

- **The system's proxy settings** on Windows and macOS. A program takes
  `http_proxy`, `https_proxy`, `all_proxy` and `no_proxy`, or an
  `HttpProxy` it is given. The systems' own settings are mostly a proxy
  auto-config script (WPAD, a `.pac` URL), which is JavaScript: running
  one needs an engine the library does not have, and taking the static
  settings alone would route the same machine's requests one way here
  and another in the browser. Not yet.
- **`Expect: 100-continue` over HTTP/2 and HTTP/3.** The body is sent at
  once, as RFC 9110 lets a client: a stream refused early is reset, and
  costs no connection.
- **Digest's SHA-512/256 and `auth-int`.** Sable.Crypto has no SHA-512/256
  (SHA-512 of other initial values), and `auth-int` hashes the whole body
  before it is sent, which a streamed body cannot have; a challenge of
  either alone is given back as the 401 it is. Few servers offer them
  without SHA-256 or MD5 beside.
- **OCSP stapling.** A TLS client does not ask for a stapled response, nor
  does a server send one. What checks one is there (`OcspResponse`, X.509,
  below), and a server has one fetched by `RevocationChecker`. Not yet.
- **A datagram's destination and interface** (`IP_PKTINFO`, .NET's
  `ReceiveMessageFrom`) and sending from a chosen source address. It is
  recvmsg's and sendmsg's control data on each system (`IP_PKTINFO` and
  `IPV6_PKTINFO` on Linux, `IP_RECVDSTADDR` on macOS, WSARecvMsg and
  WSASendMsg on Windows) through the receive and send paths that ECN and
  GSO already take, and a server bound to a wildcard address meanwhile
  binds a socket to each of its addresses instead. Not yet.
- **A lookup that stops when canceled.** The system's resolver cannot
  be told to stop: `getaddrinfo` runs on a thread of the runtime's, and a
  task that is canceled or out of time returns at once, the thread left
  to end by itself (32 at most). Stopping one needs each system's own
  asynchronous resolver (glibc's `getaddrinfo_a`, which musl has not;
  `GetAddrInfoExW` and `GetAddrInfoExCancel` on Windows;
  `DNSServiceGetAddrInfo` on macOS), three paths for what the caller
  already does not wait for. Not yet.
- **An interface's gateways, DNS servers and statistics.** They are each
  system's routing table and resolver configuration (a netlink route dump
  and resolv.conf on Linux, the routing sysctl and SystemConfiguration on
  macOS, `GetAdaptersAddresses` on Windows), and the DNS servers of
  systemd-resolved, macOS and Windows are per interface while resolv.conf's
  are not: `NetworkStatistics` has the machine's TCP and UDP counters, and
  no interface's. Not yet.

### HTTP client factory

`HttpClientFactory` (Sable.Net.Http) is .NET's `IHttpClientFactory`:
clients by name, each configured once (`configure(name) { options in … }`:
base address, default fields, timeout, the steps of its handlers, its
primary handler and `handlerLifetime`), and made cheaply where needed
(`client(name)`).

- **Steps.** `HttpHandlerLayer`s, outermost first, each made of the handler
  after it, as a `DelegatingHandler` is given its inner one:
  `BearerTokenHandler` (an `AccessTokenSource`; asked again with the token
  a 401 refused, and the request sent once more where its body can be;
  `RefreshingTokenSource` keeps a token until a little before it expires,
  with one fetch at a time for all who wait, and `clientCredentials`
  fetches one by OAuth's client credentials grant), `BasicAuthHandler`, `HttpLoggingHandler` (`addLogging`: the
  server's `HttpLoggingOptions`, so fields not listed and credentials are
  "[Redacted]", no query), `TracingHandler` (`traceparent` of
  `Tracing.currentContext`), `HeaderPropagationHandler` (the fields
  Sable.Web's `HeaderPropagationMiddleware` bound), and Sable.Resilience's
  `addResilience`/`addStandardResilience`, whose pipeline (and circuit
  breaker) is made once and outlives the handlers. Decompression and the
  redirect policy are `HttpClientHandler`'s own options
  (`primaryHandler { HttpClientHandler(options: …) }`).
- **Rotation.** A name's handlers are shared by its clients for
  `handlerLifetime` (two minutes), then made again, so a name resolved
  anew reaches a changed address; those let go are kept while a request is
  under way through them and then dropped, an `HttpClientHandler`'s
  connections closed, each once no response is read from it any more.
  The lifetime is on the factory's clock.
- **Containers.** It needs none. Sable.Hosting's `addHttpClient(name) { … }`
  registers the container's factory and a keyed `HttpClient`, the body
  applied first and then the configuration's `HttpClients:<name>`
  (`BaseAddress`, `Timeout`, `HandlerLifetime` — "100s", "none" —,
  `MaxResponseContentBufferSize`, `DefaultHeaders:<field>`,
  `SecretHeaders:<n>`; a value that is not one stops the factory being made); `addTypedClient(T.self,
  named:) { client, scope in … }` a typed client; `addHttpClientFactory(clock:)`
  its clock.
- **Tests.** `FakeHttpHandler` as the primary handler, matching requests
  by method and URL or by any test (`respond(when:)`).
- **Not here**: a hook into `HttpClientHandler`'s name resolution (a
  handler made again resolves names again, which is what rotation is
  for), and pipelines registered by key.

### Hosting

`Sable.Hosting` is .NET's generic host over what the library has, with
swift-service-lifecycle's ordering: `ApplicationBuilder` (`services`,
`configuration`, `logging`, `environment`, `options`) builds a `Host`, whose
`run` lasts as long as the program does.

- **Services.** `services` is the list of services to run, each made as the
  host is built: by a typed closure from a `HostContext`, or, for a type
  that is `@injectable`, by the builder's `container`
  (`Sable.DependencyInjection`, below), which has the host's environment,
  configuration, logging, lifetime and clock too, a `Logger` of the logging's,
  and `Logger.Of<T>` for every T, made with that one. The host disposes the
  container once its services have stopped, `build` if a service's closure
  throws, and `Host.disposeAsync` where the host is not run after all.
  Between `build` and `run` a program resolves from `Host.container`.
- **Seams.** `configuration` is a `ConfigurationBuilder` (below), loaded as
  the host is built, with .NET's sources: `appsettings.toml` and
  `appsettings.<environment>.toml` if they are there, the environment's
  variables, and the arguments the builder is given. Relative paths of files
  start from the environment's `contentRoot`: the current directory, or in a
  Windows service, whose current directory is System32, the program's own.
  `logging` is the
  settings (`HostLogging`) each part makes its own `Logger` from (a Logger
  is Sendable, so one may also be shared): its filters and sinks, its
  filters set from configuration's `Logging` section as the host is built,
  and the `LoggerFactory` it registers. All the host
  knows of time is a `HostClock`, which holds any `Clock` of `UtcDateTime`
  (#61) — a test's `TestClock` — and is the system's otherwise, with a
  sleep that a clock set back does not lengthen. Only a cron job waits for a
  date; the timeouts, an interval's job, `HostContext.sleep(for:)`, the
  watchdog and the health checks' period go by the time that passes
  (`HostClock.monotonic`), which for a clock of the program's own is that
  clock's unless it is given another.
- **Starting and stopping.** A service's `start` is awaited before the next
  service's begins, and its `run` is started as it ends. Stopping goes the
  other way: the last service's token is canceled, its `run` waited for,
  its `stop` run, and only then the one before told. Its token is a request;
  its task is canceled only when the timeout runs out, so that work under
  way may finish, its waits and sleeps with it (`HostContext.sleep` is one
  the token ends).
- **The timeout.** A child task cannot be let go: its parent waits for it
  (§6.7). So each step of a service is a detached task whose end is a
  promise the host waits for, and which the deadline completes in its
  place; on every other path the host waits for them all, as a group would.
  Past the deadline each service left is told at once, and its `stop` begun
  as its `run` has ended, with a canceled token, as .NET calls every
  `StopAsync`; the host waits for neither, and names the service as late.
  The container's disposal and the handlers of `onStopped`, which write out
  a log's last lines, are such steps too: each has what is left of the
  timeout, or `cleanupTimeout` where the services left less.
  A service given up on runs on, and a program's end waits for its tasks:
  `runToExit` ends the process all the same, and is how a daemon's main
  ends.
- **Health checks.** A check is waited for in the same way, each time a
  report is made (`Attempts`): until it ends, its timeout passes or the
  report's own task is canceled, then canceled and left. One left that goes
  on is not run again beside itself, but waited for by the next report,
  within the same timeout. A host's reports and each of its publishers
  (`addHealthChecks`) are given up on the same way: as the host stops, or
  past `HealthCheckPublishing.timeout`, which is logged; the checks that
  had not ended are then told of as failed.
- **Signals.** SIGTERM and SIGINT stop the host, SIGHUP reloads it (or stops
  it, by option; on Windows, where it is the console closing, always). A
  SIGINT while stopping ends the program with status 130 — by the process's
  exit, since what it would otherwise wait for is what is stuck.
- **Failure.** A service whose `run` throws stops the host, which then
  throws it, or is logged and left (`ServiceFailurePolicy`); one that
  returns has ended, and stops nothing.
- **Cron.** Five fields, as Vixie cron reads them, and Vixie's rule where
  clocks change: a job whose minute and hour are both fixed runs once a
  day, as soon as a gap that skipped it is over and the first time in a
  fold; any other follows the clock as it goes. It is computed from the
  zone's transitions, between which local time and elapsed time go together,
  not by trying times. `CronExpression.previous(before:in:)` and
  `matches(_:in:)` are answered from the same times, and two expressions are
  equal, and hash the same, where they match the same. Missed times are not
  made up for. A clock set back
  by up to an hour loses a job no run and gives it none twice: it waits for
  the same time again; one set back further starts it anew. A run that falls due during another is
  skipped, queued or run beside it (`OverlapPolicy`). A job's closure is given
  the `HostContext`, as a worker's is, and a run that needs scoped services
  has a scope of its own by `context.container.withAsyncScope`.
- **Service managers.** `Systemd.notify` sends a datagram to NOTIFY_SOCKET
  (`process_notify`; a path, or an abstract name on Linux; not vsock), and
  `useSystemd` sends READY, RELOADING, STOPPING and the watchdog's. A reload
  is told of only while the host runs: one as it starts or stops reloads,
  and says neither RELOADING nor READY. launchd
  needs nothing but the foreground and SIGTERM. `useWindowsService` has
  the runtime (`process_service`), as the host is built, start the Service
  Control Manager's
  dispatcher on a thread of its own, which it keeps for the service's life,
  and wait until the manager has called the service's main or said that the
  program is not a service; the host then reports running, stop-pending and
  stopped, with an error (`ERROR_SERVICE_SPECIFIC_ERROR`, 1) where it
  failed, and a stop or shutdown control is raised as SIGTERM, which the
  host hears as it hears a console's. There are no services but on Windows:
  elsewhere, WASI with it, the call says so and the host does nothing. Only
  the path of a program the manager did not start is tested; a service's
  own needs an installed service, which CI does not have.

### The web server

`Sable.Web.Server` is Kestrel over what the library has: `Sable.Net`'s
sockets, `Sable.Net.Tls`'s server, and the HTTP client's codecs (`Http1`,
`Http1Reader`, `Http2Frame`, `Http2FrameReader`, HPACK), which it shares
rather than repeats. `Sable.Web` is ASP.NET Core's minimal APIs over it.

- **Connections.** Each listener is accepted from by a task, and each
  connection served by one: TLS's handshake first if its endpoint has
  certificates, then HTTP/2 if ALPN chose `h2`, or, over cleartext, if
  the client opens with HTTP/2's preface (read and given back), else
  HTTP/1.1. A connection past `maxConcurrentConnections` is closed as it
  is accepted. An accept that fails is tried again after 5 ms, then twice
  as long each time, to a second. TLS's certificates are read as each connection is made, so
  `ServerCertificates.reload` reaches new ones; a client that names a
  server (SNI) is sent the first of `TlsServerOptions.namedCertificates`
  that has the name.
- **HTTP/1.1.** A request at a time, read by `Http1Reader`, so that
  pipelined requests wait in its buffer and are answered in order. The
  body comes as the handler reads it, within `maxRequestBodySize` (413),
  with `100 Continue` written before its first read when the client waits
  for one; what the handler leaves unread is read past before the next
  request. A response of no known length is chunked (with its body's
  trailers), or ends the connection for HTTP/1.0. Heads past their limits
  are 431; `Host` missing, doubled or no host, a `Transfer-Encoding` beside a
  `Content-Length`, a target of no form RFC 9112 has, a folded field or a
  byte of no field are 400; a coding other than chunked 501; another
  `Expect` 417. An upgrade (`request.upgrade`) hands the connection to
  what the handler gives, which writes its own 101 (`WebSocket.accept`).
  A body of no known length is written a read at a time, as it comes, so
  that server-sent events are sent as they happen.
- **`Expect`.** `100 Continue` is sent before the first read of the body of
  a request that says `100-continue`, over every version, unless its
  response has begun; one that expects something else is 417.
- **Heads too large.** One past `maxRequestHeadSize` or
  `maxRequestHeaderCount` is 431 over every version. Over HTTP/2 and
  HTTP/3 the other requests go on, HPACK's table kept in step; a header
  block of HTTP/2 of more than twice the size ends the connection.
- **HTTP/2.** A task reads every frame and keeps the streams' states; each
  request is answered by a task of its own, its frames written under a
  lock with HPACK's table. Flow control both ways: what is sent waits for
  the client's windows, what is received is credited back as the handler
  reads it. What waits to be read is bounded by the window however it was cut
  into frames: past 1024 frames of a stream, one of less than 1 KiB is put
  behind the one before it, 16 KiB at most, here and in the client. Faults are answered as RFC 9113 §5.4 says — a stream's by
  RST_STREAM, the connection's by GOAWAY — for what h2spec sends: frames
  of the wrong size or stream, idle and closed streams, header blocks
  broken off, malformed requests (§8.3), windows past 2^31-1. Streams past
  `maxConcurrentStreams` are refused, and so are those past it and
  `maxRapidResets` together of handlers still running; a client that resets
  more than `maxRapidResets` streams before their responses
  (CVE-2023-44487), or has the server reset them by faults of its own
  (CVE-2025-8671), or sends `maxControlFrameFlood` frames that carry
  nothing in a row, besides those that answer the DATA it was sent and those
  that come slowly, is told ENHANCE_YOUR_CALM. What was sent on a stream
  refused is dropped, and its window given back. Over HTTP/3 a request is
  rejected while more than `maxRapidResets` handlers run of requests given
  up. SETTINGS_ENABLE_CONNECT_PROTOCOL is sent, and an extended CONNECT (RFC 8441: `:protocol`, with a scheme and a path) is a
  request whose `connectProtocol` says what it asks for; its stream's bytes
  are no body of a size, so neither the body's limit nor its rate applies.
  A body of no known length is sent a DATA frame as each read comes, and
  END_STREAM after it; one of a length, its last chunk with END_STREAM.
- **Hosts.** A request's `authority` is one host, with a port or without
  (RFC 3986 §3.2.2: no user, no zone, nothing of a path), over any
  version: `Host`, `:authority`, or an absolute target's own, before what
  `Host` says (RFC 9112 §3.2.2; `headers["Host"]` is then it too). A
  request of none, of two, of `:authority` and `host` that differ or of
  what is no host is 400 over HTTP/1.1, and its stream reset over HTTP/2
  and HTTP/3. It is empty only where an HTTP/1.1 `Host` is, or HTTP/1.0
  has none. A CONNECT names a port. Which hosts are the application's is
  `HostFilteringMiddleware`'s to say.
- **Schemes.** A request's `scheme` is its connection's, "https" over TLS
  and QUIC, else "http". One whose `:scheme` says another is malformed, and
  its stream reset, unless `HttpServerOptions.allowsOtherSchemes`, for a
  proxy that ends TLS and passes its client's on: `scheme` is then still
  the connection's, until `ForwardedHeadersMiddleware` reads what a known
  proxy says.
- **Paths.** A request's `path` has no dot segments, over any version:
  "." and ".." are removed as RFC 3986 §5.2.4 says, written plainly or as
  "%2E", before the request is routed, as ASP.NET Core's servers do; a
  request is not refused for them, and `target` keeps what was sent. A
  route's value, a catch-all's too, so has none; an encoded separator stays
  encoded in it ("..%2Fx"). A plain `\` in a path is refused, 400 over
  HTTP/1.1 and the stream reset over HTTP/2 and HTTP/3: no URI has one
  (RFC 3986), and WHATWG's URLs read it as '/', so that a proxy and the
  server could take the request for different ones. An escaped one, "%5C",
  is data of its segment, separates none, and stays escaped in a route's
  value. So a `:path` too is an absolute path, or "*" of OPTIONS
  (RFC 9113 §8.3.1), without a space or a control character. Static files
  serve no name with a separator, a ':' (a drive, a stream of a file) or a
  control character in it, nor one Windows takes for a device or another
  file ("NUL.txt", "a.txt."), on every system.
- **Time.** All the server knows of time is the clock it is given (a test's
  `TestClock`). A heartbeat each second of it closes connections past their
  deadline — a keep-alive's wait, a head's coming, a TLS handshake — and
  keeps the `Date` field. A head has its time (`requestHeadersTimeout`)
  over every version, whatever other requests the connection has: one of
  HTTP/2, whose frames nothing may come among, closes the connection, and
  one of HTTP/3 has its stream reset. It also finds the clients that are too slow: a
  body that comes slower than `minRequestBodyDataRate`, a response taken
  slower than `minResponseDataRate`, each once its grace has passed. Only
  the time a read or a write waits for the client counts, so neither a
  handler's own work nor a stream of events with none to send does. Over
  HTTP/1.1 such a connection is closed; over HTTP/2 and HTTP/3 the stream is
  reset (`ENHANCE_YOUR_CALM`, `H3_EXCESSIVE_LOAD`) and the others go on, but
  a client that takes nothing at all of an HTTP/2 connection has it closed.
  A handler sets another rate, or none, for its own request
  (`minBodyDataRate`, `minResponseDataRate`).
- **Closing over TLS.** A connection closed in order — after
  `Connection: close`, as it is idle too long, at shutdown — sends TLS's
  close_notify first, so that a client reading to the end finds it. It is
  sent only if the socket takes it at once: a client that does not read
  holds nothing. A connection closed in the middle of a response sends
  none, so that what was cut short does not look whole.
- **Closing on a client that still sends.** A socket closed with bytes
  unread is reset, and the client may lose the response it has not read yet:
  the 413 of a body past its limit, or the last one as the server stops.
  Where the client may still be sending, the server ends its own side only,
  over HTTP/1.1 and HTTP/2 alike, reads past what comes until the client
  closes, and closes then: after 5 s without a byte, or 30 s or 64 MiB in
  all, at the latest.
- **A client that goes.** `request.aborted` is canceled as an HTTP/2 or
  HTTP/3 stream is reset or its connection ends. Over HTTP/1.1 nothing reads
  the connection while a handler works on a request it has read, so the
  heartbeat has a task do so for one that is still not answered; what comes
  is kept for the requests that follow, up to 64 KiB. TCP does not tell a
  client that has closed from one that has ended only its own side: both
  cancel `aborted`, and the response is written either way.
- **Shutdown.** As its host stops, the server stops listening, closes idle
  connections, lets those answering a request finish it (HTTP/1.1 with
  `Connection: close`, HTTP/2 after GOAWAY), and closes what is left once
  `shutdownTimeout` has passed, the tasks of its handlers canceled. A
  handler has a second more to end; one that does not is waited for no
  longer. The server removes the file of a Unix socket it made.
- **HTTP/3.** A protocol is a way of reading requests off a connection and
  writing their responses; each hands its requests to
  `HttpServer.respond(to:)`. HTTP/3 reads them off QUIC's streams
  (Sable.Net.Quic), a request a bidirectional stream, with the client's
  codecs (Http3Frame, QPACK with the static table alone: the server offers its
  clients no dynamic table, and uses none of theirs). An endpoint of HTTP/3
  needs certificates, and listens on the UDP port of its TCP one, which its
  TCP connections offer by `Alt-Svc`. As the server stops, GOAWAY refuses
  later requests, and QUIC's listener new clients
  (`QuicListener.stopAccepting`); it is closed last, as its connections share
  its socket.
- **Files and descriptors.** A body of a file (`HttpBody(file:)`,
  `HttpBody.file(path)`) goes by `TcpStream.sendFile` over plain TCP:
  sendfile on Linux and macOS, the bytes read and written where the system
  has none (Windows, WASI) and over TLS, HTTP/2 and HTTP/3. An endpoint of a
  descriptor (`ServerEndpoint(descriptor:)`, `systemdSockets()` from
  `LISTEN_FDS`, or those of a name from `LISTEN_FDNAMES`) adopts a listening
  socket systemd opened, TCP's or a Unix one (`TcpListener.adopting`,
  `UnixListener.adopting`; `UdpSocket`, `UnixDatagramSocket`,
  `TcpStream` and `UnixStream` have the same for a service's own). Each leaves a socket of another kind open; Windows
  and WASI hand none down so.
- **Conformance.** h2spec and HTTP/1.1 suites are programs of their own that
  are not run here; the tests send their cases frame by frame and byte by
  byte. `benchmarks/library/web-server` is TechEmpower's plaintext and JSON
  against Kestrel, `web-server-http2` small and larger responses of many
  streams. What a connection of HTTP/2 sends while it writes goes in its next
  write, and a small response, its trailer fields with it, in one.
- **Applications.** A request is routed first, so that middleware sees its
  endpoint (`context.endpoint`), then goes through the middleware in the
  order they were added, each calling `next`; the last runs the endpoint —
  its groups' filters, its own, its handler — or answers 404, or 405 with
  `Allow`. Routes are a trie: a literal before a constrained parameter,
  that before a free one, a catch-all last, going back when a branch leads
  nowhere; two routes that match the same requests are an error when the
  application starts. A handler's parameters are bound by their types:
  each overload of `get`, `post`, … reads its parameters with their
  `FromRequest` before calling it, which is decided as the program is
  compiled, as axum's extractors are, and its result is a `WebResult`. A
  binding that fails is a 400 (415 for a body of another type) of
  `ProblemDetails`, one of rules broken a 400 that names the fields by the
  JSON's keys, a body past its limit a 413:
  the endpoint answers them, so that every middleware sees a response, logs
  its status and answers no 500 for it; a handler that throws, or a rule that
  could not ask what it had to, a 500 that
  says nothing of why:
  the error is logged at `Error` under "Sable.Web" and is the request's
  span's "exception", its type `error.type`; what a WebSocket's handler or an
  event stream's sequence throws later is logged so too. The server's own
  log is `HttpServerOptions.logger`, "Sable.Web.Server" of the host's in a
  `WebApplication`: a handler that threw, a response cut off as its body's
  stream threw (in the request's trace), a connection not accepted
  (`Warning`), a TLS handshake that failed (`Debug`).
  Each request has a scope of the application's services, which lives until
  its response is over: a body that is a file or a stream read to its end or
  given up, a WebSocket's handler returned.
- **OpenAPI.** `app.mapOpenApi("/openapi.json", options)` serves an OpenAPI
  3.1 document of the application's endpoints, and `openApiDocument(options)`
  gives it as a `JsonValue`; `mapApiExplorer("/docs")` serves a page that
  shows the document and sends requests to it. An endpoint is described by its
  types as it is mapped: what its parameters read of the request
  (`FromRequest.describeRequest`), what its result answers
  (`WebResult.describeResponses`), and its route's constraints. It adds what
  they cannot say by `withSummary`, `withDescription`, `withTags`,
  `withSecurity`, `accepts`, `produces`, `producesProblem` and, for anything
  else, `withOpenApi`, or leaves itself out by `excludeFromDescription`. An
  operation of a versioned action has the parameter its version is read from,
  and `OpenApiOptions.apiVersion` makes the document of one version
  (`app.mapOpenApi("/v2.json", options)`). A
  request costs nothing for it: a description is run only as a document is
  made. The other way, `@openApiClient` (docs/08) writes a typed client from
  a document as the program is compiled. `examples/11-openapi.sb` has both
  ends.
- **Tests.** A `TestServer` is an `HttpHandler`: `HttpClient` sends through
  it, and each request goes to the application's pipeline as the server's
  would, with no socket, its fields (Host, the body's length and type) as
  a client would send them. `TestApplication.build` makes the application
  as the program's own `configure` and `routes` do, with the test's
  configuration over the program's and its changes to the services made
  last (ASP.NET Core's `WebApplicationFactory`); its client keeps cookies,
  its WebSockets run over pipes. `start()` runs its hosted services without
  its server, `listen()` runs both, on a port of loopback, and `stop()` waits
  until all of it has ended and throws what went wrong. A test's user is a `Principal` it makes
  (`Principal.authenticated("ada", roles: ["admin"])`), given to requests by a
  middleware or a scheme of the test's.
- **Route templates.** A segment is text, a parameter (`{id:int}`), or both
  (`{name}.{ext}`, `v{version:int}`), tried in that order but for the
  parameter alone, which comes after both. A segment of both is divided one
  way: each text is taken where it is last in the value, so that "a.tar.gz"
  is "a.tar" and "gz", and a URL is made only of values that are read back.
  Constraints are ASP.NET Core's, with differences: `regex(...)` tells case
  apart and needs no escaped braces, and is matched without going back, as
  the value is the client's; `datetime` is RFC 3339's alone, OpenAPI's
  `date-time`. `app.addRouteConstraint("sku") { value in ... }` adds one of
  the application's own, for the routes added after it.
- **Controllers.** ASP.NET Core MVC's, found as the program is compiled
  rather than by reflection: `@controller("api/[controller]")` on a class
  makes it a `Controller` whose `actions()` are its methods with a verb's
  attribute (`@get("{id:int}", name: "order")`, `@post`, `@put`, `@patch`,
  `@delete`), and gives each module of controllers a `mapControllers()`;
  `mapActions` maps any list of them, a group's or another package's. Each
  action is an `Endpoint` as a handler is, so middleware, groups, endpoint
  filters (MVC's resource filters) and URLs see no difference. Its
  parameters are bound by their attributes (`@route`, `@query`, `@header`,
  `@body`, `@service`) or else their types — a `FromRequest` extracts
  itself, a `Parsable` is the route's value of its name or the query's, an
  array of such every item of the query of its name (its default, or none for
  an optional one, where there is none), any other the body (JSON, or XML where the action reads it) — and the
  controller is made for each request, its initializer given the request's
  services. What is `Validatable`, or an array or a dictionary of such, is
  validated (Sable.Validation), and an
  action of invalid arguments is answered 400 with the fields' messages
  unless it takes the `ValidationResult`. `ActionFilter`s — the
  application's (`ControllerOptions.filters`), the controller's, the
  action's (`@filter`) — have the stages of MVC's authorization, action,
  result and exception filters; `@authorize("policy")` is
  `requireAuthorization("policy")` of the action, the same policies of
  `AuthorizationOptions` held to by `AuthorizationMiddleware`, and
  `@allowAnonymous` is `allowAnonymous()`. The versions
  of one route and method are one endpoint, which middleware sees before the
  version is chosen: they say the same of it (`ControllerAction.metadata`,
  its name), or `mapActions` refuses them (`ControllerError`), while policies
  and `@allowAnonymous` are each version's own. The generator
  reads string literals alone: a constant or an interpolation, an `@authorize`
  that names nothing, an attribute where it says nothing, are errors, never
  left out.
  `ActionResult<T>` is a value or another result; a value is written in
  the one of the formats (`ResponseFormat`: JSON, XML) that the request's
  `Accept` gives the greatest weight (`Negotiation.best`), the first of those
  alike, or as `@produces` says, else 406; `@consumes` is 415. A
  `@produces` of a media type no format writes is an error of the build, and
  one a convention says of `mapActions` (`ControllerError.UnknownFormat`);
  so is a `@consumes` of a type the action does not read (a value is read of
  JSON and XML, a `JsonBody` of JSON, a `FormData` of a form's two types, and
  a `Body` of any; `ControllerAction.reads`, `UnreadBody`), of a controller's
  `consumes:` where the action reads none of them, and options without a
  format are `NoFormats`.
  Asp.Versioning's API versions: a controller's `versions:` and an
  action's `@apiVersion`; the actions of one route and methods are one
  endpoint, whatever each names the route's parameters, which answers by the version the request asks for in its query,
  a header, its route or a media type's parameter (`ApiVersioning`,
  `ApiVersionReader`), 400 where it asks for two, and says
  `api-supported-versions`; those a `deprecated:` of either attribute names
  (`ControllerAction.deprecatedVersions`) are answered too, and said in
  `api-deprecated-versions`.
  `ControllerConvention`s change actions before they are mapped. The
  `web-controllers` benchmark holds a controller's action to the minimal
  handler of the same route.
- **WebSockets.** `app.webSocket("/chat") { (socket: WebSocket, context:
  RequestContext) in … }` takes GET's upgrade (HTTP/1.1) and the extended
  CONNECT (HTTP/2) at the pattern, and gives the handler the client's own
  type, `WebSocket`, which is Sendable: one task reads its `messages` while
  others send. `WebSocketOptions` is the client's and the server's: the
  subprotocols (the first the client offers that the server has), whether
  permessage-deflate is agreed, the largest message (1009 past it), the
  fragment size, the keep-alive's interval and timeout (pings on the
  application's clock, a client's from `WebSocket.connect` on until it is
  closed or let go of; 1001 once nothing comes), and the origins taken
  (403 otherwise). Any other request is 426 (400 over HTTP/2). Once the
  handler returns the WebSocket is closed, 1011 if it threw.
  A message too long to hold is sent from a reader (`send(from:)`) and read
  as it comes (`receiveStream`); `finishSending` closes this end alone,
  `abort` ends the connection at once, and `responseHeaders`, or the
  headers of the `HttpError.Status` thrown, are the handshake's answer.
  `context.acceptWebSocket` is the same from any handler or middleware.
  `tools/conformance/websocket` is the server the Autobahn testsuite's
  fuzzingclient is pointed at, and the reader of its report; the suite is a
  program, not run here.
- **Server-sent events.** `TypedResults.serverSentEvents(events)` answers
  with a text/event-stream of an AsyncSequence of `ServerSentEvent`s, each
  written as it comes (`Cache-Control: no-cache`), a retry first if one is
  given, and a comment each time no event came for `keepAliveInterval`,
  which keeps a quiet stream open through proxies; a client that
  reconnects sends `Last-Event-ID`
  (`context.lastEventId`) for the handler to go on after.
  `HttpBody.serverSentEvents()` is a client's reading of them.
- **gRPC.** `app.mapGrpcService(Greeter())` serves a type of the protocol
  `@protobuf(file: "greeter.proto", server: true)` generates, each method at
  "/package.Service/Method", over HTTP/2: a unary method returns its
  response, a stream's reads `GrpcRequests` and writes to a
  `GrpcResponseWriter`, from any task. The group its endpoints are in is
  returned: `app.mapGrpcService(Admin()).requireAuthorization()`, and
  `.method("Delete").requireAuthorization("owner")` for one of them.
  A `GrpcStatus` thrown is the call's status,
  its message the client's to read; any other error is `unknown`, of which
  the client is told no more unless `GrpcServiceOptions.detailedErrors`, and
  is logged under "Sable.Web.Grpc" with the call's trace, and noted by its
  span. A status says more with `GrpcStatus(code, message, packing:
  [ProtoAny(packing: detail)])`, each detail a message of `GrpcDetails`
  (`BadRequest`, `RetryInfo`, `ErrorInfo`…) or of the program's own, and the
  client asks for one by its type: `status.detail(GrpcDetails.BadRequest.self)`. A `GrpcServerInterceptor` runs around a call of any kind, seeing how
  it ended and what it threw, for which it may throw a status: of every
  service by `app.use(interceptor)`, of one by its
  `GrpcServiceOptions.interceptors`, within those.
  The deadline the client sends, or the client going away, cancels the
  method's task and the call's token (`context.cancellation`); a call the
  method makes is given what is left of the deadline,
  `GrpcCallOptions(timeout: context.timeRemaining)`. A method that runs on after that
  can still use its `GrpcContext`, which is its own: its `request`, the
  route and rates in it, the metadata and the services are there, but what
  it sets goes nowhere, a message it sends throws the call's status, and a
  read of the request's body throws. The call is answered once a read under
  way has seen its canceling, not once the method ends. The response's
  head is sent with the first message, or before it by
  `context.sendHeaders()`, as for a client that waits for it before it sends;
  or with the status alone if neither came (trailers-only). A request body of a stream has no minimum data rate
  (`HttpServerRequest.minBodyDataRate`), nor a longest length: each message
  is held to `GrpcServiceOptions.maxReceiveMessageSize`, in the place of
  the server's `maxRequestBodySize`. The client is Sable.Net.Grpc's,
  and the generated `<Service>Client` calls it. A call whose content type
  is `application/grpc-web` or `-web-text` is answered as gRPC-Web, its
  trailers the last frame of its body. `GrpcReflectionService([services])`
  describes the services it is given, and itself, to grpcurl and its
  like: '@protobuf' gives each generated service the descriptors of its
  `.proto` files (named from `root:`, as protoc's `--proto_path`).
  `GrpcHealthService` tells load balancers which services are up:
  `setStatus` and `removeStatus` change one, `statuses` lists them, and
  `shutDown()` has every one of them not serving, whatever is set after,
  until `resume()`. A host calls it as it is asked to stop, so that clients
  that watch go elsewhere while the server still answers:

  ```sable
  let health = GrpcHealthService()
  app.mapGrpcService(health)
  _ = host.lifetime.stopping.register { health.shutDown() }
  ```

### Middleware

`Sable.Web` has ASP.NET Core's standard middleware, each a `Middleware` to
`app.use`, each with its secure defaults written in its options' comment.
An endpoint or a group says what it wants of them by the same words
(`EndpointConventions`), and the inner one's stand: `requireCors` and
`disableCors`, `requireRateLimiting` and `disableRateLimiting`,
`withRequestTimeout` and `disableRequestTimeout`, `cacheOutput` and
`disableOutputCache`, `requireAntiforgery` and `disableAntiforgery`,
`requireAuthorization` and `allowAnonymous`; what describes an operation in the
OpenAPI document (`withSummary`, `produces` and the others) too. No policy may
be named "disabled". An endpoint that requires authorization, an
antiforgery token, a rate limit or a time limit and is reached without the
middleware that checks it is not run: it is answered 500, and the detail
names the middleware (`EndpointError.Unchecked`); one that allows anonymous
callers needs no `AuthorizationMiddleware`. A time limit in the metadata that
is no number of milliseconds, one or more, is an error of the routes, found as
the application starts (`RouteError.InvalidTimeout`). A middleware that reads the request otherwise hands
on another (`HttpServerRequest.replacing`, `context.request`); one of another
path or method is routed again, and what was checked before (authorization, an
antiforgery token, a rate limit, a time limit) is not checked for it, so that
what writes a path anew comes before the middleware that check.

| Middleware | ASP.NET Core | Secure defaults |
|---|---|---|
| `HostFilteringMiddleware` | `UseHostFiltering` | no host until named; no empty `Host`, nor one that is no host with a port or without, whatever is named; the refusal says nothing |
| `ForwardedHeadersMiddleware` | `UseForwardedHeaders` | `X-Forwarded-For`/`-Proto` believed from loopback alone, one proxy deep; `X-Forwarded-Host` off until hosts are named, `X-Forwarded-Prefix` until asked for; a scheme, host or prefix that is not valid passed over alone, the same proxy's address taken |
| `PathBaseMiddleware` | `UsePathBase` | takes a prefix ("/shop") off the path, which is then routed without it; `url(name:)`, redirects, sign-ins, cookies' paths and the OpenAPI document's server begin with it (`RequestContext.pathBase`), and it is always one '/' and its segments, so that no link is another host's |
| `HttpsRedirectionMiddleware`, `HstsMiddleware` | `UseHttpsRedirection`, `UseHsts` | 307 (keeps method and body, not remembered); HSTS 30 days, over HTTPS only, not subdomains, not preloaded, never for loopback |
| `CorsMiddleware` (`CorsPolicy`) | `UseCors` | no origin, simple methods and fields only (`Content-Type` is named to be allowed), no credentials; any origin with credentials refused (`CorsError`); `Vary: Origin`; a preflight held to the policy of the endpoint which answers the method it asks for |
| `StaticFileMiddleware` | `UseStaticFiles`, `UseDefaultFiles`, `UseDirectoryBrowser` | unknown media types, hidden names (".env", ".git"), Windows' short names ("PRIVAT~1") and paths out of the root are not served; no directory listing; `ETag`, `Last-Modified`, 304/412, one byte range (206/416), `.br`/`.gz` beside a file; a file on disk read as it is sent (`FileSystem.openFile`), and not opened where none of it is |
| `StaticAssets` | `MapStaticAssets` | content fingerprints (SHA-256, ten base-36 digits); fingerprinted URLs `immutable` for a year, plain ones `no-cache`, or as the options say; Brotli and gzip made once; the options are `StaticFileOptions`, each held to |
| `ResponseCompressionMiddleware` | `UseResponseCompression` | br, zstd, gzip; not over HTTPS (BREACH) until enabled; text types only; only bodies of known length, 256 B to 8 MB; a strong `ETag` made weak |
| `RequestDecompressionMiddleware` | `UseRequestDecompression` | held to the request's limit (else 30 MB) and to 100 times its coded length (413); unknown codings 415 |
| `RateLimitingMiddleware` (`RateLimiterOptions`, `RateLimitPartition`) | `UseRateLimiter` | 429 with `Retry-After`; a policy named but not there refuses (503) rather than runs unlimited; a client's address is its /64 where it is IPv6; a lease held while the request is answered, to the end of a body that is a file or a stream, and of a WebSocket's handler |
| `RequestTimeoutMiddleware` | `UseRequestTimeouts` | none by default; the handler's task and `context.cancellation` canceled as the time runs out, and 504 once it has stopped: one that watches neither is waited for |
| `OutputCacheMiddleware` | `UseOutputCache` | only what asks; GET/HEAD and 200 only; never with `Authorization`, a cookie or a principal, nor a response that sets one, is `private`/`no-store`, or has a `Vary` the policy does not vary by, whether the endpoint or a middleware inside set the field; what a middleware outside sets is not kept; a hit says its `Age`, and is a 304 to a request whose `If-None-Match` or `If-Modified-Since` it meets; requests for a page being made wait for it and are answered with it, or each make their own if it is not kept (`allowsLocking`); tags evicted together, and forgotten with their entries; 100 MB in all (`maximumSize`), the oldest going for the new |
| `HttpLoggingMiddleware` | `UseHttpLogging` | fields not listed logged as "[Redacted]", `Authorization`, `Cookie`, `Set-Cookie` always; no query, no bodies |
| `HeaderPropagationMiddleware` | `UseHeaderPropagation` | only the fields named go on to the clients a request calls (`HeaderPropagationHandler`) |
| `ExceptionHandlerMiddleware`, `DeveloperExceptionPageMiddleware`, `StatusCodePagesMiddleware` | `UseExceptionHandler`, `UseDeveloperExceptionPage`, `UseStatusCodePages` | a 500 that says nothing of the error, which is logged; `no-store`, without the `Cache-Control`, `ETag` and the like that the handler had set, but with its `Set-Cookie` and other fields; a request that is not valid is none, and stays 400, 413 or 415; the developer page (development only) hides `Authorization` and `Cookie`; empty errors get a problem's details |
| `AntiforgeryMiddleware` (`Antiforgery`) | `UseAntiforgery` | form posts (and `text/plain`, which a cross-site form can send) need the page's token: an `HttpOnly`, `SameSite=Strict` cookie's random token protected by a `DataProtector` with whose page it is, compared in constant time; another user's token, or one of before the sign-in, is refused |
| `SessionMiddleware` (`Session`) | `UseSession` | `HttpOnly`, `SameSite=Lax`, `Secure` over HTTPS; 20 idle minutes; an unknown identifier never taken up; `renew()` on sign-in; no cookie until something is set; saved when the handler throws too; any `DistributedCache` as the store |
| `mapHealthChecks` (Sable.Hosting's `HealthChecks` and `ClosureHealthCheck`, `DistributedCacheHealthCheck`) | `MapHealthChecks` | text of the status by default (the JSON report, `detailed`, says more than a stranger should know); 503 when unhealthy; `no-store`; each check within its timeout |

Time is a clock each is given (a test's `TestClock`). Not here: a
database's own health check (a `ClosureHealthCheck` runs a query of
`Sable.Data`, or its `ping`), `Forwarded` (RFC 7239, only the
`X-Forwarded-*` fields are read), multipart byte ranges, and output-cache
stores other than memory.

### Authentication and authorization

`Sable.Web` authenticates requests and authorizes endpoints as ASP.NET
Core does (#102), on Sable.Security's `Principal`, `Policy` and
`Authorizer`, Sable.Crypto.Jose's `JwtValidator`, `OpenIdConfiguration`
and `JsonWebKeySetCache`, and Sable.Crypto.DataProtection's `DataProtector`.

- **Schemes.** An `AuthenticationScheme` authenticates a request
  (`AuthenticateResult`: nothing of its own, a principal, or credentials
  that are not good), challenges one that must authenticate (401, or a
  redirect), forbids one that may not (403), and, where it keeps a sign-in,
  signs in and out (a sign-out may give the response that takes the browser
  to where it goes on); one that is a round trip elsewhere answers its own
  callback (`handleRequest`). `Authentication` holds the schemes, the
  default one (the first) and the challenge's and forbidding's, and a
  `ClaimsTransformation` run on every principal a scheme authenticates.
  `AuthenticationMiddleware` authenticates each request by the default,
  sets `context.principal` and binds it as `Principal.current`; a handler
  takes a `Principal` as a parameter.
- **The schemes there are.** `JwtBearerScheme` (RFC 6750; `discover` reads
  the issuer, its JWK Set and its algorithms from its OpenID
  configuration, the keys fetched again when a token names one the set has
  not, at most once each refetch interval), `CookieScheme` (the principal
  in a cookie protected by a `DataProtector` of the scheme's purpose, its
  lifetime protected with it, sliding by the span it was issued for unless
  the sign-in says it is not renewed; a `SignInValidator` asked of each
  request's may refuse it or replace its principal, and with a store, any
  `DistributedCache`, the cookie holds only the sign-in's name there, so
  that a sign-out ends every copy of it), `CertificateScheme` (the client
  certificate the server's TLS verified, `ConnectionInfo.clientCertificates`)
  and `OpenIdConnectScheme` (the authorization code flow with PKCE, the state
  and the nonce, signing in by a cookie scheme; the client's secret sent as
  the provider says it takes it, the userinfo endpoint's claims and the
  provider's tokens where asked, and a sign-out that goes to the provider's
  `end_session_endpoint` and back). Each takes a `Clock` of UTC
  time, a `TestClock` in tests.
- **Authorization of endpoints** is by conventions, as CORS and rate
  limiting are: `requireAuthorization()` (the default policy, authenticated),
  `requireAuthorization("name", …)` (the options' policies), and
  `requireAuthorization(policy)` (a `Policy` value), on an endpoint or a
  group, every one required; `allowAnonymous()` lets anyone through
  whatever the groups or the fallback policy say. `AuthorizationMiddleware`
  evaluates them by an `Authorizer`, a policy naming schemes
  (`Policy.scheme`) of the principal those schemes authenticate; a handler
  authorizes a resource it has read by `context.authorize(policy,
  resource:)`, through the authorizer's `ResourceHandler`s. A policy that
  goes by the request (a route's tenant, a client's address) is a named
  requirement whose handler takes a `RequestResource`. A controller's
  action says `@authorize("name")`, each version of a route its own, which
  comes to the same; a handler has no such attribute: an attribute of the library's own would make
  every program read the library from its source (docs/05 §5.4), and the
  convention says the same where the route is made.

The security review the issue asks for, each point a test of
`tests/lib/Sable.Web/AuthenticationTests.sb`:

| Concern | What is done |
|---|---|
| Algorithm confusion | A bearer scheme or an OpenID Connect scheme allows the algorithms named and no other, never "none" (a validator allowing it is a programming error), and the provider's asymmetric ones where none is named, never its HMACs; a key is used only by the algorithm of its type, so an RSA or EC public key is never taken as an HMAC secret, even where HS256 is allowed too. |
| Audience | A token that names whom it is for (`aud`) is refused by a validator without `audiences`, unless `JwtValidator.acceptsAnyAudience` says that any will do; `JwtBearerScheme.discover` asks for the audience it is given, `OpenIdConnectScheme` for its client. |
| Userinfo | Its `sub` must be the ID token's (OpenID Connect Core §5.3.2), and what the ID token says stands over it. |
| Clock skew | A token's `exp`, `nbf` and `iat` are held to the scheme's clock, a minute of skew allowed (`JwtValidator.clockSkew`); a cookie's and a correlation's lifetimes are protected with them and read by the scheme's clock, with no skew. |
| Keys | The JWK Set is fetched over https unless told, kept as its `Cache-Control` says (a day at most), fetched again for a key id it has not at most once each five minutes, so a flood of made-up key ids cannot hammer the issuer. A set past its age is used for an hour more at most (`maximumStaleAge`) while a new one is fetched, so an issuer that is slow stalls no request, and a key it withdrew is not taken for longer. A fetch that failed is tried again after ten seconds. A fetch is no one request's: one given up while it waits ends its own wait, not the fetch. |
| The provider's URLs | Its issuer's, its JWK Set's and its endpoints' must be https ones unless told, of a configuration parsed as of one fetched: the code and the client's secret are sent to one of them, which has no redirect to another origin followed. |
| Tokens elsewhere | A bearer token is read from `Authorization` alone, never from the query; a client certificate from the connection alone, never from a field a proxy could set. |
| Tampered cookies | A sign-in cookie is AES-256-GCM under a key of the scheme's purposes (`DataProtector`): a changed byte, or a cookie of another scheme or application, is refused. |
| Sign-ins that must end | A cookie alone is good until it expires. A `SignInValidator` ends one whose user is disabled or whose security stamp changed (`UserManager.validate`); with a store a sign-out, or a sign-in in its place, takes it out of the store, where it is protected as a cookie is, and one renewed meanwhile is not put back. |
| Cookie flags | `HttpOnly`, `SameSite=Lax`, `Secure` over HTTPS, of the browser's session unless persistent; a sign-in cookie over 4096 bytes is refused at sign-in rather than dropped by the browser; the correlation cookie of OpenID Connect is `HttpOnly`, `SameSite=Lax`, of the callback path and of 15 minutes. |
| CSRF | `SameSite=Lax` keeps the sign-in cookie from a cross-site POST, and `AntiforgeryMiddleware` still refuses an unsafe form request without the page's token, which is the signed-in user's own, and any unsafe request of an endpoint that `requireAntiforgery()`; OpenID Connect's state is 32 random bytes kept in the correlation cookie and compared in constant time, so a callback started in another browser (login CSRF) is refused, and the cookie is removed whatever the outcome, so a callback is answered once. |
| Replay and injection | The ID token's nonce must be the one sent; the code is exchanged with the PKCE verifier (S256); an ID token of several audiences must name the client as `azp`. |
| Open redirects | A challenge's return URL is the request's own path; after a sign-in, only a path of this site is followed (`TypedResults.isLocalUrl`: a single leading `/`, no `\`, no control character), else `/`; so after a sign-out at the provider, whose state is protected. |
| The provider's tokens | Kept only where asked (`savesTokens`), among the sign-in's items and encrypted with it; `AuthenticationProperties` printed says the items' names alone. Past a cookie's 4096 bytes the sign-in fails, and says to give the `CookieScheme` a store. |
| What is said | A challenge says `invalid_token` and why the token was refused, nothing of the keys. While the issuer's keys cannot be fetched and none came before, a token is not called bad: a challenge, and an OpenID Connect callback, is 503 with nothing of why, which is logged under "Sable.Web.Authentication"; so is a request of a cookie while the key ring or the sign-ins' store cannot be read, whose user is not sent to sign in again. A 403 says nothing of the policy. A policy named and not in the options is answered 500 and logged under "Sable.Web.Authorization", never let through. The `error` a token endpoint gives is logged by its name and status, and the user told only that the code was not exchanged. |

Not here: token acquisition as a client beyond the code flow's one token
request (#280; refresh tokens, `private_key_jwt`), a sign-out the provider
begins (front- and back-channel logout), a `form_post` response mode, issuing tokens (#282), SAML (#283), a cookie
split into chunks (a large sign-in has a store), and a certificate forwarded by a
proxy that ends TLS.

### Command line

`Sable.CommandLine` is swift-argument-parser's, System.CommandLine's and
clap's parsing, built as a value: `ArgumentParser("tool")` with
`.option`, `.flag`, `.argument` and `.subcommand`, each giving a parser with
more said. `parse` gives `ParsedArguments` (values by name, typed through
`Parsable`, flags counted) or an `ArgumentParseError`; `parseOrExit` is the
program's: help and the version to the standard output with 0, a mistake,
the usage of the command it was made in and a pointer to that one's
`--help` (`git commit --help`) to the standard error with 2.

- **Syntax.** `--name value`, `--name=value`, `-n value`, `-nvalue`,
  flags bundled (`-vq`, `-vv` counted), `--` ending the options, and a
  negative number taken as a value. A subcommand's options are added to
  its parents', and hide those of theirs whose name one of them has, as its
  name or an alias: such a one is then neither required, filled in nor
  shown. `--version` gives the version of the innermost command that has one.
  An option that `repeats` keeps each occurrence's value;
  one that `takesSeveral` takes every value after one occurrence, up to the
  next option or `--` (`-D A B`, clap's `num_args(1..)`), and its help
  writes it `<define>...`. A subcommand's help lists its parents' options
  as global ones. The arguments after one that repeats take the last
  values (`cp <from>... <to>`). `ArgumentToken.read` is the reading before any
  option is known, which Sable.Configuration's provider shares, and
  `ArgumentToken.isNegativeNumber` what both take for a negative number
  after an option: `-` and a digit (`-5`, `-0.5`, not `-.5`). The parser
  takes one as the option's value whatever options are named by a digit;
  the provider unless a switch of its mappings is written so.
- **Fallbacks.** An option not given is its environment variable's value,
  then its default; `isRequired` makes it an error to have neither.
  `choices` limits its values. A flag's variable is on (`1`, `true`, `yes`,
  `on`, `y`), off (`0`, `false`, `no`, `off`, `n`, empty) or an error.
- **What goes together.** `alone("list", with: ["json"])` refuses anything
  of the command's beside an option but those named, `excluding(["lib",
  "bin"])` two of a set (or, `with:` another, one of each), and `requiring("lcov", oneOf: ["coverage"])` an
  option without what it speaks of: clap's `exclusive`, `conflicts_with` and
  `requires`. The error names both, as they were given on the command line;
  defaults and the environment do not count. `excluding(["file", "url"],
  isRequired: true)` needs one of them, for which the environment or a
  default is enough; the usage writes `(--file <file> | --url <url>)`. An
  option's help says the others: `[not with: --bin]`, `[with: --coverage]`,
  `[alone]`. A parent's rules hold when a subcommand is given.
- **Mistakes in the declarations** are the program's own and stop it, with
  both named (`ArgumentParser 't': '-x' is both '--a' and '--b'`): a name,
  alias or letter used twice in a command, arguments by position beside
  subcommands, an argument required after one that may be missing, a default
  that is none of the choices.
- **Subcommands.** A command with subcommands needs one
  (`MissingCommand`), unless `subcommandOptional()` lets it do its own action,
  or `defaultSubcommand("build")` says which is meant: what the command does
  not take itself, an option or, where that subcommand takes them, an argument
  by position, is then that one's.
- **Help in columns.** `help(for:width:)` wraps texts between words, the
  later lines under the first, or under the names where fewer than twenty
  columns are left beside them; `run` and `parseOrExit` give the terminal's
  width (`Console.size`).
- **Errors.** An unknown option or command suggests the nearest by edits,
  aliases too, within a third of its length. A value that cannot be read is
  said to be of `--port`, `<file>` or, from the environment,
  `PORT (--port)`, whether the parser or a typed `value(_:as:)` finds it.
- **Response files.** With `responseFiles()`, `@path` is the file's words,
  split at spaces outside quotes, `#` lines left out, as .NET reads them;
  `@@user` is the argument `@user`, and what follows `--` is taken as it is.
- **Progress.** `ProgressBar` is indicatif's (#711): a line redrawn in
  place at most ten times a second (a `Clock`'s time, `TestClock` in a
  test), its label, a bar of block characters where the locale is UTF-8
  (else ASCII), the steps, a message cut to the terminal's width (never the
  counts), the time and, once enough is done, how long is left; a spinner
  for a total not known. With `unit: .Bytes` the steps are bytes (`700 MiB/1
  GiB, 12 MiB/s`, `ProgressUnit`). `tick()` draws the time again though
  nothing moved, and `withTicks { … }` does so by the clock until its body
  ends. `ProgressGroup` draws several, one a line;
  `println` and `suspend` write above them, and what `suspend` runs may
  move, read and print above them itself. They draw on a
  `ProgressTarget`: `standardError()` is the terminal's (a Windows
  console's escape sequences turned on), or `hidden`, which writes
  nothing, outside a terminal, with `TERM=dumb` or in CI.
  A group draws no more lines than the target has rows, the running bars
  first, then `... and 17 more`.
  A control character in a label or a message is drawn as a space.
  A finished bar moves no more. One dropped before it is finished is erased,
  in a group too, and one left on standard error by an exit, a panic
  or Ctrl-C is erased by the runtime as it undoes raw mode
  (`Console.statusLines`).
- **Completions.** `completionScript(for:)` writes a bash, zsh, fish or
  PowerShell script (`CompletionShell`, `Parsable` for a `completions
  <shell>` argument) that completes each level's subcommands, options,
  choices and file names; what is hidden is not completed, and an alias is
  not offered, but the value after one is completed. The words after an
  option that takes several are its values, up to the next option or `--`,
  and after `--` only arguments are completed.
- **Commands.** An option, a flag or a subcommand has `aliases`; one
  `isHidden` (`hidden()`) is taken but neither shown, completed nor
  suggested. `action(_:)` is what a command does, and `run()` parses and
  does the action of the command given, or its nearest parent's, giving
  the status; an `ArgumentParseError` the action throws is answered as the
  parser's own. Help written by `parseOrExit` or `run` to a terminal is
  styled as clap's (headings bold and underlined, names bold).
- **Derived.** `@commandLine` on a struct (a library generator, docs/08,
  so the library's interface is kept: what it writes is source in the
  program) writes its conformance to `ParsableCommand`: `parser()`, an
  option, a flag or an argument for each stored field, named in kebab
  case (`outputURL` is `--output-url`), and `init(parsed:)`, which reads
  them back, so `Serve.parse(args)`
  is a `Serve`. A field's type says what it is: a `Bool` a flag, an
  optional one that may be missing, an array one that repeats, one with a
  value where it is declared keeps it (a `Bool` with one is turned off by
  `--no-name`, `flag`'s `isInvertible:`), any other is required, as an
  argument after an array must be; an array needs a value where its
  attribute says `isRequired: true`; `@option`,
  `@flag` (on an `Int`, counted) and `@argument` take `ArgumentParser`'s
  own arguments and `name:`. `subcommands: [Check.self]` adds each one's
  parser, `defaultSubcommand: Check.self` or `subcommandOptional: true` what
  none means; what was parsed is read into the subcommand's type with its own
  `init(parsed:)`. swift-argument-parser's `@derive`-like spelling,
  `@derive(CommandLine)`, is not used: `@derive` is the compiler's
  (§6.5), and a generator is how the library derives code of its own.

### Configuration

`Sable.Configuration` is .NET's configuration and options over what the
library has. A `ConfigurationBuilder` is a list of providers
(`ConfigurationProvider`: a name, an async `load`, its files, whether all it
gives is secret), each one's values over those before; `build` loads them
into a `Configuration`.

- **Keys.** Text by a path of parts parted by ':', compared without regard
  to case (`ConfigurationPath`), its empty parts left out wherever a key is
  taken ("Pin::Code" is "Pin:Code"), so that a section's path always leads
  to it; .NET keeps them. A key has as many parts at most as the formats
  nest (`SerializeLimits.maximumDepth`): one of more, which a remote store
  may give, is `ConfigurationError.Malformed`. A file's tables and arrays are flattened
  into paths, an array's elements keyed by position, so a later provider
  overrides an array element by element, as .NET's does. Every value is
  text; an empty table or array is "", which binds as an empty one, and a
  null is "" too, which an optional binds as none unless it is a value of
  what it wraps ("" of a `String?`, no elements of an `Int[]?`; .NET's
  binder has null of an empty value for a nullable type). So a later provider
  takes a setting back by an empty value, but not the keys under one. A
  document that has a key twice, however cased, is an error; a `.env` file's
  last is taken, as a shell takes it.
- **Providers.** Files (`ConfigurationFormat`: TOML, JSON with comments,
  YAML, INI, XML, `.env`; its name says which, `.env.local` too, and one that
  says none, with none given, is an error rather than TOML), read through Sable.Serialize's decoders and flattened by a
  walk of `Decoder` that knows no format; the environment's variables, by
  prefix, `__` a ':'; the command line, as .NET's provider reads it but for
  its `/key value`, which is a path on most systems and is left for the
  program, its arguments read by Sable.CommandLine's `ArgumentToken`; a
  directory with a file for each key (`addKeyPerFile`), as Docker and
  Kubernetes mount secrets;
  memory; another configuration's section (`add`), which reloads this one as
  it changes, and whose hidden values stay hidden here; and `UserSecrets`,
  a JSON file under the user's settings
  folder (`KnownFolder.Config`), outside any repository. A package's
  provider — a cloud secret store — is a conformance of its own.
- **Binding.** `ConfigurationSection.bind` is `T.decode` from a
  `ConfigurationDecoder`: a field is a key however cased, and so is a case of
  a union or an enum (`Decoder.ignoresCase`, false in the other formats), a
  number or a Bool is parsed from text, and an error names the key, and shows the value where
  the view does ("Seeing it"). A field with no key
  keeps its initial value where it is `@serialize(defaulted)`, as for any
  format. A key that no field reads is let be, or refused
  (`rejectUnknownMembers`, of `bind`, `OptionsMonitor.bind` and
  `ServiceCollection.configure`), as the formats' options have it. No
  reflection.
- **Versions.** The values are an immutable tree, replaced as a whole when
  `reload` finds a provider's values changed; `changes` gives the versions
  (a `Watch`; a reload that gives the same values is none, though
  `debugView` then says whose they are since), and `watch` reloads after a provider's files change
  (`FileWatcher`), or are made, in a directory that is there, or anything
  in the directory of one that is a link (a Kubernetes config map's), or in a directory one is made of
  (`KeyPerFileConfigurationProvider`), the delay after a change waited out on any `Clock`, so
  a test does it with a `TestClock` and no sleep. A reload that fails changes
  nothing; `refusal` says why until one does not, and `watch` tells its
  `onFailure`, by which a host logs it.
- **Options.** `OptionsMonitor<T>` is bound from a section and checked —
  by a `Validator` (`validatedOptions`) or a closure — at once, and again
  at each new version, before `reload` returns, one that comes while it is
  first checked too; a version that does not
  bind or pass is refused and the options kept. The configuration holds its
  monitors weakly. `ServiceCollection.configure` registers a monitor and
  its `Options<T>`, keyed by the options' name, the monitor as a singleton
  that is waited for: the provider's build — a host's — fails on options
  that do not bind or pass, as .NET's `ValidateOnStart` has it.
- **Seeing it.** `values` are a section's, by their keys in it.
  `debugView` lists every key with its value and the
  provider it came from; a key that looks secret or is in a section that
  does, a value that may hold a secret whatever its key (a connection string
  with a password, a URL with a user), or a provider's that are all secrets,
  shows "[redacted]". The errors of binding go by the same rule
  (`ConfigurationNode.isHidden`), as they end in logs; what a type's own
  `decode` says of such a value, or of a section that has one in it, is kept
  only without it.

### Cryptography

`Sable.Crypto`'s algorithms are written in Sable, and the same code runs on
every platform and in the interpreter; nothing of the operating system's is
linked. The alternative was CommonCrypto, CNG and OpenSSL: three libraries
whose algorithms differ (none has BLAKE3; SHA-3 and Argon2 depend on the
version), the last of which a Linux machine need not have, and none of which
the interpreter could call. What only they had is speed, which is the
processor's instructions, and those are builtins (above). SHA-1's, SHA-256's,
SHA-512's and Keccak's compression functions are Sable's over them
(`ShaInstructions.sb`): x86's SHA extensions and ARMv8's SHA1 and SHA256,
ARMv8.2's SHA512, and its SHA3 for Keccak on Apple's processors only, as
Neoverse's do them one at a time and the portable code is twice as fast
there. x86-64 has no instructions for SHA-512 or Keccak; there they are
`@vectorized`, in the builds for AVX2 (with BMI2) and AVX-512: SHA-512's
schedule is worked out two blocks at a time, one in each half of the
registers, while the first one's rounds wait on each other, the second's
words kept on the stack for after and zeroed; Keccak's lanes are in the
ordinary registers with BMI's instructions, or each in a register of its own
with AVX-512's rotations and logic of three. A hash asks for whole blocks
(`BlockHash.compressByInstructions`, `keccakByInstructions`) and runs the
portable loop where they were not done. Each follows `Platform.processorHas`
and the `@vectorized` build, so `SABLE_PORTABLE=1` runs the portable code and
`SABLE_PORTABLE=avx2` the builds for AVX2, as AES's (below) do. What stays in
`runtime/crypto.c` is Montgomery's product by MULX, ADCX and ADOX (two chains
of carries at once, which LLVM has no intrinsic for), eight limbs at a time
for numbers of a multiple of 8, which `SABLE_CRYPTO_PORTABLE=1` turns off. An
RSA key's two powers, modulo primes of 1024, 1536 or 2048 bits, are worked out
side by side in Sable in digits of 52 bits where the processor has AVX-512
IFMA (`MontgomeryDigits.sb`, `MontgomeryModulus.powers`), and then not by that
product; `SABLE_PORTABLE=avx2` turns those off, and `SABLE_PORTABLE=1` with
`SABLE_CRYPTO_PORTABLE=1` leaves the portable code alone. AES's by instructions, and the widths
of ChaCha20's and Poly1305's, follow `SABLE_PORTABLE` (`1` none, `avx2` no
`Aes512` and no AVX-512). BLAKE3 hashes whole chunks,
their parents and the blocks of its output 4, 8 or 16 side by side
(`Blake3Lanes.sb`), as wide as the `@vectorized` build is, the chunks where
the message has them; less than four chunks are done a block at a time. ML-KEM's and
ML-DSA's transforms are done eight coefficients at a time (`Lanes8`), and
their matrices, most of the work, are sampled from four SHAKE128s side by side
with AVX2 or AVX-512 (`LatticeSampling.sb`). Of the
rest, MD5, BLAKE2b, Argon2id and scrypt are portable only.

AES and its modes are Sable's (`AesInstructions.sb`), by the processor's
instructions (above) where it has AES's and the carry-less product: eight
registers side by side, of one block, or with VAES of two or four; GCM's
GHASH is worked in by PCLMULQDQ, VPCLMULQDQ or PMULL as they come out, eight
registers' products added up before they are reduced. The runtime keeps
AES-256 in counter mode for its own random generator alone. ChaCha20 and
Poly1305 are Sable's too, over `SIMD` alone (`ChaChaStream.sb`,
`Poly1305.sb`), each message in one call of a `@vectorized` function, so
that x86-64's builds for AVX2 and AVX-512 have registers of 32 and 64 bytes:
ChaCha20 in vectors of words, a block a lane, 4 blocks at a time at the
baseline (SSE2, WebAssembly, the interpreter), 8 on AArch64 and with AVX2,
16 with AVX-512, each block's words then put together by zips to be mixed
into the text a register at a time; Poly1305 in three limbs of 44 bits or
so, multiplied in `U128`, and for 512 bytes or more, with AVX2, AVX-512 or
NEON, in 4, 8 or 2 lanes of five limbs of 26 bits, the products of their
low halves (`pmuludq`, `umull`). ChaCha20-Poly1305 makes Poly1305's key and
the first 192 bytes of the stream in four blocks at once, as runtime C did.
The portable code is bitsliced AES of four blocks (`BitslicedAes`), and
GHASH by multiplications with room for their carries (`PortableGhash`): no
table is indexed by a secret anywhere.

- **State** — a hash's, an HMAC's, a key's — is raw memory of its own
  (`SecretMemory`), zeroed by its owner's deinit, where no copy of it is
  made unasked; a hasher is a value that copies it before changing one that
  is shared (the builtin `ref_is_unique`). `finalize()` works on a copy and
  leaves the hasher as it was. Where the library puts a secret in an array of
  its own — a key's DER, its PEM's Base64, a JWK's numbers, a seed to be
  hashed — the array has its whole room from the start, as one that grows
  frees what it outgrew with the secret in it, and is zeroed after, by an
  error's way out too (`secretArray`, `zeroing`; `AsnWriter`'s `capacity`).
  A stream hashed or authenticated is read into a buffer that is zeroed, but
  what its reader keeps is the reader's: a `Reader` fills the buffer itself,
  while an `AsyncReader` that has only `read(upTo:)` has its arrays freed as
  they are (zeroing them would cost every plain read of 64 KiB a third more
  cycles, #6452).
  Registers and stack slots are not wiped, and a secret given out as an
  array or a String, or come from a String, is the caller's.
- **Constant time.** No algorithm branches on, or indexes by, a secret,
  but Argon2id in its second part and scrypt, whose memory accesses depend
  on the password by design. `constantTimeEquals`, `Digest`'s and
  `SymmetricKey`'s `==` pass every step through `blackBox`, so that LLVM
  cannot find the loop to be one it may leave early.
- **`secureZero`** is a call of the runtime's whose memset is kept by an
  assembly barrier, in the link's optimizer too.
- **Authenticated ciphers** open in one pass: the plaintext is written as its
  tag is worked out, and zeroed, in place too, when the tag is wrong, before
  the error is thrown; a tag of another length is refused unread. Every
  failure is the one `AuthenticationFailed`. A random nonce is counted in the
  cipher's state, which its copies share, and refused when n bits of nonce
  have had 2^((n - 32) / 2) (`randomNonceLimit`), and GCM's 2^32 however long
  they are, as it hashes a longer one to a counter of 16 bytes (SP 800-38D
  §8.3); the lengths the ciphers' counters end at are
  errors; that a nonce of the caller's is new, and how many bytes a key has
  enciphered in all, are not known and only documented. Nonces of GCM are of
  12 bytes unless the cipher is made for others. CBC, CTR, CFB and ECB are
  under `Hazmat`, where `InvalidPadding` is an oracle for whoever does not
  authenticate first; the padding itself is checked without branches.
- **Streams** are encrypted in segments that each have a tag
  (`EncryptingWriter`, `DecryptingReader` and the pair for tasks): Tink's
  AES-GCM-HKDF streaming AEAD, an instance of STREAM, in which each stream has
  a key derived from a random salt, and a segment's nonce has its number and
  whether it is the last. A reader is given nothing whose tag was not
  checked, and an error, not an end, where a stream was cut. There is no
  stream over a cipher that does not authenticate (.NET's `CryptoStream` over
  CBC), nor one that opens a single long AES-GCM message as it comes: either
  would give out bytes nobody has checked, which is what those who use one
  then act on. `finish()` alone writes the last segment, so that a writer let
  go of by an error does not make what it had into a whole stream.
- **Public keys** are the library's own mathematics too (issue #65 proposed
  the operating system's), so that a key, a signature and an error are the
  same everywhere, in the interpreter and on WASI as well. What that gives up
  is the vendors' assembly: benchmarks/library's `ecdsa-*`, `ecdh-*`,
  `x25519` and `rsa-*` measure it against .NET, which calls the system's.
  There is no `BigInt` in it: numbers are 64-bit limbs at an address in
  `SecretMemory` (`Wide`), so that they are zeroed, and 25519's field has five
  of 51 bits, the P curves' 4, 6 and 9 with a reduction of their own, and RSA
  and the group orders any number, by Montgomery's multiplication
  (`MontgomeryModulus`); secp256k1's and brainpool's fields are of 4, 6 or 8
  by the same multiplication kept in registers (`MontgomeryProduct`), with
  nothing for their primes' forms, and take 1.2 to 1.9 times as long as NIST's.
- **Nothing secret is a branch, an index or a divisor there.** A choice is
  made with a mask that has been through `Native.barrier`, a builtin
  (`value_barrier`) that is an empty assembly statement giving back its
  operand, as LLVM would otherwise know the mask for a bit and may branch on
  it. A scalar's windows look at every entry of their table; the short
  curves' sums are the complete ones of Renes, Costello and Batina, which
  they have for an a of -3, of 0 and of any other number, and Edwards's
  curve's are complete, so no point is a special case; inverses are Pornin's
  binary algorithm, of a fixed number of steps; RSA is by the Chinese
  remainder theorem on a number blinded by a random one, checked before it is
  given out. `sharedSecret` refuses X25519 points of small order,
  `Ed25519PublicKey` the eight of Edwards's curve, and a short
  curve's key is checked to be on its curve when it is made. What ends in
  `Public` — the sums that check signatures — takes a time that depends on
  its numbers, which are not secret. Making an RSA key tells which candidates
  were not prime. Reading and writing keys as text (Base64, JSON) is not in
  constant time.
- **The compiled code** was read for arm64 and x86-64 (LLVM 21, `-O2`): the
  fields' functions and the points' sums have no conditional branch and no
  division, and those of `multiplyBase`, `power`, `invert` and the ladder are
  on loop counters, limb counts, allocations and reference counts. It is to be
  looked at again when the barrier or the fields change: `objdump -d` on a
  program that signs shows it. ML-KEM and ML-DSA were read too, for x86-64 at `-O2`, each
  build of a `@vectorized` function: what they do to coefficients, to the
  message's bits and to the hints of a signature not yet given out has no
  conditional move, no bit test and no branch but on loop counters. It is done
  in vectors of eight coefficients, whose masks are shifts; where it is of one
  number, the masks are `Native.maskIfNegative`'s, which hides the number as
  well as its mask: of `x >> 31` alone, or `0 - bit`, LLVM made a choice. What does
  branch is sampling by rejection, as FIPS 203 and 204 have it, on what is
  thrown away, and writing the hints of a signature that is given out.
- **ECDSA's nonces** are RFC 6979's with 32 random bytes added (§3.6): neither
  a bad random source nor a glitch in the hashing gives the key away.
  `deterministic: true` is the RFC's.
- **A hash chosen as the program runs**, by a file, a certificate or a token
  that names it, is a `HashAlgorithm`, which does what the types do: `digest`
  of bytes and of a stream, `begin` for bytes in parts (`AnyHash`), HMAC
  (`authenticationCode`, `isValid`), `hkdf` and `pbkdf2`. The library's own
  code of such a hash calls these, and has no default that is another hash.
- **Key formats.** `PublicKey` and `PrivateKey` are keys of any algorithm, and
  `AsymmetricPublicKey`'s and `AsymmetricPrivateKey`'s conformers those of
  one. DER is read by its own rules alone. Encrypted PKCS #8 is PBES2's
  (PBKDF2, or scrypt by `PasswordEncryption(scrypt:)`, and AES) when written,
  and when read PBES2 with Triple DES and PKCS #12's own schemes too,
  deciphered by `LegacyCiphers`, with a limit on the iterations a file may
  ask for, which bounds scrypt's work and memory too. PBKDF2 of HMAC-SHA-224
  or HMAC-SHA-512/256, which OpenSSL writes only when told to, is not read,
  as the library has neither hash. Curves by their parameters are not
  read, nor RSA keys without their primes, with ones that are none (Miller and
  Rabin's test of sixteen bases as a key is read, a few milliseconds of 2048
  bits), or with a private exponent not under the modulus. An RSA key of three to five primes
  is read, written and worked with, in PKCS #1, JWK (`oth`) and COSE; keys are
  made of two. ML-KEM's, ML-DSA's and SLH-DSA's keys are among them, a case
  for each parameter set (`.MlDsa65`), encrypted PKCS #8 with them. As a JWK
  or a COSE_Key one is an algorithm's key pair (`AKP`), whose `alg` is the
  parameter set and whose `priv` is the seed; of a key read without its seed
  it is all of the key. JWS and COSE do not sign with them.
- **Randomness** is one source, `sable_random_fill` of the runtime, for
  `SecureRandom`, `SystemRandomNumberGenerator` and UUIDs: arc4random_buf on
  Apple's systems, BCryptGenRandom, WASI's random_get, and on Linux a
  generator of each thread's in the process, as OpenSSL's is for .NET
  (#598): AES-256 in counter mode, its key and counter from getrandom,
  a new key taken from the stream after each request, seeded again after
  each mebibyte and in a child after a fork (pthread_atfork, and a page
  MADV_WIPEONFORK wipes). Without AES in the processor, getrandom each time
  (again on EINTR). When the system's source fails the program traps.
- **`isValid` answers, `verify` throws.** A check whose wrong input is an
  ordinary answer gives a Bool and is called `isValid`: of a code, a
  signature, a password (`PasswordHash`). One that throws when what it
  checks is wrong is called `verify`, and gives nothing or what it found: of
  a certificate, a CMS message, a JWS, a COSE one.
- **Verifying** a code (`isValid` of `Hmac` and the KMACs) takes the bytes,
  what was given to `update` so far, or a reader's bytes to its end, where
  the task may suspend; `.NET`'s `...AndReset` is a copy kept of the value.
- **Passwords.** Argon2id fills its lanes one after another, and takes a
  secret kept apart from the hashes (a pepper, `hash(password:secret:)`),
  which the text does not say; scrypt and PBKDF2 refuse one. Checking reads
  a PHC string strictly — one spelling of each number, the parameters in
  their order, a salt of at least 8 bytes and a hash of at least 16 — and
  refuses one that asks for more memory or work than the caller's limits.
- **A critical header** (`crit`, of JOSE by name and of COSE by label) is
  refused, read or written, unless the caller names it: `understood:` of
  `parse`, `sign`, `unsecured`, `encrypt` and `authenticate`, and
  `JwtValidator.understood`. COSE's common labels, 1 to 7, need no naming,
  nor does `b64` of a JWS (RFC 7797): where it is false the payload is signed
  as it is, detached, or as the text it is in a form that has it; a JWT has
  none. A `crit` that is no list, names one twice or names what is not there
  is malformed.
- **What a JWE asks for** (`JsonWebEncryption`) is held to a limit before it
  is done, since whoever sends it need not know the key (RFC 8725 §3.6):
  PBES2's `p2c` is a whole number from 1000 to 1,000,000
  (`JweAlgorithm.maximumIterations`), and that of all recipients, each as many
  times as there are secret keys to try for it, 4,000,000 together; an `epk` that is a private key is not read; an
  RSA key is of 2048 to 16384 bits, whoever gives it; and content compressed
  (`zip`) is decompressed only once its tag is right, to 16 MiB at most
  (`JsonWebEncryption.maximumDecompressedByteCount`).

SHA-1, SHA-256, SHA-512, SHA3-256, MD5, HMAC, PBKDF2, AES-GCM,
ChaCha20-Poly1305, AES-CBC and the random source are timed against .NET by
the benchmarks of those names. So are the signatures (`ed25519-sign`,
`ed25519-verify`, `ecdsa-p256-sign` and the like, `rsa-2048-sign`,
`rsa-2048-verify`), the key exchanges (`x25519`, `ecdh-p256`, `ecdh-p384`),
RSA's encryption, and `ml-kem`, `ml-dsa` and `slh-dsa-sign`.

### X.509

`Sable.Crypto.X509` reads certificates with `Sable.Serialize.Asn1` by DER's
rules and verifies paths as RFC 5280 §6 has it, with this library's
mathematics; only which roots are trusted is the system's (`TrustStore.system`).

- **The path** is searched for depth first, trusted issuers before
  intermediates and those whose key identifier is the one named before those,
  with backtracking; a subject with its key is in a path once. What it takes
  is limited: a hundred signatures, ten thousand candidates, 250,000
  comparisons of names.
- **Asked of every certificate:** its time, in whole seconds (the caller's
  clock: `at:`), no critical extension that is not known, a key and a
  signature the library has (RSA of 2048 bits or more, SHA-2; RSASSA-PSS with
  its hashes written, its salt as written or of 20 bytes, and no trailer field
  or 1, RFC 4055). Of one that
  issued another: basic constraints, the path's length, the key's usage, the
  purpose, where it says one, and the names it permits and excludes, of
  domains, addresses, mailboxes, URIs and directories; a name of another kind
  that is constrained is refused. Policies are not processed: any is taken,
  and a critical `policyConstraints` is an extension that is not known. A
  certificate whose CRL distribution points are critical is taken only where
  a revocation list of every reason or an OCSP response says that it holds
  (`RevocationUnknown` else), or where who verifies says that it asks after
  (`revocationIsCheckedAfter`, which `RevocationChecker.verify` sets).
- **Profiles.** `.Compatible`, the default, is that. `.Rfc5280` also asks for
  what RFC 5280 asks of who issues certificates, and `.WebPki` for the
  CA/Browser Forum's. The public suffix list is in none of them.
- **Hosts** are matched by RFC 9525: alternative names alone, "*." for one
  label before two or more. An underscore in a host (`my_service`) is a
  character like any other, as OpenSSL, Go and rustls take it; under an
  issuer whose names are constrained, a name with one is refused. A name is
  ASCII: Sable.Net's `Idna` makes one.
  Sable.Net is not imported, so that what makes connections can use this.
- **Revocation** is by the lists (`revocationLists`) and OCSP's responses
  (`ocspResponses`) a verifier is given; one that covers a certificate of
  the path and does not hold is an error, not passed over. A response is its
  issuer's own, or a responder's whose certificate came with it: issued by
  that very issuer, valid at the time, and for OCSP signing by name, "any
  purpose" not being enough. It holds from its `thisUpdate`, five minutes
  given to clocks that differ, to its `nextUpdate`, or for a day where it has
  none; the signature is over the bytes that came. `OcspResponse.issue` and
  `CertificateRevocationListBuilder` are an authority's side.
- **Asked online** (`RevocationChecker` of Sable.Crypto.Revocation, a module
  of its own because Sable.Net.Http imports this one): the responders a
  certificate names, then its lists, through the `HttpClient` that is given,
  once the path is known to be trusted; `verify` also fetches issuers that
  are missing (AIA), which are trusted no more than what a peer sends: of a
  bundle, all that issued the certificate and those that issued these, up to
  sixteen, as an authority that is cross-signed has several. What
  is done where nobody answers is an argument with no default
  (`UnknownRevocation.Refuse` or `.Accept`): both are wrong for someone, and
  neither should be so unseen. That a certificate is revoked is an error
  under either, and a check that is canceled takes nothing. A request has a
  limit of time and of bytes, and a check one of time and of requests. A
  certificate's URLs are somebody else's, so a request for one goes only to
  global addresses (`HttpRequest.onlyGlobalAddresses`: each address is looked
  at as it is connected to, redirects' too, and a proxy, which would ask for
  the address itself, is refused) unless `allowsPrivateAddresses` is set. A
  nonce is sent, and an answer with another refused; one without is taken
  unless `requiresNonce` is set, as most public responders sign answers
  beforehand. Of what the verifier's own responses and lists answer for (a
  stapled response, kept evidence), nobody is asked: one of them that holds
  shows that a certificate is good, but for a response where `requiresNonce`
  is set, and one that has it revoked comes before all. Lists of some reasons
  alone, lists of another issuer's and
  delta lists do not show that a certificate is good. Nothing is cached: the
  evidence a check returns is what to keep. LDAP is not asked, nor is OCSP
  sent by GET.
- **Names, places and lists.** `DistinguishedName.parse` reads the text of
  RFC 4514, which its description writes. A certificate's OCSP responders,
  its issuer's own certificate and its lists' distribution points are typed
  (`authorityInformation`, `crlDistributionPoints`), read and built. A
  `CertificateRevocationListBuilder` makes a list, and the next one from the
  one before; a list of one distribution point, or of users' or
  authorities' certificates alone, is asked about those only.
- **The system's roots.** macOS: the Security framework's anchors and the TLS
  trust settings of the user and the administrator, but for a setting that
  trusts a certificate for one host, one application, some uses of its key or
  in spite of one error only (`MacTrustSetting`); Windows: the ROOT store,
  for servers, without the Disallowed one and without the roots Windows
  itself distrusts, each with the last time of issue that counts under it
  where Windows keeps one (`WindowsRootProperties`; `TrustStore.lastIssue`,
  which `CertificateVerifier` holds the path's first certificate to). What
  the Disallowed store of the machine or the user has, or macOS's trust
  settings deny, is `TrustStore.distrusted`: a path with such a certificate
  anywhere in it, a server's or an intermediate too, is refused
  (`CertificateError.Distrusted`), told by what its issuer signed, as a
  signature can be written another way. A store of one's own names some with
  `distrusting`. Windows also has Microsoft's list of distrusted
  certificates, by their hashes (`DisallowedCertEncodedCtl` in the registry,
  downloaded by the system): it is not read. The ROOT store lacks the roots
  Windows trusts and has not used yet, as Windows fetches each the first
  time it is asked about a chain that ends there. So where a path ends at an
  issuer the store does not have, Windows is asked (`CertGetCertificateChain`,
  given what the server sent; it may ask Microsoft, and the caller's thread
  waits), and the path is looked for once more with the root it names, if it
  trusts one; everything else is checked here as before. `TrustStore.asking`
  is that for a store of one's own. Both libraries are loaded when
  asked for (runtime/trust.c), so no program links with them. Elsewhere, and in
  the interpreter, the distribution's bundle is read. SSL_CERT_FILE and
  SSL_CERT_DIR, where one of them is set to something, are read instead on
  every system, as OpenSSL reads them: the certificates of both are trusted,
  and SSL_CERT_DIR names directories with a `:` between them, or a `;` on
  Windows. A certificate of a bundle that cannot be read, its Base64 or its DER, is left
  out and the rest taken. A `TRUSTED CERTIFICATE` of OpenSSL's is a root if
  it is trusted for servers, and is distrusted if it is rejected for them or
  for any purpose. Where that leaves none, or the file cannot be read,
  the store says why (`TrustStore.whyEmpty`), and so does what a verifier
  then throws (`CertificateError.NoRoots`, in a TLS client's error);
  `TrustStore.parse(contentsOf:)` throws it for a file of one's own.
- **The system's other stores** (`SystemCertificateStore.certificates()`,
  read, never changed, and no `TrustStore`, which trusts what is in it): Personal, Intermediate, Root and Distrusted are Windows' MY, CA,
  ROOT and Disallowed, and on macOS the keychains' identities, every
  certificate of the keychains, the anchors, and what the trust settings
  distrust
  (runtime/keystore.c, the libraries loaded as trust.c loads them). On
  Linux the roots alone, of the bundle: NSS's databases (cert9.db, which is
  SQLite, of NSS's own records) are not read, as the library has no SQLite
  and Firefox's and Chrome's stores are theirs, not the system's.
- **PKCS #12** (`Pkcs12`) reads what OpenSSL, .NET, Java and Windows write —
  PBES2, PKCS #12's own schemes of SHA-1 with Triple DES, RC2 or RC4, a MAC
  of HMAC or PBMAC1, or none — with a limit on the iterations a file may ask
  for, its MAC's and all its encrypted parts' together (three million), so
  that an untrusted file cannot make reading it last for ever, and refuses a
  file of more keys than one before it deciphers the second. It writes PBES2 with AES and
  HMAC-SHA-256 alone, as OpenSSL 3 does. A PEM bundle (a key, encrypted or
  not, and certificates, as `openssl pkcs12` gives them) is read and
  written by the same type.
- **CMS** (`CmsSignedData`, `CmsEnvelopedData`, RFC 5652) signs with
  signed attributes, the caller's too (`signedAttributes:`, `CmsAttribute`),
  attached or detached, of the content or of its digest (`sign(digest:hash:)`,
  `verify(digest:hash:)`), and verifies by issuer and
  serial or by key identifier; `addingSigner` signs a message once more, and
  `addingTimestamp` puts a timestamp of a signature into it, where
  `CmsSigner.timestamp` has it. A signature by SHA-1, the content's digest or
  its own, is refused unless the caller asks for it (`allowsSha1:`), and so is
  a timestamp of a digest by it. It encrypts by AES-GCM (AuthEnvelopedData,
  RFC 5083), or by AES-CBC for a receiver that asks it
  (`contentEncryption:`), and says of a message read which it is
  (`isAuthenticated`), to RSA (OAEP or
  PKCS #1 v1.5) and to the short curves (ECDH, X9.63, AES key wrap), and
  decrypts what `openssl cms` writes, a wrong RSA padding giving a
  random key (RFC 3218) wherever a certificate says which recipients are the
  key's, however many a message names, or there is one RSA recipient.
- **Timestamps** (RFC 3161): `TimestampRequest` is what is sent to an
  authority, `TimestampToken` what it answers. `verify` asks that the token
  be of the request's digest, nonce and policy (or of the message), that
  its one signer's certificate be for timestamping alone with the purpose
  critical, as OpenSSL asks too, and that the ESS signing certificate
  attribute, of RFC 2634 or RFC 5816, be there and name it; trusting the certificate is
  the caller's, by `CertificateVerifier` at the token's time. `issue` makes
  tokens as an authority, with an ESS attribute of SHA-256, and none for a
  request with an extension the caller does not say it understood; `verify`
  refuses a token with a critical extension. Nothing is sent
  over HTTP here: that is Sable.Net's, which this module does not import.
- **Interop** is tested both ways: tools/conformance/pkcs12/make.py has
  OpenSSL make the files of tests/lib, which the library reads, and the
  tests have `openssl` read, decrypt and verify the library's where it is on
  the PATH.
- **Secrets** (`SecretStore` of Sable.Crypto) are Windows' Credential
  Manager's, macOS's keychain's and, on Linux, the desktop's Secret Service
  (GNOME Keyring, KWallet) where the user's bus has one, else the kernel's
  keyring of the user, which keeps them while the user has a session, as
  servers, containers and CI have no more; elsewhere
  `CryptoError.Unavailable`. `SecretStore.persistence` says which:
  `Permanent`, `Session` or none. What the keyring has from before is read
  still, until it is saved again. Windows and the keyring name a secret by one
  text, service/account, in which every byte of the two but `a-z`, `0-9`, `.`,
  `_`, `-` and `@` is `%xx`: a slash within a name is no other pair's, and
  Credential Manager, which compares names without regard to case, is given no
  upper case. The credential's user is the account as it is, and a credential
  of another user is not read. A failure carries the system's code.
- **The Secret Service** is asked over D-Bus by a client of the module's own
  (`SessionBus.sb`, `SecretService.sb`), neither libsecret nor libdbus: a
  Unix socket waited on with a limit (`runtime/keystore.c`), the EXTERNAL
  authentication, method calls and one signal, a connection for each of the
  store's calls. Secrets cross as they are (the `plain` algorithm): the
  socket is between the user's own processes, whoever could read it could ask
  the service for the secret, and the other algorithm is Diffie-Hellman in a
  group of 1024 bits. A locked collection is unlocked by the desktop's own
  prompt, whose answer is waited for as long as `unlockTimeout` says and
  believed from the service alone; after that the prompt is dismissed and
  the call throws, not falling back to a store that forgets. So does one to
  a service that is slow, does not start or refuses: only where there is no
  bus, or the bus knows no such service (`ServiceUnknown`), is the kernel's
  keyring the store. Where several collections have an item of the service and
  account, `load` takes the default's, which is where `save` puts it. The
  tests have
  a bus and a service of their own (`SecretServiceTests`).
- **Keys held in hardware** (the Secure Enclave, a TPM through CNG,
  PKCS #11) are not had. A `PrivateKey` is its numbers, which such keys
  never give out: they need a key that signs by asking the device, which
  this module's signers do not take yet, and each device's library is the
  vendor's.

### Data protection

`Sable.Crypto.DataProtection` is ASP.NET Core's data protection: what a
program encrypts to read back itself — a cookie, a token in a link, a value a
client keeps. A `DataProtector` is of purposes, the application's and each
part's below it, and a payload unprotects only by a protector of the same
purposes over the same `KeyRing`.

- **A payload** is `'S' 'D' 'P' 1`, the key's id, a random salt of 16 bytes,
  a nonce of 12, the ciphertext and a tag of 16: AES-256-GCM under a key
  derived by HKDF-SHA256 from the ring's key, the salt and a SHA-256 of the
  purposes (each length-prefixed), the first 36 bytes its associated data.
  A key of its own for each payload keeps a key's nonces from ever meeting.
- **Protecting anew.** `open` gives with the plaintext the key it was under,
  whether that is no longer the default (`needsProtecting`) and, of a
  time-limited one, when it expires (`Unprotected`). It opens what was under
  a revoked key only with `allowRevoked`: data that nobody else can have
  written, to be protected anew, as who has that key can forge any payload.
- **The ring** makes its keys as needed: one active now where none is, and
  the default's successor once the default is within `renewalWindow` (two
  days) of its expiration, active from that expiration, so that every
  process has read it before it protects anything. A key lives 90 days; it
  unprotects for as long as it is in the ring and not revoked. Revocations
  (`revoke`, `revokeAll(createdBefore:)`) are documents too; a key names
  those of all it was made after whose instant is ahead of its maker's clock,
  which do not revoke it; a key says when and why it was revoked
  (`DataProtectionKey.revocation`). `removeKeys(expiredBefore:)` takes expired
  keys out of the repository, each before the revocations that name it, and
  none that has not expired. The ring reads
  its repository again after `refreshInterval` (a day) and when a
  payload names a key it does not have. Its time is a `Clock`'s, a
  `TestClock` in tests.
- **What a ring asks again.** Anyone who sends a payload names its key, so
  unknown ids have the repository read once in a `retryInterval` (5 seconds)
  at the most, and are `.KeyNotFound` meanwhile; the first is read for at
  once. A key whose document is as it was is not decrypted again. What fails
  is tried again after a `retryInterval` too: a read of the repository, a
  successor that could not be stored, a key whose encryptor failed with
  another error than `.AuthenticationFailed` (one that is no encryptor's waits
  for `refreshInterval`). Until then the ring goes on with the keys and
  revocations it has: the default key protects though its successor is not
  stored, and what it has unprotects though the repository is away. It sees no
  revocations meanwhile, so it stops `maximumStaleness` (three days) after its
  last whole read, and throws `.KeyStorage`, as does a ring that never read
  its repository or has no active key. Every failure is said to
  `KeyRingOptions.onFailure`, a closure for the program's log.
- **Storage** is a `KeyRepository` of named documents (JSON):
  `DirectoryKeyRepository` puts each in a file of its own by
  `FileSystem.replaceBytes`, on disk or in an `InMemoryFileSystem`: whole, and
  on disk synced before it has its name, so that a power failure leaves no
  empty key or revocation. On Unix the
  files are the program's user's alone (0600), and so is a directory it makes
  (0700). Other stores —
  a database, a vault — are the program's to write; the library has none.
  A document named or marked as a key's or a revocation's that is damaged is
  said to `KeyRingOptions.onFailure`; a damaged revocation still revokes the
  key it is named for.
- **At rest** a key is stored as it is unless the options give a
  `KeyEncryptor`: `SecretKeyEncryptor` (AES-GCM under a key kept elsewhere)
  or `PasswordKeyEncryptor` (under a key Argon2id derives from a password,
  its parameters stored, and read back up to 1 GiB or the encryptor's own
  memory). The key's id is the associated data. Old
  encryptors go in `keyDecryptors`; a key none decrypts is never a default.
- `Sable.Web`'s `Antiforgery` protects its request tokens with one.

### Calling C

`Sable.Interop` (#74) is the library's half of §24 of the syntax: the compiler
passes integers, floats, pointers and structs as C does, and the rest is here.

A binding, whole — `sable bindgen zlib.h` writes the declarations, and more:

```sable
module Zlib

import Sable.Interop
import Sable.Text

public union ZlibError: Error {
    Failed(code: Int)

    public fn description() -> String {
        return match self {
            case .Failed(let code) => "zlib failed with \(code)"
        }
    }
}

// What zlib.h declares. 'unsafe': it is given pointers.
@extern("c", "compressBound")
fn bound(_ length: CUnsignedLong) -> CUnsignedLong

@extern("c", "compress")
unsafe fn deflate(_ into: RawPtr<U8>, _ intoLength: RawPtr<CUnsignedLong>, _ from: RawPtr<U8>, _ length: CUnsignedLong) -> CInt

@extern("c", "uncompress")
unsafe fn inflate(_ into: RawPtr<U8>, _ intoLength: RawPtr<CUnsignedLong>, _ from: RawPtr<U8>, _ length: CUnsignedLong) -> CInt

@extern("c", "zlibVersion")
fn version() -> CStr

/// The bytes as zlib packs them.
public fn compressed(_ bytes: U8[:]) throws(ZlibError) -> U8[] {
    return try filled(Int(bound(CUnsignedLong(bytes.count)))) { (into: RawPtr<U8>, length: RawPtr<CUnsignedLong>) -> CInt in
        return bytes.withPointer { (from: RawPtr<U8>) -> CInt in
            unsafe {
                return deflate(into, length, from, CUnsignedLong(bytes.count))
            }
        }
    }
}

/// The bytes zlib packed, 'length' of them at most.
public fn decompressed(_ bytes: U8[:], upTo length: Int) throws(ZlibError) -> U8[] {
    return try filled(length) { (into: RawPtr<U8>, length: RawPtr<CUnsignedLong>) -> CInt in
        return bytes.withPointer { (from: RawPtr<U8>) -> CInt in
            unsafe {
                return inflate(into, length, from, CUnsignedLong(bytes.count))
            }
        }
    }
}

// Room for a C function to fill, which says how much of it it filled.
fn filled(_ room: Int, _ fill: (RawPtr<U8>, RawPtr<CUnsignedLong>) -> CInt) throws(ZlibError) -> U8[] {
    var bytes = U8[](repeating: 0, count: room)
    var length = CUnsignedLong(room)
    let code = bytes.withMutablePointer { (into: RawPtr<U8>) -> CInt in
        return Memory.withPointer(to: &length) { (place: RawPtr<CUnsignedLong>) -> CInt in fill(into, place) }
    }
    if code != 0 {
        throw ZlibError.Failed(code: Int(code))
    }
    bytes.removeLast(room - Int(length))
    return bytes
}

fn main() {
    let text = "the same words, and the same words again, and the same words".utf8Bytes()
    let packed = try! compressed(text)
    print("zlib \(version().string): \(text.count) bytes in \(packed.count)")
    print(String.fromUtf8Lossy(try! decompressed(packed, upTo: text.count)))
}
```

The package names the library, `linkedLibraries: [.library("z")]` (docs/05
§5.2.18), or its build script finds it (§5.6); or there is no library at the link, and `DynamicLibrary.open("libz.so.1")` looks the
functions up. `tests/compiler/codegen/interop-tests.sb` builds and runs the
example as it stands here.

What holds it together:

- **C's buffers are arrays.** `T[](adopting:count:release:context:)` makes
  an array of plain values of memory C allocated, nothing copied, which owns
  it from then on: its last release calls `release(context)`.
  `withForeignArray` lends C's memory as an array for a call, nothing released
  after, and what the call kept of it is moved to the runtime's own memory as
  it ends. Either is written in place while it alone holds its elements,
  copied while shared, and moved out before it grows (`runtime/arrays.c`'s
  foreign arrays, whose metadata is their own).
- **Pointers are lent.** `withCString`, `withPointer`, `withMutablePointer` and
  `Memory.withPointer` give a closure where something is, for as long as it
  runs; what C keeps is a `CString`, in memory of its own, or the program's
  `RawPtr`. Making a pointer is safe and using it is `unsafe`, and giving one
  to C is using it (S3225). A `CStr` safe code may read, so the closure lent
  one lets it go nowhere else (S3227, docs/02 §2.7).
- **A field has an address and an offset**, both of a `FieldPath`, which a key
  path written to a stored field is (#6504): `output.pointer(to:
  \.events.frame)` is C's `&output->events.frame`, and
  `MemoryLayout<wlr_output>.offset(of: \.events.frame)` its `offsetof`. The
  offset is a constant of the layout the type has on the target, a struct of
  `sable bindgen`'s as C has it, and nothing is read or made to find it. The
  path goes through fields of structs and elements of tuples; what has no
  address of its own — a computed or lazy property, a bit-field of a bound
  struct, a weak reference, a field of a class or of a `@packed` struct — is an
  error (S3682). A bound union's members are computed, all of them at its
  start: `p.pointer(to: \.value).cast(to: F64.self)`.
- **A function value is C's function and back.** `cFunction(f)` is the address
  of an entry of C's convention over `f`, which captures nothing (S3226): one
  in a program, whichever units and parts of units ask for it, as the linker
  keeps one of the entries they write (a shared library's is its own; and the
  linker may fold those of two functions of the same code into one).
  `CFunction.function()` is a closure over an address, its code compiled for
  the type: calling it costs a C call through a pointer. `CSignature`, which
  bounds both, is met by the function types C has and by nothing else.
- **A closure goes with a context.** One entry serves every closure of a type,
  and finds which by the context: an index and a generation in the runtime's
  table (`runtime/foreign.c`), never an address. So C calling a closure that
  was let go of — its place another's by then, or not — stops the program with
  a message, and runs nothing. `withCallback` lends one for a call, with
  anything captured, to this thread alone, which is checked; `CCallback` holds
  one whose captures are Sendable (S3236), callable from any thread until it
  goes. A call in progress as it goes keeps the closure until it returns. The
  closure's type has the context's `RawPtr<Opaque>` last, or first; one that
  has none there is refused as it is compiled (S3228).
- **A thread the runtime did not make** is taken up the first time it enters
  Sable, by an exported function or a callback: it gets an allocator's state
  and a task of its own (so that it is not the main task's, and what it spawns
  has a parent), kept for the next such thread once it ends. What it can reach
  was shared before C was given the function — a `CCallback`'s captures, and
  the globals, whose counts are atomic from the first time anything is given
  to C to be called on any thread (docs/02 §2.7).
- **A library stays open while anything of it is held**: a `DynamicLibrary`,
  a function value (which holds it in its context) or a `LibraryVariable`.
  `DynamicLibrary.open(name, staysLoaded: true)` never unloads it (POSIX's
  `RTLD_NODELETE`, a pinned module on Windows), for one that leaves exit
  handlers behind when closed and would crash the process as it ends (#1067).
- **Owners close once.** `OwnedFd` and `OwnedHandle` are `@noncopy`.

`OsString` (Sable.IO) is the system's own text: POSIX's bytes, or Windows'
UTF-16 as WTF-8, which the runtime converts both ways without loss
(`runtime/wide.h`). Paths, arguments and variables are given and taken as it,
and `Command` passes them on as they are.

A struct crosses by value with the fields C has, inline arrays of them
(`CFloat[4]`) among them (S3224).

Not here: C functions with `va_list`; unions and bit-fields; blocks;
`long double`. The interpreter calls no
C: a program it runs stops at the call, and a `comptime` block calls only a
`const fn` (S3220).

### Calling JavaScript

A program built for the browser (`wasm32-browser`, docs/05 §5.2.16) is a
WebAssembly module whose host is the page: it calls the page's functions and
is called back, through the same C calling convention, with nothing of
`Sable.Interop` needed. `examples/browser-canvas`, whole but for its
comments:

```sable
module Examples.BrowserCanvas

@extern("js", "env.requestFrame")
fn requestFrame()

@extern("js", "env.present")
unsafe fn present(_ pixels: RawPtr<U8>, _ count: I32, _ width: I32)

let width = 64
let height = 48

unsafe var pixels: U8[] = U8[](repeating: 0, count: width * height * 4)

unsafe var frames = 0

unsafe fn paint() {
    for y in 0..<height {
        for x in 0..<width {
            let at = (y * width + x) * 4
            pixels[at] = .truncating((x + frames) * 4)
            pixels[at + 1] = .truncating(y * 5)
            pixels[at + 2] = .truncating((x + y) * 2 + frames)
            pixels[at + 3] = 255
        }
    }

    pixels.withPointer { start in present(start, I32(pixels.count), I32(width)) }

    frames += 1
}

@export("js", "frame")
public fn frame(_ milliseconds: F64) {
    unsafe {
        paint()
    }

    requestFrame()
}

fn main() {
    unsafe {
        paint()
    }

    requestFrame()
}
```

and its page, `index.html`, imports the loader the build wrote beside the
module, gives the two functions, and starts it:

```js
import { load } from "./sable.mjs";

const context = document.getElementById("canvas").getContext("2d");
const program = await load("canvas.wasm", {
    imports: program => ({
        env: {
            requestFrame: () => requestAnimationFrame(time => program.exports.frame(time)),
            present: (pixels, count, width) => {
                const bytes = program.bytes(pixels, count);
                const clamped = new Uint8ClampedArray(bytes.buffer, bytes.byteOffset, bytes.length);
                context.putImageData(new ImageData(clamped, width), 0, 0);
            },
        },
    }),
});
program.main();
```

What holds it together:

- **An address is the page's to read.** A `RawPtr` crosses as the i32 it is
  on wasm32, an offset into the module's exported memory; `program.bytes`,
  `floats`, `ints` and `string` read there without a copy, for as long as
  the call lasts — the array may move once the program changes it, and the
  memory's buffer is replaced when it grows, so a view is made afresh each
  call, not kept. `withPointer` lends the address, as to C.
- **The program outlives `main`.** Its globals are made by `main` and never
  destroyed; each export the page calls enters as a C caller does
  (`sable_foreign_enter`), on the one thread there is.
- **What crosses is C's.** Integers, floats, `Bool` and pointers; an `Int`
  or an `I64` is a BigInt in JavaScript, an `I32` a number. A string or an
  object goes as bytes and an address, or as a handle the page keeps a
  table of — or, waited for, as text (below).
- **Every `@export` function is the module's.** On wasm32, `@export("c")` is
  exported too: the module's host is what calls it. An `@export` variable is
  not: only the C linked into the module sees it by its name.

#### Waiting for the page

What the page finishes later — a `fetch`, a timer, a user's answer, any
promise — is waited for by a task (#797), with Sable.Core's `JavaScript`,
which the browser's program alone has:

```sable
// The page: imports: { page: { fetchText: url => fetch(url).then(r => r.text()) } }
async fn readme() throws(JavaScriptError) -> String {
    return try await JavaScript.call("page.fetchText", "README.md")
}
```

- **`JavaScript.call(function, arguments...)`** calls the page's function,
  named as `@extern("js")` names one (`"page.fetchText"`, or the name alone
  in `env`), with the texts as JavaScript strings, and waits for the text of
  what it gives: what it returns, or what the promise it returns resolves
  with. What it throws or rejects with is thrown, a `JavaScriptError` with
  its message. The loader (`sable.mjs`) gives the program its import
  `sable.call`, which finds the function among the imports the page gave
  `load`.
- **`JavaScript.wait { handle in … }`** is the step below: the body is given
  the call's handle, an `I32`, to pass to the page through an
  `@extern("js")` function with the work it starts, and the page settles it
  once with `program.settle(handle, promise)` — or `program.resolve(handle,
  value)` and `program.reject(handle, error)` — when the work is done, as
  soon as within the body.
- **Text crosses as itself.** The program's arguments go as UTF-8, with
  their byte counts, which the loader decodes; what the page gives back is a
  string as it is, an object as JSON, nothing as "", anything else as
  `String` writes it, which the loader encodes as UTF-8 into room the
  runtime makes (`sable_page_room`) before it settles the call
  (`sable_page_settle`). Any of Unicode crosses, either way, a U+FEFF that
  text begins with too. What cannot be written as text (an object that
  refers to itself, or holds a BigInt) is thrown, as a rejection is; an
  answer with no memory left for it stops the program, as any allocation
  that fails does.
- **The task waits; the program returns.** A task waiting for the page parks
  in a wait list, as on a `WaitList`; when no task can run until the page
  settles a call or a sleeper is due, the executor goes back to the page,
  and the page's call into the program — `main`, an export — returns, the
  tasks staying where they suspended. Settling a call queues its task, and
  the loader runs the program on (`program.run()`, the runtime's `sable_run`)
  as the page's microtasks run: the tasks go on in the order the page
  settled their calls. A sleep is a `setTimeout` of the loader's
  (`sable_next_wake`). An async `main` returns to the page while it waits,
  and `program.ended` is its status once it has finished; `main` itself
  gives `undefined` then (docs/05 §5.2.16).
- **Not a continuation.** A cancellation does not end the wait: the work is
  the page's to stop, and the task goes on when the page settles it.
  `withContinuation` is for code that calls back on the program's side;
  only the page settles a call of its, between its calls into the program.

`tests/compiler/cli/browser-tests.sb` builds the example and runs it under Node
with a stand-in for `requestAnimationFrame`;
`tests/compiler/symbols/interop-symbols.sb` checks the names.
A binding of the DOM, WebGPU or Web Audio is a library of `@extern("js")`
functions and the imports its loader gives (SableLang/Platform#13, #14, #16).

### Calling C++

C++ is called through C (#315): `sable bindgen --cpp` reads C++ headers with
clang and writes two things, a Sable module and a C++ shim of `extern "C"`
functions over what the module binds, compiled with the library and linked
with the program. No C++ is written by hand.

*Two ways were weighed.* (a) Generating the shim and the Sable side from the
headers, for a subset; (b) calling C++ directly through clang's importer, as
Swift does. (b) reaches more — templates instantiated on demand, inline
functions, subclassing — but it puts clang's C++ semantics into the compiler
for good: its name mangling and the Itanium and Microsoft ABIs (`this`
adjustment, by-value classes with destructors, `vtable` layouts), clang's
libraries in the toolchain, and an importer kept in step with each clang.
(a) keeps the boundary C's, which the compiler and the runtime already speak
on every platform, needs clang only when the bindings are generated, and
leaves the C++ in a file anyone can read and step into. What it cannot do is
anything C cannot pass: (a) was chosen, and what it leaves out is below.

What crosses:

- **A class is a `final class` holding the object's address.** Its public
  constructors are `init`s (not a copy's or a move's, nor one C++ has deleted, nor
  any of an abstract class), its destructor the
  `deinit`, its methods and static methods the class's, `lowerCamel` named.
  An object made in Sable or returned by value is the Sable object's to
  destroy; one returned by reference or pointer is the library's, and the Sable
  object only names it (a pointer is an optional). A public base is a property,
  `asShapeSettings`, of the same object adjusted as C++ adjusts it.
- **A class counted intrusively** — one with `AddRef` and `Release`, as Jolt's
  `RefTarget` — is held by a count: each Sable object of it holds one, and
  `Release` replaces `delete`, so it lives while either side has it.
- **Overloads stay overloads**, by type and count; a parameter with a default
  gives the overload without it, and one whose type cannot cross is left to
  its default. Two that Sable would see as one (a `const` and a non-`const`
  method; an `int` and a `long` on Windows) are bound once.
- **An enum is a Sable enum** of its underlying integer, `@flags` when the
  headers give it an `operator|`, or `--flags <name,...>` names it: such a set
  holds any value. C++ may give another a value that is none of its cases (a
  constant of a newer version of the library, two put together): a function, or
  a static data member's, that gives one throws `CppError`, whose `value` is the
  integer, also where it is `noexcept` or there are no exceptions. A property's
  `get` cannot throw, so a field `kind` of an enum has its integer beside it,
  `kindRaw`, to read where the value may be no case; `kind` traps on one.
- **At the edge**, `std::string` and `const char *` are `String`, and a
  `std::vector` of numbers is an array, copied each way. A `const char *` that
  C++ returns is a `String?`, `none` where it is null.
- **A public field** of a number, a `bool` or an enum is a property, read and
  written where it is; one that is `const` is only read.
- **Static data members** are a function to read and one to write; a static
  object is named where it is, not copied.
- **A name that is taken** — one of Sable's, of the binding's own (`handle`), or
  of another method — has a `_` after it: `class String` is `String_`.
- **Exceptions never cross.** Each shim function catches what C++ throws and
  gives Sable its `what()` (or that it was no `std::exception`); the binding
  throws `CppError`. Headers read with `-fno-exceptions` throw nothing, and
  nothing but what gives an enum is `throws`; nor is a function that says
  `noexcept`, and one that says `noexcept(false)` is.

`--bind` names what to bind by qualified name (a namespace is all of it), so
that a large library's subset is bound and the rest only read; without it, what
the headers themselves declare. A name that nothing there has is an error. What is left out is listed at the end of the
module with why: templates (`Ref<T>`, `std::function`), operators, unions,
variables that are no class's, fields of any other type, functions of any number
of arguments, `static` or deleted, what a class has of a base that is not bound, pointers and
references to numbers, a `std::string &` or `std::vector &` a function may
write to, function pointers, `void *`, unbound types and private
ones, a class passed by value that has no copy, a method of an object that is
moved from (`&&`), a base a class has more than once, and subclassing a C++
class from Sable (a virtual method of Sable's). The shim and the headers must
be compiled with the flags the library was built with.
`tests/compiler/cli/cpp-bindgen-tests.sb` binds tests/cpp/shelf, compiles the
module and its shim and runs a program on them; examples/jolt-falling-boxes
drops boxes in Jolt Physics with nothing but its headers bound.

### Source layout

Each module is a directory of `lib/` (`lib/Sable.Collections/`), its files
all declaring `module Sable.Collections`. A file is named after the public
type it is of, `Deque.sb` or `BitSet.sb`, and holds with it the types that
are only used with that one, public or not; a family that is one concept
shares one (`Sequence.sb` has `Iterator`, `Sequence` and their async forms,
`Collection.sb` the collection protocols; `Channel.sb` has
`ChannelIterator`); free functions are in a file named for what they do
(`Print.sb`, `Interpolation.sb`); a large extension of a type for one feature is
`<Type>+<Feature>.sb` (`String+Sequence.sb`). `lib/Sable.Core/` is flat.
Declarations are internal to their module by default, so how a module is
cut into files changes nothing a program sees.

Each type is tested in Sable, by `@test` functions in
`tests/lib/<Module>/<Type>Tests.sb`, and each module's tests are run with
coverage counted in the module (`sable test --cover lib/<Module>
tests/lib/<Module>/`): `tools/stdlib-coverage.sh` holds every file to at
least 85% of its lines and 70% of its branches, or the floor recorded for
it in `tools/stdlib-coverage.thresholds` (CONTRIBUTING.md).

Outside the standard set, in the registry but team-maintained:

```
sable-ui            retained-mode UI, platform-native backends
sable-graphics      a thin Vulkan/Metal/D3D12 abstraction
sable-db            the query layer: a query builder and migrations
```

The clients are in [SableLang/Clients](https://github.com/SableLang/Clients),
`sable-db` among them, one package for each, so that a program builds only
those it uses (SableLang/Clients#2). Their modules have no `Sable.` prefix,
which is the standard library's:

```
sable-postgres      PostgreSQL          sable-redis         Redis
sable-sqlite        SQLite              sable-mqtt          MQTT
sable-mysql         MySQL               sable-amqp          AMQP
sable-sqlserver     SQL Server          sable-kafka         Kafka
                                        sable-kubernetes    Kubernetes
```

The server and the client of its real-time hubs are packages there too.

### Naming conventions

- Types: `UpperCamelCase`. Protocols: `UpperCamelCase`, adjectival where it
  reads well (`Comparable`, `Sendable`) and nominal where it does not
  (`Collection`, `Iterator`).
- Members: `lowerCamelCase`. Cases: `UpperCamelCase`.
- Mutating/non-mutating pairs: `sort()` / `sorted()`, `reverse()` /
  `reversed()` — Swift's rule, which is the clearest one anybody has.
- No Hungarian notation, no `I`-prefix on protocols, no `_` prefix for private.

## 6.5 Derivation

Sable has no macros (docs/01 §1.6). `@derive` covers the conformances the
standard library defines:

```sable
@derive(Equatable, Hashable, Comparable, Serializable, Debug, Arbitrary, Copy)
struct Point { var x: I32, var y: I32 }
```

Derivation is implemented as compiler-known conformance synthesis against the
always-present `FieldDescriptor` metadata, not as source generation. It
composes with generics (`@derive(Equatable)` on `Pair<T, U>` yields a
conditional conformance `where T: Equatable, U: Equatable`).

`Serializable` writes a struct as an object of its fields, an enum as its
case's name (a `@flags` enum as the integer it is, any set of its bits read
back), and a union's case tagged externally (`{"Circle": {"radius":
1}}`, a case that carries nothing as its bare name) unless the type says
otherwise; a payload of one unlabeled value is that value, of labeled
values an object, of several unlabeled ones an array. `@serialize` tunes
it, every option checked where it is written:

```sable
@derive(Serializable)
@serialize(renameAll: .SnakeCase)   // or .CamelCase, .PascalCase, .ScreamingSnakeCase, .KebabCase, .ScreamingKebabCase
struct Account {
    var userName: String            // "user_name"
    @serialize(rename: "id")
    var accountNumber: Int
    @serialize(key: 3)              // the integer 3 in CBOR and MessagePack, "3" in the others
    var region: Int
    @serialize(skip)                // never written, whatever its type; its initial value when read
    var session: String = ""
    @serialize(defaulted)           // its initial value when the key is missing
    var retries: Int = 3
    @serialize(skipNone)            // no key where it is none, rather than a null
    var nickname: String?
    @serialize(flatten)             // its members among this struct's own
    var contact: Contact
    @serialize(flatten)             // a map: whatever keys are left over
    var extra: Dictionary<String, Int>
}

@derive(Serializable)
@serialize(tag: "type")             // internally: {"type": "Click", "x": 1, "y": 2}
union Event {
    Click(x: Int, y: Int)
    Idle
}
// @serialize(tag: "t", content: "c"): adjacently, {"t": "Text", "c": "hi"}

@derive(Serializable)
@serialize(untagged)                // the payload alone; read as the first case it decodes as
union Id {
    Number(Int)                     // 3
    Name(String)                    // "x"
    Unknown                         // null: one case at most carries nothing
}
```

`renameAll:` takes a name's words apart: one starts at an upper-case letter of
any alphabet, and upper-case letters one after another are one word, the last of
them starting the next where a lower-case letter follows. `userID` is `user_id`
and `HTTPServer` is `http_server`. `.CamelCase` and `.PascalCase` change the
first word alone: `HTTPServerID` is `httpServerID`. The compiler calls
`NamingPolicy.apply`, so a derived type's keys are those it gives; two fields
that come to one key are an error (S3071).

A property's key is its own name, also where its value is kept in storage of
the compiler's (`field`, `willSet`, `didSet`). A `lazy` property is left out:
its value is made when it is first asked for, which a value being written
cannot do, so it is neither written nor read, and one read back makes it anew;
`@serialize` on one says nothing but `skip` (S3071).

A field's key may be a number, as COSE, CWT and CTAP2 have theirs:
`@serialize(key: 1)`, negative ones too. CBOR and MessagePack write the integer
and look for it, not for the text of its digits; a format whose keys are text has
the digits. A conformance by hand says the same with a `FieldKey`, which
`encodeField`, `field` and `hasField` take. This is the one spelling for a field
with a number. It is `key:`, not `number:` or `tag:`, because the number stands
exactly where the name does, in place of it (so not beside a `rename:`), and
`tag:` is taken by unions; a derived Protocol Buffers message, whose field
numbers are its keys too, would read the same option rather than one of its
own. The two kinds of key are not one: a `SerializableKey` is a value of a
map, worked out as the map is written, while a field's key is part of the type,
known as it is compiled. What they write is the same, though, so a `[Int: V]`
reads a struct of numbered fields, and the struct what a `[Int: V]` wrote.

Where a key is a name, an integer key of CBOR or MessagePack goes by its digits: a
`[String: V]` has the key 5 as `"5"`, and a field `@serialize(rename: "5")` reads it,
though what it writes is the text. The integer 5 and the text `"5"` are still two
keys, which a map may both have: the field is the text then, and a dictionary, or
whatever else reads the map whole, throws `InvalidValue` rather than keep one of the
two values. A flattened map beside a field with a number has the text of its digits,
which is not that field's: `excluding(_:)` takes the fields' `FieldKey`s. A `CborValue` or a `MessagePackValue` keeps them apart.

MessagePack has a second form of a struct, an array of its fields' values with no
keys, which rmp-serde and MessagePack-CSharp write unless told otherwise:
`MessagePack.encode(value, structs: .Arrays)`, read by `MessagePack.decode` as it
is. The derived conformance gives the decoder each field's place, from 0 in the
order they are declared, beside its key (`FieldKey.place`), and tells the encoder
of a `skipNone` field it leaves out (`omitField`), which is a null there. A
field's number is its key, not its place. A flattened field is an error in that
form, and an untagged union reads an array as a case's struct only where
`structs` says so.

A field that is none is written as a null. One that is `skipNone` is left out
instead, as is every optional of a struct that is `@serialize(skipNone)`
itself, but one that is `defaulted`: read back, that would be its initial
value, so asking for both on one field is an error (S3071), as `skipNone` on a
field that is no optional is.

A missing optional reads as none; unknown keys are ignored, unless decoding is
asked to refuse them: `rejectUnknownMembers` — of the format's options (JSON's
`ParseOptions`, `YamlOptions`, `TomlOptions`, `CborOptions`,
`MessagePackOptions`), which every function that reads takes as `options:`, and
an argument of `Csv.decode` — throws `SerializeError.UnknownMember`, with the path, for
the first member of any object in the value that no field read. Of CSV it is a
column of the header that none of the records read; read one at a time, a
column that nothing read where the record has something in it. XML has no such
option. What is
flattened is anything written as a struct or a map — a derived struct, an
internally or adjacently tagged union, a dictionary, a type parameter's value,
which is asked as it is encoded — and a field of another type, or one that
would write a key twice, is an error where it is declared (S3071), as are two
fields or two cases of one key. A type parameter's value that is written as
anything else, an externally tagged union's case among it, is `InvalidValue` as
it is encoded, since nothing could read it back. A key that
only the value tells — a dictionary's, or a type parameter's field — that the
struct around it has too is `InvalidValue` as it is encoded, in every format:
a map of keys from outside cannot replace the struct's own fields.

A conformance, derived or not, is generic over the format:
`encode<E: Encoder>(to encoder: E)` and `static decode<D: Decoder>(from
decoder: D)`. An `Encoder` is told a value's parts in order (`beginStruct`,
`encodeField`, …, `endStruct`), with counts for formats that write them first;
a `Decoder` is a value that can be asked for its parts, as decoders, more than
once, which is what lets an untagged union try its cases. A format conforms
to both and serves every type. In JSON a struct and a map are objects, bytes a
base64 string, a `Duration` its whole nanoseconds and a `UtcDateTime` an ISO
8601 string in UTC (`"2026-11-17T09:05:03Z"`), which every format has but
MessagePack, where it is a timestamp (`encodeDateTime`). A `Date`
(`"2026-11-17"`), a `TimeOfDay` (`"09:05:03"`) and a `LocalDateTime`
(`"2026-11-17T09:05:03"`) are ISO 8601's strings with no offset, an
`OffsetDateTime` one with its offset, and a `ZonedDateTime` RFC 9557's, with
its time zone after it; a year that is not from 0 to 9999, which RFC 3339 has no
form of, is refused in all of them, written and read (a timestamp has any).


Bytes are a `U8[]`, wherever one is: a field, in an optional, an array or a
dictionary. CBOR and MessagePack write its bytes, YAML `!!binary`, and JSON,
TOML, CSV and XML base64; a schema says the same (`describeBytes`). A sequence
of numbers is read as one too. An array of any other type is a sequence, and a
`Set<U8>` is one: `encodeArray` and `decodeArray` of `Serializable`, which `U8`
has of its own, are what an array asks its elements' type.

A map's key is a text or an integer: a `SerializableKey` says which
(`serializedKey`, a `SerializedKey`) and what key a text is
(`fromSerializedKey`). The integers, `Bool`, `Char`, `String`, `UUID`,
`Version`, `Url`, `IpAddress` and Sable.Time's dates and times are, and an enum
that is `Serializable` is one for saying so, `enum Color: SerializableKey`: its
key is the one scalar it writes, so its case's name as renamed. A format whose
keys are text has an integer's digits, `{"1": …}`. CBOR and MessagePack, whose
keys may be any value, have the integer: RFC 8949 §5.6 and the MessagePack
specification ask for nothing else, and serde's ciborium and rmp-serde write a
map of integers so, as .NET's and Go's libraries do; a key written as text there
is another key to them. Both are read, the integer and a text of its digits. An
integer past 64 bits is a text everywhere, and so is any scalar that is not an
integer. A key that is none of the type's is `InvalidValue` at the
entry.

`Validatable` (Sable.Validation) is made from a struct's attributes: each
attribute of a field that is none of the language's, nor a source
generator's, nor the program's own, is a rule, a method of `FieldRules` by
its name called with its arguments, in order, on the rules of that field.
`@sensitive`, the language's, is one too: `sensitive()`.

```sable
@derive(Validatable)
struct Signup {
    @notEmpty @email
    var email: String           // r.field(\.email).notEmpty().email()
    @range(18...) @message("You must be an adult.")
    var age: Int                // r.field(\.age).range(18...).message("…")
    @equal(\.email)
    var again: String
}
```

The arguments are bound where they are written, so an error in one is
reported there, and a program's own rule, an extension's method, is an
attribute as the library's are. A name that is no rule of a field of that
type is S3092. What no attribute says is written in `moreRules`: `validate` is
the library's, and a type that writes its own is S3023, as it would be passed
over wherever the rules are run without it, as another's field or by
`validatedOptions`.

`BitPackable` (Sable.Serialize.BitPacking) is a struct's fields in the order
declared, each as its type packs itself, or as its `@bits(…)` says: the arguments are
a precision of the field's type, bound where they are written, as the first
of its own `pack` and `unpack`.

```sable
@derive(BitPackable)
struct Player {
    @bits(.Ranged(0...100))
    var health: Int                     // health.pack(.Ranged(0...100), into: &writer)
    @bits(.Quantized(-512...512, bits: 16))
    var x: F32
    @bits(.SmallestThree(bits: 10))
    var turn: Quaternion
    var name: String                    // name.pack(into: &writer)
}
```

It makes `pack(into:)`, `static unpack(from:)`, and the two against a
baseline, `pack(into:against:)` and `static unpack(from:against:)`, which
send each field against the baseline's: a bit for one that packs alike,
and one for sixteen elements of an array that do.

Conformances defined outside the standard library are written by source
generators (docs/08). A package declares a `@generator("name")` function, and
any package that depends on it can write `@name` on a type to get the
generated code.

## 6.6 Error ABI

`throws(E)` lowers to:

- One result of three parts: whether it threw, the return value, and the
  error (`{ i1, i64, ptr }` for an `Int`). LLVM's C convention gives a small
  one back in the ordinary result registers, a larger one in memory. No
  register is set aside for the error, as Swift's `swiftcc` does.
- A test of the first part and a branch at the call site, which is
  predictable where nothing is thrown.

No unwinding tables, no landing pads, no `__cxa_throw`. A throw is a return.
This is why typed throws are cheap enough to use everywhere, and why Sable does
not need a separate `Result`-returning convention for performance-critical code.

Panics (`fatalError`, a failed `precondition`, `todo()`, `unimplemented()`,
`Optional.expect` — lib/Sable.Core/Assertions.sb) do not unwind either: they
print `fatal error: ` and the message, the caller's place, a backtrace with
`SABLE_BACKTRACE` set (each frame by its line in a `-g` build), and call `abort()` — or
run the program's panic hook in place of the report (`Panic.setHook`, Sable.Diagnostics).
On macOS the message and the place are also in the crash report the system writes, as its
`asi` (the annotations of the program's `__DATA,__crash_info` section, `trap_note`), for a
program whose standard error nobody reads.
An error that leaves `main` is reported the same way, as `uncaught error: `, and ends the
program with status 1. Supervisors and test harnesses that must survive a
panic run the code in `Task.catchingPanic { … }` (SYNTAX.md §18): the
runtime's `sable_panic_catch` sets a place to go back to (`_setjmp`, or on
Windows `setjmp` with the frame cleared so that `longjmp` unwinds nothing),
and a trap with a place in the source goes back there instead of ending the
program. The frames between are dropped, what they held leaked; the
thread's exclusive accesses, release nesting and epoch pin are put back. A
task's step, a parallel loop and a closure C calls are barriers a trap goes
back past to no place set outside them. WASI has no such place: there the
closure runs and a panic in it is reported as not caught.

A value a type of the library had lent by `inout` as the panic came is lost:
the frame it was moved to is leaked, whatever the body had put in it. The type
never reads what it was moved from (#3131):

- An array whose elements were lent (`withMutablePointer`, `parallelModify`)
  is empty.
- A lease of an `ObjectPool` or an `AsyncPool`, and a `ThreadLocal`'s value,
  trap when they are read. The pool lends the lease's object to no one after:
  it makes another. An `AsyncPool` may count the lost one still, and so have
  room for one fewer, unless the lease is given to its `discard`.
- A `Mutex`, an `RwLock`, a `ConcurrentDictionary`'s shard and a
  `MemoryCache`'s stay locked: a thread that comes for them waits for ever,
  and the lock and what it guards are leaked as their owner goes.
- What `withForeignArray` lent is C's still: a copy of the array the body kept
  outside refers to C's memory, as the call's end did not come. The function
  is `unsafe`, and its body is not to panic into a `catchingPanic` around it.

A collection is whole after a caught panic in the change of one of its
elements: it counts, finds and iterates what it has, and takes more. What
became of the element is one rule (#6356):

- A value that had to be taken out for the change is gone, with its key. That
  is a value of a `Dictionary`, an `OrderedDictionary` or a `SortedDictionary`
  that holds a reference, and any of a `WeakKeyDictionary`, one of whose fields is changed by way of `d[key]!` (`d[key]!.n +=
  1`), and of an `OrderedDictionary` by way of `d[key, default: x]` as well.
  An `OrderedDictionary`'s other entries keep their order.
- Any other is still there, holding what it did before, or what the change had
  made of it by then: a value that is its bits (`counts[key]! += 1`), the
  element of an array, a `Deque`, a `SmallVec` or a `SlabPool`, an optional's
  value, and what a `modify` closure is given.

A `Tensor` whose elements were lent (`withMutableView`), and an array lent as
one (`withTensorView`), has them all, those the body had written changed. A
closure that throws comes back through the function that called it, so nothing
is lost, and what it had changed is changed.

## 6.7 Concurrency runtime

- **Cooperative thread pool** sized to the core count, with work stealing:
  a Chase–Lev deque per worker and priority band, a global injection
  queue, workers parked on a condition each, and one heap of timers that
  whichever worker looks for work serves. `SABLE_WORKERS` sets the size;
  0 runs every task on the main thread, in a deterministic order, and what is
  no whole number from 0 to 4096 is said on standard error and leaves the
  default. (See docs/04, "Async, as implemented".)
- An I/O reactor — kqueue, epoll, an I/O completion port, or poll() for
  WASI preview 2's sockets — which the
  parked worker waits in until the earliest timer: a task waiting for a
  socket, a child's pipe, its end or a signal suspends, and no worker blocks.
  While none is parked, every thread that runs tasks (the main thread, with no
  pool) looks at it after every 64 of them, or as many `Task.yield()`s that
  found nothing else to run. Work that must block runs on a
  blocking pool (`Task.blocking`); so do the runtime's own jobs, a file's
  read or write for `AsyncFileHandle`, whose task waits for an event the
  job sets once it is done, as for a socket (runtime/io.c; no system has a
  readiness for files; IOCP needs a handle opened overlapped, and io_uring
  is yet to be measured against the pool). On WASI, with no thread to give it to, the job is done at once.
  All of it is in one queue and begun in the order it was asked for.
  (See docs/04, "Async, as implemented".)
- Timers on Windows are as fine as the system's tick: a wait of 1 ms takes
  15.8 ms (the median), as in .NET. They are kept so. A high-resolution
  waitable timer waits 1.6 ms for it, and costs an idle program nothing, as
  it is set only while a deadline is waited for. But a completion port takes
  one only through calls of `ntdll` that are not documented
  (`NtAssociateWaitCompletionPacket`), or from a thread more that two
  switches lead through; it is set and taken back by two system calls more at
  each wait with a deadline, of which a server has one for each read with a
  limit; and a program that looks for something every millisecond would wake
  640 times a second in place of 64 (2.5% of a processor in place of 0.5%).
  Nothing in the library needs it: what paces QUIC's packets sends all that
  came due while its timer was late (`QuicCongestion.pace`).
- Tasks are heap-allocated with a growable stack segment chain; `async`
  functions are compiled to state machines so a suspended task costs only its
  live state, not a full stack. (As built: frames on a bump-allocated slab of
  chunks per task; each frame also has a drop function, so a task that can
  never go on is destroyed as the program ends rather than leaked.)
- Actors own a serial executor: a lock-free inbox and a queue its holder
  keeps. A call from outside the actor hops onto it — taking it at once if
  it is free, waiting its turn otherwise — and back after; a call inside
  it, or to a `nonisolated` member, does not hop. Actors are reentrant at
  their suspension points: a task suspended inside an actor's method lets
  the actor go, so other calls run meanwhile, and takes it again before it
  goes on — so what the method read before an `await` may have changed
  after it. `@MainActor` code runs on the main thread, which runs the
  program's entry. Values crossing into or out of an actor are Sendable,
  and counted atomically from then on (docs/02 §2.7).
- Structured concurrency: a task spawned from another is its child — it is
  canceled with its parent and keeps it from finishing until it has — and a
  group's children, and an `async let`'s, are awaited before their scope
  ends, so none outlives it. `Task.detached` is the one escape. (Planned: the
  type system enforcing it too — a child task's handle cannot escape the
  `withTaskGroup` scope, which falls out of root inference.)
- Cancellation is a flag per task, set down through its children, which runs
  the task's cancellation handlers and wakes a sleep it is in; the task stops
  where it asks.
- Waits on state are wait lists (Sable.Core's `WaitList`): a task parks in
  one and is woken, with every other or alone (the first), by whatever
  changes the state, then looks again. Parked inside an actor's method, it lets the actor go only once it
  is in the list, so no wake is missed. A park may be cancellable — the
  task's cancellation takes it out of the list and wakes it, and a task
  canceled already does not park — which is how a channel's blocked send
  or receive gives up; and it may be made against a ticket, the list's count
  of wakes, taken before the look at the state: a wake since then ends the
  park at once, so state guarded by a lock rather than an actor (an
  AsyncStream's, which any thread yields to without waiting) misses none
  either. Both are decided as the task suspends, under the lock a wake and
  a cancellation take.
  So every wait of the library ends with the task's cancellation, an
  `AsyncSemaphore`'s and an `AsyncMutex`'s too: they throw
  `CancellationError`, and those that wait behind keep their order.
- Priorities are inherited by children and order the run queues, by band. A
  lower band waits while a higher one has tasks ready, but not for ever: every
  64 tasks a worker takes (the main thread, with no pool), a lower band that
  had one waiting then and at the time before is where it looks next, each
  lower band in turn. `Task.yield()` lets every task queued of its priority or
  a higher run first.
  A task waiting for a lower-priority one escalates it, what it waits for
  and its children, so it does not invert; one waiting for its group's next
  child, or for the group to end, escalates the group's children, and those
  it adds to the group afterwards; one waiting for an actor escalates the
  task holding it. One escalated as it waits for an actor escalates the
  holder too, and is handed the actor before those of its old band.

- **A library's own executor** (runtime/executors.c, Sable.Core's
  `LocalExecutor`) runs the tasks started on it where and when the code that
  has it says: a frame loop's coroutines, an interface's handlers. See below.

- **Epochs** (runtime/epochs.c) free what a lock-free collection unlinked
  once no thread can be reading it, as Rust's crossbeam-epoch does: an
  operation pins its thread (`Runtime.epochPin`, a store and a fence on the
  thread's own state) before it loads the collection's shared pointers, and
  unpins with no suspension between; a block of raw memory unlinked is
  retired with the global epoch of then; the epoch moves on only once every
  pinned thread has pinned in it, and a block is freed two epochs on. Every
  so many pins a thread frees what has waited long enough.
  `MemoryStatistics`' `blocksRetired` and `blocksReclaimed`, and
  `SABLE_STATS`, count them. `ConcurrentQueue` is a list of ring segments
  (.NET's design, Vyukov's ring), each slot claimed by one compare-and-swap,
  a lock taken only to append a segment, the segments left behind retired
  so. The interpreter, one thread, frees what was retired as it unpins.
- **The concurrent collections share one set of operations** (#3271).
  `drain()` takes all there is, `removeAll()` drops it, a `for` loop goes
  through a copy; the copy is `toArray()`, or a dictionary's `snapshot()`.
  Several go in with `enqueue(contentsOf:)`, `push(contentsOf:)` and
  `add(contentsOf:)`, and out with `dequeue(upTo:)`, `pop(upTo:)` and
  `take(upTo:)`. What goes into a queue or a stack at once stays in a row.
  A dictionary has none of these two: its operations are atomic a key at a
  time, so a loop is the same. `update` and `getOrInsert` take closures that
  throw, and `remove(_:where:)` and `update(_:_:)` do .NET's `TryRemove` of a
  pair and `TryUpdate`.

### A library's own executor

```sable
import Sable.IO

final class Door {                       // of the frame's: not Sendable
    var height = 0
}

final class FrameLoop {
    let executor = LocalExecutor()
    let frames = WaitList()
    var time: F64 = 0

    // The waits are the library's own, made of a WaitList.
    fn nextFrame() async throws(CancellationError) {
        await frames.parkCancellably()
        try Task.checkCancellation()
    }

    fn seconds(_ duration: F64) async throws(CancellationError) {
        let end = time + duration
        while time < end {
            try await nextFrame()
        }
    }

    fn turn(after passed: F64) {
        time += passed
        frames.wakeAll()
        executor.runReady()
    }
}

let loop = FrameLoop()
let door = Door()
let tasks = LocalTaskGroup(on: loop.executor)
_ = tasks.start {
    try await loop.seconds(2)
    let text = try await AsyncFileHandle(taking: File.open("door.txt")).read(upTo: 10)
    door.height = text.count             // on the loop's thread again
}
loop.turn(after: 0.016)
tasks.cancelAll()                        // as the door goes: its waits end …
loop.executor.runReady()                 // … and its defers run, here
```

**Where a task runs**

| code | runs |
|---|---|
| the task's closure, and the `async` functions it calls | in `start`, up to the first wait; then in `runReady()` |
| what it awaits elsewhere (a file, a socket, a sleep, another task) | there; the task goes on in the next `runReady()` |
| an actor's method it calls | on the actor, taken at once if it is free; if it waits in there, on a worker; back in the next `runReady()` |
| a method of the actor that has the executor, or `@MainActor` code where the main actor has it | in `runReady()`, as the code that calls that is on the actor already |
| `async let`, a group's `spawn`, `Task.spawn`, `Task.blocking` in it | as anywhere: on the workers, their captures Sendable |

**Why it is safe.** `start` takes a closure that is not `@Sendable`, so nothing
of what it captured may be reached from two threads at once. It is not: the
executor is a plain class, which the compiler lets no other task, thread or
actor have (S3236, S3207, S3211); a task's body is resumed in two places
only, `start` and `runReady()`, both called by who has the executor, one task
at a time; a wake from another thread puts the task in the queue, under a lock,
and runs nothing; and while a task is in an actor's method, on a worker, only
that method's code runs, which was given what is Sendable. The task's handle is
Sendable, and so is all it gives. What the compiler does not see (an executor in
a `Mutex`, `unsafe`) stops at a check: while tasks are unfinished, only the
actor or the task that started them may start or run any.

**What was decided**

- *`runReady()` in a task of the same executor* traps: it would run others in the
  middle of that one. Another executor's may be run there.
- *A turn* runs those ready as it is called and those that these make ready, so
  that a task waiting for another's value goes on with it. `Task.yield()` is
  until the next turn, and so is a wake from another thread while the turn
  runs, which so comes to an end. A wait for the next frame is a `WaitList`
  woken once a frame: a loop of them goes round once a frame, however often
  `runReady()` is called.
- *A task that finishes elsewhere*, as the last task it made does, after its own
  code, is said to the loop as one made ready is: `hasReady` is true until the
  next turn, and `arrivals` is woken. A loop that runs turns until
  `task.isFinished` so may wait between them.
- *`start` in a task of it* runs the new one at once, in the middle of that
  one, as it does in any code. It is a call: in a checked build an access in
  progress around it is one for the task too (docs/02 §2.3).
- *Whose child it is*: nobody's. The code that starts it does not wait for it and
  its cancellation does not reach it; an owner's `LocalTaskGroup` does. It has
  the priority and the task-locals of the code that starts it, as a child has.
- *Priorities* do not order the queue, which is in the order tasks became ready; a
  task's own children have its priority on the workers.
- *Letting go of the executor* cancels its tasks and runs a last turn, so that
  the waits a cancellation ends do, and `defer`s run, there. A task that waits
  all the same never goes on; what it holds is given back as the program ends.
  A `LocalTaskGroup` keeps its executor; letting go of the group cancels its
  tasks, which end in the next turn.
- *Blocking for such a task* where it would have to run cannot end. The program's
  own task awaiting it, with nothing else to run, stops the program ("every
  task is waiting"), and `Thread.blockOn` on a worker or in a task traps as it
  does always; a thread of the program's own blocked on it waits for ever. Await
  it from another task, or run turns until `isFinished`.
- *A trap in a task* is a trap: it ends the program.
- *Knowing that something is ready*: `hasReady`; `arrivals`, a `WaitList` woken as
  a task is made ready and none was; and `waitUntilReady()`, which waits for it.
  A system's own loop that sleeps is woken by a task that waits for `arrivals`,
  with its `ticket` taken before `hasReady` is asked, so none is missed.
- *`SABLE_WORKERS=0`, WASI and the interpreter*: the same, but the other tasks have
  only the main thread, and run while the program's own task waits: a loop
  awaits something once a turn (`await Task.yield()`) for these. Sleeps and
  sockets are looked at in each `runReady()`.
- *Allocations*: a wait allocates nothing; a start, the task and its frames.

### Threads, locals and parallel loops

`Sable.Concurrency`'s, over runtime/parallel.c.

- **Threads.** `Thread.spawn(name:stackSize:priority:)` starts one of the
  system's, and gives a `JoinHandle<T, E>`: `join()` and `join(within:)`
  block, `await value()` suspends, `isFinished` and `detach()`; what the body
  throws, the join throws, and a trap stops the program as on any thread.
  Where the system has no thread to give, `spawn` traps with its reason, and
  `trySpawn` gives none. A
  thread ends by returning, and a program waits for every one it started,
  joined or not, as it does for its tasks (so a detached one runs to its end;
  .NET's foreground threads). What the library does every so often for as long
  as the program runs, as exporting its metrics, keeps no program going: its
  sleep ends as main has returned, for it to be done a last time. What its closure captures is Sendable, and
  shared as a task's is. `Thread.current` (`id`, `name`: the main thread's is
  `main`, a worker's `sable-worker-N`), `sleep`, `yield`, `park` and `unpark`
  (one token a thread), `availableParallelism`: the processors the process is
  bound to and the time it may have of them rounded up, by its control groups'
  quota on Linux and the cap of its job object's CPU rate on Windows, which is
  also how many workers the pool has. A stack is at least 256 KiB; a priority is a
  hint (a quality-of-service class on Apple's systems, a nice value on Linux),
  which `Thread.setPriority` gives the calling thread too (below).
- **Topology and placement** (runtime/topology.c). `ProcessorTopology.current`
  is the machine as the system describes it: each `LogicalProcessor` (id,
  core, socket, NUMA node, efficiency class and `CoreKind`), `cores` with
  their SMT siblings, `nodes`, the `ProcessorCache`s and the processors each
  is shared by, and `performanceProcessors`, `efficiencyProcessors` and
  `onePerCore(of:)` to choose from. macOS gives it by `hw.perflevel*` (which
  processor is of which level it does not say: the efficiency cores are taken
  to be numbered first, as XNU numbers them), Linux by
  `/sys/devices/system/cpu` and `/sys/devices/system/node` (a core is the
  processors of one `core_cpus_list`, since clusters may each number their
  `core_id`s from 0, #2017; a hybrid Intel's kinds are from
  `/sys/devices/cpu_core` and `cpu_atom`, an ARM's from `cpu_capacity`; a test
  has another tree read in place of `/sys` with `SABLE_SYSFS`), Windows by `GetLogicalProcessorInformationEx` (a
  processor's id is its group's number times 64 and its own); WASI, and a
  system that says nothing, a core per processor, alike, with no caches.
  The calling thread's `Thread.priority` and `setPriority`, `affinity` and
  `setAffinity`, each a `Bool` of whether the system did it. They are that
  thread's alone: one it starts, and the pool, begin with the processors the
  process was started with, those `processorCount` counts, and its priority.
  Linux, whose threads begin as the one that starts them, is asked for that as
  each begins, and lets a thread that a slowed one starts be no quicker
  without `CAP_SYS_NICE` (or a high enough `RLIMIT_NICE`): there the main
  thread is slowed after the first task, or not at all.

  | | priority | affinity |
  |---|---|---|
  | macOS | a QoS class (`pthread_set_qos_class_self_np`), which is also what places a thread on performance or efficiency cores | none: affinity tags only group threads, and Apple's processors ignore them; `setAffinity` is false |
  | Linux | a nice value, `Lowest` `SCHED_IDLE` too; less nice only with `CAP_SYS_NICE`; no real-time policy | `sched_setaffinity`, within the control group's processors |
  | Windows | `SetThreadPriority`, and power throttling (EcoQoS) for `Lowest`, none for `High` and above | `SetThreadGroupAffinity`, within one processor group |
  | WASI | none | none |

  `WorkerPool.configure(reserving:priority:processors:)` places the pool: as
  it starts it has a worker for each processor given (or each it may use),
  less those reserved, at least one — `SABLE_WORKERS` wins — and false says
  that will not be so (started already with another count, or no pool).
  Each worker takes the priority and the processors, all of them, not one
  each, as it next looks for work (a generation it compares, a load in the
  loop it runs), so a configure before the first task places every worker
  before it runs one. The blocking pool is not placed. The interpreter keeps
  a thread's priority without telling the system, binds nothing, and has
  no pool.
- **A thread and tasks.** A thread has a task of its own to be running, as one
  C made has (§6.4, "Calling C"): the tasks it spawns are that one's children,
  which no one waits for or cancels once the thread ends. `Thread.blockOn`
  runs an async body as a task and blocks until it has finished; it traps on a
  worker, and on the main thread but where the program's own task runs, whose
  loop it then runs meanwhile. A worker that blocks in a join keeps a core
  from other tasks: async code awaits `value()`. With `SABLE_WORKERS=0` tasks
  run on the main thread alone, so a thread that blocks on one while the main
  thread blocks in a join waits for ever.
- **Scopes.** `Thread.scope { s in s.spawn { … } }` ends once every thread
  spawned on `s` has, whether its body returns or throws, so a thread may use a
  `var` of the function around it where it is. The compiler holds that `var`
  to be the one thread's alone (`ScopeChecker`, S3236): it is the calling
  function's own, the thread is spawned in the scope's own closure and not in
  a loop, nothing else in the scope mentions it, and no other closure of the
  function does. It refuses more than Rust does: threads that only
  read a `var` share it by a `let`, and the scope uses it again only once the
  scope has ended, not once the thread is joined.
- **`ThreadLocal<T>`** is a place in a table each thread's state has: a get is
  the thread's state, from the register the system keeps it in, two loads and
  a compare. Values are made when first asked for, and destroyed as the thread
  ends, the last made first, before a join returns; as the thread C made ends;
  and, for the main thread and the pool's, as the program does, once no task
  runs. `withValue` takes a closure that cannot wait, so that no value is held
  across an `await`, after which a task may be on another thread; `value` is a
  copy, there only where the value is Sendable. There is no `@threadLocal static var`: a `static let` of a
  `ThreadLocal` is one.
- **`TaskLocal<T>`** is bound by `withValue` for as long as its body runs, by a
  node put before the running task's others, which its children begin with:
  a task is given its parent's list as a pointer, which is all it costs, and
  nothing where the list is empty. The nodes are counted, and last as long as
  a child that has them. A detached task and a thread begin with none; a
  worker in a parallel loop has those of the task that began it.
- **Loops.** `parallelFor`, `parallelForChunks`, `parallelInvoke`, and
  `parallel`'s operations are run by the thread that begins them and by the
  workers that come: a loop is put where a worker that finds no task finds it
  (`sable_thread_loop`), and what is left of it handed out a chunk at a time —
  a fixed part of what is left, so a few large ones and then smaller — until
  none is. Nothing is queued, so a loop no worker has time for, or one in a
  loop, is done by its own thread, which waits at the end only for workers in
  a chunk: none waits for one that waits for it. A worker runs its chunks as a
  child of the task the loop was begun in, so `Task.checkCancellation()` in a
  throwing body ends the loop with the task. The first error ends it: no more
  chunks are handed out. `degree` is how many threads at most, `grain` the
  least a chunk has. A thread whose last loops were each over in some
  microseconds wakes no worker for the next until that has gone on for ten.
  With no pool (`SABLE_WORKERS=0`, WASI without threads, the interpreter) a
  loop is run in order by its thread.
- **`parallel`** on an array or a range of `Int` gives `map`, `filter`,
  `compactMap`, `flatMap`, `forEach`, `reduce`, `sum`, `min`, `max`,
  `count(where:)`, `first`, `contains`, `allSatisfy`, `sorted`: each an
  operation of its own, whose result is not parallel. Results are in order;
  `unordered` gives them as they are made. Chunks are the same each time and
  combined in order, so a sum of floats is the same for a degree.
  `array.parallelModify`, `parallelModifyChunks(of:)` and `parallelSort` change
  the elements where they are, with no copy of an array that is no one else's;
  a chunk is a class whose every access is checked, a sequence of its
  elements that can be filled, copied into and sorted, and which is empty once
  its body returns. `parallelModifyChunks(of:in:)` gives the same chunk of
  two to four arrays as parameters; of more (a bake's row of fifteen
  channels, a struct's fields), each array is held by a Sendable
  `ChunkedArray` the loop lists, and the body asks each for its chunk of the
  `ChunkRun` its thread was given, since there are no parameter packs: the
  loop has each array until it returns, so one listed twice, by two loops at
  once, or not listed stops the program (#1141). A thread's run keeps the
  chunk it lends of each array, made the first time it is asked for and
  lent again for each body after, so a row costs no allocation (#1154).
  `parallelSplit(at:)`, of an array, a chunk, or two of
  each at their own places, is Rust's `split_at_mut` and `rayon::join`: the
  two halves, uneven and decided as the program runs, changed in two tasks
  and split again, for a recursive build (a BVH's) that writes disjoint
  ranges of the same arrays without copying them; one chunk given as both of
  the two, at two places, whose halves would overlap across the tasks,
  always stops the program (#641, #2976). `parallelForEach` is the loop of an async body, with so
  many children of a task group at once.
- **The interpreter** has one thread: a spawned one runs to its end as it is
  spawned, and a wait that another thread would have to end is a trap.
